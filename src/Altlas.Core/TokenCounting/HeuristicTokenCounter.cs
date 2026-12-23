namespace Altlas.Core.TokenCounting;

/// <summary>
/// Character-based fallback used when no BPE vocabulary is available: ASCII/code is
/// counted at ~3.6 characters per token and non-ASCII text (CJK, emoji) at one token
/// per rune.
/// <para>
/// This is the estimate Altlas shipped before it had a real tokenizer. It is kept as
/// the fallback rather than deleted because a model's vocabulary can legitimately be
/// unavailable (data package not deployed, unfamiliar encoding), and a slightly loose
/// estimate beats an exception mid-turn. It deliberately errs high on CJK: a Japanese
/// or Chinese conversation that overflows the window fails outright, whereas one that
/// compacts a little early merely loses a turn of verbatim history.
/// </para>
/// </summary>
public sealed class HeuristicTokenCounter : TokenCounterBase
{
    /// <summary>ASCII characters per token. English prose and source code average ~3.6.</summary>
    private const double CharsPerToken = 3.6;

    /// <summary>A shared instance; the type holds no state beyond calibration.</summary>
    public static HeuristicTokenCounter Instance { get; } = new();

    /// <inheritdoc />
    protected override int CountRawText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var ascii = 0;
        var wide = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value < 0x80)
                ascii++;
            else
                wide++;
        }

        return (int)Math.Ceiling(ascii / CharsPerToken + wide);
    }
}
