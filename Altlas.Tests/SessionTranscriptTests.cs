using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

public class SessionTranscriptTests : IDisposable
{
    private readonly TempDirectory _directory;

    public SessionTranscriptTests()
    {
        _directory = TempDirectory.Create();
    }

    [Fact]
    public void Save_Then_Load_RestoresRichMessagesAndTranscript()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();

        session.AddUserMessage("find the token code");
        session.AppendThinking("I should search the codebase.");
        session.AppendAssistantText("Let me search.");
        session.AddAssistantMessage("Let me search.");

        var arguments = new Dictionary<string, object?> { ["pattern"] = "token" };
        session.AddToolCalls(
            new[] { new FunctionCallContent("call_1", "Grep", arguments) },
            new[] { "call_1" });
        session.RecordToolCall(new ToolCallInfo("Grep", "pattern=token", arguments));
        session.RecordToolResult(new ToolResultInfo(
            "Grep", "2 matches", "src/token.cs:12", TimeSpan.FromMilliseconds(37), ToolOutcome.Success));
        session.AddToolResults(new[] { "src/token.cs:12" }, new[] { "call_1" });
        session.FinishTurn();

        var id = store.Save(session, "rich-session");
        var loaded = store.Load(id);

        Assert.NotNull(loaded);

        var assistant = Assert.Single(loaded!.OriginalHistory,
            m => m.Role == ChatRole.Assistant && m.Contents.Any(c => c is FunctionCallContent));
        Assert.Contains(assistant.Contents, c => c is FunctionCallContent call && call.Name == "Grep");

        var tool = Assert.Single(loaded.OriginalHistory,
            m => m.Role == ChatRole.Tool && m.Contents.Any(c => c is FunctionResultContent));
        Assert.Contains(tool.Contents, c => c is FunctionResultContent);

        Assert.Contains(loaded.Transcript, e =>
            e.Kind == TranscriptEventKind.Thinking &&
            e.Text.Contains("search the codebase"));
        Assert.Contains(loaded.Transcript, e =>
            e.Kind == TranscriptEventKind.Assistant && e.Text == "Let me search.");
        Assert.Contains(loaded.Transcript, e =>
            e.Kind == TranscriptEventKind.ToolCall &&
            e.ToolName == "Grep" &&
            e.Text.Contains("pattern=token"));
        Assert.Contains(loaded.Transcript, e =>
            e.Kind == TranscriptEventKind.ToolResult &&
            e.ToolName == "Grep" &&
            e.Summary == "2 matches" &&
            e.ElapsedMilliseconds == 37 &&
            e.Outcome == ToolOutcome.Success);
    }

    [Fact]
    public void StreamedText_IsRecordedOnce_AndThinkingClosesBeforeAnswer()
    {
        var session = new SessionManager();

        session.AddUserMessage("q");
        session.AppendThinking("think");
        session.AppendAssistantText("Hel");
        session.AppendAssistantText("lo");
        session.AddAssistantMessage("Hello");
        session.FinishTurn();

        Assert.Equal(
            new[]
            {
                TranscriptEventKind.User,
                TranscriptEventKind.Thinking,
                TranscriptEventKind.Assistant,
            },
            session.Transcript.Select(e => e.Kind).ToArray());

        var assistant = Assert.Single(
            session.Transcript, e => e.Kind == TranscriptEventKind.Assistant);
        Assert.Equal("Hello", assistant.Text);
    }

    [Fact]
    public void List_DoesNotCountTranscriptEventsAsMessages()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("hello");
        session.AddAssistantMessage("hi");
        session.FinishTurn();

        store.Save(session, "counted");

        var info = Assert.Single(store.List());
        Assert.Equal(2, info.MessageCount);
        Assert.Equal("hello", info.Title);
    }

    public void Dispose() => _directory.Dispose();
}
