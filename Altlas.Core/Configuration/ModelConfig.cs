namespace Altlas.Core.Configuration;

using Altlas.Core.Subagents;

/// <summary>
/// Represents a single model entry within a provider.
/// </summary>
public sealed class ModelEntry
{
    /// <summary>
    /// Model ID sent to the API (e.g. "gpt-4o", "deepseek-chat").
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Optional display name. Defaults to Id.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Optional context window size in tokens. Used for compression threshold calculation.
    /// If not specified, defaults to 128000.
    /// </summary>
    public int? MaxContextTokens { get; set; }

    /// <summary>
    /// Whether the model supports reasoning/thinking.
    /// </summary>
    public bool Reasoning { get; set; }

    /// <summary>
    /// Default thinking effort level. Must be one of <see cref="SupportedThinkingEfforts"/>.
    /// Null = don't send reasoning parameters (provider default).
    /// </summary>
    public string? ThinkingEffort { get; set; }

    /// <summary>
    /// Maximum output tokens. Null = provider default.
    /// </summary>
    public int? MaxTokens { get; set; }

    /// <summary>
    /// Effort levels this model accepts, sent to the API verbatim.
    /// Example: ["off", "low", "high", "max"].
    /// When null or empty, <see cref="ThinkingEfforts"/> (the built-in levels) is used.
    /// </summary>
    public List<string>? SupportsReasoningEffort { get; set; }

    /// <summary>
    /// Built-in effort levels used when a model does not declare its own.
    /// </summary>
    public static readonly IReadOnlyList<string> SupportedThinkingEfforts =
        new[] { "off", "minimal", "low", "medium", "high", "xhigh", "max" };

    /// <summary>
    /// Gets the effort levels offered for this model: the configured
    /// <see cref="SupportsReasoningEffort"/> list, or the built-in levels when unset.
    /// </summary>
    public IReadOnlyList<string> ThinkingEfforts =>
        SupportsReasoningEffort is { Count: > 0 }
            ? SupportsReasoningEffort.Select(e => e.ToLowerInvariant()).ToList()
            : SupportedThinkingEfforts;

    /// <summary>
    /// Gets the effort levels offered for this model, prefixed with "off".
    /// </summary>
    public IReadOnlyList<string> ThinkingEffortChoices =>
        ThinkingEfforts.Contains("off") ? ThinkingEfforts : new[] { "off" }.Concat(ThinkingEfforts).ToList();

    /// <summary>
    /// Optional custom HTTP headers that override the provider's headers for this model.
    /// </summary>
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>
    /// Gets the effective max context tokens, defaulting to 128000.
    /// </summary>
    public int EffectiveMaxContextTokens => MaxContextTokens ?? 128_000;

    /// <summary>
    /// Gets the display name (falls back to Id).
    /// </summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name!;
}

/// <summary>
/// Represents a provider (platform) that hosts one or more models.
/// Shared settings (BaseUrl, ApiKey, Headers) are defined once here.
/// </summary>
public sealed class ProviderConfig
{
    /// <summary>
    /// API base URL (OpenAI-compatible endpoint).
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// API key for authentication.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// API type. "openai-completions" (Chat Completions, default) or
    /// "openai-responses" (Responses API).
    /// </summary>
    public string Api { get; set; } = "openai-completions";

    /// <summary>
    /// Optional default HTTP headers applied to all models in this provider.
    /// </summary>
    public Dictionary<string, string> Headers { get; set; } = new();

    /// <summary>
    /// Compatibility overrides for non-standard OpenAI-compatible endpoints.
    /// </summary>
    public CompatConfig? Compat { get; set; }

    /// <summary>
    /// The models available under this provider.
    /// </summary>
    public List<ModelEntry> Models { get; set; } = new();
}

/// <summary>
/// Compatibility overrides for endpoints that deviate from standard OpenAI behavior.
/// </summary>
public sealed class CompatConfig
{
    /// <summary>
    /// Whether the endpoint accepts the "developer" role (used by reasoning models'
    /// system prompts on api.openai.com). Set false for providers that reject it.
    /// Note: Microsoft's OpenAI SDK auto-detects this from the endpoint URL; this flag
    /// is stored for documentation and future use.
    /// </summary>
    public bool SupportsDeveloperRole { get; set; } = true;

    /// <summary>
    /// Which request field to use for max output tokens:
    /// "max_completion_tokens" (OpenAI new) or "max_tokens" (standard).
    /// </summary>
    public string? MaxTokensField { get; set; }

    /// <summary>
    /// Additional assistant-message field names that carry thinking text, for
    /// endpoints that deviate from OpenAI's "reasoning_content" convention.
    /// Combined with the built-in defaults ("reasoning", "thinking"), so it is
    /// only needed for other names.
    /// </summary>
    public List<string>? ReasoningFields { get; set; }
}

