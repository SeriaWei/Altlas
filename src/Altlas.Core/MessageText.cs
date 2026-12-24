using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Renders a <see cref="ChatMessage"/> as plain text for display and summarization. Shared by
/// the session (history view) and the compactor (summary input), so both describe a message
/// the same way instead of keeping two copies of the content switch.
/// </summary>
internal static class MessageText
{
    /// <summary>Describes a message, capping each text/result part independently.</summary>
    public static string Describe(ChatMessage message, int maxResultChars, int maxTextChars)
    {
        if (message.Contents.Count == 0)
            return message.Text ?? string.Empty;

        var sb = new StringBuilder();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    sb.AppendLine(Truncate(text.Text, maxTextChars));
                    break;

                case FunctionCallContent call:
                    sb.AppendLine($"[call {call.Name}({DescribeArguments(call.Arguments)})]");
                    break;

                case FunctionResultContent result:
                    sb.AppendLine($"[result: {Truncate(result.Result?.ToString() ?? string.Empty, maxResultChars)}]");
                    break;

                // Reasoning is streamed into its own display transcript events and is not
                // part of the answer text; skip it instead of falling through to the type
                // name fallback below.
                case TextReasoningContent:
                    break;

                default:
                    sb.AppendLine(content.GetType().Name);
                    break;
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Truncates text, appending a note that says how much was dropped.</summary>
    public static string Truncate(string value, int max) =>
        value.Length <= max
            ? value
            : value[..max] + $"\n... [truncated {value.Length - max} chars]";

    private static string DescribeArguments(object? arguments)
    {
        if (arguments is null)
            return string.Empty;

        try
        {
            var json = JsonSerializer.Serialize(arguments);
            return json.Length > 200 ? json[..200] + "..." : json;
        }
        catch (JsonException)
        {
            return arguments.ToString() ?? string.Empty;
        }
    }
}
