using System.Net;
using System.Text;
using Altlas.Core;
using Altlas.Core.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// End-to-end checks that reasoning/thinking content is surfaced by the real client
/// pipeline built in ChatClientFactory: both OpenAI's "reasoning_content" (mapped
/// natively by the M.E.AI adapter) and non-standard names like SenseNova's "reasoning"
/// (recovered by ThinkingRevealChatClient from the raw response's JSON patch).
/// </summary>
public class ThinkingPipelineTests : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _prefix;

    /// <summary>Field name the mock endpoint uses for thinking text.</summary>
    private string _reasoningField = "reasoning";

    private string? _lastRequestBody;

    public ThinkingPipelineTests()
    {
        _prefix = $"http://127.0.0.1:{GetFreePort()}/";
        _listener.Prefixes.Add(_prefix);
        _listener.Start();
        _ = Task.Run(ServeLoopAsync);
    }

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task ServeLoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }

            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            _lastRequestBody = await reader.ReadToEndAsync();

            var isStream = _lastRequestBody.Contains("\"stream\":true") ||
                           _lastRequestBody.Contains("\"stream\": true");
            var body = isStream ? BuildSse() : BuildJson();
            var bytes = Encoding.UTF8.GetBytes(body);
            ctx.Response.ContentType = isStream ? "text/event-stream" : "application/json";
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    }

    /// <summary>
    /// SSE stream in the style of OpenAI-compatible endpoints: thinking arrives as
    /// delta.&lt;reasoningField&gt;, answer as delta.content.
    /// </summary>
    private string BuildSse() => string.Concat(
        $"data: {{\"choices\":[{{\"delta\":{{\"role\":\"assistant\",\"{_reasoningField}\":\"Let me think\"}},\"index\":0}}]}}\n\n",
        $"data: {{\"choices\":[{{\"delta\":{{\"{_reasoningField}\":\" step by step\"}},\"index\":0}}]}}\n\n",
        "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"},\"index\":0}]}\n\n",
        "data: {\"choices\":[{\"delta\":{\"content\":\" world\"},\"index\":0}]}\n\n",
        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\",\"index\":0}]}\n\n",
        "data: [DONE]\n\n");

    private string BuildJson() =>
        "{\"id\":\"chatcmpl-1\",\"object\":\"chat.completion\",\"created\":0,"
        + "\"model\":\"test-reasoning-model\","
        + "\"choices\":[{\"index\":0,\"finish_reason\":\"stop\","
        + $"\"message\":{{\"role\":\"assistant\",\"{_reasoningField}\":\"Let me think step by step\","
        + "\"content\":\"Hello world\"}}],"
        + "\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2,\"total_tokens\":3}}";

    private ProviderConfig MakeProvider() => new()
    {
        BaseUrl = _prefix.TrimEnd('/'),
        ApiKey = "test-key",
    };

    private ModelEntry MakeModel() => new()
    {
        Id = "test-reasoning-model",
        Reasoning = true,
    };

    [Theory]
    [InlineData("reasoning")]        // SenseNova-style field
    [InlineData("thinking")]         // Ollama-style field, covered by defaults
    [InlineData("reasoning_content")] // OpenAI convention, mapped natively by the adapter
    public async Task Streaming_NonStandardReasoningField_IsSurfacedAsThinking(string field)
    {
        _reasoningField = field;
        var inner = ChatClientFactory.CreateChatClient(MakeProvider(), MakeModel());
        var thoughts = new List<string>();
        var client = new ThinkingRevealChatClient(inner, thoughts.Add);

        var text = new StringBuilder();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")]))
        {
            if (update.Text is { } t) text.Append(t);
        }

        Assert.Equal("Hello world", text.ToString());
        Assert.Equal("Let me think step by step", string.Concat(thoughts));
    }

    [Theory]
    [InlineData("reasoning")]
    [InlineData("thinking")]
    [InlineData("reasoning_content")]
    public async Task NonStreaming_NonStandardReasoningField_IsSurfacedAsThinking(string field)
    {
        _reasoningField = field;
        var inner = ChatClientFactory.CreateChatClient(MakeProvider(), MakeModel());
        var thoughts = new List<string>();
        var client = new ThinkingRevealChatClient(inner, thoughts.Add);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("Hello world", response.Text);
        Assert.Equal("Let me think step by step", string.Concat(thoughts));
    }

    [Fact]
    public async Task ExtraReasoningField_FromConfig_IsSurfacedAsThinking()
    {
        _reasoningField = "thoughts"; // not in the default list
        var inner = ChatClientFactory.CreateChatClient(MakeProvider(), MakeModel());
        var thoughts = new List<string>();
        var client = new ThinkingRevealChatClient(inner, thoughts.Add, ["thoughts"]);

        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")]))
        {
            // drain
        }

        Assert.Equal("Let me think step by step", string.Concat(thoughts));
    }

    [Fact]
    public async Task UnknownReasoningField_IsNotSurfaced()
    {
        _reasoningField = "braindump"; // not a known thinking field
        var inner = ChatClientFactory.CreateChatClient(MakeProvider(), MakeModel());
        var thoughts = new List<string>();
        var client = new ThinkingRevealChatClient(inner, thoughts.Add);

        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")]))
        {
            // drain
        }

        Assert.Empty(thoughts);
    }

    [Fact]
    public async Task Streaming_WithReasoningEffort_SendsEffortToEndpoint()
    {
        var inner = ChatClientFactory.CreateChatClient(MakeProvider(), MakeModel());
        var client = new ThinkingRevealChatClient(inner, _ => { });

        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")],
                           new ChatOptions
                           {
                               Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High },
                           }))
        {
            // drain
        }

        Assert.NotNull(_lastRequestBody);
        Assert.Contains("reasoning_effort", _lastRequestBody!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("high", _lastRequestBody!, StringComparison.OrdinalIgnoreCase);
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Close();
        await Task.CompletedTask;
    }
}