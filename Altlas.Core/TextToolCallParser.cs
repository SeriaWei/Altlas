using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// The result of pulling tool-call markup out of assistant text.
/// </summary>
/// <param name="Text">The text with the markup removed, trimmed.</param>
/// <param name="Calls">Calls recovered from the markup; empty when nothing was recovered.</param>
/// <param name="Consumed">
/// How many characters of the input were turned into <paramref name="Text"/> and
/// <paramref name="Calls"/>. Zero when no call was recovered, so the caller can leave its
/// input untouched.
/// </param>
public sealed record TextToolCallParseResult(
    string Text,
    IReadOnlyList<FunctionCallContent> Calls,
    int Consumed);

/// <summary>
/// Recovers tool calls that a provider returned as text instead of a structured
/// <see cref="FunctionCallContent"/>.
/// <para>
/// Some OpenAI-compatible endpoints occasionally answer with the model's raw tool-call
/// markup in the content field - the special tokens are detokenized into plain text
/// (<c>&lt;｜DSML｜invoke name="ReadFile"&gt;</c> or the ASCII-pipe spelling
/// <c>&lt;|DSML|invoke name="ReadFile"&gt;</c>) instead of being turned into
/// <c>tool_calls</c>. The function-invoking loop only executes structured calls, so such a
/// response ends the turn with the markup on screen and nothing executed.
/// </para>
/// <para>
/// This parser is deliberately conservative: a block is only accepted when it is closed
/// properly and its name matches a tool that was actually offered for the request. Prose
/// that merely mentions "invoke" is left exactly as it is, and a block naming an unknown
/// tool stays visible text rather than being silently dropped.
/// </para>
/// </summary>
public static class TextToolCallParser
{
    /// <summary>
    /// The DSML delimiter that opens a tag, plus its plain spelling: <c>&lt;｜DSML｜</c> or
    /// <c>&lt;</c>. The fullwidth vertical line (U+FF5C) is what providers substitute for
    /// the special token's pipe; both spellings are accepted.
    /// </summary>
    private const string Open = @"(?:<\s*[|｜]\s*DSML\s*[|｜]\s*|<\s*)";

    /// <summary>The same delimiter as it appears in a closing tag: <c>&lt;/｜DSML｜</c> or <c>&lt;/</c>.</summary>
    private const string Close = @"(?:</\s*[|｜]\s*DSML\s*[|｜]\s*|</\s*)";

    /// <summary>Element names that wrap one or more invocations.</summary>
    private const string Wrapper = "(?:calls|tool_calls|function_calls)";

