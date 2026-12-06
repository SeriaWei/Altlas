using Altlas.Cli;
using Altlas.Ui;

// Altlas - a general purpose AI agent CLI.
//
// Startup order matters: console capabilities first (so UTF-8 and virtual terminals are
// configured before anything is printed), then options, then configuration, then UI.

ConsoleCapabilities.Initialize();
var capabilities = ConsoleCapabilities.Detect();

// `altlas init` writes a starter configuration and exits.
if (args.Length > 0 && args[0].Equals("init", StringComparison.OrdinalIgnoreCase))
    return Init(args[1..]);

if (CliOptions.TryParse(args, out var options, out var parseError))
{
    // --no-color wins over auto-detection.
    if (options.NoColor)
        capabilities = capabilities with { Ansi = false, Unicode = false };

    return await Application.RunAsync(capabilities, options);
}

Console.Error.WriteLine($"[ERROR] {parseError}");
Console.Error.WriteLine("Run 'altlas --help' for usage.");
return CliOptions.UsageExitCode;

static int Init(string[] args)
{
    var force = args.Any(a => a is "--force" or "-f");
    var path = args.FirstOrDefault(a => !a.StartsWith('-')) ?? ConfigLocator.UserConfigPath;

    try
    {
        if (!ConfigLocator.WriteTemplate(path, force))
        {
            Console.Error.WriteLine($"[ERROR] '{path}' already exists. Use --force to overwrite.");
            return 1;
        }

        Console.WriteLine($"Wrote {path}");
        Console.WriteLine("Set an API key via an environment variable or ~/.altlas/auth.json, then run 'altlas'.");
        return 0;
    }
    catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"[ERROR] Could not write '{path}': {ex.Message}");
        return 1;
    }
}
