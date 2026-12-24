using Altlas.LlmSimulator.Protocol;
using Microsoft.ML.Tokenizers;

namespace Altlas.LlmSimulator.Simulation;

/// <summary>A run of output text that decodes cleanly, together with the number of tokens it took.</summary>
public sealed record TokenPiece(string Text, int Tokens);

public sealed record RenderedToolCall(string CallId, string Name, IReadOnlyList<TokenPiece> ArgumentPieces)
{
    public string Arguments => string.Concat(ArgumentPieces.Select(p => p.Text));
}

public sealed record SimUsage(int InputTokens, int OutputTokens, int ReasoningTokens);

/// <summary>A plan after tokenization and output-limit enforcement, ready to be written in any wire format.</summary>
public sealed record RenderedReply(
    string Id,
    string Model,
    IReadOnlyList<TokenPiece> Reasoning,
    IReadOnlyList<TokenPiece> Text,
    IReadOnlyList<TokenPiece> Refusal,
    IReadOnlyList<RenderedToolCall> ToolCalls,
    string FinishReason,
    SimUsage Usage)
{
    public string ReasoningText => Join(Reasoning);

    public string AnswerText => Join(Text);

    public string RefusalText => Join(Refusal);

    private static string Join(IEnumerable<TokenPiece> pieces) => string.Concat(pieces.Select(p => p.Text));
}

/// <summary>
/// Turns a plan into tokens. Text is split with the o200k_base BPE vocabulary (the one GPT-4o
/// uses), so piece boundaries and usage numbers look like a real model's.
/// </summary>
public sealed class TokenSimulator
{
    private readonly Tokenizer _tokenizer = TiktokenTokenizer.CreateForEncoding("o200k_base");

    public RenderedReply Render(ResponsePlan plan, SimRequest request, string responseId)
    {
        var inputTokens = CountInput(request);
        var budget = new OutputBudget(request.MaxOutputTokens ?? plan.DefaultMaxOutputTokens ?? int.MaxValue);

        var reasoning = budget.Take(Pieces(plan.Reasoning));
        var text = budget.Take(Pieces(plan.Text));
        var refusal = budget.Take(Pieces(plan.Refusal));

        var calls = new List<RenderedToolCall>();
        foreach (var call in plan.ToolCalls)
        {
            if (budget.Exhausted)
                break;
            calls.Add(new RenderedToolCall(Ids.New("call_"), call.Name, budget.Take(Pieces(call.Arguments))));
        }

        var finish = budget.Exhausted ? "length" : calls.Count > 0 ? "tool_calls" : "stop";
        var usage = new SimUsage(inputTokens, budget.Used, reasoning.Sum(p => p.Tokens));
        return new RenderedReply(responseId, request.Model, reasoning, text, refusal, calls, finish, usage);
    }

    /// <summary>
    /// Approximates prompt tokens: the BPE count of all message and tool text, plus a few tokens of
    /// per-message framing, as chat formats add.
    /// </summary>
    private int CountInput(SimRequest request)
    {
        var prompt = string.Join("\n", request.Messages.Select(m => m.Text))
                     + string.Concat(request.Tools.Select(t => $"\n{t.Name} {t.ParametersJson}"));
        return _tokenizer.EncodeToIds(prompt).Count + 4 * request.Messages.Count + 3;
    }

    private List<TokenPiece> Pieces(string text)
    {
        var pieces = new List<TokenPiece>();
        if (text.Length == 0)
            return pieces;

        var pending = new List<int>();
        foreach (var id in _tokenizer.EncodeToIds(text))
        {
            pending.Add(id);
            var decoded = _tokenizer.Decode(pending) ?? "";
            // A character can span several byte-level tokens; hold them back until they decode cleanly.
            if (decoded.Contains('\uFFFD'))
                continue;
            pieces.Add(new TokenPiece(decoded, pending.Count));
            pending.Clear();
        }
        if (pending.Count > 0)
            pieces.Add(new TokenPiece(_tokenizer.Decode(pending) ?? "", pending.Count));
        return pieces;
    }

    /// <summary>Hands out tokens until the output limit is reached; once a piece does not fit, nothing after it is sent.</summary>
    private sealed class OutputBudget(int limit)
    {
        public int Used { get; private set; }

        public bool Exhausted { get; private set; }

        public List<TokenPiece> Take(IEnumerable<TokenPiece> pieces)
        {
            var taken = new List<TokenPiece>();
            foreach (var piece in pieces)
            {
                if (Exhausted)
                    break;
                if (Used + piece.Tokens > limit)
                {
                    Exhausted = true;
                    break;
                }
                Used += piece.Tokens;
                taken.Add(piece);
            }
            return taken;
        }
    }
}
