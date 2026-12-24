using System.Text.Json;
using Altlas.LlmSimulator.Simulation;

namespace Altlas.LlmSimulator.Protocol;

/// <summary>OpenAI Chat Completions wire format (<c>POST /v1/chat/completions</c>).</summary>
public sealed class ChatCompletionsProtocol : IWireProtocol
{
    public string Name => "chat.completions";

    public string NewResponseId() => Ids.New("chatcmpl-");

    public SimRequest Parse(JsonElement root)
    {
        var items = WireJson.Get(root, "messages");
        if (items.ValueKind != JsonValueKind.Array)
            throw new BadRequestException("'messages' is required and must be an array.");

        var messages = new List<SimMessage>();
        foreach (var item in items.EnumerateArray())
        {
            var text = WireJson.ContentText(item, "content");
            var calls = WireJson.Get(item, "tool_calls");
            if (calls.ValueKind == JsonValueKind.Array)
            {
                var rendered = calls.EnumerateArray().Select(call =>
                {
                    var function = WireJson.Get(call, "function");
                    return $"{WireJson.OptionalString(function, "name")}({WireJson.OptionalString(function, "arguments")})";
                });
                text = string.Join("\n", new[] { text }.Concat(rendered).Where(s => s.Length > 0));
            }
            messages.Add(new SimMessage(WireJson.ParseRole(WireJson.OptionalString(item, "role")), text));
        }

        var tools = new List<SimTool>();
        var declared = WireJson.Get(root, "tools");
        if (declared.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in declared.EnumerateArray())
            {
                var function = WireJson.Get(tool, "function");
                var name = WireJson.OptionalString(function, "name");
                if (name is not null)
                    tools.Add(new SimTool(name, WireJson.Get(function, "parameters")));
            }
        }

        return new SimRequest(
            Model: WireJson.OptionalString(root, "model") ?? "unknown",
            Stream: WireJson.OptionalBool(root, "stream"),
            IncludeUsage: WireJson.OptionalBool(WireJson.Get(root, "stream_options"), "include_usage"),
            MaxOutputTokens: WireJson.OptionalInt(root, "max_completion_tokens") ?? WireJson.OptionalInt(root, "max_tokens"),
            Messages: messages,
            Tools: tools);
    }

    public IEnumerable<SseEvent> StreamEvents(RenderedReply reply, WireOptions options)
    {
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        SseEvent Chunk(Dictionary<string, object?> delta, string? finish, bool paced = false) => new(
            null,
            WireJson.Serialize(new
            {
                id = reply.Id,
                @object = "chat.completion.chunk",
                created,
                model = reply.Model,
                choices = new[] { new { index = 0, delta, finish_reason = finish } },
            }),
            paced);

        yield return Chunk(new() { ["role"] = "assistant", ["content"] = "" }, null);

        foreach (var piece in reply.Reasoning)
            yield return Chunk(new() { [options.ReasoningField] = piece.Text }, null, paced: true);

        foreach (var piece in reply.Text)
            yield return Chunk(new() { ["content"] = piece.Text }, null, paced: true);

        foreach (var piece in reply.Refusal)
            yield return Chunk(new() { ["refusal"] = piece.Text }, null, paced: true);

        for (var i = 0; i < reply.ToolCalls.Count; i++)
        {
            var call = reply.ToolCalls[i];
            yield return Chunk(new()
            {
                ["tool_calls"] = new[] { new { index = i, id = call.CallId, type = "function", function = new { name = call.Name, arguments = "" } } },
            }, null);

            foreach (var piece in call.ArgumentPieces)
                yield return Chunk(new()
                {
                    ["tool_calls"] = new[] { new { index = i, function = new { arguments = piece.Text } } },
                }, null, paced: true);
        }

        yield return Chunk(new(), reply.FinishReason);

        if (options.IncludeUsage)
        {
            yield return new SseEvent(null, WireJson.Serialize(new
            {
                id = reply.Id,
                @object = "chat.completion.chunk",
                created,
                model = reply.Model,
                choices = Array.Empty<object>(),
                usage = Usage(reply.Usage),
            }));
        }

        yield return new SseEvent(null, "[DONE]");
    }

    public SseEvent StreamError(StreamFault fault) => new(null, WireJson.Serialize(new
    {
        error = new { message = fault.Message, type = "server_error", code = "simulated_stream_error", param = (string?)null },
    }));

    public object Complete(RenderedReply reply, WireOptions options)
    {
        var message = new Dictionary<string, object?>
        {
            ["role"] = "assistant",
            ["content"] = reply.AnswerText.Length > 0 ? reply.AnswerText : reply.ToolCalls.Count > 0 ? null : "",
        };
        if (reply.ReasoningText.Length > 0)
            message[options.ReasoningField] = reply.ReasoningText;
        if (reply.RefusalText.Length > 0)
            message["refusal"] = reply.RefusalText;
        if (reply.ToolCalls.Count > 0)
        {
            message["tool_calls"] = reply.ToolCalls.Select(call => new
            {
                id = call.CallId,
                type = "function",
                function = new { name = call.Name, arguments = call.Arguments },
            }).ToArray();
        }

        return new
        {
            id = reply.Id,
            @object = "chat.completion",
            created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            model = reply.Model,
            choices = new[] { new { index = 0, message, finish_reason = reply.FinishReason } },
            usage = Usage(reply.Usage),
        };
    }

    private static object Usage(SimUsage usage) => new
    {
        prompt_tokens = usage.InputTokens,
        completion_tokens = usage.OutputTokens,
        total_tokens = usage.InputTokens + usage.OutputTokens,
        completion_tokens_details = new { reasoning_tokens = usage.ReasoningTokens },
        prompt_tokens_details = new { cached_tokens = 0 },
    };
}
