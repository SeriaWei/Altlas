using Altlas.Core;
using Altlas.Tools;
using Microsoft.Extensions.AI;

namespace Altlas.Tests;

/// <summary>
/// Shared fixture for the background command tests. Each test gets its own manager and temp
/// directory, so the test groups below live in separate classes and xUnit runs them in
/// parallel instead of spawning shells one after another.
/// </summary>
public abstract class BackgroundCommandTestsBase : IDisposable
{
    protected readonly string TestDir;
    protected readonly BackgroundCommandManager Manager;
    protected readonly StartBackgroundCommandTool StartTool;
    protected readonly GetBackgroundCommandOutputTool OutputTool;
    protected readonly ListBackgroundCommandsTool ListTool;
    protected readonly KillBackgroundCommandTool KillTool;
    protected readonly CleanupBackgroundCommandsTool CleanupTool;

    protected BackgroundCommandTestsBase()
    {
        TestDir = Path.Combine(Path.GetTempPath(), "altlas_bg_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(TestDir);
        Manager = new BackgroundCommandManager(TestDir);
        StartTool = new StartBackgroundCommandTool(Manager);
        OutputTool = new GetBackgroundCommandOutputTool(Manager);
        ListTool = new ListBackgroundCommandsTool(Manager);
        KillTool = new KillBackgroundCommandTool(Manager);
        CleanupTool = new CleanupBackgroundCommandsTool(Manager);
    }

    public void Dispose()
    {
        Manager.Dispose();

        if (Directory.Exists(TestDir))
        {
            try { Directory.Delete(TestDir, recursive: true); }
            catch (IOException) { /* a late writer may still hold the directory */ }
        }
    }

    /// <summary>Works in PowerShell and bash alike.</summary>
    protected static string Echo(string text) => $"echo {text}";

    protected static string ToStdErr(string text) => OperatingSystem.IsWindows()
        ? $"Write-Error '{text}'; exit 1"
        : $"echo {text} >&2; exit 1";

    /// <summary>Writes nothing and never exits, so a poll sees a running task.</summary>
    protected static string LoopForever() => OperatingSystem.IsWindows()
        ? "Start-Sleep -Seconds 600"
        : "sleep 600";

    /// <summary>Prints a numbered tick every 50ms, so captured output proves liveness.</summary>
    protected static string TickForever() => OperatingSystem.IsWindows()
        ? "$i = 0; while ($true) { $i++; Write-Output \"tick $i\"; Start-Sleep -Milliseconds 50 }"
        : "i=0; while true; do i=$((i + 1)); echo \"tick $i\"; sleep 0.05; done";

    protected static string Section(string result, string marker)
    {
        var start = result.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"missing '{marker}' in: {result}");
        return result[(start + marker.Length)..];
    }

    protected static string IdOf(string startResult)
    {
        const string marker = "[Started: ";
        var open = startResult.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(open >= 0, $"no task id in: {startResult}");

        var rest = startResult[(open + marker.Length)..];
        return rest[..rest.IndexOf(' ', StringComparison.Ordinal)];
    }

    protected static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.True(condition(), "condition never became true");
    }
}

/// <summary>Argument-only paths and starting a command.</summary>
public class BackgroundCommandStartTests : BackgroundCommandTestsBase
{
    [Fact]
    public void Start_ReportsIdPidAndWorkingDirectory()
    {
        var result = StartTool.StartBackground(Echo("hello"));

        Assert.StartsWith("[Started: cmd-001 | pid ", result);
        Assert.Contains("Working directory: " + Path.GetFullPath(TestDir), result);
        Assert.Contains("GetBackgroundCommandOutput", result);
    }

    [Fact]
    public void Start_EmptyCommand_ReturnsError()
    {
        var result = StartTool.StartBackground("   ");

        Assert.StartsWith("[ERROR]", result);
        Assert.Empty(Manager.All);
    }

    [Fact]
    public async Task Output_UnknownId_PointsAtTheListTool()
    {
        var result = await OutputTool.Output("cmd-999");

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("ListBackgroundCommands", result);
    }

    [Fact]
    public async Task Output_MissingId_ReturnsError()
    {
        var result = await OutputTool.Output("");

        Assert.StartsWith("[ERROR] Missing task id.", result);
    }

    [Fact]
    public async Task Manager_WaitForExit_UnknownId_ReturnsFalse()
    {
        var exited = await Manager.WaitForExitAsync("cmd-404", TimeSpan.FromMilliseconds(50));

        Assert.False(exited);
    }
}