/// <summary>
/// Root configuration model for appsettings.json.
/// </summary>
public sealed class AppConfig
{
    /// <summary>
    /// Named providers, each with shared connection settings and a list of models.
    /// </summary>
    public Dictionary<string, ProviderConfig> Providers { get; set; } = new();

    /// <summary>
    /// Default model reference. Format: "providerId:modelId" or just "modelId".
    /// </summary>
    public string DefaultModel { get; set; } = string.Empty;

    /// <summary>
    /// Compression threshold ratio (0.0–1.0). Default 0.7 (70%).
    /// </summary>
    public double CompressionThreshold { get; set; } = 0.7;

    /// <summary>
    /// Optional model reference used for compaction summaries, in the same
    /// "provider:model" form as <see cref="DefaultModel"/>. When null or empty the
    /// active model is used. A cheaper/faster model here keeps compaction inexpensive.
    /// </summary>
    public string? CompactionModel { get; set; }

    /// <summary>
    /// Retries performed after the initial attempt when a provider answers HTTP 429
    /// (rate limited / quota exceeded). Each retry waits longer than the previous one
    /// (exponential backoff, starting at <see cref="RateLimitBaseDelaySeconds"/>).
    /// Set to 0 to disable retrying.
    /// </summary>
    public int RateLimitMaxRetries { get; set; } = RetryingChatClient.DefaultMaxRetries;

    /// <summary>
    /// Seconds to wait before the first 429 retry; the wait doubles on every retry.
    /// </summary>
    public double RateLimitBaseDelaySeconds { get; set; } =
        RetryingChatClient.DefaultBaseDelay.TotalSeconds;

    /// <summary><see cref="RateLimitMaxRetries"/> clamped to a usable value.</summary>
    public int EffectiveRateLimitMaxRetries => Math.Max(0, RateLimitMaxRetries);

    /// <summary><see cref="RateLimitBaseDelaySeconds"/> clamped to a usable value.</summary>
    public TimeSpan EffectiveRateLimitBaseDelay =>
        TimeSpan.FromSeconds(Math.Max(0, RateLimitBaseDelaySeconds));

    /// <summary>
    /// Working directory for file tools.
    /// </summary>
    public string WorkingDirectory { get; set; } = Environment.CurrentDirectory;

    /// <summary>
    /// Custom subagent definitions. Each subagent can have its own model, tool
    /// whitelist, and instructions. The main agent delegates tasks to these via
    /// the RunSubagent tool.
    /// </summary>
    public List<SubagentDefinition> Subagents { get; set; } = new();

    /// <summary>
    /// Resolves a model reference ("provider:model" or "model") to a ModelEntry.
    /// Returns null if not found.
    /// </summary>
    public ModelEntry? ResolveModel(string modelRef)
    {
        // Try "provider:model" format first
        var colonIdx = modelRef.IndexOf(':');
        if (colonIdx > 0)
        {
            var providerId = modelRef[..colonIdx];
            var modelId = modelRef[(colonIdx + 1)..];
            if (Providers.TryGetValue(providerId, out var provider))
            {
                return provider.Models.FirstOrDefault(m => m.Id == modelId || m.DisplayName == modelId);
            }
        }

        // Fall back: search all providers for a matching model ID
        foreach (var provider in Providers.Values)
        {
            var match = provider.Models.FirstOrDefault(m => m.Id == modelRef || m.DisplayName == modelRef);
            if (match != null) return match;
        }

        return null;
    }

    /// <summary>
    /// Resolves a model reference to its full info including provider settings.
    /// </summary>
    public (ModelEntry Model, ProviderConfig Provider)? ResolveModelWithProvider(string modelRef)
    {
        var colonIdx = modelRef.IndexOf(':');
        if (colonIdx > 0)
        {
            var providerId = modelRef[..colonIdx];
            var modelId = modelRef[(colonIdx + 1)..];
            if (Providers.TryGetValue(providerId, out var provider))
            {
                var model = provider.Models.FirstOrDefault(m => m.Id == modelId || m.DisplayName == modelId);
                if (model != null) return (model, provider);
            }
        }

        foreach (var provider in Providers.Values)
        {
            var model = provider.Models.FirstOrDefault(m => m.Id == modelRef || m.DisplayName == modelRef);
            if (model != null) return (model, provider);
        }

        return null;
    }

    /// <summary>
    /// Lists all available model references in "provider:model" format.
    /// </summary>
    public IEnumerable<string> GetAllModelRefs()
    {
        foreach (var provider in Providers)
        {
            foreach (var model in provider.Value.Models)
            {
                yield return $"{provider.Key}:{model.Id}";
            }
        }
    }
}
