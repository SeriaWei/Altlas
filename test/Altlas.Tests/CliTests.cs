using Altlas.Cli;
using Altlas.Core;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

public class CliOptionsTests
{
    [Fact]
    public void ParsesShortAndLongFlags()
    {
        var ok = CliOptions.TryParse(
            ["-m", "foundry:gpt-6", "--cwd", "D:\\proj", "--quiet"],
            out var options,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal("foundry:gpt-6", options.Model);
        Assert.Equal("D:\\proj", options.WorkingDirectory);
        Assert.True(options.Quiet);
    }

    [Fact]
    public void PositionalArgumentsBecomeThePrompt()
    {
        var ok = CliOptions.TryParse(["summarize", "this", "file"], out var options, out _);

        Assert.True(ok);
        Assert.Equal("summarize this file", options.Prompt);
    }

    [Fact]
    public void PromptFlagWinsOverPositional()
    {
        var ok = CliOptions.TryParse(["-p", "explicit", "ignored"], out var options, out _);

        Assert.True(ok);
        Assert.Equal("explicit", options.Prompt);
    }

    [Fact]
    public void EverythingAfterDoubleDashIsPrompt()
    {
        var ok = CliOptions.TryParse(["--", "--not-a-flag", "text"], out var options, out _);

        Assert.True(ok);
        Assert.Equal("--not-a-flag text", options.Prompt);
    }

    [Fact]
    public void MissingFlagValueIsAnError()
    {
        var ok = CliOptions.TryParse(["--model"], out _, out var error);

        Assert.False(ok);
        Assert.Contains("--model", error ?? string.Empty);
    }

    [Fact]
    public void UnknownOptionIsAnError()
    {
        var ok = CliOptions.TryParse(["--nope"], out _, out var error);

        Assert.False(ok);
        Assert.Contains("--nope", error ?? string.Empty);
    }

    [Fact]
    public void HelpAndVersionAreRecognized()
    {
        Assert.True(CliOptions.TryParse(["--help"], out var help, out _).Equals(true) && help.ShowHelp);
        Assert.True(CliOptions.TryParse(["-v"], out var version, out _).Equals(true) && version.ShowVersion);
    }

    [Fact]
    public void ExitCodeForUsageErrorsIsDistinct()
    {
        Assert.Equal(2, CliOptions.UsageExitCode);
    }
}

public class CommandRegistryTests
{
    private static CommandRegistry Build()
    {
        var registry = new CommandRegistry();

        registry.Register(new Command("help", ["?"], "Show help", "", _ => Task.FromResult(CommandOutcome.Continue)));
        registry.Register(new Command("model", ["m"], "Switch model", "[ref]", _ => Task.FromResult(CommandOutcome.Continue)));
        registry.Register(new Command("thinking", ["t"], "Set effort", "[level]", _ => Task.FromResult(CommandOutcome.Continue)));
        registry.Register(new Command("exit", ["quit"], "Exit", "", _ => Task.FromResult(CommandOutcome.Exit)));

        return registry;
    }

    [Fact]
    public void FindsCommandsByNameAndAlias()
    {
        var registry = Build();

        Assert.Equal("model", registry.Find("model")!.Name);
        Assert.Equal("model", registry.Find("m")!.Name);
        Assert.Equal("exit", registry.Find("quit")!.Name);
        Assert.Null(registry.Find("nonsense"));
    }

    [Fact]
    public void LookupIsCaseInsensitive()
    {
        Assert.Equal("help", Build().Find("HELP")!.Name);
    }

    [Theory]
    [InlineData("modle", "model")]
    [InlineData("hlep", "help")]
    [InlineData("thinkng", "thinking")]
    public void SuggestsNearMisses(string typo, string expected)
    {
        Assert.Equal(expected, Build().Suggest(typo)!.Name);
    }
    [Fact]
    public void DoesNotSuggestForUnrelatedWords()
    {
        Assert.Null(Build().Suggest("explain the architecture"));
    }

    [Theory]
    [InlineData("model", "model", 0)]
    [InlineData("model", "modle", 2)]
    [InlineData("", "abc", 3)]
    [InlineData("abc", "", 3)]
    public void Distance_MatchesLevenshtein(string a, string b, int expected)
    {
        Assert.Equal(expected, CommandRegistry.Distance(a, b));
    }

    [Fact]
    public void Suggest_ToleratesTranspositions()
    {
        // "modle" is two substitutions away from "model"; the suggestion threshold is 2.
        Assert.Equal("model", Build().Suggest("modle")!.Name);
    }

    [Fact]
    public void Names_ExposesEveryAlias()
    {
        var names = Build().Names.ToList();

        Assert.Contains("help", names);
        Assert.Contains("?", names);
        Assert.Contains("quit", names);
    }
}

[Collection(ProcessGlobalCollection.Name)]
public class ConfigLocatorTests : IDisposable
{
    private readonly TempDirectory _directory;
    private readonly string _originalHome;

    public ConfigLocatorTests()
    {
        _directory = TempDirectory.Create();
        _originalHome = Environment.GetEnvironmentVariable("ALTLAS_HOME") ?? string.Empty;
        Environment.SetEnvironmentVariable("ALTLAS_HOME", _directory.Path);
    }

    [Fact]
    public void ExplicitPath_Wins()
    {
        var path = System.IO.Path.Combine(_directory.Path, "custom.json");
        File.WriteAllText(path, "{}");

        var location = ConfigLocator.Locate(path, _directory.Path);

        Assert.NotNull(location);
        Assert.Equal(path, location!.Path);
    }

