using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Marks tests that mutate process-wide state: the static <see cref="Altlas.Core.Logging.Log"/>
/// logger, or environment variables the production code reads at call time
/// (<c>ALTLAS_HOME</c>, <c>ALTLAS_LOG_DIR</c>, <c>ALTLAS_AUTH_PATH</c>, credential keys).
/// </summary>
/// <remarks>
/// <para>
/// That state is one per process, so two test classes that each install a logger or redirect a
/// home directory cannot run in parallel: one would observe the other's value, and a test that
/// asserts about the default location would randomly see a foreign directory.
/// </para>
/// <para>
/// This covers readers as well as writers. A test that merely calls
/// <c>SessionStore.DefaultDirectory()</c> still has to be here, because another class may be
/// pointing <c>ALTLAS_HOME</c> elsewhere at that moment.
/// </para>
/// </remarks>
[CollectionDefinition(Name)]
public sealed class ProcessGlobalCollection
{
    /// <summary>
    /// Collection name shared by every test that reconfigures logging or redirects the user
    /// home through the environment.
    /// </summary>
    public const string Name = "process-global";
}
