# Altlas

A general-purpose AI Agent CLI built on .NET 10, C#, and Microsoft Agent Framework.

## Features

- **File I/O** — Read, write, precise-edit (exact string / line range) files with automatic directory creation
- **Command Execution** — Run shell commands (PowerShell on Windows, bash on Unix), with timeout and cancellation that never orphan a process
- **Background Commands** — Long-running work (builds, test suites, dev servers) runs detached and is polled by task id, so it never blocks the conversation
- **Code Search** — Grep-like regex search and glob-based file discovery across file trees
- **Multi-Model** — Configure multiple models in `appsettings.json`, switch at runtime
- **Secret Safety** — `${VAR}` environment expansion plus a user-level `~/.altlas/auth.json`, so keys never need to be committed
- **OpenAI-Compatible** — Works with any OpenAI-compatible API (OpenAI, DeepSeek, local models, etc.)
- **Custom Headers** — Inject arbitrary HTTP headers per model (for proxies, auth, etc.)
- **Streaming Answer + Thinking** — Both reasoning and the final answer stream to the console as they arrive
- **Formatted Console UI** — Spectre.Console panels and tables, incremental Markdown rendering, colored tool lines, idle spinner
- **No Confirmation Prompts** — Tools run straight away; `/undo` makes a turn reversible
- **Undo** — `/undo` restores the files a turn touched
- **Session Persistence** — Sessions are saved per workspace under `~/.altlas/sessions/<workspace>`; resume with `/resume` or `--continue`
- **Rich REPL** — Command history, Tab completion, Ctrl+C to interrupt a turn, status line, `/help`
- **Session Compression** — Checkpoint-based: the full original history is kept, an LLM summary covers older turns, and a safe turn-aligned tail is sent verbatim; the checkpoint survives save/load and model switches; `CompactionModel` in the config can route summaries to a cheaper model; `/context` shows usage
- **AGENTS.md** — Project-level instructions loaded automatically and injected as the agent's system prompt
- **Environment Awareness** — Auto-detects OS and shell (PowerShell vs bash), appended to the system prompt so the LLM never uses wrong-shell syntax
- **Extensible** — Tool registry pattern makes it easy to add new tools
- **Desktop GUI** — Avalonia 12 desktop client (`Altlas.Gui`) reusing the same engine via `Altlas.Host`: streaming Markdown chat, tool-call cards, session sidebar, model switching, diff view

## Quick Start

```bash
# Build
dotnet build

# Run
dotnet run --project Altlas.Cli

# Run the desktop GUI (Avalonia)
dotnet run --project Altlas.Gui

# One-shot (no REPL)
dotnet run --project Altlas.Cli -- -p "summarize README.md"

# Create a user-level configuration (~/.altlas/config.json)
dotnet run --project Altlas.Cli -- init
```

Run `altlas --help` for the full option list.

## Configuration

The configuration file is located in this order (first match wins):

1. `--config <path>`
2. `./appsettings.json` or `./altlas.json` in the current directory (`-c` changes it)
3. `~/.altlas/config.json` (user level, created by `altlas init`)
4. the `appsettings.json` shipped next to the executable

Edit the file that is actually loaded — `/config` inside Altlas prints its path.

```json
{
  "Providers": {
    "foundry": {
      "BaseUrl": "https://superpower-agents.openai.azure.com/openai/v1",
      "ApiKey": "sk-your-key",
      "Api": "openai-responses",
      "Models": [
        { "Id": "gpt-6-luna", "MaxContextTokens": 256000 }
      ]
    },
    "openai": {
      "BaseUrl": "https://api.openai.com/v1",
      "ApiKey": "sk-your-key",
      "Models": [
        { "Id": "gpt-4o", "MaxContextTokens": 128000 }
      ]
    }
  }
}
```

### Secrets: environment variables and the user auth file

Never commit a real API key. Altlas resolves each provider's key from three sources,
in this order (highest first):

1. **Literal key in `appsettings.json`** — works, but gets committed. Avoid.
2. **Environment variable** — write a placeholder in `appsettings.json`:

```json
{ "teleai": { "BaseUrl": "https://api-maas.teleai.com.cn/v1", "ApiKey": "${TELEAI_API_KEY}" } }
```

Then `export TELEAI_API_KEY=sk-...` (bash) or `$env:TELEAI_API_KEY="sk-..."` (PowerShell).

