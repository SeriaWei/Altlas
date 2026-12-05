# Altlas

A general-purpose AI Agent CLI built on .NET 10, C#, and Microsoft Agent Framework.

## Features

- **File I/O** — Read, write, precise-edit (exact string / line range) files with automatic directory creation
- **Command Execution** — Run shell commands (PowerShell on Windows, bash on Unix)
- **Code Search** — Grep-like regex search and glob-based file discovery across file trees
- **Multi-Model** — Configure multiple models in `appsettings.json`, switch at runtime
- **Secret Safety** — `${VAR}` environment expansion plus a user-level `~/.altlas/auth.json`, so keys never need to be committed
- **OpenAI-Compatible** — Works with any OpenAI-compatible API (OpenAI, DeepSeek, local models, etc.)
- **Custom Headers** — Inject arbitrary HTTP headers per model (for proxies, auth, etc.)
- **Streaming Thinking** — Reasoning output is streamed to the console in real time
- **Session Compression** — Dual-history system: original history for display, compressed summary for LLM context
- **AGENTS.md** — Project-level instructions loaded automatically and injected as the agent's system prompt
- **Environment Awareness** — Auto-detects OS and shell (PowerShell vs bash), appended to the system prompt so the LLM never uses wrong-shell syntax
- **Extensible** — Tool registry pattern makes it easy to add new tools

## Quick Start

```bash
# Build
dotnet build

# Run
dotnet run --project Altlas.Cli
```

## Configuration

Edit `Altlas.Cli/appsettings.json`:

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
| `SupportsReasoningEffort` | `true` | Endpoint supports `reasoning_effort` parameter. |
| `MaxTokensField` | auto | `max_completion_tokens` (OpenAI new) or `max_tokens` (standard). |

### Thinking level maps (`ThinkingLevelMap`)

Different providers accept different effort values. Map Altlas levels to provider values per model:

```json
{
  "Id": "deepseek-ai/DeepSeek-V4.1-Flash-1017",
  "ThinkingLevelMap": {
    "minimal": "none",
    "low": "low",
    "medium": "medium",
    "high": "high",
    "xhigh": "max",
    "max": "max"
  }
}
```

Unmapped levels use the default Altlas mapping (`minimal`→Low, `medium`→Medium, `high`→High, `xhigh`/`max`→ExtraHigh).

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
| `ThinkingEffort` | Model | ❌ | Default thinking level: `minimal`/`low`/`medium`/`high`/`xhigh`/`max` |
| `ThinkingLevelMap` | Model | ❌ | Per-level map: Altlas level → provider value (e.g. `{"minimal": "none"}`) |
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
> model deepseek:deepseek-chat     # switch model
[Switched to model: deepseek-chat]

> model                            # list all available
[Available models: openai:gpt-4o, openai:gpt-4o-mini, deepseek:deepseek-chat]
```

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

### Runtime environment block (auto-appended)

After the AGENTS.md content, Altlas appends an auto-generated environment block so
the LLM knows which shell it is running in:

```
## Runtime Environment (auto-generated)

- OS: Microsoft Windows 11.0.22631 (X64)
- Shell: PowerShell
- Commands run in PowerShell. Use PowerShell syntax (Get-ChildItem, $env:VAR, |, -and, -not). Avoid bash syntax (ls, $VAR, &&, ;).
- .NET runtime: .NET 10.0.0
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

| Command | Description |
|---------|-------------|
| `help` | Show available commands |
| `history` | Show original conversation history |
| `clear` | Clear conversation history |
| `agents` | Reload instructions from AGENTS.md |
| `model [ref]` | Show or switch model (`provider:model`). Listing also shows each provider's key source |
| `thinking [lvl]` | Show or set thinking effort (off/minimal/low/medium/high/xhigh/max) |
| `exit` / `quit` | Exit Altlas |

## Agent Tools

| Tool | Description |
|------|-------------|
| `ReadFile` | Read file contents with line numbers; supports `offset`/`limit` for large files |
| `WriteFile` | Write content to a file (creates parent directories if needed) |
| `EditFile` | Replace an exact string in a file (`path`, `oldString`, `newString`, optional `replaceAll`) |
| `FilePatch` | Replace a 1-based inclusive line range (`path`, `startLine`, `endLine`, `newContent`) |
| `ExecuteCommand` | Run shell commands, returns stdout/stderr |
| `Grep` | Search file contents by regex; supports `include` glob, `-i`, `-C`, `-l` |
| `Glob` | Find files by glob pattern (`**`, `*`, `?`, `{a,b}`) |

## Project Structure

```
Altlas/
├── Altlas.Core/          # Agent engine, session management, config
│   ├── AgentEngine.cs         # Core agent loop (streaming, thinking effort, tool wiring)
│   ├── SessionManager.cs      # Dual-history compression
│   ├── ChatClientFactory.cs   # OpenAI-compatible client factory
│   ├── Configuration/
│   │   ├── ModelConfig.cs        # Provider/model config models
│   │   ├── SecretResolver.cs     # ${VAR} / ${VAR:-default} expansion
│   │   ├── UserAuthStore.cs      # ~/.altlas/auth.json loader
│   │   └── CredentialResolver.cs # Key precedence: literal → env → auth file
│   ├── AgentsMdLoader.cs      # AGENTS.md discovery & loading
│   ├── EnvironmentInfoBuilder.cs # OS/shell detection for the system prompt
│   ├── ThinkingRevealChatClient.cs # Streams reasoning content to the UI
│   ├── ToolCallLogger.cs      # Wraps tools, reports calls/results
│   ├── ToolResultFormatter.cs # IToolFormatter + ToolRegistration record
├── Altlas.Tools/         # Built-in tools
│   ├── ReadFileTool.cs
│   ├── WriteFileTool.cs
│   ├── EditFileTool.cs
│   ├── FilePatchTool.cs
│   ├── ExecuteCommandTool.cs
│   ├── GrepTool.cs
│   ├── GlobTool.cs
│   └── ToolRegistry.cs
├── Altlas.Cli/           # CLI entry point
│   ├── Program.cs
│   └── appsettings.json
└── Altlas.Tests/         # Unit tests (155 tests)
    ├── AgentEngineTests.cs
    ├── AgentsMdLoaderTests.cs
    ├── CredentialTests.cs
    ├── EnvironmentInfoBuilderTests.cs
    ├── ModelConfigTests.cs
    ├── SessionManagerTests.cs
    ├── ToolCallLoggerTests.cs
    ├── ToolFormatterTests.cs
    └── ToolTests.cs
```

## Adding Custom Tools

1. Create a tool class in `Altlas.Tools`:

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
