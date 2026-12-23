using Altlas.Core.Subagents;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Tests for the background subagent manager: state tracking and the TaskCompleted
/// event that the REPL subscribes to for notifications.
/// </summary>
public class SubagentManagerTests
{
    private static SubagentDefinition Def(string name = "test") => new()
    {
        Name = name,
        Description = "test agent",
        MaxResultChars = SubagentRunner.DefaultMaxResultChars,
    };

    [Fact]
    public async Task Start_TransitionsToRunning()
    {
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => tcs.Task);
        using var mgr = new SubagentManager(runner);

        var id = mgr.Start(Def(), "do the thing");

        var task = mgr.Get(id);
        Assert.NotNull(task);
        Assert.Equal(SubagentState.Running, task!.State);

        // Finish so the manager does not outlive the test with a pending task.
        tcs.SetResult(new SubagentRunOutcome("ok", 1, 0, TimeSpan.Zero, false));
    }

    [Fact]
    public async Task TaskCompleted_FiresOnSuccess_WithResult()
    {
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => tcs.Task);
        using var mgr = new SubagentManager(runner);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => seen.TrySetResult(t);

        var id = mgr.Start(Def(), "do the thing");
        tcs.SetResult(new SubagentRunOutcome("the answer", 2, 3, TimeSpan.FromMilliseconds(50), false));

        var completed = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(id, completed.Id);
        Assert.Equal(SubagentState.Completed, completed.State);
        Assert.NotNull(completed.Result);
        Assert.Equal("the answer", completed.Result!.Result);
        Assert.Equal(3, completed.Result.ToolCalls);
    }

    [Fact]
    public async Task TaskCompleted_FiresOnFailure()
    {
        var runner = new SubagentRunner(async (_, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        });
        using var mgr = new SubagentManager(runner);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => seen.TrySetResult(t);

        mgr.Start(Def(), "doomed");

        var completed = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SubagentState.Failed, completed.State);
        Assert.Contains("boom", completed.Error);
    }

    [Fact]
    public async Task Cancel_TransitionsToCancelled_AndFires()
    {
        var runner = new SubagentRunner(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new SubagentRunOutcome("never", 0, 0, TimeSpan.Zero, false);
        });
        using var mgr = new SubagentManager(runner);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => seen.TrySetResult(t);

        var id = mgr.Start(Def(), "slow");
        Assert.True(mgr.Cancel(id));

        var completed = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SubagentState.Cancelled, completed.State);
    }

    [Fact]
    public async Task Runner_TruncatesLongResult()
    {
        var longText = new string('x', 5_000);
        var runner = new SubagentRunner((_, _) =>
            Task.FromResult(new SubagentRunOutcome(longText, 1, 0, TimeSpan.Zero, false)));
        using var mgr = new SubagentManager(runner);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => seen.TrySetResult(t);

        var def = new SubagentDefinition { Name = "cap", MaxResultChars = 100 };
        mgr.Start(def, "give me a lot");

        var completed = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(completed.Result!.Truncated);
        Assert.Contains("Truncated", completed.Result.Result);
        // The notice is part of the budget, so the whole result stays within the cap.
        Assert.True(completed.Result.Result.Length <= 100);
    }

    [Fact]
    public async Task Runner_PassesTaskDescriptionToExecutor()
    {
        string? received = null;
        var runner = new SubagentRunner((t, _) =>
        {
            received = t.TaskDescription;
            return Task.FromResult(new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false));
        });
        using var mgr = new SubagentManager(runner);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => seen.TrySetResult(t);

        mgr.Start(Def(), "the exact task text");
        await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("the exact task text", received);
    }

    [Fact]
    public async Task TaskCompleted_CarriesResultAfterCompletion()
    {
        // Single delivery path: the manager raises TaskCompleted once the task finishes and
        // the surfaced task already carries its result, so the REPL can inject it into the
        // session without the main agent polling for results.
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => tcs.Task);
        using var mgr = new SubagentManager(runner);

        var delivered = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => delivered.TrySetResult(t);

        var id = mgr.Start(Def(), "notify me");
        tcs.SetResult(new SubagentRunOutcome("the answer", 1, 0, TimeSpan.Zero, false));

        var task = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(id, task.Id);
        Assert.Equal(SubagentState.Completed, task.State);
        Assert.Equal("the answer", task.Result!.Result);
    }

    [Fact]
    public async Task TaskCompleted_FiresExactlyOncePerTask()
    {
        // The completion event is the sole notification signal; it must fire once per task
        // regardless of outcome so downstream consumers can rely on it.
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => tcs.Task);
        using var mgr = new SubagentManager(runner);

        var count = 0;
        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += _ =>
        {
            count++;
            seen.TrySetResult(seen.Task.IsCompleted ? null! : default!);
        };

        mgr.Start(Def(), "counted");
        tcs.SetResult(new SubagentRunOutcome("ok", 1, 0, TimeSpan.Zero, false));

        await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Allow the tracking task to fully settle.
        await Task.Delay(50);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task TaskCompleted_FiresOnFailureWithFailedState()
    {
        // A failing task still raises TaskCompleted with a Failed state so the REPL can
        // surface the failure; it must not throw out of the tracking path.
        var tcs = new TaskCompletionSource<SubagentRunOutcome>();
        var runner = new SubagentRunner((_, _) => Task.FromException<SubagentRunOutcome>(
            new InvalidOperationException("boom")));
        using var mgr = new SubagentManager(runner);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => seen.TrySetResult(t);

        mgr.Start(Def(), "resilient");

        var completed = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SubagentState.Failed, completed.State);
    }

    [Fact]
    public async Task CancelledOutcome_MarksCancelled_AndKeepsPartialResult()
    {
        // The agent engine reports cancellation through the outcome instead of throwing.
        // The manager must not treat that as success.
        var runner = new SubagentRunner((_, _) =>
            Task.FromResult(new SubagentRunOutcome("partial answer", 1, 0, TimeSpan.Zero, true)));
        using var mgr = new SubagentManager(runner);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => seen.TrySetResult(t);

        mgr.Start(Def(), "cancelled task");

        var completed = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SubagentState.Cancelled, completed.State);
        Assert.Equal("partial answer", completed.Result!.Result);
    }

    [Fact]
    public async Task TaskCompleted_TimesOutLongRunningTask()
    {
        var runner = new SubagentRunner(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new SubagentRunOutcome("never", 0, 0, TimeSpan.Zero, false);
        });
        using var mgr = new SubagentManager(runner);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => seen.TrySetResult(t);

        var def = new SubagentDefinition { Name = "slow", TimeoutSeconds = 1 };
        mgr.Start(def, "slow task");

        var completed = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SubagentState.Failed, completed.State);
        Assert.Contains("Timed out", completed.Error);
    }

    [Fact]
    public async Task TaskCompleted_TimesOut_WhenExecutorReportsCancellationInsteadOfThrowing()
    {
        // AgentEngine swallows OperationCanceledException and returns Cancelled=true, so
        // the manager must detect the timeout from its own timer, not from an exception.
        var runner = new SubagentRunner(async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                // Engine behavior: report cancellation, do not rethrow.
            }

            return new SubagentRunOutcome("partial", 1, 0, TimeSpan.Zero, Cancelled: true);
        });
        using var mgr = new SubagentManager(runner);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t => seen.TrySetResult(t);

        mgr.Start(new SubagentDefinition { Name = "slow", TimeoutSeconds = 1 }, "slow task");

        var completed = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SubagentState.Failed, completed.State);
        Assert.Contains("Timed out", completed.Error);
    }

    [Fact]
    public async Task Start_QueuesTaskWhenConcurrencyLimitIsReached()
    {
        var firstTcs = new TaskCompletionSource<SubagentRunOutcome>();
        var secondTcs = new TaskCompletionSource<SubagentRunOutcome>();
        var secondStarted = new TaskCompletionSource();
        var calls = 0;

        var runner = new SubagentRunner((_, _) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
                return firstTcs.Task;

            secondStarted.TrySetResult();
            return secondTcs.Task;
        });

        using var mgr = new SubagentManager(runner, maxConcurrent: 1);

        var firstId = mgr.Start(Def("first"), "first task");
        var secondId = mgr.Start(Def("second"), "second task");

        Assert.Equal(SubagentState.Running, mgr.Get(firstId)!.State);
        Assert.Equal(SubagentState.Queued, mgr.Get(secondId)!.State);

        var seen = new TaskCompletionSource<SubagentTask>();
        mgr.TaskCompleted += t =>
        {
            if (t.Id == secondId)
                seen.TrySetResult(t);
        };

        firstTcs.SetResult(new SubagentRunOutcome("first", 1, 0, TimeSpan.Zero, false));
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SubagentState.Running, mgr.Get(secondId)!.State);

        secondTcs.SetResult(new SubagentRunOutcome("second", 1, 0, TimeSpan.Zero, false));
        var completed = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SubagentState.Completed, completed.State);
        Assert.Equal("second", completed.Result!.Result);
    }

    [Fact]
    public void TruncatesWithoutSplittingSurrogatePairs()
    {
        var text = "😀" + new string('x', 100);

        var (result, truncated) = SubagentRunner.TruncateAtTextElement(text, 2);

        Assert.True(truncated);
        Assert.True(result.Length <= 2);
        Assert.Equal("😀", result);
    }

    [Fact]
    public void TruncationNotice_StaysWithinTheCharacterBudget()
    {
        var text = new string('x', 1_000);

        var (result, truncated) = SubagentRunner.TruncateAtTextElement(text, 100);

        Assert.True(truncated);
        Assert.True(result.Length <= 100);
        Assert.Contains("Truncated", result);
    }
}

