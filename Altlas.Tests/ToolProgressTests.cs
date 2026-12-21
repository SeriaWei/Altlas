using System.Text;
using System.Text.Json;
using Altlas.Core;
using Altlas.Core.Configuration;
using Microsoft.Extensions.AI;

namespace Altlas.Tests;

public class ToolProgressTests
{
    [Fact]
    public void ChatCompletionsDeltasCountPayloadLines()
    {
        var events = new List<ToolProgressInfo>();
        var parser = new ToolProgressSseParser(events.Add);

        Feed(parser, ChatDelta(
            index: 0,
            name: "EditFile",
            arguments: "{\"path\":\"src/a.cs\",\"newString\":\"one\\ntwo"));

        Assert.Contains(events, e => e.ToolName == "EditFile" && e.Path == "src/a.cs" && e.Lines == 2);

        Feed(parser, ChatDelta(index: 0, name: null, arguments: "\\nthree\"}"));
        Done(parser);

        var last = events[^1];
        Assert.Equal("EditFile", last.ToolName);
        Assert.Equal("src/a.cs", last.Path);
        Assert.Equal(3, last.Lines);
        Assert.True(last.Completed);
    }

    [Fact]
    public void EscapeSplitAcrossDeltasIsCounted()
    {
        var events = new List<ToolProgressInfo>();
        var parser = new ToolProgressSseParser(events.Add);

        Feed(parser, ChatDelta(
            index: 0,
            name: "EditFile",
            arguments: "{\"path\":\"a.txt\",\"newString\":\"a\\"));

        Assert.DoesNotContain(events, e => e.Lines > 1);

        Feed(parser, ChatDelta(index: 0, name: null, arguments: "nb\"}"));

        Done(parser);

        Assert.Contains(events, e => e.Lines == 2 && e.Completed);
    }

    [Fact]
    public void PathIsReadFromALargeSingleDelta()
    {
        var events = new List<ToolProgressInfo>();
        var parser = new ToolProgressSseParser(events.Add);

        // Some providers stream the whole arguments object at once, so the first lookup
        // already sees a payload far past the path-scan window.
        var payload = "x".PadRight(20_000, 'y');

        Feed(parser, ChatDelta(
            index: 0,
            name: "WriteFile",
            arguments: "{\"path\":\"a.txt\",\"content\":\"" + payload + "\"}"));

        Done(parser);

        var last = events[^1];
        Assert.Equal("a.txt", last.Path);
        Assert.True(last.Completed);
    }

    [Fact]
    public void PathIsFoundEvenWhenItArrivesAfterALargePayload()
    {
        var events = new List<ToolProgressInfo>();
        var parser = new ToolProgressSseParser(events.Add);

        // The model does not have to emit "path" first: a big payload ahead of it must not
        // leave the call without a name (and therefore without a counter).
        Feed(parser, ChatDelta(
            index: 0,
            name: "EditFile",
            arguments: "{\"newString\":\"" + new string('x', 20_000) + "\","));

        Assert.All(events, e => Assert.Null(e.Path));

        Feed(parser, ChatDelta(index: 0, name: null, arguments: "\"path\":\"GIT-CHANGES.md\"}"));

        Assert.Equal("GIT-CHANGES.md", events[^1].Path);
    }

    [Fact]
    public void ProgressSamplesCarryTheCallIdentity()
    {
        var events = new List<ToolProgressInfo>();
        var parser = new ToolProgressSseParser(events.Add);

        Feed(parser, ChatDelta(index: 0, name: "EditFile", arguments: "{\"path\":\"a.txt\","));

        Assert.All(events, e => Assert.EndsWith(":chat:0", e.CallId));
    }

    [Fact]
    public void CallIdentityIsUniquePerResponse()
    {
        var first = new List<ToolProgressInfo>();
        var second = new List<ToolProgressInfo>();

        Feed(new ToolProgressSseParser(first.Add),
            ChatDelta(index: 0, name: "WriteFile", arguments: "{\"path\":\"a.txt\","));
        Feed(new ToolProgressSseParser(second.Add),
            ChatDelta(index: 0, name: "WriteFile", arguments: "{\"path\":\"a.txt\","));

        // Both responses number the call 0; the identity must still tell them apart.
        Assert.NotEqual(first[^1].CallId, second[^1].CallId);
    }

    [Fact]
    public void NonFileToolIsIgnored()
    {
        var events = new List<ToolProgressInfo>();
        var parser = new ToolProgressSseParser(events.Add);

        Feed(parser, ChatDelta(index: 0, name: "ReadFile", arguments: "{\"path\":\"a.txt\"}"));

        Assert.Empty(events);
    }

    [Fact]
    public void WriteFileContentIsCounted()
    {
        var events = new List<ToolProgressInfo>();
        var parser = new ToolProgressSseParser(events.Add);

        Feed(parser, ChatDelta(
            index: 0,
            name: "WriteFile",
            arguments: "{\"path\":\"a.txt\",\"content\":\"line1\\nline2\\nline3\"}"));

        Done(parser);

        var last = events[^1];
        Assert.Equal("WriteFile", last.ToolName);
        Assert.Equal("a.txt", last.Path);
        Assert.Equal(3, last.Lines);
        Assert.True(last.Completed);
    }

