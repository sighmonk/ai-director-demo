using GdUnit4;
using static GdUnit4.Assertions;
using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ProjectKitchen.Tests.AIDirector;

/// <summary>Captures what the client actually sent, without touching the network.</summary>
public sealed class CapturingHttpHandler : HttpMessageHandler
{
    public string? Uri { get; private set; }
    public string? Authorization { get; private set; }
    public string? UserAgent { get; private set; }
    public string? SessionHeader { get; private set; }
    public System.Collections.Generic.List<string> SessionHeaders { get; } = new();
    public string? Body { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri = request.RequestUri?.ToString();
        Authorization = request.Headers.Authorization?.ToString();
        UserAgent = request.Headers.TryGetValues("User-Agent", out var agents) ? string.Join(",", agents) : null;
        SessionHeader = request.Headers.TryGetValues("x-opencode-session", out var sessions) ? string.Join(",", sessions) : null;
        if (SessionHeader != null) SessionHeaders.Add(SessionHeader);
        Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        const string payload =
            "{\"model\":\"deepseek-v4.1-flash\"," +
            "\"choices\":[{\"message\":{\"content\":\"{\\\"action\\\":\\\"none\\\"}\"}}]," +
            "\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3}}";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
    }
}

/// <summary>
/// OpenCode Go rejects requests without an identifiable user agent and a stable session id, so the
/// client must send both — and must never leak the API key into the request body.
/// </summary>
[TestSuite]
[RequireGodotRuntime]
public partial class LlmClientHeadersTest
{
    private const string ApiKey = "test-key-not-a-secret";

    [TestCase]
    public async Task CompleteAsync_SendsProviderHeaders()
    {
        var handler = new CapturingHttpHandler();
        using var client = new DeepSeekLlmClient(
            ApiKey,
            "https://example.test/openai/v1",
            new HttpClient(handler),
            sessionId: "C-novice-7");

        await client.CompleteAsync(new LlmRequest("deepseek-v4.1-flash", "prompt", 0.0, 64));

        AssertString(handler.Uri).IsEqual("https://example.test/openai/v1/chat/completions");
        AssertString(handler.UserAgent).IsEqual("ai-director-demo/0.1");
        AssertString(handler.SessionHeader).IsEqual("C-novice-7");
        AssertBool(handler.Authorization!.Contains(ApiKey)).IsTrue();
    }

    [TestCase]
    public async Task CompleteAsync_DefaultSessionIdIsStablePerClient()
    {
        var first = new CapturingHttpHandler();
        using (var client = new DeepSeekLlmClient(ApiKey, "https://example.test/v1", new HttpClient(first)))
        {
            await client.CompleteAsync(new LlmRequest("deepseek-v4.1-flash", "one", 0.0, 64));
            await client.CompleteAsync(new LlmRequest("deepseek-v4.1-flash", "two", 0.0, 64));
        }

        AssertBool(string.IsNullOrWhiteSpace(first.SessionHeader)).IsFalse();
        AssertInt(first.SessionHeaders.Count).IsEqual(2);
        AssertString(first.SessionHeaders[1]).IsEqual(first.SessionHeaders[0]);
    }

    [TestCase]
    public async Task CompleteAsync_KeepsTheKeyOutOfTheBody()
    {
        var handler = new CapturingHttpHandler();
        using var client = new DeepSeekLlmClient(ApiKey, "https://example.test/v1", new HttpClient(handler));

        await client.CompleteAsync(new LlmRequest("deepseek-v4.1-flash", "prompt", 0.0, 64));

        AssertBool(handler.Body!.Contains(ApiKey)).IsFalse();
        AssertBool(handler.Body.Contains("deepseek-v4.1-flash")).IsTrue();
    }

    [TestCase]
    public async Task CompleteAsync_ReadsUsageAndModel()
    {
        var handler = new CapturingHttpHandler();
        using var client = new DeepSeekLlmClient(ApiKey, "https://example.test/v1", new HttpClient(handler));

        LlmResponse response = await client.CompleteAsync(new LlmRequest("deepseek-v4.1-flash", "prompt", 0.0, 64));

        AssertInt(response.PromptTokens).IsEqual(7);
        AssertInt(response.CompletionTokens).IsEqual(3);
        AssertString(response.Model).IsEqual("deepseek-v4.1-flash");
    }
}
