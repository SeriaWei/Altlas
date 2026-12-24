using System.Text.Json;
using Altlas.LlmSimulator.Simulation;

namespace Altlas.LlmSimulator.Protocol;

/// <summary>OpenAI Responses wire format (<c>POST /v1/responses</c>), with its typed item events.</summary>
public sealed class ResponsesProtocol : IWireProtocol
{
    public string Name => "responses";

    public string NewResponseId() => Ids.New("resp_");

    public SimRequest Parse(JsonElement root)
    {
        var messages = new List<SimMessage>();

        var instructions = WireJson.OptionalString(root, "instructions");
        if (instructions is not null)
            messages.Add(new SimMessage(SimRole.System, instructions));

        var input = WireJson.Get(root, "input");
        switch (input.ValueKind)
        {
            case JsonValueKind.String:
                messages.Add(new SimMessage(SimRole.User, input.GetString() ?? ""));
                break;
            case JsonValueKind.Array:
                foreach (var item in input.EnumerateArray())
                {
                    var message = ParseItem(item);
                    if (message is not null)
                        messages.Add(message);
                }
                break;
            default:
                throw new BadRequestException("'input' is required and must be a string or an array.");
        }

        var tools = new List<SimTool>();
        var declared = WireJson.Get(root, "tools");
        if (declared.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in declared.EnumerateArray())
            {
                var name = WireJson.OptionalString(tool, "name");
                if (WireJson.OptionalString(tool, "type") == "function" && name is not null)
                    tools.Add(new SimTool(name, WireJson.Get(tool, "parameters")));
            }
        }

