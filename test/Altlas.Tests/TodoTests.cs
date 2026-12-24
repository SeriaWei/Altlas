using System.Text.Json;
using System.Runtime.CompilerServices;
using Altlas.Cli;
using Altlas.Core;
using Altlas.Tools;
using Altlas.Ui;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// The todo list is the plan the agent keeps while it works: the tools that edit it, the
/// invariants they enforce, and what the model gets back.
/// </summary>
public class TodoListTests
{
    [Fact]
    public void Add_AssignsIdsInOrder_AndReportsThem()
    {
        var list = new TodoList();

        var result = list.Add([new TodoInput("Read the parser"), new TodoInput("Write the test")]);

        Assert.Equal(["1", "2"], result.Added.Select(i => i.Id));
        Assert.All(result.Added, item => Assert.Equal(TodoStatus.Pending, item.Status));
        Assert.Equal(2, result.Snapshot.Total);
        Assert.Equal(2, result.Snapshot.Pending);
    }

    [Fact]
    public void Add_SkipsBlankAndDuplicateTasks_WithoutFailing()
    {
        var list = new TodoList();
        list.Add([new TodoInput("Fix the bug")]);

        var result = list.Add([new TodoInput("  "), new TodoInput("fix the BUG")]);

        Assert.Empty(result.Added);
        Assert.Equal(2, result.Skipped.Count);
        Assert.Single(result.Snapshot.Items);
    }

    [Fact]
    public void Update_ByTextAndById_ChangesStatus()
    {
        var list = new TodoList();
        list.Add([new TodoInput("Read the file"), new TodoInput("Edit the file")]);

        Assert.True(list.TryUpdate("Read the file", TodoStatus.Completed, null, null, out var byText, out _));
        Assert.Equal(TodoStatus.Completed, byText.Status);

        Assert.True(list.TryUpdate("2", TodoStatus.Completed, null, null, out var byId, out _));
        Assert.Equal("Edit the file", byId.Content);

        var snapshot = list.Snapshot;
        Assert.Equal(2, snapshot.Completed);
        Assert.True(snapshot.AllCompleted);
        Assert.Equal("2/2", snapshot.Progress);
    }

    [Fact]
    public void Update_InProgress_KeepsExactlyOneCurrentItem()
    {
        var list = new TodoList();
        list.Add([new TodoInput("One"), new TodoInput("Two")]);

        list.TryUpdate("1", TodoStatus.InProgress, null, null, out _, out _);
        list.TryUpdate("2", TodoStatus.InProgress, null, null, out _, out _);

        var snapshot = list.Snapshot;
        Assert.Equal(1, snapshot.InProgress);
        Assert.Equal("2", snapshot.Items.Single(i => i.IsInProgress).Id);
        Assert.Equal(TodoStatus.Pending, snapshot.Items[0].Status);
        Assert.Equal("2", snapshot.Current!.Id);
    }

    [Fact]
    public void Update_UnknownItem_ReturnsAnErrorInsteadOfThrowing()
    {
        var list = new TodoList();
        list.Add([new TodoInput("Only this")]);

        Assert.False(list.TryUpdate("nope", TodoStatus.Completed, null, null, out _, out var error));
        Assert.Contains("No todo matches", error);
        Assert.Contains("1", error);
    }

    [Fact]
    public void Update_AmbiguousText_AsksForTheId()
    {
        var list = new TodoList();
        list.Add([new TodoInput("Same text")]);

        // Ids are unique, so force a duplicate through Replace to exercise the ambiguity path.
        list.Replace([
            new TodoItem("7", "Same text", TodoStatus.Pending),
            new TodoItem("8", "Same text", TodoStatus.Pending),
        ]);

        Assert.False(list.TryUpdate("Same text", TodoStatus.Completed, null, null, out _, out var error));
        Assert.Contains("7", error);
        Assert.Contains("8", error);
    }

