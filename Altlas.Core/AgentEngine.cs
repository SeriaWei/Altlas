using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Agents.AI;
using Altlas.Core.Configuration;

namespace Altlas.Core;

/// <summary>
/// Core agent engine that orchestrates the LLM conversation loop,
/// tool invocation, and session compression.
/// </summary>
public class AgentEngine
{
    private readonly IChatClient _chatClient;
    private readonly SessionManager _session;
    private readonly ChatClientAgent _agent;

    public SessionManager Session => _session;

    /// <summary>
    /// System instructions (e.g. loaded from AGENTS.md) that guide the agent's behavior.
    /// </summary>
    public string Instructions => _agent.Instructions ?? string.Empty;

    /// <summary>
    /// Current thinking effort level ("minimal", "low", "medium", "high", "xhigh", "max"),
    /// or null if reasoning is disabled.
    /// </summary>
    public string? ThinkingEffort { get; set; }

    /// <summary>
    /// Per-model thinking level map (Altlas level → provider value).
    /// </summary>
    public Dictionary<string, string>? ThinkingLevelMap { get; set; }

    /// <summary>
    /// Maximum output tokens. Null = provider default.
    /// </summary>
    public int? MaxTokens { get; set; }

    public AgentEngine(
        IChatClient chatClient,
        SessionManager session,
        IList<ToolRegistration> tools,
        Action<string>? onToolCall = null,
        Action<string>? onToolResult = null,
        Action<string>? onThinking = null,
        string instructions = "")
    {
        _chatClient = onThinking is null ? chatClient
            : new ThinkingRevealChatClient(chatClient, onThinking);
        _session = session;

        // Wrap tools with the call logger, passing each tool's formatter
        var wrappedTools = tools
            .Select(r => (AITool)new ToolCallLogger(
                (AIFunction)r.Tool,
                onToolCall,
                onToolResult,
                r.Formatter))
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
    public async Task<string> RunAsync(
        string userMessage,
        CancellationToken ct = default)
    {
        _session.AddUserMessage(userMessage);

        // Check if compression is needed before sending
        if (_session.ShouldCompress())
        {
            await _session.CompressAsync(_chatClient, ct);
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
                Effort = MapEffort(effort),
            };
        }

        if (MaxTokens.HasValue)
        {
            runOptions.ChatOptions ??= new ChatOptions();
            runOptions.ChatOptions.MaxOutputTokens = MaxTokens.Value;
        }

        // Run the agent (streaming for real-time thinking output)
        var session = await _agent.CreateSessionAsync("", ct);
        var responseUpdates = _agent.RunStreamingAsync(
            messages,
            session,
            runOptions,
            ct);

        var responseText = new StringBuilder();
        var toolCalls = new List<FunctionCallContent>();

        await foreach (var update in responseUpdates)
        {
            // Collect text content
            if (!string.IsNullOrEmpty(update.Text))
                responseText.Append(update.Text);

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

        var finalText = responseText.ToString();

        // Add assistant response to both histories
        _session.AddAssistantMessage(finalText);

        // Collect tool call results
        foreach (var fnCall in toolCalls)
        {
            var args = fnCall.Arguments?.ToString() ?? "{}";
            _session.AddToolMessage(fnCall.Name, args);
        }

        return finalText;
    }

    /// <summary>
    /// Maps Altlas thinking levels to Microsoft.Extensions.AI ReasoningEffort,
    /// applying the model's per-level map first (Altlas level → provider value → enum).
    /// </summary>
    protected internal ReasoningEffort MapEffort(string effort)
    {
        // Apply per-model thinking level map: Altlas level → provider value
        var mapped = ThinkingLevelMap != null &&
                    ThinkingLevelMap.TryGetValue(effort.ToLowerInvariant(), out var providerValue)
            ? providerValue.ToLowerInvariant()
            : effort.ToLowerInvariant();

        return mapped switch
        {
            "off" or "none" => ReasoningEffort.None,
            "minimal" or "low" => ReasoningEffort.Low,
            "medium" => ReasoningEffort.Medium,
            "high" => ReasoningEffort.High,
            "xhigh" or "max" or "extra_high" => ReasoningEffort.ExtraHigh,
            _ => ReasoningEffort.Medium,
        };
    }
}
