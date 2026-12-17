using CerebraStill.Models;

namespace CerebraStill.Services.Pipeline.Abstractions;

/// <summary>
/// The nine user-facing pipeline stages of the MVP control panel (issue: Build the MVP Avalonia UI).
/// The persisted <see cref="PipelineStage"/> enum is frozen (its values are stored integers) and has no
/// dedicated members for "Import &amp; Parse" beyond <see cref="PipelineStage.DocumentParsing"/> and for
/// "Concept Resolution", so the display stages are modelled here and mapped onto the enum by
/// <see cref="PipelineDisplayStages.PersistedStage"/>.
/// </summary>
public enum PipelineDisplayStage
{
    ImportAndParse = 0,
    SemanticChunking = 1,
    KnowledgeExtraction = 2,
    ConceptResolution = 3,
    GraphConstruction = 4,
    GraphAnalysis = 5,
    Distillation = 6,
    NarrativePlanning = 7,
    OutputGeneration = 8,
}

/// <summary>Display names and persistence mapping of the nine display stages (issue: Build the MVP Avalonia UI).</summary>
public static class PipelineDisplayStages
{
    /// <summary>User-facing stage names, in execution order — the sidebar/status list renders exactly these.</summary>
    public static IReadOnlyList<string> Names { get; } =
    [
        "Import & Parse",
        "Semantic Chunking",
        "Knowledge Extraction",
        "Concept Resolution",
        "Graph Construction",
        "Graph Analysis",
        "Distillation",
        "Narrative Planning",
        "Output Generation",
    ];

    /// <summary>
    /// Maps a display stage onto the persisted <see cref="PipelineStage"/> value for its StageExecutions row.
    /// Concept Resolution has no dedicated enum member (the enum is frozen), so it shares
    /// <see cref="PipelineStage.KnowledgeGraphConstruction"/> with Graph Construction — concept resolution is
    /// part of graph construction, and two stage rows may carry the same persisted value.
    /// </summary>
    public static PipelineStage PersistedStage(PipelineDisplayStage stage) => stage switch
    {
        PipelineDisplayStage.ImportAndParse => PipelineStage.DocumentParsing,
        PipelineDisplayStage.SemanticChunking => PipelineStage.SemanticChunking,
        PipelineDisplayStage.KnowledgeExtraction => PipelineStage.KnowledgeExtraction,
        PipelineDisplayStage.ConceptResolution => PipelineStage.KnowledgeGraphConstruction,
        PipelineDisplayStage.GraphConstruction => PipelineStage.KnowledgeGraphConstruction,
        PipelineDisplayStage.GraphAnalysis => PipelineStage.GraphAnalysis,
        PipelineDisplayStage.Distillation => PipelineStage.ProgressiveDistillation,
        PipelineDisplayStage.NarrativePlanning => PipelineStage.NarrativePlanning,
        PipelineDisplayStage.OutputGeneration => PipelineStage.OutputGeneration,
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unknown display stage."),
    };
}

/// <summary>
/// Thrown by <see cref="IPipelineOrchestrator.RunAsync"/> when a run fails. <see cref="Exception.Message"/>
/// is the mapped user-facing message (never a stack trace); <see cref="Cause"/> carries the technical
/// exception, and the full technical detail is also persisted on the failing StageExecutions row.
/// </summary>
public sealed class PipelineFailedException : Exception
{
    /// <summary>The display stage that failed.</summary>
    public PipelineDisplayStage Stage { get; }

    public PipelineFailedException(PipelineDisplayStage stage, string message, Exception cause)
        : base(message, cause) => Stage = stage;
}

/// <summary>
/// Sequences the existing stage services into one full pipeline run (issue: Build the MVP Avalonia UI):
/// one PipelineRuns row plus one StageExecutions row per display stage, progress through
/// <see cref="IProgress{T}"/>, cancellation through <see cref="CancellationToken"/>. Stage services are
/// never modified — this orchestrator only sequences and persists around them.
/// </summary>
public interface IPipelineOrchestrator
{
    /// <summary>
    /// Runs all nine display stages for a book. Stages with existing work resume instead of redoing it
    /// (chunks already persisted, chunks already extracted). The PDF itself is imported before the run —
    /// the first stage only verifies the parsed pages exist.
    /// </summary>
    /// <param name="bookId">The book to process; its project settings supply the chunking sizes.</param>
    /// <param name="targetMinutes">Arbitrary positive spoken duration in minutes (fractional values allowed).</param>
    /// <param name="progress">Optional progress reporter; reports are stage-scoped, never stack traces.</param>
    /// <param name="cancellationToken">Cancels the run; cancelled runs are persisted as Cancelled, not Failed.</param>
    /// <param name="focusInstructions">Optional untrusted user text ("What should this distillation focus on?") that refines
    /// the emphasis of narrative planning and output generation. It never overrides the system-level rules, never
    /// authorizes knowledge that is not in the distilled graph, and participates in the narrative/output stage
    /// input hashes so a focus change re-runs those stages instead of resuming stale artifacts. Null or whitespace-only
    /// behaves exactly like no focus at all. Longer than <see cref="PipelineOrchestrator.MaxFocusInstructionsLength"/>
    /// characters: rejected with <see cref="ArgumentException"/> before any run row is created.</param>
    /// <returns>The persisted <see cref="GeneratedOutput"/> of the final stage.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="targetMinutes"/> is not positive.</exception>
    /// <exception cref="PipelineFailedException">A stage failed; the message is user-facing and the cause is attached.</exception>
    /// <exception cref="OperationCanceledException">The run was cancelled (also covers LLM timeouts, by design).</exception>
    Task<GeneratedOutput> RunAsync(Guid bookId, double targetMinutes, IProgress<PipelineProgress>? progress, CancellationToken cancellationToken = default, string? focusInstructions = null);
}