using Altlas.Cli;

namespace Altlas.Tests;

public class TokenCountFormatterTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(1_000, "1K")]
    [InlineData(65_536, "65.5K")]
    [InlineData(128_000, "128K")]
    [InlineData(256_000, "256K")]
    [InlineData(999_949, "999.9K")]
    [InlineData(999_950, "1M")]
    [InlineData(1_000_000, "1M")]
    [InlineData(1_500_000, "1.5M")]
    public void Format_UsesCompactDecimalKAndMUnits(int tokens, string expected)
    {
        Assert.Equal(expected, TokenCountFormatter.Format(tokens));
    }
}
