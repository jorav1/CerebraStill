namespace CerebraStill.Models;

/// <summary>
/// A prompt sent to the LLM (issue: Implement Local LLM Infrastructure).
/// PromptVersion exists so prompts can become versionable later; no version store is built yet.
/// </summary>
/// <param name="SystemPrompt">Optional system-role instruction; null omits the system message.</param>
/// <param name="UserPrompt">The user-role message.</param>
/// <param name="PromptVersion">Identifier of the prompt template revision that produced this prompt.</param>
public sealed record Prompt(string? SystemPrompt, string UserPrompt, string PromptVersion = "1.0")
{
    /// <summary>
    /// Optional images for vision-capable models (issue: Figure Information Pipeline, phase 2). When non-empty,
    /// the user message is sent as content parts (text + image_url data: URLs); text-only prompts keep the
    /// plain string shape byte-identical.
    /// </summary>
    public IReadOnlyList<PromptImage>? Images { get; init; }
}

/// <summary>One image attached to a <see cref="Prompt"/> (issue: Figure Information Pipeline, phase 2).</summary>
/// <param name="MimeType">IANA media type used in the data: URL, e.g. image/png.</param>
/// <param name="Data">The encoded image bytes.</param>
public sealed record PromptImage(string MimeType, byte[] Data);