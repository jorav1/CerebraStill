using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;

namespace CerebraStill.Services;

/// <inheritdoc/>
public sealed class OutputGenerationService : IOutputGenerationService
{
    /// <summary>
    /// Lower bound of the documented word-count tolerance: results below this fraction of the target budget
    /// (TargetMinutes × WordsPerMinute) are rejected as invalid LLM output. Generous on purpose — LLM length
    /// compliance is unreliable and the text is never truncated blindly.
    /// </summary>
    public const double MinWordRatio = 0.5;

    /// <summary>Upper bound of the documented word-count tolerance: results above this fraction are rejected (padding is not comprehension).</summary>
    public const double MaxWordRatio = 1.5;

    private readonly ILLMService _llm;
    private readonly IPromptStore _prompts;
    private readonly IDatabaseService _database;
    private readonly DistillationSettings _settings;
    private readonly IDurationCalculationService _durations;

    /// <param name="llm">Local LLM abstraction — supplies the free-text script.</param>
    /// <param name="database">Workspace database — the GeneratedOutputs/GraphDocuments rows are written here.</param>
    /// <param name="settings">DI-registered defaults; supplies WordsPerMinute for the duration model (no hard-coded 120).</param>
    /// <param name="durations">Duration estimation — the reading/speaking estimates stored on the output row.</param>
    public OutputGenerationService(ILLMService llm, IDatabaseService database, DistillationSettings settings, IPromptStore prompts, IDurationCalculationService durations)
    {
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(durations);
        _llm = llm;
        _database = database;
        _settings = settings;
        _prompts = prompts;
        _durations = durations;
    }

    /// <inheritdoc/>
    public async Task<GeneratedOutput> GenerateAsync(NarrativeGraphResult narrative, Guid bookId, TimeSpan targetDuration, OutputType outputType, CancellationToken cancellationToken = default, string? focusInstructions = null, DistillationGraph? distilled = null, IPipelineRunLogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(narrative);
        if (targetDuration.TotalMinutes <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetDuration), "Target duration must be positive.");
        if (outputType is not (OutputType.Markdown or OutputType.PlainText))
            throw new NotSupportedException($"Output format '{outputType}' is not supported yet — the MVP generates Markdown and PlainText (HTML/DOCX/PDF/Audio are future work).");

        // Focus instructions are untrusted user input: normalized the same way as the orchestrator
        // (trim; empty/whitespace → null) so the persisted value and the prompt section agree.
        var storedFocus = string.IsNullOrWhiteSpace(focusInstructions) ? null : focusInstructions.Trim();

        var targetWords = (int)Math.Round(targetDuration.TotalMinutes * _settings.WordsPerMinute);

        var prompt = new Prompt(
            _prompts.GetSystemPrompt(PromptKind.OutputGeneration),
            OutputGenerationPrompt.BuildUserPrompt(narrative, targetWords, outputType, focusInstructions),
            _prompts.GetPromptVersion(PromptKind.OutputGeneration));

        // Length non-compliance is the dominant local-LLM failure here: empty content and word counts
        // outside the tolerance are rejected and retried with the measured count appended to the prompt
        // (StructuredLlmRetry pattern, as in knowledge extraction). Truncation is never retried — the
        // same token cap would truncate again. Transport and cancellation exceptions propagate unchanged.
        var completion = await StructuredLlmRetry.RunAsync(
            async (p, ct) =>
            {
                var result = await _llm.CompleteAsync(p, ct);
                if (string.IsNullOrWhiteSpace(result.Content))
                    throw new LlmInvalidResponseException("Output generation returned empty content.");

                // Actual word count, whitespace-split — the same technique as DistillationService's estimates. Never truncated or padded.
                var words = CountWords(result.Content);
                if (words < targetWords * MinWordRatio)
                    throw new LlmInvalidResponseException($"Generated output has {words} words, below the {MinWordRatio:P0} tolerance of the {targetWords}-word target.");
                if (words > targetWords * MaxWordRatio)
                    throw new LlmInvalidResponseException($"Generated output has {words} words, above the {MaxWordRatio:P0} tolerance of the {targetWords}-word target.");
                return result;
            },
            prompt,
            cancellationToken,
            log,
            correction: "Write the script again, this time within the requested word count.");

