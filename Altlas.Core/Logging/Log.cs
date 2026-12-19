namespace Altlas.Core.Logging;

/// <summary>
/// The logging facade. Every call site in Altlas goes through here, so nothing outside this
/// file needs to know which sinks exist or how they are configured.
/// </summary>
/// <remarks>
/// <para>
/// Logging is <b>off</b> until <see cref="Configure"/> runs (the default is
/// <see cref="NullLogger"/>), so a library type used by tests, or a code path reached before
/// startup finishes, can log unconditionally without any setup and without ever throwing.
/// </para>
/// <para>
/// <see cref="Configure"/> replaces whatever logger was installed and returns it, so a caller
/// can dispose the previous one. Calling it twice is allowed: the first logger is disposed.
/// </para>
/// <para>
/// Every write is guarded: a sink that throws is swallowed, so a broken log can never turn a
/// recovered situation into a crashed run.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// Log.Info("engine", "Turn finished");
/// Log.Error("tool", "ExecuteCommand failed", exception);
/// Log.Debug("engine", "Request payload ~{0} tokens", tokens);
/// </code>
/// </example>
public static class Log
{
    private static ILogger _current = NullLogger.Instance;
    private static readonly object Gate = new();

    /// <summary>The logger currently installed. Never null.</summary>
    public static ILogger Current
    {
        get
        {
            lock (Gate) return _current;
        }
    }

    /// <summary>True when logging is active (some sink accepts entries).</summary>
    public static bool IsEnabled => Current.MinimumLevel < LogLevel.None;

    /// <summary>
    /// Installs a logger built from <paramref name="options"/>, disposing the previous one.
    /// </summary>
    /// <param name="options">Directory, level and retention to use. Null reads the environment.</param>
    /// <param name="runId">Id stamped onto every entry; generated when null.</param>
    /// <returns>
    /// The file sink created, or null when logging was turned off or could not start — in
    /// which case logging silently stays off and the reason is written to the diagnostics file.
    /// </returns>
    public static FileLogSink? Configure(LogOptions? options = null, string? runId = null)
    {
        options ??= LogOptions.FromEnvironment();

        FileLogSink? sink = null;

        try
        {
            // LogLevel.None is the highest value, so "logging off" means exactly that level.
            if (options.MinimumLevel != LogLevel.None)
            {
                var id = string.IsNullOrWhiteSpace(runId) ? NewRunId() : runId.Trim();

                if (SafeResolve(options.ResolvedDirectory) is { } directory)
                {
                    sink = CreateUsableSink(directory, options, id);

                    if (sink is null)
                    {
                        LogDiagnostics.Report(
                            $"logging disabled: no usable directory for '{directory}'");
                    }
                }
                else
                {
                    LogDiagnostics.Report("logging disabled: the log path could not be resolved");
                }
            }
        }
        catch (Exception ex)
        {
            // Configure must never take the process down: fall back to no logging.
            LogDiagnostics.Report($"logging setup failed: {ex.GetType().Name}: {ex.Message}");
            sink?.Dispose();
            sink = null;
        }

        var previous = Install(sink);

        // The previous logger belongs to whoever installed it; release it now that nothing
        // points at it. Outside the gate so a slow sink cannot hold it.
        DisposeQuietly(previous);

        return sink;
    }

    /// <summary>
    /// Creates a sink for <paramref name="directory"/>, retrying in a per-user location when
    /// the directory cannot be written to. Returns null when neither works.
    /// </summary>
    /// <remarks>
    /// The fallback matters for an installed CLI: a program folder under <c>Program Files</c>
    /// is normally read-only for a standard user, so <c>logs</c> next to the executable cannot
    /// be created and logging would be lost entirely.
    /// </remarks>
    private static FileLogSink? CreateUsableSink(
        string directory,
        LogOptions options,
        string runId)
    {
        var sink = new FileLogSink(directory, options.MinimumLevel, options.RetainDays, runId);
        if (!sink.IsDisabled)
            return sink;

        var reason = sink.DisabledReason;
        sink.Dispose();

        var fallback = SafeResolve(LogOptions.FallbackDirectory);
        if (fallback is null || string.Equals(fallback, directory, StringComparison.Ordinal))
        {
            LogDiagnostics.Report($"no usable log directory ({reason})");
            return null;
        }

        var fallbackSink = new FileLogSink(fallback, options.MinimumLevel, options.RetainDays, runId);
        if (fallbackSink.IsDisabled)
        {
            LogDiagnostics.Report($"no usable log directory ({reason}; fallback also failed)");
            fallbackSink.Dispose();
            return null;
        }

        // Worth recording: logs are not where the caller expected them.
        LogDiagnostics.Report($"log directory '{directory}' is not writable ({reason}); using '{fallback}'");
        return fallbackSink;
    }

    /// <summary>Installs <paramref name="logger"/> and returns the logger it replaced.</summary>
    private static ILogger Install(ILogger? logger)
    {
        lock (Gate)
        {
            var previous = _current;
            _current = logger ?? NullLogger.Instance;
            return previous;
        }
    }

