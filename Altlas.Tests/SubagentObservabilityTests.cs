using Altlas.Core;
using Altlas.Core.Subagents;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Tests for the subagent observability and control layer added on top of the manager:
/// live event emission, the display transcript, the steering inbox, mid-run help
/// requests, resume, and the tools that expose them (MessageSubagent, NotifyParent).
/// </summary>
public class SubagentObservabilityTests
{
    private static SubagentDefinition Def(string name = "test", int maxTurns = SubagentRunner.DefaultMaxTurns) => new()
    {
        Name = name,
        Description = "test agent",
        MaxTurns = maxTurns,
        MaxResultChars = SubagentRunner.DefaultMaxResultChars,
    };

    private static SubagentTask NewTask(string id = "sub_0001", int maxTurns = SubagentRunner.DefaultMaxTurns)
        => new(id, Def(maxTurns: maxTurns), "the task");

    // ---------------------------------------------------------------- live events

    [Fact]
    public void Task_EmitsTextAndToolEvents_AndRecordsTranscript()
    {
        var task = NewTask();
        var events = new List<SubagentEvent>();
        task.LiveEvent += events.Add;

        task.EmitTextDelta("hello ");
        task.EmitTextDelta("world");
        task.EmitToolCall(new ToolCallInfo("Bash", "cmd=ls"));
        task.EmitToolResult(new ToolResultInfo("Bash", "ok", "file.txt", TimeSpan.FromMilliseconds(5), ToolOutcome.Success));
        task.FlushTranscript();

        Assert.Contains(events, e => e is SubagentEvent.TextDelta);
        Assert.Contains(events, e => e is SubagentEvent.ToolCallStarted tcs && tcs.ToolName == "Bash");
        Assert.Contains(events, e => e is SubagentEvent.ToolCallCompleted);
        Assert.Contains(events, e => e is SubagentEvent.ActivityChanged);

        // Streamed text coalesces into one assistant entry; the tool call and result are recorded.
        Assert.Contains(task.Transcript, e => e.Kind == TranscriptEventKind.Assistant && e.Text == "hello world");
        Assert.Contains(task.Transcript, e => e.Kind == TranscriptEventKind.ToolCall && e.ToolName == "Bash");
        Assert.Contains(task.Transcript, e => e.Kind == TranscriptEventKind.ToolResult && e.ToolName == "Bash");
    }

    [Fact]
    public void Task_RaisesStateChangedOnTerminalTransitions()
    {
        var task = NewTask();
        var states = new List<SubagentState>();
        task.LiveEvent += e =>
        {
            if (e is SubagentEvent.StateChanged s)
                states.Add(s.To);
        };

        task.MarkRunning();
        task.MarkCompleted(new SubagentResult("test", "done", 1, 0, TimeSpan.Zero, false, false));

        Assert.Equal(new[] { SubagentState.Running, SubagentState.Completed }, states);
        Assert.True(task.IsTerminal);
    }

    [Fact]
    public void Task_SuppressesEventsAfterTerminalState()
    {
        var task = NewTask();
        task.MarkRunning();
        task.MarkFailed("boom");

        var events = new List<SubagentEvent>();
        task.LiveEvent += events.Add;
        task.EmitTextDelta("too late");
        task.EmitToolCall(new ToolCallInfo("Bash", ""));

        Assert.Empty(events);
    }

    // ------------------------------------------------------------------ steering

    [Fact]
    public void Inbox_QueuesAndDrainsMessages()
    {
        var task = NewTask();
        Assert.True(task.EnqueueSteering("first"));
        Assert.True(task.EnqueueSteering("second"));
        Assert.Equal(2, task.QueuedSteeringCount);

        var drained = task.DrainSteering();
        Assert.Equal(new[] { "first", "second" }, drained);
        Assert.Equal(0, task.QueuedSteeringCount);
    }

