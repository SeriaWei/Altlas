using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Agents.AI;
using Altlas.Core.Configuration;

namespace Altlas.Core;

/// <summary>
/// The outcome of one agent turn.
/// </summary>
/// <param name="Text">Final assistant text (may be empty when the turn ended on a tool call).</param>
/// <param name="ToolCalls">Number of tool invocations performed.</param>
/// <param name="Elapsed">Wall-clock duration of the turn.</param>
/// <param name="EstimatedTokens">Estimated tokens now held in the session.</param>
/// <param name="Cancelled">True when the turn was interrupted.</param>
public sealed record TurnResult(
    string Text,
    int ToolCalls,
    TimeSpan Elapsed,
    int EstimatedTokens,
    bool Cancelled)
{
    /// <summary>Number of model requests (agent turns) made during this run.</summary>
    public int Turns { get; init; }

    /// <summary>True when the run stopped because it reached <see cref="AgentEngine.MaxTurns"/>.</summary>
    public bool LimitReached { get; init; }
}

/// <summary>
/// Core agent engine that orchestrates the LLM conversation loop,
/// tool invocation, and session compression.
/// <para>
/// The engine owns no disposable resources of its own: the chat client pipeline
/// belongs to whoever built it (disposed there, e.g. <c>ModelManager</c>), and the
/// session, tool guard, and recorder are injected by the host. <c>ChatClientAgent</c>
/// itself is not <see cref="IDisposable"/>. Engines replaced on model switches or
/// session changes are simply dropped, so a future Dispose here would leak or
/// double-release someone else's resources.
/// </para>
/// </summary>
public class AgentEngine
{
    private readonly IChatClient _rawChatClient;
    private readonly IChatClient _chatClient;
    private readonly TurnTrackingChatClient _turnTracker;
    private readonly SessionManager _session;
    private readonly ChatClientAgent _agent;
    private readonly ToolRecorder _recorder;
    private readonly ToolGuard? _guard;
    private readonly Action<string>? _onText;
    private readonly Action<CompressionReport>? _onCompression;
    private int _turnIndex;

    public SessionManager Session => _session;

    /// <summary>
    /// System instructions (e.g. loaded from AGENTS.md) that guide the agent's behavior.
    /// </summary>
    public string Instructions => _agent.Instructions ?? string.Empty;

    /// <summary>
    /// Current thinking effort level, or null if reasoning is disabled.
    /// Must be one of the levels declared by the active model.
    /// </summary>
    public string? ThinkingEffort { get; set; }

    /// <summary>
    /// Effort levels the active model accepts. The value is sent to the API verbatim.
    /// </summary>
    public IReadOnlyList<string> SupportedEfforts { get; set; } = ModelEntry.SupportedThinkingEfforts;

    /// <summary>
    /// Maximum output tokens. Null = provider default.
    /// </summary>
    public int? MaxTokens { get; set; }

    /// <summary>
    /// Maximum model requests (agent turns) allowed per run. Null = provider/SDK default.
    /// Used by subagents to enforce their configured turn budget.
    /// </summary>
    public int? MaxTurns
    {
        get => _turnTracker.MaxCalls;
        set => _turnTracker.MaxCalls = value;
    }

    public AgentEngine(
        IChatClient chatClient,
        SessionManager session,
        IList<ToolRegistration> tools,
        Action<string>? onToolCall = null,
        Action<string>? onToolResult = null,
        Action<string>? onThinking = null,
        string instructions = "",
        Action<string>? onText = null,
        ToolGuard? guard = null,
        Action<CompressionReport>? onCompression = null,
        ToolRecorder? recorder = null,
        IChatClient? compactionChatClient = null,
        IEnumerable<string>? extraReasoningFields = null)
    {
        // Compaction may be configured to use a cheaper model; fall back to the active one.
        _rawChatClient = compactionChatClient ?? chatClient;
        _session = session;

        // Guard each individual request against tool output that grew past the window
        // inside one turn. The session-level summary still runs between turns.
        var sizeGuard = new ToolResultElisionChatClient(chatClient, session);
        _turnTracker = new TurnTrackingChatClient(sizeGuard);
        _chatClient = onThinking is null
            ? _turnTracker
            : new ThinkingRevealChatClient(_turnTracker, onThinking, extraReasoningFields);
        _onText = onText;
        _onCompression = onCompression;

        // Tool traffic is always recorded, even when no guard was supplied, so later
        // turns can see what the tools actually returned. The guard de-duplicates by
        // reference: a recorder handed in by the caller is typically already observed by
        // the guard handed in alongside it, and re-registering it on every engine rebuild
        // (model switch, new session, reload) would multiply each tool result N times in
        // the session history — silently corrupting the conversation fed to the model.
        _guard = guard ?? new ToolGuard();
        _recorder = recorder ?? new ToolRecorder();
        _guard.AddObserver(_recorder);

        // Wrap tools with the call logger, passing each tool's formatter
        var wrappedTools = tools
            .Select(r => (AITool)new ToolCallLogger(
                (AIFunction)r.Tool,
                onToolCall,
                onToolResult,
                r.Formatter,
                _guard))
            .ToList();

        // Keep any non-AIFunction tools unwrapped
        foreach (var r in tools)
        {
            if (r.Tool is not AIFunction && !wrappedTools.Contains(r.Tool))
                wrappedTools.Add(r.Tool);
        }

        _agent = new ChatClientAgent(
            chatClient: _chatClient,
            instructions: instructions,
            name: "Altlas",
            description: "A general-purpose AI agent with file, command, and search tools.",
            tools: wrappedTools);
    }

    /// <summary>
    /// Sends a user message and runs the agent loop.
    /// Returns the final assistant response text.
    /// </summary>
    public async Task<string> RunAsync(string userMessage, CancellationToken ct = default)
    {
        var result = await RunTurnAsync(userMessage, ct);
        return result.Text;
    }

