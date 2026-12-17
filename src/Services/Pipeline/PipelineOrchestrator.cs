using System.Globalization;
using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Common;
using CerebraStill.Services.Distillation.Abstractions;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Chunking.Abstractions;
using CerebraStill.Services.Figures.Abstractions;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Output.Abstractions;
using CerebraStill.Services.Project.Abstractions;
using CerebraStill.Services.Llm;
using CerebraStill.Services.Knowledge;

namespace CerebraStill.Services.Pipeline;

/// <inheritdoc/>
/// <remarks>
/// Persistence note (documented existing behavior, deliberately not changed here):
/// <see cref="IKnowledgeGraphService.BuildGraphsAsync"/> and <see cref="IOutputGenerationService.GenerateAsync"/>
/// each create their own additional PipelineRuns row, so one orchestrated run leaves several run rows for a
/// book. The orchestrator's own run row is the one carrying the nine StageExecutions rows.
///
/// Resume and state machine (issue: Integrate &amp; Validate Complete MVP Pipeline): every stage row is
/// created as <see cref="PipelineStatus.Pending"/> and only moves through <see cref="PipelineStatusTransitions"/>.
/// A stage whose freshly computed input hash matches a previous Completed stage row of the same book is
/// resumed — the stage body is skipped and the persisted artifact is reused, so expensive LLM work is never
/// repeated while its inputs are unchanged. Concept Resolution and Graph Construction share the persisted
/// <see cref="PipelineStage.KnowledgeGraphConstruction"/> value; the per-stage tagged input hash is what
/// disambiguates the two. Narrative Planning and Output Generation resume as one unit, because the narrative
/// plan is persisted only by the output service and cannot be reconstructed independently.
/// </remarks>
public sealed class PipelineOrchestrator : IPipelineOrchestrator
{
    private readonly IDatabaseService _database;
    private readonly IChunkingService _chunking;
    private readonly IKnowledgeExtractionService _extraction;
    private readonly IConceptResolutionService _resolution;
    private readonly IKnowledgeGraphService _graphConstruction;
    private readonly IGraphAnalysisService _graphAnalysis;
    private readonly IDistillationService _distillation;
    private readonly INarrativePlanningService _narrativePlanning;
    private readonly IOutputGenerationService _outputGeneration;
    private readonly DistillationSettings _settings;
    private readonly IPipelineRunLogStore _runLogs;
    private readonly IPromptStore _prompts;
    private readonly IFigureDescriptionService _figureDescriptions;

    /// <summary>
    /// Maximum length (characters, after trimming) of the optional focus instructions — the UI TextBox enforces
    /// the same limit (issue: Custom Focus Instructions). Longer values are rejected before any run row is created.
    /// </summary>
    public const int MaxFocusInstructionsLength = 500;