    [Fact]
    public void Current_FallsBackToTheFirstOpenItem()
    {
        var list = new TodoList();
        list.Add([new TodoInput("Done already"), new TodoInput("Still open")]);
        list.TryUpdate("1", TodoStatus.Completed, null, null, out _, out _);

        Assert.Equal("Still open", list.Snapshot.Current!.Content);
    }

    [Fact]
    public void Remove_DropsTheItem_AndKeepsTheRestOrdered()
    {
        var list = new TodoList();
        list.Add([new TodoInput("A"), new TodoInput("B"), new TodoInput("C")]);

        Assert.True(list.TryRemove("B", out var removed, out _));
        Assert.Equal("B", removed.Content);
        Assert.Equal(["A", "C"], list.Snapshot.Items.Select(i => i.Content));
    }

    [Fact]
    public void Clear_EmptiesTheList_AndRestartsIds()
    {
        var list = new TodoList();
        list.Add([new TodoInput("A")]);

        var cleared = list.Clear();
        Assert.True(cleared.IsEmpty);

        var added = list.Add([new TodoInput("Fresh")]);
        Assert.Equal("1", added.Added.Single().Id);
    }

    [Fact]
    public void Replace_RestoresIds_AndContinuesNumberingAfterThem()
    {
        var list = new TodoList();

        list.Replace([
            new TodoItem("3", "Restored", TodoStatus.Completed),
            new TodoItem("", "No id given", TodoStatus.InProgress),
        ]);

        var snapshot = list.Snapshot;
        Assert.Equal(2, snapshot.Total);
        Assert.Equal("3", snapshot.Items[0].Id);
        Assert.Equal(TodoStatus.Completed, snapshot.Items[0].Status);

        // The fresh id must not collide with the restored "3".
        var added = list.Add([new TodoInput("New work")]);
        Assert.NotEqual("3", added.Added.Single().Id);
    }

    [Fact]
    public void Changed_FiresWithTheNewSnapshot()
    {
        var list = new TodoList();
        TodoSnapshot? seen = null;
        list.Changed += snapshot => seen = snapshot;

        list.Add([new TodoInput("Watch me")]);

        Assert.NotNull(seen);
        Assert.Equal("Watch me", seen!.Items.Single().Content);
    }

    [Theory]
    [InlineData("completed", TodoStatus.Completed)]
    [InlineData("done", TodoStatus.Completed)]
    [InlineData("in_progress", TodoStatus.InProgress)]
    [InlineData("doing", TodoStatus.InProgress)]
    [InlineData("pending", TodoStatus.Pending)]
    [InlineData("todo", TodoStatus.Pending)]
    public void TryParseStatus_AcceptsSynonyms(string text, TodoStatus expected)
    {
        Assert.True(TodoDisplay.TryParseStatus(text, out var status));
        Assert.Equal(expected, status);
    }

    [Fact]
    public void TryParseStatus_RejectsNonsense()
    {
        Assert.False(TodoDisplay.TryParseStatus("banana", out _));
        Assert.False(TodoDisplay.TryParseStatus(null, out _));
    }

    [Fact]
    public void Live_ShowsProgressAndTheCurrentTask()
    {
        var list = new TodoList();
        list.Add([new TodoInput("First", "Doing the first"), new TodoInput("Second")]);
        list.TryUpdate("1", TodoStatus.InProgress, null, null, out _, out _);

        var live = TodoDisplay.Live(list.Snapshot);

        Assert.NotNull(live);
        Assert.Contains("0/2", live);
        Assert.Contains("Doing the first", live);

        list.TryUpdate("1", TodoStatus.Completed, null, null, out _, out _);
        list.TryUpdate("2", TodoStatus.Completed, null, null, out _, out _);
        Assert.Contains("done", TodoDisplay.Live(list.Snapshot));
    }

    [Fact]
    public void Live_IsNullWhenThereIsNoPlan()
    {
        Assert.Null(TodoDisplay.Live(new TodoList().Snapshot));
    }
}

