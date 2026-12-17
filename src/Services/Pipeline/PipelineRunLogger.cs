using System.Diagnostics;
using CerebraStill.Data;
using CerebraStill.Services.Pipeline.Abstractions;

namespace CerebraStill.Services.Pipeline;

/// <summary>
/// Writes one timestamped line per entry to a single run's .txt file. Writes are serialized and never
/// throw: a debug aid must not break the run it debugs.
/// </summary>
public sealed class PipelineRunLogger : IPipelineRunLogger
{
    private readonly object _gate = new();
    private readonly string _path;

    public PipelineRunLogger(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CerebraStill run log: could not create folder: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public string FilePath => _path;

    /// <inheritdoc/>
    public void Log(string message)
    {
        // One entry per line: embedded newlines (stack traces) are flattened so the file stays greppable.
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message.ReplaceLineEndings(" | ")}{Environment.NewLine}";
        Debug.WriteLine($"CerebraStill run log: {line.TrimEnd()}");
        lock (_gate)
        {
            try
            {
                File.AppendAllText(_path, line);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CerebraStill run log: write failed: {ex.Message}");
            }
        }
    }
}

/// <summary>
/// Starts per-run log files in the workspace logs folder — the folder next to the SQLite database
/// (persistence.md workspace rule). File names carry a timestamp prefix so the folder sorts
/// chronologically, plus the run GUID so each file correlates with its PipelineRuns row.
/// </summary>
public sealed class PipelineRunLogStore : IPipelineRunLogStore
{
    private readonly string _logsDirectory;

    /// <summary>Uses the workspace logs folder (next to the database).</summary>
    public PipelineRunLogStore() : this(CerebraStillWorkspace.LogsDirectory)
    {
    }

    /// <summary>Explicit logs folder (tests point this at a temp directory).</summary>
    public PipelineRunLogStore(string logsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        _logsDirectory = logsDirectory;
    }

    /// <inheritdoc/>
    public IPipelineRunLogger StartRun(Guid runId)
    {
        var fileName = $"run-{DateTime.Now:yyyyMMdd-HHmmss}-{runId}.txt";
        return new PipelineRunLogger(Path.Combine(_logsDirectory, fileName));
    }
}