    private static readonly Regex MarkupStartRegex = new(
        Open + @"(?:calls|tool_calls|function_calls|invoke)\b|" +
        Close + @"(?:calls|tool_calls|function_calls|invoke)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex WrapperTagRegex = new(
        Open + Wrapper + @"\s*>|" + Close + Wrapper + @"\s*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CloseWrapperTagRegex = new(
        Close + Wrapper + @"\s*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InvokeRegex = new(
        Open + @"invoke\s+name\s*=\s*(?:""(?<name>[^""]*)""|'(?<name>[^']*)')\s*>" +
        @"(?<body>.*?)" +
        Close + @"invoke\s*>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex ParameterRegex = new(
        Open + @"parameter\s+name\s*=\s*(?:""(?<name>[^""]*)""|'(?<name>[^']*)')\s*" +
        @"(?:string\s*=\s*(?:""(?<literal>true|false)""|'(?<literal>true|false)'))?\s*>" +
        @"(?<value>.*?)" +
        Close + @"parameter\s*>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>
    /// Tags whose leading characters can start tool-call markup. A streaming reader holds
    /// back a trailing partial tag instead of displaying it and having to retract it.
    /// </summary>
    private static readonly string[] MarkerStarts =
    [
        "<｜DSML｜", "<|DSML|", "<calls", "<tool_calls", "<function_calls", "<invoke",
        "</｜DSML｜", "</|DSML|", "</calls", "</tool_calls", "</function_calls", "</invoke",
    ];

    /// <summary>
    /// Splits the tool-call markup out of <paramref name="text"/>.
    /// </summary>
    /// <param name="text">Assistant text, which may end with markup.</param>
    /// <param name="tools">
    /// Tool name to JSON schema, as offered in the request. A block naming a tool that is
    /// not in this map is not converted: the text is returned unchanged.
    /// </param>
    public static TextToolCallParseResult Parse(
        string text,
        IReadOnlyDictionary<string, JsonElement>? tools)
    {
        if (string.IsNullOrEmpty(text) || tools is null || tools.Count == 0)
            return new TextToolCallParseResult(text, [], 0);

        var calls = new List<FunctionCallContent>();
        var kept = new StringBuilder(text.Length);
        var cursor = 0;
        var first = true;

        while (true)
        {
            var match = InvokeRegex.Match(text, cursor);
            if (!match.Success)
                break;

            // Prose may precede the first block; between blocks only scaffolding (wrapper
            // tags, whitespace) is allowed. Anything else means this is not markup at all.
            if (!first && SkipScaffolding(text, cursor) != match.Index)
                break;

            if (!TryBuildCall(match, tools, out var call))
                break;

            if (first)
            {
                // Keep the prose, but not the wrapper tag that opens the block.
                var proseEnd = TrimTrailingScaffolding(text, cursor, match.Index);
                kept.Append(text, cursor, proseEnd - cursor);
                first = false;
            }

            calls.Add(call);
            cursor = match.Index + match.Length;
        }

        if (calls.Count == 0)
            return new TextToolCallParseResult(text, calls, 0);

        // Drop the wrapper's closing tag and stop at a further block, which a streaming
        // caller still has to see.
        cursor = SkipClosingScaffolding(text, cursor);
        var next = FindMarkupStart(text, cursor);
        var end = next < 0 ? text.Length : next;
        kept.Append(text, cursor, end - cursor);

        return new TextToolCallParseResult(Normalize(kept.ToString()), calls, end);
    }

    /// <summary>
    /// Index of the first piece of tool-call markup in <paramref name="text"/>, or -1.
    /// </summary>
    public static int FindMarkupStart(string text, int startAt = 0)
    {
        if (string.IsNullOrEmpty(text) || startAt >= text.Length)
            return -1;

        var match = MarkupStartRegex.Match(text, startAt);
        return match.Success ? match.Index : -1;
    }

    /// <summary>
    /// Length of the prefix of <paramref name="text"/> that cannot be the beginning of
    /// tool-call markup. Everything after it is held back until the rest of the tag (or the
    /// block) arrives.
    /// </summary>
    public static int SafeTextLength(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var limit = text.Length;

        // A tag that has started but not completed is held back as a whole.
        var open = text.LastIndexOf('<');
        if (open >= 0 && IsMarkerPrefix(text.AsSpan(open)))
            limit = open;

        // So is everything from a complete marker start onward, whether or not the block
        // has arrived yet.
        var start = FindMarkupStart(text);
        if (start >= 0 && start < limit)
            limit = start;

        // Nothing after the marker may be emitted. Whitespace is deliberately not held
        // back: the engine's contract is that answer text streams through chunk by chunk
        // as the provider sent it, and a trailing blank line is invisible anyway.
        return limit;
    }

    /// <summary>True when the text contains something that looks like tool-call markup.</summary>
    public static bool HasMarkup(string text) => FindMarkupStart(text) >= 0;

    /// <summary>
    /// Drops the whitespace and closing wrapper tag left behind once a block has been
    /// converted. A closing wrapper tag is never prose, and it can arrive in its own chunk
    /// after the invocations were already turned into calls.
    /// </summary>
    /// <returns>How many characters to drop; 0 when the text does not start with one.</returns>
    public static int SkipLeadingCloseWrapper(string text)
    {
        var index = 0;
        var dropped = false;

        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                index++;
                continue;
            }

            var match = CloseWrapperTagRegex.Match(text, index);
            if (!match.Success || match.Index != index)
                break;

            index += match.Length;
            dropped = true;
        }

