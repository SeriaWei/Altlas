using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Connects the MAF agent session to <see cref="SessionManager"/>.
///
/// <para>
/// The agent asks this provider for the messages to send on every run and reports back
/// the messages that the run produced. Delegating both halves to MAF is what keeps the
/// stored history in the exact order the model saw it: the function-calling loop emits
/// assistant tool-call messages, tool results and the final answer in sequence, with
/// the provider's real call ids, and that sequence is stored verbatim. Hand-building the
/// same messages after the run cannot reproduce it (all text ends up before all tool
/// calls) and cannot pair results with calls reliably.
/// </para>
///
/// <para>
/// Only a successful run is stored. When a turn is cancelled or stopped at its turn
/// limit MAF reports a failure and skips <see cref="StoreChatHistoryAsync"/>, so the
/// engine records the partial turn itself (see <see cref="SessionManager.AppendPartialTurn"/>),
/// filling in results for tool calls that never ran. A cancelled turn therefore never
/// leaves an assistant tool-call message without matching results, which would make
/// every later request fail.
/// </para>
/// </summary>
public sealed class SessionChatHistoryProvider : ChatHistoryProvider
{
    private readonly SessionManager _session;

    public SessionChatHistoryProvider(SessionManager session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <summary>
    /// Supplies the request view of the conversation: the compaction summary (if any)
    /// followed by the compacted tail. The caller-provided message (the new user turn) is
    /// appended by the base implementation.
    /// </summary>
    protected override ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
        InvokingContext context,
        CancellationToken cancellationToken = default)
        => new(_session.GetMessagesForLLM());

    /// <summary>
    /// Stores the new request message and everything the run produced. The base class
    /// filters out the history it supplied, so this only receives the new turn's messages
    /// in chronological order.
    /// </summary>
    protected override ValueTask StoreChatHistoryAsync(
        InvokedContext context,
        CancellationToken cancellationToken = default)
    {
        _session.AppendHistory(context.RequestMessages);

        if (context.ResponseMessages is { } responses)
            _session.AppendHistory(responses);

        return default;
    }
}
