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
                System.IO.File.AppendAllText(
                    path,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {LogFormatter.OneLine(message)}" +
                    Environment.NewLine);
            }
        }
        catch (Exception)
        {
            // Diagnostics about broken logging cannot themselves be reported.
        }
    }
}