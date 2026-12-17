using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using CerebraStill.Models;
using CerebraStill.Services;
using Microsoft.Extensions.Http;
using Xunit;
using CerebraStill.Services.Llm;
using CerebraStill.Services.Llm.Abstractions;

namespace CerebraStill.Tests;

/// <summary>
/// Local LLM infrastructure tests (issue: Implement Local LLM Infrastructure).
/// The service is exercised against a stub HTTP handler — no real server, no database, no shared state,
/// matching the discipline of <see cref="ChunkingTests"/>.
/// </summary>
public sealed class LlmTests
{
    private const string CompletionJson = """
    {"choices":[{"message":{"role":"assistant","content":"Hello from the model"}}],
     "usage":{"prompt_tokens":12,"completion_tokens":7}}
    """;

    private static readonly Prompt TestPrompt = new("You are a test assistant.", "Say hello.", "1.0");

    private static LlmSettings Settings(TimeSpan? timeout = null) => new()
    {
        Endpoint = "http://localhost:1234/v1",
        Model = "test-model",
        Temperature = 0.2,
        MaxTokens = 2048,
        Timeout = timeout ?? TimeSpan.FromSeconds(30),
    };

    private static OpenAICompatibleLLMService CreateService(StubHttpMessageHandler handler, LlmSettings? settings = null) =>
        new(new StubHttpClientFactory(handler), settings ?? Settings());

    private static JsonDocument ParseBody(StubHttpMessageHandler handler) =>
        JsonDocument.Parse(handler.LastRequestBody ?? "{}");

    // ---------- successful response ----------

    [Fact]
    public async Task Complete_SuccessfulResponse_ReturnsContentUsageAndDuration()
    {
        var handler = StubHttpMessageHandler.RespondWith(CompletionJson);
        var service = CreateService(handler);

        var result = await service.CompleteAsync(TestPrompt);

        Assert.Equal("Hello from the model", result.Content);
        Assert.Equal("test-model", result.Model);
        Assert.Equal(12, result.PromptTokens);
        Assert.Equal(7, result.CompletionTokens);
        Assert.Equal("1.0", result.PromptVersion);
        Assert.True(result.Duration > TimeSpan.Zero);

        // The request must carry the configured settings in the OpenAI chat-completions shape.
        using var body = ParseBody(handler);
        Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
        Assert.Equal(0.2, body.RootElement.GetProperty("temperature").GetDouble());
        Assert.Equal(2048, body.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(body.RootElement.GetProperty("stream").GetBoolean());
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("Say hello.", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Complete_MissingUsageSection_ReportsNullTokenCounts()
    {
        var handler = StubHttpMessageHandler.RespondWith("""
        {"choices":[{"message":{"role":"assistant","content":"ok"}}]}
        """);
        var service = CreateService(handler);

        var result = await service.CompleteAsync(TestPrompt);

        Assert.Equal("ok", result.Content);
        Assert.Null(result.PromptTokens);
        Assert.Null(result.CompletionTokens);
    }

    // ---------- invalid JSON / malformed shapes ----------

    [Theory]
    [InlineData("this is not json at all")]                       // unparseable body
    [InlineData("""{"foo":1}""")]                                  // valid JSON, no choices
    [InlineData("""{"choices":[]}""")]                             // empty choices
    [InlineData("""{"choices":[{"message":{}}]}""")]               // choice without content
    public async Task Complete_MalformedResponse_ThrowsLlmInvalidResponse(string body)
    {
        var service = CreateService(StubHttpMessageHandler.RespondWith(body));

        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => service.CompleteAsync(TestPrompt));
    }

    [Fact]
    public async Task GenerateStructured_InvalidJsonContent_ThrowsLlmInvalidResponse()
    {
        // Well-formed envelope, but the model's content is not valid JSON for T.
        var handler = StubHttpMessageHandler.RespondWith("""
        {"choices":[{"message":{"role":"assistant","content":"not json"}}]}
        """);
        var service = CreateService(handler);

        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => service.GenerateStructuredAsync<FactRecord>(TestPrompt));
    }

    [Fact]
    public async Task GenerateStructured_TruncatedAtTokenLimit_ThrowsActionableTruncationError()
    {
        // finish_reason=length means the server hit max_tokens — the JSON is cut mid-stream.
        var handler = StubHttpMessageHandler.RespondWith("""
        {"choices":[{"message":{"role":"assistant","content":"{\"concepts\": [{\"name\": \"Trunc"},"finish_reason":"length"}]}
        """);
        var service = CreateService(handler);

        var ex = await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => service.GenerateStructuredAsync<FactRecord>(TestPrompt));

        Assert.True(ex.IsTruncated);
        Assert.Contains("max_tokens=2048", ex.Message); // names the configured limit so the user knows what to raise
    }

