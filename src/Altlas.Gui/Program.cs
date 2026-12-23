using Avalonia;
using Altlas.Core;
using Altlas.Core.Logging;

namespace Altlas.Gui;

internal static class Program
{
    /// <summary>
    /// Id of the session this launch opens. Chosen before logging starts so the log file is
    /// named after the session it describes and the two can be matched by name.
    /// </summary>
    public static string SessionId { get; } = SessionStore.NewSessionId();

    // Avalonia configuration, don't remove; also used by visual designer.
    [STAThread]
    public static void Main(string[] args)
    {
        // Logging is set up before the window exists so a startup failure — a missing config,
        // an unresolvable model — leaves a record instead of only an error banner.
        Log.Configure(runId: SessionId);
        Log.AttachShutdownFlush();
        Log.Info("app",
            $"Altlas GUI starting | session={SessionId} | " +
            $"arguments: {(args.Length == 0 ? "(none)" : string.Join(' ', args))}");

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Error("app", "The GUI terminated with an unhandled exception", ex);
            throw;
        }
        finally
        {
            Log.Info("app", "Altlas GUI exiting");
            Log.Flush();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
