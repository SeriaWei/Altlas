# Configuration reference

Altlas uses a main JSON config file for providers and agent settings, plus separate MCP
configuration files. This document covers the main config and the standalone MCP files;
main-config settings map to `AppConfig` in `src/Altlas.Core/Configuration/ModelConfig.cs`.

## Locating the file

First match wins:

1. `--config <path>` (CLI flag)
2. `./appsettings.json` or `./altlas.json` in the current directory (`-c` changes it)
3. `~/.altlas/config.json` (user level, written by `altlas init`)
4. the `appsettings.json` shipped next to the executable

Edit the file that is actually loaded — `/config` inside Altlas prints its path.
`altlas init [--force]` writes a starter template (including a `Subagents` section). MCP
servers are loaded separately from `~/.altlas/mcp.json` and the project root's `.mcp.json`;
they are never configured in the main config file.

## Top-level keys

| Key | Type | Default | Description |
|---|---|---|---|
| `Providers` | object | `{}` | Named providers, each with connection settings and a `Models` list |
| `DefaultModel` | string | `""` | Model reference for the main session, `"provider:model"` or bare `"model"` |
| `CompressionThreshold` | number | `0.7` | Context usage ratio (0–1) that triggers compaction |
| `CompactionModel` | string? | null | Cheaper model used for compaction summaries; null = active model |
| `RateLimitMaxRetries` | number | `5` | Retries after the initial attempt when a provider answers HTTP 429 or the model gives an empty reply after tool results; `0` disables both |
| `RateLimitBaseDelaySeconds` | number | `5` | Seconds to wait before the first retry; the wait doubles each retry (5s, 10s, 20s, …) |
| `WorkingDirectory` | string | `.` | Base directory for file/shell tools and AGENTS.md discovery |
| `Subagents` | array | `[]` | Named subagent definitions (see below) |

Complete example:

```json
{
  "Providers": {
    "foundry": {
      "BaseUrl": "https://superpower-agents.openai.azure.com/openai/v1",
      "ApiKey": "${FOUNDRY_API_KEY}",
      "Api": "openai-responses",
      "Models": [
        { "Id": "gpt-6-luna", "MaxContextTokens": 256000 }
      ]
    },
    "openai": {
      "BaseUrl": "https://api.openai.com/v1",
      "ApiKey": "${OPENAI_API_KEY}",
      "Models": [
        { "Id": "gpt-4o", "MaxContextTokens": 128000 }
      ]
    }
  },
  "DefaultModel": "openai:gpt-4o",
  "CompressionThreshold": 0.7,
  "CompactionModel": "deepseek:deepseek-chat",
  "RateLimitMaxRetries": 5,
  "RateLimitBaseDelaySeconds": 5,
  "WorkingDirectory": ".",
  "Subagents": [
    {
      "Name": "general-purpose",
      "Description": "A general-purpose subagent for self-contained tasks.",
      "MaxTurns": 100,
      "TimeoutSeconds": 600,
      "MaxResultChars": 16000
    }
  ]
}
```

## Rate-limit retries (HTTP 429)

Providers answer `429` when a quota or rate limit is hit (`quota_exceeded_error`, and
similar). Altlas does not surface that immediately: `RetryingChatClient` wraps every chat
client and waits it out with exponential backoff, honouring a `Retry-After` header when the
provider sends one. Each wait is capped at five minutes so a large `Retry-After` cannot stall
a turn forever.

Every retry is announced before the wait starts. In the CLI the notice lives on one
line and ticks down the remaining seconds ("retry 2/5 in 10s" → "… in 9s" → …), so a
slow provider never looks frozen; the GUI shows the same notice as a transcript line:

```
⚠ Rate limited (HTTP 429) — retry 2/5 in 10s: quota_exceeded_error: 8
```

Tune the behaviour with `RateLimitMaxRetries` and `RateLimitBaseDelaySeconds` (defaults 5 and
5 seconds, giving waits of 5s, 10s, 20s, 40s, 80s). Retries in a running subagent are announced
the same way. A 429 that arrives after the model has already streamed part of its answer is
**not** retried, because replaying the request would duplicate the output.

### Empty replies after tool results

Sometimes the model answers the results of tool calls with nothing: no text and no tool call.
That reply would end the turn silently, so Altlas resends the same request after the same
backoff and shows the same countdown, with the wording "Empty reply after tool results — retry
1/5 in 5s". The retry count and base delay are the `RateLimitMaxRetries` and
`RateLimitBaseDelaySeconds` settings above, and `RateLimitMaxRetries: 0` disables both kinds
of retry. Each kind has its own budget. If every resend is also empty, the turn ends with the
usual "stopped after N tool call(s) without a reply" notice.

## Provider / model fields

Connection settings (`BaseUrl`, `ApiKey`, `Headers`) are declared **once per provider**;
models under the same provider only need their `Id`.

