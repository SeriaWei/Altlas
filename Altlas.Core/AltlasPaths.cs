namespace Altlas.Core;

/// <summary>
/// How Altlas locates the per-user directory it keeps sessions, history, credentials and
/// configuration in.
/// </summary>
/// <remarks>
/// Resolving the home in one place is deliberate: every feature that writes user state has to
/// agree on it, otherwise <see cref="HomeVariable"/> relocates only some of the files and a
/// test (or a sandboxed install) still reaches the real profile through the rest. Values are
/// read per call rather than cached, so a caller that sets the variable first — the test
/// assembly, for one — is honoured by code that runs afterwards.
/// </remarks>
public static class AltlasPaths
{
    /// <summary>Environment variable that relocates <see cref="Root"/> away from the profile.</summary>
    public const string HomeVariable = "ALTLAS_HOME";

    /// <summary>
    /// Directory <c>.altlas</c> lives under: <see cref="HomeVariable"/> when set, otherwise the
    /// user profile.
    /// </summary>
    public static string Home
    {
        get
        {
            var home = Environment.GetEnvironmentVariable(HomeVariable);
            return string.IsNullOrWhiteSpace(home)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : home;
        }
    }

    /// <summary>User-level state root, <c>&lt;home&gt;/.altlas</c>.</summary>
    public static string Root => Path.Combine(Home, ".altlas");

    /// <summary>A named directory under <see cref="Root"/>, for example <c>sessions</c>.</summary>
    /// <param name="name">Directory name, relative to <see cref="Root"/>.</param>
    public static string Category(string name) => Path.Combine(Root, name);
}