3. **User-level auth file** — `~/.altlas/auth.json` (`%USERPROFILE%\.altlas\auth.json` on Windows).
   Used automatically when the provider's key is unset or still a placeholder such as
   `YOUR_API_KEY_HERE`:

```json
{
  "modelscope": { "type": "api_key", "key": "ms-..." },
  "foundry":    { "type": "api_key", "key": "fo-..." },
  "sensenova":  { "type": "api_key", "key": "sk-..." },
  "teleai":     { "type": "api_key", "key": "sk-..." }
}
```

Keys are matched against the provider id from `appsettings.json`, case-insensitively.
The file lives outside the repo, so it is never committed.

| Auth file detail | Behavior |
|---|---|
| `type` | Only `api_key` is supported; anything else is skipped with a `[WARN]` |
| Empty `key` | Skipped with a `[WARN]` |
| `${VAR}` in `key` | Expanded from the environment, same syntax as above |
| Missing file | Not an error — providers fall back to `appsettings.json` alone |
| Malformed JSON | `[WARN]` and an empty store; startup continues |
| Location override | Set `ALTLAS_AUTH_PATH` to point at a different file |

Expansion also applies to `BaseUrl` and to provider/model `Headers`, and supports a
fallback form: `"${MY_KEY:-default}"`.

Run `model` (with no argument) to see where each provider's key came from:

```
> model
[Available models: foundry:gpt-6-luna, teleai:Xing4.1-Preview]
  foundry      key: ~/.altlas/auth.json
  teleai       key: env:$TELEAI_API_KEY
```

### API types

| `Api` value | SDK path | Used by |
|---|---|---|
| `openai-completions` (default) | `GetChatClient()` → Chat Completions | Most OpenAI-compatible endpoints |
| `openai-responses` | `GetResponsesClient()` → Responses API | Azure AI Foundry, newer OpenAI endpoints |

### Compatibility overrides (`Compat`)

Some OpenAI-compatible endpoints deviate from the standard. Use `Compat` on the provider:

```json
{
  "Providers": {
    "modelscope": {
      "BaseUrl": "https://api-inference.modelscope.cn/v1",
      "Compat": {
        "SupportsDeveloperRole": false
      }
    }
  }
}
```