| Field | Level | Required | Description |
|---|---|---|---|
| `BaseUrl` | Provider | ✅ | OpenAI-compatible endpoint (ends with `/v1`) |
| `ApiKey` | Provider | ✅ | API key. Supports `"${ENV_VAR}"` expansion and placeholders (see Secrets) |
| `Api` | Provider | ❌ | `"openai-responses"` (Responses API) or `"openai-completions"` (default) |
| `Headers` | Provider | ❌ | Default headers for all models in the provider |
| `Compat` | Provider | ❌ | Endpoint compatibility overrides (`SupportsDeveloperRole`, `MaxTokensField`, `ReasoningFields`) |
| `Id` | Model | ✅ | Model ID sent to the API |
| `Name` | Model | ❌ | Display name (defaults to `Id`) |
| `MaxContextTokens` | Model | ❌ | Context window for compression threshold (defaults to 128000) |
| `Reasoning` | Model | ❌ | Whether the model supports reasoning/thinking |
| `ThinkingEffort` | Model | ❌ | Default thinking level (must appear in `SupportsReasoningEffort`) |
| `SupportsReasoningEffort` | Model | ❌ | Effort levels accepted, e.g. `["off","low","high","max"]`; built-in levels when omitted |
| `MaxTokens` | Model | ❌ | Max output tokens (provider default if omitted) |
| `Headers` | Model | ❌ | Per-model header overrides |

Model references use `"provider:model"` (explicit) or a bare `"model"` (auto-searched
across providers). `/model` lists all available references at runtime.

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
| `ReasoningFields` | built-in | Extra assistant-message field names that carry thinking text. Built-in defaults: `reasoning` (SenseNova), `thinking` (Ollama). Only needed for other names, e.g. `"ReasoningFields": ["thought"]`. |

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

### Supported providers

| Provider | BaseUrl | Models |
|---|---|---|
| OpenAI | `https://api.openai.com/v1` | gpt-4o, gpt-4o-mini, o1... |
| DeepSeek | `https://api.deepseek.com/v1` | deepseek-chat, deepseek-reasoner |
| GLM (智谱) | `https://open.bigmodel.cn/api/paas/v4` | glm-4, glm-4-flash |
| Ollama (local) | `http://localhost:11434/v1` | qwen2.5-coder:7b, llama3:8b... |
| vLLM (local) | `http://localhost:8000/v1` | any served model |

Any OpenAI-compatible endpoint works — add your own provider entry.

### Secrets

Never commit a real key. Resolution order (highest first):

1. Literal key in the config file — works, but gets committed. Avoid.
2. Environment variable — write `"${TELEAI_API_KEY}"` in the config, export the variable.
3. User-level auth file `~/.altlas/auth.json` (provider id → `{ "type": "api_key", "key": "…" }`),
   used automatically when the key is unset or still a placeholder such as `YOUR_API_KEY_HERE`.
   Override its path with `ALTLAS_AUTH_PATH`.

Expansion (`${VAR}`, `${VAR:-default}`) also applies to `BaseUrl` and headers.
Run `model` (no argument) to see where each provider's key came from.

## Local MCP servers

MCP servers are configured separately from the main `config.json`:

- `~/.altlas/mcp.json` applies to all projects for this user.
- `<project-root>/.mcp.json` applies to the project. The project root is the runtime working
  directory (`WorkingDirectory`, or the directory selected with `--cwd`).

Both files are optional. Global servers load first; project entries with a matching name replace
the entire global server entry. Altlas loads the files, starts the servers and discovers tools
in the background. You can use built-in tools immediately. Each server's tools become available
to new turns and newly started subagents as soon as discovery succeeds. An in-progress turn
keeps the tools it started with. Malformed files and failed connections are logged and skipped.
Shutdown cancels pending discovery and closes connections. Only local stdio servers are supported; remote
HTTP/SSE transports are not configured here.

Each file uses an `mcpServers` object keyed by a descriptive server name. Example
`~/.altlas/mcp.json` (the project file has the same shape):

```json
{
  "mcpServers": {
    "github": {
      "command": "npx",
      "args": ["-y", "@modelcontextprotocol/server-github"],
      "env": { "GITHUB_PERSONAL_ACCESS_TOKEN": "${GITHUB_TOKEN}" },
      "allowedTools": ["search_repositories", "get_file_contents"],
      "startupTimeoutSeconds": 30
    }
  }
}
```

| Field | Type | Default | Description |
|---|---|---|---|
| `enabled` | bool | `true` | Set false to skip a configured server |
| `command` | string | `""` | Executable to launch (required for a connection) |
| `args` | string[] | `[]` | Arguments passed to the executable |
| `startupTimeoutSeconds` | int | `30` | Limit in seconds for starting the process and discovering tools; clamped to 1–3600 |
| `env` | object | `{}` | Additional/overriding child-process environment variables |
| `workingDirectory` | string? | runtime working directory | Process working directory; relative paths resolve from the runtime working directory |
| `allowedTools` | string[]? | null | Server-side tool-name allowlist; null or empty exposes all discovered tools |

