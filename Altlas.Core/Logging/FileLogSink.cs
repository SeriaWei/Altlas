using System.Collections.Concurrent;
using System.Text;

namespace Altlas.Core.Logging;

/// <summary>
/// Writes log entries to one file per day: <c>&lt;directory&gt;\altlas-yyyyMMdd.log</c>.
/// </summary>
/// <remarks>
/// Robustness notes, since a logger that fails takes the agent down with it:
/// <list type="bullet">
/// <item><description>
/// Entries are queued and written by a single background thread, so a turn never waits on
/// disk and a slow or wedged file system cannot stall the REPL or the agent loop.
/// </description></item>
/// <item><description>
/// Every I/O failure is counted and reported at most a few times, then the sink goes quiet.
/// A log directory that cannot be created disables the sink instead of throwing.
/// </description></item>
/// <item><description>
/// The queue is bounded: when the writer cannot keep up, entries are dropped rather than
/// growing the heap without limit.
/// </description></item>
/// <item><description>
/// The file is opened with <c>FileShare.ReadWrite</c> and appended to, so the CLI and the GUI
/// (or two CLI runs) can write to the same daily file without locking each other out.
/// </description></item>
/// <item><description>
/// The stream is flushed and closed on dispose, so the last entries survive a clean exit.
/// </description></item>
/// <item><description>
/// Old files are pruned once at startup by age; a per-write sweep would be pure overhead.
/// </description></item>
/// </list>
/// </remarks>
public sealed class FileLogSink : ILogger, ILogSink, IDisposable
{
    /// <summary>Upper bound on queued entries, so a stalled writer cannot exhaust memory.</summary>
    private const int MaxQueuedEntries = 8_192;

    /// <summary>Write failures reported before the sink stops trying to report.</summary>
    private const int MaxReportedFailures = 3;

    private readonly string _directory;
    private readonly LogLevel _minimumLevel;
    private readonly int _retainDays;
    private readonly string _runId;
    private readonly ConcurrentQueue<LogEntry> _queue = new();
    private readonly ManualResetEventSlim _workAvailable = new(false);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Thread _writerThread;

    // Guards the writer stream and the day it belongs to. Only the writer thread and
    // Dispose touch these.
    private readonly object _gate = new();

    private StreamWriter? _writer;

    /// <summary>Date of the file currently open; <c>default</c> means "none open yet".</summary>
    private DateTime _openFileDate = DateTime.MinValue;
    private bool _writeFailed;
    private int _reportedFailures;
    private long _droppedEntries;

    /// <param name="directory">Directory holding the log files; created on first use.</param>
    /// <param name="minimumLevel">Level below which entries are dropped.</param>
    /// <param name="retainDays">Age in days beyond which files are deleted at startup.</param>
    /// <param name="runId">Id stamped onto every entry, identifying one process run.</param>
    public FileLogSink(
        string directory,
        LogLevel minimumLevel = LogLevel.Info,
        int retainDays = LogOptions.DefaultRetainDays,
        string? runId = null)
    {
        _directory = directory;
        _minimumLevel = minimumLevel;
        _retainDays = Math.Max(0, retainDays);
        _runId = runId ?? string.Empty;
        DisabledReason = TryPrepare(out var reason) ? null : reason;

        // Background thread: it must never keep the process alive.
        _writerThread = new Thread(WriteLoop)
        {
            IsBackground = true,
            Name = "altlas-log-writer",
        };

        if (DisabledReason is null)
            _writerThread.Start();
    }

    /// <summary>Absolute path of the directory this sink writes into.</summary>
    public string DirectoryPath => _directory;

    /// <summary>
    /// Why logging is off, or null when it works. Set when the directory could not be
    /// prepared (bad path, no permission, disk full).
    /// </summary>
    public string? DisabledReason { get; }

    /// <summary>True when the sink could not start.</summary>
    public bool IsDisabled => DisabledReason is not null;

    /// <summary>Entries dropped because the queue was full.</summary>
    public long DroppedEntries => Interlocked.Read(ref _droppedEntries);

    public LogLevel MinimumLevel => _minimumLevel;

    /// <summary>
    /// Queues an entry. Returns immediately and never throws; entries arriving while the
    /// queue is full are dropped (and counted) rather than blocking the caller.
    /// </summary>
    public void Write(LogEntry entry)
    {
        if (IsDisabled || entry.Level < _minimumLevel)
            return;

        if (_queue.Count >= MaxQueuedEntries)
        {
            Interlocked.Increment(ref _droppedEntries);
            return;
        }

        _queue.Enqueue(entry);

        // Best effort: the writer also polls every 250 ms, so losing this wake-up only costs
        // latency. Guarding it means a late log call from a straggling thread (a subagent
        // finishing as the process exits) cannot fault on a disposed handle.
        try
        {
            _workAvailable.Set();
        }
        catch (ObjectDisposedException)
        {
            // Shutting down.
        }
    }

    /// <summary>
    /// Queues an entry with the caller's level, category, message and optional exception.
    /// </summary>
    public void Write(LogLevel level, string category, string message, Exception? exception = null) =>
        Write(new LogEntry(DateTimeOffset.Now, level, category, message, exception, _runId));