/// <summary>Listing tracked tasks.</summary>
public class BackgroundCommandListTests : BackgroundCommandTestsBase
{
    [Fact]
    public void List_ShowsEveryTrackedTask_NewestFirst()
    {
        var first = IdOf(StartTool.StartBackground(Echo("first")));
        var second = IdOf(StartTool.StartBackground(Echo("second")));

        var result = ListTool.List();

        Assert.Contains("[Background commands: 2]", result);
        Assert.Contains(first, result);
        Assert.Contains(second, result);

        // Newest first, even when both launched inside the same clock tick.
        Assert.True(result.IndexOf(second, StringComparison.Ordinal) < result.IndexOf(first, StringComparison.Ordinal));
    }

    [Fact]
    public void List_WhenNothingTracked_SaysSo()
    {
        var result = ListTool.List();

        Assert.Equal("[No background commands.]", result);
    }
}

/// <summary>Reading captured output from a finished command.</summary>
public class BackgroundCommandOutputTests : BackgroundCommandTestsBase
{
    [Fact]
    public async Task Output_AfterExit_ReportsExitCodeAndStdout()
    {
        var id = IdOf(StartTool.StartBackground(Echo("hello")));

        var result = await OutputTool.Output(id, waitSeconds: 15);

        Assert.Contains("exit 0", result);
        Assert.Contains("hello", result);
        Assert.DoesNotContain("running", result);
    }

    [Fact]
    public async Task Output_NonAsciiIsDecodedAsUtf8()
    {
        const string text = "已成功生成。中文输出";
        var id = IdOf(StartTool.StartBackground(Echo(text)));

        var result = await OutputTool.Output(id, waitSeconds: 15);

        Assert.Contains(text, result);
    }

    [Fact]
    public async Task Output_Tail_ReturnsOnlyTheEndOfOutput()
    {
        var id = IdOf(StartTool.StartBackground(Echo("abcdefghij")));

        // One line of output, so the tail window can only hold its last characters.
        var full = Section(await OutputTool.Output(id, waitSeconds: 15), "--- STDOUT ---");
        var tail = Section(await OutputTool.Output(id, tail: 3), "--- STDOUT ---");

        Assert.Contains("abcdefghij", full);
        Assert.DoesNotContain("abc", tail);
        Assert.Contains("j", tail);
    }
}

/// <summary>Stderr capture and the registered tool functions.</summary>
public class BackgroundCommandErrorOutputTests : BackgroundCommandTestsBase
{
    [Fact]
    public async Task Output_CapturesStderr()
    {
        var id = IdOf(StartTool.StartBackground(ToStdErr("boom")));

        var result = await OutputTool.Output(id, waitSeconds: 15);

        Assert.Contains("--- STDERR ---", result);
        Assert.Contains("boom", result);
    }

    [Fact]
    public async Task RegisteredFunctions_BindArgumentsAndRunEndToEnd()
    {
        // Proves the JSON schema the model sees (command / id / tail / waitSeconds) really
        // binds to the tool, including the cancellation token the agent run supplies.
        var tools = ToolRegistry.CreateTools(TestDir, Manager);
        var start = tools.First(t => t.Name == "StartBackgroundCommand");
        var output = tools.First(t => t.Name == "GetBackgroundCommandOutput");

        var started = ToolArguments.AsString(
            await start.ExecuteAsync(ToolInvocation.From(
                new AIFunctionArguments { ["command"] = Echo("hi") })))!;
        var id = IdOf(started);

        var result = ToolArguments.AsString(
            await output.ExecuteAsync(ToolInvocation.From(new AIFunctionArguments
            {
                ["id"] = id,
                ["tail"] = 0,
                ["waitSeconds"] = 15,
            })))!;

        Assert.Contains("exit 0", result);
        Assert.Contains("hi", result);
    }
}

/// <summary>Output polling states: running, waiting and frozen elapsed time.</summary>
public class BackgroundCommandOutputStateTests : BackgroundCommandTestsBase
{
    [Fact]
    public async Task Output_BeforeAnyOutput_SaysSoExplicitly()
    {
        var id = IdOf(StartTool.StartBackground(LoopForever()));

        var result = await OutputTool.Output(id);

        Assert.Contains("running", result);
        Assert.Contains("(no output yet)", result);

        Manager.Kill(id);
    }

