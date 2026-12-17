using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Llm;

namespace CerebraStill.Tests;

public class StructuredLlmRetryTests
{
    private static readonly Prompt BasePrompt = new("system instructions", "the original user task");

    [Fact]
    public async Task InvalidResponse_IsRetried_WithTheRejectionReasonAppendedToThePrompt()
    {
        var prompts = new List<Prompt>();
        var logger = new RecordingRunLogger();
        var result = await StructuredLlmRetry.RunAsync(
            (prompt, _) =>
            {
                prompts.Add(prompt);
                if (prompts.Count == 1)
                    throw new LlmInvalidResponseException("Extraction is missing required field 'relationships[0].evidence'.");
                return Task.FromResult("accepted");
            },
            BasePrompt,
            CancellationToken.None,
            logger,
            "chunk 2/3");

        Assert.Equal("accepted", result);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("the original user task", prompts[1].UserPrompt); // the correction extends, never replaces
        Assert.Contains("rejected", prompts[1].UserPrompt);
        Assert.Contains("relationships[0].evidence", prompts[1].UserPrompt);
        Assert.Equal("system instructions", prompts[1].SystemPrompt); // the system prompt is untouched
        Assert.Contains("chunk 2/3", logger.Lines[0]); // the caller's context names what was being processed
    }

    [Fact]
    public async Task EveryAttemptFails_ThrowsTheLastRejection()
    {
        var calls = 0;
        var logger = new RecordingRunLogger();
        var ex = await Assert.ThrowsAsync<LlmInvalidResponseException>(() => StructuredLlmRetry.RunAsync<string>(
            (_, _) =>
            {
                calls++;
                throw new LlmInvalidResponseException($"attempt {calls} failed");
            },
            BasePrompt,
            CancellationToken.None,
            logger));

        Assert.Equal(StructuredLlmRetry.MaxAttempts, calls);
        Assert.Equal($"attempt {StructuredLlmRetry.MaxAttempts} failed", ex.Message);
        Assert.Equal(StructuredLlmRetry.MaxAttempts, logger.Lines.Count); // every rejection, including the last, is recorded
    }

    [Fact]
    public async Task TruncatedResponse_IsNotRetried()
    {
        var calls = 0;
        var logger = new RecordingRunLogger();
        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => StructuredLlmRetry.RunAsync<string>(
            (_, _) =>
            {
                calls++;
                throw new LlmInvalidResponseException("truncated", true);
            },
            BasePrompt,
            CancellationToken.None,
            logger));

        Assert.Equal(1, calls); // the same token cap would truncate again — surface the actionable error instead
        Assert.Contains("truncated", Assert.Single(logger.Lines)); // surfaced once with its reason — not silently
    }

    [Fact]
    public async Task TransportException_PropagatesImmediately()
    {
        var calls = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => StructuredLlmRetry.RunAsync<string>(
            (_, _) =>
            {
                calls++;
                throw new HttpRequestException("server unreachable");
            },
            BasePrompt,
            CancellationToken.None));

        Assert.Equal(1, calls);
    }
    /// <summary>Collects log lines in memory (hand-rolled — repo convention, no mocking library).</summary>
    private sealed class RecordingRunLogger : IPipelineRunLogger
    {
        public List<string> Lines { get; } = [];
        public string FilePath => "memory";
        public void Log(string message) => Lines.Add(message);
    }
}