    /// <summary>
    /// Flushes and closes the sink. Queued entries are drained first, bounded so shutdown
    /// cannot hang on a wedged file system.
    /// </summary>
    public void Dispose()
    {
        if (_shutdown.IsCancellationRequested)
            return;

        try
        {
            _shutdown.Cancel();
            _workAvailable.Set();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        // The writer drains and closes the stream itself; wait briefly for it.
        try
        {
            if (!_writerThread.Join(TimeSpan.FromSeconds(2)))
                CloseWriterQuietly();
        }
        catch (Exception)
        {
            CloseWriterQuietly();
        }
        finally
        {
            _workAvailable.Dispose();
            _shutdown.Dispose();
        }
    }

    // ------------------------------------------------------------- writer thread

    private void WriteLoop()
    {
        var token = _shutdown.Token;

        while (true)
        {
            try
            {
                while (_queue.TryDequeue(out var entry))
                    WriteEntry(entry);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ReportFailure(ex);
            }

            if (token.IsCancellationRequested && _queue.IsEmpty)
                break;

            // Wake on new work, on shutdown, or after a short timeout (which re-checks the
            // cancellation flag and picks up a midnight rollover). The handles may already be
            // disposed if Dispose timed out waiting for this thread, so every touch is guarded
            // and a disposed handle simply ends the loop.
            try
            {
                _workAvailable.Reset();
                if (token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(250)))
                    continue;

                _workAvailable.Set();
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }

        // Final drain, so entries queued just before shutdown still reach the file.
        while (_queue.TryDequeue(out var entry))
        {
            try
            {
                WriteEntry(entry);
            }
            catch (Exception)
            {
                break;
            }
        }

        CloseWriterQuietly();
    }

    private void WriteEntry(LogEntry entry)
    {
        lock (_gate)
        {
            WriteEntryLocked(entry);
        }
    }

    /// <summary>
    /// Writes one entry, opening or rolling over the day's file when needed. Must be called
    /// under <see cref="_gate"/>.
    /// </summary>
    private void WriteEntryLocked(LogEntry entry)
    {
        if (_writeFailed)
            return;

        var today = DateTime.Today;

        // Roll over at midnight, or whenever the date changed while the process was idle.
        // The first entry of a run opens the file: _openFileDate starts unset.
        if (_writer is null || today != _openFileDate)
            OpenFile(today, entry.Timestamp);

        _writer!.Write(LogFormatter.Format(entry));
        _writer.Write(Environment.NewLine);
    }

    /// <summary>
    /// Opens the file for <paramref name="date"/>, closing the previous one. Must be called
    /// under <see cref="_gate"/>.
    /// </summary>
    /// <param name="date">The day whose file to open.</param>
    /// <param name="firstEntryTimestamp">
    /// When the file is new, the timestamp of the entry that triggered it, so the banner is
    /// never dated after the first line beneath it.
    /// </param>
    private void OpenFile(DateTime date, DateTimeOffset? firstEntryTimestamp = null)
    {
        try
        {
            _writer?.Flush();
            _writer?.Dispose();
            _writer = null;

            _openFileDate = date;
            Directory.CreateDirectory(_directory);

            var path = PathFor(date);
            var isNewFile = !File.Exists(path);

            // Append + shared write: a second process may hold this same daily file open.
            var stream = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 16 * 1024);

            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (isNewFile)
            {
                // A banner so a fresh file reads as one run even when several processes share it.
                _writer.Write(LogFormatter.Format(new LogEntry(
                    firstEntryTimestamp ?? DateTimeOffset.Now,
                    LogLevel.Info,
                    "log",
                    $"--- Altlas log started (run {_runId}, level {_minimumLevel}) ---",
                    RunId: _runId)));
                _writer.Write(Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or PathTooLongException)
        {
            _writer = null;
            _writeFailed = true;
            ReportFailure(ex);
        }
    }

    /// <summary>Path of the daily log file for <paramref name="date"/>.</summary>
    internal string PathFor(DateTime date) =>
        System.IO.Path.Combine(_directory, $"altlas-{date:yyyyMMdd}.log");

    /// <summary>Creates the directory and prunes old files. Returns false with the reason.</summary>
    private bool TryPrepare(out string reason)
    {
        reason = string.Empty;

        try
        {
            Directory.CreateDirectory(_directory);
            PruneOldFiles();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>Deletes files older than <see cref="_retainDays"/> days. Best effort.</summary>
    private void PruneOldFiles()
    {
        if (_retainDays <= 0 || !Directory.Exists(_directory))
            return;

        var cutoff = DateTime.Today.AddDays(-_retainDays);

        foreach (var file in Directory.EnumerateFiles(_directory, "altlas-*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file that cannot be deleted is simply left in place.
            }
        }
    }

    /// <summary>Reports a failure to the diagnostic channel, at most a few times.</summary>
    private void ReportFailure(Exception ex)
    {
        var count = Interlocked.Increment(ref _reportedFailures);
        if (count > MaxReportedFailures)
            return;

        try
        {
            LogDiagnostics.Report(
                $"logging failed ({count}/{MaxReportedFailures}): " +
                $"{ex.GetType().Name}: {LogFormatter.OneLine(ex.Message)}");
        }
        catch (Exception)
        {
            // Nothing left to report to.
        }
    }

    /// <summary>
    /// Writes out everything queued so far, flushes, and closes the file. Entries are drained
    /// synchronously rather than left to the writer thread, so a flush at exit can never lose
    /// the tail to a thread that has not been scheduled yet.
    /// </summary>
    public void Flush()
    {
        if (IsDisabled)
            return;

        lock (_gate)
        {
            try
            {
                while (_queue.TryDequeue(out var entry))
                    WriteEntryLocked(entry);

                _writer?.Flush();
            }
            catch (Exception)
            {
                // Nothing useful can be done while flushing the log.
            }
        }
    }

    /// <summary>Flushes and releases the stream. Never throws.</summary>
    private void CloseWriterQuietly()
    {
        lock (_gate)
        {
            try
            {
                _writer?.Flush();
                _writer?.Dispose();
            }
            catch (Exception)
            {
                // The file is gone, full, or locked; the entries are lost by design.
            }

            _writer = null;
        }
    }
}