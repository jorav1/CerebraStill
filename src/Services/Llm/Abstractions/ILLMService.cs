using CerebraStill.Models;

namespace CerebraStill.Services.Llm.Abstractions;

/// <summary>
/// Provider-agnostic local LLM abstraction (issue: Implement Local LLM Infrastructure).
/// The application depends on this interface only — no direct LM Studio or provider coupling.
/// Implementations communicate over HTTP with an OpenAI-compatible server.
/// </summary>
/// <remarks>
/// Error contract: HTTP failures throw <see cref="HttpRequestException"/>; cancellation and timeout
/// throw <see cref="OperationCanceledException"/>; malformed or unparseable responses throw
/// <see cref="LlmInvalidResponseException"/>. No other exception types are part of the contract.
/// </remarks>
public interface ILLMService
{
    /// <summary>
    /// Sends a chat-completion request and returns the assistant text plus metadata-only diagnostics
    /// (model, duration, token usage when the server reports it).
    /// </summary>
    /// <exception cref="HttpRequestException">The server returned a non-success HTTP status.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled, or the configured timeout elapsed.</exception>
    /// <exception cref="LlmInvalidResponseException">The response body was malformed or had an unusable shape.</exception>
    Task<LlmCompletionResult> CompleteAsync(Prompt prompt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests JSON-mode output and deserializes the assistant's reply into <typeparamref name="T"/>.
    /// Callers never parse JSON themselves.
    /// </summary>
    /// <typeparam name="T">Target type for the structured payload.</typeparam>
    /// <exception cref="HttpRequestException">The server returned a non-success HTTP status.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled, or the configured timeout elapsed.</exception>
    /// <exception cref="LlmInvalidResponseException">The model output was not valid JSON for <typeparamref name="T"/>.</exception>
    Task<T> GenerateStructuredAsync<T>(Prompt prompt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams the assistant's reply as content deltas over server-sent events (stream: true).
    /// shortcut: token usage is not surfaced in streaming mode — most compatible servers only send it, if at all, in a final chunk.
    /// </summary>
    /// <exception cref="HttpRequestException">The server returned a non-success HTTP status.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled, or the configured timeout elapsed.</exception>
    /// <remarks>
    /// Unparseable SSE chunks are skipped rather than failing the stream; the sequence ends at <c>data: [DONE]</c>
    /// or end of response. Exceptions surface on enumeration, not on the call itself.
    /// </remarks>
    IAsyncEnumerable<string> StreamChatAsync(Prompt prompt, CancellationToken cancellationToken = default);
}