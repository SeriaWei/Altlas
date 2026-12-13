using System.Runtime.CompilerServices;
using System.Text.Json;
using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Covers recovery of tool calls that a provider returned as text - the model's raw markup
/// detokenized into the content field - instead of a structured tool call.
///
/// The markup is assembled from pieces below because a literal closing tag in this file
/// would be indistinguishable from the tags this agent uses for its own tool calls.
/// </summary>
public class TextToolCallParserTests
{
    /// <summary>The fullwidth vertical line (U+FF5C) providers put in place of the token's pipe.</summary>
    internal const string Bar = "｜";

    internal static readonly string Open = "<" + Bar + "DSML" + Bar;
    internal static readonly string Close = "</" + Bar + "DSML" + Bar;

    internal static string Calls(string body) => $"{Open} calls>\n{body}\n{Close} calls>";

    internal static string Invoke(string name, string parameters = "") =>
        $"{Open} invoke name=\"{name}\">\n{parameters}{Close} invoke>";

    internal static string Parameter(string name, string value, bool literal = true) =>
        $"{Open} parameter name=\"{name}\" string=\"{(literal ? "true" : "false")}\">{value}{Close} parameter>\n";

    private static Dictionary<string, JsonElement> Tools()
    {
        var readFile = AIFunctionFactory.Create(
            (string path, int offset, int limit) => "content",
            "ReadFile");
        var writeFile = AIFunctionFactory.Create(
            (string path, string content) => "ok",
            "WriteFile");

        return new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [readFile.Name] = readFile.JsonSchema,
            [writeFile.Name] = writeFile.JsonSchema,
        };
    }

    [Fact]
    public void Parse_RecoversCallAndKeepsTheProse()
    {
        var text =
            "让我确认 `List()` 的文件匹配模式：\n\n" +
            Calls(Invoke(
                "ReadFile",
                Parameter("limit", "30", literal: false) +
                Parameter("offset", "272", literal: false) +
                Parameter("path", "Altlas.Core/SessionStore.cs")));

        var result = TextToolCallParser.Parse(text, Tools());

        var call = Assert.Single(result.Calls);
        Assert.Equal("ReadFile", call.Name);
        Assert.Equal("让我确认 `List()` 的文件匹配模式：", result.Text);
        Assert.DoesNotContain("DSML", result.Text);

        // Values are typed from the tool's schema, so "30" reaches an int parameter as a number.
        Assert.Equal(30L, call.Arguments!["limit"]);
        Assert.Equal(272L, call.Arguments!["offset"]);
        Assert.Equal("Altlas.Core/SessionStore.cs", call.Arguments!["path"]);
        Assert.Equal(text.Length, result.Consumed);
    }

    [Fact]
    public void Parse_AcceptsAsciiPipeSpelling()
    {
        const string ascii = "|DSML|";
        var text =
            $"<{ascii} calls>\n" +
            $"<{ascii} invoke name=\"ReadFile\">\n" +
            $"<{ascii} parameter name=\"path\" string=\"true\">a.cs</{ascii} parameter>\n" +
            $"</{ascii} invoke>\n" +
            $"</{ascii} calls>";

        var result = TextToolCallParser.Parse(text, Tools());

        Assert.Equal("a.cs", Assert.Single(result.Calls).Arguments!["path"]);
        Assert.Equal(string.Empty, result.Text);
    }

    [Fact]
    public void Parse_UnknownToolIsLeftAsText()
    {
        var text = Invoke("NotOffered", Parameter("a", "b"));

        var result = TextToolCallParser.Parse(text, Tools());

        Assert.Empty(result.Calls);
        Assert.Equal(text, result.Text);
        Assert.Equal(0, result.Consumed);
    }

    [Fact]
    public void Parse_ProseMentioningInvokeIsLeftAlone()
    {
        const string text = "Use <invoke name=\"ReadFile\"> to call the tool.";
        var result = TextToolCallParser.Parse(text, Tools());
        Assert.Empty(result.Calls);
        Assert.Equal(text, result.Text);
    }

    [Fact]
    public void Parse_KeepsMultiLineParameterValue()
    {
        var text = Invoke(
            "WriteFile",
            Parameter("path", "a.cs") +
            Parameter("content", "line 1\nline 2\n\nline 4"));

        var result = TextToolCallParser.Parse(text, Tools());

        Assert.Equal("line 1\nline 2\n\nline 4", Assert.Single(result.Calls).Arguments!["content"]);
    }

    [Fact]
    public void Parse_LiteralStringFlagBeatsTheSchemaType()
    {
        var text = Invoke("ReadFile", Parameter("limit", "30"));

        var result = TextToolCallParser.Parse(text, Tools());

        Assert.Equal("30", Assert.Single(result.Calls).Arguments!["limit"]);
    }

    [Fact]
    public void Parse_StripsXmlEscapes()
    {
        var text = Invoke("ReadFile", Parameter("path", "a&amp;b.cs"));

        var result = TextToolCallParser.Parse(text, Tools());

        Assert.Equal("a&b.cs", Assert.Single(result.Calls).Arguments!["path"]);
    }

    [Fact]
    public void Parse_HandlesTwoInvokesInOneWrapper()
    {
        var text = Calls(
            Invoke("ReadFile", Parameter("path", "a.cs")) + "\n" +
            Invoke("ReadFile", Parameter("path", "b.cs")));

        var result = TextToolCallParser.Parse(text, Tools());

        Assert.Equal(2, result.Calls.Count);
        Assert.Equal("a.cs", result.Calls[0].Arguments!["path"]);
        Assert.Equal("b.cs", result.Calls[1].Arguments!["path"]);
        Assert.Equal(string.Empty, result.Text);
    }

    [Fact]
    public void Parse_KeepsTheAnswerThatFollowsTheBlock()
    {
        var text = Invoke("ReadFile", Parameter("path", "a.cs")) + "\nDone.";

        var result = TextToolCallParser.Parse(text, Tools());

        Assert.Single(result.Calls);
        Assert.Equal("Done.", result.Text);
    }

    [Theory]
    [InlineData("plain text")]
    [InlineData("a < b and c > d")]
    [InlineData("")]
    public void Parse_LeavesOrdinaryTextUntouched(string text)
    {
        var result = TextToolCallParser.Parse(text, Tools());
        Assert.Empty(result.Calls);
        Assert.Equal(text, result.Text);
    }

    [Fact]
    public void SafeTextLength_HoldsBackOnlyAPartialMarker()
    {
        Assert.Equal(5, TextToolCallParser.SafeTextLength("hello<"));
        Assert.Equal(5, TextToolCallParser.SafeTextLength("hello<" + Bar + "DSM"));
        Assert.Equal(11, TextToolCallParser.SafeTextLength("hello world"));
        Assert.Equal(11, TextToolCallParser.SafeTextLength("hello a < b"));
    }

    [Fact]
    public void SafeTextLength_HoldsBackAStartedTag()
    {
        // Once the start of a tag is complete, everything after it waits for the block.
        Assert.Equal(2, TextToolCallParser.SafeTextLength("hi" + Open + " invoke name=\"ReadFile\">"));
    }
}

