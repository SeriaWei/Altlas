using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Altlas.Core;
using Altlas.Core.Logging;

namespace Altlas.Tools;

/// <summary>Lifecycle state of a background command.</summary>
public enum BackgroundCommandState
{
    /// <summary>Still running.</summary>
    Running,

    /// <summary>Exited on its own (see ExitCode).</summary>
    Completed,

    /// <summary>Terminated explicitly via the manager.</summary>
    Killed,
}

/// <summary>
/// A single background command: a process started detached from the agent turn
/// whose output is captured incrementally so the model can poll it later.
/// </summary>
public sealed class BackgroundCommand
{
    internal BackgroundCommand(string id, string command, Process process, DateTime startedAt)
    {
        Id = id;
        Command = command;
        Process = process;
        StartedAt = startedAt;
    }

    /// <summary>Short id handed back to the model when the command was launched.</summary>
    public string Id { get; }

    /// <summary>The shell command that was started.</summary>
    public string Command { get; }

    /// <summary>Wall-clock start time (local).</summary>
    public DateTime StartedAt { get; }

    /// <summary>Working directory the process was started in.</summary>
    public string WorkingDirectory { get; internal set; } = string.Empty;

    /// <summary>
    /// Start order assigned by the manager. Timestamps alone can tie when two commands
    /// launch in the same clock tick, and the list must stay newest-first.
    /// </summary>
    internal long Order { get; set; }

    /// <summary>The process handle, for pid lookups and tree kills.</summary>
    internal Process Process { get; }

    private readonly object _gate = new();
    private readonly StringBuilder _stdout = new();
    private readonly StringBuilder _stderr = new();
    private readonly TaskCompletionSource<int> _exitSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _exitCode = -1;
    private bool _killRequested;
    private bool _exitReported;
    private DateTime? _finishedAt;

    /// <summary>Incrementally accumulated stdout. Thread-safe.</summary>
    public string Stdout
    {
        get { lock (_gate) return _stdout.ToString(); }
    }

    /// <summary>Incrementally accumulated stderr. Thread-safe.</summary>
    public string Stderr
    {
        get { lock (_gate) return _stderr.ToString(); }
    }

    /// <summary>Exit code, or -1 while still running.</summary>
    public int ExitCode
    {
        get
        {
            lock (_gate)
            {
                if (_exitReported)
                    return _exitCode;
            }

            // The exit observer runs asynchronously, so a fast command can already be
            // gone while the reported code is still unset. Read the OS value directly.
            return TryReadExitCode() ?? -1;
        }
    }

    /// <summary>Current state of the command.</summary>
    public BackgroundCommandState State
    {
        get
        {
            lock (_gate)
            {
                if (_killRequested)
                    return BackgroundCommandState.Killed;
                if (_exitReported)
                    return BackgroundCommandState.Completed;
            }

            return HasExitedQuietly()
                ? BackgroundCommandState.Completed
                : BackgroundCommandState.Running;
        }
    }

