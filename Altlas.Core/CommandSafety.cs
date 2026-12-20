using System.Text;
using System.Text.RegularExpressions;

namespace Altlas.Core;

/// <summary>Result of the heuristic pre-execution check of a shell command.</summary>
/// <param name="RequiresConfirmation">True when the user should approve the command first.</param>
/// <param name="Reasons">Why confirmation is needed; empty when the command looks safe.</param>
public sealed record CommandSafetyResult(bool RequiresConfirmation, IReadOnlyList<string> Reasons)
{
    /// <summary>A command that needs no confirmation.</summary>
    public static CommandSafetyResult Safe { get; } = new(false, Array.Empty<string>());
}

/// <summary>
/// Heuristic command checker: finds commands that write or delete paths outside the
/// working directory (or invoke system-level operations) and asks for confirmation
/// instead of blocking them outright.
///
/// This is deliberately a static, best-effort check, not an OS sandbox: it understands
/// common PowerShell/bash file commands, redirections, <c>cd</c>, simple variable
/// assignments, nested <c>cmd /c</c> / <c>bash -c</c> / <c>Invoke-Expression</c> commands
/// and script blocks, and treats anything it cannot resolve conservatively. External
/// programs that modify files internally cannot be inspected.
/// </summary>
public static class CommandSafetyAnalyzer
{
    /// <summary>Analyzes a command in the context of the shared workspace.</summary>
    public static CommandSafetyResult Analyze(string command, WorkspaceContext workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return Analyze(
            command,
            workspace.CurrentDirectory,
            workspace.BaseWorkspace,
            OperatingSystem.IsWindows(),
            Environment.GetEnvironmentVariable);
    }

    /// <summary>Analyzes a command for a working directory.</summary>
    public static CommandSafetyResult Analyze(string command, string workingDirectory, string? baseWorkspace = null) =>
        Analyze(
            command,
            workingDirectory,
            baseWorkspace,
            OperatingSystem.IsWindows(),
            Environment.GetEnvironmentVariable);

    internal static CommandSafetyResult Analyze(
        string command,
        string workingDirectory,
        string? baseWorkspace,
        bool windows,
        Func<string, string?> getEnv)
    {
        if (string.IsNullOrWhiteSpace(command))
            return CommandSafetyResult.Safe;

        var roots = new List<string>();
        AddRoot(roots, workingDirectory);
        AddRoot(roots, baseWorkspace);
        if (roots.Count == 0)
            return CommandSafetyResult.Safe;

        var analyzer = new Analyzer(windows, getEnv, roots);
        var state = new State { CurrentDirectory = roots[0] };
        analyzer.AnalyzeCommand(command, state, analyzer.Reasons, depth: 0);

        if (analyzer.Reasons.Count == 0)
            return CommandSafetyResult.Safe;

        return new CommandSafetyResult(true, analyzer.Reasons.Distinct(StringComparer.Ordinal).ToList());
    }

    private static void AddRoot(List<string> roots, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && full.Length > root.Length)
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Length > 0 && !roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                roots.Add(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
    }

    // ------------------------------------------------------------------ state

    private sealed class State
    {
        public string? CurrentDirectory;
        public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);