    [Fact]
    public void Inbox_CapsAtMaxMessages()
    {
        var task = NewTask();
        for (var i = 0; i < SubagentTask.MaxInboxMessages; i++)
            Assert.True(task.EnqueueSteering($"msg {i}"));

        Assert.False(task.EnqueueSteering("one too many"));
        Assert.Equal(SubagentTask.MaxInboxMessages, task.QueuedSteeringCount);
    }

    [Fact]
    public void Inbox_RejectsMessagesForTerminalTask()
    {
        var task = NewTask();
        task.MarkRunning();
        task.MarkCompleted(new SubagentResult("test", "done", 1, 0, TimeSpan.Zero, false, false));

        Assert.False(task.EnqueueSteering("too late"));
    }

    [Fact]
    public async Task RunWithSteering_DeliversQueuedMessagesAtTurnBoundaries()
    {
        var task = NewTask();
        var seen = new List<string>();

        var outcome = await SubagentRunner.RunWithSteeringAsync(task, (message, ct) =>
        {
            seen.Add(message);
            // Queue a follow-up during the first turn; it must be delivered on turn two.
            if (seen.Count == 1)
                task.EnqueueSteering("also check the tests");

            return Task.FromResult(new SubagentRunOutcome($"answer#{seen.Count}", 1, 0, TimeSpan.Zero, false));
        });

        Assert.Equal(2, seen.Count);
        Assert.Contains("also check the tests", seen[1]);
        Assert.Contains("Follow-up instruction", seen[1]);

        // Turns and the final text come from the last (steered) turn.
        Assert.Equal(2, outcome.Turns);
        Assert.Equal("answer#2", outcome.Text);
        Assert.Equal(2, task.TurnsUsed);
    }

    [Fact]
    public async Task RunWithSteering_StopsWhenInboxEmpty()
    {
        var task = NewTask();
        var calls = 0;

        var outcome = await SubagentRunner.RunWithSteeringAsync(task, (message, ct) =>
        {
            calls++;
            return Task.FromResult(new SubagentRunOutcome("done", 2, 0, TimeSpan.Zero, false));
        });

        Assert.Equal(1, calls);
        Assert.Equal(2, outcome.Turns);
    }

    [Fact]
    public async Task RunWithSteering_DropsMessagesWhenBudgetExhausted()
    {
        var task = NewTask(maxTurns: 1);
        task.EnqueueSteering("follow-up that will not fit");

        var calls = 0;
        var outcome = await SubagentRunner.RunWithSteeringAsync(task, (message, ct) =>
        {
            calls++;
            return Task.FromResult(new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false));
        });