        return new SimRequest(
            Model: WireJson.OptionalString(root, "model") ?? "unknown",
            Stream: WireJson.OptionalBool(root, "stream"),
            IncludeUsage: true,
            MaxOutputTokens: WireJson.OptionalInt(root, "max_output_tokens"),
            Messages: messages,
            Tools: tools);
    }

    public IEnumerable<SseEvent> StreamEvents(RenderedReply reply, WireOptions options)
    {
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sequence = 0;
        var outputIndex = 0;
        var output = new List<object>();

        SseEvent Emit(string type, Dictionary<string, object?> fields, bool paced = false)
        {
            var payload = new Dictionary<string, object?> { ["type"] = type, ["sequence_number"] = sequence++ };
            foreach (var (key, value) in fields)
                payload[key] = value;
            return new SseEvent(type, WireJson.Serialize(payload), paced);
        }

        yield return Emit("response.created", Fields(("response", ResponseObject(reply, "in_progress", [], null, created))));
        yield return Emit("response.in_progress", Fields(("response", ResponseObject(reply, "in_progress", [], null, created))));

        if (reply.Reasoning.Count > 0)
        {
            var itemId = Ids.New("rs_");
            yield return Emit("response.output_item.added", Fields(
                ("output_index", outputIndex),
                ("item", ReasoningItem(itemId, "", "in_progress"))));
            yield return Emit("response.reasoning_summary_part.added", Fields(
                ("item_id", itemId), ("output_index", outputIndex), ("summary_index", 0), ("part", SummaryPart(""))));

            foreach (var piece in reply.Reasoning)
            {
                yield return Emit("response.reasoning_summary_text.delta", Fields(
                    ("item_id", itemId), ("output_index", outputIndex), ("summary_index", 0), ("delta", piece.Text)), paced: true);
            }

            yield return Emit("response.reasoning_summary_text.done", Fields(
                ("item_id", itemId), ("output_index", outputIndex), ("summary_index", 0), ("text", reply.ReasoningText)));
            yield return Emit("response.reasoning_summary_part.done", Fields(
                ("item_id", itemId), ("output_index", outputIndex), ("summary_index", 0), ("part", SummaryPart(reply.ReasoningText))));

            var done = ReasoningItem(itemId, reply.ReasoningText, "completed");
            output.Add(done);
            yield return Emit("response.output_item.done", Fields(("output_index", outputIndex), ("item", done)));
            outputIndex++;
        }

        if (HasMessage(reply))
        {
            var itemId = Ids.New("msg_");
            var refusal = reply.RefusalText.Length > 0;
            yield return Emit("response.output_item.added", Fields(
                ("output_index", outputIndex),
                ("item", new { type = "message", id = itemId, status = "in_progress", role = "assistant", content = Array.Empty<object>() })));
            yield return Emit("response.content_part.added", Fields(
                ("item_id", itemId), ("output_index", outputIndex), ("content_index", 0), ("part", ContentPart("", refusal))));

            if (refusal)
            {
                foreach (var piece in reply.Refusal)
                {
                    yield return Emit("response.refusal.delta", Fields(
                        ("item_id", itemId), ("output_index", outputIndex), ("content_index", 0), ("delta", piece.Text)), paced: true);
                }
                yield return Emit("response.refusal.done", Fields(
                    ("item_id", itemId), ("output_index", outputIndex), ("content_index", 0), ("refusal", reply.RefusalText)));
            }
            else
            {
                foreach (var piece in reply.Text)
                {
                    yield return Emit("response.output_text.delta", Fields(
                        ("item_id", itemId), ("output_index", outputIndex), ("content_index", 0), ("delta", piece.Text)), paced: true);
                }
                yield return Emit("response.output_text.done", Fields(
                    ("item_id", itemId), ("output_index", outputIndex), ("content_index", 0), ("text", reply.AnswerText)));
            }

            yield return Emit("response.content_part.done", Fields(
                ("item_id", itemId), ("output_index", outputIndex), ("content_index", 0),
                ("part", ContentPart(refusal ? reply.RefusalText : reply.AnswerText, refusal))));

            var done = MessageItem(itemId, "completed", reply);
            output.Add(done);
            yield return Emit("response.output_item.done", Fields(("output_index", outputIndex), ("item", done)));
            outputIndex++;
        }

        foreach (var call in reply.ToolCalls)
        {
            var itemId = Ids.New("fc_");
            yield return Emit("response.output_item.added", Fields(
                ("output_index", outputIndex), ("item", FunctionItem(itemId, call, "in_progress", ""))));

            foreach (var piece in call.ArgumentPieces)
            {
                yield return Emit("response.function_call_arguments.delta", Fields(
                    ("item_id", itemId), ("output_index", outputIndex), ("delta", piece.Text)), paced: true);
            }

            yield return Emit("response.function_call_arguments.done", Fields(
                ("item_id", itemId), ("output_index", outputIndex), ("name", call.Name), ("arguments", call.Arguments)));

            var done = FunctionItem(itemId, call, "completed", call.Arguments);
            output.Add(done);
            yield return Emit("response.output_item.done", Fields(("output_index", outputIndex), ("item", done)));
            outputIndex++;
        }

        var status = Status(reply);
        var eventName = status == "completed" ? "response.completed" : "response.incomplete";
        yield return Emit(eventName, Fields(("response", ResponseObject(reply, status, output, reply.Usage, created))));
    }

    public SseEvent StreamError(StreamFault fault) => new("error", WireJson.Serialize(new
    {
        type = "error",
        code = "simulated_stream_error",
        message = fault.Message,
        param = (string?)null,
    }));

    public object Complete(RenderedReply reply, WireOptions options)
    {
        var output = new List<object>();
        if (reply.Reasoning.Count > 0)
            output.Add(ReasoningItem(Ids.New("rs_"), reply.ReasoningText, "completed"));
        if (HasMessage(reply))
            output.Add(MessageItem(Ids.New("msg_"), "completed", reply));
        output.AddRange(reply.ToolCalls.Select(call => FunctionItem(Ids.New("fc_"), call, "completed", call.Arguments)));

        return ResponseObject(reply, Status(reply), output, reply.Usage, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    /// <summary>An assistant message item exists unless the reply is pure tool calls.</summary>
    private static bool HasMessage(RenderedReply reply) =>
        reply.Text.Count > 0 || reply.Refusal.Count > 0 || reply.ToolCalls.Count == 0;

    private static string Status(RenderedReply reply) => reply.FinishReason == "length" ? "incomplete" : "completed";

    private static SimMessage? ParseItem(JsonElement item)
    {
        switch (WireJson.OptionalString(item, "type"))
        {
            case "function_call":
                return new SimMessage(SimRole.Assistant,
                    $"{WireJson.OptionalString(item, "name")}({WireJson.OptionalString(item, "arguments")})");
            case "function_call_output":
                return new SimMessage(SimRole.Tool, WireJson.ContentText(item, "output"));
            case "reasoning":
                return null;
            default:
                return new SimMessage(
                    WireJson.ParseRole(WireJson.OptionalString(item, "role") ?? "user"),
                    WireJson.ContentText(item, "content"));
        }
    }

    private static Dictionary<string, object?> Fields(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value);

    private static object ResponseObject(RenderedReply reply, string status, IReadOnlyList<object> output, SimUsage? usage, long created) => new
    {
        id = reply.Id,
        @object = "response",
        created_at = created,
        status,
        model = reply.Model,
        output,
        usage = usage is null ? null : Usage(usage),
        incomplete_details = status == "incomplete" ? new { reason = "max_output_tokens" } : null,
    };

    private static object ReasoningItem(string id, string text, string status) => new
    {
        type = "reasoning",
        id,
        status,
        summary = text.Length == 0 ? Array.Empty<object>() : new[] { SummaryPart(text) },
    };

    private static object SummaryPart(string text) => new { type = "summary_text", text };

    private static object ContentPart(string text, bool refusal) => refusal
        ? new { type = "refusal", refusal = text }
        : new { type = "output_text", text, annotations = Array.Empty<object>() };

    private static object MessageItem(string id, string status, RenderedReply reply) => new
    {
        type = "message",
        id,
        status,
        role = "assistant",
        content = new[] { ContentPart(reply.RefusalText.Length > 0 ? reply.RefusalText : reply.AnswerText, reply.RefusalText.Length > 0) },
    };

    private static object FunctionItem(string id, RenderedToolCall call, string status, string arguments) => new
    {
        type = "function_call",
        id,
        call_id = call.CallId,
        name = call.Name,
        arguments,
        status,
    };

    private static object Usage(SimUsage usage) => new
    {
        input_tokens = usage.InputTokens,
        output_tokens = usage.OutputTokens,
        total_tokens = usage.InputTokens + usage.OutputTokens,
        input_tokens_details = new { cached_tokens = 0 },
        output_tokens_details = new { reasoning_tokens = usage.ReasoningTokens },
    };
}
