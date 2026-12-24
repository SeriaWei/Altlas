using Altlas.Core;
using Altlas.Gui.Models;
using Microsoft.Extensions.AI;

namespace Altlas.Gui.ViewModels;

/// <summary>
/// Turns a persisted conversation back into transcript rows. Prefers the display transcript
/// (which preserves thinking blocks, tool cards and timings) and falls back to the raw
/// message history for sessions that predate it.
/// </summary>
internal static class TranscriptReplayer
{
    /// <summary>Builds rows from the display transcript, pairing each tool result with its call.</summary>
    public static IReadOnlyList<ChatItem> FromTranscript(IReadOnlyList<TranscriptEvent> events)
    {
        var items = new List<ChatItem>();
        var running = new List<ToolCallItem>();

        foreach (var ev in events)
        {
            switch (ev.Kind)
            {
                case TranscriptEventKind.User:
                    items.Add(new UserMessageItem(ev.Text));
                    break;

                case TranscriptEventKind.Assistant:
                {
                    var assistant = new AssistantMessageItem();
                    assistant.SetMarkdown(ev.Text);
                    items.Add(assistant);
                    break;
                }

                case TranscriptEventKind.Thinking:
                {
                    var thinking = new ThinkingItem();
                    thinking.SetMarkdown(ev.Text);
                    items.Add(thinking);
                    break;
                }

                case TranscriptEventKind.ToolCall:
                {
                    var card = new ToolCallItem(ev.ToolName ?? "tool", ev.Text);
                    items.Add(card);
                    running.Add(card);
                    break;
                }

                case TranscriptEventKind.ToolResult:
                {
                    var match = running.FirstOrDefault(t => t.ToolName == ev.ToolName)
                                ?? running.FirstOrDefault();
                    if (match is not null)
                    {
                        running.Remove(match);
                    }
                    else
                    {
                        match = new ToolCallItem(ev.ToolName ?? "tool", string.Empty);
                        items.Add(match);
                    }

                    match.Complete(
                        ev.Summary ?? string.Empty,
                        ev.Text,
                        TimeSpan.FromMilliseconds(ev.ElapsedMilliseconds),
                        ev.Outcome);
                    break;
                }

                case TranscriptEventKind.System:
                    items.Add(new SystemMessageItem(ev.Text, SystemNoticeKind.Info));
                    break;
            }
        }

        return items;
    }

    /// <summary>
    /// Replays a conversation that predates display transcripts. Each message is rendered by
    /// role — user prompt, assistant answer, or a tool card.
    /// </summary>
    public static IReadOnlyList<ChatItem> FromHistory(IReadOnlyList<ChatMessage> messages)
    {
        var items = new List<ChatItem>();

        foreach (var msg in messages)
        {
            var role = msg.Role.Value;
            var text = string.IsNullOrWhiteSpace(msg.Text) ? SessionManager.Describe(msg) : msg.Text;
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (role.Equals("user", StringComparison.OrdinalIgnoreCase))
                items.Add(new UserMessageItem(text));
            else if (role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
            {
                var assistant = new AssistantMessageItem();
                assistant.SetMarkdown(text);
                items.Add(assistant);
            }
            else if (role.Equals("tool", StringComparison.OrdinalIgnoreCase))
            {
                var card = new ToolCallItem("tool", string.Empty);
                card.Complete(Preview(text), Preview(text, 6000), TimeSpan.Zero, ToolOutcome.Success);
                items.Add(card);
            }
            else
                items.Add(new SystemMessageItem($"[{role}] {text}", SystemNoticeKind.Info));
        }

        return items;
    }

    private static string Preview(string value, int max = 800) =>
        value.Length > max ? value[..max] + $"\n… [truncated {value.Length - max} chars]" : value;
}