    [Fact]
    public async Task Complete_TruncatedAtTokenLimit_StillReturnsContent()
    {
        // Free-form completion: truncation stays non-fatal (only the structured contract requires complete output).
        var handler = StubHttpMessageHandler.RespondWith("""
        {"choices":[{"message":{"role":"assistant","content":"partial text"},"finish_reason":"length"}]}
        """);
        var service = CreateService(handler);

        var result = await service.CompleteAsync(TestPrompt);

        Assert.Equal("partial text", result.Content);
    }

    // ---------- timeout ----------

    [Fact]
    public async Task Complete_ServerTooSlow_ThrowsOperationCanceled()
    {
        var handler = StubHttpMessageHandler.DelayUntilCancelled(TimeSpan.FromSeconds(30));
        var service = CreateService(handler, Settings(timeout: TimeSpan.FromMilliseconds(150)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CompleteAsync(TestPrompt));
    }

    // ---------- cancellation ----------

    [Fact]
    public async Task Complete_PreCancelledToken_ThrowsOperationCanceledWithoutCallingServer()
    {
        var handler = StubHttpMessageHandler.RespondWith(CompletionJson);
        var service = CreateService(handler);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.CompleteAsync(TestPrompt, cts.Token));
        Assert.Empty(handler.Requests); // the caller's token short-circuits before any HTTP work
    }

    [Fact]
    public async Task Complete_CancelledMidFlight_ThrowsOperationCanceled()
    {
        var handler = StubHttpMessageHandler.DelayUntilCancelled(TimeSpan.FromSeconds(30));
        var service = CreateService(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.CompleteAsync(TestPrompt, cts.Token));
    }

    // ---------- HTTP failure ----------

    [Theory]
    [InlineData(System.Net.HttpStatusCode.BadRequest)]
    [InlineData(System.Net.HttpStatusCode.InternalServerError)]
    public async Task Complete_HttpFailureStatus_ThrowsHttpRequest(System.Net.HttpStatusCode status)
    {
        var service = CreateService(StubHttpMessageHandler.RespondWith("""{"error":"boom"}""", status));

        await Assert.ThrowsAsync<HttpRequestException>(() => service.CompleteAsync(TestPrompt));
    }

    // ---------- structured response parsing ----------

    private sealed record FactRecord(string Title, int Page);