/// <summary>
/// Tests for the agent-name resolution in <see cref="StartSubagentTool"/>: models frequently pass
/// "general-purpose" (the documented default) even when no subagents are configured, so an unknown
/// name must fall back to the built-in default instead of failing the call.
/// </summary>
public class StartSubagentToolTests
{
    private static SubagentDefinition Def(string name) => new()
    {
        Name = name,
        Description = "test agent",
    };

    private static (StartSubagentTool Tool, SubagentManager Manager) Build(
        IReadOnlyDictionary<string, SubagentDefinition>? definitions = null)
    {
        var runner = new SubagentRunner((_, _) =>
            Task.FromResult(new SubagentRunOutcome("ok", 1, 0, TimeSpan.Zero, false)));
        var manager = new SubagentManager(runner);
        var tool = new StartSubagentTool(definitions ?? new Dictionary<string, SubagentDefinition>(), manager);
        return (tool, manager);
    }

    [Fact]
    public void Start_WithGeneralPurposeName_UsesBuiltInDefault_WhenNothingConfigured()
    {
        // The exact failure from the field: the model passes agent=general-purpose with no
        // configured subagents. It must start, not error.
        var (tool, manager) = Build();
        using (manager)
        {
            var result = tool.Start("explore the project", "general-purpose");

            Assert.StartsWith("[Started:", result);
            Assert.Contains("agent: general-purpose", result);
        }
    }

