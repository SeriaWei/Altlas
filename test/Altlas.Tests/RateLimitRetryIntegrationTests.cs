using System.ClientModel;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Host;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// End-to-end coverage for rate-limit handling: a real OpenAI SDK client pointed at a
/// local endpoint that answers HTTP 429 must be retried by <see cref="RetryingChatClient"/>,
/// and every retry must be announced through the callback the front ends render.
/// </summary>
[Collection(ProcessGlobalCollection.Name)]
public class RateLimitRetryIntegrationTests
{
    /// <summary>A valid Chat Completions body, returned once the quota window "resets".</summary>
    private const string OkBody =
        """{"id":"1","object":"chat.completion","created":0,"model":"test","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""";

    /// <summary>Body shaped like the providers that report a quota problem as a 429.</summary>
    private const string QuotaBody =
        """{"error":{"message":"quota_exceeded_error: 8","type":"quota_exceeded_error"}}""";

    private static ProviderConfig Provider(string url) => new()
    {
        BaseUrl = url,
        ApiKey = "test",
    };

    [Fact]
    public async Task Persistent429_IsRetriedAndAnnouncedThenSurfaced()
    {
        using var server = new FakeOpenAiEndpoint(99, QuotaBody, OkBody);
        server.Start();

        var retries = new List<RateLimitRetryInfo>();
        var client = ChatClientFactory.CreateChatClient(
            Provider(server.Url),
            new ModelEntry { Id = "test-model" },
            maxRetries: 2,
            baseDelay: TimeSpan.FromMilliseconds(5),
            onRetry: retries.Add);

        await Assert.ThrowsAsync<ClientResultException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        // One notice per retry, numbered and limited exactly as configured, each carrying
        // the provider's own message so the UI can explain the wait.
        Assert.Equal([1, 2], retries.Select(r => r.Attempt));
        Assert.All(retries, r => Assert.Equal(2, r.MaxRetries));
        Assert.Equal(
            [TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10)],
            retries.Select(r => r.Delay));
        Assert.All(retries, r => Assert.Contains("quota_exceeded_error", r.Detail, StringComparison.Ordinal));

        // The SDK also retries briefly on its own, so at least one HTTP request per attempt.
        Assert.True(server.Requests >= 3, $"expected at least 3 requests, saw {server.Requests}");
    }

    [Fact]
    public async Task RecoversOnceTheProviderStopsRateLimiting()
    {
        // The SDK burns four attempts per request before the 429 reaches our wrapper, so
        // the fifth request is the first retry and it succeeds.
        using var server = new FakeOpenAiEndpoint(4, QuotaBody, OkBody);
        server.Start();

        var retries = new List<RateLimitRetryInfo>();
        var client = ChatClientFactory.CreateChatClient(
            Provider(server.Url),
            new ModelEntry { Id = "test-model" },
            maxRetries: 3,
            baseDelay: TimeSpan.FromMilliseconds(5),
            onRetry: retries.Add);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("ok", response.Text);
        Assert.True(server.Requests >= 5, $"expected at least 5 requests, saw {server.Requests}");
        Assert.NotEmpty(retries);
    }

    [Fact]
    public async Task AgentRuntime_AppliesConfiguredRetryPolicyAndNotices()
    {
        using var server = new FakeOpenAiEndpoint(99, QuotaBody, OkBody);
        server.Start();

        var config = new AppConfig
        {
            DefaultModel = "test:test-model",
            RateLimitMaxRetries = 1,
            RateLimitBaseDelaySeconds = 0.01,
        };
        config.Providers["test"] = new ProviderConfig
        {
            BaseUrl = server.Url,
            ApiKey = "test",
            Models = { new ModelEntry { Id = "test-model" } },
        };

        var retries = new List<RateLimitRetryInfo>();
        using var runtime = new AgentRuntime(
            config,
            new ConfigLocation("test.json", "test"),
            new CredentialResolution([], UserAuthStore.Load("missing-test-auth.json")),
            Path.GetTempPath(),
            onRateLimitRetry: retries.Add);

        await Assert.ThrowsAsync<ClientResultException>(
            () => runtime.ChatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        // The config reaches the client: one retry, at the configured base delay.
        var notice = Assert.Single(retries);
        Assert.Equal(1, notice.Attempt);
        Assert.Equal(1, notice.MaxRetries);
        Assert.Equal(0.01, notice.Delay.TotalSeconds, 3);
        Assert.Contains("quota_exceeded_error", notice.ToNotice(), StringComparison.Ordinal);
    }
}