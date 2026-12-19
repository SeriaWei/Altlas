using System.Collections.Concurrent;
using System.Text;

namespace Altlas.Core.Logging;

/// <summary>
/// Writes log entries to one file per run: <c>&lt;directory&gt;\&lt;runId&gt;.log</c>, where
/// the run id starts with the date.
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
/// Every run writes its own file, keyed by the run id: concurrent instances (CLI and GUI, or
/// two CLI runs) never share a file, so no two processes can interleave or overwrite each
/// other's bytes. The file is still opened with <c>FileShare.ReadWrite</c> so a running
/// instance never locks a reader (a log viewer, <c>Get-Content</c>) out.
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
    private readonly ConcurrentQueue<LogEntry> _queue = new();
    private readonly ManualResetEventSlim _workAvailable = new(false);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Thread _writerThread;

    // Guards the writer stream and the id it belongs to. Only the writer thread, Dispose and
    // UseRunId touch these.
    private readonly object _gate = new();

    private StreamWriter? _writer;

    /// <summary>
    /// Id stamped onto entries and used as the file name. Replaced by <see cref="UseRunId"/>
    /// when the conversation starts a new session, so a log file always names the session it
    /// describes. Volatile because entries are stamped on the caller's thread while the switch
    /// happens under <see cref="_gate"/>.
    /// </summary>
    private volatile string _runId;

    /// <summary>
    /// <see cref="_runId"/> made safe to use inside a file name, and never empty. Distinct
    /// processes must not collide here, otherwise they would share a file again — which is the
    /// whole thing per-run files exist to prevent.
    /// </summary>
    private string _fileId;

    /// <summary>Set when the file could not be opened; cleared by <see cref="UseRunId"/>.</summary>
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
        _fileId = BuildFileId(_runId);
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
    /// Switches the sink to a new run id: everything still queued is written to the old file,
    /// that file is closed, and later entries go to the file named after <paramref name="runId"/>.
    /// </summary>
    /// <remarks>
    /// Called when the user starts a new session: the log file is named after the session, so
    /// a new conversation must not keep appending to the file of the conversation it replaced.
    /// The banner of the new file says which run and level it belongs to.
    /// </remarks>
    public void UseRunId(string? runId)
    {
        if (IsDisabled)
            return;

        var id = runId ?? string.Empty;
        var fileId = BuildFileId(id);

        if (string.Equals(fileId, _fileId, StringComparison.Ordinal))
            return;

        lock (_gate)
        {
            // Entries queued before the switch belong to the old file, so they are drained
            // there rather than landing in the new session's log.
            try
            {
                while (_queue.TryDequeue(out var entry))
                    WriteEntryLocked(entry);
            }
            catch (Exception)
            {
                // A file that cannot be written is not a reason to skip the switch.
            }

            CloseWriterLocked();

            _runId = id;
            _fileId = fileId;

            // A fresh file gets a fresh chance: a failure on the previous one must not
            // silence the session that just started.
            _writeFailed = false;
            Interlocked.Exchange(ref _reportedFailures, 0);
        }
    }

    /// <summary>Id currently stamped onto entries and used as the file name.</summary>
    public string CurrentRunId => _runId;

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
            // cancellation flag). The handles may already be disposed if Dispose timed out
            // waiting for this thread, so every touch is guarded and a disposed handle simply
            // ends the loop.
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
    /// Writes one entry, opening the run's file on the first entry. Must be called under
    /// <see cref="_gate"/>.
    /// </summary>
    private void WriteEntryLocked(LogEntry entry)
    {
        if (_writeFailed)
            return;

        // One run, one file: there is nothing to roll over. The file stays open until the
        // sink is disposed, so a run that crosses midnight keeps writing to its own file.
        if (_writer is null)
            OpenFile(entry.Timestamp);

        _writer!.Write(LogFormatter.Format(entry));
        _writer.Write(Environment.NewLine);
    }

    /// <summary>
    /// Opens this run's file, replacing the stream if one was left over from a failed write.
    /// Must be called under <see cref="_gate"/>.
    /// </summary>
    /// <param name="firstEntryTimestamp">
    /// When the file is new, the timestamp of the entry that triggered it, so the banner is
    /// never dated after the first line beneath it.
    /// </param>
    private void OpenFile(DateTimeOffset? firstEntryTimestamp = null)
    {
        try
        {
            CloseWriterLocked();

            Directory.CreateDirectory(_directory);

            var path = FilePath;
            var isNewFile = !File.Exists(path);

            // Append + shared write: the name belongs to this run, but a log viewer or an editor
            // may still hold the file open, and that must not stop us writing.
            var stream = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 16 * 1024);

            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (isNewFile)
            {
                // A banner so a file always states which run and level produced it, even when
                // the run id is the process-id fallback.
                _writer.Write(LogFormatter.Format(new LogEntry(
                    firstEntryTimestamp ?? DateTimeOffset.Now,
                    LogLevel.Info,
                    "log",
                    $"--- Altlas log started (run {_fileId}, level {_minimumLevel}) ---",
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

    /// <summary>
    /// Path of this run's log file: <c>&lt;directory&gt;\&lt;runId&gt;.log</c>. The run id
    /// already starts with its date, so the name carries it and no date segment is repeated.
    /// Per-run names are what keeps concurrent instances out of each other's file.
    /// </summary>
    internal string FilePath => System.IO.Path.Combine(_directory, $"{_fileId}.log");

    /// <summary>Largest run id kept in a file name, after sanitizing.</summary>
    private const int MaxFileIdLength = 64;

    /// <summary>
    /// Turns a run id into something safe to put in a file name. Only <c>A-Z</c>, <c>a-z</c>,
    /// <c>0-9</c>, <c>-</c> and <c>_</c> survive; anything else becomes <c>-</c>. A run id
    /// that sanitizes to nothing (null, empty, or all punctuation) falls back to the process id,
    /// which is the one value that is guaranteed to differ between concurrent instances.
    /// </summary>
    internal static string BuildFileId(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
            return Environment.ProcessId.ToString();

        var builder = new StringBuilder(Math.Min(runId.Length, MaxFileIdLength));

        foreach (var c in runId.Trim())
        {
            if (builder.Length >= MaxFileIdLength)
                break;

            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-');
        }

        var cleaned = builder.ToString().Trim('-');

        return cleaned.Length == 0 ? Environment.ProcessId.ToString() : cleaned;
    }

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

        foreach (var file in Directory.EnumerateFiles(_directory, "*.log"))
        {
            if (!IsOwnLogFile(Path.GetFileName(file)))
                continue;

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

    /// <summary>
    /// True when <paramref name="fileName"/> is a log file this sink writes: a generated run id
    /// (<c>yyyyMMdd-HHmmss-XXXX</c>) with a <c>.log</c> extension, or the older daily
    /// <c>altlas-yyyyMMdd.log</c> name, which retention still needs to clear.
    /// </summary>
    /// <remarks>
    /// File names are just the run id, so there is no shared prefix to match on. Anything that
    /// does not have the run id's shape is left alone: the log directory is user-configurable
    /// (<c>ALTLAS_LOG_DIR</c>), and deletion must not reach files Altlas did not write — the
    /// diagnostics file lives in this same folder.
    /// </remarks>
    internal static bool IsOwnLogFile(string fileName)
    {
        const string extension = ".log";

        if (!fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            return false;

        var stem = fileName[..^extension.Length];

        // Run id: <8 digits>-<6 digits>-<suffix>, so the name carries its own date.
        if (stem.Length > 15 && stem[8] == '-' && stem[15] == '-' &&
            AllDigits(stem.AsSpan(0, 8)) && AllDigits(stem.AsSpan(9, 6)))
        {
            return true;
        }

        // Legacy daily name, so upgrading does not strand old files forever.
        return stem.Length == 15 &&
               stem.StartsWith("altlas-", StringComparison.Ordinal) &&
               AllDigits(stem.AsSpan(7, 8));
    }

    private static bool AllDigits(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }

        return true;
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
            CloseWriterLocked();
        }
    }

    /// <summary>
    /// Flushes and releases the stream, leaving <see cref="_writer"/> null so the next entry
    /// opens the file again. Never throws. Must be called under <see cref="_gate"/>.
    /// </summary>
    private void CloseWriterLocked()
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