    /// <summary>True while the process is still alive.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                if (_killRequested || _exitReported)
                    return false;
            }

            return !HasExitedQuietly();
        }
    }

    /// <summary>
    /// Seconds from launch until the command finished, or until now while it is running.
    /// Frozen at exit so a finished task does not appear to take longer every time it is
    /// polled.
    /// </summary>
    public double ElapsedSeconds
    {
        get
        {
            DateTime end;
            lock (_gate) end = _finishedAt ?? DateTime.Now;
            return Math.Max(0, (end - StartedAt).TotalSeconds);
        }
    }

    /// <summary>Completes with the exit code once the process is gone.</summary>
    internal Task<int> ExitTask => _exitSignal.Task;

    internal void AppendStdout(string text)
    {
        lock (_gate)
        {
            // Cap retained output so a chatty process cannot exhaust memory.
            if (_stdout.Length < MaxRetainedChars)
                _stdout.Append(text);
        }
    }

    internal void AppendStderr(string text)
    {
        lock (_gate)
        {
            if (_stderr.Length < MaxRetainedChars)
                _stderr.Append(text);
        }
    }

    /// <summary>Records the exit code and wakes anyone waiting on <see cref="ExitTask"/>.</summary>
    internal void MarkExited(int code)
    {
        lock (_gate)
        {
            _exitCode = code;
            _exitReported = true;
            _finishedAt ??= DateTime.Now;
        }

        _exitSignal.TrySetResult(code);
    }

    internal void MarkKilled()
    {
        lock (_gate)
        {
            _killRequested = true;
            _finishedAt ??= DateTime.Now;
        }
    }

    /// <summary>
    /// <c>Process.HasExited</c> without throwing once the handle has been disposed, which
    /// happens after <see cref="BackgroundCommandManager.CleanupCompleted"/>. A disposed
    /// handle counts as finished.
    /// </summary>
    private bool HasExitedQuietly()
    {
        try
        {
            return Process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>
    /// Reads the exit code from the OS when the process is gone, or null while it is still
    /// running (or the handle is already disposed).
    /// </summary>
    private int? TryReadExitCode()
    {
        try
        {
            return Process.HasExited ? Process.ExitCode : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return null;
        }
    }

    private const int MaxRetainedChars = 256_000;
}

/// <summary>
/// Manages the lifetime of background commands so long-running processes can be
/// started without blocking the agent turn. Tracks every started process, drains
/// its output in the background, and lets the model query/kill tasks by id.
/// </summary>
public sealed class BackgroundCommandManager : IDisposable
{
    private readonly ConcurrentDictionary<string, BackgroundCommand> _commands = new();
    private readonly WorkspaceContext _workspace;
    private long _sequence;
    private int _idSequence;

    public BackgroundCommandManager(WorkspaceContext workspace)
    {
        _workspace = workspace;
    }

    public BackgroundCommandManager(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    /// <summary>Allocates the next short task id (cmd-001, cmd-002, ...).</summary>
    internal string NextId() => $"cmd-{Interlocked.Increment(ref _idSequence):000}";

    /// <summary>All tracked commands, newest first.</summary>
    public IReadOnlyList<BackgroundCommand> All =>
        _commands.Values.OrderByDescending(c => c.Order).ToList();

    /// <summary>Commands that have not finished yet, newest first.</summary>
    public IReadOnlyList<BackgroundCommand> Running =>
        _commands.Values.Where(c => c.IsRunning).OrderByDescending(c => c.Order).ToList();

    /// <summary>Looks up a command by id.</summary>
    public BackgroundCommand? Find(string id) =>
        _commands.TryGetValue(id, out var command) ? command : null;

    /// <summary>
    /// Starts a command detached from the calling turn and returns a handle to it.
    /// Output pumping continues on background threads after this method returns.
    /// </summary>
    /// <param name="command">Shell command to run.</param>
    /// <param name="id">Unique task id.</param>
    public BackgroundCommand Start(string command, string id)
    {
        var directory = ResolveDirectory();

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        ConfigureShell(psi, command);

        var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch
        {
            // The tool turns the exception into an [ERROR] result, so the half-built
            // process must not keep its OS handle alive.
            process.Dispose();
            throw;
        }

        var handle = new BackgroundCommand(id, command, process, DateTime.Now)
        {
            WorkingDirectory = directory,
            Order = Interlocked.Increment(ref _sequence),
        };

        // Pump both streams to completion on the thread pool; the pump tasks hold
        // the process's stdout/stderr readers so nothing leaks before exit.
        _ = PumpAsync(process.StandardOutput, handle.AppendStdout);
        _ = PumpAsync(process.StandardError, handle.AppendStderr);
        _ = ObserveExitAsync(process, handle);

        _commands[id] = handle;
        return handle;
    }

    /// <summary>
    /// Kills a running command's whole process tree and marks it as killed.
    /// Returns false if the command was already finished or not found.
    /// </summary>
    public bool Kill(string id)
    {
        if (_commands.TryGetValue(id, out var command) && command.IsRunning)
        {
            command.MarkKilled();
            Log.Info("bgcmd", "Killed {0} (pid {1}) after {2:0.#}s", id, SafePid(command.Process), command.ElapsedSeconds);
            KillTree(command.Process);
            return true;
        }

        Log.Debug("bgcmd", "Kill {0} was a no-op (already finished or unknown)", id);
        return false;
    }

    /// <summary>
    /// Awaits a command's exit, giving up after <paramref name="timeout"/>. Returns false
    /// when the id is unknown or the timeout elapsed first, true when the command exited.
    /// Polling with this keeps the model from hammering GetBackgroundCommandOutput.
    /// </summary>
    public async Task<bool> WaitForExitAsync(string id, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!_commands.TryGetValue(id, out var command))
            return false;

        var finished = await Task.WhenAny(command.ExitTask, Task.Delay(timeout, ct));
        return ReferenceEquals(finished, command.ExitTask);
    }

    /// <summary>
    /// Releases resources for commands that have finished. Does not affect running ones.
    /// </summary>
    public void CleanupCompleted()
    {
        foreach (var pair in _commands.ToArray())
        {
            if (!pair.Value.IsRunning)
            {
                if (_commands.TryRemove(pair.Key, out var removed))
                    DisposeQuietly(removed.Process);
            }
        }
    }

    /// <summary>Kills and disposes every tracked command. Used on shutdown.</summary>
    public void Dispose()
    {
        var running = _commands.Values.Count(c => c.IsRunning);
        if (running > 0)
            Log.Info("bgcmd", $"Shutting down: killing {running} still-running background command(s)");

        foreach (var pair in _commands.Values)
        {
            pair.MarkKilled();
            KillTree(pair.Process);
            DisposeQuietly(pair.Process);
        }
        _commands.Clear();
        GC.SuppressFinalize(this);
    }

    private static async Task ObserveExitAsync(Process process, BackgroundCommand handle)
    {
        try
        {
            await process.WaitForExitAsync();
            var code = SafeExitCode(process);
            handle.MarkExited(code);

            if (code == 0)
            {
                Log.Info("bgcmd",
                    "{0} exited 0 after {1:0.#}s: {2}",
                    handle.Id,
                    handle.ElapsedSeconds,
                    LogFormatter.OneLine(handle.Command));
            }
            else
            {
                // A non-zero exit is what a failed build or test run looks like from here.
                Log.Warning("bgcmd",
                    $"{handle.Id} exited {code} after {handle.ElapsedSeconds:0.#}s: " +
                    $"{LogFormatter.OneLine(handle.Command)} | " +
                    $"stderr: {LogFormatter.OneLine(Truncate(handle.Stderr, 500))}");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The process may have been killed or disposed mid-turn; the state machine
            // still resolves to a finished state.
            Log.Debug("bgcmd", "{0} exit could not be observed: {1}", handle.Id, ex.Message);
            handle.MarkExited(-1);
        }
    }

    /// <summary>Truncates text for a log line.</summary>
    private static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text!.Length <= maxChars)
            return text ?? string.Empty;

        return string.Concat(text.AsSpan(0, maxChars), $"… (+{text.Length - maxChars} chars)");
    }

    /// <summary>Pid for the log, or -1 when the handle cannot report one.</summary>
    private static int SafePid(Process process)
    {
        try { return process.HasExited ? -1 : process.Id; }
        catch (Exception) { return -1; }
    }

    private static async Task PumpAsync(StreamReader reader, Action<string> sink)
    {
        try
        {
            char[] buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
                sink(new string(buffer, 0, read));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // A pipe closed by the dying process is normal, not an error.
        }
        finally
        {
            DisposeQuietly(reader);
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch { /* already gone */ }
        }
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.HasExited ? process.ExitCode : -1; }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { return -1; }
    }

    private static void DisposeQuietly(IDisposable? disposable)
    {
        try { disposable?.Dispose(); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { /* best effort */ }
    }

    private string ResolveDirectory()
    {
        try
        {
            var directory = _workspace.CurrentDirectory;
            return System.IO.Directory.Exists(directory)
                ? System.IO.Path.GetFullPath(directory)
                : Environment.CurrentDirectory;
        }
        catch (ArgumentException)
        {
            return Environment.CurrentDirectory;
        }
    }

    private static void ConfigureShell(ProcessStartInfo psi, string command) =>
        ShellConfiguration.Configure(psi, command);
}