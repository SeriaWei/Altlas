using Microsoft.Extensions.AI;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;

namespace Altlas.Host;

/// <summary>
/// Manages the active model, its chat client, and model switching.
/// Owns the IChatClient lifecycle so old clients are disposed on switch.
/// </summary>
public sealed class ModelManager
{
    private readonly AppConfig _config;
    private IChatClient? _compactionClient;

    public ModelManager(AppConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// Invoked before each rate-limit retry so the front end can show the wait.
    /// Set before <see cref="Initialize"/>; may fire on a worker thread.
    /// </summary>
    public Action<RateLimitRetryInfo>? OnRateLimitRetry { get; set; }

    /// <summary>
    /// Invoked while a streaming tool call's arguments arrive, before the tool is invoked.
    /// Set before <see cref="Initialize"/>; may fire on a worker thread.
    /// </summary>
    public Action<ToolProgressInfo>? OnToolProgress { get; set; }

    /// <summary>
    /// Resolves the live-progress observation policy a tool declared through
    /// <see cref="ITool.Progress"/>. Set before <see cref="Initialize"/>; may be called on a
    /// worker thread.
    /// </summary>
    public Func<string, ToolProgressSpec?>? ToolProgressSpecs { get; set; }

    /// <summary>Builds a client with the configured retry policy and notification hook.</summary>
    private IChatClient BuildClient(ProviderConfig provider, ModelEntry model, bool observeToolProgress = true) =>
        ChatClientFactory.CreateChatClient(
            provider,
            model,
            _config.EffectiveRateLimitMaxRetries,
            _config.EffectiveRateLimitBaseDelay,
            OnRateLimitRetry,
            observeToolProgress ? OnToolProgress : null,
            observeToolProgress ? ToolProgressSpecs : null);

    /// <summary>
    /// Logs the endpoint a client is about to be built for. The API key is never logged —
    /// only whether one is configured and where the request is going.
    /// </summary>
    private void LogClientTarget(string purpose, ProviderConfig provider, ModelEntry model) =>
        Log.Info("model",
            $"{purpose}: {model.Id} via {provider.Api} at {provider.BaseUrl} " +
            $"(key {(string.IsNullOrWhiteSpace(provider.ApiKey) ? "not configured" : "configured")}, " +
            $"context ~{model.EffectiveMaxContextTokens:N0} tokens, " +
            $"thinking {(string.IsNullOrWhiteSpace(model.ThinkingEffort) ? "off" : model.ThinkingEffort)})");

    /// <summary>The currently selected model.</summary>
    public ModelEntry Model { get; private set; } = null!;

    /// <summary>The provider hosting the current model.</summary>
    public ProviderConfig Provider { get; private set; } = null!;

    /// <summary>The chat client for the current model.</summary>
    public IChatClient ChatClient { get; private set; } = null!;

    /// <summary>
    /// Client used for compaction summaries. Falls back to the active model when
    /// <see cref="AppConfig.CompactionModel"/> is not configured.
    /// </summary>
    public IChatClient CompactionChatClient => _compactionClient ?? ChatClient;

    /// <summary>Provider id of the active model.</summary>
    public string ProviderId =>
        // Prefer the provider instance the model was resolved from; two providers may
        // expose models with the same id, and the first one is not necessarily the
        // provider that was selected.
        _config.Providers.FirstOrDefault(p => ReferenceEquals(p.Value, Provider)).Key
        ?? _config.Providers.FirstOrDefault(p => p.Value.Models.Any(m => m.Id == Model.Id)).Key
        ?? _config.Providers.Keys.FirstOrDefault()
        ?? "unknown";

    /// <summary>Full <c>provider:model</c> reference of the active model.</summary>
    public string ModelRef => $"{ProviderId}:{Model.Id}";

    /// <summary>
    /// Initializes the model from the config's default model.
    /// Throws when the default model is not found.
    /// </summary>
    public void Initialize()
    {
        var resolved = _config.ResolveModelWithProvider(_config.DefaultModel)
            ?? throw new InvalidOperationException(
                $"Default model '{_config.DefaultModel}' was not found. " +
                $"Available: {string.Join(", ", _config.GetAllModelRefs())}");

        Model = resolved.Model;
        Provider = resolved.Provider;
        ChatClient = BuildClient(Provider, Model);
        _compactionClient = CreateCompactionClient();

        LogClientTarget("Model initialized", Provider, Model);

        if (_compactionClient is not null)
            Log.Info("model", "Compaction uses a dedicated client (separate from the active model)");
    }

    /// <summary>
    /// Builds the client configured for compaction summaries. Returns null (so the
    /// active client is used) when no separate compaction model is configured, when it
    /// resolves to the active model, or when the reference is invalid.
    /// </summary>
    private IChatClient? CreateCompactionClient()
    {
        if (string.IsNullOrWhiteSpace(_config.CompactionModel))
            return null;

        var resolved = _config.ResolveModelWithProvider(_config.CompactionModel);
        if (resolved is null)
        {
            // Silently using the active model would hide a typo in CompactionModel.
            Log.Warning("model",
                $"CompactionModel '{_config.CompactionModel}' was not found; the active model is used for summaries");
            return null;
        }

        // Reusing the active client avoids a second connection for the same endpoint.
        if (ReferenceEquals(resolved.Value.Model, Model) &&
            ReferenceEquals(resolved.Value.Provider, Provider))
        {
            return null;
        }

        LogClientTarget("Compaction client", resolved.Value.Provider, resolved.Value.Model);
        return BuildClient(resolved.Value.Provider, resolved.Value.Model, observeToolProgress: false);
    }

    /// <summary>
    /// Switches to a different model, disposing the old chat client.
    /// Returns false (with <paramref name="error"/>) when the reference is unknown.
    /// </summary>
    public bool TrySelectModel(string modelRef, out string? error)
    {
        var resolved = _config.ResolveModelWithProvider(modelRef);
        if (resolved is null)
        {
            error = $"Model '{modelRef}' not found. Run /model to list available models.";
            Log.Warning("model", $"Model switch to '{modelRef}' failed: not configured");
            return false;
        }

        var previousClient = ChatClient;
        var previousCompactionClient = _compactionClient;

        Log.Info("model", $"Switching model: {ModelRef} -> {resolved.Value.Model.Id}");

        Model = resolved.Value.Model;
        Provider = resolved.Value.Provider;
        ChatClient = BuildClient(Provider, Model);
        _compactionClient = CreateCompactionClient();

        // The previous clients hold an HttpClient; release them now that we switched.
        (previousCompactionClient as IDisposable)?.Dispose();
        (previousClient as IDisposable)?.Dispose();

        LogClientTarget("Model switched to", Provider, Model);

        error = null;
        return true;
    }

    /// <summary>Disposes the current chat client.</summary>
    public void DisposeClient()
    {
        (_compactionClient as IDisposable)?.Dispose();
        _compactionClient = null;
        (ChatClient as IDisposable)?.Dispose();
    }
}
