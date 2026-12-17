namespace CerebraStill.Services.Llm;

/// <summary>
/// Thrown when an LLM server responds in a shape the client cannot use (issue: Implement Local LLM Infrastructure):
/// malformed body, missing choices, or structured output that fails to parse into the requested type.
/// HTTP failures use <see cref="HttpRequestException"/> and cancellation/timeout use
/// <see cref="OperationCanceledException"/> — no broader hierarchy is introduced.
/// </summary>
public sealed class LlmInvalidResponseException : Exception
{
    public LlmInvalidResponseException(string message) : base(message)
    {
    }

    public LlmInvalidResponseException(string message, Exception inner) : base(message, inner)
    {
    }

    /// <summary>True when the server stopped on its own token limit (finish_reason=length) rather than the response being malformed.</summary>
    public bool IsTruncated { get; }

    public LlmInvalidResponseException(string message, bool isTruncated) : base(message)
    {
        IsTruncated = isTruncated;
    }
}