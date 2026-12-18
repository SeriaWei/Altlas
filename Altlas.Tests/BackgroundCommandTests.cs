using Altlas.Core;
using Altlas.Tools;
using Microsoft.Extensions.AI;

namespace Altlas.Tests;

/// <summary>
/// Background command execution: start, poll, list, kill. These tests spawn real
/// processes, so every command is short-lived and each test disposes its manager to
/// guarantee nothing is left running.
/// </summary>
public class BackgroundCommandTests : IDisposable
{
    private readonly string _testDir;
    private readonly BackgroundCommandManager _manager;
    private readonly StartBackgroundCommandTool _startTool;
    private readonly GetBackgroundCommandOutputTool _outputTool;
    private readonly ListBackgroundCommandsTool _listTool;
    private readonly KillBackgroundCommandTool _killTool;
    private readonly CleanupBackgroundCommandsTool _cleanupTool;

    public BackgroundCommandTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_bg_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
        _manager = new BackgroundCommandManager(_testDir);
        _startTool = new StartBackgroundCommandTool(_manager);
        _outputTool = new GetBackgroundCommandOutputTool(_manager);
        _listTool = new ListBackgroundCommandsTool(_manager);
        _killTool = new KillBackgroundCommandTool(_manager);
        _cleanupTool = new CleanupBackgroundCommandsTool(_manager);
    }

    [Fact]
    public void Start_ReportsIdPidAndWorkingDirectory()
    {
        var result = _startTool.StartBackground(Echo("hello"));

        Assert.StartsWith("[Started: cmd-001 | pid ", result);
        Assert.Contains("Working directory: " + Path.GetFullPath(_testDir), result);
        Assert.Contains("GetBackgroundCommandOutput", result);
    }

    [Fact]
    public void Start_EmptyCommand_ReturnsError()
    {
        var result = _startTool.StartBackground("   ");

        Assert.StartsWith("[ERROR]", result);
        Assert.Empty(_manager.All);
    }

    [Fact]
    public async Task Output_UnknownId_PointsAtTheListTool()
    {
        var result = await _outputTool.Output("cmd-999");

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("ListBackgroundCommands", result);
    }

    [Fact]
    public async Task Output_MissingId_ReturnsError()
    {
        var result = await _outputTool.Output("");

        Assert.StartsWith("[ERROR] Missing task id.", result);
    }

    [Fact]
    public async Task Output_AfterExit_ReportsExitCodeAndStdout()
    {
        var id = IdOf(_startTool.StartBackground(Echo("hello")));

        var result = await _outputTool.Output(id, waitSeconds: 15);

        Assert.Contains("exit 0", result);
        Assert.Contains("hello", result);
        Assert.DoesNotContain("running", result);
    }

    [Fact]
    public async Task Output_CapturesStderr()
    {
        var id = IdOf(_startTool.StartBackground(ToStdErr("boom")));

        var result = await _outputTool.Output(id, waitSeconds: 15);

        Assert.Contains("--- STDERR ---", result);
        Assert.Contains("boom", result);
    }

    [Fact]
    public async Task Output_BeforeAnyOutput_SaysSoExplicitly()
    {
        var id = IdOf(_startTool.StartBackground(LoopForever()));

        var result = await _outputTool.Output(id);

        Assert.Contains("running", result);
        Assert.Contains("(no output yet)", result);

        _manager.Kill(id);
    }

    [Fact]
    public async Task Output_Tail_ReturnsOnlyTheEndOfOutput()
    {
        var id = IdOf(_startTool.StartBackground(Echo("abcdefghij")));

        // One line of output, so the tail window can only hold its last characters.
        var full = Section(await _outputTool.Output(id, waitSeconds: 15), "--- STDOUT ---");
        var tail = Section(await _outputTool.Output(id, tail: 3), "--- STDOUT ---");

        Assert.Contains("abcdefghij", full);
        Assert.DoesNotContain("abc", tail);
        Assert.Contains("j", tail);
    }

    [Fact]
    public async Task Output_WaitSeconds_ReturnsAsSoonAsTheCommandExits()
    {
        var id = IdOf(_startTool.StartBackground(Echo("done")));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await _outputTool.Output(id, waitSeconds: 30);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"wait did not return early: {sw.Elapsed}");
    }

    [Fact]
    public void List_ShowsEveryTrackedTask_NewestFirst()
    {
        var first = IdOf(_startTool.StartBackground(Echo("first")));
        var second = IdOf(_startTool.StartBackground(Echo("second")));

        var result = _listTool.List();

        Assert.Contains("[Background commands: 2]", result);
        Assert.Contains(first, result);
        Assert.Contains(second, result);

        // Newest first, even when both launched inside the same clock tick.
        Assert.True(result.IndexOf(second, StringComparison.Ordinal) < result.IndexOf(first, StringComparison.Ordinal));
    }

    [Fact]
    public void List_WhenNothingTracked_SaysSo()
    {
        var result = _listTool.List();

        Assert.Equal("[No background commands.]", result);
    }

    [Fact]
    public async Task Kill_RunningCommand_StopsTheProcess()
    {
        var id = IdOf(_startTool.StartBackground(TickForever()));
        var command = _manager.Find(id)!;
        await WaitUntil(() => command.Stdout.Contains("tick"), TimeSpan.FromSeconds(10));

        Assert.True(_manager.Kill(id));

        // Let anything already buffered drain, then the captured output must stop growing.
        await Task.Delay(300);
        var settled = command.Stdout.Length;
        await Task.Delay(700);

        Assert.Equal(settled, command.Stdout.Length);
        Assert.Equal(BackgroundCommandState.Killed, command.State);
    }

    [Fact]
    public async Task Kill_FinishedCommand_ReportsNothingToKill()
    {
        var id = IdOf(_startTool.StartBackground(Echo("done")));
        await _outputTool.Output(id, waitSeconds: 15);

        var result = _killTool.Kill(id);

        Assert.StartsWith("[ERROR]", result);
    }

    [Fact]
    public void Kill_UnknownId_ReturnsError()
    {
        var result = _killTool.Kill("cmd-404");

        Assert.StartsWith("[ERROR]", result);
    }

    [Fact]
    public async Task Cleanup_DropsFinishedTasks_KeepsRunningOnes()
    {
        var finished = IdOf(_startTool.StartBackground(Echo("done")));
        var running = IdOf(_startTool.StartBackground(LoopForever()));
        await _outputTool.Output(finished, waitSeconds: 15);

        var result = _cleanupTool.Cleanup();

        Assert.Contains("Removed 1 finished task(s)", result);
        Assert.Null(_manager.Find(finished));
        Assert.NotNull(_manager.Find(running));

        _manager.Kill(running);
    }

    [Fact]
    public async Task Manager_WaitForExit_UnknownId_ReturnsFalse()
    {
        var exited = await _manager.WaitForExitAsync("cmd-404", TimeSpan.FromMilliseconds(50));

        Assert.False(exited);
    }

    [Fact]
    public async Task Manager_WaitForExit_KnownId_ReturnsTrueWhenItExits()
    {
        var id = IdOf(_startTool.StartBackground(Echo("done")));

        var exited = await _manager.WaitForExitAsync(id, TimeSpan.FromSeconds(15));

        Assert.True(exited);
    }

    [Fact]
    public async Task Output_FinishedCommand_FreezesElapsedTime()
    {
        var id = IdOf(_startTool.StartBackground(Echo("done")));
        await _outputTool.Output(id, waitSeconds: 15);

        var command = _manager.Find(id)!;
        var first = command.ElapsedSeconds;
        await Task.Delay(250);

        Assert.Equal(first, command.ElapsedSeconds);
    }

    [Fact]
    public async Task Manager_RunningListsOnlyLiveCommands()
    {
        var finished = IdOf(_startTool.StartBackground(Echo("done")));
        var running = IdOf(_startTool.StartBackground(LoopForever()));
        await _outputTool.Output(finished, waitSeconds: 15);

        Assert.DoesNotContain(finished, _manager.Running.Select(c => c.Id));
        Assert.Contains(running, _manager.Running.Select(c => c.Id));

        _manager.Kill(running);
    }

    [Fact]
    public void Manager_Dispose_KillsEverythingStillTracked()
    {
        var id = IdOf(_startTool.StartBackground(LoopForever()));
        var command = _manager.Find(id)!;

        _manager.Dispose();

        Assert.Empty(_manager.All);
        Assert.False(command.IsRunning);
    }

    [Fact]
    public async Task RegisteredFunctions_BindArgumentsAndRunEndToEnd()
    {
        // Proves the JSON schema the model sees (command / id / tail / waitSeconds) really
        // binds to the tool, including the cancellation token the agent run supplies.
        var tools = ToolRegistry.CreateTools(_testDir, _manager);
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

    public void Dispose()
    {
        _manager.Dispose();

        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, recursive: true); }
            catch (IOException) { /* a late writer may still hold the directory */ }
        }
    }

    /// <summary>Works in PowerShell and bash alike.</summary>
    private static string Echo(string text) => $"echo {text}";

    private static string ToStdErr(string text) => OperatingSystem.IsWindows()
        ? $"Write-Error '{text}'; exit 1"
        : $"echo {text} >&2; exit 1";

    /// <summary>Writes nothing and never exits, so a poll sees a running task.</summary>
    private static string LoopForever() => OperatingSystem.IsWindows()
        ? "Start-Sleep -Seconds 600"
        : "sleep 600";

    /// <summary>Prints a numbered tick every 50ms, so captured output proves liveness.</summary>
    private static string TickForever() => OperatingSystem.IsWindows()
        ? "$i = 0; while ($true) { $i++; Write-Output \"tick $i\"; Start-Sleep -Milliseconds 50 }"
        : "i=0; while true; do i=$((i + 1)); echo \"tick $i\"; sleep 0.05; done";

    private static string Section(string result, string marker)
    {
        var start = result.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"missing '{marker}' in: {result}");
        return result[(start + marker.Length)..];
    }

    private static string IdOf(string startResult)
    {
        const string marker = "[Started: ";
        var open = startResult.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(open >= 0, $"no task id in: {startResult}");

        var rest = startResult[(open + marker.Length)..];
        return rest[..rest.IndexOf(' ', StringComparison.Ordinal)];
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.True(condition(), "condition never became true");
    }
}