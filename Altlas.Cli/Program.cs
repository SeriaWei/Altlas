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

IChatClient chatClient = ChatClientFactory.CreateChatClient(providerConfig, modelEntry);
var engine = new AgentEngine(chatClient, session, tools);

// Apply the model's default thinking effort
engine.ThinkingEffort = modelEntry.ThinkingEffort;
engine.ThinkingLevelMap = modelEntry.ThinkingLevelMap;
engine.MaxTokens = modelEntry.MaxTokens;

// --- Interactive REPL ---
Console.WriteLine($"╔══════════════════════════════════════╗");
Console.WriteLine($"║         Altlas Agent v0.1.0          ║");
Console.WriteLine($"╠══════════════════════════════════════╣");
Console.WriteLine($"║ Model: {modelEntry.DisplayName,-24} ║");
Console.WriteLine($"║ Tools: ReadFile, WriteFile, EditFile,  ║");
Console.WriteLine($"║        FilePatch, ExecuteCommand, Grep ║");
Console.WriteLine($"╠══════════════════════════════════════╣");
Console.WriteLine($"║ Type 'help' for commands.            ║");
Console.WriteLine($"║ Type 'exit' or 'quit' to quit.       ║");
Console.WriteLine($"╚══════════════════════════════════════╝");
Console.WriteLine();

while (true)
{
    Console.Write("> ");
    var input = Console.ReadLine()?.Trim();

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
                engine = new AgentEngine(chatClient, session, tools);
                engine.ThinkingEffort = newModelEntry.ThinkingEffort;
                engine.ThinkingLevelMap = newModelEntry.ThinkingLevelMap;
                engine.MaxTokens = newModelEntry.MaxTokens;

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
        var response = await engine.RunAsync(input);
        Console.WriteLine(response);
        Console.WriteLine();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[ERROR] {ex.Message}");
        Console.WriteLine();
    }
}

Console.WriteLine("Goodbye!");

void PrintHelp()
{
    Console.WriteLine("""
        Commands:
          help            Show this help
          history         Show original conversation history
          clear           Clear conversation history
          model [ref]     Show or switch model (format: provider:model)
          thinking [lvl]  Show or set thinking effort (off/minimal/low/medium/high/xhigh/max)
          exit / quit     Exit Altlas

        Tools available to the agent:
          ReadFile        - Read file with line numbers (offset/limit)
          WriteFile       - Write content to a file
          EditFile        - Replace exact string in a file
          FilePatch       - Replace line range with new content
          ExecuteCommand  - Run shell commands
          Grep            - Search file contents by regex pattern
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
