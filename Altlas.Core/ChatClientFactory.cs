using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;
using Altlas.Core.Configuration;

namespace Altlas.Core;

/// <summary>
/// Builds an IChatClient from provider + model configuration.
/// Supports both Chat Completions and Responses APIs, with custom headers.
/// </summary>
public static class ChatClientFactory
{
    /// <summary>
    /// Placeholder credential sent to local OpenAI-compatible servers that ignore auth.
    /// </summary>
    public const string DummyApiKey = "not-needed";

    /// <summary>
    /// Creates an IChatClient from a provider and model configuration.
    /// </summary>
    /// <param name="provider">Connection settings (endpoint, key, headers).</param>
    /// <param name="model">Model to talk to.</param>
    /// <param name="maxRetries">
    /// Retries after the initial attempt when the provider answers HTTP 429.
    /// </param>
    /// <param name="baseDelay">Initial backoff delay; doubles on each subsequent retry.</param>
    /// <param name="onRetry">
    /// Invoked before each retry so the UI can show the wait instead of going silent.
    /// </param>
    public static IChatClient CreateChatClient(
        ProviderConfig provider,
        ModelEntry model,
        int maxRetries = RetryingChatClient.DefaultMaxRetries,
        TimeSpan? baseDelay = null,
        Action<RateLimitRetryInfo>? onRetry = null)
    {
        OpenAIClientOptions? options = null;

        if (!string.IsNullOrWhiteSpace(provider.BaseUrl))
        {
            options = new OpenAIClientOptions
            {
                Endpoint = new Uri(provider.BaseUrl),
            };
        }

        OpenAIClient openAIClient;

        // The SDK rejects an empty credential, but local servers (Ollama, vLLM) accept
        // anything, so substitute a dummy key when none is configured.
        var credential = new ApiKeyCredential(
            string.IsNullOrWhiteSpace(provider.ApiKey) ? DummyApiKey : provider.ApiKey);

        if (options != null)
        {
            openAIClient = new OpenAIClient(credential, options);
        }
        else
        {
            openAIClient = new OpenAIClient(credential);
        }

        IChatClient msChatClient = provider.Api switch
        {
            "openai-responses" => CreateResponsesClient(openAIClient, model.Id),
            _ => OpenAIClientExtensions.AsIChatClient(
                openAIClient.GetChatClient(model.Id)),
        };

        // Merge provider-level headers with model-level overrides
        var headers = new Dictionary<string, string>(provider.Headers);
        if (model.Headers != null)
        {
            foreach (var h in model.Headers)
                headers[h.Key] = h.Value;
        }

        if (headers.Count > 0)
        {
            msChatClient = new HeaderInjectingChatClient(msChatClient, headers);
        }

        // Providers occasionally answer 429 (rate limited / quota exceeded); retry those
        // with a delay before surfacing the failure to the agent loop. The SDK also retries
        // a 429 a few times on its own, but with no real backoff — the wrapper is what
        // spaces the attempts out and tells the user about each wait via onRetry.
        var retrying = new RetryingChatClient(msChatClient, maxRetries, baseDelay);
        retrying.OnRetry = onRetry;
        return retrying;
    }

    /// <summary>
    /// Creates an IChatClient backed by the Responses API.
    /// Marked experimental in the OpenAI SDK; suppressed via pragma.
    /// </summary>
    private static IChatClient CreateResponsesClient(OpenAIClient client, string modelId)
    {
#pragma warning disable OPENAI001
        return OpenAIClientExtensions.AsIChatClient(
            client.GetResponsesClient(),
            modelId);
#pragma warning restore OPENAI001
    }
}

/// <summary>
/// Wraps an IChatClient and injects custom HTTP headers via AdditionalProperties.
/// </summary>
internal sealed class HeaderInjectingChatClient : DelegatingChatClient
{
    private readonly Dictionary<string, string> _headers;

    public HeaderInjectingChatClient(IChatClient innerClient, Dictionary<string, string> headers)
        : base(innerClient)
    {
        _headers = headers;
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new ChatOptions();
        foreach (var header in _headers)
        {
            options.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            options.AdditionalProperties[header.Key] = header.Value;
        }
        return base.GetResponseAsync(messages, options, ct);
    }
}