    public PipelineOrchestrator(
        IDatabaseService database,
        IChunkingService chunking,
        IKnowledgeExtractionService extraction,
        IConceptResolutionService resolution,
        IKnowledgeGraphService graphConstruction,
        IGraphAnalysisService graphAnalysis,
        IDistillationService distillation,
        INarrativePlanningService narrativePlanning,
        IOutputGenerationService outputGeneration,
        DistillationSettings settings,
        IPipelineRunLogStore runLogs,
        IPromptStore prompts,
        IFigureDescriptionService figureDescriptions)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(chunking);
        ArgumentNullException.ThrowIfNull(extraction);
        ArgumentNullException.ThrowIfNull(resolution);
        ArgumentNullException.ThrowIfNull(graphConstruction);
        ArgumentNullException.ThrowIfNull(graphAnalysis);
        ArgumentNullException.ThrowIfNull(distillation);
        ArgumentNullException.ThrowIfNull(narrativePlanning);
        ArgumentNullException.ThrowIfNull(outputGeneration);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(runLogs);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(figureDescriptions);
        _database = database;
        _chunking = chunking;
        _extraction = extraction;
        _resolution = resolution;
        _graphConstruction = graphConstruction;
        _graphAnalysis = graphAnalysis;
        _distillation = distillation;
        _narrativePlanning = narrativePlanning;
        _outputGeneration = outputGeneration;
        _settings = settings;
        _runLogs = runLogs;
        _prompts = prompts;
        _figureDescriptions = figureDescriptions;
    }

    /// <inheritdoc/>
    public async Task<GeneratedOutput> RunAsync(Guid bookId, double targetMinutes, IProgress<PipelineProgress>? progress, CancellationToken cancellationToken = default, string? focusInstructions = null)
    {
        if (targetMinutes <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetMinutes), "Target duration must be positive.");
        // Focus instructions are untrusted user input: normalize once (trim; empty/whitespace → null) and
        // enforce the length limit before any run row is created, so an invalid value fails fast.
        var focus = string.IsNullOrWhiteSpace(focusInstructions) ? null : focusInstructions.Trim();
        if (focus is { Length: > MaxFocusInstructionsLength })
            throw new ArgumentException($"Focus instructions must be at most {MaxFocusInstructionsLength} characters.", nameof(focusInstructions));

        var target = TimeSpan.FromMinutes(targetMinutes);
        var run = new PipelineRunEntity { BookId = bookId, Status = PipelineStatus.Running };
        await SaveRunAsync(run, insert: true);

        // One log file per run, named after the run id so the file correlates with the PipelineRuns row.
        var log = _runLogs.StartRun(run.Id);
        log.Log($"Pipeline run {run.Id} started: book={bookId}, targetMinutes={targetMinutes.ToString("0.##", CultureInfo.InvariantCulture)}.");

        // Tracks the stage currently executing so a failure can name it for the user.
        var current = PipelineDisplayStage.ImportAndParse;
        GeneratedOutput output;

        try
        {
            // ---- Input hashes and resume decisions (read-only, computed before any stage runs) ----
            // Every stage hash identifies the stage's complete input identity (source artifacts + settings +
            // prompt/schema versions). A stage resumes only when a previous Completed row carries the same hash.
            var (fileHash, pageCount, chunkSize, chunkOverlap) = await LoadBookSnapshotAsync(bookId);

            string? importHash = fileHash is null
                ? null
                : Hash("import-parse", fileHash, pageCount.ToString(CultureInfo.InvariantCulture));
            string? chunkingHash = fileHash is null
                ? null
                : Hash("semantic-chunking", fileHash,
                    chunkSize.ToString(CultureInfo.InvariantCulture), chunkOverlap.ToString(CultureInfo.InvariantCulture),
                    pageCount.ToString(CultureInfo.InvariantCulture));

            // Resume decisions for stages 1–2. The remaining stages' hashes depend on artifacts created
            // during this run (chunks, then the extraction hash), so they are computed and decided just
            // before their stages run — see the blocks before stages 3 and 6.
            var importResumed = await FindResumableStageAsync(bookId, PipelineStage.DocumentParsing, importHash) is not null;
            var chunkingResumed = await FindResumableStageAsync(bookId, PipelineStage.SemanticChunking, chunkingHash) is not null;
            // 1. Import & Parse — the PDF was imported before the run; verify the parsed pages exist.
            current = PipelineDisplayStage.ImportAndParse;
            await RunStageAsync(current, run, log, progress, cancellationToken, importHash, importResumed, async _ =>
            {
                using var context = CreateContext();
                if (!await context.Books.AsNoTracking().AnyAsync(b => b.Id == bookId, cancellationToken))
                    throw new KeyNotFoundException($"Book {bookId} does not exist in this workspace.");
                var pages = await context.BookPages.AsNoTracking().CountAsync(p => p.BookId == bookId, cancellationToken);
                if (pages == 0)
                    throw new InvalidOperationException("The book has no parsed pages — import the PDF before processing.");
            });

            // Figures are an import-time product (issue: Figure Information Pipeline) — report what the parser found.
            using (var figureContext = CreateContext())
            {
                var figureTotal = await figureContext.BookFigures.AsNoTracking().CountAsync(f => f.BookId == bookId, cancellationToken);
                var figureCaptioned = await figureContext.BookFigures.AsNoTracking().CountAsync(f => f.BookId == bookId && f.CaptionText != null, cancellationToken);
                log.Log($"Figures detected: {figureTotal}, with captions: {figureCaptioned}.");
            }
            // 2. Semantic Chunking — resume is hash-based: identical file + chunk settings never re-chunk.
            // (The old row-existence skip is replaced by the input hash; a settings change deliberately
            // re-chunks — new chunks are appended, historical chunks are never touched.)
            current = PipelineDisplayStage.SemanticChunking;
            await RunStageAsync(current, run, log, progress, cancellationToken, chunkingHash, chunkingResumed, async _ =>
            {
                using var context = CreateContext();
                var book = await context.Books.AsNoTracking().FirstAsync(b => b.Id == bookId, cancellationToken);
                var pageTexts = await context.BookPages.AsNoTracking()
                    .Where(p => p.BookId == bookId)
                    .OrderBy(p => p.PageNumber)
                    .Select(p => p.Text)
                    .ToListAsync(cancellationToken);
                var settings = await context.ProjectSettings.AsNoTracking().FirstOrDefaultAsync(s => s.ProjectId == book.ProjectId, cancellationToken)
                    ?? new ProjectSettingsEntity(); // CreateProjectAsync always writes a settings row; defaults are the backstop.

                var chunks = _chunking.Chunk(bookId, pageTexts, settings.ChunkSize, settings.ChunkOverlap);
                context.Chunks.AddRange(chunks);
                await context.SaveChangesAsync(cancellationToken);
                log.Log($"Items processed: {PipelineDisplayStages.Names[(int)PipelineDisplayStage.SemanticChunking]} — {chunks.Count} chunk(s).");
            });

            // Knowledge Extraction input hash — computed only now, because the chunks it hashes are
            // created by this run's Semantic Chunking stage (or a resumed earlier run). Persisting it
            // here is what makes a second run's extraction/resolution/graph stages resumable.
            List<string> chunkTextHashes = fileHash is null
                ? []
                : await LoadChunkTextHashesAsync(bookId);

            // Figure-description state joins the extraction fingerprint (issue: Figure Information Pipeline,
            // phase 2): described figures change the <figures> block, so the stage must re-run when they appear.
            string figureState;
            using (var context = CreateContext())
            {
                var descriptions = await context.BookFigures
                    .Where(f => f.BookId == bookId && f.Description != null)
                    .Select(f => f.Description!)
                    .ToListAsync(cancellationToken);
                figureState = descriptions.Count.ToString(CultureInfo.InvariantCulture) + ":" +
                              descriptions.Sum(d => d.Length).ToString(CultureInfo.InvariantCulture);
            }
            // The ticket's "Knowledge Extraction Input Hash": the ordered chunk text hashes plus the
            // extraction schema and prompt versions.
            string? extractionHash = fileHash is null
                ? null
                : Hash("knowledge-extraction",
                    KnowledgeExtractionService.ExtractionVersion.ToString(CultureInfo.InvariantCulture),
                    // The effective prompt TEXT (not just its version marker): editing a prompt changes the
                    // stage identity, so the stage re-runs instead of resuming with the old prompt.
                    _prompts.GetSystemPrompt(PromptKind.KnowledgeExtraction),
                    chunkTextHashes.Count.ToString(CultureInfo.InvariantCulture),
                    string.Concat(chunkTextHashes),
                    figureState);

            // Tagged per stage: Concept Resolution and Graph Construction share the persisted
            // KnowledgeGraphConstruction value, so the hash tag is what keeps their resume rows distinct.
            string? resolutionHash = extractionHash is null ? null : Hash("concept-resolution", extractionHash);
            string? graphConstructionHash = extractionHash is null ? null : Hash("graph-construction", extractionHash);

            var extractionResumed = await FindResumableStageAsync(bookId, PipelineStage.KnowledgeExtraction, extractionHash) is not null;
            var resolutionResumed = await FindResumableStageAsync(bookId, PipelineStage.KnowledgeGraphConstruction, resolutionHash) is not null;
            var graphConstructionResumed = await FindResumableStageAsync(bookId, PipelineStage.KnowledgeGraphConstruction, graphConstructionHash) is not null;

            // 3. Knowledge Extraction — the service itself skips chunks that already have knowledge rows
            // (the per-chunk resume layer underneath this stage-level hash resume).
            current = PipelineDisplayStage.KnowledgeExtraction;
            var extractionSummary = new KnowledgeExtractionSummary(0, 0);
            // Per-chunk counters forward to the UI (marshalled through the caller's sync context) and to
            // the run log, so a live run shows exactly which chunk is being processed.
            IProgress<ChunkProgress> chunkProgress = new ChunkProgressAdapter(progress, current, log);
            await RunStageAsync(current, run, log, progress, cancellationToken, extractionHash, extractionResumed, async token =>
            {
                // Figure vision enrichment (issue: Figure Information Pipeline, phase 2): optional, off by
                // default — the service no-ops when the toggle is off. Runs before extraction so described
                // figures are in the prompt from the first run they are described.
                var descriptions = await _figureDescriptions.DescribeBookAsync(bookId, token, log);
                if (descriptions.Described > 0 || descriptions.Skipped > 0)
                    log.Log($"Figure descriptions: described={descriptions.Described}, skipped={descriptions.Skipped}.");

                extractionSummary = await _extraction.ExtractBookAsync(bookId, chunkProgress, token, log);
            });
            if (!extractionResumed)
                log.Log($"Items processed: {PipelineDisplayStages.Names[(int)PipelineDisplayStage.KnowledgeExtraction]} — extracted={extractionSummary.Extracted}, skipped={extractionSummary.Skipped}.");

            // 4. Concept Resolution — run for the stage display; BuildGraphsAsync re-resolves deterministically
            // internally, so the result is intentionally discarded (duplicate deterministic work, no LLM).
            current = PipelineDisplayStage.ConceptResolution;
            await RunStageAsync(current, run, log, progress, cancellationToken, resolutionHash, resolutionResumed,
                token => _resolution.ResolveBookAsync(bookId, token));

            // 5. Graph Construction.
            current = PipelineDisplayStage.GraphConstruction;
            KnowledgeGraphBuildSummary? build = null;
            await RunStageAsync(current, run, log, progress, cancellationToken, graphConstructionHash, graphConstructionResumed, async token =>
                build = await _graphConstruction.BuildGraphsAsync(bookId, token));
            if (build is not null)
                log.Log($"Items processed: {PipelineDisplayStages.Names[(int)PipelineDisplayStage.GraphConstruction]} — {build.Graphs.Sum(g => g.NodeCount)} node(s), {build.Graphs.Sum(g => g.EdgeCount)} edge(s) across {build.Graphs.Count} graph(s).");

            // Graph Analysis → Output Generation hashes — computed only now, because the concept graph
            // these hashes are built from does not exist before this run's Graph Construction stage (or a
            // resumed earlier run). Persisting the tail rows with their real hashes is what makes a second
            // run resumable all the way to the output.
            var conceptGraphHash = fileHash is null ? null : await LoadLatestConceptGraphHashAsync(bookId);
            string? analysisHash = conceptGraphHash is null ? null : Hash("graph-analysis", conceptGraphHash);
            string? distillationHash = conceptGraphHash is null
                ? null
                : Hash("progressive-distillation", conceptGraphHash,
                    target.ToString("c", CultureInfo.InvariantCulture), SettingsFingerprint(_settings));
            // The distilled graph is a deterministic function of the distillation inputs, so the chained
            // distillation hash stands in for the distilled-graph content in the narrative/output hashes.
            // The focus instructions (issue: Custom Focus Instructions) join the tail hashes only when the
            // user supplied them — the null branch keeps today's hash expressions byte-for-byte, so books
            // without focus keep resuming exactly as before.
            string? narrativeHash = distillationHash is null ? null : focus is null
                ? Hash("narrative-planning", distillationHash, _prompts.GetSystemPrompt(PromptKind.NarrativePlanning))
                : Hash("narrative-planning", distillationHash, focus, _prompts.GetSystemPrompt(PromptKind.NarrativePlanning));
            string? outputHash = narrativeHash is null ? null : focus is null
                ? Hash("output-generation", narrativeHash, OutputType.Markdown.ToString(), _prompts.GetSystemPrompt(PromptKind.OutputGeneration))
                : Hash("output-generation", narrativeHash, focus, OutputType.Markdown.ToString(), _prompts.GetSystemPrompt(PromptKind.OutputGeneration));

            // Tail resume decisions. Narrative Planning and Output Generation are one resume unit (the
            // narrative plan is persisted only by the output service), and Graph Analysis / Distillation
            // may only resume when the stages consuming their in-memory results also resume. The pair
            // resumes only while the output artifact itself still exists: deleting a saved output
            // (issue: Multiple Saved Output Versions) must make a same-settings rerun regenerate it
            // instead of resuming into a missing artifact.
            var pairResumed = await FindResumableStageAsync(bookId, PipelineStage.OutputGeneration, outputHash) is not null
                && await HasPersistedOutputAsync(bookId);
            var distillationResumed = pairResumed && await FindResumableStageAsync(bookId, PipelineStage.ProgressiveDistillation, distillationHash) is not null;
            var analysisResumed = distillationResumed && await FindResumableStageAsync(bookId, PipelineStage.GraphAnalysis, analysisHash) is not null;

            // 6. Graph Analysis — load the persisted Concept graph of this book's latest run.
            // GraphData derives from KnowledgeGraph, so the stored document is directly usable.
            GraphData? conceptGraph = null;
            current = PipelineDisplayStage.GraphAnalysis;
            await RunStageAsync(current, run, log, progress, cancellationToken, analysisHash, analysisResumed, async _ =>
            {
                using var context = CreateContext();
                var runIds = context.PipelineRuns.AsNoTracking()
                    .Where(r => r.BookId == bookId)
                    .Select(r => r.Id);
                var document = await context.GraphDocuments.AsNoTracking()
                    .Where(g => g.GraphType == GraphType.Concept && runIds.Contains(g.PipelineRunId))
                    .OrderByDescending(g => g.CreatedUtc)
                    .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new KeyNotFoundException("No concept graph was found for this book — graph construction must have failed.");
                conceptGraph = document.Graph ?? throw new KeyNotFoundException("The stored concept graph is empty.");
                _graphAnalysis.Analyze(conceptGraph);
            });

            // 7. Distillation — arbitrary target duration; the graph is never mutated.
            DistillationGraph? distilled = null;
            current = PipelineDisplayStage.Distillation;
            await RunStageAsync(current, run, log, progress, cancellationToken, distillationHash, distillationResumed, _ =>
            {
                distilled = _distillation.Distill(conceptGraph!, target);
                return Task.CompletedTask;
            });

            // 8+9. Narrative Planning and Output Generation resume as one unit: the narrative plan is only
            // persisted by the output service (as a GraphType.Narrative document), so the pair is skipped or
            // run together — a failed final output only re-runs these two tail stages, never extraction.
            current = PipelineDisplayStage.NarrativePlanning;
            NarrativeGraphResult? narrative = null;
            if (pairResumed)
            {
                await RunStageAsync(current, run, log, progress, cancellationToken, narrativeHash, resumed: true, _ => Task.CompletedTask);
            }
            else
            {
                await RunStageAsync(current, run, log, progress, cancellationToken, narrativeHash, resumed: false, async token =>
                    narrative = await _narrativePlanning.PlanAsync(distilled!, target, token, log, focus));
            }

            current = PipelineDisplayStage.OutputGeneration;
            if (pairResumed)
            {
                // The artifact is reused: walk the stage row through the state machine as resumed, then
                // rehydrate the book's most recent persisted output (a cheap read — no LLM call).
                await RunStageAsync(current, run, log, progress, cancellationToken, outputHash, resumed: true, _ => Task.CompletedTask);
                output = await LoadLatestOutputAsync(bookId);
            }
            else
            {
                output = await RunStageResultAsync(current, run, log, progress, cancellationToken, outputHash, resumed: false, token =>
                    // The distilled graph is non-null in this branch (the pair only runs when the tail
                    // stages run); it carries the structured basis of the "What Was Left Out" section.
                    _outputGeneration.GenerateAsync(narrative!, bookId, target, OutputType.Markdown, token, focus, distilled, log));
            }

            log.Log($"Items processed: {PipelineDisplayStages.Names[(int)PipelineDisplayStage.OutputGeneration]} — {output.WordCount} word(s){(pairResumed ? " reused" : "")}.");
        }
        // User cancellation only; timeouts fall through to the failure path (see RunStageAsync).
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await FinalizeRunAsync(run, PipelineStatus.Cancelled, "Cancelled.");
            log.Log($"Pipeline run for book {bookId} cancelled at stage {current}.");
            throw;
        }
        catch (Exception ex)
        {
            var message = FriendlyMessage(ex);
            await FinalizeRunAsync(run, PipelineStatus.Failed, message);
            // Technical detail goes to the log and the failing StageExecutions row — never to the user.
            log.Log($"Pipeline run for book {bookId} failed at {current}: {ex}");
            throw new PipelineFailedException(current, message, ex);
        }

        await FinalizeRunAsync(run, PipelineStatus.Completed, null);
        log.Log($"Pipeline completed: book={bookId}, status=Completed, duration={run.DurationMs}ms.");
        return output;
    }

    /// <summary>
    /// Runs one display stage: persists its StageExecutions row through the state machine
    /// (Pending → Running → Completed/Failed/Cancelled via <see cref="PipelineStatusTransitions"/>),
    /// reports progress, and maps failures. A resumed stage (its input hash matched a previous Completed
    /// row) walks the same state machine but skips the stage body — the persisted artifact is reused.
    /// </summary>
    private async Task RunStageAsync(
        PipelineDisplayStage display,
        PipelineRunEntity run,
        IPipelineRunLogger log,
        IProgress<PipelineProgress>? progress,
        CancellationToken cancellationToken,
        string? inputHash,
        bool resumed,
        Func<CancellationToken, Task> stage)
    {
        var name = PipelineDisplayStages.Names[(int)display];
        var stageRow = new StageExecutionEntity
        {
            PipelineRunId = run.Id,
            Stage = PipelineDisplayStages.PersistedStage(display),
            Status = PipelineStatus.Pending, // rows are created Pending and transition from there.
            InputHash = inputHash,
            Metrics = resumed ? new StageMetricsDocument { Resumed = true } : null,
        };
        await SaveStageAsync(stageRow, insert: true);

        // Pending → Running, through the transition guard.
        stageRow.Status = PipelineStatusTransitions.Transition(stageRow.Status, PipelineStatus.Running);
        stageRow.StartedUtc = DateTime.UtcNow;
        await SaveStageAsync(stageRow);

        log.Log($"Stage started: {name}.");
        var total = PipelineDisplayStages.Names.Count;
        progress?.Report(new PipelineProgress((int)display, name, (int)display * 100.0 / total, $"{name} — running"));

        if (resumed)
        {
            try
            {
                // The artifact is reused — no stage work — but a cancelled token must still cancel the run.
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                await FinishStageAsync(stageRow, PipelineStatus.Cancelled, "Cancelled.");
                throw;
            }

            log.Log($"Stage resumed (input hash matched a completed stage): {name}.");
        }
        else
        {
            try
            {
                await stage(cancellationToken);
            }
            // User cancellation only — an LLM request timeout also surfaces as OperationCanceledException
            // (TaskCanceledException with an inner TimeoutException) and must fall through to the failure
            // (a bare TaskCanceledException — the timeout CTS carries no TimeoutException inner) and must
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await FinishStageAsync(stageRow, PipelineStatus.Cancelled, "Cancelled.");
                throw;
            }
            catch (Exception ex)
            {
                // Stage failure logs type/message only — book/chunk text and prompts are never logged.
                log.Log($"Stage failed: {name} — {ex.GetType().Name}: {ex.Message}");
                // The full technical detail stays on the row; the caller maps a user-facing message.
                await FinishStageAsync(stageRow, PipelineStatus.Failed, ex.ToString());
                throw;
            }
        }

        await FinishStageAsync(stageRow, PipelineStatus.Completed, null);
        run.LastCompletedStage = stageRow.Stage;
        await SaveRunAsync(run);
        progress?.Report(new PipelineProgress((int)display, name, ((int)display + 1) * 100.0 / total, resumed ? $"{name} — resumed" : $"{name} — completed"));
        log.Log($"Stage completed: {name} in {stageRow.DurationMs}ms{(resumed ? " (resumed)" : "")}.");
    }

    /// <summary>Same as <see cref="RunStageAsync"/> but carries the stage's result back to the caller.</summary>
    private async Task<T> RunStageResultAsync<T>(PipelineDisplayStage display, PipelineRunEntity run, IPipelineRunLogger log, IProgress<PipelineProgress>? progress, CancellationToken cancellationToken, string? inputHash, bool resumed, Func<CancellationToken, Task<T>> stage)
    {
        T result = default!;
        await RunStageAsync(display, run, log, progress, cancellationToken, inputHash, resumed, async token => result = await stage(token));
        return result;
    }

    private async Task FinishStageAsync(StageExecutionEntity stageRow, PipelineStatus status, string? error)
    {
        var finished = DateTime.UtcNow;
        stageRow.Status = PipelineStatusTransitions.Transition(stageRow.Status, status);
        stageRow.FinishedUtc = finished;
        stageRow.DurationMs = (long)(finished - stageRow.StartedUtc!.Value).TotalMilliseconds;
        stageRow.Error = error;
        await SaveStageAsync(stageRow);
    }

    private async Task FinalizeRunAsync(PipelineRunEntity run, PipelineStatus status, string? error)
    {
        var finished = DateTime.UtcNow;
        run.Status = PipelineStatusTransitions.Transition(run.Status, status);
        run.FinishedUtc = finished;
        run.DurationMs = (long)(finished - run.StartedUtc).TotalMilliseconds;
        run.Error = error;
        if (status == PipelineStatus.Cancelled)
            run.Cancelled = true;
        if (status == PipelineStatus.Completed)
            run.LastCompletedStage = PipelineStage.OutputGeneration;
        await SaveRunAsync(run);
    }

    // Bookkeeping writes must survive a cancelled run token — a cancelled run still records its outcome.
    private async Task SaveStageAsync(StageExecutionEntity stageRow, bool insert = false)
    {
        using var context = CreateContext();
        if (insert)
            context.StageExecutions.Add(stageRow);
        else
            context.StageExecutions.Update(stageRow); // detached entity with a known key → UPDATE.
        await context.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SaveRunAsync(PipelineRunEntity run, bool insert = false)
    {
        using var context = CreateContext();
        if (insert)
            context.PipelineRuns.Add(run);
        else
            context.PipelineRuns.Update(run); // detached entity with a known key → UPDATE.
        await context.SaveChangesAsync(CancellationToken.None);
    }

    private CerebraStillDbContext CreateContext() => new(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

    /// <summary>
    /// The most recent Completed stage row of this book whose persisted stage value AND input hash match —
    /// the resume match. Stage rows exist only on orchestrated runs, so the auxiliary run rows created by
    /// the graph and output services can never match. The hash comparison is what separates Concept
    /// Resolution from Graph Construction, which share the persisted KnowledgeGraphConstruction value.
    /// </summary>
    private async Task<StageExecutionEntity?> FindResumableStageAsync(Guid bookId, PipelineStage persistedStage, string? inputHash)
    {
        if (string.IsNullOrEmpty(inputHash))
            return null;

        using var context = CreateContext();
        var runIds = context.PipelineRuns.AsNoTracking().Where(r => r.BookId == bookId).Select(r => r.Id);
        return await context.StageExecutions.AsNoTracking()
            .Where(s => runIds.Contains(s.PipelineRunId)
                && s.Stage == persistedStage
                && s.Status == PipelineStatus.Completed
                && s.InputHash == inputHash)
            .OrderByDescending(s => s.StartedUtc)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// True when the book still has at least one persisted GeneratedOutputs row — the artifact the
    /// narrative/output resume pair rehydrates. The Completed stage rows survive a user-initiated
    /// output deletion, so the resume decision must verify the artifact too (issue: Multiple Saved
    /// Output Versions); otherwise a same-settings rerun would resume and fail on the missing row.
    /// Bookkeeping read — CancellationToken.None, see LoadBookSnapshotAsync.
    /// </summary>
    private async Task<bool> HasPersistedOutputAsync(Guid bookId)
    {
        using var context = CreateContext();
        var runIds = context.PipelineRuns.AsNoTracking().Where(r => r.BookId == bookId).Select(r => r.Id);
        return await context.GeneratedOutputs.AsNoTracking()
            .AnyAsync(o => runIds.Contains(o.PipelineRunId), CancellationToken.None);
    }

    /// <summary>
    /// Rehydrates the book's most recent persisted output — the resume artifact of the narrative/output
    /// pair (the pair is only skipped when a Completed Output Generation row proves it exists).
    /// Bookkeeping read — CancellationToken.None, see LoadBookSnapshotAsync.
    /// </summary>
    private async Task<GeneratedOutput> LoadLatestOutputAsync(Guid bookId)
    {
        using var context = CreateContext();
        var row = await context.GeneratedOutputs.AsNoTracking()
            .Join(context.PipelineRuns.AsNoTracking(), o => o.PipelineRunId, r => r.Id, (o, r) => new { Output = o, Run = r })
            .Where(x => x.Run.BookId == bookId)
            .OrderByDescending(x => x.Output.CreatedUtc)
            .Select(x => x.Output)
            .FirstOrDefaultAsync(CancellationToken.None);

        return row is null
            ? throw new KeyNotFoundException("No generated output was found for this book — the resume artifact is missing.")
            : new GeneratedOutput(row.Id, row.PipelineRunId, row.Content, row.OutputType, row.TargetMinutes ?? 0, (int)(row.WordCount ?? 0), row.ArtifactHash);
    }

    /// <summary>Read-only snapshot of the inputs the stage hashes are built from; nulls when the book does not exist (no stage can resume).
    /// Bookkeeping read — CancellationToken.None (the SaveRunAsync pattern): a cancelled run must still reach stage 1
    /// and record its Cancelled state instead of aborting before any stage row exists.</summary>
    private async Task<(string? FileHash, int PageCount, int ChunkSize, int ChunkOverlap)> LoadBookSnapshotAsync(Guid bookId)
    {
        using var context = CreateContext();
        var book = await context.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookId, CancellationToken.None);
        if (book is null)
            return (null, 0, 0, 0);

        var pageCount = await context.BookPages.AsNoTracking().CountAsync(p => p.BookId == bookId, CancellationToken.None);
        var settings = await context.ProjectSettings.AsNoTracking().FirstOrDefaultAsync(s => s.ProjectId == book.ProjectId, CancellationToken.None)
            ?? new ProjectSettingsEntity(); // CreateProjectAsync always writes a settings row; defaults are the backstop.
        return (book.FileHash, pageCount, settings.ChunkSize, settings.ChunkOverlap);
    }

    /// <summary>
    /// The chunk TextHash values in document order — the Knowledge Extraction input identity. Ordered by
    /// ChunkIndex then Id so the hash stays stable even when re-chunking left duplicate chunk indices.
    /// Bookkeeping read — CancellationToken.None, see LoadBookSnapshotAsync.
    /// </summary>
    private async Task<List<string>> LoadChunkTextHashesAsync(Guid bookId)
    {
        using var context = CreateContext();
        return await context.Chunks.AsNoTracking()
            .Where(c => c.BookId == bookId)
            .OrderBy(c => c.ChunkIndex)
            .ThenBy(c => c.Id)
            .Select(c => c.TextHash ?? "")
            .ToListAsync(CancellationToken.None);
    }

    /// <summary>The GraphHash of the book's latest Concept graph document — the Graph Analysis input identity (null when none exists yet).
    /// Bookkeeping read — CancellationToken.None, see LoadBookSnapshotAsync.</summary>
    private async Task<string?> LoadLatestConceptGraphHashAsync(Guid bookId)
    {
        using var context = CreateContext();
        var runIds = context.PipelineRuns.AsNoTracking().Where(r => r.BookId == bookId).Select(r => r.Id);
        return await context.GraphDocuments.AsNoTracking()
            .Where(g => g.GraphType == GraphType.Concept && runIds.Contains(g.PipelineRunId))
            .OrderByDescending(g => g.CreatedUtc)
            .Select(g => g.GraphHash)
            .FirstOrDefaultAsync(CancellationToken.None);
    }

    /// <summary>SHA-256 hex (lowercase) of the unit-separated parts — the repo's hash convention (ChunkingService/OutputGenerationService/BookService).</summary>
    private static string Hash(params string[] parts) => Hashing.Sha256Hex(string.Join('\u001F', parts));

    /// <summary>Every DistillationSettings value that affects selection — settings changes invalidate the downstream stage hashes.</summary>
    private static string SettingsFingerprint(DistillationSettings settings) => string.Join(',',
        settings.CentralityWeight.ToString("R", CultureInfo.InvariantCulture),
        settings.RelationshipWeight.ToString("R", CultureInfo.InvariantCulture),
        settings.SourceFrequencyWeight.ToString("R", CultureInfo.InvariantCulture),
        settings.ThemeWeight.ToString("R", CultureInfo.InvariantCulture),
        settings.DependencyWeight.ToString("R", CultureInfo.InvariantCulture),
        settings.WordsPerMinute.ToString("R", CultureInfo.InvariantCulture),
        settings.DampingFactor.ToString("R", CultureInfo.InvariantCulture),
        settings.PageRankIterations.ToString(CultureInfo.InvariantCulture),
        settings.DefaultWordsPerNode.ToString(CultureInfo.InvariantCulture),
        string.Join('|', settings.ProtectedNodeTypes.OrderBy(t => t).Select(t => t.ToString())),
        string.Join('|', settings.DependencyEdgeTypes.OrderBy(t => t).Select(t => t.ToString())));


    /// <summary>
    /// Forwards the extraction service's per-chunk counters to the UI — as stage-level pipeline reports
    /// whose message carries the done/total counter and whose percentage interpolates inside the stage's
    /// slice of the progress bar — and one line per chunk to the run log.
    /// </summary>
    private sealed class ChunkProgressAdapter : IProgress<ChunkProgress>
    {
        private readonly IProgress<PipelineProgress>? _target;
        private readonly IPipelineRunLogger _log;
        private readonly PipelineDisplayStage _display;

        public ChunkProgressAdapter(IProgress<PipelineProgress>? target, PipelineDisplayStage display, IPipelineRunLogger log)
        {
            _target = target;
            _display = display;
            _log = log;
        }

        public void Report(ChunkProgress value)
        {
            var name = PipelineDisplayStages.Names[(int)_display];
            _log.Log($"{name}: chunk {value.Done}/{value.Total} done, {value.Total - value.Done} left.");
            if (_target is null)
                return;
            var stageCount = PipelineDisplayStages.Names.Count;
            var fraction = value.Total == 0 ? 0 : Math.Clamp(value.Done / (double)value.Total, 0, 1);
            _target.Report(new PipelineProgress(
                (int)_display,
                name,
                ((int)_display + fraction) * 100.0 / stageCount,
                $"{name} — {value.Done}/{value.Total} chunks done, {value.Total - value.Done} left"));
        }
    }

    /// <summary>Maps stage-service exceptions to understandable user-facing messages. Stack traces never reach the UI.</summary>
    internal static string FriendlyMessage(Exception ex) => ex switch
    {
        LlmInvalidResponseException { IsTruncated: true } truncated => truncated.Message, // actionable: names the token limit
        LlmInvalidResponseException => "LLM returned invalid structured output.",
        HttpRequestException => "Could not reach the local LLM server. Is it running?",
        GraphValidationException graph => $"Graph validation failed: {graph.Message}",
        KeyNotFoundException or FileNotFoundException => "The book or one of its files could not be found in the workspace.",
        TaskCanceledException => "The LLM request timed out. Raise the timeout in Settings or check the LLM server.", // user cancellations are filtered upstream — this is the per-request CTS (a bare TaskCanceledException, no TimeoutException inner)
        OperationCanceledException => "Cancelled.",
        _ => ex.Message, // the stage services already phrase their own failures for users.
    };
}