using System.Runtime.CompilerServices;
using Altlas.Core;

namespace Altlas.Tests;

/// <summary>
/// Points <c>~/.altlas</c> at a throwaway directory for the whole test run, before any test
/// executes.
/// </summary>
/// <remarks>
/// <para>
/// Production code resolves the session, subagent, auth, config and history locations from
/// <see cref="AltlasPaths.HomeVariable"/>, falling back to the user profile. A test that saves a
/// session, resumes one, or loads a credential through that path would otherwise write into the
/// developer's real home — running the suite must never do that.
/// </para>
/// <para>
/// Isolating the variable once here, for the entire process, is stronger than fixing the tests
/// that happen to leak today: a test written later that forgets to pass its own directory
/// still lands in a directory this process owns and deletes on exit, instead of in the
/// user's session history.
/// </para>
/// <para>
/// Tests that assert on the variable themselves (for example <see cref="CliTests"/>'s config
/// locator cases) save and restore whatever value is current, so they keep working: they see
/// this directory as the starting point. Classes that read or redirect that process-wide value
/// belong to <see cref="ProcessGlobalCollection"/> so they never observe each other's
/// directory.
/// </para>
/// </remarks>
internal static class TestEnvironment
{
    /// <summary>Environment variable that relocates <c>~/.altlas</c>.</summary>
    public const string HomeVariable = AltlasPaths.HomeVariable;

    /// <summary>
    /// The throwaway home the run is using, or empty when isolation did not start.
    /// </summary>
    public static string Home { get; private set; } = string.Empty;

    /// <summary>
    /// The throwaway home, throwing when isolation did not start. Tests that build a default
    /// location use this instead of <see cref="Home"/>: a relative path would otherwise be
    /// combined from an empty string and silently write into the test binary's directory.
    /// </summary>
    /// <exception cref="InvalidOperationException">The throwaway home was not created.</exception>
    public static string ThrowawayHome =>
        string.IsNullOrEmpty(Home)
            ? throw new InvalidOperationException(
                "the test assembly could not isolate ALTLAS_HOME; tests must not touch the real profile")
            : Home;

    /// <summary>
    /// Runs when the test assembly is loaded, which is before the runner discovers or runs
    /// any test.
    /// </summary>
    [ModuleInitializer]
    internal static void IsolateHome()
    {
        if (!string.IsNullOrEmpty(Home))
            return;

        var home = Path.GetFullPath(
            Path.Combine(Path.GetTempPath(), "altlas-test-home", Guid.NewGuid().ToString("N")));

        try
        {
            Directory.CreateDirectory(home);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No writable temp: leave the real home alone and let the affected tests fail
            // with their own message instead of failing the whole assembly here.
            return;
        }

        Environment.SetEnvironmentVariable(HomeVariable, home);
        Home = home;

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Cleanup();
    }

    private static void Cleanup()
    {
        if (string.IsNullOrEmpty(Home))
            return;

        try
        {
            if (Directory.Exists(Home))
                Directory.Delete(Home, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A log writer may still hold a file; temp is cleaned by the OS.
        }
    }
}
