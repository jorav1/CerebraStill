using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CerebraStill.Models;
using CerebraStill.Services.Llm.Abstractions;

namespace CerebraStill.Services.Llm;

/// <summary>
/// OpenAI-compatible HTTP implementation of <see cref="ILLMService"/> (issue: Implement Local LLM Infrastructure).
/// Talks to LM Studio or any server exposing the standard /chat/completions shape. This is the only class
/// that knows about HTTP or OpenAI request/response shapes.
/// </summary>
public sealed class OpenAICompatibleLLMService : ILLMService
{
    // Field name for the completion-token cap. "max_tokens" is the most broadly compatible choice
    // (LM Studio and most OpenAI-compatible servers accept it); if a target server rejects it,
    // this single constant is the one-line fix (e.g. "max_completion_tokens").
    private const string MaxTokensField = "max_tokens";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true, // LLM JSON casing is not guaranteed to match the target type.
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly LlmSettings _settings;

    public OpenAICompatibleLLMService(IHttpClientFactory httpClientFactory, LlmSettings settings)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
    }

    /// <inheritdoc />
    public async Task<LlmCompletionResult> CompleteAsync(Prompt prompt, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var response = await SendAsync(prompt, stream: false, jsonMode: false, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var (content, promptTokens, completionTokens, _) = ParseCompletion(json);
            stopwatch.Stop();

            var result = new LlmCompletionResult
            {
                Content = content,
                Model = _settings.Model,
                Duration = stopwatch.Elapsed,
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                PromptVersion = prompt.PromptVersion,
            };
            LogDiagnostics(result.Model, result.Duration, result.PromptTokens, result.CompletionTokens, succeeded: true);
            return result;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            LogDiagnostics(_settings.Model, stopwatch.Elapsed, promptTokens: null, completionTokens: null, succeeded: false, ex);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<T> GenerateStructuredAsync<T>(Prompt prompt, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var response = await SendAsync(prompt, stream: false, jsonMode: true, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var (content, promptTokens, completionTokens, finishReason) = ParseCompletion(json);

            // A server that stopped on its token limit produced truncated JSON — say so instead of
            // reporting a generic parse failure (reasoning models can burn the budget before the JSON starts).
            if (finishReason == "length")
                throw new LlmInvalidResponseException(
                    $"The LLM response was truncated at the token limit (finish_reason=length, max_tokens={_settings.MaxTokens}). " +
                    "Raise the max-tokens value in Settings.",
                    isTruncated: true);
            stopwatch.Stop();

            T value;
            try
            {
                var deserialized = StructuredJsonParser.Parse<T>(content, JsonOptions);
                if (deserialized is null)
                    throw new LlmInvalidResponseException($"Structured response could not be deserialized into {typeof(T).Name}.");
                value = deserialized;
            }
            catch (JsonException ex)
            {
                throw new LlmInvalidResponseException($"Structured response is not valid JSON for {typeof(T).Name}.", ex);
            }

            LogDiagnostics(_settings.Model, stopwatch.Elapsed, promptTokens, completionTokens, succeeded: true);
            return value;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            LogDiagnostics(_settings.Model, stopwatch.Elapsed, promptTokens: null, completionTokens: null, succeeded: false, ex);
            throw;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> StreamChatAsync(Prompt prompt, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var succeeded = false;
        try
        {
            using var response = await SendAsync(prompt, stream: true, jsonMode: false, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream);

            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Skip SSE comments/keep-alives and non-data fields defensively.
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                var payload = line["data:".Length..].Trim();
                if (payload.Length == 0)
                    continue;
                if (payload == "[DONE]")
                    yield break;

                string? delta;
                try
                {
                    using var chunk = JsonDocument.Parse(payload);
                    delta = ExtractDeltaContent(chunk.RootElement);
                }
                catch (JsonException)
                {
                    // Unparseable chunk: skip it rather than failing the whole stream.
                    continue;
                }

                if (delta is not null)
                    yield return delta;
            }

            succeeded = true;
        }
        finally
        {
            // Metadata-only diagnostics for streaming (yield rules forbid try/catch here);
            // token usage is not surfaced in streaming mode.
            stopwatch.Stop();
            LogDiagnostics(_settings.Model, stopwatch.Elapsed, promptTokens: null, completionTokens: null, succeeded);
        }
    }

    /// <summary>
    /// Builds and sends the chat-completions request with the configured per-request timeout applied
    /// via a linked cancellation token, so timeout surfaces as OperationCanceledException. The client is
    /// created with an infinite timeout so its own default cap (100 s) cannot fire before this CTS.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(Prompt prompt, bool stream, bool jsonMode, HttpCompletionOption completionOption, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_settings.Timeout);
        timeoutCts.Token.ThrowIfCancellationRequested(); // never touch the network with an already-cancelled token

        var client = _httpClientFactory.CreateClient();
        // The per-request timeout is applied via the linked CTS above; the client's own cap (default
        // 100 s) would fire first and ignore the user-configured timeout. Timeout is per-instance, and
        // the factory hands out a fresh HttpClient per call, so setting it here is safe.
        client.Timeout = Timeout.InfiniteTimeSpan;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_settings.Endpoint.TrimEnd('/')}/chat/completions")
        {
            Content = new StringContent(BuildRequestBody(prompt, stream, jsonMode), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(_settings.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey);

        var response = await client.SendAsync(request, completionOption, timeoutCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            response.Dispose();
            throw new HttpRequestException($"LLM server returned {(int)response.StatusCode} {response.ReasonPhrase}: {Truncate(body)}");
        }
        return response;
    }

    private string BuildRequestBody(Prompt prompt, bool stream, bool jsonMode)
    {
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(prompt.SystemPrompt))
            messages.Add(new { role = "system", content = prompt.SystemPrompt });
        if (prompt.Images is { Count: > 0 })
        {
            // Vision content parts (issue: Figure Information Pipeline, phase 2): text first, then each image
            // as a data: URL. The text-only shape below stays byte-identical when no images are present.
            var parts = new List<object> { new { type = "text", text = prompt.UserPrompt } };
            foreach (var image in prompt.Images)
            {
                parts.Add(new
                {
                    type = "image_url",
                    image_url = new { url = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Data)}" },
                });
            }

            messages.Add(new { role = "user", content = parts });
        }
        else
        {
            messages.Add(new { role = "user", content = prompt.UserPrompt });
        }

        var body = new Dictionary<string, object>
        {
            ["model"] = _settings.Model,
            ["messages"] = messages,
            ["temperature"] = _settings.Temperature,
            [MaxTokensField] = _settings.MaxTokens,
            ["stream"] = stream,
        };
        if (jsonMode)
            body["response_format"] = new { type = "json_object" };

        return JsonSerializer.Serialize(body, JsonOptions);
    }

    /// <summary>Parses a standard chat-completion body; throws LlmInvalidResponseException on malformed shape. FinishReason is null when the server does not report one.</summary>
    private static (string Content, int? PromptTokens, int? CompletionTokens, string? FinishReason) ParseCompletion(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new LlmInvalidResponseException("LLM response body is not valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                throw new LlmInvalidResponseException("LLM response is missing a non-empty 'choices' array.");
            }

            var message = choices[0].TryGetProperty("message", out var m) ? m : default;
            if (message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.String)
            {
                throw new LlmInvalidResponseException("LLM response choice is missing message content.");
            }

            int? promptTokens = null;
            int? completionTokens = null;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.ValueKind == JsonValueKind.Number)
                    promptTokens = pt.GetInt32();
                if (usage.TryGetProperty("completion_tokens", out var ct) && ct.ValueKind == JsonValueKind.Number)
                    completionTokens = ct.GetInt32();
            }

            string? finishReason = null;
            if (choices[0].TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                finishReason = fr.GetString();

            return (content.GetString() ?? string.Empty, promptTokens, completionTokens, finishReason);
        }
    }

    /// <summary>Extracts choices[0].delta.content from an SSE chunk; null when absent.</summary>
    private static string? ExtractDeltaContent(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return null;
        }

        var choice = choices[0];
        if (choice.TryGetProperty("delta", out var delta) &&
            delta.ValueKind == JsonValueKind.Object &&
            delta.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        return null;
    }

    private static string Truncate(string value) => value.Length <= 200 ? value : value[..200] + "...";

    /// <summary>
    /// One metadata-only diagnostics line per call (issue: Implement Local LLM Infrastructure).
    /// Never logs prompt or completion content — only model, duration, token counts, success/failure.
    /// </summary>
    private static void LogDiagnostics(string model, TimeSpan duration, int? promptTokens, int? completionTokens, bool succeeded, Exception? error = null)
    {
        var tokens = promptTokens is null && completionTokens is null
            ? "tokens=n/a"
            : $"tokens=in:{promptTokens?.ToString() ?? "?"}/out:{completionTokens?.ToString() ?? "?"}";
        var outcome = succeeded ? "ok" : error is null ? "failed" : $"failed ({error.GetType().Name}: {error.Message})";
        Debug.WriteLine($"LLM call: model={model}, duration={duration.TotalMilliseconds:F0}ms, {tokens}, {outcome}");
    }
}