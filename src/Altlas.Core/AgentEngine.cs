using System.Diagnostics;
using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;
using Altlas.Core.TokenCounting;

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
/// Conversation history is owned by the agent framework: every turn passes the new
/// message and a long-lived <see cref="AgentSession"/> to <see cref="ChatClientAgent"/>,
/// whose <see cref="SessionChatHistoryProvider"/> loads the compacted request view and
/// stores the messages the function-invoking loop produced, in order and with the
/// provider's real tool-call ids. The engine only writes history itself for turns that
/// did not complete, because the provider deliberately skips failed runs.
/// </para>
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
    /// <summary>Stored in place of a tool result when a cancelled turn never produced one.</summary>
    private const string CancelledToolResult = "[the turn was cancelled before this tool returned a result]";

    private readonly IChatClient _rawChatClient;
    private readonly IChatClient _chatClient;
    private readonly TurnTrackingChatClient _turnTracker;
    private readonly CalibrationChatClient _calibration;
    private readonly RequestCompactionChatClient _requestCompaction;
    private readonly SessionManager _session;
    private readonly ChatClientAgent _agent;
    private readonly ToolRecorder _recorder;
    private readonly ToolGuard? _guard;
    private readonly Action<string>? _onText;
    private readonly Action<CompressionReport>? _onCompression;
    private readonly Action? _onCheckpoint;
    private readonly Func<IList<AITool>>? _getAdditionalTools;
    private AgentSession? _agentSession;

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
    /// True when the endpoint honours <see cref="ReasoningOutput.Summary"/>. Only the
    /// Responses API does; Chat Completions maps the effort and ignores the output hint,
    /// so sending it there is at best noise.
    /// </summary>
    public bool SupportsReasoningSummary { get; set; }

    /// <summary>
    /// Maximum model requests (agent turns) allowed per run. Null = provider/SDK default.
    /// Used by subagents to enforce their configured turn budget.
    /// </summary>
    public int? MaxTurns
    {
        get => _turnTracker.MaxCalls;
        set
        {
            if (_turnTracker.MaxCalls != value)
                Log.Debug("engine", "Turn budget set to {0}", value?.ToString() ?? "unlimited");

            _turnTracker.MaxCalls = value;
        }
    }

    /// <summary>
    /// The agent-framework conversation session. Created on the first turn and reused for
    /// every later turn, so the framework sees one continuous conversation.
    /// </summary>
    public AgentSession? AgentSession => _agentSession;

    public AgentEngine(
        IChatClient chatClient,
        SessionManager session,
        IList<ITool> tools,
        Action<string>? onToolCall = null,
        Action<string>? onToolResult = null,
        Action<string>? onThinking = null,
        string instructions = "",
        Action<string>? onText = null,
        ToolGuard? guard = null,
        Action<CompressionReport>? onCompression = null,
        ToolRecorder? recorder = null,
        IChatClient? compactionChatClient = null,
        IEnumerable<string>? extraReasoningFields = null,
        AgentSession? agentSession = null,
        bool supportsReasoningSummary = false,
        Action? onCheckpoint = null,
        int emptyReplyMaxRetries = RetryingChatClient.DefaultMaxRetries,
        TimeSpan? emptyReplyBaseDelay = null,
        Action<RetryInfo>? onRetry = null,
        Func<IReadOnlyList<ITool>>? additionalTools = null)
    {
        // Compaction may be configured to use a cheaper model; fall back to the active one.
        _rawChatClient = compactionChatClient ?? chatClient;
        _session = session;

        // Some endpoints answer with the model's raw tool-call markup in the content
        // field instead of a structured tool_calls block (seen with SenseNova: the
        // special tokens arrive detokenized as "<｜DSML｜invoke name=\"...\">"). That text
        // reaches the function-invoking layer as a plain answer, so the loop would end
        // without running the tool. This client recovers those calls below the agent, so
        // they are invoked like any other call and the loop keeps going.
        var textToolCalls = new TextToolCallChatClient(chatClient);

        // Calibration sits directly above the provider-facing text-tool layer, so it
        // measures the exact message list that is sent (after request compaction and
        // deterministic elision) and pairs it with the provider's reported usage.
        _calibration = new CalibrationChatClient(textToolCalls, session);

        // Deterministic hard guard: keeps every individual request inside the window even
        // when summarization fails or a single tool result is oversized.
        var sizeGuard = new ToolResultElisionChatClient(_calibration, session);

        // Request-time compaction: a single turn can contain an unbounded tool-calling
        // loop whose in-flight messages never reach the session's between-turn compaction
        // check. This layer summarizes older in-flight messages before each model call.
        _requestCompaction = new RequestCompactionChatClient(sizeGuard, session, _rawChatClient);

        _turnTracker = new TurnTrackingChatClient(_requestCompaction);
        _chatClient = onThinking is null
            ? _turnTracker
            : new ThinkingRevealChatClient(_turnTracker, onThinking, extraReasoningFields);
        _onText = onText;
        _onCompression = onCompression;
        _onCheckpoint = onCheckpoint;

        // Tool traffic is always recorded, even when no guard was supplied, so later
        // turns can see what the tools actually returned. The guard de-duplicates by
        // reference: a recorder handed in by the caller is typically already observed by
        // the guard handed in alongside it, and re-registering it on every engine rebuild
        // (model switch, new session, reload) would multiply each tool result N times in
        // the session history — silently corrupting the conversation fed to the model.
        _guard = guard ?? new ToolGuard();
        _recorder = recorder ?? new ToolRecorder();
        _guard.AddObserver(_recorder);

        // Wrap every tool with the invocation logger; the tool itself owns its
        // call and result display formatting.
        AITool WrapTool(ITool tool) => new ToolCallLogger(tool, onToolCall, onToolResult, _guard);
        var wrappedTools = tools.Select(WrapTool).ToList();

        var options = new ChatClientAgentOptions
        {
            Name = "Altlas",
            Description = "A general-purpose AI agent with file, command, and search tools.",
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                Tools = wrappedTools,
            },
            // The function-calling loop is installed below instead of being left to MAF:
            // its default decorator caps a single request at 40 model round-trips and then
            // returns the last response *without invoking the pending tool calls*, silently
            // ending the turn mid-work. UseProvidedChatClientAsIs stops MAF from wrapping
            // the pipeline again (an outer default loop would reimpose the same cap).
            UseProvidedChatClientAsIs = true,
            // MAF owns the conversation history: it asks this provider for the request
            // view and reports the produced messages back in order.
            ChatHistoryProvider = new SessionChatHistoryProvider(session),
        };

        // The innermost request-count guard against runaway loops is MaxTurns (our own
        // signal, surfaced as a normal limit stop); this layer only turns function calls
        // into tool invocations, so it imposes no iteration budget of its own.
        // The empty-reply retry sits directly below the loop: a resend is the identical
        // request, and it still passes the turn budget above.
        var emptyReplyRetry = new EmptyResponseRetryChatClient(_chatClient, emptyReplyMaxRetries, emptyReplyBaseDelay)
        {
            OnRetry = onRetry,
        };
        var functionLoop = new FunctionInvokingChatClient(emptyReplyRetry)
        {
            MaximumIterationsPerRequest = int.MaxValue,
        };

        _agent = new ChatClientAgent(functionLoop, options);
        _agentSession = agentSession;
        SupportsReasoningSummary = supportsReasoningSummary;

        // Charge the parts of every request that never appear in the session history:
        // the system instructions and every tool's JSON schema. Without this the budget
        // check under-reports by a fixed amount on every single turn.
        var baseOverhead = EstimateStaticOverhead(session.TokenCounter, instructions, wrappedTools);
        session.FixedOverheadTokens = baseOverhead;

        // The host publishes a new snapshot as tools become available. Bind it to
        // one run rather than mutating the agent or its session from a worker thread.
        if (additionalTools is not null)
        {
            IReadOnlyList<ITool>? previous = null;
            List<AITool> extra = [];
            _getAdditionalTools = () =>
            {
                var snapshot = additionalTools();
                if (!ReferenceEquals(snapshot, previous))
                {
                    extra = snapshot.Select(WrapTool).ToList();
                    session.FixedOverheadTokens = baseOverhead + EstimateStaticOverhead(session.TokenCounter, null, extra);
                    previous = snapshot;
                }
                return extra;
            };
        }

        Log.Info("engine",
            $"Engine built | {wrappedTools.Count} tool(s): {string.Join(", ", wrappedTools.Select(t => t.Name))} " +
            $"| instructions {instructions.Length} chars, fixed overhead ~{session.FixedOverheadTokens:N0} tokens, " +
            $"window {_session.MaxContextTokens:N0} tokens (threshold {session.CompressionThreshold:P0})");
    }

    /// <summary>
    /// Token cost of the request envelope that is identical on every turn: the system
    /// instructions plus the name, description and JSON schema of each tool. Counted
    /// with the session's own counter so the overhead is in the same units as the
    /// history estimate it is added to.
    /// </summary>
    private static int EstimateStaticOverhead(
        ITokenCounter counter,
        string? instructions,
        IReadOnlyList<AITool> tools)
    {
        var tokens = counter.CountText(instructions);

        foreach (var tool in tools)
        {
            tokens += counter.CountText(tool.Name);
            tokens += counter.CountText(tool.Description);

            if (tool is AIFunctionDeclaration declaration)
            {
                tokens += counter.CountText(declaration.JsonSchema.ToString());
                tokens += counter.CountText(declaration.ReturnJsonSchema?.ToString());
            }
        }

        return tokens;
    }

    /// <summary>
    /// Sends a user message and runs the agent loop.
    /// Returns the final assistant response text.
    /// </summary>
    /// <summary>
    /// Asks the host to persist the session mid-turn (turn start, after each tool result).
    /// Best effort: a failed checkpoint must never fail the turn, and the regular save at
    /// the end of the turn still runs.
    /// </summary>
    private void Checkpoint()
    {
        if (_onCheckpoint is null)
            return;

        try
        {
            _onCheckpoint();
        }
        catch (Exception ex)
        {
            Log.Warning("engine", $"Session checkpoint failed: {ex.Message}");
        }
    }

    public async Task<string> RunAsync(string userMessage, CancellationToken ct = default)
    {
        var result = await RunTurnAsync(userMessage, ct);
        return result.Text;
    }

    /// <summary>
    /// Sends a user message, streams the answer through <c>onText</c>, and returns a
    /// structured result. The agent framework stores the completed turn (prompt, tool
    /// traffic, answer) in the session.
    /// </summary>
    public Task<TurnResult> RunTurnAsync(string userMessage, CancellationToken ct = default)
        => RunTurnAsync(
            new ChatMessage(ChatRole.User, userMessage),
            userMessage,
            TranscriptEventKind.User,
            ct);

    /// <summary>
    /// Injects a background notification and runs a turn so the model can react to it.
    /// Used for subagent completions, which are not user messages.
    /// <para>
    /// The notification travels as a user turn with an XML-style marker instead of a
    /// mid-conversation system message: several providers only accept system content at
    /// the start of a conversation, and a system message in the middle would also be
    /// treated as a higher-priority instruction than it is.
    /// </para>
    /// </summary>
    public Task<TurnResult> RunNotificationAsync(string message, CancellationToken ct = default)
        => RunTurnAsync(
            new ChatMessage(ChatRole.User, $"<background-notification>\n{message}\n</background-notification>"),
            message,
            TranscriptEventKind.System,
            ct);

    private async Task<TurnResult> RunTurnAsync(
        ChatMessage input,
        string transcriptText,
        TranscriptEventKind transcriptKind,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        // Account for newly available tool schemas before the compression check.
        var runOptions = BuildRunOptions();
        _recorder.BeginTurn();
        _turnTracker.Reset();
        _calibration.Reset();

        // The transcript records the prompt immediately; the model history is written by
        // the history provider once the run completes. Persist right here so a crash or
        // kill during a long first turn still leaves the prompt (and later tool traffic)
        // recoverable instead of losing the whole session.
        _session.BeginTurn(transcriptText, transcriptKind);
        Checkpoint();

        // One turn spans the whole prompt: what was asked, on which model, and how much of the
        // window is already used. Without this a failure midway leaves no way to tell what was
        // being sent.
        Log.Info("engine",
            $"Turn started ({transcriptKind}): \"{LogFormatter.OneLine(Truncate(transcriptText, 200))}\" " +
            $"| history {_session.OriginalHistory.Count} message(s), ~{_session.EstimatedTokens:N0} tokens " +
            $"({_session.UsageRatio:P0} of {_session.MaxContextTokens:N0})");

        Log.Debug("engine", "Prompt message: {0}", LogFormatter.OneLine(Truncate(input.Text, 4000)));

        // Check if compression is needed before sending. Use the raw client so the
        // compression request is not counted as an agent turn. A failed summary must
        // not kill the turn; the eliding chat client still guards the request size.
        // The outgoing prompt is passed in because it is not in the history yet.
        if (_session.ShouldCompress(input))
        {
            Log.Info("engine",
                $"Context at {_session.UsageRatio:P0}; compacting " +
                $"({_session.CompressedHistory.Count} message(s) retained)");

            try
            {
                var report = await _session.CompressAsync(_rawChatClient, ct);
                if (report.Performed)
                {
                    Log.Info("engine",
                        $"Compaction done: {report.MessagesBefore} -> {report.MessagesAfter} message(s), " +
                        $"~{report.TokensBefore:N0} -> ~{report.TokensAfter:N0} tokens " +
                        $"(saved ~{report.TokensSaved:N0})");
                    _onCompression?.Invoke(report);
                }
                else
                {
                    Log.Debug("engine", "Compaction skipped: nothing old enough to summarize");
                }
            }
            catch (CompressionException ex)
            {
                // Keep going with the uncompressed history.
                Log.Warning("engine", $"Compaction failed; the uncompressed history is used: {ex.Message}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("engine", "Compaction failed unexpectedly; the uncompressed history is used", ex);
            }
        }

        // The framework rebuilds its in-flight message list from the (possibly just
        // compacted) session on this run, so request-level compaction starts fresh.
        _requestCompaction.Reset();
        var agentSession = await GetSessionAsync(ct).ConfigureAwait(false);

        var responseText = new StringBuilder();
        var turnMessages = new List<ChatMessage>();
        var assistantParts = new List<AIContent>();
        var toolCalls = 0;
        var cancelled = false;
        var limitReached = false;
        var completed = false;

        try
        {
            await foreach (var update in _agent
                .RunStreamingAsync(input, agentSession, runOptions, ct)
                .ConfigureAwait(false))
            {
                // Stream text as it arrives so the user sees progress immediately.
                if (!string.IsNullOrEmpty(update.Text))
                {
                    responseText.Append(update.Text);
                    _session.AppendAssistantText(update.Text);
                    _onText?.Invoke(update.Text);
                }

                toolCalls += CollectTurnMessages(update, assistantParts, turnMessages);
            }

            completed = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
            Log.Info("engine",
                $"Turn cancelled after {sw.Elapsed.TotalSeconds:0.#}s " +
                $"({responseText.Length} answer character(s), {toolCalls} tool call(s) so far)");
        }
        catch (Exception ex) when (_turnTracker.LimitReached && TurnTrackingChatClient.IsLimitException(ex))
        {
            // The turn budget is a normal stop condition, not a failure. Keep the text
            // and tool traffic collected so far.
            limitReached = true;
            Log.Warning("engine",
                $"Turn stopped at the turn limit ({MaxTurns} request(s)) after " +
                $"{sw.Elapsed.TotalSeconds:0.#}s");
        }
        catch (Exception ex)
        {
            // The turn failed: record the request and the partial answer before rethrowing, so
            // the log says what was sent and how far the model got.
            Log.Error("engine",
                $"Turn failed after {sw.Elapsed.TotalSeconds:0.#}s " +
                $"({responseText.Length} answer character(s), {toolCalls} tool call(s) completed)",
                ex);
            throw;
        }
        finally
        {
            // A failed run is never stored by the history provider, so the engine records
            // the prompt and whatever the model produced. Unanswered tool calls get a
            // placeholder result: leaving one unmatched makes every later request fail.
            if (!completed)
            {
                FlushAssistant(assistantParts, turnMessages);
                _session.AppendPartialTurn(input, turnMessages, CancelledToolResult);
                Log.Debug("engine",
                    "Partial turn stored: {0} message(s), tool calls answered with a placeholder",
                    turnMessages.Count + 1);
            }

            _session.FinishTurn();
        }

        // A plan whose items are all done is finished: drop it at the end of the turn so the
        // next prompt starts with a clean list instead of a stale checklist.
        if (_session.Todos.Snapshot.AllCompleted)
            _session.Todos.Clear();

        sw.Stop();

        var turns = limitReached
            ? Math.Max(0, _turnTracker.Calls - 1)
            : _turnTracker.Calls;

        var result = new TurnResult(
            responseText.ToString(),
            toolCalls,
            sw.Elapsed,
            _session.EstimatedTokens,
            cancelled)
        {
            Turns = turns,
            LimitReached = limitReached,
        };

        Log.Info("engine",
            $"Turn finished in {sw.Elapsed.TotalSeconds:0.#}s | {turns} model request(s), " +
            $"{toolCalls} tool call(s), {responseText.Length} answer character(s)" +
            (result.EstimatedTokens > 0
                ? $", context ~{result.EstimatedTokens:N0} tokens ({_session.UsageRatio:P0})"
                : string.Empty) +
            (cancelled ? " [cancelled]" : string.Empty) +
            (limitReached ? " [turn limit]" : string.Empty));

        return result;
    }

    /// <summary>Truncates text for a log line, marking that it was cut.</summary>
    private static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text!.Length <= maxChars)
            return text ?? string.Empty;

        return string.Concat(text.AsSpan(0, maxChars), $"… (+{text.Length - maxChars} chars)");
    }

    /// <summary>
    /// Rebuilds the assistant/tool messages of the running turn from the stream. These
    /// are only used when the run does not complete; a completed run is stored by the
    /// history provider. Returns the number of tool calls seen.
    /// </summary>
    private static int CollectTurnMessages(
        AgentResponseUpdate update,
        List<AIContent> assistantParts,
        List<ChatMessage> turnMessages)
    {
        if (update.Contents is null)
            return 0;

        var isToolMessage = update.Role == ChatRole.Tool
            || update.Contents.Any(content => content is FunctionResultContent);

        if (isToolMessage)
        {
            FlushAssistant(assistantParts, turnMessages);
            turnMessages.Add(new ChatMessage(ChatRole.Tool, update.Contents.ToList()));
            return 0;
        }

        var calls = 0;
        foreach (var content in update.Contents)
        {
            switch (content)
            {
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    assistantParts.Add(new TextContent(text.Text));
                    break;

                case FunctionCallContent call:
                    assistantParts.Add(call);
                    calls++;
                    break;
            }
        }

        return calls;
    }

    /// <summary>
    /// Closes the assistant message being accumulated: its text coalesced into one part,
    /// followed by the tool calls that were requested in the same round.
    /// </summary>
    private static void FlushAssistant(List<AIContent> parts, List<ChatMessage> turnMessages)
    {
        if (parts.Count == 0)
            return;

        var text = string.Concat(parts.OfType<TextContent>().Select(t => t.Text));
        var calls = parts.OfType<FunctionCallContent>().ToList();

        var contents = new List<AIContent>(calls.Count + 1);
        if (!string.IsNullOrEmpty(text))
            contents.Add(new TextContent(text));
        contents.AddRange(calls);

        if (contents.Count > 0)
            turnMessages.Add(new ChatMessage(ChatRole.Assistant, contents));

        parts.Clear();
    }

    private ChatClientAgentRunOptions BuildRunOptions()
    {
        var runOptions = new ChatClientAgentRunOptions();

        // The framework adds run-specific tools to the agent's built-in tools.
        if (_getAdditionalTools?.Invoke() is { Count: > 0 } tools)
            runOptions.ChatOptions = new ChatOptions { Tools = tools };

        if (ThinkingEffort is { } effort)
        {
            runOptions.ChatOptions ??= new ChatOptions();
            var reasoning = new ReasoningOptions { Effort = ResolveEffort(effort) };

            // The Responses API returns reasoning as a separate summary output; effort
            // alone does not ask the provider to include it. Chat Completions ignores
            // this hint, so only set it where it is honoured.
            if (SupportsReasoningSummary)
                reasoning.Output = ReasoningOutput.Summary;

            runOptions.ChatOptions.Reasoning = reasoning;
        }

        if (MaxTokens.HasValue)
        {
            runOptions.ChatOptions ??= new ChatOptions();
            runOptions.ChatOptions.MaxOutputTokens = MaxTokens.Value;
        }

        return runOptions;
    }

    /// <summary>Returns the conversation session, creating it on first use.</summary>
    private async ValueTask<AgentSession> GetSessionAsync(CancellationToken ct)
        => _agentSession ??= await _agent.CreateSessionAsync(ct).ConfigureAwait(false);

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
            Log.Info("engine", "Reasoning disabled");
            ThinkingEffort = null;
            return true;
        }

        var level = effort.ToLowerInvariant();
        if (level is "off" or "none")
        {
            Log.Info("engine", "Reasoning disabled");
            ThinkingEffort = null;
            return true;
        }

        if (!SupportedEfforts.Contains(level))
        {
            Log.Warning("engine",
                $"Thinking level '{effort}' was rejected; the model accepts: " +
                $"{string.Join(", ", SupportedEfforts)}");
            return false;
        }

        Log.Info("engine", $"Reasoning effort set to '{level}'");
        ThinkingEffort = level;
        return true;
    }
}
