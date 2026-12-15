namespace Altlas.Cli;

/// <summary>
/// Command-line options for the Altlas CLI.
/// </summary>
/// <param name="Model">Model reference passed with <c>-m</c>/<c>--model</c>.</param>
/// <param name="WorkingDirectory">Directory passed with <c>-c</c>/<c>--cwd</c>.</param>
/// <param name="Prompt">Inline prompt passed with <c>-p</c>/<c>--prompt</c> or as a positional argument.</param>
/// <param name="ConfigPath">Explicit config file passed with <c>--config</c>.</param>
/// <param name="ResumeSession">Session id passed with <c>--resume</c>.</param>
/// <param name="ContinueLatest">True when <c>--continue</c> was given.</param>
/// <param name="Quiet">True when <c>--quiet</c> was given (no banner).</param>
/// <param name="NoThinking">True when <c>--no-thinking</c> was given.</param>
/// <param name="NoColor">True when <c>--no-color</c> was given.</param>
/// <param name="ShowHelp">True when <c>-h</c>/<c>--help</c> was given.</param>
/// <param name="ShowVersion">True when <c>-v</c>/<c>--version</c> was given.</param>
/// <param name="LogLevel">Level requested with <c>--log-level</c>; null keeps the default.</param>
/// <param name="NoLog">True when <c>--no-log</c> was given (logging disabled).</param>
public sealed record CliOptions(
    string? Model = null,
    string? WorkingDirectory = null,
    string? Prompt = null,
    string? ConfigPath = null,
    string? ResumeSession = null,
    bool ContinueLatest = false,
    bool Quiet = false,
    bool NoThinking = false,
    bool NoColor = false,
    bool ShowHelp = false,
    bool ShowVersion = false,
    string? LogLevel = null,
    bool NoLog = false)
{
    /// <summary>Process exit code used when options could not be interpreted.</summary>
    public const int UsageExitCode = 2;

    /// <summary>
    /// Parses argv. Returns false when parsing failed; <see cref="Error"/> explains why.
    /// </summary>
    public static bool TryParse(string[] args, out CliOptions options, out string? error)
    {
        options = default!;
        error = null;

        var model = (string?)null;
        var cwd = (string?)null;
        var prompt = (string?)null;
        var config = (string?)null;
        var resume = (string?)null;
        var continueLatest = false;
        var quiet = false;
        var noThinking = false;
        var noColor = false;
        var help = false;
        var version = false;
        var logLevel = (string?)null;
        var noLog = false;
        var positional = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "-h" or "--help":
                    help = true;
                    break;

                case "-v" or "--version":
                    version = true;
                    break;

                case "-m" or "--model":
                    if (!TryReadValue(args, ref i, arg, out model, out error))
                        return false;
                    break;

                case "-c" or "--cwd" or "--cd":
                    if (!TryReadValue(args, ref i, arg, out cwd, out error))
                        return false;
                    break;

                case "-p" or "--prompt":
                    if (!TryReadValue(args, ref i, arg, out prompt, out error))
                        return false;
                    break;

                case "--config":
                    if (!TryReadValue(args, ref i, arg, out config, out error))
                        return false;
                    break;

                case "--resume":
                case "-r":
                    if (!TryReadValue(args, ref i, arg, out resume, out error))
                        return false;
                    break;

                case "--continue":
                    continueLatest = true;
                    break;

                case "--quiet":
                case "-q":
                    quiet = true;
                    break;

                case "--no-thinking":
                    noThinking = true;
                    break;

                case "--no-color":
                    noColor = true;
                    break;

                case "--log-level":
                    if (!TryReadValue(args, ref i, arg, out logLevel, out error))
                        return false;
                    break;

                case "--no-log":
                    noLog = true;
                    break;

                case "--":
                    // Everything after -- is prompt text.
                    for (var j = i + 1; j < args.Length; j++)
                        positional.Add(args[j]);
                    i = args.Length;
                    break;

                default:
                    if (arg.StartsWith('-') && arg.Length > 1)
                    {
                        error = $"Unknown option '{arg}'. Run with --help to see usage.";
                        options = default!;
                        return false;
                    }

                    positional.Add(arg);
                    break;
            }
        }

        if (positional.Count > 0 && prompt is null)
            prompt = string.Join(' ', positional);

        // An unknown level name is reported instead of silently keeping the default, so a
        // typo does not leave the user wondering why the log is still sparse.
        if (logLevel is { } level && !Altlas.Core.Logging.LogOptions.TryParseLevel(level, out _))
        {
            error = $"Unknown log level '{level}'. Use debug, info, warn, error or none.";
            options = default!;
            return false;
        }

        options = new CliOptions(
            Model: model,
            WorkingDirectory: cwd,
            Prompt: prompt,
            ConfigPath: config,
            ResumeSession: resume,
            ContinueLatest: continueLatest,
            Quiet: quiet,
            NoThinking: noThinking,
            NoColor: noColor,
            ShowHelp: help,
            ShowVersion: version,
            LogLevel: logLevel,
            NoLog: noLog);

        error = null;
        return true;
    }

    private static bool TryReadValue(string[] args, ref int index, string flag, out string? value, out string? error)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            error = $"Option '{flag}' requires a value.";
            return false;
        }

        value = args[++index];
        error = null;
        return true;
    }
}