# Altlas

A general-purpose AI Agent CLI built on .NET 10, C#, and Microsoft Agent Framework.

## Features

- **File I/O** — Read and write files with automatic directory creation
- **Command Execution** — Run shell commands (PowerShell on Windows, bash on Unix)
- **Code Search** — Grep-like regex search across file trees
- **Multi-Model** — Configure multiple models in `appsettings.json`, switch at runtime
- **OpenAI-Compatible** — Works with any OpenAI-compatible API (OpenAI, DeepSeek, local models, etc.)
- **Custom Headers** — Inject arbitrary HTTP headers per model (for proxies, auth, etc.)
- **Session Compression** — Dual-history system: original history for display, compressed summary for LLM context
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

## CLI Commands

| Command | Description |
|---------|-------------|
| `help` | Show available commands |
| `history` | Show original conversation history |
| `clear` | Clear conversation history |
| `model [ref]` | Show or switch model (`provider:model`) |
| `thinking [lvl]` | Show or set thinking effort (off/minimal/low/medium/high/xhigh/max) |
| `exit` / `quit` | Exit Altlas |

## Agent Tools

| Tool | Description |
|------|-------------|
| `ReadFile` | Read file contents |
| `WriteFile` | Write content to a file |
| `ExecuteCommand` | Run shell commands |
| `Grep` | Search file contents by regex pattern |

## Project Structure

```
Altlas/
├── Altlas.Core/          # Agent engine, session management, config
│   ├── AgentEngine.cs    # Core agent loop
│   ├── SessionManager.cs # Dual-history compression
│   ├── ChatClientFactory.cs # OpenAI client factory
│   └── Configuration/    # Config models
├── Altlas.Tools/         # Built-in tools
│   ├── ReadFileTool.cs
│   ├── WriteFileTool.cs
│   ├── ExecuteCommandTool.cs
│   ├── GrepTool.cs
│   └── ToolRegistry.cs
├── Altlas.Cli/           # CLI entry point
│   └── Program.cs
└── Altlas.Tests/         # Unit tests
    ├── ModelConfigTests.cs
    ├── SessionManagerTests.cs
    ├── AgentEngineTests.cs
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
