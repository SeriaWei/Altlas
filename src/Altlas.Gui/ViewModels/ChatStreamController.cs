using Altlas.Core;
using Altlas.Gui.Models;

namespace Altlas.Gui.ViewModels;

/// <summary>
/// Turns the engine's push-based streaming callbacks into transcript rows: it owns the open
/// thinking block, the open assistant bubble, and the queue of tool cards still waiting for
/// their result. Keeping this state out of <see cref="MainViewModel"/> leaves the view model
/// to own session/commands/UI state instead of the mechanics of streaming assembly.
/// </summary>
/// <remarks>
/// Every method must be called on the UI thread (the view model marshals through the
/// dispatcher first), so the queue and current-item fields need no locking.
/// </remarks>
public sealed class ChatStreamController
{
    private readonly ChatItemCollection _items;
    private readonly Queue<ToolCallItem> _runningTools = new();
    private ThinkingItem? _currentThinking;
    private AssistantMessageItem? _currentAssistant;

    public ChatStreamController(ChatItemCollection items) => _items = items;

    /// <summary>Starts a turn: the next thinking/answer block begins fresh.</summary>
    public void BeginTurn()
    {
        _currentThinking = null;
        _currentAssistant = null;
        _runningTools.Clear();
    }

    /// <summary>Drops any open blocks without finishing them (session switch / clear).</summary>
    public void Reset() => BeginTurn();

    /// <summary>Appends a reasoning chunk, opening a thinking block on the first chunk.</summary>
    public void ThinkingChunk(string chunk)
    {
        if (_currentThinking is null)
        {
            _currentAssistant = null; // a new answer bubble starts fresh after thinking
            _currentThinking = new ThinkingItem();
            _items.Add(_currentThinking);
        }

        _currentThinking.Append(chunk);
    }

    /// <summary>Appends answer text, closing the thinking block first and opening a bubble as needed.</summary>
    public void TextChunk(string chunk)
    {
        CloseThinking();
        if (_currentAssistant is null)
        {
            _currentAssistant = new AssistantMessageItem { IsStreaming = true };
            _items.Add(_currentAssistant);
        }

        _currentAssistant.Append(chunk);
    }

    /// <summary>Adds a tool card and remembers it until its result arrives.</summary>
    public void ToolCall(ToolCallInfo call)
    {
        EndStreaming();
        var item = new ToolCallItem(call.ToolName, call.ArgumentSummary);
        _items.Add(item);
        _runningTools.Enqueue(item);
    }

    /// <summary>
    /// Completes the tool card that matches <paramref name="result"/>. The oldest running
    /// card with the same tool name wins; otherwise the oldest card overall is used, and a
    /// card is created if no call was seen (a result can arrive without its call).
    /// </summary>
    public void ToolResult(ToolResultInfo result)
    {
        ToolCallItem? match = _runningTools.FirstOrDefault(t => t.ToolName == result.ToolName)
                              ?? _runningTools.FirstOrDefault();
        if (match is not null)
            _runningTools.Dequeue();

        if (match is null)
        {
            match = new ToolCallItem(result.ToolName, string.Empty);
            _items.Add(match);
        }

        match.Complete(result.Summary, result.RawResult, result.Elapsed, result.Outcome);
    }

    /// <summary>Flushes pending Markdown into the open blocks (called on a timer).</summary>
    public void Flush()
    {
        _currentThinking?.Commit();
        _currentAssistant?.Commit();
    }

    /// <summary>Finishes and closes both open blocks, keeping the rows in the transcript.</summary>
    public void EndStreaming()
    {
        CloseThinking();
        CloseAnswer();
    }

    private void CloseThinking()
    {
        if (_currentThinking is null) return;
        _currentThinking.Finish();
        _currentThinking = null;
    }

    private void CloseAnswer()
    {
        if (_currentAssistant is null) return;
        _currentAssistant.Finish();
        _currentAssistant = null;
    }
}