        // Only the initial turn ran; the budget (1) was spent, so the follow-up was dropped.
        Assert.Equal(1, calls);
        Assert.Equal(1, outcome.Turns);
        Assert.Contains(task.Transcript, e => e.Text.Contains("not delivered"));
    }

    // ---------------------------------------------------------------------- help

    [Fact]
    public void Help_RaisesEventAndCapsRequests()
    {
        var task = NewTask();
        var messages = new List<string>();
        task.HelpRequested += messages.Add;

        for (var i = 0; i < SubagentTask.MaxHelpRequests; i++)
            Assert.True(task.RequestHelp($"help {i}"));

        Assert.False(task.RequestHelp("one too many"));
        Assert.Equal(SubagentTask.MaxHelpRequests, messages.Count);
        Assert.Contains(task.Transcript, e => e.Kind == TranscriptEventKind.System && e.Text.Contains("help requested"));
    }

    [Fact]
    public async Task TaskNotified_BridgesSubagentHelpRequest()
    {
        var help = new TaskCompletionSource<(string Id, string Message)>();
        var runner = new SubagentRunner(async (t, ct) =>
        {
            t.RequestHelp("I am blocked on credentials");
            await Task.Yield();
            return new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false);
        });

        using var mgr = new SubagentManager(runner);
        mgr.TaskNotified += (task, message) => help.TrySetResult((task.Id, message));

        mgr.Start(Def(), "task");
        var (id, message) = await help.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.StartsWith("sub_", id);
        Assert.Contains("blocked", message);
    }

    // -------------------------------------------------------------------- resume

    [Fact]
    public async Task Resume_CreatesTaskCarryingTheSourceId()
    {
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => tcs.Task);
        using var mgr = new SubagentManager(runner);

        var completed = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => completed.TrySetResult(t);

        var sourceId = mgr.Start(Def("researcher"), "original task");
        tcs.SetResult(new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var newId = mgr.Resume(sourceId, "continue, but focus on the GUI");
        var resumed = mgr.Get(newId);

        Assert.NotNull(resumed);
        Assert.Equal(sourceId, resumed!.ResumeSourceId);
        Assert.Equal("researcher", resumed.Definition.Name);
        Assert.Equal("continue, but focus on the GUI", resumed.TaskDescription);
    }

    [Fact]
    public void Resume_ThrowsWhenSourceStillRunning()
    {
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => tcs.Task);
        using var mgr = new SubagentManager(runner);

        var id = mgr.Start(Def(), "running task");

        Assert.Throws<InvalidOperationException>(() => mgr.Resume(id, "too early"));
        tcs.SetResult(new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false));
    }

    [Fact]
    public void Resume_ThrowsWhenSourceUnknown()
    {
        var runner = new SubagentRunner((_, _) => Task.FromResult(new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false)));
        using var mgr = new SubagentManager(runner);

        Assert.Throws<InvalidOperationException>(() => mgr.Resume("sub_9999", "nope"));
    }

    // --------------------------------------------------------------------- tools

    [Fact]
    public void MessageTool_QueuesSteeringForRunningTask()
    {
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => tcs.Task);
        using var mgr = new SubagentManager(runner);
        var tool = new RunSubagentTool(new Dictionary<string, SubagentDefinition>(), mgr);

        var id = mgr.Start(Def(), "task");
        var result = tool.Message(id, "steer this");

        Assert.StartsWith("[Queued:", result);
        Assert.Equal(1, mgr.Get(id)!.QueuedSteeringCount);

        tcs.SetResult(new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false));
    }

    [Fact]
    public async Task MessageTool_RejectsUnknownAndTerminalTasks()
    {
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => tcs.Task);
        using var mgr = new SubagentManager(runner);
        var tool = new RunSubagentTool(new Dictionary<string, SubagentDefinition>(), mgr);

        Assert.StartsWith("[ERROR]", tool.Message("sub_9999", "ghost"));

        var id = mgr.Start(Def(), "task");

        var completed = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => completed.TrySetResult(t);

        tcs.SetResult(new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.StartsWith("[ERROR]", tool.Message(id, "too late"));
    }

    [Fact]
    public void NotifyParentTool_DeliversAndCaps()
    {
        var task = NewTask();
        var tool = new NotifyParentTool(task);

        Assert.StartsWith("[Delivered]", tool.Notify("I need a decision"));
        Assert.StartsWith("[ERROR]", tool.Notify("   "));

        // Exhaust the per-task limit.
        for (var i = 1; i < SubagentTask.MaxHelpRequests; i++)
            tool.Notify($"extra {i}");

        Assert.StartsWith("[ERROR]", tool.Notify("over the limit"));
    }

    [Fact]
    public void NotifyParentTool_RejectsTerminalTask()
    {
        var task = NewTask();
        task.MarkRunning();
        task.MarkCompleted(new SubagentResult("test", "done", 1, 0, TimeSpan.Zero, false, false));

        var tool = new NotifyParentTool(task);
        Assert.StartsWith("[ERROR]", tool.Notify("too late"));
    }

    // --------------------------------------------------------------- manager events

    [Fact]
    public async Task TaskStarted_FiresWithTheNewTask()
    {
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => tcs.Task);
        using var mgr = new SubagentManager(runner);

        var started = new TaskCompletionSource<SubagentTask>();
        mgr.TaskStarted += t => started.TrySetResult(t);

        var id = mgr.Start(Def(), "task");
        var task = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(id, task.Id);
        tcs.SetResult(new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false));
    }
}