Property names are case-insensitive. Environment placeholders such as `"${GITHUB_TOKEN}"` expand
in the command, arguments, and `env` values. An unresolved variable causes that server to be
skipped. Put secret placeholders in `env` and supply their values through the process environment,
not as literal secrets in a project file.

MCP tools are exposed as `mcp_<server>_<tool>` names (characters other than ASCII letters, digits,
`_`, and `-` are replaced with `_`, and names are capped at 64 characters). Calls use Altlas's
normal tool execution and logging pipeline. Use `/tools` in the CLI to list all available tools,
including successfully loaded MCP tools and their source server. Subagents can use MCP tools too;
when a subagent has an `AllowedTools` list in the main `config.json`, include the full
model-facing tool name there, e.g. `"mcp_github_search_repositories"`.

## Subagents

Background subagents let the main agent delegate self-contained tasks that run
asynchronously without blocking the conversation. Results are pushed back as system
notifications — the agent never polls. Each definition in the `Subagents` array is a
named specialist the main agent can delegate to via the `StartSubagent` tool.

### Definition fields

| Field | Type | Default | Description |
|---|---|---|---|
| `Name` | string | — | Unique name the agent uses to select this subagent |
| `Description` | string | `""` | One-liner describing what it is good at; injected into the main agent's system prompt so it can choose |
| `Instructions` | string | `""` | System instructions, appended after the shared environment block |
| `Model` | string? | null | Model reference for this subagent; null = inherit the main session's model |
| `AllowedTools` | string[]? | null | Tool whitelist; null = all tools (subagent control tools are always excluded) |
| `MaxTurns` | int | `100` | Max agent turns (LLM round trips) per run, steering turns included |
| `TimeoutSeconds` | int | `600` | Wall-clock limit per run; 0 or negative disables the timeout |
| `MaxResultChars` | int | `16000` | Result truncation length, cut at a text-element boundary |

### Example

```json
{
  "Subagents": [
    {
      "Name": "general-purpose",
      "Description": "A general-purpose subagent for self-contained tasks.",
      "Instructions": "You are a subagent. Complete the given task using the available tools. Return a concise final answer when done.",
      "MaxTurns": 100,
      "TimeoutSeconds": 600,
      "MaxResultChars": 16000
    },
    {
      "Name": "explorer",
      "Description": "Explores a codebase and reports findings.",
      "Instructions": "You are a read-only explorer. Report concise findings with file paths and line numbers.",
      "AllowedTools": ["ReadFile", "ListDirectory", "Grep", "Glob", "WebFetch"],
      "MaxTurns": 100
    },
    {
      "Name": "fast-worker",
      "Description": "Cheap fast subagent for mechanical tasks.",
      "Model": "deepseek:deepseek-chat",
      "MaxTurns": 100
    }
  ]
}
```

Unknown subagent names passed to `StartSubagent` fall back to the built-in
general-purpose definition with a warning; an empty `Subagents` array uses that
fallback too.

### Model priority

A run's model is resolved with three-level priority:

1. **Per-run override** — the `model` argument of `StartSubagent` (highest priority)
2. **Definition's `Model`** — configured per subagent
3. **Main session's model** — `DefaultModel`

```
StartSubagent(task, agent: "fast-worker")            → definition model ("deepseek:deepseek-chat")
StartSubagent(task, agent: "fast-worker",
             model: "openai:gpt-4o")                → "openai:gpt-4o" for this run only
StartSubagent(task)                                  → main session's model
```

An explicitly requested model that is not configured is **rejected** (the tool returns
an error listing available models) rather than silently falling back, so a task never
runs on an unexpected model.

### Hard limits (not configurable)

| Limit | Value | Meaning |
|---|---|---|
| Concurrent runs | 4 | Extra tasks queue as `Queued` until a slot frees |
| Steering inbox | 32 messages | Follow-ups queued per running task |
| Help requests (`NotifyParent`) | 8 per task | Mid-run help requests per task |
| Display transcript | 2000 entries | Oldest entries dropped first |

### Delegation tools

| Tool | Purpose |
|---|---|
| `StartSubagent(task, agent?, model?)` | Launch a background task; returns an id; push-based result |
| `ListSubagents()` | List tasks with live state, activity, and queued follow-ups |
| `MessageSubagent(id, message)` | Queue a follow-up instruction, delivered after the subagent's current turn finishes |
| `CancelSubagent(id)` | Cancel a queued/running task |
| `ResumeSubagent(id, instructions)` | Continue a finished task from its persisted history (warns if the session was pruned) |

Subagents themselves get **no** subagent control tools (recursion is impossible) plus
one extra tool: `NotifyParent(message)`, their uplink to the parent agent and user when
blocked, needing a decision, or holding important intermediate findings.

### CLI control

```
/subagents                          list tasks (state, agent, elapsed, live activity)
/subagent <id>                      task detail
/subagent <id> send <message>       queue a follow-up instruction
/subagent <id> tail                 live transcript
/subagent <id> cancel               cancel
/subagent <id> resume <instructions> continue a finished task with history
```

## Runtime switching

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
