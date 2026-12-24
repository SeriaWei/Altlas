using System.Text.RegularExpressions;
using Altlas.LlmSimulator.Protocol;

namespace Altlas.LlmSimulator.Simulation;

/// <summary>
/// The case a request asks for. A directive such as <c>[sim:tool-call]</c> or
/// <c>[sim:reasoning field=thinking delay=40]</c> in the latest user message selects it;
/// without one the request gets the <c>text</c> case.
/// </summary>
public sealed record Directive(string CaseName, IReadOnlyDictionary<string, string> Parameters, bool Explicit)
{
    public const string DefaultCase = "text";

    private static readonly Regex DirectivePattern = new(
        @"\[sim:([a-z0-9][a-z0-9-]*)((?:\s+[a-z_]+=[^\s\]]+)*)\s*\]", RegexOptions.IgnoreCase);

    private static readonly Regex ParameterPattern = new(@"([a-z_]+)=([^\s\]]+)", RegexOptions.IgnoreCase);

    public static Directive From(IReadOnlyList<SimMessage> messages)
    {
        var latestUser = messages.LastOrDefault(m => m.Role == SimRole.User);
        var match = latestUser is null ? null : DirectivePattern.Match(latestUser.Text);
        if (match is null || !match.Success)
            return new Directive(DefaultCase, new Dictionary<string, string>(), Explicit: false);

        var parameters = ParameterPattern.Matches(match.Groups[2].Value)
            .ToDictionary(m => m.Groups[1].Value.ToLowerInvariant(), m => m.Groups[2].Value, StringComparer.OrdinalIgnoreCase);
        return new Directive(match.Groups[1].Value.ToLowerInvariant(), parameters, Explicit: true);
    }
}
