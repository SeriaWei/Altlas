using System.Diagnostics.CodeAnalysis;
using Altlas.LlmSimulator.Protocol;

namespace Altlas.LlmSimulator.Simulation;

/// <summary>
/// The catalogue of simulated model behaviours. A case decides what the "model" answers; the
/// wire formats and token pacing are shared by every case.
/// </summary>
public static class SimulatorCases
{
    public const string TextSample = """
        你好！这是一段模拟的回答，用于验证流式输出是否正常。This is a simulated answer that streams one token at a time.

        第二段：真实的 LLM 通常会把较长的内容拆成多段，段落之间用空行分隔。
        """;

    public const string MarkdownSample = """
        # 模拟 Markdown 输出

        下面是几种常见结构：

        - **粗体** 与 *斜体*
        - `inline code`
        - [链接](https://example.com)

        | 名称 | 说明 | 数量 |
        |---|---|---:|
        | apple | 苹果 | 3 |
        | 香蕉 | banana | 12 |

        ```csharp
        var sum = numbers.Sum(n => n * 2);
        Console.WriteLine(sum);
        ```

        > 引用块：这是一段被引用的说明。
        """;

    public const string ReasoningSample =
        "The user asked a simple question. I should keep the answer short, check the facts I know, " +
        "and reply in the same language as the question.";

    public const string ReasoningAnswer = "这是经过推理后的回答。推理内容通过 reasoning 字段流式输出，最终答案与之分离。";

    /// <summary>Multi-byte text: CJK, emoji with ZWJ sequences, combining marks and right-to-left script.</summary>
    public const string UnicodeSample =
        "中文、日本語、한국어 🙂 \U0001F468\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466 café e\u0301 — עברית مرحبا ✅";

    public static readonly string LongSample = string.Join("\n\n", Enumerable.Range(1, 40).Select(i =>
        $"第 {i} 段：The simulator emits token {i} of a long sample, with enough words to keep the stream busy."));

    private const string NoTools = "No tools were declared, so I answered directly.";

