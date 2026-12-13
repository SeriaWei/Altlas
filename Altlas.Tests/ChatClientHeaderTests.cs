using Altlas.Core;
using Altlas.Core.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Custom HTTP headers configured on a provider (or model) must reach the wire on
/// <em>both</em> request paths. Normal conversation is streamed, so a header that is
/// only injected into the non-streaming path is silently never sent — the provider
/// answers 401/403 and nothing in the app hints at why.
/// </summary>
public class ChatClientHeaderTests
{
    private const string OkBody =
        """{"id":"1","object":"chat.completion","created":0,"model":"test","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""";

    private const string CustomHeader = "X-Altlas-Probe";

    private static ProviderConfig Provider(string url) => new()
    {
        BaseUrl = url,
        ApiKey = "test",
        Headers = { [CustomHeader] = "stream-safe" },
    };

    private static IChatClient Client(FakeOpenAiEndpoint server, bool streaming) => ChatClientFactory.CreateChatClient(
        Provider(server.Url),
        new ModelEntry { Id = "test-model" },
        maxRetries: 0,
        baseDelay: TimeSpan.FromMilliseconds(1));

    [Fact]
    public async Task NonStreamingRequest_SendsConfiguredHeaders()
    {
        using var server = new FakeOpenAiEndpoint(0, "", OkBody);
        server.Start();

        await Client(server, streaming: false).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        AssertHeaderWasSent(server);
    }

    [Fact]
    public async Task StreamingRequest_SendsConfiguredHeaders()
    {
        using var server = new FakeOpenAiEndpoint(0, "", OkBody) { Streaming = true };
        server.Start();

        await foreach (var _ in Client(server, streaming: true)
            .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            // Drain the stream so the HTTP request is fully issued.
        }

        AssertHeaderWasSent(server);
    }

    [Fact]
    public async Task ModelHeader_OverridesProviderHeader()
    {
        using var server = new FakeOpenAiEndpoint(0, "", OkBody);
        server.Start();

        var provider = Provider(server.Url);
        provider.Models.Add(new ModelEntry
        {
            Id = "test-model",
            Headers = new Dictionary<string, string> { [CustomHeader] = "model-wins" },
        });

        var client = ChatClientFactory.CreateChatClient(
            provider,
            provider.Models[0],
            maxRetries: 0);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("model-wins", server.LastRequestHeaders![CustomHeader]);
    }

    private static void AssertHeaderWasSent(FakeOpenAiEndpoint server)
    {
        var headers = server.LastRequestHeaders;
        Assert.NotNull(headers);
        Assert.True(
            headers!.TryGetValue(CustomHeader, out var value),
            $"Expected '{CustomHeader}' on the request; got: {string.Join(", ", headers.Keys)}");
        Assert.Equal("stream-safe", value);
    }
}