    [Fact]
    public void MissingExplicitPath_ReturnsNull()
    {
        Assert.Null(ConfigLocator.Locate(System.IO.Path.Combine(_directory.Path, "nope.json"), _directory.Path));
    }

    [Fact]
    public void CurrentDirectoryTakesPrecedenceOverUserConfig()
    {
        File.WriteAllText(System.IO.Path.Combine(_directory.Path, "altlas.json"), "{}");
        Directory.CreateDirectory(ConfigLocator.UserDirectory());
        File.WriteAllText(ConfigLocator.UserConfigPath, "{}");

        var location = ConfigLocator.Locate(null, _directory.Path);

        Assert.NotNull(location);
        Assert.EndsWith("altlas.json", location!.Path);
        Assert.Contains("current directory", location.Source);
    }

    [Fact]
    public void Init_WritesTemplateOnce()
    {
        var path = System.IO.Path.Combine(_directory.Path, "init.json");

        Assert.True(ConfigLocator.WriteTemplate(path, force: false));
        Assert.False(ConfigLocator.WriteTemplate(path, force: false));
        Assert.True(ConfigLocator.WriteTemplate(path, force: true));

        var content = File.ReadAllText(path);
        Assert.Contains("Providers", content);
        Assert.Contains("DefaultModel", content);
        Assert.DoesNotContain("McpServers", content, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ALTLAS_HOME", _originalHome);
        _directory.Dispose();
    }
}

/// <summary>
/// Shared helpers for the command tests. The test groups live in separate classes so the
/// shells they spawn run in parallel instead of one after another.
/// </summary>
public abstract class ExecuteCommandTestsBase
{
    protected readonly ExecuteCommandTool Tool = new(Path.GetTempPath());

    protected static string SleepCommand(int seconds) => OperatingSystem.IsWindows()
        ? $"Start-Sleep -Seconds {seconds}"
        : $"sleep {seconds}";

    protected static string EchoCommand(string text) => OperatingSystem.IsWindows()
        ? $"Write-Output '{text}'"
        : $"echo '{text}'";
}

/// <summary>Timeout, validation and cancellation paths.</summary>
public class ExecuteCommandTests : ExecuteCommandTestsBase
{
    [Fact]
    public async Task Timeout_ReturnsErrorInsteadOfThrowing()
    {
        var result = await Tool.Execute(SleepCommand(seconds: 8), timeoutSeconds: 1);

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("timed out", result);
        Assert.Contains("StartBackgroundCommand", result);
    }

    [Fact]
    public async Task EmptyCommand_IsRejected()
    {
        var result = await Tool.Execute("   ");

        Assert.StartsWith("[ERROR]", result);
    }

    [Fact]
    public async Task CancellationTerminatesTheCommand()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await Tool.Execute(SleepCommand(seconds: 8), timeoutSeconds: 0, ct: cts.Token));
    }
}

/// <summary>Normal command output and quoting.</summary>
public class ExecuteCommandOutputTests : ExecuteCommandTestsBase
{
    [Fact]
    public async Task SuccessfulCommand_ReportsExitCodeAndOutput()
    {
        var result = await Tool.Execute(EchoCommand("altlas-probe"), timeoutSeconds: 30);

        Assert.Contains("[ExitCode: 0]", result);
        Assert.Contains("altlas-probe", result);
    }

    [Fact]
    public async Task CommandWithQuotes_SurvivesShellQuoting()
    {
        // The old implementation rewrote " to ' and broke this command.
        var result = await Tool.Execute(
            "Write-Output \"he said 'hello'\"",
            timeoutSeconds: 30);

        Assert.Contains("[ExitCode: 0]", result);
        Assert.Contains("he said 'hello'", result);
    }

    [Fact]
    public async Task NonAsciiOutput_IsDecodedAsUtf8()
    {
        // A windowless child has its own console (system code page), while the parent
        // decodes the pipe as UTF-8; the shell's output must be forced to UTF-8 to match.
        const string text = "已成功生成。中文输出";

        var result = await Tool.Execute(EchoCommand(text), timeoutSeconds: 30);

        Assert.Contains("[ExitCode: 0]", result);
        Assert.Contains(text, result);
    }
}

/// <summary>Process cleanup after a timeout.</summary>
public class ExecuteCommandCleanupTests : ExecuteCommandTestsBase
{
    [Fact]
    public async Task Timeout_DoesNotLeaveOrphanedProcesses()
    {
        var pidFile = Path.Combine(Path.GetTempPath(), $"altlas-shell-{Guid.NewGuid():N}.pid");
        var command = OperatingSystem.IsWindows()
            ? $"$PID | Set-Content -Encoding ascii '{pidFile}'; Start-Sleep -Seconds 30"
            : $"echo $$ > '{pidFile}'; sleep 30";

        try
        {
            var result = await Tool.Execute(command, timeoutSeconds: 3);
            Assert.Contains("timed out", result);

            var pid = int.Parse(File.ReadAllText(pidFile).Trim());
            await Task.Delay(500);

            // Checking this command's own PID keeps the assertion reliable even while other
            // test classes are spawning shells in parallel.
            var alive = false;
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                alive = !process.HasExited;
            }
            catch (ArgumentException)
            {
                // Not running any more, which is what the test expects.
            }

            Assert.False(alive, $"shell process {pid} was left running");
        }
        finally
        {
            if (File.Exists(pidFile))
                File.Delete(pidFile);
        }
    }
}