        var content = completion.Content;

        var targetMinutes = (int)Math.Round(targetDuration.TotalMinutes, MidpointRounding.AwayFromZero);

        // Append-only persistence (KnowledgeGraphService pattern): a new PipelineRuns row owns the required
        // GeneratedOutputs.PipelineRunId FK, then immutable artifact rows are inserted. Nothing is updated or deleted.
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

        if (!await context.Books.AsNoTracking().AnyAsync(b => b.Id == bookId, cancellationToken))
            throw new KeyNotFoundException($"Book {bookId} does not exist in this workspace.");

        // Source references (issue: Source References in Generated Output): resolve the persisted
        // chunk provenance (Chunks.StartPage/EndPage) for the sources narrative planning retained,
        // then append the deterministic per-section appendix. The word budget above was enforced on
        // the generated script itself — the appendix is pipeline metadata, not prose. Missing
        // provenance stays unavailable: page numbers come from persisted chunks, never from the LLM.
        var chunkPages = await LoadChunkPagesAsync(context, bookId, narrative.Steps, cancellationToken);
        var stepSources = ResolveStepSources(narrative.Steps, bookId, chunkPages);
        var stored = BuildContentWithSourceReferences(content, narrative.Steps, stepSources, outputType) ?? content;

        // What Was Left Out (issue: omission visibility): derive the deterministic omission summary
        // from the distillation artifact — duration-budget exclusions, narrative-uncovered concepts
        // and chunks whose extraction never produced a row. Appended after the source appendix so
        // both coexist; skipped entirely when no distillation artifact is available, so such
        // outputs stay byte-identical. The word tolerance above was enforced on the raw script —
        // like the source appendix, the section is pipeline metadata, not prose.
        if (distilled is not null)
        {
            var unprocessedChunks = await LoadUnprocessedChunkCountAsync(context, bookId, cancellationToken);
            stored = BuildOmissionSection(stored, distilled, narrative.Steps, unprocessedChunks, outputType) ?? stored;
        }

        var artifactHash = Hash(stored);
        // The stored word count measures the generated script only — the appendix sections are pipeline
        // metadata, not prose (the same unit the word-budget tolerance is enforced on).
        var scriptWordCount = CountWords(content);

        var run = new PipelineRunEntity
        {
            BookId = bookId,
            Status = PipelineStatus.Completed,
            LastCompletedStage = PipelineStage.OutputGeneration,
            FinishedUtc = DateTime.UtcNow,
        };
        context.PipelineRuns.Add(run);

        // The narrative graph is persisted alongside the output (GraphType.Narrative) for inspectability.
        var graphDocument = new GraphData
        {
            Nodes = narrative.Graph.Nodes,
            Edges = narrative.Graph.Edges,
            Metadata = narrative.Graph.Metadata,
        };
        context.GraphDocuments.Add(new GraphDocumentEntity
        {
            PipelineRunId = run.Id,
            GraphType = GraphType.Narrative,
            NodeCount = graphDocument.Nodes?.Count ?? 0,
            EdgeCount = graphDocument.Edges?.Count ?? 0,
            GraphHash = Hash(JsonSerializer.Serialize(graphDocument)),
            Graph = graphDocument,
        });

        // Per-output metadata (issue: Multiple Saved Output Versions): deterministic auto-title, the
        // stored duration estimates, and the model/prompt versions that produced this exact content.
        // The estimates measure the generated script only — the source appendix and omission section
        // are pipeline metadata, never prose to be read aloud, and must not inflate the durations.
        var estimate = _durations.Estimate(content, targetDuration.TotalMinutes);