    [Fact]
    public async Task GenerateStructured_ValidJson_MapsToTypedObjectAndRequestsJsonMode()
    {
        var handler = StubHttpMessageHandler.RespondWith("""
        {"choices":[{"message":{"role":"assistant","content":"{\"Title\":\"Chapter One\",\"Page\":3}"}}]}
        """);
        var service = CreateService(handler);

        var fact = await service.GenerateStructuredAsync<FactRecord>(TestPrompt);

        Assert.Equal("Chapter One", fact.Title);
        Assert.Equal(3, fact.Page);

        // Structured calls must ask the server for JSON mode.
        using var body = ParseBody(handler);
        Assert.Equal("json_object", body.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task GenerateStructured_AlmostOkJson_IsRepairedWithoutFailing()
    {
        // Fenced, prose-wrapped, trailing comma — the common local-model malformations, all repaired
        // by StructuredJsonParser before any corrective retry would be needed.
        var handler = StubHttpMessageHandler.RespondWith("""
        {"choices":[{"message":{"role":"assistant","content":"Here you go:\n```json\n{\"Title\": \"Chapter One\", \"Page\": 3,}\n```"}}]}
        """);
        var service = CreateService(handler);

        var fact = await service.GenerateStructuredAsync<FactRecord>(TestPrompt);

        Assert.Equal("Chapter One", fact.Title);
        Assert.Equal(3, fact.Page);
    }

    // ---------- streaming ----------

    [Fact]
    public async Task StreamChat_SseDeltas_YieldsContentUntilDone()
    {
        var sse = string.Join('\n',
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}",
            "",
            ": keep-alive comment",
            "data: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}",
            "",
            "data: [DONE]",
            "");
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream"),
        }));
        var service = CreateService(handler);

        var chunks = new List<string>();
        await foreach (var delta in service.StreamChatAsync(TestPrompt))
            chunks.Add(delta);

        Assert.Equal(["Hel", "lo"], chunks);

        using var body = ParseBody(handler);
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task ConfiguredTimeoutAboveTheDefault_IsNotCappedByTheHttpClient()
    {
        // Regression: the HttpClient's default 100 s cap fired before the per-request timeout CTS, so
        // any configured timeout above 100 s was silently ignored. SendAsync must leave the client
        // timeout-free and let the CTS govern.
        var handler = StubHttpMessageHandler.RespondWith(CompletionJson);
        var factory = new StubHttpClientFactory(handler);
        var service = new OpenAICompatibleLLMService(factory, Settings(TimeSpan.FromSeconds(3000)));

        await service.CompleteAsync(TestPrompt);

        Assert.Equal(Timeout.InfiniteTimeSpan, factory.Client.Timeout);
    }

    [Fact]
    public async Task ConfiguredTimeout_CancelsAStalledRequest()
    {
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct); // observe the token like a real socket would
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(CompletionJson) };
        });
        var service = CreateService(handler, Settings(TimeSpan.FromMilliseconds(100)));

        await Assert.ThrowsAsync<TaskCanceledException>(() => service.GenerateStructuredAsync<FactRecord>(TestPrompt));
    }

    // ---------- vision content parts (issue: Figure Information Pipeline, phase 2) ----------

    [Fact]
    public async Task Complete_WithImages_SendsTextAndImageContentParts()
    {
        var handler = StubHttpMessageHandler.RespondWith(CompletionJson);
        var service = CreateService(handler);
        var bytes = new byte[] { 1, 2, 3 };
        var prompt = new Prompt("sys", "Describe.", "1.0") { Images = [new PromptImage("image/png", bytes)] };

        await service.CompleteAsync(prompt);

        using var doc = ParseBody(handler);
        var content = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, content.ValueKind);
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Equal("Describe.", content[0].GetProperty("text").GetString());
        Assert.Equal("image_url", content[1].GetProperty("type").GetString());
        var url = content[1].GetProperty("image_url").GetProperty("url").GetString();
        Assert.Equal($"data:image/png;base64,{Convert.ToBase64String(bytes)}", url);
    }

    [Fact]
    public async Task Complete_WithoutImages_KeepsTheStringContentShape()
    {
        var handler = StubHttpMessageHandler.RespondWith(CompletionJson);
        var service = CreateService(handler);

        await service.CompleteAsync(TestPrompt);

        using var doc = ParseBody(handler);
        var content = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(JsonValueKind.String, content.ValueKind); // text-only runs stay byte-identical.
    }

    /// <summary>Minimal IHttpClientFactory over a stub handler — the test project has no mocking library.</summary>
    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;

        public StubHttpClientFactory(HttpMessageHandler handler) => _client = new HttpClient(handler);

        /// <summary>The client the service receives — lets tests assert its configuration.</summary>
        public HttpClient Client => _client;

        public HttpClient CreateClient(string name) => _client;
    }
    // ---------- DI registration ----------

    [Fact]
    public void AddCerebraStill_RegistersResolvableIllmService()
    {
        // The composition root used by App.axaml.cs must yield a working ILLMService.
        var services = new ServiceCollection().AddCerebraStill();
        using var provider = services.BuildServiceProvider();

        var llmService = provider.GetRequiredService<ILLMService>();
        Assert.IsType<OpenAICompatibleLLMService>(llmService);
        Assert.NotNull(provider.GetRequiredService<LlmSettings>());
    }
}