    [Fact]
    public void Start_WithGeneralPurposeName_PrefersTheBuiltInDefaultOverAnUnrelatedSpecialist()
    {
        // Explicitly asking for the documented default must not silently run "researcher".
        var (tool, manager) = Build(new Dictionary<string, SubagentDefinition> { ["researcher"] = Def("researcher") });
        using (manager)
        {
            var result = tool.Start("do the thing", "general-purpose");

            Assert.StartsWith("[Started:", result);
            Assert.Contains("agent: general-purpose", result);
        }
    }

    [Fact]
    public void Start_WithOmittedAgent_UsesTheFirstConfiguredDefinition()
    {
        var (tool, manager) = Build(new Dictionary<string, SubagentDefinition> { ["researcher"] = Def("researcher") });
        using (manager)
        {
            var result = tool.Start("do the thing");

            Assert.StartsWith("[Started:", result);
            Assert.Contains("agent: researcher", result);
        }
    }

    [Fact]
    public void Start_WithUnknownAgentName_FallsBackToDefault()
    {
        var (tool, manager) = Build(new Dictionary<string, SubagentDefinition> { ["researcher"] = Def("researcher") });
        using (manager)
        {
            var result = tool.Start("do the thing", "nonexistent-agent");

            Assert.StartsWith("[Started:", result);
            Assert.Contains("agent: general-purpose", result);
        }
    }

    [Fact]
    public void Start_WithConfiguredAgentName_UsesThatDefinition()
    {
        var (tool, manager) = Build(new Dictionary<string, SubagentDefinition> { ["researcher"] = Def("researcher") });
        using (manager)
        {
            var result = tool.Start("do the thing", "researcher");

            Assert.StartsWith("[Started:", result);
            Assert.Contains("agent: researcher", result);
        }
    }

    [Fact]
    public void Start_WithOmittedAgent_UsesDefault()
    {
        var (tool, manager) = Build();
        using (manager)
        {
            var result = tool.Start("do the thing");

            Assert.StartsWith("[Started:", result);
            Assert.Contains("agent: general-purpose", result);
        }
    }

    [Fact]
    public void Start_WithEmptyTask_ReturnsError()
    {
        var (tool, manager) = Build();
        using (manager)
        {
            var result = tool.Start("   ");

            Assert.StartsWith("[ERROR]", result);
        }
    }

    [Fact]
    public async Task CancelAll_CancelsAllRunningTasks()
    {
        var runner = new SubagentRunner(async (_, token) =>
        {
            // Simulate a long-running task that respects cancellation
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false);
        });
        using var mgr = new SubagentManager(runner, maxConcurrent: 4);

        // Start 3 tasks
        var id1 = mgr.Start(Def("agent1"), "task 1");
        var id2 = mgr.Start(Def("agent2"), "task 2");
        var id3 = mgr.Start(Def("agent3"), "task 3");

        // Verify they're running
        Assert.Equal(SubagentState.Running, mgr.Get(id1)!.State);
        Assert.Equal(SubagentState.Running, mgr.Get(id2)!.State);
        Assert.Equal(SubagentState.Running, mgr.Get(id3)!.State);

        // Cancel all
        var cancelled = mgr.CancelAll();
        Assert.Equal(3, cancelled);

        // Verify they transition to cancelled state
        await Task.Delay(100); // Give time for cancellation to propagate
        Assert.Equal(SubagentState.Cancelled, mgr.Get(id1)!.State);
        Assert.Equal(SubagentState.Cancelled, mgr.Get(id2)!.State);
        Assert.Equal(SubagentState.Cancelled, mgr.Get(id3)!.State);
    }
}