        return dropped ? index : 0;
    }

    /// <summary>
    /// Whether a trailing run of characters is the start (or a prefix of the start) of a
    /// markup tag, so it must not be emitted yet.
    /// </summary>
    private static bool IsMarkerPrefix(ReadOnlySpan<char> tail)
    {
        foreach (var start in MarkerStarts)
        {
            if (tail.Length <= start.Length)
            {
                if (start.AsSpan().StartsWith(tail, StringComparison.Ordinal))
                    return true;
            }
            else if (tail.StartsWith(start, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Skips whitespace and wrapper tags. Returns the index where real content starts.
    /// </summary>
    private static int SkipScaffolding(string text, int index)
    {
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                index++;
                continue;
            }

            var match = WrapperTagRegex.Match(text, index);
            if (match.Success && match.Index == index)
            {
                index += match.Length;
                continue;
            }

            break;
        }

        return index;
    }

    /// <summary>
    /// Trims wrapper tags and whitespace from the end of the segment [start, end). Used to
    /// keep prose while dropping the <c>&lt;｜DSML｜calls&gt;</c> tag that precedes the block.
    /// </summary>
    private static int TrimTrailingScaffolding(string text, int start, int end)
    {
        while (end > start)
        {
            if (char.IsWhiteSpace(text[end - 1]))
            {
                end--;
                continue;
            }

            var tagStart = -1;
            var search = start;
            while (search < end)
            {
                var tag = WrapperTagRegex.Match(text, search);
                if (!tag.Success || tag.Index + tag.Length > end)
                    break;

                if (tag.Index + tag.Length == end)
                {
                    tagStart = tag.Index;
                    break;
                }

                search = tag.Index + tag.Length;
            }

            if (tagStart < 0)
                break;

            end = tagStart;
        }

        return end;
    }

    /// <summary>
    /// Skips the whitespace and closing wrapper tags that follow the last invocation.
    /// Opening tags are left alone: they may belong to a block that has not arrived yet.
    /// </summary>
    private static int SkipClosingScaffolding(string text, int index)
    {
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                index++;
                continue;
            }

            if (text[index] != '<')
                break;

            var match = WrapperTagRegex.Match(text, index);
            if (!match.Success || match.Index != index || !match.Value.Contains('/'))
                break;

            index += match.Length;
        }

        return index;
    }

    /// <summary>
    /// Turns one <c>invoke</c> block into a call. Returns false when the name is not one of
    /// the offered tools, so the caller can keep the block as text.
    /// </summary>
    private static bool TryBuildCall(
        Match match,
        IReadOnlyDictionary<string, JsonElement> tools,
        out FunctionCallContent call)
    {
        call = null!;

        var name = match.Groups["name"].Value.Trim();
        if (name.Length == 0 || !tools.TryGetValue(name, out var schema))
            return false;

        var body = match.Groups["body"].Value;
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (Match parameter in ParameterRegex.Matches(body))
        {
            var parameterName = parameter.Groups["name"].Value.Trim();
            if (parameterName.Length == 0)
                continue;

            var value = Unescape(parameter.Groups["value"].Value);

            // string="true" marks a value that must stay a literal string even when the
            // schema says the parameter is a number or a boolean.
            var literal = string.Equals(
                parameter.Groups["literal"].Value, "true", StringComparison.OrdinalIgnoreCase);

            arguments[parameterName] = literal ? value : Convert(value, ParameterType(schema, parameterName));
        }

        // Some models put a JSON object inside the invoke instead of <parameter> elements.
        if (arguments.Count == 0 && TryParseJson(body.Trim(), out var json) &&
            json.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in json.EnumerateObject())
                arguments[property.Name] = property.Value.Clone();
        }

        call = new FunctionCallContent(
            $"textcall_{Guid.NewGuid():N}",
            name,
            arguments);
        return true;
    }

    /// <summary>The JSON-schema type of one parameter, or null when it cannot be determined.</summary>
    private static string? ParameterType(JsonElement schema, string parameter)
    {
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object ||
            !properties.TryGetProperty(parameter, out var spec) ||
            spec.ValueKind != JsonValueKind.Object ||
            !spec.TryGetProperty("type", out var type))
        {
            return null;
        }

        if (type.ValueKind == JsonValueKind.String)
            return type.GetString();

        // Nullable parameters arrive as ["integer", "null"].
        if (type.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in type.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } name && name != "null")
                    return name;
            }
        }

        return null;
    }

    /// <summary>
    /// Converts a parameter value to the type its schema declares. Values that do not parse
    /// are passed through as text: the tool then reports a binding error the model can act
    /// on, which beats guessing.
    /// </summary>
    private static object? Convert(string value, string? type) => type switch
    {
        "integer" => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)
            ? integer
            : value,
        "number" => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number
            : value,
        "boolean" => bool.TryParse(value, out var flag) ? flag : value,
        "array" or "object" => TryParseJson(value, out var element) ? element : value,
        _ => value,
    };

    private static bool TryParseJson(string value, out JsonElement element)
    {
        element = default;
        if (value.Length == 0)
            return false;

        try
        {
            using var document = JsonDocument.Parse(value);
            element = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Undoes the XML escaping a markup writer applies to parameter values.</summary>
    private static string Unescape(string value)
    {
        if (value.IndexOf('&') < 0)
            return value;

        return value
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
    }

    /// <summary>
    /// Trims the text and closes the blank line the removed markup left behind, so the
    /// visible answer does not end in an empty gap.
    /// </summary>
    private static string Normalize(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        while (normalized.Contains("\n\n\n", StringComparison.Ordinal))
            normalized = normalized.Replace("\n\n\n", "\n\n", StringComparison.Ordinal);

        return normalized.Trim();
    }
}
