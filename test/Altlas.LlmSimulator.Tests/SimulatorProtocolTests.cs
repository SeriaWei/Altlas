using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Altlas.LlmSimulator.Simulation;

namespace Altlas.LlmSimulator.Tests;

/// <summary>Checks what a raw HTTP client sees on the wire, for both Chat Completions and Responses.</summary>
public sealed class SimulatorProtocolTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions BodyOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly object WeatherParameters = new
    {
        type = "object",
        properties = new { city = new { type = "string" }, days = new { type = "integer" } },
    };

    private SimulatorServer _server = null!;

    public async Task InitializeAsync() => _server = await SimulatorServer.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task Chat_stream_sends_token_sized_chunks_then_usage_and_done()
    {
        using var response = await SendAsync("chat", "[sim:text] hi", stream: true, includeUsage: true);
        response.EnsureSuccessStatusCode();

        var events = await ReadEventsAsync(response);
        Assert.Equal("[DONE]", events[^1].Data);

        var chunks = events[..^1].Select(e => JsonDocument.Parse(e.Data).RootElement).ToList();
        var pieces = chunks.Select(c => ChatDelta(c, "content")).Where(s => !string.IsNullOrEmpty(s)).ToList();
        Assert.True(pieces.Count > 10, $"expected token-sized chunks, got {pieces.Count}");
        Assert.Equal(SimulatorCases.TextSample, string.Concat(pieces));

        var usage = chunks[^1].GetProperty("usage");
        Assert.True(usage.GetProperty("completion_tokens").GetInt32() > 10);
        Assert.Equal(
            usage.GetProperty("prompt_tokens").GetInt32() + usage.GetProperty("completion_tokens").GetInt32(),
            usage.GetProperty("total_tokens").GetInt32());
    }

    [Theory]
    [InlineData("text", "chat")]
    [InlineData("markdown", "chat")]
    [InlineData("unicode", "chat")]
    [InlineData("text", "responses")]
    [InlineData("markdown", "responses")]
    [InlineData("unicode", "responses")]
    public async Task Streamed_pieces_reassemble_to_the_exact_planned_text(string caseName, string protocol)
    {
        var expected = caseName switch
        {
            "text" => SimulatorCases.TextSample,
            "markdown" => SimulatorCases.MarkdownSample,
            _ => SimulatorCases.UnicodeSample,
        };

        using var response = await SendAsync(protocol, $"[sim:{caseName}] go", stream: true);
        response.EnsureSuccessStatusCode();
        var events = await ReadEventsAsync(response);

        var streamed = protocol == "chat"
            ? string.Concat(events.Where(e => e.Data != "[DONE]").Select(e => ChatDelta(JsonDocument.Parse(e.Data).RootElement, "content")))
            : DeltasOf(events, "response.output_text.delta");
        Assert.Equal(expected, streamed);
    }

    [Fact]
    public async Task Responses_stream_emits_reasoning_before_the_answer_and_completes()
    {
        using var response = await SendAsync("responses", "[sim:reasoning] why?", stream: true);
        response.EnsureSuccessStatusCode();
        var events = await ReadEventsAsync(response);
        var names = events.Select(e => e.Event).ToList();

        var firstReasoning = names.IndexOf("response.reasoning_summary_text.delta");
        var firstAnswer = names.IndexOf("response.output_text.delta");
        Assert.True(firstReasoning >= 0 && firstReasoning < firstAnswer, "reasoning must stream before the answer");
        Assert.Equal("response.completed", names[^1]);
        Assert.Equal(SimulatorCases.ReasoningSample, DeltasOf(events, "response.reasoning_summary_text.delta"));
        Assert.Equal(SimulatorCases.ReasoningAnswer, DeltasOf(events, "response.output_text.delta"));
    }

    [Fact]
    public async Task Reasoning_is_written_to_the_chat_field_named_by_the_directive()
    {
        using var response = await SendAsync("chat", "[sim:reasoning field=thinking] q", stream: false);
        response.EnsureSuccessStatusCode();
        var message = (await ReadJsonAsync(response)).GetProperty("choices")[0].GetProperty("message");

        Assert.Equal(SimulatorCases.ReasoningSample, message.GetProperty("thinking").GetString());
        Assert.False(message.TryGetProperty("reasoning_content", out _));
    }

    [Fact]
    public async Task Parallel_tool_calls_stream_as_indexed_calls_with_their_own_arguments()
    {
        using var response = await SendAsync("chat", "[sim:parallel-tools] weather", stream: true, withTools: true);
        response.EnsureSuccessStatusCode();

        var calls = new Dictionary<int, (string? Name, StringBuilder Args)>();
        foreach (var e in (await ReadEventsAsync(response)).Where(e => e.Data != "[DONE]"))
        {
            var delta = JsonDocument.Parse(e.Data).RootElement.GetProperty("choices")[0].GetProperty("delta");
            if (!delta.TryGetProperty("tool_calls", out var toolCalls))
                continue;

            foreach (var call in toolCalls.EnumerateArray())
            {
                var index = call.GetProperty("index").GetInt32();
                var function = call.GetProperty("function");
                var entry = calls.TryGetValue(index, out var existing) ? existing : (Name: null, Args: new StringBuilder());
                if (function.TryGetProperty("name", out var name))
                    entry.Name = name.GetString();
                if (function.TryGetProperty("arguments", out var args))
                    entry.Args.Append(args.GetString());
                calls[index] = entry;
            }
        }

        Assert.Equal(2, calls.Count);
        Assert.All(calls.Values, call => Assert.Equal("get_weather", call.Name));
        var cities = calls.OrderBy(c => c.Key)
            .Select(c => JsonDocument.Parse(c.Value.Args.ToString()).RootElement.GetProperty("city").GetString())
            .ToList();
        Assert.Equal(new[] { "sample-city-0", "sample-city-1" }, cities);
    }

    [Fact]
    public async Task Bad_args_case_returns_arguments_that_are_not_valid_json()
    {
        using var response = await SendAsync("chat", "[sim:bad-args] weather", stream: false, withTools: true);
        response.EnsureSuccessStatusCode();
        var arguments = (await ReadJsonAsync(response)).GetProperty("choices")[0]
            .GetProperty("message").GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString()!;

        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(arguments));
    }

    [Theory]
    [InlineData("chat", 10)]
    [InlineData("responses", 10)]
    [InlineData("chat", null)]
    public async Task Length_case_stops_at_the_output_limit(string protocol, int? limit)
    {
        using var response = await SendAsync(protocol, "[sim:length] go", stream: false, limit: limit);
        response.EnsureSuccessStatusCode();
        var root = await ReadJsonAsync(response);

        var outputTokens = protocol == "chat"
            ? root.GetProperty("usage").GetProperty("completion_tokens").GetInt32()
            : root.GetProperty("usage").GetProperty("output_tokens").GetInt32();
        Assert.InRange(outputTokens, 1, limit ?? 64);

        if (protocol == "chat")
            Assert.Equal("length", root.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        else
            Assert.Equal("incomplete", root.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Stream_cut_drops_the_connection_before_done()
    {
        using var response = await SendAsync("chat", "[sim:stream-cut] go", stream: true);
        response.EnsureSuccessStatusCode();

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var lines = new List<string>();
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            while (await reader.ReadLineAsync() is { } line)
                lines.Add(line);
        });

        Assert.DoesNotContain("data: [DONE]", lines);
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("responses")]
    public async Task Stream_error_case_ends_with_an_error_event_and_no_done(string protocol)
    {
        using var response = await SendAsync(protocol, "[sim:stream-error] go", stream: true);
        response.EnsureSuccessStatusCode();
        var events = await ReadEventsAsync(response);

        Assert.Equal(protocol == "responses" ? "error" : null, events[^1].Event);
        Assert.Contains("Simulated mid-stream failure.", events[^1].Data);
        Assert.DoesNotContain(events, e => e.Data == "[DONE]");
    }

    [Fact]
    public async Task Rate_limit_fault_returns_429_with_retry_after()
    {
        using var response = await SendAsync("chat", "[sim:fault-429] x", stream: false);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("1", response.Headers.GetValues("Retry-After").Single());
        Assert.Contains("rate_limit_exceeded", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unknown_case_is_rejected_with_400_listing_the_available_cases()
    {
        using var response = await SendAsync("responses", "[sim:nope] x", stream: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Unknown simulator case 'nope'", body);
        Assert.Contains("tool-call", body);
    }

    [Fact]
    public async Task Every_request_is_printed_in_full_with_headers_and_body()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _server.BaseUrl + "/v1/chat/completions")
        {
            Content = new StringContent(Json(ChatBody("[sim:text] 中文 hello")), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Probe", "42");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-visible");

        using var response = await _server.Http.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var console = _server.Output.ToString();
        Assert.Contains("POST /v1/chat/completions", console);
        Assert.Contains("X-Probe: 42", console);
        Assert.Contains("Authorization: Bearer sk-visible", console);
        Assert.Contains("\"content\": \"[sim:text] 中文 hello\"", console);
        Assert.Contains("case=text (directive)", console);
    }

    private async Task<HttpResponseMessage> SendAsync(
        string protocol,
        string prompt,
        bool stream,
        bool includeUsage = false,
        bool withTools = false,
        int? limit = null)
    {
        var (path, body) = protocol == "chat"
            ? ("/v1/chat/completions", ChatBody(prompt, stream, includeUsage, limit, withTools))
            : ("/v1/responses", ResponsesBody(prompt, stream, withTools, limit));
        using var request = new HttpRequestMessage(HttpMethod.Post, _server.BaseUrl + path)
        {
            Content = new StringContent(Json(body), Encoding.UTF8, "application/json"),
        };
        // Return once headers arrive so stream tests read the body (and any dropped connection) themselves.
        return await _server.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static object ChatBody(string prompt, bool stream = false, bool includeUsage = false, int? limit = null, bool withTools = false) => new
    {
        model = "sim-model",
        stream,
        stream_options = includeUsage ? new { include_usage = true } : null,
        max_completion_tokens = limit,
        messages = new[] { new { role = "user", content = prompt } },
        tools = withTools ? new[] { new { type = "function", function = new { name = "get_weather", parameters = WeatherParameters } } } : null,
    };

    private static object ResponsesBody(string prompt, bool stream = false, bool withTools = false, int? limit = null) => new
    {
        model = "sim-model",
        stream,
        input = prompt,
        max_output_tokens = limit,
        tools = withTools ? new[] { new { type = "function", name = "get_weather", parameters = WeatherParameters } } : null,
    };

    private static string Json(object body) => JsonSerializer.Serialize(body, BodyOptions);

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static string? ChatDelta(JsonElement chunk, string field)
    {
        var choices = chunk.GetProperty("choices");
        return choices.GetArrayLength() > 0 && choices[0].GetProperty("delta").TryGetProperty(field, out var value)
            ? value.GetString()
            : null;
    }

    private static string DeltasOf(IEnumerable<Sse> events, string eventName) => string.Concat(
        events.Where(e => e.Event == eventName)
            .Select(e => JsonDocument.Parse(e.Data).RootElement.GetProperty("delta").GetString()));

    private static async Task<List<Sse>> ReadEventsAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        var events = new List<Sse>();
        string? name = null;
        foreach (var line in text.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal))
                name = line[7..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                events.Add(new Sse(name, line[6..]));
                name = null;
            }
        }
        return events;
    }

    private sealed record Sse(string? Event, string Data);
}
