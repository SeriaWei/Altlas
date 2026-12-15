using Microsoft.ML.Tokenizers;

namespace Altlas.Core.TokenCounting;

/// <summary>
/// Counts tokens with the model's real BPE vocabulary via
/// <see cref="TiktokenTokenizer"/>.
/// <para>
/// This is the accurate counter. The vocabulary ships as a separate data package
/// (<c>Microsoft.ML.Tokenizers.Data.O200kBase</c> / <c>.Cl100kBase</c>, ~1.6 MB total)
/// and is embedded in the assembly, so counting works offline and needs no API call.
/// </para>
/// <para>
/// The encoding is chosen to match the active model where it is known, because the two
/// vocabularies genuinely disagree: on the same mixed Chinese/English payload,
/// <c>cl100k_base</c> (GPT-4 era) counts ~23% more tokens than <c>o200k_base</c>
/// (GPT-4o era). Guessing wrong by that margin is exactly what this type exists to
/// avoid — and <see cref="TokenCounterBase.Observe"/> corrects any residual drift from
/// the provider's own numbers.
/// </para>
/// </summary>
public sealed class TiktokenTokenCounter : TokenCounterBase
{
    /// <summary>Encoding used by GPT-4o and newer OpenAI-family models.</summary>
    public const string O200kBase = "o200k_base";

    /// <summary>Encoding used by GPT-4/GPT-3.5-era models and most OpenAI-compatible servers.</summary>
    public const string Cl100kBase = "cl100k_base";

    private readonly Tokenizer _tokenizer;

    private TiktokenTokenCounter(Tokenizer tokenizer, string encoding)
    {
        _tokenizer = tokenizer;
        Encoding = encoding;
    }

    /// <summary>The encoding name this counter uses, e.g. <c>o200k_base</c>.</summary>
    public string Encoding { get; }

    /// <summary>
    /// Builds a counter for a specific encoding. Throws when the encoding is unknown or
    /// its data package is missing; callers should fall back to
    /// <see cref="HeuristicTokenCounter"/> rather than fail the turn.
    /// </summary>
    public static TiktokenTokenCounter Create(string encoding)
        => new(TiktokenTokenizer.CreateForEncoding(encoding), encoding);

    /// <summary>
    /// Picks an encoding for a model id. The default is <c>cl100k_base</c>, which is the
    /// closer match for the many OpenAI-compatible endpoints (DeepSeek, Moonshot,
    /// SenseNova, local servers) that Altlas targets but whose true vocabulary is
    /// unknown. <see cref="TokenCounterBase.Observe"/> tightens the estimate from real
    /// usage for those.
    /// </summary>
    public static string EncodingForModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return Cl100kBase;

        var id = modelId.ToLowerInvariant();

        // GPT-4o and later, plus the o-series reasoning models.
        return id.StartsWith("gpt-4o", StringComparison.Ordinal)
            || id.StartsWith("gpt-4.1", StringComparison.Ordinal)
            || id.StartsWith("gpt-5", StringComparison.Ordinal)
            || id.StartsWith("o1", StringComparison.Ordinal)
            || id.StartsWith("o3", StringComparison.Ordinal)
            || id.StartsWith("o4", StringComparison.Ordinal)
            || id.Contains("chatgpt-4o", StringComparison.Ordinal)
                ? O200kBase
                : Cl100kBase;
    }

    /// <summary>
    /// Creates a counter for a model, or null when the vocabulary is unavailable.
    /// Never throws: token counting is a safety net and must not break a turn.
    /// </summary>
    public static TiktokenTokenCounter? TryCreateForModel(string? modelId)
    {
        try
        {
            return Create(EncodingForModel(modelId));
        }
        catch (Exception)
        {
            // Data package not referenced, or the runtime could not load it.
            return null;
        }
    }

    /// <inheritdoc />
    protected override int CountRawText(string text)
        => string.IsNullOrEmpty(text) ? 0 : _tokenizer.CountTokens(text);
}
