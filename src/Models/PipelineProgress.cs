namespace CerebraStill.Models;

/// <summary>
/// One progress report of a pipeline run (issue: Build the MVP Avalonia UI), delivered through
/// <see cref="IProgress{T}"/> by the orchestrator. Stage indices are zero-based and refer to the
/// nine user-facing display stages of <see cref="Services.PipelineDisplayStages"/> — not to the
/// persisted <see cref="PipelineStage"/> enum.
/// </summary>
/// <param name="StageIndex">Zero-based index of the display stage this report is about.</param>
/// <param name="StageName">The display stage's user-facing name.</param>
/// <param name="OverallProgress">Overall completion across all display stages, 0–100.</param>
/// <param name="Message">Human-readable status line for the stage (never a stack trace).</param>
public sealed record PipelineProgress(int StageIndex, string StageName, double OverallProgress, string Message);