/// <summary>The model-facing tools, including what they hand back.</summary>
public class TodoToolTests
{
    private static (TodoWriteTool Write, TodoUpdateTool Update, TodoListTool List, TodoList Store) Create()
    {
        var list = new TodoList();
        return (new TodoWriteTool(() => list), new TodoUpdateTool(() => list),
            new TodoListTool(() => list), list);
    }

    [Fact]
    public void Write_ReplacesTheWholePlan_AndReturnsTheChecklist()
    {
        var (write, _, _, list) = Create();

        var result = write.Write([
            new TodoWriteItem { Content = "Read the code", Status = "in_progress", ActiveForm = "Reading the code" },
            new TodoWriteItem { Content = "Change it" },
        ]);

        Assert.Equal(2, list.Snapshot.Total);
        Assert.Equal(TodoStatus.InProgress, list.Snapshot.Items[0].Status);
        Assert.Contains("[~] 1. Read the code", result);
        Assert.Contains("[ ] 2. Change it", result);
        Assert.Contains("In progress: 1. Read the code", result);
    }

    [Fact]
    public void Write_KeepsIdsForUnchangedItems()
    {
        var (write, _, _, list) = Create();
        write.Write([new TodoWriteItem { Content = "Keep me" }]);
        var firstId = list.Snapshot.Items[0].Id;

        write.Write([new TodoWriteItem { Content = "Keep me", Status = "completed" }]);

        Assert.Equal(firstId, list.Snapshot.Items[0].Id);
        Assert.Equal(TodoStatus.Completed, list.Snapshot.Items[0].Status);
    }

    [Fact]
    public void Write_AllowsOnlyOneInProgressItem_AndSaysSo()
    {
        var (write, _, _, list) = Create();

        var result = write.Write([
            new TodoWriteItem { Content = "First", Status = "in_progress" },
            new TodoWriteItem { Content = "Second", Status = "in_progress" },
        ]);

        Assert.Equal(1, list.Snapshot.InProgress);
        Assert.Contains("was not the first in_progress item", result);
    }

    [Fact]
    public void Write_UnknownStatus_FallsBackToPending()
    {
        var (write, _, _, list) = Create();

        var result = write.Write([new TodoWriteItem { Content = "Task", Status = "someday" }]);

        Assert.Equal(TodoStatus.Pending, list.Snapshot.Items[0].Status);
        Assert.Contains("unknown status", result);
    }

    [Fact]
    public void Write_EmptyArray_ClearsTheList()
    {
        var (write, _, _, list) = Create();
        write.Write([new TodoWriteItem { Content = "Old" }]);

        var result = write.Write([]);

        Assert.True(list.Snapshot.IsEmpty);
        Assert.Contains("cleared", result);
    }

    [Fact]
    public void Update_MarksCompleted_AndReportsEveryTodoDone()
    {
        var (write, update, _, list) = Create();
        write.Write([new TodoWriteItem { Content = "Only one" }]);

        var result = update.Update("1", status: "completed");

        Assert.Equal(TodoStatus.Completed, list.Snapshot.Items[0].Status);
        Assert.Contains("Every todo is completed", result);
    }

    [Fact]
    public void Update_WithoutAChange_IsAnError()
    {
        var (write, update, _, _) = Create();
        write.Write([new TodoWriteItem { Content = "Something" }]);

        var result = update.Update("1");

        Assert.StartsWith("[ERROR]", result);
    }

    [Fact]
    public void Update_UnknownStatus_IsAnError()
    {
        var (write, update, _, _) = Create();
        write.Write([new TodoWriteItem { Content = "Something" }]);

        var result = update.Update("1", status: "nonsense");

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("pending, in_progress, or completed", result);
    }

    [Fact]
    public void Add_AppendsWithoutTouchingExistingItems()
    {
        var list = new TodoList();
        var write = new TodoWriteTool(() => list);
        var add = new TodoAddTool(() => list);
        write.Write([new TodoWriteItem { Content = "Existing", Status = "completed" }]);

        var result = add.Add([new TodoAddItem { Content = "New work" }]);

        Assert.Equal(2, list.Snapshot.Total);
        Assert.Equal(TodoStatus.Completed, list.Snapshot.Items[0].Status);
        Assert.Contains("Added 1 todo", result);
    }