    [Fact]
    public async Task Output_WaitSeconds_ReturnsAsSoonAsTheCommandExits()
    {
        var id = IdOf(StartTool.StartBackground(Echo("done")));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await OutputTool.Output(id, waitSeconds: 30);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"wait did not return early: {sw.Elapsed}");
    }

    [Fact]
    public async Task Output_FinishedCommand_FreezesElapsedTime()
    {
        var id = IdOf(StartTool.StartBackground(Echo("done")));
        await OutputTool.Output(id, waitSeconds: 15);

        var command = Manager.Find(id)!;
        var first = command.ElapsedSeconds;
        await Task.Delay(250);

        Assert.Equal(first, command.ElapsedSeconds);
    }
}

/// <summary>Killing commands and cleaning up finished tasks.</summary>
public class BackgroundCommandLifecycleTests : BackgroundCommandTestsBase
{
    [Fact]
    public async Task Kill_RunningCommand_StopsTheProcess()
    {
        var id = IdOf(StartTool.StartBackground(TickForever()));
        var command = Manager.Find(id)!;
        await WaitUntil(() => command.Stdout.Contains("tick"), TimeSpan.FromSeconds(10));

        Assert.True(Manager.Kill(id));
        Assert.True(await Manager.WaitForExitAsync(id, TimeSpan.FromSeconds(10)), "the killed shell did not exit");

        // Output already buffered in the pipe can still drain after the process exits, and
        // how long that takes varies with machine load. Wait until the length has been
        // unchanged for a quiet window, then confirm it really stays put.
        var lastLength = command.Stdout.Length;
        var stableSince = DateTime.UtcNow;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            var current = command.Stdout.Length;
            if (current != lastLength)
            {
                lastLength = current;
                stableSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - stableSince >= TimeSpan.FromMilliseconds(300))
            {
                break;
            }
        }

        var settled = command.Stdout.Length;
        await Task.Delay(300);

        Assert.Equal(settled, command.Stdout.Length);
        Assert.Equal(BackgroundCommandState.Killed, command.State);
    }

    [Fact]
    public async Task Kill_FinishedCommand_ReportsNothingToKill()
    {
        var id = IdOf(StartTool.StartBackground(Echo("done")));
        await OutputTool.Output(id, waitSeconds: 15);

        var result = KillTool.Kill(id);

        Assert.StartsWith("[ERROR]", result);
    }

    [Fact]
    public void Kill_UnknownId_ReturnsError()
    {
        var result = KillTool.Kill("cmd-404");

        Assert.StartsWith("[ERROR]", result);
    }
}

/// <summary>Cleaning up finished tasks and disposing the manager.</summary>
public class BackgroundCommandCleanupTests : BackgroundCommandTestsBase
{
    [Fact]
    public async Task Cleanup_DropsFinishedTasks_KeepsRunningOnes()
    {
        var finished = IdOf(StartTool.StartBackground(Echo("done")));
        var running = IdOf(StartTool.StartBackground(LoopForever()));
        await OutputTool.Output(finished, waitSeconds: 15);

        var result = CleanupTool.Cleanup();

        Assert.Contains("Removed 1 finished task(s)", result);
        Assert.Null(Manager.Find(finished));
        Assert.NotNull(Manager.Find(running));

        Manager.Kill(running);
    }

    [Fact]
    public void Manager_Dispose_KillsEverythingStillTracked()
    {
        var id = IdOf(StartTool.StartBackground(LoopForever()));
        var command = Manager.Find(id)!;

        Manager.Dispose();

        Assert.Empty(Manager.All);
        Assert.False(command.IsRunning);
    }
}

/// <summary>Manager tracking of live versus exited tasks.</summary>
public class BackgroundCommandManagerTests : BackgroundCommandTestsBase
{
    [Fact]
    public async Task Manager_WaitForExit_KnownId_ReturnsTrueWhenItExits()
    {
        var id = IdOf(StartTool.StartBackground(Echo("done")));

        var exited = await Manager.WaitForExitAsync(id, TimeSpan.FromSeconds(15));

        Assert.True(exited);
    }

    [Fact]
    public async Task Manager_RunningListsOnlyLiveCommands()
    {
        var finished = IdOf(StartTool.StartBackground(Echo("done")));
        var running = IdOf(StartTool.StartBackground(LoopForever()));
        await OutputTool.Output(finished, waitSeconds: 15);

        Assert.DoesNotContain(finished, Manager.Running.Select(c => c.Id));
        Assert.Contains(running, Manager.Running.Select(c => c.Id));

        Manager.Kill(running);
    }
}
