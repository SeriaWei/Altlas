using System.Text;

namespace Altlas.Core.Logging;

/// <summary>
/// One log entry, as handed to a sink.
/// </summary>
/// <param name="Timestamp">Local time the entry was created.</param>
/// <param name="Level">Severity.</param>
/// <param name="Category">Subsystem tag, e.g. <c>engine</c>, <c>tool</c>, <c>config</c>.</param>
/// <param name="Message">The log message.</param>
/// <param name="Exception">Failure detail, when the entry describes an error.</param>
/// <param name="RunId">Id of the process run, stamped by the sink; empty when unknown.</param>
public sealed record LogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Category,
    string Message,
    Exception? Exception = null,
    string RunId = "");

/// <summary>
/// Receives log entries. Implementations must not throw and must not block for long: the
/// logger swallows sink failures so logging can never break the agent.
/// </summary>
public interface ILogSink : IDisposable
{
    /// <summary>Lowest level this sink accepts.</summary>
    LogLevel MinimumLevel { get; }

    /// <summary>Writes one entry. May be called from worker threads.</summary>
    void Write(LogEntry entry);
}

/// <summary>
/// Minimal logger facade. Keeping call sites on this interface means nothing outside
/// <see cref="Log"/> has to know which sink is configured.
/// </summary>
public interface ILogger
{
    /// <summary>Level below which entries are dropped.</summary>
    LogLevel MinimumLevel { get; }

    /// <summary>Writes an entry unless it is below <see cref="MinimumLevel"/>.</summary>
    void Write(LogLevel level, string category, string message, Exception? exception = null);

    /// <summary>
    /// Releases the logger's resources (an open log file, a writer thread). Disposing is
    /// idempotent; a logger with nothing to release simply does nothing.
    /// </summary>
    void Dispose();
}

/// <summary>
/// Logger that drops everything. The default before <see cref="Log.Configure"/> runs, so an
/// uninitialized logger is harmless instead of throwing — library code and tests can log
/// unconditionally.
/// </summary>
public sealed class NullLogger : ILogger
{
    public static readonly NullLogger Instance = new();

    public LogLevel MinimumLevel => LogLevel.None;

    public void Write(LogLevel level, string category, string message, Exception? exception = null)
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Fan-out logger: filters once against the strictest sink, then forwards to all of them.
/// </summary>
public sealed class CompositeLogger : ILogger
{
    private readonly ILogger[] _sinks;
    private readonly LogLevel _minimumLevel;

    public CompositeLogger(params ILogger[] sinks)
    {
        _sinks = sinks.Length == 0 ? [NullLogger.Instance] : sinks;

        var level = LogLevel.None;
        foreach (var sink in _sinks)
        {
            if (sink.MinimumLevel > level)
                level = sink.MinimumLevel;
        }

        _minimumLevel = level;
    }

    public LogLevel MinimumLevel => _minimumLevel;

    public void Write(LogLevel level, string category, string message, Exception? exception = null)
    {
        if (level < _minimumLevel)
            return;

        foreach (var sink in _sinks)
        {
            try
            {
                sink.Write(level, category, message, exception);
            }
            catch (Exception)
            {
                // One broken sink must not silence the others, or fault the caller.
            }
        }
    }

    /// <summary>Disposes every sink. Idempotent.</summary>
    public void Dispose()
    {
        foreach (var sink in _sinks)
        {
            try { sink.Dispose(); }
            catch (Exception) { /* best effort */ }
        }
    }
}

/// <summary>
/// Renders entries as plain, human-readable text: one line per entry, plus an indented
/// exception block for errors. Deliberately dependency-free.
/// </summary>
public static class LogFormatter
{
    private static readonly string[] LevelTags = ["DBG", "INF", "WRN", "ERR", "---"];

    /// <summary>Renders an entry, optionally prefixed with the run id.</summary>
    public static string Format(LogEntry entry, bool includeRunId = false)
    {
        var tag = entry.Level is >= LogLevel.Debug and <= LogLevel.Error
            ? LevelTags[(int)entry.Level]
            : "---";

        var sb = new StringBuilder(entry.Message.Length + 64);

        if (includeRunId && !string.IsNullOrWhiteSpace(entry.RunId))
            sb.Append('[').Append(entry.RunId).Append(']').Append(' ');

        sb.Append(entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"))
          .Append(' ')
          .Append(tag)
          .Append(' ')
          .Append(entry.Category)
          .Append("  ")
          .Append(OneLine(entry.Message));

        if (entry.Exception is { } exception)
        {
            sb.AppendLine();
            sb.Append(Describe(exception));
        }

        return sb.ToString();
    }

    /// <summary>
    /// The exception, then its inner exceptions, then each stack trace — so a wrapped
    /// provider failure is readable without a debugger.
    /// </summary>
    internal static string Describe(Exception exception)
    {
        var sb = new StringBuilder(256);
        var current = exception;

        for (var depth = 0; current is not null && depth < 8; depth++)
        {
            sb.Append(new string(' ', 6 * depth))
              .Append(current.GetType().Name)
              .Append(": ")
              .Append(OneLine(current.Message))
              .AppendLine();

            if (!string.IsNullOrWhiteSpace(current.StackTrace))
            {
                foreach (var line in current.StackTrace.Split('\n'))
                {
                    var trimmed = line.TrimEnd('\r');
                    if (trimmed.Length > 0)
                        sb.Append("        ").Append(trimmed).AppendLine();
                }
            }

            current = current.InnerException!;
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Collapses newlines so one entry always occupies one line. Public because call sites in
    /// other assemblies log multi-line values (command output, file content) that would
    /// otherwise break the one-entry-one-line format.
    /// </summary>
    public static string OneLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            switch (c)
            {
                case '\r':
                    break;
                case '\n':
                    builder.Append(" \\n ");
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        return builder.ToString();
    }
}