    [Fact]
    public void Add_DuplicateOnly_ReturnsAnError()
    {
        var list = new TodoList();
        new TodoWriteTool(() => list).Write([new TodoWriteItem { Content = "Known" }]);
        var add = new TodoAddTool(() => list);

        var result = add.Add([new TodoAddItem { Content = "known" }]);

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("already on the list", result);
    }

    [Fact]
    public void List_ShowsThePlanAndWhatIsStillOpen()
    {
        var (write, update, list, _) = Create();
        write.Write([
            new TodoWriteItem { Content = "One" },
            new TodoWriteItem { Content = "Two" },
        ]);
        update.Update("1", status: "completed");

        var result = list.ListTodos();

        Assert.Contains("1/2 completed", result);
        Assert.Contains("Still open (1): 2. Two", result);
    }

    [Fact]
    public void List_EmptyPlan_SaysSo()
    {
        var (_, _, list, _) = Create();

        Assert.Contains("empty", list.ListTodos());
    }

    [Fact]
    public void Remove_And_Clear_ReportWhatTheyDid()
    {
        var list = new TodoList();
        new TodoWriteTool(() => list).Write([
            new TodoWriteItem { Content = "One" },
            new TodoWriteItem { Content = "Two" },
        ]);

        var remove = new TodoRemoveTool(() => list);
        var clear = new TodoClearTool(() => list);

        Assert.Contains("Removed 1", remove.Remove("1"));
        Assert.Contains("cleared", clear.Clear());
        Assert.True(list.Snapshot.IsEmpty);
    }

    [Fact]
    public void ToolsResolveTheListPerCall_SoASwappedSessionIsFollowed()
    {
        var first = new TodoList();
        var second = new TodoList();
        var current = first;

        var write = new TodoWriteTool(() => current);
        write.Write([new TodoWriteItem { Content = "In the first session" }]);
        Assert.Single(first.Snapshot.Items);

        // A resume / /clear swaps the session, and with it the list the tools edit.
        current = second;
        write.Write([new TodoWriteItem { Content = "In the second session" }]);

        Assert.Single(first.Snapshot.Items);
        Assert.Single(second.Snapshot.Items);
    }

    [Fact]
    public void FormatCall_ShowsTheItemCount_NotTheWholePlan()
    {
        var list = new TodoList();
        var write = new TodoWriteTool(() => list);

        using var json = JsonDocument.Parse("""
            [{"content":"a","status":"pending"},{"content":"b","status":"pending"}]
            """);
        var args = new ToolCallArguments(new Dictionary<string, object?>
        {
            ["todos"] = json.RootElement.Clone(),
        });

        Assert.Equal("2 items", write.FormatCall(args));
    }

    [Fact]
    public void FormatCall_Update_ShowsTheTargetAndStatus()
    {
        var list = new TodoList();
        var update = new TodoUpdateTool(() => list);

        var args = new ToolCallArguments(new Dictionary<string, object?>
        {
            ["todo"] = "3",
            ["status"] = "completed",
        });

        Assert.Equal("3 → completed", update.FormatCall(args));
    }

    [Fact]
    public void FormatResult_KeepsErrorsWhole_AndCollapsesSuccessToTheHeader()
    {
        var list = new TodoList();
        var update = new TodoUpdateTool(() => list);

        Assert.Equal("[ERROR] boom", update.FormatResult("[ERROR] boom"));

        var summary = update.FormatResult("Marked 1 completed.\nTodo list (1/1 completed):\n[x] 1. One");
        Assert.Equal("Marked 1 completed.", summary);
    }
}

