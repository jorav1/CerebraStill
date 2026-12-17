using System.Text;
using CerebraStill.Models;
using CerebraStill.Services.Pipeline.Abstractions;

namespace CerebraStill.Services.Llm;

/// <summary>
/// Retries a structured LLM call when the response fails to parse or validate. Local models produce
/// "almost valid" output often enough (a missing field, a malformed value) that one bad response should
/// not abort a whole book run; each retry appends the rejection reason to the user prompt so the model
/// can correct itself. Truncated responses are not retried — the same token cap would truncate again.
/// Every rejection and truncation is recorded in the run log (when provided), with the caller's
/// context, so a run that appears stalled stays diagnosable.
/// </summary>
public static class StructuredLlmRetry
{
    /// <summary>Total attempts per call: the initial attempt plus two corrective retries.</summary>
    public const int MaxAttempts = 3;

    public static async Task<T> RunAsync<T>(
        Func<Prompt, CancellationToken, Task<T>> call,
        Prompt prompt,
        CancellationToken cancellationToken,
        IPipelineRunLogger? log = null,
        string? context = null,
        string? correction = null)
    {
        var current = prompt;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call(current, cancellationToken);
            }
            catch (LlmInvalidResponseException ex)
            {
                // Rejections are recorded so a stalled run stays diagnosable: the reason names the
                // offending field or parse error with its full inner-exception chain, never book content.
                var reason = DescribeException(ex);
                var where = context is null ? "" : $" [{context}]";

                if (ex.IsTruncated)
                {
                    // The same token cap would truncate again — surface the actionable error instead.
                    log?.Log($"LLM response truncated{where}: {reason}");
                    throw;
                }

                log?.Log($"LLM response rejected (attempt {attempt}/{MaxAttempts}){where}: {reason}");
                if (attempt == MaxAttempts)
                    throw; // the caller records the failure; the last rejection is already in the log
                current = WithCorrection(prompt, reason, correction);
            }
        }
    }

    private static Prompt WithCorrection(Prompt prompt, string reason, string? correction) => prompt with
    {
        // Free-text stages (e.g. output generation) pass their own correction; the JSON-field default
        // would confuse them. The rejection reason always leads — it names the actual problem.
        UserPrompt = $"{prompt.UserPrompt}\n\nYour previous response was rejected: {reason}\n{correction ?? "Respond again with a valid response that includes every required field."}",
    };

    /// <summary>The exception's message chain without the stack trace — inner-exception messages
    /// (e.g. the JSON path and position from a parse failure) are the diagnostic payload; the stack
    /// only names serializer internals.</summary>
    private static string DescribeException(Exception ex)
    {
        var description = new StringBuilder(ex.Message);
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            description.Append(" ---> ").Append(inner.Message);
        return description.ToString();
    }
}