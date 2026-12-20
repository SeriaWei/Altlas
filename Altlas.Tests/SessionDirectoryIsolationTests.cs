using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Guards the rule that running the suite never writes into the developer's real
/// <c>~/.altlas</c>.
/// </summary>
/// <remarks>
/// <para>
/// The bug this covers: tests that saved a session through the <em>default</em>
/// (workspace-partitioned) directory really did append a session to
/// <c>~/.altlas/sessions/&lt;workspace&gt;/</c>, so every <c>dotnet test</c> polluted the user's
/// session history with a stray "hello" conversation that then showed up in <c>/resume</c>.
/// </para>
/// <para>
/// <see cref="TestEnvironment"/> moves <c>ALTLAS_HOME</c> to a throwaway directory for the whole
/// run. Every default location has to resolve through it, so the theory below covers sessions,
/// subagents, history, configuration and credentials: a feature that keeps its own copy of the
/// home lookup is exactly the way this rule gets broken again.
/// </para>
/// <para>
/// The class belongs to <see cref="ProcessGlobalCollection"/> because it reads the process-wide
/// environment variable that other tests temporarily redirect.
/// </para>
/// </remarks>
[Collection(ProcessGlobalCollection.Name)]
public class SessionDirectoryIsolationTests : IDisposable
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly TempDirectory _directory = TempDirectory.Create();

    /// <summary>The profile the real <c>~/.altlas</c> would live under.</summary>
    private static string RealAltlasDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".altlas");

    /// <summary>True when <paramref name="path"/> is the throwaway home or below it.</summary>
    private static bool IsInsideThrowawayHome(string path)
    {
        var home = Path.GetFullPath(TestEnvironment.ThrowawayHome);
        var full = Path.GetFullPath(path);

        return string.Equals(full, home, PathComparison) ||
            full.StartsWith(home + Path.DirectorySeparatorChar, PathComparison);
    }

    /// <summary>Every default location a feature resolves, with a label for the failure message.</summary>
    public static IEnumerable<object[]> DefaultLocations()
    {
        var workspace = Path.Combine(TestEnvironment.ThrowawayHome, "Projects", "Altlas");

        yield return ["sessions", SessionStore.DefaultDirectory(workspace)];
        yield return ["subagent sessions", SessionStore.SubagentDirectory(workspace)];
        yield return ["history", HistoryStore.DefaultPath()];
        yield return ["configuration", Altlas.Host.ConfigLocator.UserConfigPath];
        yield return ["auth", UserAuthStore.DefaultPath];
    }

    [Fact]
    public void TestEnvironment_RedirectsTheHomeDirectory()
    {
        var home = TestEnvironment.ThrowawayHome;

        Assert.Equal(
            Path.GetFullPath(home),
            Path.GetFullPath(Environment.GetEnvironmentVariable(AltlasPaths.HomeVariable)!),
            ignoreCase: OperatingSystem.IsWindows());
    }

    [Theory]
    [MemberData(nameof(DefaultLocations))]
    public void DefaultLocation_IsInsideTheThrowawayHome(string label, string path)
    {
        Assert.True(
            IsInsideThrowawayHome(path),
            $"the default {label} location must live in the throwaway home: {path}");

        Assert.False(
            Path.GetFullPath(path).StartsWith(RealAltlasDirectory, PathComparison),
            $"the default {label} location must not point at the real user profile: {path}");
    }

    [Fact]
    public void SavingThroughTheDefaultDirectory_WritesNothingToTheRealHome()
    {
        var realSessions = Path.Combine(RealAltlasDirectory, "sessions");
        var before = Directory.Exists(realSessions)
            ? Directory.GetFileSystemEntries(realSessions, "*", SearchOption.AllDirectories)
            : [];

        // A store that resolves its own directory, exactly as the runtime does in production:
        // this is the shape of the leak that put a session into the user's history.
        var store = new SessionStore(workspaceDirectory: _directory.Path);

        var session = new SessionManager();
        session.AddUserMessage("hello");

        var id = store.Save(session);

        Assert.True(
            File.Exists(Path.Combine(store.DirectoryPath, id + ".jsonl")),
            "the session has to be saved somewhere");

        Assert.True(
            IsInsideThrowawayHome(store.DirectoryPath),
            $"the session must be saved in the throwaway home: {store.DirectoryPath}");

        var after = Directory.Exists(realSessions)
            ? Directory.GetFileSystemEntries(realSessions, "*", SearchOption.AllDirectories)
            : [];

        Assert.Equal(before, after);
    }

    public void Dispose() => _directory.Dispose();
}
