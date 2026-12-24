using System.Text;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.LlmSimulator.Simulation;
using Microsoft.Extensions.AI;

namespace Altlas.LlmSimulator.Tests;

/// <summary>
/// Drives the simulator through Altlas's own client pipeline (ChatClientFactory, the reasoning
/// reveal wrapper and rate-limit retries) for both API types the app supports.
/// </summary>
public sealed class SimulatorClientE2ETests : IAsyncLifetime
{
    private SimulatorServer _server = null!;

    public async Task InitializeAsync() => _server = await SimulatorServer.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Theory]
    [InlineData("openai-completions")]
    [InlineData("openai-responses")]
    public async Task Reasoning_and_answer_stream_through_the_altlas_client(string api)
    {
        var reasoning = new StringBuilder();
        var client = new ThinkingRevealChatClient(
            ChatClientFactory.CreateChatClient(Provider(api), Model, maxRetries: 0),
            chunk => reasoning.Append(chunk));

        var answer = new StringBuilder();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "[sim:reasoning] why?")]))
            answer.Append(update.Text);

        Assert.Equal(SimulatorCases.ReasoningSample, reasoning.ToString());
        Assert.Equal(SimulatorCases.ReasoningAnswer, answer.ToString());
    }

    [Theory]
    [InlineData("openai-completions")]
    [InlineData("openai-responses")]
    public async Task Tool_call_round_trip_through_the_altlas_client(string api)
    {
        var client = ChatClientFactory.CreateChatClient(Provider(api), Model, maxRetries: 0);
        Func<string, string> getWeather = city => "unused";
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create(getWeather, name: "get_weather", description: "Looks up the weather.")],
        };
        var messages = new List<ChatMessage> { new(ChatRole.User, "[sim:tool-call] weather in Shanghai?") };

        var first = await client.GetResponseAsync(messages, options);
        var call = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("get_weather", call.Name);
        Assert.Equal("sample-city-0", call.Arguments?["city"]?.ToString());

        messages.AddRange(first.Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId!, "sunny, 26C")]));
        var final = await client.GetResponseAsync(messages, options);

        Assert.Contains("The tool returned: sunny, 26C.", final.Text);
    }

    [Theory]
    [InlineData("openai-completions")]
    [InlineData("openai-responses")]
    public async Task Rate_limits_that_outlast_the_sdk_retries_are_retried_by_altlas(string api)
    {
        // The OpenAI SDK makes four attempts per call on its own, so failing four attempts
        // reaches RetryingChatClient, whose single retry is the fifth attempt and succeeds.
        var retries = new List<RetryInfo>();
        var client = ChatClientFactory.CreateChatClient(
            Provider(api),
            Model,
            maxRetries: 2,
            baseDelay: TimeSpan.FromMilliseconds(1),
            onRetry: retries.Add);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "[sim:flaky-429 fails=4] ping")]);

        Assert.Equal("Recovered on attempt 5.", response.Text);
        Assert.Single(retries);
    }

    private ProviderConfig Provider(string api) => new()
    {
        BaseUrl = _server.BaseUrl + "/v1",
        ApiKey = "sk-simulated",
        Api = api,
    };

    private static ModelEntry Model => new() { Id = "sim-model" };
}
