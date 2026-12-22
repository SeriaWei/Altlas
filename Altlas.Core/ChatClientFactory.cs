using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;
using System.ClientModel.Primitives;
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
    /// <param name="onToolProgress">
    /// Invoked while a streaming tool call's arguments arrive, before the tool exists as a
    /// complete call. Null disables the transport-level observer entirely.
    /// </param>
    /// <param name="toolProgressSpecs">
    /// Resolves the observation policy a tool declared through <see cref="ITool.Progress"/>.
    /// A tool with no spec is not observed. Required for progress to fire.
    /// </param>
    public static IChatClient CreateChatClient(
        ProviderConfig provider,
        ModelEntry model,
        int maxRetries = RetryingChatClient.DefaultMaxRetries,
        TimeSpan? baseDelay = null,
        Action<RateLimitRetryInfo>? onRetry = null,
        Action<ToolProgressInfo>? onToolProgress = null,
        Func<string, ToolProgressSpec?>? toolProgressSpecs = null)
    {
        OpenAIClientOptions options = new();

        if (!string.IsNullOrWhiteSpace(provider.BaseUrl))
        {
            options.Endpoint = new Uri(provider.BaseUrl);
        }

        // Merge provider-level headers with model-level overrides.
        var headers = new Dictionary<string, string>(provider.Headers);
        if (model.Headers != null)
        {
            foreach (var h in model.Headers)
                headers[h.Key] = h.Value;
        }

        // Headers must be attached to the HTTP request itself. ChatOptions.AdditionalProperties
        // is not a header transport: values stored there never reach the wire, on the
        // streaming path or any other. A pipeline policy applies them to every attempt.
        if (headers.Count > 0)
        {
            options.AddPolicy(new CustomHeaderPolicy(headers), PipelinePosition.PerTry);
        }

        // Tool calls arrive at the chat-client layer only as one complete call, so the
        // live "N lines received" view has to be read from the raw SSE body. PerCall sees
        // exactly one final response, with retries already resolved. The observer never
        // alters the stream.
        if (onToolProgress is not null && toolProgressSpecs is not null)
        {
            options.AddPolicy(
                new ToolProgressPolicy(onToolProgress, toolProgressSpecs), PipelinePosition.PerCall);
        }

        OpenAIClient openAIClient;

        // The SDK rejects an empty credential, but local servers (Ollama, vLLM) accept
        // anything, so substitute a dummy key when none is configured.
        var credential = new ApiKeyCredential(
            string.IsNullOrWhiteSpace(provider.ApiKey) ? DummyApiKey : provider.ApiKey);

        openAIClient = new OpenAIClient(credential, options);

        IChatClient msChatClient = provider.Api switch
        {
            // Responses returns a server-side conversation id; history stays local, so drop it.
            "openai-responses" => new LocalHistoryChatClient(
                CreateResponsesClient(openAIClient, model.Id)),
            _ => OpenAIClientExtensions.AsIChatClient(
                openAIClient.GetChatClient(model.Id)),
        };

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
/// Adds configured headers to every HTTP request the client sends.
/// </summary>
/// <remarks>
/// Implemented as an HTTP pipeline policy rather than a chat-client wrapper: headers
/// belong on the request, and a policy is the only layer that sees the request for
/// both the streaming and non-streaming paths.
/// </remarks>
internal sealed class CustomHeaderPolicy : PipelinePolicy
{
    private readonly IReadOnlyDictionary<string, string> _headers;

    public CustomHeaderPolicy(IReadOnlyDictionary<string, string> headers)
    {
        _headers = headers;
    }

    public override void Process(
        PipelineMessage message,
        IReadOnlyList<PipelinePolicy> pipeline,
        int currentIndex)
    {
        Apply(message);
        ProcessNext(message, pipeline, currentIndex);
    }

    public override ValueTask ProcessAsync(
        PipelineMessage message,
        IReadOnlyList<PipelinePolicy> pipeline,
        int currentIndex)
    {
        Apply(message);
        return ProcessNextAsync(message, pipeline, currentIndex);
    }

    private void Apply(PipelineMessage message)
    {
        foreach (var (name, value) in _headers)
            message.Request.Headers.Set(name, value);
    }
}
