using Microsoft.Extensions.AI;
using Altlas.Core;
using Altlas.Core.Configuration;

namespace Altlas.Host;

/// <summary>
/// Manages the active model, its chat client, and model switching.
/// Owns the IChatClient lifecycle so old clients are disposed on switch.
/// </summary>
public sealed class ModelManager
{
    private readonly AppConfig _config;

    public ModelManager(AppConfig config)
    {
        _config = config;
    }

    /// <summary>The currently selected model.</summary>
    public ModelEntry Model { get; private set; } = null!;

    /// <summary>The provider hosting the current model.</summary>
    public ProviderConfig Provider { get; private set; } = null!;

    /// <summary>The chat client for the current model.</summary>
    public IChatClient ChatClient { get; private set; } = null!;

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
        ChatClient = ChatClientFactory.CreateChatClient(Provider, Model);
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
            return false;
        }

        var previousClient = ChatClient;

        Model = resolved.Value.Model;
        Provider = resolved.Value.Provider;
        ChatClient = ChatClientFactory.CreateChatClient(Provider, Model);

        // The previous client holds an HttpClient; release it now that we switched.
        (previousClient as IDisposable)?.Dispose();

        error = null;
        return true;
    }

    /// <summary>Disposes the current chat client.</summary>
    public void DisposeClient()
    {
        (ChatClient as IDisposable)?.Dispose();
    }
}
