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
        IList<AITool> tools)
    {
        _chatClient = chatClient;
        _session = session;

        _agent = new ChatClientAgent(
            chatClient: _chatClient,
            name: "Altlas",
            description: "A general-purpose AI agent with file, command, and search tools.",
            tools: tools);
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

        // Run the agent
        var response = await _agent.RunAsync(
            messages: messages,
            options: runOptions,
            cancellationToken: ct);

        var responseText = response.Text;

        // Add assistant response to both histories
        _session.AddAssistantMessage(responseText);

        // Collect tool call results from response messages
        foreach (var msg in response.Messages)
        {
            foreach (var content in msg.Contents)
            {
                if (content is FunctionCallContent fnCall)
                {
                    var args = fnCall.Arguments?.ToString() ?? "{}";
                    _session.AddToolMessage(fnCall.Name, args);
                }
            }
        }

        return responseText;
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