    /// <summary>
    /// Sends a user message, streams the answer through <c>onText</c>, and returns a
    /// structured result. Tool calls and results are recorded into the session so later
    /// turns see what actually happened.
    /// </summary>
    public Task<TurnResult> RunTurnAsync(string userMessage, CancellationToken ct = default)
        => RunTurnAsync(userMessage, ChatRole.User, ct);

    /// <summary>
    /// Injects a system notification and runs a turn so the model can react to it.
    /// Used for background subagent completions, which are not user messages.
    /// </summary>
    public Task<TurnResult> RunNotificationAsync(string message, CancellationToken ct = default)
        => RunTurnAsync(message, ChatRole.System, ct);

    private async Task<TurnResult> RunTurnAsync(string message, ChatRole role, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        _recorder.BeginTurn();
        _turnIndex++;
        _turnTracker.Reset();

        if (role == ChatRole.User)
            _session.AddUserMessage(message);
        else
            _session.AddSystemMessage(message);

        // Check if compression is needed before sending. Use the raw client so the
        // compression request is not counted as an agent turn. A failed summary must
        // not kill the turn; the eliding chat client still guards the request size.
        if (_session.ShouldCompress())
        {
            try
            {
                var report = await _session.CompressAsync(_rawChatClient, ct);
                if (report.Performed)
                    _onCompression?.Invoke(report);
            }
            catch (CompressionException)
            {
                // Keep going with the uncompressed history.
            }
        }

        // Get messages for LLM
        var messages = _session.GetMessagesForLLM().ToList();

        // Build run options with reasoning effort if configured
        var runOptions = new ChatClientAgentRunOptions();
        if (ThinkingEffort is { } effort)
        {
            runOptions.ChatOptions ??= new ChatOptions();
            runOptions.ChatOptions.Reasoning = new ReasoningOptions
            {
                Effort = ResolveEffort(effort),
                // The Responses API returns reasoning as a separate summary output;
                // effort alone does not ask the provider to include that summary.
                Output = ReasoningOutput.Summary,
            };
        }

        if (MaxTokens.HasValue)
        {
            runOptions.ChatOptions ??= new ChatOptions();
            runOptions.ChatOptions.MaxOutputTokens = MaxTokens.Value;
        }

        // Run the agent (streaming for real-time thinking and answer output)
        var agentSession = await _agent.CreateSessionAsync(string.Empty, ct);
        var responseUpdates = _agent.RunStreamingAsync(
            messages,
            agentSession,
            runOptions,
            ct);

        var responseText = new StringBuilder();
        var toolCalls = new List<FunctionCallContent>();
        var cancelled = false;
        var limitReached = false;

        try
        {
            await foreach (var update in responseUpdates)
            {
                // Stream text as it arrives so the user sees progress immediately.
                if (!string.IsNullOrEmpty(update.Text))
                {
                    responseText.Append(update.Text);
                    _session.AppendAssistantText(update.Text);
                    _onText?.Invoke(update.Text);
                }

                // Collect tool calls
                if (update.Contents is not null)
                {
                    foreach (var content in update.Contents)
                    {
                        if (content is FunctionCallContent fnCall)
                            toolCalls.Add(fnCall);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex) when (_turnTracker.LimitReached && TurnTrackingChatClient.IsLimitException(ex))
        {
            // The turn budget is a normal stop condition, not a failure. Keep the text
            // and tool traffic collected so far.
            limitReached = true;
        }

        var finalText = responseText.ToString();

        // Record the turn: assistant text, then tool calls, then their results.
        _session.AddAssistantMessage(finalText);

        if (toolCalls.Count > 0)
        {
            var callIds = toolCalls
                .Select((_, i) => $"altlas_t{_turnIndex}_c{i}")
                .ToList();

            _session.AddToolCalls(toolCalls, callIds);

            var results = _recorder.Results;
            var raw = results.Select(r => r.RawResult).ToList();

            _session.AddToolResults(raw, callIds.Take(raw.Count).ToList());
        }

        _session.FinishTurn();
        sw.Stop();

        var turns = limitReached
            ? Math.Max(0, _turnTracker.Calls - 1)
            : _turnTracker.Calls;

        return new TurnResult(
            finalText,
            toolCalls.Count,
            sw.Elapsed,
            _session.EstimatedTokens,
            cancelled)
        {
            Turns = turns,
            LimitReached = limitReached,
        };
    }

    /// <summary>
    /// Maps a thinking level to Microsoft.Extensions.AI ReasoningEffort.
    /// Levels the active model does not declare are rejected by <see cref="SetThinking"/>;
    /// anything unrecognized falls back to Medium.
    /// </summary>
    protected internal ReasoningEffort ResolveEffort(string effort) => effort.ToLowerInvariant() switch
    {
        "off" or "none" => ReasoningEffort.None,
        "minimal" or "low" => ReasoningEffort.Low,
        "medium" => ReasoningEffort.Medium,
        "high" => ReasoningEffort.High,
        "xhigh" or "max" or "extra_high" => ReasoningEffort.ExtraHigh,
        _ => ReasoningEffort.Medium,
    };

    /// <summary>
    /// Sets the thinking effort, rejecting levels the active model does not declare.
    /// Returns false when <paramref name="effort"/> is unsupported.
    /// </summary>
    public bool SetThinking(string? effort)
    {
        if (effort is null)
        {
            ThinkingEffort = null;
            return true;
        }

        var level = effort.ToLowerInvariant();
        if (level is "off" or "none")
        {
            ThinkingEffort = null;
            return true;
        }

        if (!SupportedEfforts.Contains(level))
            return false;

        ThinkingEffort = level;
        return true;
    }

}