/// <summary>The CLI must show the plan without being asked, and /todo must edit it.</summary>
public class TodoPresentationTests
{
    [Fact]
    public void ToolResult_TodoTool_PrintsThePlan()
    {
        var list = new TodoList();
        list.Add([new TodoInput("Read it"), new TodoInput("Change it")]);

        var writer = new StringWriter();
        var observer = new RendererToolObserver(
            new SpectreRenderer(ConsoleCapabilities.Plain, writer),
            () => list);

        observer.OnResult(new ToolResultInfo(
            "TodoWrite",
            "Added 2 todos.",
            "Todo list (0/2 completed):\n[ ] 1. Read it\n[ ] 2. Change it",
            TimeSpan.FromMilliseconds(3),
            ToolOutcome.Success,
            new ToolCapabilities { IsTodoList = true }));

        var text = Ansi.Strip(writer.ToString());

        Assert.Contains("Todo", text);
        Assert.Contains("Read it", text);
        Assert.Contains("Change it", text);
        Assert.Contains("0/2 completed", text);
    }

    [Fact]
    public void ToolResult_NonTodoTool_DoesNotPrintThePlan()
    {
        var list = new TodoList();
        list.Add([new TodoInput("Read it")]);

        var writer = new StringWriter();
        var observer = new RendererToolObserver(
            new SpectreRenderer(ConsoleCapabilities.Plain, writer),
            () => list);

        observer.OnResult(new ToolResultInfo(
            "ReadFile", "a.cs", "a.cs", TimeSpan.FromMilliseconds(1), ToolOutcome.Success));

        Assert.DoesNotContain("Todo list", writer.ToString());
    }

    [Fact]
    public void Renderer_DrawsEachItemWithItsMarker()
    {
        var list = new TodoList();
        list.Add([new TodoInput("Pending one"), new TodoInput("Running one"), new TodoInput("Done one")]);
        list.TryUpdate("2", TodoStatus.InProgress, null, null, out _, out _);
        list.TryUpdate("3", TodoStatus.Completed, null, null, out _, out _);

        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(ConsoleCapabilities.Plain, writer);

        renderer.TodoList(list.Snapshot, detailed: true);
        renderer.Flush();

        var text = Ansi.Strip(writer.ToString());

        Assert.Contains("[ ] 1. Pending one", text);
        Assert.Contains("[~] 2. Running one", text);
        Assert.Contains("[x] 3. Done one", text);
    }

    [Fact]
    public void Renderer_QuietRefresh_OnlySpeaksWhenThePlanIsDone()
    {
        var list = new TodoList();
        list.Add([new TodoInput("Still open")]);

        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(ConsoleCapabilities.Plain, writer);

        renderer.TodoList(list.Snapshot, detailed: false);
        renderer.Flush();
        Assert.Equal(string.Empty, writer.ToString());

        list.TryUpdate("1", TodoStatus.Completed, null, null, out _, out _);
        renderer.TodoList(list.Snapshot, detailed: false);
        renderer.Flush();
        Assert.Contains("1/1 completed", Ansi.Strip(writer.ToString()));
    }

    [Fact]
    public void HistoryRenderer_ShowsThePlanWhenASessionIsResumed()
    {
        var session = new SessionManager();
        session.Todos.Add([new TodoInput("Carried over")]);
        session.AppendHistory([new ChatMessage(ChatRole.User, "hi")]);

        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(ConsoleCapabilities.Plain, writer);
        renderer.RenderSession(session);
        renderer.Flush();

        Assert.Contains("Carried over", Ansi.Strip(writer.ToString()));
    }
}

/// <summary>
/// End to end: a model that calls the todo tools must end up with the plan in the
/// session's list, with the checklist coming back as the tool result.
/// </summary>
public class TodoEngineTests
{
    [Fact]
    public async Task RunTurn_WriteThenUpdate_DrivesTheSessionPlan()
    {
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools(Path.GetTempPath(), todos: () => session.Todos);
        var engine = new AgentEngine(new TodoCallingChatClient(), session, tools);

        await engine.RunTurnAsync("plan this out");

        var snapshot = session.Todos.Snapshot;
        Assert.Equal(2, snapshot.Total);
        Assert.Equal("Read the parser", snapshot.Items[0].Content);
        Assert.Equal(TodoStatus.Completed, snapshot.Items[0].Status);
        Assert.Equal(TodoStatus.InProgress, snapshot.Items[1].Status);

        // The model must have seen the plan, not just a success message.
        var results = session.OriginalHistory
            .SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>()
            .Select(result => result.Result?.ToString() ?? string.Empty)
            .ToList();

        Assert.Contains(results, text => text.Contains("Read the parser") && text.Contains("[x]"));
        Assert.Contains(results, text => text.Contains("In progress: 2. Write the test"));
    }

