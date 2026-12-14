namespace CerebraStill.Models;

/// <summary>
/// Outcome of a single LLM chat-completion call (issue: Implement Local LLM Infrastructure): the assistant
/// text plus metadata-only diagnostics (model, duration, token usage when the server reports it).
/// Prompt and completion content are never written to diagnostics output.
/// </summary>
public sealed record LlmCompletionResult
{
    /// <summary>The assistant's response text (may be empty if the model returned nothing).</summary>
    public required string Content { get; init; }

    /// <summary>The model identifier that served the request.</summary>
    public required string Model { get; init; }

    /// <summary>Wall-clock duration of the request.</summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>Input tokens reported by the server; null when unavailable.</summary>
    public int? PromptTokens { get; init; }

    /// <summary>Output tokens reported by the server; null when unavailable.</summary>
    public int? CompletionTokens { get; init; }

    /// <summary>The prompt template revision that produced the request, for tracing.</summary>
    public string? PromptVersion { get; init; }
}