        public State Clone()
        {
            var copy = new State { CurrentDirectory = CurrentDirectory };
            foreach (var pair in Variables)
                copy.Variables[pair.Key] = pair.Value;
            return copy;
        }
    }

    private sealed class Analyzer
    {
        private readonly bool _windows;
        private readonly Func<string, string?> _getEnv;
        private readonly List<string> _roots;
        private readonly StringComparison _comparison;

        public List<string> Reasons { get; } = new();

        public Analyzer(bool windows, Func<string, string?> getEnv, List<string> roots)
        {
            _windows = windows;
            _getEnv = getEnv;
            _roots = roots;
            _comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        }

        // --------------------------------------------------------------- entry

        public void AnalyzeCommand(string command, State state, List<string> reasons, int depth)
        {
            if (string.IsNullOrWhiteSpace(command) || depth > 6)
                return;

            var tokens = Tokenize(command, _windows);
            if (tokens.Count == 0)
                return;

            var segments = BuildSegments(tokens);
            string? pipelineSource = null;

            foreach (var segment in segments)
            {
                if (!segment.IsPipelineContinuation)
                    pipelineSource = null;

                var hit = AnalyzeSegment(segment, state, reasons, depth, pipelineSource);

                // Remember an outside path read or mentioned by this command so the next
                // segment of a pipeline can be checked if it consumes the pipeline.
                pipelineSource = hit.OutsideReference ?? pipelineSource;
            }
        }

        // ------------------------------------------------------------- segments

        private List<Segment> BuildSegments(List<Token> tokens)
        {
            var segments = new List<Segment>();
            var current = new Segment();
            var nextIsContinuation = false;

            void Finish()
            {
                if (current.Tokens.Count == 0 && current.RedirectWrites.Count == 0)
                    return;

                current.IsPipelineContinuation = nextIsContinuation;
                segments.Add(current);
                current = new Segment();
            }

            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];

                if (token.Kind == TokenKind.Separator)
                {
                    Finish();
                    nextIsContinuation = token.Text == "|";
                    continue;
                }

                if (token.Kind == TokenKind.Redirect)
                {
                    var op = token.Text;
                    var writes = op is ">" or ">>" or "&>" or "1>" or "2>" or "3>" or "4>" or "5>" or "*>"
                        or "1>>" or "2>>" or "3>>" or "*>>";
                    var reads = op is "<";

                    if (i + 1 < tokens.Count && tokens[i + 1].Kind == TokenKind.Word)
                    {
                        var target = tokens[++i];
                        if (writes)
                            current.RedirectWrites.Add(target);
                        else if (reads && current.Tokens.Count == 0)
                            current.Tokens.Add(target); // input redirect target is a read operand
                    }

                    continue;
                }

                current.Tokens.Add(token);
            }

            Finish();
            return segments;
        }

        /// <returns>Information about outside paths referenced by the segment.</returns>
        private SegmentHit AnalyzeSegment(
            Segment segment,
            State state,
            List<string> reasons,
            int depth,
            string? pipelineSource)
        {
            try
            {
                return AnalyzeSegmentCore(segment, state, reasons, depth, pipelineSource);
            }
            finally
            {
                if (segment.IsDestructiveWithoutTarget && pipelineSource is not null)
                {
                    reasons.Add(
                        $"{segment.CommandNameForMessage} consumes pipeline input from '{pipelineSource}', " +
                        "which is outside the working directory.");
                }
            }
        }

        private SegmentHit AnalyzeSegmentCore(
            Segment segment,
            State state,
            List<string> reasons,
            int depth,
            string? pipelineSource)
        {
            var tokens = CleanTokens(segment.Tokens);
            var hit = new SegmentHit();

            // Redirections are writes no matter which command produced them.
            foreach (var redirect in segment.RedirectWrites)
                CheckWriteTarget("redirection", redirect, state, reasons);

            // Find a path referenced by this command for pipeline tracking.
            hit.OutsideReference = FindOutsideReference(tokens, state);

            if (tokens.Count == 0)
                return hit;

            // Script blocks: `ForEach-Object { Remove-Item $_ }`. If braces appear after
            // the command name, analyze the inner tokens as their own command too.
            var open = tokens.FindIndex(t => t.Text is "{" or "$(" or "(");
            if (open > 0 && open + 1 < tokens.Count)
            {
                var inner = CleanTokens(tokens.GetRange(open, tokens.Count - open));
                if (inner.Count > 0)
                    AnalyzeSegment(new Segment { Tokens = inner }, state, reasons, depth + 1, pipelineSource);
            }

            // Variable assignments at the start of a segment: `$p = 'C:\Users'` or
            // `VAR=x command ...`.
            var start = ConsumeAssignments(tokens, state);
            if (start >= tokens.Count)
                return hit;

            var commandToken = tokens[start];
            var args = tokens.GetRange(start + 1, tokens.Count - start - 1);
            var command = NormalizeCommandName(commandToken.Text);
            segment.CommandNameForMessage = commandToken.Text;

            if (string.IsNullOrEmpty(command))
                return hit;

            segment.IsWriteCommand = true;

            switch (command)
            {
                case "cd":
                case "set-location":
                case "sl":
                case "pushd":
                case "push-location":
                case "chdir":
                    HandleChangeDirectory(command, args, state);
                    segment.IsWriteCommand = false;
                    return hit;

                case "sudo":
                case "doas":
                case "runas":
                    reasons.Add($"{command} runs a command with elevated privileges; confirmation is required.");
                    AnalyzeNestedTokens(args, state, reasons, depth + 1, pipelineSource, hit);
                    return hit;

                case "command":
                case "builtin":
                case "nohup":
                case "exec":
                case "time":
                    AnalyzeNestedTokens(SkipLeadingOptions(args), state, reasons, depth + 1, pipelineSource, hit);
                    return hit;

                case "env":
                    AnalyzeNestedTokens(SkipEnvPrefix(args), state, reasons, depth + 1, pipelineSource, hit);
                    return hit;

                case "cmd":
                    if (TryNestedShell(args, out var cmdNested, new[] { "/c", "/k" }))
                    {
                        var nestedState = state.Clone();
                        AnalyzeCommand(cmdNested, nestedState, reasons, depth + 1);
                    }
                    return hit;

                case "powershell":
                case "pwsh":
                    if (TryNestedPowerShell(args, out var psNested))
                    {
                        var nestedState = state.Clone();
                        AnalyzeCommand(psNested, nestedState, reasons, depth + 1);
                    }
                    return hit;

                case "bash":
                case "sh":
                case "zsh":
                case "dash":
                case "ksh":
                    if (TryNestedPosixShell(args, out var shNested))
                    {
                        var nestedState = state.Clone();
                        AnalyzeCommand(shNested, nestedState, reasons, depth + 1);
                    }
                    return hit;

                case "iex":
                case "invoke-expression":
                    if (TryGetLiteralExpression(args, out var expression))
                    {
                        var nestedState = state.Clone();
                        AnalyzeCommand(expression, nestedState, reasons, depth + 1);
                    }
                    else
                    {
                        reasons.Add($"{command} runs a dynamically constructed command; confirmation is required.");
                    }
                    return hit;

                case "reg":
                    if (IsRegWrite(args))
                        reasons.Add("reg modifies the Windows registry, which can affect system or user configuration.");
                    segment.IsWriteCommand = false;
                    return hit;

                case "sc":
                    if (IsServiceWrite(args))
                    {
                        reasons.Add("sc modifies Windows services, which can affect the system.");
                        segment.IsWriteCommand = false;
                        return hit;
                    }

                    // In PowerShell `sc` is also the Set-Content alias; outside service
                    // verbs treat it as a write command.
                    HandleWriteAll(command, args, state, reasons, segment);
                    return hit;

                case "net":
                    if (IsNetWrite(args))
                        reasons.Add("net modifies Windows accounts, groups, shares, or sessions.");
                    segment.IsWriteCommand = false;
                    return hit;

                case "git":
                    HandleGit(args, state, reasons, pipelineSource, segment, hit);
                    return hit;

                case "find":
                    HandleFind(args, state, reasons, pipelineSource, segment, hit);
                    return hit;

                case "dd":
                    HandleDd(args, state, reasons);
                    return hit;

                case "xargs":
                    HandleXargs(args, state, reasons, depth, pipelineSource);
                    return hit;
            }

            if (IsAlwaysConfirmCommand(command))
            {
                reasons.Add($"{command} is a system-level command that can affect files or configuration outside the working directory.");
                return hit;
            }

            if (IsCopyCommand(command))
            {
                HandleCopy(command, args, state, reasons, segment, hit);
                return hit;
            }

            if (IsMoveCommand(command))
            {
                HandleWriteAll(command, args, state, reasons, segment);
                return hit;
            }

            if (IsWriteCommand(command))
            {
                HandleWriteAll(command, args, state, reasons, segment);
                return hit;
            }

            segment.IsWriteCommand = false;
            return hit;
        }

        private void AnalyzeNestedTokens(
            List<Token> tokens,
            State state,
            List<string> reasons,
            int depth,
            string? pipelineSource,
            SegmentHit hit)
        {
            if (tokens.Count == 0)
                return;

            AnalyzeSegment(new Segment { Tokens = tokens }, state, reasons, depth, pipelineSource);
        }

        // --------------------------------------------------------- assignments

        private int ConsumeAssignments(List<Token> tokens, State state)
        {
            var i = 0;
            while (i < tokens.Count)
            {
                var text = tokens[i].Text;

                // $name = value  (PowerShell / bash)
                if (text.StartsWith('$') && !text.StartsWith("$env:", StringComparison.OrdinalIgnoreCase))
                {
                    var eq = text.IndexOf('=');
                    if (eq > 1)
                    {
                        var name = text[1..eq];
                        var value = text[(eq + 1)..];
                        StoreVariable(name, value, tokens[i].NoExpand, state);
                        i++;
                        continue;
                    }

                    if (eq < 0 && text.Length > 1 && i + 2 < tokens.Count && tokens[i + 1].Text == "=")
                    {
                        var name = text[1..];
                        StoreVariable(name, tokens[i + 2].Text, tokens[i + 2].NoExpand, state);
                        i += 3;
                        continue;
                    }
                }

                // NAME=value (bash) — can be a prefix to a command.
                var assign = Regex.Match(text, @"^([A-Za-z_][A-Za-z0-9_]*)=(.*)$");
                if (assign.Success)
                {
                    StoreVariable(assign.Groups[1].Value, assign.Groups[2].Value, tokens[i].NoExpand, state);
                    i++;
                    continue;
                }

                break;
            }

            return i;
        }

        private void StoreVariable(string name, string rawValue, bool noExpand, State state)
        {
            if (string.IsNullOrEmpty(name) || name.Contains(':'))
                return;

            if (!noExpand && TryExpand(rawValue, state, out var expanded, out _))
                state.Variables[name] = expanded;
            else
                state.Variables.Remove(name);
        }

        // ------------------------------------------------------------ directory

        private void HandleChangeDirectory(string command, List<Token> args, State state)
        {
            var target = FindDirectoryOperand(args)
                ?? new Token(TokenKind.Word, "~", false);

            if (target.Text == "-")
            {
                state.CurrentDirectory = null;
                return;
            }

            var expanded = target.Text;
            if (!target.NoExpand && !TryExpand(target.Text, state, out expanded, out _))
            {
                state.CurrentDirectory = null;
                return;
            }

            if (!TryResolvePath(expanded, state.CurrentDirectory, out var full, out _))
            {
                state.CurrentDirectory = null;
                return;
            }

            state.CurrentDirectory = full;
        }

        private static Token? FindDirectoryOperand(List<Token> args)
        {
            for (var i = 0; i < args.Count; i++)
            {
                var text = args[i].Text;
                if (text.StartsWith('-'))
                {
                    var lower = text.ToLowerInvariant();
                    if (lower is "-path" or "-literalpath")
                    {
                        if (i + 1 < args.Count)
                            return args[i + 1];
                        return null;
                    }

                    if (lower.StartsWith("-path:", StringComparison.Ordinal) || lower.StartsWith("-literalpath:", StringComparison.Ordinal))
                        return new Token(TokenKind.Word, text[(text.IndexOf(':') + 1)..], args[i].NoExpand);

                    continue;
                }

                if (text.StartsWith('/') && text.Length <= 2 && text is "/d")
                    continue;

                return args[i];
            }

            return null;
        }

        // ------------------------------------------------------------ write args

        private void HandleWriteAll(string command, List<Token> args, State state, List<string> reasons, Segment segment)
        {
            var operands = ExtractOperands(args);
            if (operands.Count == 0)
            {
                segment.IsDestructiveWithoutTarget = IsDeleteCommand(command);
                return;
            }

            segment.HasExplicitTarget = true;
            foreach (var operand in operands)
                CheckWriteTarget(command, operand, state, reasons);
        }

        private void HandleCopy(string command, List<Token> args, State state, List<string> reasons, Segment segment, SegmentHit hit)
        {
            var destination = ExtractDestination(args);
            if (destination is not null)
            {
                segment.HasExplicitTarget = true;
                CheckWriteTarget(command, destination.Value, state, reasons);
            }

            // For pipelines like `... | Copy-Item -Destination C:\x`, destination is still checked.
            // Reading from outside into the workspace is allowed.
            _ = hit;
        }

        private List<Token> ExtractOperands(List<Token> args)
        {
            var result = new List<Token>();
            var afterDoubleDash = false;

            for (var i = 0; i < args.Count; i++)
            {
                var token = args[i];
                var text = token.Text;

                if (afterDoubleDash)
                {
                    result.Add(token);
                    continue;
                }

                if (text == "--")
                {
                    afterDoubleDash = true;
                    continue;
                }

                if (text.StartsWith('-') && text.Length > 1)
                {
                    var (name, inlineValue) = SplitParameter(text);
                    var lower = name.ToLowerInvariant();

                    if (inlineValue is not null)
                    {
                        if (IsPathParameter(lower))
                            result.Add(new Token(TokenKind.Word, inlineValue, token.NoExpand));
                        continue;
                    }

                    if (IsPathParameter(lower))
                    {
                        if (i + 1 < args.Count)
                            result.Add(args[++i]);
                        continue;
                    }

                    if (ValueParameters.Contains(lower))
                    {
                        if (i + 1 < args.Count)
                            i++;
                        continue;
                    }

                    // unknown switch: skip just the switch
                    continue;
                }

                if (_windows && text.StartsWith('/') && text.Length is > 1 and <= 3 && IsCmdSwitch(text, out _))
                {
                    // `/s /q /f ...` switches for cmd builtins; `/` itself is a root path.
                    continue;
                }

                result.Add(token);
            }

            return result;
        }

        private Token? ExtractDestination(List<Token> args)
        {
            var operands = new List<Token>();

            for (var i = 0; i < args.Count; i++)
            {
                var token = args[i];
                var text = token.Text;

                if (text.StartsWith('-') && text.Length > 1)
                {
                    var (name, inlineValue) = SplitParameter(text);
                    var lower = name.ToLowerInvariant();

                    if (lower is "destination" or "dest")
                    {
                        if (inlineValue is not null)
                            return new Token(TokenKind.Word, inlineValue, token.NoExpand);
                        if (i + 1 < args.Count)
                            return args[i + 1];
                        return null;
                    }

                    if (IsPathParameter(lower))
                    {
                        if (inlineValue is not null)
                            operands.Add(new Token(TokenKind.Word, inlineValue, token.NoExpand));
                        else if (i + 1 < args.Count)
                            operands.Add(args[++i]);
                        continue;
                    }

                    if (ValueParameters.Contains(lower))
                    {
                        if (i + 1 < args.Count)
                            i++;
                        continue;
                    }

                    continue;
                }

                if (_windows && text.StartsWith('/') && text.Length is > 1 and <= 3 && IsCmdSwitch(text, out _))
                    continue;

                operands.Add(token);
            }

            // Copy-Item/cp/copy/xcopy positional form: last operand is the destination.
            // robocopy takes source then destination followed by options.
            if (operands.Count >= 2)
                return operands[^1];

            return null;
        }

        private static (string Name, string? InlineValue) SplitParameter(string text)
        {
            var body = text[1..];
            var colon = body.IndexOf(':');
            return colon > 0
                ? (body[..colon], body[(colon + 1)..])
                : (body, null);
        }

        private static bool IsPathParameter(string name) =>
            name is "path" or "literalpath" or "lp" or "pspath" or "file" or "directory" or "name";

        private static bool IsCmdSwitch(string text, out string name)
        {
            name = text[1..].ToLowerInvariant();
            return name.Length == 1 || name is "recurse" or "quiet" or "force" or "yes" or "prompt";
        }

        private static readonly HashSet<string> ValueParameters = new(StringComparer.Ordinal)
        {
            "value", "encoding", "itemtype", "type", "filter", "include", "exclude", "erroraction",
            "ea", "warningaction", "wa", "errorvariable", "ev", "warningvariable", "wv",
            "outvariable", "ov", "outbuffer", "ob", "pipelinevariable", "pv", "stream",
            "credential", "algorithm", "compressionlevel", "delimiter", "width", "first",
            "last", "skip", "totalcount", "tail", "head", "depth", "childpath", "parentpath",
            "property", "attribute", "mode", "owner", "group", "referenceobject", "displayname",
        };

        // -------------------------------------------------------------- checking

        private void CheckWriteTarget(string command, Token target, State state, List<string> reasons)
        {
            if (string.IsNullOrWhiteSpace(target.Text))
                return;

            var expanded = target.Text;
            if (!target.NoExpand && !TryExpand(target.Text, state, out expanded, out _))
            {
                reasons.Add(
                    $"{command} targets '{target.Text}', which uses a variable or expression " +
                    "that cannot be resolved before execution.");
                return;
            }

            var value = target.NoExpand ? target.Text : expanded;
            if (!TryResolvePath(value, state.CurrentDirectory, out var full, out var problem))
            {
                reasons.Add($"{command} targets '{target.Text}', which cannot be resolved ({problem}).");
                return;
            }

            if (!IsInsideAllowed(full))
            {
                reasons.Add(
                    $"{command} targets '{full}', which is outside the working directory " +
                    $"'{_roots[0]}'.");
            }
        }

        private string? FindOutsideReference(List<Token> tokens, State state)
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                var text = token.Text;
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                if (!LooksLikePath(text))
                    continue;

                var expanded = text;
                if (!token.NoExpand && !TryExpand(text, state, out expanded, out _))
                    return text;

                var value = token.NoExpand ? text : expanded;
                if (TryResolvePath(value, state.CurrentDirectory, out var full, out _) && !IsInsideAllowed(full))
                    return full;

                if (!TryResolvePath(value, state.CurrentDirectory, out _, out _))
                    return text;
            }

            return null;
        }

        private bool LooksLikePath(string text) =>
            text.StartsWith('~') ||
            text.StartsWith("$env:", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith('%') ||
            text.StartsWith('/') ||
            text.StartsWith('\\') ||
            text.StartsWith("./", StringComparison.Ordinal) ||
            text.StartsWith("../", StringComparison.Ordinal) ||
            text.StartsWith(".\\", StringComparison.Ordinal) ||
            text.StartsWith("..\\", StringComparison.Ordinal) ||
            text.Contains('/') ||
            text.Contains('\\') ||
            (_windows && text.Length >= 2 && text[1] == ':' && char.IsLetter(text[0]));

        private bool TryResolvePath(string value, string? currentDirectory, out string full, out string problem)
        {
            full = string.Empty;
            problem = string.Empty;

            try
            {
                var path = value;
                if (!Path.IsPathRooted(path))
                {
                    if (string.IsNullOrEmpty(currentDirectory))
                    {
                        problem = "the current directory is unknown";
                        return false;
                    }

                    path = Path.Combine(currentDirectory, path);
                }

                full = Path.GetFullPath(path);
                var root = Path.GetPathRoot(full);
                if (!string.IsNullOrEmpty(root) && full.Length > root.Length)
                    full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                problem = ex.Message;
                return false;
            }
        }

        private bool IsInsideAllowed(string fullPath)
        {
            foreach (var root in _roots)
            {
                if (string.Equals(fullPath, root, _comparison))
                    return true;

                var prefix = root.EndsWith(Path.DirectorySeparatorChar)
                    ? root
                    : root + Path.DirectorySeparatorChar;

                if (fullPath.StartsWith(prefix, _comparison))
                    return true;
            }

            return false;
        }

        // ------------------------------------------------------------ expansion

        private bool TryExpand(string raw, State state, out string expanded, out string unresolved)
        {
            expanded = raw;
            unresolved = string.Empty;

            if (string.IsNullOrEmpty(raw))
                return true;

            // Tilde expansion.
            if (raw == "~" || raw.StartsWith("~/") || raw.StartsWith("~\\"))
            {
                var home = _getEnv("HOME") ?? _getEnv("USERPROFILE");
                if (string.IsNullOrEmpty(home))
                {
                    unresolved = "~";
                    return false;
                }

                expanded = home + raw[1..];
            }

            var failed = false;
            var unresolvedName = string.Empty;
            string ResolveName(string name)
            {
                if (state.Variables.TryGetValue(name, out var variable))
                    return variable;

                if (string.Equals(name, "PWD", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "pwd", StringComparison.Ordinal))
                {
                    if (state.CurrentDirectory is not null)
                        return state.CurrentDirectory;
                }

                var env = _getEnv(name);
                if (env is not null)
                    return env;

                failed = true;
                unresolvedName = name;
                return string.Empty;
            }

            string Resolve(string name) => ResolveName(name);

            // ${env:NAME} / ${NAME}
            expanded = BracedVariable.Replace(expanded, m =>
            {
                var name = m.Groups[1].Value;
                if (name.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
                    name = name[4..];
                return Resolve(name);
            });

            // $env:NAME
            expanded = EnvVariable.Replace(expanded, m => Resolve(m.Groups[1].Value));

            // %NAME%
            expanded = PercentVariable.Replace(expanded, m => Resolve(m.Groups[1].Value));

            // $NAME
            expanded = BareVariable.Replace(expanded, m => Resolve(m.Groups[1].Value));

            // Anything left that looks dynamic (`$(...)`, `$_`, `$(...)`, `$1`, etc.)
            if (expanded.Contains("$(") || expanded.Contains("${") || escapedShellVariable(expanded))
            {
                failed = true;
                unresolvedName = raw;
            }

            if (failed)
                unresolved = unresolvedName;

            return !failed;
        }

        private static bool escapedShellVariable(string value)
        {
            // A leftover `$` (PowerShell automatic variable, bash positional parameter,
            // unbraced expression, or command substitution) cannot be resolved statically.
            return value.Contains('$');
        }

        private static readonly Regex BracedVariable =
            new(@"\$\{([A-Za-z_][A-Za-z0-9_:]*)\}", RegexOptions.Compiled);

        private static readonly Regex EnvVariable =
            new(@"\$env:([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex PercentVariable =
            new(@"%([A-Za-z_][A-Za-z0-9_]*)%", RegexOptions.Compiled);

        private static readonly Regex BareVariable =
            new(@"\$([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);

        // --------------------------------------------------------- command names

        private static string NormalizeCommandName(string token)
        {
            if (string.IsNullOrEmpty(token))
                return string.Empty;

            var text = token.Trim().Trim('"', '\'');
            if (text.Length == 0)
                return string.Empty;

            var slash = text.LastIndexOfAny(new[] { '/', '\\' });
            if (slash >= 0 && slash + 1 < text.Length)
                text = text[(slash + 1)..];

            // PowerShell module-qualified cmdlets: Microsoft.PowerShell.Management\Remove-Item
            var colon = text.IndexOf(':');
            if (colon >= 0 && colon + 1 < text.Length)
                text = text[(colon + 1)..];

            var dot = text.LastIndexOf('.');
            if (dot > 0)
            {
                var ext = text[(dot + 1)..].ToLowerInvariant();
                if (ext is "exe" or "cmd" or "bat" or "com")
                    text = text[..dot];
            }

            return text.ToLowerInvariant();
        }

        private static readonly HashSet<string> WriteCommands = new(StringComparer.Ordinal)
        {
            "remove-item", "ri", "del", "erase", "rd", "rmdir", "rm", "unlink", "shred", "srm",
            "clear-content", "clc", "set-content", "out-file", "add-content", "ac",
            "new-item", "ni", "mkdir", "md", "touch", "tee", "tee-object",
            "export-csv", "export-clixml", "set-item", "new-itemproperty", "set-itemproperty", "sp",
            "chmod", "chown", "chgrp", "icacls", "cacls", "attrib", "takeown", "truncate",
            "mklink", "ln", "expand-archive", "unzip",
        };

        private static readonly HashSet<string> DeleteCommands = new(StringComparer.Ordinal)
        {
            "remove-item", "ri", "del", "erase", "rd", "rmdir", "rm", "unlink", "shred", "srm",
            "clear-content", "clc", "rm",
        };

        private static readonly HashSet<string> MoveCommands = new(StringComparer.Ordinal)
        {
            "move-item", "mi", "mv", "move", "rename-item", "rni", "ren", "rename",
        };

        private static readonly HashSet<string> CopyCommands = new(StringComparer.Ordinal)
        {
            "copy-item", "cpi", "cp", "copy", "xcopy", "robocopy",
        };

        private static readonly HashSet<string> AlwaysConfirmCommands = new(StringComparer.Ordinal)
        {
            "format", "diskpart", "fdisk", "sfdisk", "parted", "shutdown", "restart-computer",
            "stop-computer", "bcdedit", "clear-disk", "initialize-disk", "remove-partition",
            "new-partition", "resize-partition", "fsutil",
        };

        private static bool IsWriteCommand(string command) => WriteCommands.Contains(command);
        private static bool IsDeleteCommand(string command) => DeleteCommands.Contains(command);
        private static bool IsMoveCommand(string command) => MoveCommands.Contains(command);
        private static bool IsCopyCommand(string command) => CopyCommands.Contains(command);

        private static bool IsAlwaysConfirmCommand(string command) =>
            AlwaysConfirmCommands.Contains(command) || command.StartsWith("mkfs", StringComparison.Ordinal);

        // ------------------------------------------------------------- specials

        private void HandleGit(
            List<Token> args,
            State state,
            List<string> reasons,
            string? pipelineSource,
            Segment segment,
            SegmentHit hit)
        {
            var gitDir = state.CurrentDirectory;
            var subcommand = (string?)null;
            var subcommandIndex = -1;

            for (var i = 0; i < args.Count; i++)
            {
                var text = args[i].Text;

                if (text == "-C")
                {
                    if (i + 1 < args.Count && args[i + 1].NoExpand)
                    {
                        gitDir = null;
                        i++;
                        continue;
                    }

                    var expanded = string.Empty;
                    if (i + 1 < args.Count &&
                        !args[i + 1].NoExpand &&
                        TryExpand(args[i + 1].Text, state, out expanded, out _) &&
                        TryResolvePath(expanded, state.CurrentDirectory, out var full, out _))
                    {
                        gitDir = full;
                        i++;
                        continue;
                    }

                    gitDir = null;
                    i++;
                    continue;
                }

                if (text.StartsWith('-'))
                {
                    // Global options that take a value; most others are flags.
                    if (text is "-c" or "--git-dir" or "--work-tree" or "--namespace" && i + 1 < args.Count)
                        i++;
                    continue;
                }

                subcommand = text.ToLowerInvariant();
                subcommandIndex = i;
                break;
            }

            if (subcommand is null)
            {
                segment.IsWriteCommand = false;
                return;
            }

            var destructive = subcommand is "clean" or "rm" or "reset" or "checkout" or "restore" or "stash" or "switch";

            if (destructive && (gitDir is null || !IsInsideAllowed(gitDir)))
            {
                reasons.Add(
                    $"git -C targets '{gitDir ?? "(unknown directory)"}', which is outside the working " +
                    $"directory '{_roots[0]}'.");
            }

            if ((subcommand is "clean" or "rm") && subcommandIndex >= 0 && subcommandIndex + 1 < args.Count)
            {
                // Pathspec arguments after the subcommand can point outside the
                // repository/workspace. Skip the `-C <dir>` value (already checked above).
                var pathspecs = args.GetRange(subcommandIndex + 1, args.Count - subcommandIndex - 1);
                GraphCheckOperands("git", pathspecs, state, reasons, segment);
            }

            _ = pipelineSource;
            _ = hit;
        }

        private void GraphCheckOperands(string command, List<Token> args, State state, List<string> reasons, Segment segment)
        {
            var operands = ExtractOperands(args);
            foreach (var operand in operands)
            {
                if (operand.Text.StartsWith('-'))
                    continue;
                segment.HasExplicitTarget = true;
                CheckWriteTarget(command, operand, state, reasons);
            }
        }

        private void HandleFind(
            List<Token> args,
            State state,
            List<string> reasons,
            string? pipelineSource,
            Segment segment,
            SegmentHit hit)
        {
            var destructive = args.Any(a =>
                a.Text is "-delete" or "-exec" or "-execdir" or "-ok" or "-okdir" or "-fls" or "-fprint");

            if (!destructive)
            {
                segment.IsWriteCommand = false;
                return;
            }

            var targets = new List<Token>();
            foreach (var arg in args)
            {
                if (arg.Text.StartsWith('-') || arg.Text is "(" or "!" or "\\(")
                    break;
                targets.Add(arg);
            }

            if (targets.Count == 0)
                targets.Add(new Token(TokenKind.Word, ".", false));

            segment.HasExplicitTarget = targets.Count > 0;
            foreach (var target in targets)
                CheckWriteTarget("find", target, state, reasons);

            // A `-exec rm ...` is already covered by checking the search roots. If the
            // search root is unknown/outside, it was flagged above.
            _ = pipelineSource;
            _ = hit;
        }

        private void HandleDd(List<Token> args, State state, List<string> reasons)
        {
            foreach (var arg in args)
            {
                if (!arg.Text.StartsWith("of=", StringComparison.OrdinalIgnoreCase))
                    continue;

                var path = arg.Text[3..];
                CheckWriteTarget("dd", new Token(TokenKind.Word, path, arg.NoExpand), state, reasons);
            }
        }

        private void HandleXargs(
            List<Token> args,
            State state,
            List<string> reasons,
            int depth,
            string? pipelineSource)
        {
            var i = 0;
            while (i < args.Count && args[i].Text.StartsWith('-'))
            {
                var name = args[i].Text;
                if (name is "-I" or "-n" or "-P" or "-L" or "-d" or "-E" or "-s" or "-a" && i + 1 < args.Count)
                    i++;
                i++;
            }

            if (i >= args.Count)
                return;

            var nested = args.GetRange(i, args.Count - i);
            AnalyzeSegment(new Segment { Tokens = nested }, state, reasons, depth + 1, pipelineSource);
        }

        private static bool TryNestedShell(List<Token> args, out string nested, params string[] switches)
        {
            nested = string.Empty;
            for (var i = 0; i < args.Count; i++)
            {
                if (!switches.Contains(args[i].Text, StringComparer.OrdinalIgnoreCase))
                    continue;

                var rest = args.GetRange(i + 1, args.Count - i - 1);
                nested = JoinTokens(rest);
                return nested.Length > 0;
            }

            return false;
        }

        private static bool TryNestedPowerShell(List<Token> args, out string nested)
        {
            nested = string.Empty;
            for (var i = 0; i < args.Count; i++)
            {
                var text = args[i].Text;
                if (text is "-Command" or "-command" or "-c")
                {
                    nested = JoinTokens(args.GetRange(i + 1, args.Count - i - 1));
                    return nested.Length > 0;
                }

                if (text is "-EncodedCommand" or "-encodedcommand" or "-enc" or "-e")
                {
                    if (i + 1 < args.Count && TryDecodeEncodedCommand(args[i + 1].Text, out var decoded))
                    {
                        nested = decoded;
                        return true;
                    }

                    return false;
                }
            }

            return false;
        }

        private static bool TryDecodeEncodedCommand(string base64, out string decoded)
        {
            decoded = string.Empty;
            try
            {
                var bytes = Convert.FromBase64String(base64);
                decoded = Encoding.Unicode.GetString(bytes);
                return decoded.Length > 0;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static bool TryNestedPosixShell(List<Token> args, out string nested)
        {
            nested = string.Empty;
            for (var i = 0; i < args.Count; i++)
            {
                var text = args[i].Text;
                if (!text.StartsWith('-'))
                    break;

                if (text == "-c" || (text.StartsWith('-') && text.Length > 1 && text[1..].Contains('c')))
                {
                    if (i + 1 < args.Count)
                    {
                        // bash/sh take the whole script as one argument; any further
                        // arguments are positional parameters for that script.
                        nested = args[i + 1].Text;
                        return nested.Length > 0;
                    }
                }

                // Options taking a value (e.g. -o pipefail): skip the value.
                if (text is "-o" or "-O" or "+o" or "+O")
                    i++;
            }

            return false;
        }

        private static bool TryGetLiteralExpression(List<Token> args, out string expression)
        {
            expression = string.Empty;
            if (args.Count == 0)
                return false;

            var value = JoinTokens(args);
            if (value.Contains('$') || value.Contains('`'))
                return false;

            expression = value;
            return true;
        }

        private static List<Token> SkipLeadingOptions(List<Token> args)
        {
            var i = 0;
            while (i < args.Count && args[i].Text.StartsWith('-'))
                i++;
            return args.GetRange(i, args.Count - i);
        }

        private static List<Token> SkipEnvPrefix(List<Token> args)
        {
            var i = 0;
            while (i < args.Count)
            {
                var text = args[i].Text;
                if (text.StartsWith('-') || Regex.IsMatch(text, @"^[A-Za-z_][A-Za-z0-9_]*="))
                {
                    i++;
                    continue;
                }

                break;
            }

            return args.GetRange(i, args.Count - i);
        }

        private static string? FirstVerb(List<Token> args)
        {
            foreach (var arg in args)
            {
                if (!arg.Text.StartsWith('-'))
                    return arg.Text.ToLowerInvariant();
            }

            return null;
        }

        private static bool IsRegWrite(List<Token> args)
        {
            var verb = FirstVerb(args);
            return verb is "delete" or "add" or "import" or "load" or "unload" or "restore" or "save" or "copy";
        }

        private static bool IsServiceWrite(List<Token> args)
        {
            var verb = FirstVerb(args);
            return verb is "delete" or "create" or "config" or "failure" or "privs" or "sdset" or "stop" or "start" or "pause";
        }

        private static bool IsNetWrite(List<Token> args)
        {
            var verb = FirstVerb(args);
            return verb is "user" or "group" or "localgroup" or "share" or "session" or "use";
        }

        private static string JoinTokens(List<Token> tokens)
        {
            var parts = new List<string>(tokens.Count);
            foreach (var token in tokens)
            {
                var text = token.Text;
                if (text.Length == 0)
                    continue;

                if (text.Any(char.IsWhiteSpace))
                    text = "\"" + text.Replace("\"", "\\\"") + "\"";
                parts.Add(text);
            }

            return string.Join(' ', parts);
        }

        // --------------------------------------------------------------- tokens

        private enum TokenKind
        {
            Word,
            Separator,
            Redirect,
        }

        private readonly record struct Token(TokenKind Kind, string Text, bool NoExpand = false);

        private sealed class Segment
        {
            public List<Token> Tokens { get; init; } = new();
            public List<Token> RedirectWrites { get; } = new();
            public bool IsPipelineContinuation { get; set; }
            public bool IsWriteCommand { get; set; }
            public bool HasExplicitTarget { get; set; }
            public bool IsDestructiveWithoutTarget { get; set; }
            public string CommandNameForMessage { get; set; } = "command";
        }

        private sealed class SegmentHit
        {
            public string? OutsideReference { get; set; }
        }

        private static List<Token> CleanTokens(List<Token> tokens)
        {
            var result = new List<Token>(tokens.Count);
            foreach (var token in tokens)
            {
                var text = token.Text;
                if (text.Length == 0)
                    continue;
                result.Add(token);
            }

            // Strip wrapping braces/parentheses on the first/last token.
            if (result.Count > 0)
            {
                var first = result[0];
                var text = first.Text;
                var stripped = text.TrimStart('{', '(');
                if (stripped.StartsWith("$(", StringComparison.Ordinal))
                    stripped = stripped[2..];
                if (stripped.Length != text.Length)
                {
                    if (stripped.Length == 0)
                        result.RemoveAt(0);
                    else
                        result[0] = first with { Text = stripped };
                }
            }

            if (result.Count > 0)
            {
                var last = result[^1];
                var stripped = last.Text.TrimEnd('}', ')');
                if (stripped.Length == 0)
                    result.RemoveAt(result.Count - 1);
                else if (stripped.Length != last.Text.Length)
                    result[^1] = last with { Text = stripped };
            }

            // Leading call operator in PowerShell (`& Remove-Item ...`).
            while (result.Count > 1 && result[0].Text is "&" or ".")
                result.RemoveAt(0);

            return result;
        }

        private static List<Token> Tokenize(string command, bool windows)
        {
            var tokens = new List<Token>();
            var word = new StringBuilder();
            var hasWord = false;
            var noExpand = false;
            var singleQuoted = false;

            void Flush()
            {
                if (!hasWord && word.Length == 0)
                    return;

                tokens.Add(new Token(TokenKind.Word, word.ToString(), noExpand || singleQuoted));
                word.Clear();
                hasWord = false;
                noExpand = false;
                singleQuoted = false;
            }

            var i = 0;
            while (i < command.Length)
            {
                var c = command[i];

                if (c == '\r')
                {
                    i++;
                    continue;
                }

                if (c == '\n')
                {
                    Flush();
                    tokens.Add(new Token(TokenKind.Separator, "\n"));
                    i++;
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    Flush();
                    i++;
                    continue;
                }

                // Comments at the start of a word.
                if (c == '#' && !hasWord && word.Length == 0)
                {
                    while (i < command.Length && command[i] != '\n')
                        i++;
                    continue;
                }

                if (c == '\'')
                {
                    singleQuoted = true;
                    hasWord = true;
                    i++;
                    while (i < command.Length)
                    {
                        if (command[i] == '\'')
                        {
                            // PowerShell escapes a single quote by doubling it.
                            if (windows && i + 1 < command.Length && command[i + 1] == '\'')
                            {
                                word.Append('\'');
                                i += 2;
                                continue;
                            }

                            i++;
                            break;
                        }

                        word.Append(command[i++]);
                    }

                    continue;
                }

                if (c == '"')
                {
                    hasWord = true;
                    i++;
                    while (i < command.Length)
                    {
                        var ch = command[i];
                        if (ch == '"')
                        {
                            if (windows && i + 1 < command.Length && command[i + 1] == '"')
                            {
                                word.Append('"');
                                i += 2;
                                continue;
                            }

                            i++;
                            break;
                        }

                        if (ch == '`' && windows && i + 1 < command.Length)
                        {
                            word.Append(command[i + 1]);
                            i += 2;
                            continue;
                        }

                        if (ch == '\\' && !windows && i + 1 < command.Length)
                        {
                            var next = command[i + 1];
                            if (next is '"' or '\\' or '$' or '`')
                            {
                                word.Append(next);
                                i += 2;
                                continue;
                            }
                        }

                        word.Append(ch);
                        i++;
                    }

                    continue;
                }

                // PowerShell escape/line continuation.
                if (windows && c == '`')
                {
                    hasWord = true;
                    if (i + 1 < command.Length)
                    {
                        var next = command[i + 1];
                        if (next == '\r' || next == '\n')
                        {
                            i += next == '\r' && i + 2 < command.Length && command[i + 2] == '\n' ? 3 : 2;
                            continue;
                        }

                        word.Append(next);
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }

                    continue;
                }

                // Bash escape/line continuation.
                if (!windows && c == '\\')
                {
                    hasWord = true;
                    if (i + 1 < command.Length)
                    {
                        var next = command[i + 1];
                        if (next == '\n')
                        {
                            i += 2;
                            continue;
                        }

                        word.Append(next);
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }

                    continue;
                }

                // File-descriptor redirects like 2> or *>.
                if ((char.IsDigit(c) || c == '*') && word.Length == 0 && !hasWord &&
                    i + 1 < command.Length && command[i + 1] == '>')
                {
                    var fd = c;
                    i++;
                    var op = ReadRedirect(command, ref i, windows);
                    tokens.Add(new Token(TokenKind.Redirect, fd + op));
                    continue;
                }

                if (c == '>')
                {
                    Flush();
                    var op = ReadRedirect(command, ref i, windows);
                    tokens.Add(new Token(TokenKind.Redirect, op));
                    continue;
                }

                if (c == '<')
                {
                    Flush();
                    tokens.Add(new Token(TokenKind.Redirect, "<"));
                    i++;
                    // skip fd specifier on the left of `<` (e.g. 0<file)
                    if (i < command.Length && command[i] == '&')
                        i++;
                    continue;
                }

                if (c == ';')
                {
                    Flush();
                    tokens.Add(new Token(TokenKind.Separator, ";"));
                    i++;
                    continue;
                }

                if (c == '|')
                {
                    Flush();
                    if (i + 1 < command.Length && command[i + 1] == '|')
                    {
                        tokens.Add(new Token(TokenKind.Separator, "||"));
                        i += 2;
                    }
                    else
                    {
                        tokens.Add(new Token(TokenKind.Separator, "|"));
                        i++;
                    }

                    continue;
                }

                if (c == '&')
                {
                    Flush();
                    if (i + 1 < command.Length && command[i + 1] == '&')
                    {
                        tokens.Add(new Token(TokenKind.Separator, "&&"));
                        i += 2;
                    }
                    else if (i + 1 < command.Length && command[i + 1] == '>')
                    {
                        i++;
                        var op = ReadRedirect(command, ref i, windows);
                        tokens.Add(new Token(TokenKind.Redirect, "&" + op));
                    }
                    else
                    {
                        tokens.Add(new Token(TokenKind.Separator, "&"));
                        i++;
                    }

                    continue;
                }

                // Regular word character.
                hasWord = true;
                word.Append(c);
                i++;
            }

            Flush();
            return tokens;
        }

        private static string ReadRedirect(string command, ref int i, bool windows)
        {
            // At '>' currently; caller consumed the leading char or fd.
            var op = new StringBuilder();
            if (i < command.Length && command[i] == '>')
            {
                op.Append('>');
                i++;
                if (i < command.Length && command[i] == '>')
                {
                    op.Append('>');
                    i++;
                }
            }

            // >&1 / >& 2: descriptor duplication, not a file target.
            if (i < command.Length && command[i] == '&')
            {
                var start = i;
                i++;
                while (i < command.Length && (char.IsDigit(command[i]) || command[i] == '-'))
                    i++;
                if (i > start + 1)
                    return ">&1"; // treated as a non-file redirect marker
            }

            return op.ToString();
        }
    }
}