    /// <summary>Declares a plan, then starts its second item.</summary>
    private sealed class TodoCallingChatClient : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            _calls++;

            if (_calls == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("call_1", "TodoWrite", new Dictionary<string, object?>
                    {
                        ["todos"] = new[]
                        {
                            new Dictionary<string, object?> { ["content"] = "Read the parser", ["status"] = "pending" },
                            new Dictionary<string, object?> { ["content"] = "Write the test", ["status"] = "pending" },
                        },
                    }),
                ]);
                await Task.Yield();
            }
            else if (_calls == 2)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("call_2", "TodoUpdate", new Dictionary<string, object?>
                    {
                        ["todo"] = "1",
                        ["status"] = "completed",
                    }),
                ]);
                await Task.Yield();
            }
            else if (_calls == 3)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("call_3", "TodoUpdate", new Dictionary<string, object?>
                    {
                        ["todo"] = "2",
                        ["status"] = "in_progress",
                    }),
                ]);
                await Task.Yield();
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "Plan ready.");
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

/// <summary>The plan is part of the session file, so a resume does not lose it.</summary>
public class TodoPersistenceTests : IDisposable
{
    private readonly TempDirectory _directory = TempDirectory.Create();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void AdoptTodosFrom_SharesTheSameListObject()
    {
        var first = new SessionManager();
        first.Todos.Add([new TodoInput("Carried")]);

        var second = new SessionManager();
        second.AdoptTodosFrom(first);

        Assert.Same(first.Todos, second.Todos);
        Assert.Equal("Carried", second.Todos.Snapshot.Items.Single().Content);
    }

    [Fact]
    public void Clear_EmptiesThePlanToo()
    {
        var session = new SessionManager();
        session.Todos.Add([new TodoInput("Something")]);

        session.Clear();

        Assert.True(session.Todos.Snapshot.IsEmpty);
    }

    [Fact]
    public void Save_Then_Load_RestoresThePlan()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AppendHistory([new ChatMessage(ChatRole.User, "plan this")]);
        session.Todos.Replace([
            new TodoItem("1", "Read the parser", TodoStatus.Completed),
            new TodoItem("2", "Write the test", TodoStatus.InProgress, "Writing the test"),
            new TodoItem("3", "Ship it", TodoStatus.Pending),
        ]);

        store.Save(session, "with-todos");
        var loaded = store.LoadWithMetadata("with-todos");

        Assert.NotNull(loaded);
        var items = loaded!.Session.Todos.Snapshot.Items;
        Assert.Equal(3, items.Count);
        Assert.Equal(TodoStatus.Completed, items[0].Status);
        Assert.Equal(TodoStatus.InProgress, items[1].Status);
        Assert.Equal("Writing the test", items[1].ActiveForm);
        Assert.Equal("3", items[2].Id);
    }

    [Fact]
    public void Load_LegacySessionWithoutAPlan_StartsEmpty()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AppendHistory([new ChatMessage(ChatRole.User, "old session")]);

        store.Save(session, "legacy");

        var loaded = store.LoadWithMetadata("legacy");

        Assert.NotNull(loaded);
        Assert.True(loaded!.Session.Todos.Snapshot.IsEmpty);
    }

    [Fact]
    public void SessionListing_DoesNotCountThePlanAsAMessage()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AppendHistory([new ChatMessage(ChatRole.User, "one message")]);
        session.Todos.Add([new TodoInput("A task")]);

        store.Save(session, "counted");
        var info = store.List().Single(s => s.Id == "counted");

        Assert.Equal(1, info.MessageCount);
    }
}
