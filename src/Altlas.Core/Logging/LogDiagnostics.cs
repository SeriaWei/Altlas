using System.Security.Cryptography;
using System.Text;

namespace Altlas.Core.Logging;

/// <summary>
/// Diagnostics that could not be written to the session log because the log directory
/// itself is unusable. Kept in a tiny separate file so a broken log folder is still
/// discoverable after the fact.
/// </summary>
/// <remarks>
/// Writes are best effort and never throw: if even this fails, the message is lost and the
/// run continues. Nothing here is on a hot path — it is only used when logging is broken.
/// </remarks>
public static class LogDiagnostics
{
    /// <summary>How long to wait for another instance to finish appending.</summary>
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private static readonly object Gate = new();

    /// <summary>Path of the diagnostics file, next to the resolved log directory.</summary>
    public static string Path => System.IO.Path.Combine(
        LogOptions.ResolveDirectory(null),
        "altlas-diagnostics.log");

    /// <summary>Records one line. Never throws.</summary>
    public static void Report(string message)
    {
        try
        {
            var path = Path;
            var directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                System.IO.Directory.CreateDirectory(directory);

            lock (Gate)
            {
                AppendLine(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {LogFormatter.OneLine(message)}" +
                    Environment.NewLine);
            }
        }
        catch (Exception)
        {
            // Diagnostics about broken logging cannot themselves be reported.
        }
    }

    /// <summary>
    /// Appends one line while holding a cross-process lock named after the file.
    /// </summary>
    /// <remarks>
    /// Seeking to the end and writing is not enough on its own: two instances doing it at the
    /// same moment both seek to the same offset and one line overwrites the other. The mutex
    /// is what makes "seek, write, flush" one step across processes — and a line is written
    /// whole or not at all, never torn in half by an interleaved writer.
    /// </remarks>
    private static void AppendLine(string path, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        using var guard = new FileLock(path);

        if (!guard.TryAcquire(LockTimeout))
            return;

        using var stream = new System.IO.FileStream(
            path,
            System.IO.FileMode.Append,
            System.IO.FileAccess.Write,
            System.IO.FileShare.ReadWrite,
            bufferSize: 1);

        stream.Seek(0, System.IO.SeekOrigin.End);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    /// <summary>
    /// A named mutex keyed by the log file's full path, so instances that write the same file
    /// share one lock and instances writing different files do not wait for each other.
    /// </summary>
    private sealed class FileLock : IDisposable
    {
        private readonly Mutex _mutex;
        private bool _acquired;

        public FileLock(string path)
        {
            _mutex = new Mutex(false, NameFor(path));
        }

        private static string NameFor(string path)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(path).ToLowerInvariant()));
            return "altlas-log-" + Convert.ToHexString(hash)[..32];
        }

        /// <summary>
        /// Waits for the lock. An abandoned mutex means the previous owner died mid-write — the
        /// lock is ours now, which is the whole point of the retry.
        /// </summary>
        public bool TryAcquire(TimeSpan timeout)
        {
            try
            {
                _acquired = _mutex.WaitOne(timeout);
                return _acquired;
            }
            catch (AbandonedMutexException)
            {
                _acquired = true;
                return true;
            }
            catch (Exception)
            {
                // No permission for the namespace, or a disposed handle: proceed without it
                // rather than lose the line. The seek below still limits the damage.
                return true;
            }
        }

        public void Dispose()
        {
            try
            {
                if (_acquired)
                    _mutex.ReleaseMutex();
            }
            catch (Exception)
            {
                // Released by a thread that no longer owns it; nothing useful to do.
            }

            _mutex.Dispose();
        }
    }
}
