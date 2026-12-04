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
    /// Creates an IChatClient from a provider and model configuration.
    /// </summary>
    public static IChatClient CreateChatClient(ProviderConfig provider, ModelEntry model)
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

        if (options != null)
        {
            openAIClient = new OpenAIClient(new ApiKeyCredential(provider.ApiKey), options);
        }
        else
        {
            openAIClient = new OpenAIClient(new ApiKeyCredential(provider.ApiKey));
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
            return new HeaderInjectingChatClient(msChatClient, headers);
        }

        return msChatClient;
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
