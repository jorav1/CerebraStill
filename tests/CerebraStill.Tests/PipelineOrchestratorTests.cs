using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CerebraStill.Services.Pipeline;
using CerebraStill.Services.Project;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Output;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Parsing;
using CerebraStill.Services.Project.Abstractions;
using CerebraStill.Services.Knowledge;
using CerebraStill.Services.Figures;
using CerebraStill.Services.Distillation;
using CerebraStill.Services.Llm;
using CerebraStill.Services.Chunking;

namespace CerebraStill.Tests;

/// <summary>
/// Pipeline orchestrator tests (issue: Build the MVP Avalonia UI). The LLM is mocked with a hand-rolled
/// fake (no mocking library — repo convention); the database setup follows <see cref="KnowledgeExtractionTests"/>:
/// one temp directory per test, deleted afterwards. Stage services run for real — only the LLM is faked —
/// so the tests cover the orchestrator's sequencing, persistence and error mapping, not the stage logic.
/// </summary>
public sealed class PipelineOrchestratorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public PipelineOrchestratorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-orchestrator-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "cerebrastill.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort cleanup */ }
    }

    private DatabaseService CreateDatabaseService() => new(_dbPath);

    private async Task InitializeAsync() => await CreateDatabaseService().InitializeDatabaseAsync();

    /// <summary>Seeds a project (with its settings row) and a book with one normalized page directly.</summary>
    private async Task<Guid> SeedBookAsync(string? pageText = null)
    {
        var projectService = new ProjectService(CreateDatabaseService());
        var project = await projectService.CreateProjectAsync("Test Project");

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var book = new BookEntity { ProjectId = project.Id, Title = "Test Book", SourceFile = "book.pdf", FileHash = "0000" };
        context.Books.Add(book);
        pageText ??= "Small habits compound over time. A habit is a repeated behavior. Small wins build identity.";
        context.BookPages.Add(new BookPageEntity { BookId = book.Id, PageNumber = 1, Text = pageText, CharacterCount = pageText.Length });
        await context.SaveChangesAsync();
        return book.Id;
    }

    /// <summary>Real stage services over one fake LLM — only the LLM is mocked, everything else runs for real.</summary>
    private PipelineOrchestrator CreateOrchestrator(FakeLLMService llm, string? logsDirectory = null, PromptStore? prompts = null)
    {
        var database = CreateDatabaseService();
        var graphBuilder = new GraphBuilder();
        var analysis = new GraphAnalysisService(new DistillationSettings());
        var resolution = new ConceptResolutionService(database, new NoOpEmbeddingSimilarity());
        prompts ??= new PromptStore(Path.Combine(Path.GetDirectoryName(_dbPath)!, "prompts.json"));
        return new PipelineOrchestrator(
            database,
            new ChunkingService(),
            new KnowledgeExtractionService(database, llm, prompts),
            resolution,
            new KnowledgeGraphService(database, resolution, graphBuilder),
            analysis,
            new DistillationService(analysis, graphBuilder, new DistillationSettings()),
            new NarrativePlanningService(llm, graphBuilder, prompts, new DistillationSettings()),
            new OutputGenerationService(llm, database, new DistillationSettings(), prompts, new DurationCalculationService(new LlmSettings())),
            new DistillationSettings(),
            new PipelineRunLogStore(logsDirectory ?? Path.Combine(Path.GetDirectoryName(_dbPath)!, "logs")),
            prompts,
            new FigureDescriptionService(database, llm, new PdfPigParser(), prompts, new LlmSettings()));
    }

    /// <summary>A valid extraction fragment: one concept ("Habit") plus a claim and a grounded relationship.</summary>
    private static KnowledgeFragment SampleFragment() => new()
    {
        Concepts = [new Concept { Name = "Habit", Description = "A repeated behavior.", Confidence = 0.9 }],
        Claims = [new Claim { Text = "Small habits compound over time.", Confidence = 0.8 }],
        Relationships = [new Relationship { Source = "Habit", Target = "Identity", Type = RelationshipType.Supports, Confidence = 0.7, Evidence = "Habits shape who you become." }],
    };

    /// <summary>The canonical concept id the resolution stage derives from "Habit" (normalized: upper-cased, single-spaced).</summary>
    private static string HabitConceptId => StableId.For("concept", "HABIT");

    private static NarrativePlan SamplePlan() => new()
    {
        Steps =
        [
            new NarrativeStep
            {
                Order = 1,
                ConceptIds = [HabitConceptId],
                Purpose = "Introduce the habit concept.",
                KeyPoints = ["Habits are repeated behaviors."],
            },
        ],
    };

    /// <summary>Content inside the documented word tolerance of a 2-minute target (240 words at 120 wpm).</summary>
    private static LlmCompletionResult SampleCompletion() => new()
    {
        Content = string.Join(' ', Enumerable.Repeat("word", 240)),
        Model = "test-model",
        Duration = TimeSpan.Zero,
    };

    /// <summary>Synchronous progress recorder — Progress&lt;T&gt; would post through a sync context in tests.</summary>
    private sealed class RecordingProgress : IProgress<PipelineProgress>
    {
        public List<PipelineProgress> Reports { get; } = new();
        public void Report(PipelineProgress value) => Reports.Add(value);
    }

    /// <summary>Finds the orchestrator's own run: the only run carrying StageExecutions rows
    /// (the graph construction and output generation services create their own run rows — documented behavior).</summary>
    private async Task<(PipelineRunEntity Run, List<StageExecutionEntity> Stages)> LoadOrchestratedRunAsync()
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var counts = await context.StageExecutions.AsNoTracking()
            .GroupBy(s => s.PipelineRunId)
            .Select(g => new { RunId = g.Key, Count = g.Count() })
            .ToListAsync();
        // The orchestrated run is the only one carrying stage rows (the graph/output services create run rows without them).
        var orchestrated = counts.FirstOrDefault(c => c.Count > 0);
        Assert.NotNull(orchestrated);

        var run = await context.PipelineRuns.AsNoTracking().FirstAsync(r => r.Id == orchestrated.RunId);
        var stages = await context.StageExecutions.AsNoTracking()
            .Where(s => s.PipelineRunId == run.Id)
            .OrderBy(s => s.StartedUtc)
            .ToListAsync();
        return (run, stages);
    }

    /// <summary>All orchestrated runs (the ones carrying StageExecutions rows), oldest first, each with its stage rows.</summary>
    private async Task<List<(PipelineRunEntity Run, List<StageExecutionEntity> Stages)>> LoadAllOrchestratedRunsAsync()
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var runIds = await context.StageExecutions.AsNoTracking()
            .Select(s => s.PipelineRunId)
            .Distinct()
            .ToListAsync();
        var runs = await context.PipelineRuns.AsNoTracking()
            .Where(r => runIds.Contains(r.Id))
            .OrderBy(r => r.StartedUtc)
            .ToListAsync();

        var result = new List<(PipelineRunEntity, List<StageExecutionEntity>)>();
        foreach (var run in runs)
        {
            var stages = await context.StageExecutions.AsNoTracking()
                .Where(s => s.PipelineRunId == run.Id)
                .OrderBy(s => s.StartedUtc)
                .ToListAsync();
            result.Add((run, stages));
        }

        return result;
    }

    /// <summary>The most recent orchestrated run with its stage rows.</summary>
    private async Task<(PipelineRunEntity Run, List<StageExecutionEntity> Stages)> LoadLatestOrchestratedRunAsync()
    {
        var runs = await LoadAllOrchestratedRunsAsync();
        Assert.NotEmpty(runs);
        return runs[^1];
    }

    private async Task<int> CountChunksAsync(Guid bookId)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        return await context.Chunks.AsNoTracking().CountAsync(c => c.BookId == bookId);
    }

    private async Task UpdateChunkSettingsAsync(int chunkSize, int chunkOverlap)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var settings = await context.ProjectSettings.FirstAsync();
        settings.ChunkSize = chunkSize;
        settings.ChunkOverlap = chunkOverlap;
        await context.SaveChangesAsync();
    }

    // ---------- happy path ----------

    [Fact]
    public async Task HappyPath_PersistsCompletedRun_StagesAndGeneratedOutput()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService()
            .QueueStructured(SampleFragment())
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());
        var progress = new RecordingProgress();

        var output = await CreateOrchestrator(llm).RunAsync(bookId, 2.0, progress);

        // The run returned the persisted generated output.
        Assert.False(string.IsNullOrWhiteSpace(output.Content));
        Assert.Equal(2, output.TargetMinutes);
        Assert.Equal(OutputType.Markdown, output.OutputType);

        // Progress: a start and a completion report per display stage, plus per-chunk counter
        // reports during knowledge extraction (0 → 100 overall).
        var counterReports = progress.Reports.Where(r => r.Message.Contains("chunks done")).ToList();
        Assert.NotEmpty(counterReports);
        Assert.All(counterReports, r => Assert.Equal((int)PipelineDisplayStage.KnowledgeExtraction, r.StageIndex));
        var stageReports = progress.Reports.Except(counterReports).ToList();
        Assert.Equal(PipelineDisplayStages.Names.Count * 2, stageReports.Count);
        Assert.Equal(0, stageReports[0].StageIndex);
        Assert.Equal(100, progress.Reports[^1].OverallProgress);

        using (var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath)))
        {
            // Chunking, extraction and the concept graph all landed.
            Assert.True(await context.Chunks.AnyAsync(c => c.BookId == bookId));
            Assert.True(await context.ChunkKnowledge.AnyAsync());
            var runIds = context.PipelineRuns.Where(r => r.BookId == bookId).Select(r => r.Id);
            Assert.True(await context.GraphDocuments.AnyAsync(g => g.GraphType == GraphType.Concept && runIds.Contains(g.PipelineRunId)));

            // The generated output row exists with the returned content.
            var outputRow = Assert.Single(await context.GeneratedOutputs.AsNoTracking().ToListAsync());
            Assert.Equal(output.Content, outputRow.Content);
            Assert.Equal(2, outputRow.TargetMinutes);
        }

        // The orchestrated run completed with one Completed row per display stage.
        var (run, stages) = await LoadOrchestratedRunAsync();
        Assert.Equal(PipelineStatus.Completed, run.Status);
        Assert.Equal(PipelineStage.OutputGeneration, run.LastCompletedStage);
        Assert.Null(run.Error);
        Assert.Equal(PipelineDisplayStages.Names.Count, stages.Count);
        Assert.All(stages, s => Assert.Equal(PipelineStatus.Completed, s.Status));
    }

    // ---------- cancellation ----------

    [Fact]
    public async Task CancelledRun_IsPersistedAsCancelled_NotFailed()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService().QueueStructured(SampleFragment());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>( // EF surfaces cancellation as TaskCanceledException.
            () => CreateOrchestrator(llm).RunAsync(bookId, 2.0, null, cancellation.Token));

        var (run, stages) = await LoadOrchestratedRunAsync();
        Assert.Equal(PipelineStatus.Cancelled, run.Status);
        Assert.True(run.Cancelled);
        Assert.NotEmpty(stages);
        Assert.All(stages, s => Assert.Equal(PipelineStatus.Cancelled, s.Status));
    }

    // ---------- LLM failure ----------

    [Fact]
    public async Task LlmFailure_FailsRun_WithFriendlyMessage_AndEarlierStagesStayCompleted()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        // The first structured call is the extraction stage — make it fail with an invalid LLM reply.
        var llm = new FakeLLMService().QueueStructured(new LlmInvalidResponseException("The model returned malformed JSON."));

        var failure = await Assert.ThrowsAsync<PipelineFailedException>(
            () => CreateOrchestrator(llm).RunAsync(bookId, 2.0, null));

        // User-facing message is the mapped one — never a stack trace.
        Assert.Equal("LLM returned invalid structured output.", failure.Message);
        Assert.Equal(PipelineDisplayStage.KnowledgeExtraction, failure.Stage);
        Assert.IsType<LlmInvalidResponseException>(failure.InnerException);

        var (run, stages) = await LoadOrchestratedRunAsync();
        Assert.Equal(PipelineStatus.Failed, run.Status);
        Assert.False(run.Cancelled);
        Assert.Equal("LLM returned invalid structured output.", run.Error);

        // Resume-safe history: the stages before extraction completed; extraction carries the technical detail.
        // (Looked up by persisted stage value — start timestamps can tie within one millisecond.)
        var importStage = Assert.Single(stages, s => s.Stage == PipelineStage.DocumentParsing);
        Assert.Equal(PipelineStatus.Completed, importStage.Status);
        var chunkStage = Assert.Single(stages, s => s.Stage == PipelineStage.SemanticChunking);
        Assert.Equal(PipelineStatus.Completed, chunkStage.Status);
        var extractionStage = Assert.Single(stages, s => s.Stage == PipelineStage.KnowledgeExtraction);
        Assert.Equal(PipelineStatus.Failed, extractionStage.Status);
        Assert.Contains("LlmInvalidResponseException", extractionStage.Error); // full technical detail stays on the row.

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Empty(await context.GeneratedOutputs.AsNoTracking().ToListAsync()); // nothing was generated.
    }
    [Fact]
    public async Task LlmTimeout_FailsRun_AsTimeout_NotAsUserCancellation()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        // The per-request timeout CTS surfaces as a bare TaskCanceledException (no inner TimeoutException)
        // while the run token stays uncancelled — it must be recorded as a failure with its real reason, not "Cancelled.".
        var llm = new FakeLLMService().QueueStructured(new TaskCanceledException("A task was canceled.", new TaskCanceledException("A task was canceled.")));

        var failure = await Assert.ThrowsAsync<PipelineFailedException>(
            () => CreateOrchestrator(llm).RunAsync(bookId, 2.0, null));

        Assert.Contains("timed out", failure.Message, StringComparison.OrdinalIgnoreCase);

        var (run, stages) = await LoadOrchestratedRunAsync();
        Assert.Equal(PipelineStatus.Failed, run.Status);
        Assert.False(run.Cancelled);
        Assert.Contains("timed out", run.Error, StringComparison.OrdinalIgnoreCase);
        var extractionStage = Assert.Single(stages, s => s.Stage == PipelineStage.KnowledgeExtraction);
        Assert.Equal(PipelineStatus.Failed, extractionStage.Status);
    }

    [Fact]
    public async Task Run_WritesOneLogFilePerRun_WithTimestampedEntries()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService()
            .QueueStructured(SampleFragment())
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());
        var logsDirectory = Path.Combine(Path.GetDirectoryName(_dbPath)!, "logs");

        await CreateOrchestrator(llm, logsDirectory).RunAsync(bookId, 2.0, null);
        await CreateOrchestrator(llm, logsDirectory).RunAsync(bookId, 2.0, null); // fully resumed — still its own file.

        var files = Directory.GetFiles(logsDirectory, "*.txt");
        Assert.Equal(2, files.Length); // one log file per run

        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            Assert.NotEmpty(lines);
            Assert.All(lines, line => Assert.Matches(@"^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}\] .+", line));
            var text = string.Join("\n", lines);
            Assert.Contains("Pipeline run", text);       // what started, and when
            Assert.Contains("Stage started:", text);     // every stage, as it runs
            Assert.Contains("Stage completed:", text);
            Assert.Contains("Pipeline completed:", text);
        }

        // Only the run that did the extraction work logs per-chunk counters; the resumed run reuses the stage.
        Assert.Single(files, f => File.ReadAllText(f).Contains("chunk "));
        Assert.Single(files, f => File.ReadAllText(f).Contains("Stage resumed"));
    }

    [Fact]
    public async Task EditedExtractionPrompt_RerunsExtraction_LeavesUnchangedDownstreamResumable()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var prompts = new PromptStore(Path.Combine(Path.GetDirectoryName(_dbPath)!, "prompts.json"));
        var llm = new FakeLLMService()
            .QueueStructured(SampleFragment()) // run 1: extraction
            .QueueStructured(SamplePlan())     // run 1: narrative plan
            .QueueStructured(SampleFragment()) // run 2: extraction re-runs after the prompt edit
            .QueueCompletion(SampleCompletion());

        await CreateOrchestrator(llm, prompts: prompts).RunAsync(bookId, 2.0, null);
        Assert.Equal(2, llm.StructuredCalls);
        Assert.Equal(1, llm.CompletionCalls);

        // The user edits the extraction prompt. Its stage hash embeds the effective prompt text, so
        // extraction re-runs; the fake returns identical knowledge, so the content-chained downstream
        // hashes still match and narrative/output resume instead of calling the LLM again.
        await prompts.SaveOverridesAsync(new Dictionary<PromptKind, string?> { [PromptKind.KnowledgeExtraction] = "Custom extraction rules." });
        await CreateOrchestrator(llm, prompts: prompts).RunAsync(bookId, 2.0, null);

        Assert.Equal(3, llm.StructuredCalls);  // +1: extraction ran again
        Assert.Equal(1, llm.CompletionCalls);  // unchanged: narrative/output resumed

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var row = Assert.Single(await context.ChunkKnowledge.AsNoTracking().ToListAsync());
        Assert.Equal(KnowledgeExtractionPrompt.PromptVersion + "-user-edit", row.PromptVersion); // re-extracted in place
    }

    // ---------- resume & hash-based recovery (issue: Integrate & Validate Complete MVP Pipeline) ----------

    [Fact]
    public async Task SecondRun_IdenticalInputs_ReuseEveryStage_ZeroLlmCalls()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();

        var firstLlm = new FakeLLMService()
            .QueueStructured(SampleFragment())
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());
        var firstOutput = await CreateOrchestrator(firstLlm).RunAsync(bookId, 2.0, null);

        // A fake that fails every call — the second run must never reach the LLM.
        var secondLlm = new FakeLLMService()
            .QueueStructured(new LlmInvalidResponseException("The second run must not call the LLM."))
            .QueueCompletion(new LlmInvalidResponseException("The second run must not call the LLM."));

        var secondOutput = await CreateOrchestrator(secondLlm).RunAsync(bookId, 2.0, null);

        // Zero LLM calls; the identical persisted output is returned (the same row rehydrated, not regenerated).
        Assert.Equal(0, secondLlm.StructuredCalls);
        Assert.Equal(0, secondLlm.CompletionCalls);
        Assert.Equal(firstOutput.Content, secondOutput.Content);
        Assert.Equal(firstOutput.OutputId, secondOutput.OutputId);

        // Every stage row of the second run is Completed and marked resumed.
        var (run, stages) = await LoadLatestOrchestratedRunAsync();
        Assert.Equal(PipelineStatus.Completed, run.Status);
        Assert.Equal(PipelineDisplayStages.Names.Count, stages.Count);
        Assert.All(stages, s => Assert.Equal(PipelineStatus.Completed, s.Status));
        Assert.All(stages, s => Assert.True(s.Metrics?.Resumed));

        // Append-only: still exactly one generated output row.
        using (var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath)))
            Assert.Equal(1, await context.GeneratedOutputs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task PartialExtractionFailure_SecondRun_ExtractsOnlyTheMissingChunks()
    {
        await InitializeAsync();
        // Several chunks, so the second extraction call can fail while the first stays completed.
        var longPage = "Small habits compound over time. A habit is a repeated behavior. Small wins build identity. " +
                       "Tiny changes accumulate into remarkable results. Every action votes for the person you want to become. " +
                       "Motivation gets you started but habits keep you going. Focus on the system not the goal. " +
                       "Progress is the product of consistent daily improvements.";
        var bookId = await SeedBookAsync(longPage);
        await UpdateChunkSettingsAsync(chunkSize: 10, chunkOverlap: 0);

        // First run: chunk 1 extracts; chunk 2's LLM call fails.
        var firstLlm = new FakeLLMService()
            .QueueStructured(SampleFragment())
            .QueueStructured(new LlmInvalidResponseException("The model returned malformed JSON."));
        var failure = await Assert.ThrowsAsync<PipelineFailedException>(
            () => CreateOrchestrator(firstLlm).RunAsync(bookId, 2.0, null));
        Assert.Equal(PipelineDisplayStage.KnowledgeExtraction, failure.Stage);

        using (var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath)))
            Assert.Equal(1, await context.ChunkKnowledge.AsNoTracking().CountAsync()); // chunk 1 stayed completed.

        var chunkCount = await CountChunksAsync(bookId);
        Assert.True(chunkCount >= 2, "The test book must have several chunks.");

        // Second run with a healthy LLM: chunk 1 must NOT be re-extracted (the service skips it per chunk),
        // so the structured-call budget is exactly (chunks - 1) extractions + 1 narrative plan.
        var secondLlm = new FakeLLMService()
            .QueueStructuredAs<KnowledgeFragment>(SampleFragment()) // repeats for every remaining chunk
            .QueueStructuredAs<NarrativePlan>(SamplePlan())
            .QueueCompletion(SampleCompletion());
        var output = await CreateOrchestrator(secondLlm).RunAsync(bookId, 2.0, null);

        Assert.Equal(chunkCount, secondLlm.StructuredCalls);
        Assert.Equal(1, secondLlm.CompletionCalls);
        Assert.False(string.IsNullOrWhiteSpace(output.Content));

        using (var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath)))
            Assert.Equal(chunkCount, await context.ChunkKnowledge.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task FinalOutputFailure_Rerun_PerformsZeroExtractionCalls()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();

        // First run: extraction and narrative planning succeed; the completion call fails.
        var firstLlm = new FakeLLMService()
            .QueueStructured(SampleFragment())
            .QueueStructured(SamplePlan())
            .QueueCompletion(new LlmInvalidResponseException("The model returned malformed JSON."));
        var failure = await Assert.ThrowsAsync<PipelineFailedException>(
            () => CreateOrchestrator(firstLlm).RunAsync(bookId, 2.0, null));
        Assert.Equal(PipelineDisplayStage.OutputGeneration, failure.Stage);

        // Rerun: extraction must be resumed (zero extraction calls); only the narrative/output pair re-runs.
        var secondLlm = new FakeLLMService()
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());
        var output = await CreateOrchestrator(secondLlm).RunAsync(bookId, 2.0, null);

        Assert.Equal(1, secondLlm.StructuredCalls); // narrative planning only.
        Assert.Equal(1, secondLlm.CompletionCalls);
        Assert.False(string.IsNullOrWhiteSpace(output.Content));

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Equal(1, await context.ChunkKnowledge.AsNoTracking().CountAsync());   // extraction was not redone.
        Assert.Equal(1, await context.GeneratedOutputs.AsNoTracking().CountAsync()); // append-only: one output row.
    }

    [Fact]
    public async Task DeletedOutput_SameSettingsRerun_RegeneratesInsteadOfResuming()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();

        var firstLlm = new FakeLLMService()
            .QueueStructured(SampleFragment())
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());
        var firstOutput = await CreateOrchestrator(firstLlm).RunAsync(bookId, 2.0, null);

        // The user deletes the saved output (issue: Multiple Saved Output Versions) — only the
        // GeneratedOutputs row goes away; the Completed stage rows survive the deletion.
        using (var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath)))
        {
            var row = await context.GeneratedOutputs.SingleAsync();
            context.GeneratedOutputs.Remove(row);
            await context.SaveChangesAsync();
        }

        // Same-settings rerun: the narrative/output pair must NOT resume into the missing artifact
        // (that would throw from LoadLatestOutputAsync). Extraction stays resumed; the tail re-runs.
        var secondLlm = new FakeLLMService()
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());
        var secondOutput = await CreateOrchestrator(secondLlm).RunAsync(bookId, 2.0, null);

        Assert.Equal(1, secondLlm.StructuredCalls); // narrative planning only.
        Assert.Equal(1, secondLlm.CompletionCalls); // a fresh output was generated.
        Assert.NotEqual(firstOutput.OutputId, secondOutput.OutputId);
        Assert.False(string.IsNullOrWhiteSpace(secondOutput.Content));

        using var verify = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Equal(1, await verify.ChunkKnowledge.AsNoTracking().CountAsync());   // extraction was not redone.
        Assert.Equal(1, await verify.GeneratedOutputs.AsNoTracking().CountAsync()); // the fresh row replaced the deleted one.
    }

    [Fact]
    public async Task ChunkSettingsChange_InvalidatesChunkingAndExtractionHashes()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();

        var firstLlm = new FakeLLMService()
            .QueueStructured(SampleFragment())
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());
        await CreateOrchestrator(firstLlm).RunAsync(bookId, 2.0, null);

        // Change the chunk settings between runs.
        await UpdateChunkSettingsAsync(chunkSize: 10, chunkOverlap: 0);

        var secondLlm = new FakeLLMService()
            .QueueStructuredAs<KnowledgeFragment>(SampleFragment()) // repeats for every new chunk
            .QueueStructuredAs<NarrativePlan>(SamplePlan())
            .QueueCompletion(SampleCompletion());
        var output = await CreateOrchestrator(secondLlm).RunAsync(bookId, 2.0, null);

        Assert.False(string.IsNullOrWhiteSpace(output.Content));

        // Chunking re-ran: new chunks were appended next to the historical ones (never deleted).
        var chunkCount = await CountChunksAsync(bookId);
        Assert.True(chunkCount > 1, "The settings change must re-chunk the book.");

        // Both runs are on record, and run 2's chunking/extraction rows were re-executed, not resumed.
        var runs = await LoadAllOrchestratedRunsAsync();
        Assert.Equal(2, runs.Count);
        var (_, firstStages) = runs[0];
        var (_, secondStages) = runs[1];

        var firstChunking = Assert.Single(firstStages, s => s.Stage == PipelineStage.SemanticChunking);
        var secondChunking = Assert.Single(secondStages, s => s.Stage == PipelineStage.SemanticChunking);
        Assert.Null(firstChunking.Metrics?.Resumed);
        Assert.Null(secondChunking.Metrics?.Resumed); // re-executed, not resumed.
        Assert.NotEqual(firstChunking.InputHash, secondChunking.InputHash);

        var firstExtraction = Assert.Single(firstStages, s => s.Stage == PipelineStage.KnowledgeExtraction);
        var secondExtraction = Assert.Single(secondStages, s => s.Stage == PipelineStage.KnowledgeExtraction);
        Assert.Null(secondExtraction.Metrics?.Resumed); // re-executed, not resumed.
        Assert.NotEqual(firstExtraction.InputHash, secondExtraction.InputHash);

        // Every chunk (old + new) has a knowledge row; the new chunks were extracted by the second run.
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Equal(chunkCount, await context.ChunkKnowledge.AsNoTracking().CountAsync());
        Assert.True(secondLlm.StructuredCalls >= 2, "The new chunks must have been extracted.");
    }
    // ---------- custom focus instructions (issue: Custom Focus Instructions) ----------

    [Fact]
    public async Task CustomFocus_InstructionsReachTheTailStageUserPrompts_DelimitedAndNonAuthoritative()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var focus = "Focus on practical lessons and actionable advice.";
        var llm = new FakeLLMService()
            .QueueStructured(SampleFragment())   // extraction
            .QueueStructured(SamplePlan())       // narrative planning
            .QueueCompletion(SampleCompletion()); // output generation

        await CreateOrchestrator(llm).RunAsync(bookId, 2.0, null, default, focus);

        // The captured prompts: extraction, narrative planning, output generation.
        Assert.Equal(3, llm.Prompts.Count);
        foreach (var prompt in llm.Prompts.Skip(1)) // the two focus-aware tail stages
        {
            Assert.Contains("<focus-instructions>", prompt.UserPrompt);
            Assert.Contains(focus, prompt.UserPrompt);
            Assert.Contains("</focus-instructions>", prompt.UserPrompt);
            // The focus never becomes system-level instruction — the system prompts stay the templates.
            Assert.DoesNotContain("<focus-instructions>", prompt.SystemPrompt ?? "");
            Assert.DoesNotContain(focus, prompt.SystemPrompt ?? "");
        }
        // Extraction is not focus-aware: its per-chunk cache must not be invalidated by the focus.
        Assert.DoesNotContain("<focus-instructions>", llm.Prompts[0].UserPrompt);
    }

    [Fact]
    public async Task EmptyFocus_BehavesExactlyLikeNoFocus_SameHashesAndNoPromptSection()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService()
            .QueueStructured(SampleFragment())
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());

        // Whitespace-only focus normalizes to null — the no-focus path.
        await CreateOrchestrator(llm).RunAsync(bookId, 2.0, null, default, "   ");
        Assert.All(llm.Prompts, p => Assert.DoesNotContain("<focus-instructions>", p.UserPrompt));

        // A null-focus rerun must resume everything: the empty and null hashes are byte-identical.
        var secondLlm = new FakeLLMService()
            .QueueStructured(new LlmInvalidResponseException("The second run must not call the LLM."))
            .QueueCompletion(new LlmInvalidResponseException("The second run must not call the LLM."));
        var output = await CreateOrchestrator(secondLlm).RunAsync(bookId, 2.0, null);
        Assert.Equal(0, secondLlm.StructuredCalls);
        Assert.Equal(0, secondLlm.CompletionCalls);
        Assert.False(string.IsNullOrWhiteSpace(output.Content));
    }

    [Fact]
    public async Task FocusChange_RerunsTheNarrativeOutputPair_SameFocusResumesIt()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();

        // Run 1 with focus A: the full pipeline.
        var firstLlm = new FakeLLMService()
            .QueueStructured(SampleFragment())
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());
        await CreateOrchestrator(firstLlm).RunAsync(bookId, 2.0, null, default, "Focus on practical lessons.");

        // Run 2 with focus B: the knowledge-graph stages resume (their hashes carry no focus), but the
        // narrative/output pair must re-run — a focus-dependent artifact must never be reused.
        var secondLlm = new FakeLLMService()
            .QueueStructured(SamplePlan())
            .QueueCompletion(SampleCompletion());
        await CreateOrchestrator(secondLlm).RunAsync(bookId, 2.0, null, default, "Explain the material for someone new to the subject.");
        Assert.Equal(1, secondLlm.StructuredCalls); // narrative planning only — extraction stayed resumed.
        Assert.Equal(1, secondLlm.CompletionCalls); // a fresh output was generated.

        // Run 3 with focus A again: the pair's hashes match run 1's completed rows — resumed, zero LLM calls.
        var thirdLlm = new FakeLLMService()
            .QueueStructured(new LlmInvalidResponseException("The third run must not call the LLM."))
            .QueueCompletion(new LlmInvalidResponseException("The third run must not call the LLM."));
        var resumed = await CreateOrchestrator(thirdLlm).RunAsync(bookId, 2.0, null, default, "Focus on practical lessons.");
        Assert.Equal(0, thirdLlm.StructuredCalls);
        Assert.Equal(0, thirdLlm.CompletionCalls);
        Assert.False(string.IsNullOrWhiteSpace(resumed.Content));

        // The stage rows prove it: run 2 re-executed the tail pair under different input hashes; run 3 resumed.
        var runs = await LoadAllOrchestratedRunsAsync();
        Assert.Equal(3, runs.Count);
        var firstNarrative = Assert.Single(runs[0].Stages, s => s.Stage == PipelineStage.NarrativePlanning);
        var secondNarrative = Assert.Single(runs[1].Stages, s => s.Stage == PipelineStage.NarrativePlanning);
        var thirdNarrative = Assert.Single(runs[2].Stages, s => s.Stage == PipelineStage.NarrativePlanning);
        Assert.NotEqual(firstNarrative.InputHash, secondNarrative.InputHash);
        Assert.Equal(firstNarrative.InputHash, thirdNarrative.InputHash);
        Assert.Null(secondNarrative.Metrics?.Resumed); // re-executed, not resumed.
        Assert.True(thirdNarrative.Metrics?.Resumed);   // resumed.
        var firstOutput = Assert.Single(runs[0].Stages, s => s.Stage == PipelineStage.OutputGeneration);
        var secondOutput = Assert.Single(runs[1].Stages, s => s.Stage == PipelineStage.OutputGeneration);
        Assert.NotEqual(firstOutput.InputHash, secondOutput.InputHash);

        // Append-only: the two non-resumed tail runs each added their own output row; run 3 reused one.
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Equal(2, await context.GeneratedOutputs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task OversizedFocus_ThrowsArgumentException_BeforeAnyRunRowIsCreated()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService(); // never called — validation fails fast.

        await Assert.ThrowsAsync<ArgumentException>(
            () => CreateOrchestrator(llm).RunAsync(bookId, 2.0, null, default, new string('x', PipelineOrchestrator.MaxFocusInstructionsLength + 1)));

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Equal(0, await context.PipelineRuns.AsNoTracking().CountAsync());
        Assert.Equal(0, llm.StructuredCalls + llm.CompletionCalls);
    }

    // ---------- stage state machine (issue: Integrate & Validate Complete MVP Pipeline) ----------

    [Theory]
    [InlineData(PipelineStatus.Pending, PipelineStatus.Running)]
    [InlineData(PipelineStatus.Pending, PipelineStatus.Completed)] // resume shortcut
    [InlineData(PipelineStatus.Running, PipelineStatus.Completed)]
    [InlineData(PipelineStatus.Running, PipelineStatus.Failed)]
    [InlineData(PipelineStatus.Running, PipelineStatus.Cancelled)]
    public void TransitionGuard_AllowedTransitions_ReturnTarget(PipelineStatus from, PipelineStatus to)
    {
        Assert.Equal(to, PipelineStatusTransitions.Transition(from, to));
    }

    [Theory]
    [InlineData(PipelineStatus.Completed, PipelineStatus.Running)]
    [InlineData(PipelineStatus.Failed, PipelineStatus.Completed)]
    [InlineData(PipelineStatus.Cancelled, PipelineStatus.Running)]
    [InlineData(PipelineStatus.Pending, PipelineStatus.Failed)]
    [InlineData(PipelineStatus.Pending, PipelineStatus.Cancelled)]
    [InlineData(PipelineStatus.Running, PipelineStatus.Pending)]
    [InlineData(PipelineStatus.Running, PipelineStatus.Running)]
    public void TransitionGuard_InvalidTransitions_Throw(PipelineStatus from, PipelineStatus to)
    {
        Assert.Throws<InvalidOperationException>(() => PipelineStatusTransitions.Transition(from, to));
    }

    /// <summary>Hand-rolled ILLMService fake: structured replies and completions are queued in call order;
    /// a queued <see cref="Exception"/> is thrown instead of a value.</summary>
    private sealed class FakeLLMService : ILLMService
    {
        private readonly List<object> _structured = new();
        private readonly List<object> _completions = new();
        private int _structuredCalls;
        private int _completionCalls;

        /// <summary>Every prompt the service received, in call order (issue: Custom Focus Instructions tests).</summary>
        public List<Prompt> Prompts { get; } = new();
        /// <summary>Call counts — resume tests assert that a later run makes zero (or exactly the expected) LLM calls.</summary>
        public int StructuredCalls => _structuredCalls;
        public int CompletionCalls => _completionCalls;

        public FakeLLMService QueueStructured(object outcome) { _structured.Add(outcome); return this; }
        public FakeLLMService QueueCompletion(object outcome) { _completions.Add(outcome); return this; }

        /// <summary>Result-type-keyed structured replies — resume tests queue one reply kind per LLM call
        /// site (extraction fragments vs narrative plans) so the exact chunk count cannot desynchronise the queue.
        /// Repeats the last queued item per type, like the call-order queue.</summary>
        public FakeLLMService QueueStructuredAs<T>(object outcome)
        {
            if (!_typedQueues.TryGetValue(typeof(T), out var queue))
                _typedQueues[typeof(T)] = queue = new TypedQueue();
            queue.Items.Add(outcome);
            return this;
        }

        private sealed class TypedQueue
        {
            public List<object> Items { get; } = new();
            public int Index;
        }

        private readonly Dictionary<Type, TypedQueue> _typedQueues = new();

        public Task<T> GenerateStructuredAsync<T>(Prompt prompt, CancellationToken cancellationToken = default)
        {
            var callIndex = _structuredCalls++;
            Prompts.Add(prompt);
            // Type-keyed queues win when present (resume tests queue one reply kind per LLM call site);
            // otherwise the call-order queue applies — same repeat-the-last-item semantics.
            var outcome = _typedQueues.TryGetValue(typeof(T), out var queue) && queue.Items.Count > 0
                ? queue.Items[Math.Min(queue.Index++, queue.Items.Count - 1)]
                : _structured[Math.Min(callIndex, _structured.Count - 1)];
            if (outcome is Exception exception)
                throw exception;
            return Task.FromResult((T)outcome);
        }

        public Task<LlmCompletionResult> CompleteAsync(Prompt prompt, CancellationToken cancellationToken = default)
        {
            var outcome = _completions[Math.Min(_completionCalls++, _completions.Count - 1)];
            Prompts.Add(prompt);
            if (outcome is Exception exception)
                throw exception;
            return Task.FromResult((LlmCompletionResult)outcome);
        }

        public IAsyncEnumerable<string> StreamChatAsync(Prompt prompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}