/// <summary>
/// The recovered call must run through the agent loop like a real one: executed, recorded,
/// and followed by the answer instead of ending the turn.
/// </summary>
public class TextToolCallChatClientTests
{
    private static readonly string Markup =
        "\n\n" + TextToolCallParserTests.Calls(
            TextToolCallParserTests.Invoke("ReadFile",
                TextToolCallParserTests.Parameter("path", "a.cs") +
                TextToolCallParserTests.Parameter("offset", "7", literal: false) +
                TextToolCallParserTests.Parameter("limit", "9", literal: false)));

    [Fact]
    public async Task Streaming_TurnsMarkupIntoACallAndKeepsTheProse()
    {
        var client = new TextToolCallChatClient(new ChunkedChatClient("让我确认一下：" + Markup));
        var options = new ChatOptions { Tools = [ReadFile()] };

        var text = new List<string>();
        var calls = new List<FunctionCallContent>();

        await foreach (var update in client.GetStreamingResponseAsync([], options))
        {
            foreach (var content in update.Contents)
            {
                if (content is TextContent chunk)
                    text.Add(chunk.Text);
                else if (content is FunctionCallContent recovered)
                    calls.Add(recovered);
            }
        }

        Assert.Equal("让我确认一下：", string.Concat(text).TrimEnd());

        var call = Assert.Single(calls);
        Assert.Equal("ReadFile", call.Name);
        Assert.Equal("a.cs", call.Arguments!["path"]);
        Assert.Equal(7L, call.Arguments!["offset"]);
        Assert.Equal(9L, call.Arguments!["limit"]);
    }

    [Fact]
    public async Task Streaming_OrdinaryAnswerStillArrivesChunkByChunk()
    {
        var client = new TextToolCallChatClient(new ChunkedChatClient("Hello world"));
        var options = new ChatOptions { Tools = [ReadFile()] };

        var chunks = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([], options))
        {
            foreach (var content in update.Contents)
            {
                if (content is TextContent chunk)
                    chunks.Add(chunk.Text);
            }
        }

