namespace CerebraStill.Services.Pipeline.Abstractions;

/// <summary>
/// Append-only debug log for a single pipeline run: one timestamped line per entry, written to a
/// per-run .txt file in the workspace logs folder. The debugging counterpart to the persisted
/// StageExecutions rows — it shows what the run did and when.
/// </summary>
public interface IPipelineRunLogger
{
    /// <summary>Full path of the run's log file.</summary>
    string FilePath { get; }

    /// <summary>
    /// Appends one timestamped line. Embedded newlines (stack traces) are flattened so the file keeps
    /// exactly one entry per line. Never throws — a debug aid must not break the run it debugs.
    /// </summary>
    /// <remarks>Never log book/chunk text, prompts or LLM output content (repo logging rule).</remarks>
    void Log(string message);
}

/// <summary>Creates the per-run log files.</summary>
public interface IPipelineRunLogStore
{
    /// <summary>Starts a new log file for the given run inside the logs folder.</summary>
    IPipelineRunLogger StartRun(Guid runId);
}