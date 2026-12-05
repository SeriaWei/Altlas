using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Tools;

// --- Load configuration ---
var config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .Build()
    .Get<AppConfig>() ?? throw new InvalidOperationException("Failed to load configuration.");

// --- Resolve credentials ---
// Expands ${VAR} references from the environment, then falls back to the
// user-level auth file (~/.altlas/auth.json) for any provider left unset.
var credentials = CredentialResolver.Resolve(config);
foreach (var warning in credentials.Warnings)
    Console.WriteLine($"[WARN] {warning}");
if (credentials.AuthStore.IsLoaded)
{
    Console.WriteLine($"[Auth] Loaded {credentials.AuthStore.Credentials.Count} credential(s) from {credentials.AuthStore.SourcePath}");
}

var resolved = config.ResolveModelWithProvider(config.DefaultModel)
    ?? throw new InvalidOperationException(
        $"Default model '{config.DefaultModel}' not found. Available: {string.Join(", ", config.GetAllModelRefs())}");

var modelEntry = resolved.Model;
var providerConfig = resolved.Provider;

// --- Create session, tools, and engine (recreated on model switch) ---
var session = new SessionManager(
    compressionThreshold: config.CompressionThreshold,
    maxContextTokens: modelEntry.EffectiveMaxContextTokens);

var tools = ToolRegistry.CreateTools(config.WorkingDirectory);

bool _thinkingActive = false;

IChatClient chatClient = ChatClientFactory.CreateChatClient(providerConfig, modelEntry);

// Load project-level instructions (AGENTS.md) plus the runtime environment block.
string instructions = ComposeInstructions();

var engine = CreateEngine();

// Loads AGENTS.md instructions and appends the runtime environment
// (OS, shell type) so the LLM knows which shell syntax to use.
string ComposeInstructions()
{
    var agentsMd = AgentsMdLoader.LoadInstructions(config.WorkingDirectory);
    var env = EnvironmentInfoBuilder.Build(config.WorkingDirectory);
    return string.IsNullOrEmpty(agentsMd) ? env : agentsMd + "\n\n" + env;
}

// Rebuilds the agent engine, preserving the current conversation session.
// Used at startup and when reloading instructions or switching models.
AgentEngine CreateEngine()
{
    var eng = new AgentEngine(
        chatClient,
        session,
        tools,
        onToolCall: ConsoleToolLine,
        onToolResult: ConsoleToolLine,
        onThinking: PrintThinkingChunk,
        instructions: instructions);

    eng.ThinkingEffort = modelEntry.ThinkingEffort;
    eng.ThinkingLevelMap = modelEntry.ThinkingLevelMap;
    eng.MaxTokens = modelEntry.MaxTokens;

    return eng;
}

// --- Interactive REPL ---
Console.WriteLine($"╔══════════════════════════════════════╗");
Console.WriteLine($"║         Altlas Agent v0.1.0          ║");
Console.WriteLine($"╠══════════════════════════════════════╣");
Console.WriteLine($"║ Model: {modelEntry.DisplayName,-24} ║");
Console.WriteLine($"║ Tools: ReadFile, WriteFile, EditFile,  ║");
Console.WriteLine($"║        FilePatch, ExecuteCommand, Grep  ║");
Console.WriteLine($"║        Glob                            ║");
Console.WriteLine($"╠══════════════════════════════════════╣");
Console.WriteLine($"║ Type 'help' for commands.            ║");
Console.WriteLine($"║ Type 'exit' or 'quit' to quit.       ║");
Console.WriteLine($"╚══════════════════════════════════════╝");
Console.WriteLine();

