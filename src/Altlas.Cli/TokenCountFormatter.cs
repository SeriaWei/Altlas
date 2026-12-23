using System.Globalization;

namespace Altlas.Cli;

/// <summary>Formats token limits compactly for CLI status displays.</summary>
public static class TokenCountFormatter
{
    private const long Thousand = 1_000;
    private const long Million = 1_000_000;

    /// <summary>Formats token counts using decimal K/M units (for example, 128K or 1.5M).</summary>
    public static string Format(int tokens)
    {
        var magnitude = Math.Abs((long)tokens);

        // Avoid rendering a value just below one million as 1000K after rounding.
        if (magnitude >= Million || magnitude >= 999_950)
            return FormatScaled(tokens, Million, "M");

        if (magnitude >= Thousand)
            return FormatScaled(tokens, Thousand, "K");

        return tokens.ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatScaled(int tokens, long unit, string suffix) =>
        $"{(tokens / (double)unit).ToString("0.#", CultureInfo.InvariantCulture)}{suffix}";
}
