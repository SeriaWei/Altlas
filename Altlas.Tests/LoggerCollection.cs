using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Marks tests that replace the process-wide <see cref="Altlas.Core.Logging.Log"/> logger.
/// </summary>
/// <remarks>
/// <see cref="Altlas.Core.Logging.Log"/> is one static per process, so two test classes that
/// each install and inspect their own sink cannot run in parallel: one would see the other's
/// logger. Putting them in this collection makes xUnit run them one at a time.
/// </remarks>
[CollectionDefinition(Name)]
public sealed class LoggerCollection
{
    /// <summary>Collection name shared by every test that reconfigures logging.</summary>
    public const string Name = "logging";
}