while (true)
{
    Console.Write("> ");
    var line = Console.ReadLine();

    // EOF (piped input, redirected stdin, Ctrl+Z): stop instead of spinning forever.
    if (line is null)
    {
        Console.WriteLine();
        break;
    }

    var input = line.Trim();

    if (string.IsNullOrEmpty(input)) continue;

    if (input.Equals("exit", StringComparison.OrdinalIgnoreCase) ||
        input.Equals("quit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    if (input.Equals("help", StringComparison.OrdinalIgnoreCase))
    {
        PrintHelp();
        continue;
    }

    if (input.Equals("history", StringComparison.OrdinalIgnoreCase))
    {
        PrintHistory();
        continue;
    }

    if (input.Equals("clear", StringComparison.OrdinalIgnoreCase))
    {
        session.Clear();
        Console.WriteLine("[Session cleared]");
        continue;
    }

    if (input.Equals("agents", StringComparison.OrdinalIgnoreCase))
    {
        // Reload instructions from AGENTS.md (e.g. after editing the file)
        var agentsMd = AgentsMdLoader.LoadInstructions(config.WorkingDirectory);
        instructions = ComposeInstructions();
        engine = CreateEngine();
        Console.WriteLine(agentsMd.Length == 0
            ? "[No AGENTS.md found — instructions now contain only the runtime environment]"
            : $"[Instructions reloaded from AGENTS.md ({agentsMd.Length} chars)]");
        continue;
    }

    if (input.Equals("model", StringComparison.OrdinalIgnoreCase))
    {
        var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            var newResolved = config.ResolveModelWithProvider(parts[1]);
            if (newResolved is { } sw)
            {
                var newModelEntry = sw.Model;
                var newProviderConfig = sw.Provider;

                // Preserve conversation history in a new session with the new model's context window
                var newSession = new SessionManager(
                    compressionThreshold: config.CompressionThreshold,
                    maxContextTokens: newModelEntry.EffectiveMaxContextTokens);
                foreach (var msg in session.OriginalHistory)
                {
                    if (msg.Role == ChatRole.User) newSession.AddUserMessage(msg.Text);
                    else if (msg.Role == ChatRole.Assistant) newSession.AddAssistantMessage(msg.Text);
                }

                chatClient = ChatClientFactory.CreateChatClient(newProviderConfig, newModelEntry);
                session = newSession;
                engine = CreateEngine();

                modelEntry = newModelEntry;
                providerConfig = newProviderConfig;
                Console.WriteLine($"[Switched to model: {newModelEntry.DisplayName}]");
                if (newModelEntry.ThinkingEffort != null)
                    Console.WriteLine($"[Thinking effort: {newModelEntry.ThinkingEffort}]");
            }
            else
            {
                Console.WriteLine($"[ERROR] Model '{parts[1]}' not found.");
            }
        }
        else
        {
            Console.WriteLine($"[Available models: {string.Join(", ", config.GetAllModelRefs())}]");
            foreach (var report in credentials.Reports)
            {
                var origin = report.Source switch
                {
                    ApiKeySource.Environment => $"env:${report.VariableName}",
                    ApiKeySource.UserAuth => "~/.altlas/auth.json",
                    ApiKeySource.AppSettings => "appsettings.json",
                    _ => "(none)",
                };
                Console.WriteLine($"  {report.ProviderId,-12} key: {origin}");
            }
        }
        continue;
    }

    if (input.Equals("thinking", StringComparison.OrdinalIgnoreCase))
    {
        var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            var level = parts[1].ToLowerInvariant();
            if (level is "off" or "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max")
            {
                engine.ThinkingEffort = level == "off" || level == "none" ? null : level;
                Console.WriteLine($"[Thinking effort: {(engine.ThinkingEffort ?? "off")}]");
            }
            else
            {
                Console.WriteLine($"[Invalid level. Use: off, minimal, low, medium, high, xhigh, max]");
            }
        }
        else
        {
            Console.WriteLine($"[Current thinking effort: {(engine.ThinkingEffort ?? "off")}]");
        }
        continue;
    }

    try
    {
        Console.WriteLine();
        var response = await engine.RunAsync(input);
        EndThinkingBlock();
        Console.WriteLine();
        Console.WriteLine(response);
        Console.WriteLine();
    }
    catch (Exception ex)
    {
        EndThinkingBlock();
        Console.WriteLine($"[ERROR] {ex.Message}");
        Console.WriteLine();
    }
}

Console.WriteLine("Goodbye!");

/// <summary>
/// Prints a tool call/result line in a muted style.
/// </summary>
void ConsoleToolLine(string line)
{
    Console.WriteLine($"  {line}");
}

/// <summary>
/// Prints a chunk of reasoning/thinking text emitted by the model.
/// </summary>
void PrintThinkingChunk(string chunk)
{
    if (!_thinkingActive)
    {
        _thinkingActive = true;
        Console.WriteLine("  ── Thinking ──");
    }
    // Use Write (not WriteLine) so chunks flow continuously.
    // The chunk content itself may contain newlines which are preserved.
    Console.Write($"\x1b[2m{chunk}\x1b[0m");
}

void EndThinkingBlock()
{
    if (_thinkingActive)
    {
        _thinkingActive = false;
        Console.WriteLine("  ── End Thinking ──");
    }
}

void PrintHelp()
{
    Console.WriteLine("""
        Commands:
          help            Show this help
          history         Show original conversation history
          clear           Clear conversation history
          agents          Reload instructions from AGENTS.md
          model [ref]     Show or switch model (format: provider:model)
                  Listing also shows where each provider's API key comes from
          thinking [lvl]  Show or set thinking effort (off/minimal/low/medium/high/xhigh/max)
          exit / quit     Exit Altlas

        Tools available to the agent:
          ReadFile        - Read file with line numbers (offset/limit)
          WriteFile       - Write content to a file
          EditFile        - Replace exact string in a file
          FilePatch       - Replace line range with new content
          ExecuteCommand  - Run shell commands
          Grep            - Search file contents by regex pattern
          Glob            - Find files by glob pattern (**, *, ?, {a,b})
        """);
}

void PrintHistory()
{
    Console.WriteLine("=== Original Conversation History ===");
    var i = 0;
    foreach (var msg in session.OriginalHistory)
    {
        Console.WriteLine($"[{i++}] {msg.Role}: {msg.Text[..Math.Min(msg.Text.Length, 200)]}");
    }
    Console.WriteLine("=== End of History ===");
    Console.WriteLine();
}