        var output = new GeneratedOutputEntity
        {
            PipelineRunId = run.Id,
            OutputType = outputType,
            Title = $"{targetMinutes}-minute {outputType}",
            TargetMinutes = targetMinutes,
            WordCount = scriptWordCount,
            EstimatedReadingMinutes = estimate.EstimatedReadingMinutes,
            EstimatedSpeakingMinutes = estimate.EstimatedSpeakingMinutes,
            ArtifactHash = artifactHash,
            Model = completion.Model,
            PromptVersion = prompt.PromptVersion,
            FocusInstructions = storedFocus, // persisted so users can see how the output was produced (issue: Custom Focus Instructions)
            Content = stored,
            CreatedUtc = DateTime.UtcNow,
        };
        context.GeneratedOutputs.Add(output);

        await context.SaveChangesAsync(cancellationToken);

        return new GeneratedOutput(output.Id, run.Id, stored, outputType, targetMinutes, scriptWordCount, artifactHash);
    }

    /// <summary>Whitespace-split word count — the same technique as <c>DistillationService.EstimateWordCount</c>.</summary>
    internal static int CountWords(string text) =>
        text.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>SHA-256 hex digest (lowercase) — the same convention as KnowledgeGraphService.</summary>
    internal static string Hash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    /// <summary>
    /// The persisted page provenance of every chunk the narrative's steps cite (issue: Source
    /// References in Generated Output) — one read of the Chunks table. Chunk ids that are not GUIDs
    /// or have no row are absent from the result: the caller represents them as unavailable, never
    /// fabricated.
    /// </summary>
    private static async Task<Dictionary<Guid, (int? StartPage, int? EndPage)>> LoadChunkPagesAsync(
        CerebraStillDbContext context, Guid bookId, IReadOnlyList<NarrativeStep> steps, CancellationToken cancellationToken)
    {
        var seen = new HashSet<Guid>();
        var chunkIds = new List<Guid>();
        foreach (var step in steps)
        foreach (var source in step.Sources ?? [])
            if (source.ChunkId is { } chunkId && Guid.TryParse(chunkId, out var chunkGuid) && seen.Add(chunkGuid))
                chunkIds.Add(chunkGuid);

        if (chunkIds.Count == 0)
            return new Dictionary<Guid, (int? StartPage, int? EndPage)>();

        var rows = await context.Chunks.AsNoTracking()
            .Where(c => c.BookId == bookId && chunkIds.Contains(c.Id))
            .Select(c => new { c.Id, c.StartPage, c.EndPage })
            .ToListAsync(cancellationToken);

        var pages = new Dictionary<Guid, (int? StartPage, int? EndPage)>();
        foreach (var row in rows)
            pages[row.Id] = (row.StartPage, row.EndPage);
        return pages;
    }

    /// <summary>
    /// Fills the book identity and the persisted page ranges into the sources narrative planning
    /// retained per step. A source whose chunk has no row — or no page columns — keeps null pages:
    /// unavailable, never fabricated.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<SourceReference>> ResolveStepSources(
        IReadOnlyList<NarrativeStep> steps, Guid bookId, IReadOnlyDictionary<Guid, (int? StartPage, int? EndPage)> chunkPages)
    {
        var bookRef = bookId.ToString();
        var result = new List<IReadOnlyList<SourceReference>>(steps.Count);
        foreach (var step in steps)
        {
            var resolved = new List<SourceReference>(step.Sources?.Count ?? 0);
            foreach (var source in step.Sources ?? [])
            {
                int? startPage = null;
                int? endPage = null;
                if (source.ChunkId is { } chunkId
                    && Guid.TryParse(chunkId, out var chunkGuid)
                    && chunkPages.TryGetValue(chunkGuid, out var pages))
                    (startPage, endPage) = (pages.StartPage, pages.EndPage);

                resolved.Add(source with { BookId = bookRef, StartPage = startPage, EndPage = endPage });
            }

            result.Add(resolved);
        }

        return result;
    }

    /// <summary>
    /// The deterministic per-section source appendix (issue: Source References in Generated Output):
    /// one line per narrative step mapping it to its source pages ("Page 82" / "Pages 82–86"), or
    /// "Pages unavailable" when the persisted provenance has none — missing provenance is never
    /// fabricated. Returns null when no step retained any source at all, so outputs without
    /// provenance stay byte-identical. The appendix is appended to the generated script, so it is
    /// persisted with the content, survives Markdown and plain-text export, and is visible in the UI.
    /// </summary>
    internal static string? BuildContentWithSourceReferences(
        string content,
        IReadOnlyList<NarrativeStep> steps,
        IReadOnlyList<IReadOnlyList<SourceReference>> stepSources,
        OutputType outputType)
    {
        if (stepSources.Sum(sources => sources.Count) == 0)
            return null;

        var builder = new StringBuilder(content.TrimEnd()).Append("\n\n");
        if (outputType == OutputType.Markdown)
            builder.Append("---\n\n## Source References\n\n");
        else
            builder.Append("Source References\n\n");

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            builder.Append("- Step ").Append(step.Order.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(step.Purpose))
                builder.Append(" — ").Append(step.Purpose.Trim());
            builder.Append(": ").Append(BuildPageLabels(stepSources[i])).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    /// One step's page labels: distinct ranges in order ("Pages 82–86, Page 105"), an "unavailable"
    /// token when some cited sources lack page provenance, or "Pages unavailable" when none do.
    /// </summary>
    internal static string BuildPageLabels(IReadOnlyList<SourceReference> references)
    {
        var labels = new List<string>();
        var anyUnavailable = false;
        foreach (var reference in references)
        {
            if (reference.PageLabel is { } label)
            {
                if (!labels.Contains(label, StringComparer.Ordinal))
                    labels.Add(label);
            }
            else
            {
                anyUnavailable = true;
            }
        }

        if (labels.Count == 0)
            return "Pages unavailable";
        if (anyUnavailable)
            labels.Add("unavailable");
        return string.Join(", ", labels);
    }

    /// <summary>
    /// Chunks of this book whose knowledge extraction never produced a row — extraction failures
    /// leave no ChunkKnowledge row, so those chunks are source material that could not be
    /// represented. One book-scoped read, the same pattern as <see cref="LoadChunkPagesAsync"/>.
    /// </summary>
    private static async Task<int> LoadUnprocessedChunkCountAsync(
        CerebraStillDbContext context, Guid bookId, CancellationToken cancellationToken)
    {
        return await context.Chunks.AsNoTracking()
            .CountAsync(c => c.BookId == bookId && !context.ChunkKnowledge.Any(k => k.ChunkId == c.Id), cancellationToken);
    }

    /// <summary>
    /// The deterministic "What Was Left Out" section (issue: What Was Left Out): makes the
    /// distillation trade-offs visible from real pipeline artifacts only — nodes the distillation
    /// stage removed under the duration budget (<see cref="DistillationGraph.ExcludedNodes"/>),
    /// concepts retained in the distilled graph but covered by no narrative step, and book chunks
    /// whose knowledge extraction produced no row. The three exclusion reasons stay distinct and
    /// no category ever claims the material is unimportant; a category appears only when it has
    /// actual data, and a count that cannot be established is labeled unavailable — never
    /// fabricated. Returns null when there are no omissions anywhere, so outputs without
    /// omissions stay byte-identical. Like the source appendix, the section rides inside the
    /// generated content, so it persists with the output and survives both export formats.
    /// </summary>
    /// <param name="content">The generated script (plus any source appendix) the section is appended to.</param>
    /// <param name="distilled">The distillation artifact — the structured basis of every figure.</param>
    /// <param name="steps">The narrative plan's steps, used to compute narrative-uncovered concepts.</param>
    /// <param name="unprocessedChunkCount">Chunks without a knowledge-extraction row; null when the count cannot be established.</param>
    /// <param name="outputType">Markdown or PlainText — only the section furniture differs.</param>
    internal static string? BuildOmissionSection(
        string content,
        DistillationGraph distilled,
        IReadOnlyList<NarrativeStep> steps,
        int? unprocessedChunkCount,
        OutputType outputType)
    {
        ArgumentNullException.ThrowIfNull(distilled);

        // Category 1 — duration-budget exclusions, grouped by node type (ordinal group order).
        var groups = distilled.ExcludedNodes
            .GroupBy(node => node.Type)
            .OrderBy(group => group.Key)
            .Select(group => (Label: NodeTypeLabel(group.Key), Count: group.Count(), Words: group.Sum(node => node.EstimatedWords)))
            .ToList();

        // Category 2 — concepts retained in the distilled graph but covered by no narrative step.
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            foreach (var id in step.ConceptIds ?? [])
                covered.Add(id);
            foreach (var id in step.RequiredContext ?? [])
                covered.Add(id);
        }
        var uncoveredCount = distilled.SelectedNodes.Count(node => !covered.Contains(node.Id));

        var hasUnprocessed = unprocessedChunkCount is > 0;
        var unprocessedUnavailable = unprocessedChunkCount is null;
        if (groups.Count == 0 && uncoveredCount == 0 && !hasUnprocessed && !unprocessedUnavailable)
            return null;

        var builder = new StringBuilder();
        if (outputType == OutputType.Markdown)
            builder.Append("---\n\n## What Was Left Out\n\n");
        else
            builder.Append("What Was Left Out\n\n");

        foreach (var group in groups)
        {
            builder.Append("- ").Append(group.Label).Append(": ")
                .Append(group.Count.ToString(CultureInfo.InvariantCulture))
                .Append(" (~").Append(group.Words.ToString(CultureInfo.InvariantCulture)).Append(" words) ")
                .Append("did not fit within the selected duration's word budget (ranked below the cut line by importance).\n");
        }

        if (uncoveredCount > 0)
        {
            builder.Append("- Narrative coverage: ").Append(uncoveredCount.ToString(CultureInfo.InvariantCulture))
                .Append(uncoveredCount == 1
                    ? " retained concept was not covered by any narrative step.\n"
                    : " retained concepts were not covered by any narrative step.\n");
        }

        if (hasUnprocessed)
        {
            builder.Append("- Unprocessed source material: ").Append(unprocessedChunkCount!.Value.ToString(CultureInfo.InvariantCulture))
                .Append(unprocessedChunkCount == 1
                    ? " source chunk produced no extracted knowledge and could not be represented.\n"
                    : " source chunks produced no extracted knowledge and could not be represented.\n");
        }
        else if (unprocessedUnavailable)
        {
            builder.Append("- Unprocessed source material: unavailable.\n");
        }

        // Same append pattern as BuildContentWithSourceReferences: the section follows the
        // trimmed script (plus any source appendix), separated by a blank line.
        return new StringBuilder(content.TrimEnd()).Append("\n\n").Append(builder).ToString();
    }

    /// <summary>
    /// Plain-language label of a graph node type for the omission section. Concept and Definition
    /// are protected and never actually removed — their labels are a defensive backstop for the
    /// anomaly case; the type name is the default for every other type.
    /// </summary>
    internal static string NodeTypeLabel(GraphNodeType type) => type switch
    {
        GraphNodeType.Example => "Examples",
        GraphNodeType.Claim => "Claims and arguments",
        GraphNodeType.Question => "Open questions",
        GraphNodeType.Entity => "Entities",
        GraphNodeType.Concept => "Concepts",
        GraphNodeType.Definition => "Definitions",
        _ => type.ToString(),
    };
}