    [Fact]
    public void ResponsesApiArgumentsDeltaIsCounted()
    {
        var events = new List<ToolProgressInfo>();
        var parser = new ToolProgressSseParser(events.Add);

        Feed(parser, Sse(
            "event: response.output_item.added",
            "data: " + JsonSerializer.Serialize(new
            {
                type = "response.output_item.added",
                item = new { type = "function_call", id = "fc_1", name = "FilePatch", arguments = string.Empty },
            })));

        Feed(parser, Sse(
            "event: response.function_call_arguments.delta",
            "data: " + JsonSerializer.Serialize(new
            {
                type = "response.function_call_arguments.delta",
                item_id = "fc_1",
                delta = "{\"path\":\"a.txt\",\"newContent\":\"one\\ntwo",
            })));

        Assert.Contains(events, e => e.Path == "a.txt" && e.Lines == 2);

        Feed(parser, Sse(
            "event: response.function_call_arguments.delta",
            "data: " + JsonSerializer.Serialize(new
            {
                type = "response.function_call_arguments.delta",
                item_id = "fc_1",
                delta = "\\nthree\"}",
            })));

        Feed(parser, Sse(
            "event: response.function_call_arguments.done",
            "data: " + JsonSerializer.Serialize(new
            {
                type = "response.function_call_arguments.done",
                item_id = "fc_1",
            })));

        var last = events[^1];
        Assert.Equal("FilePatch", last.ToolName);
        Assert.Equal(3, last.Lines);
        Assert.True(last.Completed);
    }

    [Fact]
    public async Task PolicyReportsProgressFromRealStreamingHttp()
    {
        var events = new List<ToolProgressInfo>();

        var body =
            ChatDelta(0, "EditFile", "{\"path\":\"src/a.cs\",\"newString\":\"one\\ntwo", id: "call_1") +
            ChatDelta(0, null, "\\nthree\"}") +
            "data: [DONE]\n\n";

        using var endpoint = new FakeOpenAiEndpoint(0, string.Empty, string.Empty)
        {
            Streaming = true,
            StreamingBody = body,
        };
        endpoint.Start();

        var provider = new ProviderConfig
        {
            BaseUrl = endpoint.Url,
            ApiKey = "test",
            Api = "openai-completions",
        };
        var model = new ModelEntry { Id = "test-model" };

        var client = ChatClientFactory.CreateChatClient(
            provider,
            model,
            maxRetries: 0,
            onToolProgress: events.Add);

        await foreach (var _ in client.GetStreamingResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "edit the file") }))
        {
        }

        Assert.Contains(events, e => e.ToolName == "EditFile" && e.Path == "src/a.cs" && e.Lines == 2);
        Assert.Equal(3, events[^1].Lines);
    }

    [Fact]
    public async Task ProgressPolicyDoesNotBufferStreamingThinking()
    {
        var withoutPolicy = await TimeToFirstUpdate(observeProgress: false);
        var withPolicy = await TimeToFirstUpdate(observeProgress: true);

        // The server sends its first reasoning delta immediately, then waits a full second
        // before the next event. A buffering policy would push both readings past that wait.
        Assert.True(
            withoutPolicy < TimeSpan.FromMilliseconds(700),
            $"streaming without the policy waited {withoutPolicy} for the first update");
        Assert.True(
            withPolicy < TimeSpan.FromMilliseconds(700),
            $"streaming with the policy waited {withPolicy} for the first update");
    }

    private static async Task<TimeSpan> TimeToFirstUpdate(bool observeProgress)
    {
        var reasoning1 = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { index = 0, delta = new { reasoning_content = "think-1" }, finish_reason = (string?)null },
            },
        });
        var reasoning2 = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { index = 0, delta = new { reasoning_content = "think-2" }, finish_reason = (string?)null },
            },
        });

        var body =
            $"data: {reasoning1}\n\n" +
            $"data: {reasoning2}\n\n" +
            "data: [DONE]\n\n";

        using var endpoint = new FakeOpenAiEndpoint(0, string.Empty, string.Empty)
        {
            Streaming = true,
            StreamingBody = body,
            StreamingEventDelayMs = 1000,
        };
        endpoint.Start();

        var provider = new ProviderConfig
        {
            BaseUrl = endpoint.Url,
            ApiKey = "test",
            Api = "openai-completions",
        };
        var model = new ModelEntry { Id = "test-model" };

        var client = ChatClientFactory.CreateChatClient(
            provider,
            model,
            maxRetries: 0,
            onToolProgress: observeProgress ? _ => { } : null);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        await foreach (var update in client.GetStreamingResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "think") }))
        {
            if (update.Contents is { Count: > 0 })
                return stopwatch.Elapsed;
        }

        return stopwatch.Elapsed;
    }

    private static void Feed(ToolProgressSseParser parser, string sse) =>
        parser.Feed(Encoding.UTF8.GetBytes(sse));

    /// <summary>Ends the stream the way a real response does.</summary>
    private static void Done(ToolProgressSseParser parser) => Feed(parser, "data: [DONE]\n\n");

    private static string ChatDelta(int index, string? name, string? arguments, string? id = null)
    {
        var payload = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new
                            {
                                index,
                                id,
                                function = new { name, arguments },
                            },
                        },
                    },
                },
            },
        });

        return Sse("data: " + payload);
    }

    private static string Sse(params string[] lines) =>
        string.Join('\n', lines) + "\n\n";
}
