using System.Net;

namespace CerebraStill.Tests;

/// <summary>
/// Hand-rolled stub HTTP handler for the LLM tests (issue: Implement Local LLM Infrastructure).
/// The test project has no mocking library, so this records requests and returns canned responses
/// or delays/cancels on demand — same zero-extra-dependency style as the rest of the suite.
/// </summary>
public sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

    /// <summary>Every request the service sent, in order.</summary>
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Body of the most recent request, or null if it had no content.</summary>
    public string? LastRequestBody { get; private set; }

    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
        _responder = responder;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        LastRequestBody = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);
        return await _responder(request, cancellationToken);
    }

    /// <summary>Canned JSON response with the given status.</summary>
    public static StubHttpMessageHandler RespondWith(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        }));

    /// <summary>Responds only after the request token is cancelled (used for timeout/cancellation tests).</summary>
    public static StubHttpMessageHandler DelayUntilCancelled(TimeSpan delay) =>
        new(async (_, ct) =>
        {
            await Task.Delay(delay, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
}