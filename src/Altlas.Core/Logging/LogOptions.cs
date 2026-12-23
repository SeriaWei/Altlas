namespace Altlas.Core.Logging;

/// <summary>
/// Where and how the log files are written.
/// </summary>
/// <param name="Directory">
/// Log directory. Defaults to a <c>logs</c> folder next to the executable
/// (<see cref="DefaultDirectory"/>); set explicitly in tests.
/// </param>
/// <param name="MinimumLevel">Lowest level written. <see cref="LogLevel.Debug"/> adds the
/// tracing detail; <see cref="LogLevel.None"/> turns logging off.</param>
/// <param name="RetainDays">Age in days beyond which old files are deleted at startup.</param>
public sealed record LogOptions
{
    /// <summary>Default retention, in days.</summary>
    public const int DefaultRetainDays = 14;

    /// <summary>Environment variable that overrides the log directory.</summary>
    public const string DirectoryVariable = "ALTLAS_LOG_DIR";

    /// <summary>Environment variable that sets the minimum level (<c>debug</c>/<c>info</c>/<c>warn</c>/<c>error</c>/<c>none</c>).</summary>
    public const string LevelVariable = "ALTLAS_LOG_LEVEL";

    /// <summary>Environment variable that changes how many days of files are kept.</summary>
    public const string RetainDaysVariable = "ALTLAS_LOG_RETAIN_DAYS";

    /// <summary>Environment variable that disables logging entirely.</summary>
    public const string DisabledVariable = "ALTLAS_NO_LOG";

    public LogOptions(
        string? Directory = null,
        LogLevel MinimumLevel = LogLevel.Info,
        int RetainDays = DefaultRetainDays)
    {
        this.Directory = Directory;
        this.MinimumLevel = MinimumLevel;
        this.RetainDays = RetainDays;
    }

    public string? Directory { get; init; }

    public LogLevel MinimumLevel { get; init; }

    public int RetainDays { get; init; }

    /// <summary>
    /// The directory actually used: the explicit value, then <c>ALTLAS_LOG_DIR</c>, then
    /// <see cref="DefaultDirectory"/>.
    /// </summary>
    public string ResolvedDirectory => ResolveDirectory(Directory);

    /// <summary>
    /// Default log directory: <c>logs</c> beside the executable.
    /// </summary>
    /// <remarks>
    /// The executable directory is used rather than the working directory so logs land in a
    /// fixed, known place no matter where Altlas was started from — and so a run with
    /// <c>-c</c> pointing somewhere else does not scatter files into that workspace.
    /// When the directory is not writable (an installed, read-only program folder) callers
    /// fall back to <see cref="FallbackDirectory"/>.
    /// </remarks>
    public static string DefaultDirectory =>
        System.IO.Path.Combine(AppContext.BaseDirectory, "logs");

    /// <summary>
    /// Directory used when the default one cannot be created: <c>%LOCALAPPDATA%\Altlas\logs</c>
    /// on Windows, <c>$XDG_STATE_HOME/altlas/logs</c> (or <c>~/.local/state/altlas/logs</c>) elsewhere.
    /// </summary>
    public static string FallbackDirectory
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
                if (string.IsNullOrWhiteSpace(state))
                    state = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        ".local", "state");

                return System.IO.Path.Combine(state, "altlas", "logs");
            }

            var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(local))
                local = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "Local");

            return System.IO.Path.Combine(local, "Altlas", "logs");
        }
    }

    /// <summary>
    /// Resolves a directory: explicit value first, then <c>ALTLAS_LOG_DIR</c>, then the default.
    /// </summary>
    public static string ResolveDirectory(string? explicitDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
            return System.IO.Path.GetFullPath(explicitDirectory);

        var fromEnv = Environment.GetEnvironmentVariable(DirectoryVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return System.IO.Path.GetFullPath(fromEnv);

        return DefaultDirectory;
    }

    /// <summary>
    /// Builds the options from the environment. Anything unparseable falls back to the
    /// default rather than failing: a typo in a log setting must not break the run.
    /// </summary>
    /// <param name="lookup">Environment resolver, injectable for tests.</param>
    public static LogOptions FromEnvironment(Func<string, string?>? lookup = null)
    {
        lookup ??= Environment.GetEnvironmentVariable;

        var level = LogLevel.Info;
        var levelText = lookup(LevelVariable);
        if (!string.IsNullOrWhiteSpace(levelText) && TryParseLevel(levelText, out var parsed))
            level = parsed;

        var retainDays = DefaultRetainDays;
        var retainText = lookup(RetainDaysVariable);
        if (!string.IsNullOrWhiteSpace(retainText) &&
            int.TryParse(retainText.Trim(), out var parsedDays) &&
            parsedDays >= 0)
        {
            retainDays = parsedDays;
        }

        return new LogOptions(
            Directory: lookup(DirectoryVariable),
            MinimumLevel: level,
            RetainDays: retainDays);
    }

    /// <summary>True when the environment asks for logging to be off.</summary>
    public static bool IsDisabledByEnvironment(Func<string, string?>? lookup = null)
    {
        lookup ??= Environment.GetEnvironmentVariable;

        var value = lookup(DisabledVariable);
        return !string.IsNullOrWhiteSpace(value) && !value.Equals("0", StringComparison.Ordinal);
    }

    /// <summary>
    /// Parses a level name. Accepts <c>debug</c>/<c>trace</c>/<c>verbose</c>,
    /// <c>info</c>, <c>warn</c>/<c>warning</c>, <c>error</c>, <c>none</c>/<c>off</c>,
    /// case-insensitively.
    /// </summary>
    public static bool TryParseLevel(string? text, out LogLevel level)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "debug" or "trace" or "verbose":
                level = LogLevel.Debug;
                return true;
            case "info" or "information" or "normal":
                level = LogLevel.Info;
                return true;
            case "warn" or "warning":
                level = LogLevel.Warning;
                return true;
            case "error" or "err" or "fail":
                level = LogLevel.Error;
                return true;
            case "none" or "off" or "disabled":
                level = LogLevel.None;
                return true;
            default:
                level = LogLevel.Info;
                return false;
        }
    }
}