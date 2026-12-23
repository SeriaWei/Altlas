using ColorCode;
using ColorCode.Common;
using ColorCode.Compilation;
using ColorCode.Parsing;

namespace Altlas.Ui;

/// <summary>
/// Resolves a fenced code block's language to a ColorCode grammar and turns its text into a
/// per-character colour map.
///
/// The map is what makes streaming work: a code block is coloured line by line as it arrives,
/// and because a colour belongs to a character rather than to a whole output string, a line
/// can still be wrapped and padded after the fact without losing its colours.
///
/// Highlighting is per line, so a construct that spans lines (a block comment, a verbatim
/// string) is coloured only as far as the line it starts on - buffering the whole block
/// would mean the code could not stream. Unknown languages - shell, Go, Rust and YAML are
/// not in ColorCode's catalogue - return null so the caller falls back to plain muted text
/// instead of showing nothing.
/// </summary>
internal static class SyntaxHighlighter
{
    private static readonly Lazy<LanguageParser> Parser = new(() =>
        new LanguageParser(
            new LanguageCompiler(new Dictionary<string, CompiledLanguage>(), new ReaderWriterLockSlim()),
            new LanguageRepository(new Dictionary<string, ILanguage>())));

    /// <summary>
    /// Fence labels whose usual spelling matches no ColorCode id or alias. Shell scripts are
    /// mapped to PowerShell, which colours comments, strings and variables closely enough
    /// and is far better than no colour at all.
    /// </summary>
    private static readonly Dictionary<string, string> LabelAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["shell"] = "powershell",
        ["sh"] = "powershell",
        ["bash"] = "powershell",
        ["zsh"] = "powershell",
        ["console"] = "powershell",
        ["ps"] = "powershell",
        ["ps1"] = "powershell",
        ["cs"] = "c#",
        ["csharp"] = "c#",
        ["js"] = "javascript",
        ["jsx"] = "javascript",
        ["ts"] = "typescript",
        ["tsx"] = "typescript",
        ["py"] = "python",
        ["htm"] = "html",
        ["xaml"] = "xml",
        ["svg"] = "xml",
        ["csproj"] = "xml",
        ["yml"] = "json",
        ["jsonc"] = "json",
        ["md"] = "markdown",
    };

    /// <summary>
    /// Builds the colour map for <paramref name="code"/>: one SGR code string per character,
    /// or null where the character is plain. Returns null when the language is unknown.
    /// </summary>
    public static string?[]? BuildColors(string code, string language)
    {
        if (string.IsNullOrEmpty(code))
            return null;

        var resolved = Resolve(language);
        if (resolved is null)
            return null;

        var colors = new string?[code.Length];
        var offset = 0;

        try
        {
            Parser.Value.Parse(code, resolved, (text, scopes) =>
            {
                Apply(text, scopes, colors, offset);
                offset += text.Length;
            });
        }
        catch (Exception)
        {
            // A grammar that trips over hostile input must never take the answer down.
            return null;
        }

        return colors;
    }

    private static ILanguage? Resolve(string language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return null;

        var label = language.Trim();

        if (LabelAliases.TryGetValue(label, out var mapped))
            label = mapped;

        var byId = Languages.FindById(label);
        if (byId is not null)
            return byId;

        foreach (var candidate in Languages.All)
            if (candidate.HasAlias(label))
                return candidate;

        return null;
    }

    private static void Apply(string text, IList<Scope> scopes, string?[] colors, int offset)
    {
        foreach (var scope in scopes)
        {
            var color = ColorFor(scope.Name);

            if (color is not null)
            {
                var start = Math.Max(0, scope.Index);
                var end = Math.Min(text.Length, scope.Index + scope.Length);
                for (var i = start; i < end; i++)
                {
                    var index = offset + i;
                    if (index >= 0 && index < colors.Length)
                        colors[index] = color;
                }
            }

            // Children are nested inside the parent's range, so applying them afterwards lets
            // the inner scope's colour win.
            if (scope.Children is { Count: > 0 } children)
                Apply(text, children, colors, offset);
        }
    }

    /// <summary>
    /// Maps a ColorCode scope name to an SGR code. The names are English labels such as
    /// "Keyword" or "HTML Attribute Value", taken from <see cref="ScopeName"/> so a typo in a
    /// name is a compile error rather than a silently uncoloured token.
    /// </summary>
    private static string? ColorFor(string? scopeName) => scopeName switch
    {
        ScopeName.Comment or ScopeName.HtmlComment or ScopeName.XmlComment
            or ScopeName.XmlDocComment or ScopeName.XmlDocTag or ScopeName.PreprocessorKeyword
            => "2;90",
        ScopeName.Keyword or ScopeName.ControlKeyword or ScopeName.PseudoKeyword => "1;34",
        ScopeName.String or ScopeName.StringCSharpVerbatim or ScopeName.StringEscape
            or ScopeName.JsonString or ScopeName.MarkdownCode => "32",
        ScopeName.Number or ScopeName.JsonNumber or ScopeName.JsonConst
            or ScopeName.MarkdownHeader => "35",
        ScopeName.JsonKey => "36",
        ScopeName.ClassName or ScopeName.Type or ScopeName.TypeVariable or ScopeName.Constructor
            or ScopeName.NameSpace or ScopeName.Intrinsic or ScopeName.BuiltinFunction
            or ScopeName.BuiltinValue or ScopeName.Attribute => "36",
        ScopeName.HtmlElementName or ScopeName.XmlName => "36",
        ScopeName.HtmlAttributeName or ScopeName.HtmlAttributeValue or ScopeName.XmlAttribute
            or ScopeName.XmlAttributeValue or ScopeName.HtmlEntity => "33",
        ScopeName.HtmlTagDelimiter or ScopeName.HtmlOperator or ScopeName.XmlDelimiter
            or ScopeName.XmlAttributeQuotes => "90",
        ScopeName.CssSelector or ScopeName.CssPropertyName => "36",
        ScopeName.CssPropertyValue => "33",
        ScopeName.Operator or ScopeName.Delimiter or ScopeName.Brackets => "37",
        ScopeName.PowerShellCommand or ScopeName.PowerShellVariable => "36",
        ScopeName.PowerShellParameter or ScopeName.PowerShellType or ScopeName.PowerShellAttribute => "33",
        ScopeName.SqlSystemFunction => "36",
        ScopeName.MarkdownBold or ScopeName.MarkdownListItem or ScopeName.MarkdownEmph => "1",
        _ => null,
    };
}
