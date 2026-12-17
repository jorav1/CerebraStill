using CerebraStill.Models;

namespace CerebraStill.Services.Output.Abstractions;

/// <summary>
/// One saved output in the history list (issue: Multiple Saved Output Versions) — the summary
/// projection of a GeneratedOutputs row, deliberately WITHOUT the content so listing never pulls
/// large text. Legacy rows carry null Title/duration estimates.
/// </summary>
/// <param name="Id">The output's unique identifier.</param>
/// <param name="PipelineRunId">The pipeline run that produced the output — the explicit link to the source processing.</param>
/// <param name="Title">Display title; null for legacy rows.</param>
/// <param name="OutputType">Markdown or PlainText (the MVP formats).</param>
/// <param name="TargetMinutes">Requested spoken duration in whole minutes; null for legacy rows.</param>
/// <param name="WordCount">Actual whitespace-split word count of the stored content.</param>
/// <param name="EstimatedReadingMinutes">Stored reading estimate; null for legacy rows.</param>
/// <param name="EstimatedSpeakingMinutes">Stored speaking estimate; null for legacy rows.</param>
/// <param name="Model">Identifier of the LLM model that produced the content; null for legacy rows.</param>
/// <param name="PromptVersion">Version of the output-generation prompt used; null for legacy rows.</param>
/// <param name="CreatedUtc">Generation timestamp.</param>
public sealed record GeneratedOutputSummary(
    Guid Id,
    Guid PipelineRunId,
    string? Title,
    OutputType OutputType,
    int? TargetMinutes,
    long? WordCount,
    double? EstimatedReadingMinutes,
    double? EstimatedSpeakingMinutes,
    string? Model,
    string? PromptVersion,
    DateTime CreatedUtc);

/// <summary>
/// One saved output in full (issue: Multiple Saved Output Versions) — everything the summary
/// carries plus the content and the model/prompt-version metadata, for opening an output.
/// </summary>
public sealed record GeneratedOutputDetail(
    Guid Id,
    Guid PipelineRunId,
    string? Title,
    OutputType OutputType,
    int? TargetMinutes,
    long? WordCount,
    double? EstimatedReadingMinutes,
    double? EstimatedSpeakingMinutes,
    DateTime CreatedUtc,
    string? Model,
    string? PromptVersion,
    string Content,
    string? FocusInstructions); // the user's focus instructions at generation time; null for legacy rows and runs without focus

/// <summary>
/// Read/delete access to the saved outputs of a book (issue: Multiple Saved Output Versions).
/// Generation stays append-only in <see cref="IOutputGenerationService"/>; this service only
/// queries existing rows and deletes single user-chosen ones. Deleting an output removes ONLY its
/// GeneratedOutputs row — the book, its PipelineRuns rows, stage executions and graph documents
/// are never touched (the FK is child-side, so there are no cascade effects).
/// </summary>
public interface IOutputHistoryService
{
    /// <summary>
    /// The book's saved outputs, newest first (CreatedUtc descending), without content.
    /// Outputs whose PipelineRuns row is missing cannot exist (the FK is enforced) and are
    /// excluded by the join rather than crashing the list.
    /// </summary>
    /// <param name="bookId">Owning book — outputs are found through the PipelineRuns FK chain.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<IReadOnlyList<GeneratedOutputSummary>> GetForBookAsync(Guid bookId, CancellationToken cancellationToken = default);

    /// <summary>
    /// One saved output with its content and metadata, or null when no row carries that id.
    /// </summary>
    /// <param name="outputId">The output's unique identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<GeneratedOutputDetail?> GetAsync(Guid outputId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes exactly one saved output row. Idempotent: a missing id is a silent no-op.
    /// Never touches the book, the pipeline runs, the stage executions, the graph documents
    /// or any other output row.
    /// </summary>
    /// <param name="outputId">The output's unique identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task DeleteAsync(Guid outputId, CancellationToken cancellationToken = default);
}