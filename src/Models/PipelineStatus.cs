namespace CerebraStill.Models;

/// <summary>
/// Lifecycle state of a pipeline run (and, minimally, its stage executions).
/// Minimal set per the foundation ticket — extended by the MVP pipeline integration ticket:
/// <see cref="Pending"/> was appended as the state a StageExecutions row is created in
/// before its stage begins. Values are persisted as plain integers — never reorder.
/// </summary>
public enum PipelineStatus
{
    Running = 0,
    Completed = 1,
    Cancelled = 2,
    Failed = 3,
    Pending = 4,
}

/// <summary>
/// Transition guard for <see cref="PipelineStatus"/> (issue: Integrate &amp; Validate Complete MVP Pipeline).
/// The legal stage state machine is:
/// Pending → Running → Completed / Failed / Cancelled, plus the Pending → Completed resume shortcut
/// (a stage whose input hash matches a previously completed stage is recorded as completed without
/// ever running). Every other transition is a programming error and throws.
/// </summary>
public static class PipelineStatusTransitions
{
    private static readonly Dictionary<PipelineStatus, PipelineStatus[]> Allowed = new()
    {
        [PipelineStatus.Pending] = [PipelineStatus.Running, PipelineStatus.Completed],
        [PipelineStatus.Running] = [PipelineStatus.Completed, PipelineStatus.Failed, PipelineStatus.Cancelled],
    };

    /// <summary>
    /// Validates <paramref name="from"/> → <paramref name="to"/> and returns <paramref name="to"/>,
    /// so callers can write <c>row.Status = PipelineStatusTransitions.Transition(row.Status, next)</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The transition is not part of the state machine.</exception>
    public static PipelineStatus Transition(PipelineStatus from, PipelineStatus to)
    {
        if (!Allowed.TryGetValue(from, out var targets) || !targets.Contains(to))
            throw new InvalidOperationException($"Invalid pipeline status transition: {from} → {to}.");
        return to;
    }
}