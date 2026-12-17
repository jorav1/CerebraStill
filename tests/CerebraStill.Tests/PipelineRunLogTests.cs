using Xunit;
using CerebraStill.Services.Pipeline;

namespace CerebraStill.Tests;

/// <summary>
/// Per-run debug log tests: one timestamped line per entry, one file per run, embedded newlines
/// flattened. Repo convention: hand-rolled tests, one temp directory per test, deleted afterwards.
/// </summary>
public sealed class PipelineRunLogTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-log-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void Log_AppendsOneTimestampedLinePerCall()
    {
        var logger = new PipelineRunLogger(Path.Combine(_tempDir, "logs", "run-test.txt")); // folder is created on demand

        logger.Log("first");
        logger.Log("second");

        var lines = File.ReadAllLines(logger.FilePath);
        Assert.Equal(2, lines.Length);
        Assert.Matches(@"^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}\] first$", lines[0]);
        Assert.EndsWith("] second", lines[1]);
    }

    [Fact]
    public void Log_FlattensNewlines_KeepsOneEntryPerLine()
    {
        var logger = new PipelineRunLogger(Path.Combine(_tempDir, "run.txt"));

        logger.Log("failed: boom\n   at CerebraStill.Services.Thing()\r\n   at CerebraStill.Other()");

        var lines = File.ReadAllLines(logger.FilePath);
        Assert.Single(lines); // the whole exception stays on the entry's line
        Assert.Contains(" | ", lines[0]);
    }

    [Fact]
    public void StartRun_CreatesOneFilePerRun_InsideLogsFolder()
    {
        var logsDirectory = Path.Combine(_tempDir, "logs");
        var store = new PipelineRunLogStore(logsDirectory);

        var first = store.StartRun(Guid.NewGuid());
        var second = store.StartRun(Guid.NewGuid());
        first.Log("run one"); // the file materialises on the first entry
        second.Log("run two");

        Assert.NotEqual(first.FilePath, second.FilePath);
        Assert.StartsWith("run-", Path.GetFileName(first.FilePath));
        Assert.Equal(2, Directory.GetFiles(logsDirectory, "*.txt").Length);
    }
}