    /// <summary>Every case, in the order the banner and <c>GET /sim/cases</c> list them.</summary>
    public static IReadOnlyList<Scenario> All { get; } =
    [
        new("text", "Plain answer streamed token by token (Chinese and English)", _ => Answer(TextSample)),
        new("markdown", "Headings, lists, a table and a fenced code block", _ => Answer(MarkdownSample)),
        new("reasoning", "Reasoning block, then the answer (field= renames the chat reasoning field)",
            _ => new ResponsePlan { Reasoning = ReasoningSample, Text = ReasoningAnswer }),
        new("unicode", "Multi-byte text: CJK, ZWJ emoji, combining marks, right-to-left script", _ => Answer(UnicodeSample)),
        new("long", "About 1,400 tokens of output for throughput checks (use delay= to slow it down)", _ => Answer(LongSample)),
        new("length", "Output cut at max_tokens / max_completion_tokens / max_output_tokens (default 64)",
            _ => new ResponsePlan { Text = LongSample, DefaultMaxOutputTokens = 64 }),
        new("refusal", "The model refuses instead of answering", _ => new ResponsePlan { Refusal = "I can't help with that request." }),
        new("empty", "Stop with no reasoning, text or tool call", _ => new ResponsePlan()),
        new("tool-call", "Calls the first declared tool, then answers from its result",
            ctx => ctx.Tools.Count == 0 ? Answer(NoTools)
                : ctx.HasToolResult ? FinalAnswer(ctx.LatestToolResult)
                : ToolCall(ctx.Tools[0], 0, preamble: "Let me look that up.")),
        new("parallel-tools", "Calls the first two declared tools in one turn (or one tool twice)",
            ctx => ctx.Tools.Count == 0 ? Answer(NoTools)
                : ctx.HasToolResult ? FinalAnswer(ctx.LatestToolResult)
                : new ResponsePlan
                {
                    ToolCalls = [PlannedCall(ctx.Tools[0], 0), PlannedCall(ctx.Tools[1 % ctx.Tools.Count], 1)],
                }),
        new("reasoning-tool", "Reasoning, then a tool call, then a summarised answer",
            ctx => ctx.Tools.Count == 0 ? Answer(NoTools)
                : ctx.HasToolResult
                    ? FinalAnswer(ctx.LatestToolResult) with { Reasoning = "The tool has answered, so I can summarise it." }
                    : ToolCall(ctx.Tools[0], 0, reasoning: "The user needs live data, so I should call the tool first.")),
        new("empty-after-tool", "Tool call, then an empty reply once the result is back (exercises empty-reply retries)",
            ctx => ctx.Tools.Count == 0 ? Answer(NoTools)
                : ctx.HasToolResult ? new ResponsePlan()
                : ToolCall(ctx.Tools[0], 0)),
        new("unknown-tool", "Calls a tool the request never declared",
            ctx => ctx.HasToolResult
                ? FinalAnswer(ctx.LatestToolResult)
                : new ResponsePlan { ToolCalls = [new PlannedToolCall("undeclared_tool", "{\"query\":\"x\"}")] }),
        new("bad-args", "Tool call whose arguments stop mid-object (invalid JSON)",
            ctx => ctx.Tools.Count == 0 ? Answer(NoTools)
                : ctx.HasToolResult ? FinalAnswer(ctx.LatestToolResult)
                : new ResponsePlan
                {
                    ToolCalls = [new PlannedToolCall(ctx.Tools[0].Name, "{\"city\": \"sample-city\", \"limit\": ")],
                }),
        new("fault-400", "HTTP 400 invalid_request_error",
            _ => Fault(400, "invalid_request_error", "invalid_value", "Simulated invalid request (fault-400).")),
        new("fault-401", "HTTP 401 invalid_api_key",
            _ => Fault(401, "authentication_error", "invalid_api_key", "Simulated bad API key (fault-401).")),
        new("fault-429", "HTTP 429 rate limit with Retry-After: 1",
            _ => Fault(429, "rate_limit_error", "rate_limit_exceeded", "Simulated rate limit (fault-429).", retryAfter: 1)),
        new("flaky-429", "HTTP 429 for the first fails= attempts of a conversation (default 1), then success",
            ctx => ctx.Attempt <= ctx.IntParameter("fails", 1)
                ? Fault(429, "rate_limit_error", "rate_limit_exceeded", "Simulated rate limit (flaky-429).", retryAfter: 0)
                : Answer($"Recovered on attempt {ctx.Attempt}.")),
        new("fault-500", "HTTP 500 server_error",
            _ => Fault(500, "server_error", "internal_error", "Simulated upstream failure (fault-500).")),
        new("stream-cut", "Text stream whose connection is dropped after 5 token pieces",
            _ => new ResponsePlan { Text = TextSample, StreamError = new StreamFault(5, Abort: true) }),
        new("stream-error", "Text stream that ends with an in-stream error event after 5 token pieces",
            _ => new ResponsePlan { Text = TextSample, StreamError = new StreamFault(5, Abort: false, "Simulated mid-stream failure.") }),
        new("slow-first-token", "Waits 3 seconds before the first token",
            _ => new ResponsePlan { Text = "Finally, the first token arrives.", InitialDelayMs = 3000 }),
    ];

    public static bool TryFind(string name, [NotNullWhen(true)] out Scenario? scenario)
    {
        scenario = All.FirstOrDefault(c => c.Name == name);
        return scenario is not null;
    }

    private static ResponsePlan Answer(string text) => new() { Text = text };

    private static ResponsePlan Fault(int status, string type, string code, string message, int? retryAfter = null) =>
        new() { HttpError = new HttpFault(status, type, code, message, retryAfter) };

    private static PlannedToolCall PlannedCall(SimTool tool, int variant) =>
        new(tool.Name, ToolArguments.Sample(tool.Parameters, variant));

    private static ResponsePlan ToolCall(SimTool tool, int variant, string reasoning = "", string preamble = "") => new()
    {
        Reasoning = reasoning,
        Text = preamble,
        ToolCalls = [PlannedCall(tool, variant)],
    };

    private static ResponsePlan FinalAnswer(string? toolResult) =>
        Answer($"The tool returned: {Snippet(toolResult)}. That is my final answer.");

    private static string Snippet(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "(nothing)";
        var single = text.ReplaceLineEndings(" ");
        return single.Length <= 60 ? single : single[..60] + "…";
    }
}