    private static void DisposeQuietly(ILogger? logger)
    {
        if (logger is null || ReferenceEquals(logger, NullLogger.Instance))
            return;

        try { logger.Dispose(); }
        catch (Exception) { /* best effort */ }
    }

    /// <summary>Installs a ready-made logger, disposing the previous one. Used by tests.</summary>
    public static void Use(ILogger? logger) => DisposeQuietly(Install(logger));

    /// <summary>
    /// Drops the current logger without flushing it, and returns it. The caller owns the
    /// returned sink and should dispose it. Used at shutdown.
    /// </summary>
    public static ILogger Detach()
    {
        lock (Gate)
        {
            var current = _current;
            _current = NullLogger.Instance;
            return current;
        }
    }

    /// <summary>Tracing detail. Dropped unless the level is <see cref="LogLevel.Debug"/>.</summary>
    public static void Debug(string category, string message) =>
        Write(LogLevel.Debug, category, message, null);

    /// <summary>Tracing detail, formatted like <see cref="string.Format(string, object?)"/>.</summary>
    public static void Debug(string category, string format, object? arg0) =>
        Write(LogLevel.Debug, category, Format(format, arg0), null);

    /// <summary>Tracing detail with two substitutions.</summary>
    public static void Debug(string category, string format, object? arg0, object? arg1) =>
        Write(LogLevel.Debug, category, Format(format, arg0, arg1), null);

    /// <summary>Tracing detail with three substitutions.</summary>
    public static void Debug(string category, string format, object? arg0, object? arg1, object? arg2) =>
        Write(LogLevel.Debug, category, Format(format, arg0, arg1, arg2), null);

    /// <summary>Tracing detail with four substitutions.</summary>
    public static void Debug(string category, string format, object? arg0, object? arg1, object? arg2, object? arg3) =>
        Write(LogLevel.Debug, category, Format(format, arg0, arg1, arg2, arg3), null);

    /// <summary>Milestone worth keeping. The default level.</summary>
    public static void Info(string category, string message) =>
        Write(LogLevel.Info, category, message, null);

    /// <summary>Milestone, formatted like <see cref="string.Format(string, object?)"/>.</summary>
    public static void Info(string category, string format, object? arg0) =>
        Write(LogLevel.Info, category, Format(format, arg0), null);

    /// <summary>Milestone with two substitutions.</summary>
    public static void Info(string category, string format, object? arg0, object? arg1) =>
        Write(LogLevel.Info, category, Format(format, arg0, arg1), null);

    /// <summary>Milestone with three substitutions.</summary>
    public static void Info(string category, string format, object? arg0, object? arg1, object? arg2) =>
        Write(LogLevel.Info, category, Format(format, arg0, arg1, arg2), null);

    /// <summary>Milestone with four substitutions.</summary>
    public static void Info(string category, string format, object? arg0, object? arg1, object? arg2, object? arg3) =>
        Write(LogLevel.Info, category, Format(format, arg0, arg1, arg2, arg3), null);

    /// <summary>Something unexpected that was recovered from.</summary>
    public static void Warning(string category, string message) =>
        Write(LogLevel.Warning, category, message, null);

    /// <summary>Warning, formatted like <see cref="string.Format(string, object?)"/>.</summary>
    public static void Warning(string category, string format, object? arg0) =>
        Write(LogLevel.Warning, category, Format(format, arg0), null);

    /// <summary>Warning with two substitutions.</summary>
    public static void Warning(string category, string format, object? arg0, object? arg1) =>
        Write(LogLevel.Warning, category, Format(format, arg0, arg1), null);

    /// <summary>Warning with three substitutions.</summary>
    public static void Warning(string category, string format, object? arg0, object? arg1, object? arg2) =>
        Write(LogLevel.Warning, category, Format(format, arg0, arg1, arg2), null);

    /// <summary>Warning with four substitutions.</summary>
    public static void Warning(string category, string format, object? arg0, object? arg1, object? arg2, object? arg3) =>
        Write(LogLevel.Warning, category, Format(format, arg0, arg1, arg2, arg3), null);

    /// <summary>Something unexpected, with the failure that caused it.</summary>
    public static void Warning(string category, string message, Exception exception) =>
        Write(LogLevel.Warning, category, message, exception);

    /// <summary>A failure that ended an operation.</summary>
    public static void Error(string category, string message) =>
        Write(LogLevel.Error, category, message, null);

    /// <summary>Error, formatted like <see cref="string.Format(string, object?)"/>.</summary>
    public static void Error(string category, string format, object? arg0) =>
        Write(LogLevel.Error, category, Format(format, arg0), null);

    /// <summary>Error with two substitutions.</summary>
    public static void Error(string category, string format, object? arg0, object? arg1) =>
        Write(LogLevel.Error, category, Format(format, arg0, arg1), null);

    /// <summary>A failure that ended an operation, with its exception and stack trace.</summary>
    public static void Error(string category, string message, Exception exception) =>
        Write(LogLevel.Error, category, message, exception);

