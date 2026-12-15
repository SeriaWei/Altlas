using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Altlas.Core.TokenCounting;

/// <summary>
/// Shared plumbing for <see cref="ITokenCounter"/> implementations: per-message
/// decomposition, framing overhead, and usage calibration.
/// <para>
/// The per-message walk lives here rather than in each implementation so the two
/// counters cannot drift apart in <em>what</em> they count — only in how many tokens
/// they think a given string is worth.
/// </para>
/// </summary>
public abstract class TokenCounterBase : ITokenCounter
{
    /// <summary>
    /// Tokens charged per message for role markers, separators, and the turn delimiters
    /// that chat-completion APIs add around every message. Providers bill these but
    /// they never appear in <see cref="ChatMessage.Text"/>.
    /// </summary>
    protected const int PerMessageOverhead = 4;

    /// <summary>Tokens charged once for the request envelope itself.</summary>
    protected const int RequestOverhead = 3;

    /// <summary>
    /// How strongly a single observation moves <see cref="Calibration"/>. Usage is
    /// noisy (prompt caching, provider-side retries), so the factor is smoothed rather
    /// than snapped to the latest ratio.
    /// </summary>
    private const double CalibrationWeight = 0.35;

    /// <summary>
    /// Calibration is clamped to this band. A factor outside it means the counter is
    /// structurally wrong (wrong encoding, not drift), and silently scaling by 5x would
    /// hide that instead of surfacing it.
    /// </summary>
    private const double MinCalibration = 0.5;
    private const double MaxCalibration = 2.5;

    private double _calibration = 1.0;

    /// <inheritdoc />
    public double Calibration => Volatile.Read(ref _calibration);

    /// <summary>Counts tokens in a raw string, before framing overhead.</summary>
    protected abstract int CountRawText(string text);

    /// <inheritdoc />
    public int CountText(string? text)
        => string.IsNullOrEmpty(text) ? 0 : Scale(CountRawText(text));

    /// <inheritdoc />
    public int CountMessage(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return Scale(CountRawMessage(message));
    }

    /// <inheritdoc />
    public int CountMessages(IReadOnlyList<ChatMessage> messages)
        => messages.Count == 0 ? 0 : Scale(CountRawMessages(messages));


    /// <summary>
    /// Raw (uncalibrated) count for a message list. Calibration is applied by
    /// <see cref="CountMessages"/>, so this is what <see cref="Observe"/> must compare
    /// against provider usage — comparing a calibrated estimate would feed the factor
    /// back into itself.
    /// </summary>
    /// <inheritdoc />
    public int CountRawMessages(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
            return 0;

        var tokens = RequestOverhead;
        foreach (var message in messages)
            tokens += CountRawMessage(message);

        return tokens;
    }

    /// <summary>Raw (uncalibrated) count for a single message.</summary>
    public int CountRawMessage(ChatMessage message)
    {
        var tokens = PerMessageOverhead;

        if (message.Contents.Count == 0)
        {
            tokens += CountRawText(message.Text ?? string.Empty);
            return tokens;
        }

        foreach (var content in message.Contents)
        {
            tokens += content switch
            {
                TextContent text => CountRawText(text.Text ?? string.Empty),
                FunctionCallContent call =>
                    CountRawText(call.Name ?? string.Empty) + CountArguments(call.Arguments),
                FunctionResultContent result => CountResult(result.Result),
                TextReasoningContent reasoning => CountRawText(reasoning.Text ?? string.Empty),
                DataContent => 800,
                _ => 0,
            };
        }

        return tokens;
    }

    /// <inheritdoc />
    public double Observe(int estimatedTokens, int? actualInputTokens)
    {
        // Without both numbers there is no ratio to learn from.
        if (estimatedTokens <= 0 || actualInputTokens is not > 0)
            return Calibration;

        var ratio = actualInputTokens.Value / (double)estimatedTokens;
        var next = Clamp(Calibration * (1 - CalibrationWeight) + ratio * CalibrationWeight);

        Volatile.Write(ref _calibration, next);
        return next;
    }

    /// <summary>
    /// Feeds provider usage back, using the raw count of the messages that were sent so
    /// the factor measures vocabulary accuracy rather than its own previous value.
    /// </summary>
    public double ObserveUsage(IReadOnlyList<ChatMessage> sentMessages, int? actualInputTokens)
        => Observe(CountRawMessages(sentMessages), actualInputTokens);
    /// <summary>Applies <see cref="Calibration"/> to a raw token count.</summary>
    protected int Scale(int rawTokens)
        => (int)Math.Ceiling(rawTokens * Calibration);

    private static double Clamp(double value)
        => Math.Clamp(value, MinCalibration, MaxCalibration);

    private int CountArguments(object? arguments)
    {
        if (arguments is null)
            return 0;

        try
        {
            return CountRawText(JsonSerializer.Serialize(arguments));
        }
        catch (Exception)
        {
            // Arguments that cannot be serialized still cost their ToString().
            return CountRawText(arguments.ToString() ?? string.Empty);
        }
    }

    private int CountResult(object? result)
    {
        switch (result)
        {
            case null:
                return 0;

            case string text:
                return CountRawText(text);

            // Tool results frequently return JsonElement/JsonDocument; serialize so the
            // count reflects what actually goes over the wire.
            case System.Text.Json.JsonElement or System.Text.Json.JsonDocument:
                return CountRawText(result.ToString() ?? string.Empty);

            default:
                try
                {
                    return CountRawText(JsonSerializer.Serialize(result));
                }
                catch (Exception)
                {
                    return CountRawText(result.ToString() ?? string.Empty);
                }
        }
    }
}
