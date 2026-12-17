using CerebraStill.Models;
using CerebraStill.Services.Pipeline.Abstractions;

namespace CerebraStill.Services.Output.Abstractions;

/// <summary>
/// The output generation stage (issue: Narrative Planning &amp; Output Generation; docs/architecture.md:
/// Output Generation): the final pipeline stage. Turns a validated narrative plan plus a target duration
/// and output format into a <see cref="GeneratedOutput"/> whose length targets the requested spoken
/// duration (TargetMinutes × WordsPerMinute, with a documented tolerance). Generated outputs are
/// persisted append-only in GeneratedOutputs — historical results are never overwritten by a later generation; only explicit user-initiated deletion through <see cref="IOutputHistoryService"/> removes a saved output.
/// MVP supports Markdown and PlainText only; HTML/DOCX/PDF/Audio/YouTube-script are future work.
/// </summary>
public interface IOutputGenerationService
{
    /// <summary>
    /// Generates the output text for a narrative plan and persists it (plus the narrative graph as a
    /// GraphType.Narrative GraphDocument row) under a new PipelineRuns row. GeneratedOutputs.PipelineRunId
    /// is a required FK, so the run row — and therefore the owning book — must exist; the book is a
    /// parameter rather than part of the narrative graph because the graph object carries no book identity.
    /// </summary>
    /// <param name="narrative">The validated narrative plan result from <see cref="INarrativePlanningService"/>.</param>
    /// <param name="bookId">Owning book — the PipelineRuns row that owns the output FK points at it.</param>
    /// <param name="targetDuration">Requested spoken duration; the word budget is TotalMinutes × WordsPerMinute.</param>
    /// <param name="outputType">Markdown or PlainText (the MVP formats).</param>
    /// <param name="focusInstructions">Optional untrusted user guidance ("What should this distillation focus on?")
    /// that refines the output's emphasis only. It never overrides the system rules, never authorizes facts that
    /// are not in the narrative plan, and is persisted with the output so its influence stays inspectable;
    /// null or whitespace-only behaves exactly like no focus at all.</param>
    /// <param name="distilled">The distillation artifact the deterministic "What Was Left Out" omission
    /// summary is derived from (issue: What Was Left Out): duration-budget exclusions, narrative-uncovered
    /// concepts and unextracted source chunks — every figure traces to a real pipeline artifact, never
    /// invented. Null means no omission information is available: the section is skipped and the output
    /// stays byte-identical.</param>
    /// <exception cref="ArgumentNullException"><paramref name="narrative"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="targetDuration"/> is not positive.</exception>
    /// <exception cref="NotSupportedException">The output format is not supported yet (only Markdown and PlainText in the MVP).</exception>
    /// <exception cref="KeyNotFoundException">The book does not exist in this workspace.</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">The LLM server returned a non-success HTTP status.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested or the LLM timeout elapsed.</exception>
    /// <param name="log">Optional run logger — corrective retries and their rejection reasons are recorded
    /// there (never book content), so a retried stage stays diagnosable from the run log.</param>
    /// <exception cref="LlmInvalidResponseException">The model returned empty content, or a word count outside the documented tolerance of the target budget, after the corrective retries (at most three attempts) were exhausted.</exception>
    Task<GeneratedOutput> GenerateAsync(NarrativeGraphResult narrative, Guid bookId, TimeSpan targetDuration, OutputType outputType, CancellationToken cancellationToken = default, string? focusInstructions = null, DistillationGraph? distilled = null, IPipelineRunLogger? log = null);
}