    /// <summary>
    /// Writes an entry, swallowing anything a sink raises. The only method that actually
    /// writes; every helper above funnels into it.
    /// </summary>
    public static void Write(LogLevel level, string category, string message, Exception? exception = null)
    {
        if (level < Current.MinimumLevel)
            return;

        try
        {
            Current.Write(level, category ?? string.Empty, message ?? string.Empty, exception);
        }
        catch (Exception)
        {
            // Logging must never break the run it describes.
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/>, logging any exception it raises and rethrowing it.
    /// Use around a block whose failure would otherwise be invisible.
    /// </summary>
    /// <param name="category">Subsystem tag.</param>
    /// <param name="message">What was being attempted.</param>
    /// <param name="action">The work to run.</param>
    public static void Guard(string category, string message, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        try
        {
            action();
        }
        catch (Exception ex)
        {
            Error(category, message, ex);
            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/>, logging any exception it raises and returning false.
    /// Use for best-effort work that must not fault the caller (a session save, a prune).
    /// </summary>
    /// <param name="category">Subsystem tag.</param>
    /// <param name="message">What was being attempted.</param>
    /// <param name="action">The work to run.</param>
    /// <param name="failureMessage">Message used when the log entry should describe the failure.</param>
    /// <returns>True when the action completed; false when it threw.</returns>
    public static bool Try(
        string category,
        string message,
        Action action,
        string? failureMessage = null)
    {
        ArgumentNullException.ThrowIfNull(action);

        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            Warning(category, failureMessage ?? message, ex);
            return false;
        }
    }

    /// <summary>
    /// Logs a run id for the current process, or null when logging is off. Lets a log
    /// reader correlate entries that belong to one launch.
    /// </summary>
    /// <summary>
    /// Installs process-shutdown hooks that flush the log, so entries still queued when the
    /// process exits (or crashes) reach the file instead of being lost with the heap.
    /// Safe to call more than once.
    /// </summary>
    public static void AttachShutdownFlush()
    {
        try
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception exception)
                    Error("runtime", "Unhandled exception terminated the process", exception);

                Flush();
            };
        }
        catch (Exception)
        {
            // Hooks are a best-effort safety net; failing to install them is not fatal.
        }
    }

    /// <summary>
    /// Flushes the current logger's buffers without detaching it. No-op when logging is off.
    /// </summary>
    public static void Flush()
    {
        try
        {
            if (Current is FileLogSink sink)
                sink.Flush();
        }
        catch (Exception)
        {
            // Flushing at shutdown cannot be reported anywhere.
        }
    }

    /// <summary>
    /// Retargets the log to <paramref name="runId"/>, so later entries go to that file and are
    /// stamped with it. No-op when logging is off or the sink cannot switch.
    /// </summary>
    /// <remarks>
    /// Used when the conversation moves to a new session: the log file is named after the
    /// session, so a log and the session it describes can be matched by name. Never throws —
    /// a failed switch leaves the current file in place.
    /// </remarks>
    public static void UseRunId(string? runId)
    {
        try
        {
            if (Current is FileLogSink sink)
                sink.UseRunId(runId);
        }
        catch (Exception)
        {
            // Logging must never break the run it describes.
        }
    }

    /// <summary>
    /// Id currently used for the log file name and stamped onto entries, or null when
    /// logging is off.
    /// </summary>
    public static string? CurrentRunId => Current is FileLogSink sink ? sink.CurrentRunId : null;

    /// <summary>
    /// Normalizes a directory path, returning null when it cannot be used at all (an invalid
    /// path rather than an unwritable one — an unwritable path is handled by the sink).
    /// </summary>
    private static string? SafeResolve(string directory)
    {
        try
        {
            return System.IO.Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or System.IO.PathTooLongException
            or NotSupportedException or System.Security.SecurityException)
        {
            LogDiagnostics.Report($"the log path '{directory}' is not usable: {ex.Message}");
            return null;
        }
    }

    private static string Format(string format, object? arg0)
    {
        try
        {
            return string.Format(format, arg0);
        }
        catch (FormatException)
        {
            // A malformed placeholder must not hide the message the caller meant to log.
            return format;
        }
    }

    private static string Format(string format, object? arg0, object? arg1) =>
        SafeFormat(format, [arg0, arg1]);

    private static string Format(string format, object? arg0, object? arg1, object? arg2) =>
        SafeFormat(format, [arg0, arg1, arg2]);

    private static string Format(string format, object? arg0, object? arg1, object? arg2, object? arg3) =>
        SafeFormat(format, [arg0, arg1, arg2, arg3]);

    private static string SafeFormat(string format, object?[] args)
    {
        try
        {
            return string.Format(format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    /// <summary>
    /// Short id for one process run: <c>yyyyMMdd-HHmmss</c> plus four random characters, so
    /// two launches in the same second are still distinguishable.
    /// </summary>
    internal static string NewRunId()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        return $"{stamp}-{Guid.NewGuid():N}"[..(stamp.Length + 5)];
    }
}