        Assert.True(chunks.Count > 1, "text must not be buffered when there is no markup");
        Assert.Equal("Hello world", string.Concat(chunks));
    }

    [Fact]
    public async Task Streaming_UnclosedMarkupIsEmittedAsText()
    {
        var client = new TextToolCallChatClient(
            new ChunkedChatClient("hi" + TextToolCallParserTests.Open + " invoke name=\"ReadFile\">"));
        var options = new ChatOptions { Tools = [ReadFile()] };

        var text = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([], options))
        {
            foreach (var content in update.Contents)
            {
                if (content is TextContent chunk)
                    text.Add(chunk.Text);
            }
        }

        Assert.Contains("invoke", string.Concat(text));
    }

    [Fact]
    public async Task NonStreaming_TurnsMarkupIntoACall()
    {
        var client = new TextToolCallChatClient(new ChunkedChatClient("让我确认：" + Markup));
        var options = new ChatOptions { Tools = [ReadFile()] };

        var response = await client.GetResponseAsync([], options);

        var message = Assert.Single(response.Messages);
        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        Assert.Equal(7L, call.Arguments!["offset"]);
        Assert.Equal("让我确认：", message.Text);
    }

    [Fact]
    public async Task RequestsWithoutToolsPassThrough()
    {
        var client = new TextToolCallChatClient(new ChunkedChatClient(Markup));

        var response = await client.GetResponseAsync([], new ChatOptions());

        var message = Assert.Single(response.Messages);
        Assert.Empty(message.Contents.OfType<FunctionCallContent>());
        Assert.Contains("invoke", message.Text);
    }

    [Fact]
    public async Task Streaming_UpdatesWithoutContentsPassThrough()
    {
        var client = new TextToolCallChatClient(new FinishOnlyChatClient());
        var options = new ChatOptions { Tools = [ReadFile()] };

        var updates = 0;
        await foreach (var update in client.GetStreamingResponseAsync([], options))
        {
            updates++;
            Assert.Equal(ChatFinishReason.Stop, update.FinishReason);
        }

        Assert.Equal(1, updates);
    }

    private static AIFunction ReadFile() =>
        AIFunctionFactory.Create((string path, int offset, int limit) => "content", "ReadFile");

    /// <summary>Emits a single update that carries only a finish reason.</summary>
    private sealed class FinishOnlyChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = ChatFinishReason.Stop };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>Streams its answer in three-character chunks, like a real provider.</summary>
    private sealed class ChunkedChatClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < text.Length; i += 3)
                yield return new ChatResponseUpdate(ChatRole.Assistant, text.Substring(i, Math.Min(3, text.Length - i)));

            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}

/// <summary>
/// Engine-level coverage: a turn whose model answer carries tool-call markup must execute
/// the call, keep the prose, and continue to the final answer.
/// </summary>
public class TextToolCallAgentTests
{
    [Fact]
    public async Task RunTurnAsync_ExecutesRecoveredCallAndFinishesTheTurn()
    {
        var calls = new List<(string Path, int Offset, int Limit)>();
        var readFile = AIFunctionFactory.Create(
            (string path, int offset, int limit) =>
            {
                calls.Add((path, offset, limit));
                return "file content";
            },
            "ReadFile");

        var markup = "\n\n" + TextToolCallParserTests.Calls(
            TextToolCallParserTests.Invoke("ReadFile",
                TextToolCallParserTests.Parameter("path", "a.cs") +
                TextToolCallParserTests.Parameter("offset", "7", literal: false) +
                TextToolCallParserTests.Parameter("limit", "9", literal: false)));

        var session = new SessionManager();
        var engine = new AgentEngine(
            new ScriptedChatClient("let me look" + markup, "the file says: file content"),
            session,
            new List<ToolRegistration> { new(readFile, null) });

        var result = await engine.RunTurnAsync("read a.cs");

        Assert.Equal(("a.cs", 7, 9), Assert.Single(calls));
        Assert.Equal(1, result.ToolCalls);

        // The turn text collects every round, so the prose stays and the answer is appended.
        Assert.EndsWith("the file says: file content", result.Text);

        // The markup must not survive into the visible answer.
        Assert.DoesNotContain("DSML", result.Text);
        Assert.DoesNotContain(session.Transcript, e =>
            e.Kind == TranscriptEventKind.Assistant && e.Text.Contains("invoke"));

        var history = session.OriginalHistory.ToList();
        var call = Assert.Single(history.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.Equal("ReadFile", call.Name);
        Assert.Equal(7L, call.Arguments!["offset"]);

        var toolIndex = history.FindIndex(m => m.Role == ChatRole.Tool);
        Assert.Contains(history[toolIndex].Contents,
            c => c is FunctionResultContent r && r.CallId == call.CallId);
        Assert.Equal("the file says: file content", history[^1].Text);
    }

    [Fact]
    public async Task RunTurnAsync_PlainAnswerIsNotAffected()
    {
        var engine = new AgentEngine(
            new ScriptedChatClient("plain answer"),
            new SessionManager(),
            new List<ToolRegistration>
            {
                new(AIFunctionFactory.Create((string path) => "content", "ReadFile"), null),
            });

        var result = await engine.RunTurnAsync("hi");

        Assert.Equal("plain answer", result.Text);
        Assert.Equal(0, result.ToolCalls);
    }

    /// <summary>Answers with the scripted texts, one per model request.</summary>
    private sealed class ScriptedChatClient(params string[] answers) : IChatClient
    {
        private int _requests;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Next())));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, Next());
            await Task.CompletedTask;
        }

        private string Next() => answers[Math.Min(_requests++, answers.Length - 1)];

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