| Field | Default | Description |
|---|---|---|
| `SupportsDeveloperRole` | `true` | Endpoint accepts the `developer` role (reasoning models' system prompts). Note: Microsoft's SDK auto-detects from URL; flag stored for documentation. |
| `MaxTokensField` | auto | `max_completion_tokens` (OpenAI new) or `max_tokens` (standard). |

### Supported effort levels (`SupportsReasoningEffort`)

Declare the effort levels a model accepts. The value is sent to the API verbatim, so
no per-level mapping is needed:

```json
{
  "Id": "deepseek-ai/DeepSeek-V4.1-Flash-1017",
  "ThinkingEffort": "high",
  "SupportsReasoningEffort": ["off", "low", "high", "max"]
}
```

`/thinking` only accepts levels from this list, and Tab completion offers the same.
When omitted (or empty), the built-in levels are used:
`off`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`.

Levels map to the SDK enum as: `off`/`none`→None, `minimal`/`low`→Low, `medium`→Medium,
`high`→High, `xhigh`/`max`→ExtraHigh.

### Provider / Model separation

Connection settings (`BaseUrl`, `ApiKey`, `Headers`) are configured **once per provider**.
Models under the same provider only need their `Id` — no duplication.

| Field | Level | Required | Description |
|---|---|---|---|
| `BaseUrl` | Provider | ✅ | OpenAI-compatible endpoint (ends with `/v1`) |
| `ApiKey` | Provider | ✅ | API key (local servers like Ollama accept anything) |
| `Api` | Provider | ❌ | `openai-responses` for the Responses API, `openai-completions` (default) for Chat Completions |
| `Headers` | Provider | ❌ | Default headers for all models in this provider |
| `Id` | Model | ✅ | Model ID sent to the API |
| `Name` | Model | ❌ | Display name (defaults to `Id`) |
| `MaxContextTokens` | Model | ❌ | Context window for compression threshold (defaults to 128000) |
| `Reasoning` | Model | ❌ | Whether the model supports reasoning/thinking |
| `ThinkingEffort` | Model | ❌ | Default thinking level (must be listed in `SupportsReasoningEffort`) |
| `SupportsReasoningEffort` | Model | ❌ | Effort levels the model accepts, e.g. `["off", "low", "high", "max"]` (built-in levels when omitted) |
| `MaxTokens` | Model | ❌ | Max output tokens (provider default if omitted) |
| `Compat` | Provider | ❌ | Endpoint compatibility overrides |
| `Headers` | Model | ❌ | Per-model header overrides |

### Supported providers

| Provider | BaseUrl | Models |
|---|---|---|
| OpenAI | `https://api.openai.com/v1` | gpt-4o, gpt-4o-mini, o1... |
| DeepSeek | `https://api.deepseek.com/v1` | deepseek-chat, deepseek-reasoner |
| GLM (智谱) | `https://open.bigmodel.cn/api/paas/v4` | glm-4, glm-4-flash |
| Ollama (local) | `http://localhost:11434/v1` | qwen2.5-coder:7b, llama3:8b... |
| vLLM (local) | `http://localhost:8000/v1` | any served model |

### Model reference format

- `provider:model` — explicit: `openai:gpt-4o`
- `model` — bare ID, auto-searched across providers: `gpt-4o`

### Runtime switching

```
> /model deepseek:deepseek-chat     # switch model
[Switched to model: deepseek-chat]

> /model                            # list all available
[Available models: openai:gpt-4o, openai:gpt-4o-mini, deepseek:deepseek-chat]
```

A model switch writes `DefaultModel` back to the loaded config file, and `/thinking`
writes the level to that model's `ThinkingEffort`, so both survive a restart. If the
file cannot be written (for example, the installed defaults next to the executable),
the change still applies for the current run and a warning is printed.

## AGENTS.md

Altlas reads project-level instructions from `AGENTS.md` files and injects them as the
agent's system prompt — the same convention used by Claude Code, Codex CLI, and other
agentic tools.

**Discovery:** starting from `WorkingDirectory` (in `appsettings.json`), Altlas walks up the
directory tree to the drive root and collects every `AGENTS.md` it finds. Files closer to
the working directory are appended last, so nested instructions override ancestor ones.

```
C:\Projects\my-app\AGENTS.md          ← loaded first
C:\Projects\my-app\src\AGENTS.md       ← loaded last (takes precedence)
```

- Empty directories or missing files are silently skipped (no system prompt is added).
- Single file limit: 32 KB; total instructions limit: 64 KB (oversized files are truncated).
- Instructions are loaded at startup and re-applied when switching models.
- Use the `agents` command to reload after editing the file (no restart needed).

### Environment block (auto-appended)

After the AGENTS.md content, Altlas appends an auto-generated environment block so
the LLM knows which shell it is running in:

```
## Environment

- OS: Microsoft Windows 11.0.22631 (X64)
- Shell: PowerShell
- Working directory: C:\Projects\my-app
```

This prevents the LLM from using bash syntax on Windows (or vice versa) when invoking
the ExecuteCommand tool.

Example `AGENTS.md`:

```markdown
# My Project Conventions

- Use C# nullable reference types everywhere.
- Prefer `Microsoft.Extensions.AI` abstractions over vendor SDKs.
- Tests live in Altlas.Tests — run them with `dotnet test` before committing.
```

## CLI Commands

Every command works with or without a leading slash (`/model` and `model` are the same).

| Command | Aliases | Description |
|---------|---------|-------------|
| `/help` | `?`, `commands` | Show commands and keyboard shortcuts |
| `/history` | `hist` | Show the conversation history as a table |
| `/clear` | `reset`, `new` | Clear the conversation |
| `/model [ref]` | `m` | List models (with each provider's key source) or switch (`provider:model`); the choice is saved to the config file |
| `/thinking [lvl]` | `think`, `t` | Show or set reasoning effort (levels come from the model's `SupportsReasoningEffort`); the level is saved to the config file |
| `/agents` | `instructions` | Reload AGENTS.md without restarting |
| `/subagents` | `sub`, `sa` | List background subagent tasks (state, agent, elapsed) |
| `/commands` | `cmds`, `bg` | List background commands (state, elapsed) |
| `/context` | `ctx` | Token usage, budget, compression state |
| `/compact [focus]` | `compress` | Compress the conversation now (optional focus for the summary); the checkpoint is saved immediately |
| `/tools` | `tool` | List the tools available to the agent |
| `/undo` | `revert` | Restore the files changed in the last turn |
| `/save [id]` | `persist` | Save the session |
| `/resume [id]` | `load`, `open` | List saved sessions or resume one |
| `/sessions` | `ls` | List saved sessions |
| `/config` | `settings` | Show config path, working directory, key sources |
| `/exit` | `quit`, `q`, `bye` | Exit |

Anything that is not a command is sent to the model. A trailing `\` continues the line,
so multi-line prompts stay on one visual row.

### Live background indicator

While a background subagent or background command is running, the prompt line carries a
live indicator that updates on its own:

```
❯ refactor the parser                              ⏳ sub:1 ﾷ cmd:2 ﾷ 3m12s
```

It shows how many subagents (`sub:N`) and commands (`cmd:N`) are still running plus the
longest elapsed time, so it is clear at a glance that work is in progress and how long
it has been going. The indicator disappears when everything finishes. `/subagents` and
`/commands` list the details (state, elapsed, task text) of everything tracked.

### Keyboard

| Key | Action |
|-----|--------|
| `Enter` | Submit |
| `↑` / `↓` | Recall history (`~/.altlas/history`) |
| `Tab` | Complete commands, model references, session ids |
| `Ctrl+C` | Interrupt the running turn (press twice to leave) |
| `Ctrl+D` | End of input |
| `Ctrl+L` | Clear the screen |
| `Ctrl+U` / `Ctrl+K` / `Ctrl+W` | Delete to start / to end / previous word |
| `←` / `→` / `Home` / `End` | Move the cursor |

### Command line options

```
altlas [options] [prompt]
altlas init [--force] [path]

  -m, --model <ref>      Model to use (provider:model)
  -c, --cwd <dir>        Working directory for file tools
  -p, --prompt <text>    Run a single turn and exit
      --resume <id>      Resume a saved session
      --continue         Resume the most recent session
      --quiet            Suppress the banner and credential warnings
      --no-thinking      Disable reasoning output
      --no-color         Disable ANSI colors
      --config <path>    Use a specific configuration file
  -h, --help             Show help
  -v, --version          Show the version
```

Exit codes: `0` success, `1` error, `2` bad usage, `130` cancelled.

Colours and glyphs are auto-detected: redirected output, `NO_COLOR`, `TERM=dumb` and CI
produce clean plain text. `FORCE_COLOR` re-enables colour when piping.

### Environment variables

| Variable | Effect |
|---|---|
| `NO_COLOR` / `ALTLAS_NO_COLOR` | Disable ANSI colours |
| `FORCE_COLOR` | Force colours even when output is redirected |
| `ALTLAS_NO_UNICODE` | Use ASCII glyphs (`>` instead of `❯`, `*` instead of `•`) — use this if your font renders the arrows badly |
| `ALTLAS_HOME` | Relocate `~/.altlas` (auth, config, history, sessions) |
| `TERM=dumb` | Treat the console as non-decorating |

## No Confirmation Prompts

Tools run immediately — file writes, edits and shell commands are never gated behind a
prompt, in interactive or piped runs alike.

What keeps a run safe instead:

- Every file a mutating tool touches is snapshotted **before** it changes.
- `/undo` restores the files from the last turn (up to 10 turns, 4 MB per turn).
- `ExecuteCommand` kills its whole process tree on timeout or Ctrl+C.
- Background commands keep running across turns, but Altlas kills them when it exits.
- Tool lines show exactly what ran and what came back, so you can audit after the fact.

```
→ ExecuteCommand command=dotnet test
✓ ExecuteCommand: [ExitCode: 0] 42 passed  (11.3s)
→ WriteFile content=<1.2 KB>, path=src/a.cs
✓ WriteFile
→ StartBackgroundCommand command=dotnet run --project Altlas.Ui
✓ StartBackgroundCommand: [Started: cmd-001 | pid 8124] dotnet run --project Altlas.Ui
→ GetBackgroundCommandOutput id=cmd-001, waitSeconds=30
✓ GetBackgroundCommandOutput: [Task: cmd-001 | exit 0 | elapsed: 12.4s] Now listening on localhost:5000
```

> Because nothing asks, a piped run (`altlas -p "..."`) can modify your workspace.
> Point `-c` at a scratch directory when running unattended.

## Sessions

Sessions are stored as JSONL under `~/.altlas/sessions/<workspace>/` (override with `ALTLAS_HOME`), where `<workspace>` is the working directory with every character that is illegal in a directory name replaced by `-` — for example `D:\Projects\Altlas` becomes `D--Projects-Altlas`. Sessions from different workspaces are kept apart, so `/sessions`, `/resume`, and `--continue` only ever see the current workspace's conversations. They are saved automatically on exit and can be saved explicitly with `/save`.

Besides the model history, each session stores the display transcript captured while the turn ran (thinking blocks, tool cards, timings, and outcomes), so `/resume` replays the conversation the way it appeared live. Older sessions that only have flattened text are shown as plain messages.

```
> /sessions
╭────────────────────┬─────────────────┬──────────┬──────────────────────╮
│ Id                 │ Updated         │ Messages │ First prompt         │
├────────────────────┼─────────────────┼──────────┼──────────────────────┤
│ 20261205-1438-4cd5 │ 2026-12-05 14:38│ 2        │ Reply with exactly…  │
╰────────────────────┴─────────────────┴──────────┴──────────────────────╯
```

Resume with `/resume <id>` inside Altlas, `--resume <id>`, or `--continue` for the newest.

## Agent Tools

| Tool | Description |
|------|-------------|
| `ReadFile` | Read file contents with line numbers; supports `offset`/`limit` for large files |
| `WriteFile` | Write content to a file (creates parent directories if needed) |
| `EditFile` | Replace an exact string in a file (`path`, `oldString`, `newString`, optional `replaceAll`) |
| `FilePatch` | Replace a 1-based inclusive line range (`path`, `startLine`, `endLine`, `newContent`) |
| `ExecuteCommand` | Run shell commands; `timeoutSeconds` (default 60) |
| `StartBackgroundCommand` | Start a command detached from the turn; returns a task id immediately |
| `GetBackgroundCommandOutput` | Read a task's state and stdout/stderr; `tail` and `waitSeconds` narrow/block |
| `ListBackgroundCommands` | List tracked tasks, newest first, with state and elapsed time |
| `KillBackgroundCommand` | Terminate a running task's whole process tree |
| `CleanupBackgroundCommands` | Forget finished tasks; running ones are untouched |
| `Grep` | Search file contents by regex; supports `include` glob, `-i`, `-C`, `-l` |
| `Glob` | Find files by glob pattern (`**`, `*`, `?`, `{a,b}`) |

## Project Structure

```
Altlas/
├── Altlas.Core/          # Agent engine, session management, config
│   ├── AgentEngine.cs         # Agent loop: streaming answer + thinking, cancellation, TurnResult
│   ├── SessionManager.cs      # Dual-history compression, token estimate, tool-call history
│   ├── SessionStore.cs        # Per-workspace session persistence (JSONL)
│   ├── FileSnapshotStore.cs   # Pre-change snapshots backing /undo
│   ├── ToolGuard.cs           # Snapshots + observer notification per tool call
│   ├── ToolPolicy.cs          # Which tools mutate files, path extraction
│   ├── ToolArguments.cs       # Reads AIFunctionArguments (values arrive as JsonElement)
│   ├── ToolCallLogger.cs      # Wraps tools, reports calls/results
│   ├── ChatClientFactory.cs   # OpenAI-compatible client factory
│   ├── Configuration/
│   │   ├── ModelConfig.cs        # Provider/model config models
│   │   ├── SecretResolver.cs     # ${VAR} / ${VAR:-default} expansion
│   │   ├── UserAuthStore.cs      # ~/.altlas/auth.json loader
│   │   └── CredentialResolver.cs # Key precedence: literal → env → auth file
│   ├── AgentsMdLoader.cs      # AGENTS.md discovery & loading
│   ├── EnvironmentInfoBuilder.cs # OS/shell detection for the system prompt
│   ├── ThinkingRevealChatClient.cs # Streams reasoning content to the UI
│   └── ToolResultFormatter.cs # IToolFormatter + ToolRegistration record
├── Altlas.Tools/         # Built-in tools
│   ├── ReadFileTool.cs
│   ├── WriteFileTool.cs
│   ├── EditFileTool.cs
│   ├── FilePatchTool.cs
│   ├── ExecuteCommandTool.cs  # EncodedCommand on Windows; kills the tree on timeout
│   ├── BackgroundCommandTool.cs  # Tool surface: start / poll / list / kill / cleanup
│   ├── BackgroundCommandManager.cs # Process lifetime, output pumping, tree-kill
│   ├── GrepTool.cs
│   ├── GlobTool.cs
│   └── ToolRegistry.cs
├── Altlas.Ui/            # Presentation layer (Spectre.Console)
│   ├── ConsoleCapabilities.cs # ANSI / Unicode / interactivity detection, UTF-8 + VT setup
│   ├── IRenderer.cs           # UI contract used by the REPL
│   ├── SpectreRenderer.cs     # Panels, tables, rules, spinner, streaming output
│   ├── MarkdownStreamRenderer.cs # Incremental Markdown → styled lines
│   ├── LineEditor.cs          # History, Tab completion, editing keys
│   ├── HistoryStore.cs        # ~/.altlas/history
│   └── Theme.cs               # Glyphs (ASCII fallback) and ANSI helpers
├── Altlas.Cli/           # CLI entry point
│   ├── Program.cs             # Argument parsing, startup, one-shot mode, `init`
│   ├── CliOptions.cs          # Option parsing
│   ├── AgentRuntime.cs        # (moved to Altlas.Host)
│   ├── Repl.cs                # Loop, commands, status line, Ctrl+C
│   ├── CommandRegistry.cs     # Commands, aliases, typo suggestions
│   └── ToolPresentation.cs    # Renderer bridge for tool traffic
│   └── appsettings.json
├── Altlas.Host/          # Headless engine host (class library)
│   ├── AgentRuntime.cs        # Model/session/engine state, rebuilt on switch
│   ├── ModelManager.cs        # Provider/model selection
│   ├── ConfigLocator.cs       # Config resolution order + template
│   └── SubagentFactory.cs     # Background subagent construction
├── Altlas.Gui/           # Desktop GUI (Avalonia 12 + CommunityToolkit.Mvvm)
│   ├── Models/                # ChatItem hierarchy: User / Assistant / Thinking / ToolCall / System
│   ├── Services/
│   │   └── AgentSessionService.cs  # Main-thread-safe facade over AgentRuntime (events)
│   ├── ViewModels/
│   │   ├── MainViewModel.cs        # Chat flow, sessions, models, background tasks, diff
│   │   └── ChatItemCollection.cs
│   ├── Views/
│   │   ├── MainWindow.axaml/.cs
│   │   └── (chat bubbles, tool cards, input bar)
│   ├── Behaviors/ Converters/ Styles/
│   └── Altlas.Gui.csproj
└── Altlas.Tests/         # Unit tests (322 tests)
    ├── AgentEngineTests.cs
    ├── AgentStreamingTests.cs
    ├── AgentsMdLoaderTests.cs
    ├── BackgroundCommandTests.cs
    ├── CliTests.cs
    ├── CredentialTests.cs
    ├── EnvironmentInfoBuilderTests.cs
    ├── LineEditorTests.cs
    ├── MarkdownStreamRendererTests.cs
    ├── ModelConfigTests.cs
    ├── RendererTests.cs
    ├── SessionManagerTests.cs
    ├── SessionStoreTests.cs
    ├── ToolArgumentsTests.cs
    ├── ToolCallLoggerTests.cs
    ├── ToolFormatterTests.cs
    ├── ToolGuardTests.cs
    └── ToolTests.cs
```
```csharp
namespace Altlas.Tools;

public sealed class MyCustomTool
{
    public Task<string> DoSomething(string input)
    {
        return Task.FromResult($"Result: {input}");
    }
}
```

2. Register it in `ToolRegistry.CreateTools()`:

```csharp
var myTool = AIFunctionFactory.Create(
    typeof(MyCustomTool).GetMethod(nameof(MyCustomTool.DoSomething))!,
    new MyCustomTool(),
    name: "MyCustomTool",
    description: "Does something useful.");
```

## Running Tests

```bash
dotnet test
```

376 tests cover the engine, tools, configuration, session persistence, compaction,
the renderer, Markdown streaming, the line editor, snapshots and CLI parsing.

See `docs/ux-research-and-plan.md` for the UX audit that motivated these changes.
