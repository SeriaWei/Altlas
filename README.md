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
- **Formatted Console UI** — Spectre.Console panels and tables, incremental Markdown rendering for both the answer and the reasoning block (headings, lists, task lists, quotes, tables aligned by display width, syntax-highlighted code blocks in a bordered box with line numbers, word wrap that measures CJK cells), colored tool lines, idle spinner
- **Command Confirmation** — Shell commands that may touch files outside the working directory are checked heuristically and ask for confirmation; file tools still run straight away and `/undo` makes a turn reversible
- **Undo** — `/undo` restores the files a turn touched
- **Session Persistence** — Sessions are saved per workspace under `~/.altlas/sessions/<workspace>`; resume with `/resume` or `--continue`
- **File Logging** — One log file per session under `logs/` beside the executable, named `<sessionId>.log`, so several instances can run at once without clobbering each other's lines and a log always matches the session it describes; startup, turns, tool calls, shell commands, model retries, subagents and session I/O are all recorded, so a problem can be diagnosed after the fact (`--log-level debug` adds full tool traffic)
- **Rich REPL** — Command history, Tab completion, ESC to interrupt a turn, status line, `/help`
- **Session Compression** — Checkpoint-based: the full original history is kept, an LLM summary covers older turns, and a safe turn-aligned tail is sent verbatim; the checkpoint survives save/load and model switches; `CompactionModel` in the config can route summaries to a cheaper model; `/context` shows usage
- **Rate-Limit Retries** — HTTP 429 (quota/rate limit) is waited out with exponential backoff instead of failing the turn, and every retry is announced with a live countdown on one line ("retry 2/5 in 10s" ticking down) so a slow provider never looks frozen
- **Empty-Reply Retries** — when the model answers tool results with an empty reply, the same request is resent after the same backoff, with the same live countdown and retry limit as 429 retries
- **AGENTS.md** — Project-level instructions loaded automatically and injected as the agent's system prompt
- **Environment Awareness** — Auto-detects OS and shell (PowerShell vs bash), appended to the system prompt so the LLM never uses wrong-shell syntax
- **Local MCP servers** — Connect stdio MCP tools from `~/.altlas/mcp.json` and a project-root `.mcp.json`; tools are available to the main agent and subagents
- **Extensible** — Tool registry pattern makes it easy to add new tools
- **Desktop GUI** — Avalonia 12 desktop client (`Altlas.Gui`) reusing the same engine via `Altlas.Host`: streaming Markdown chat, tool-call cards, session sidebar, model switching, diff view

## Quick Start

```bash
# Build
dotnet build

# Run
dotnet run --project src/Altlas.Cli

# Run the desktop GUI (Avalonia)
dotnet run --project src/Altlas.Gui

# One-shot (no REPL)
dotnet run --project src/Altlas.Cli -- -p "summarize README.md"

# Create a user-level configuration (~/.altlas/config.json)
dotnet run --project src/Altlas.Cli -- init
```

Run `altlas --help` for the full option list.


## Configuration

Configuration is documented in full in [docs/config.md](docs/config.md):
file location, provider/model fields, secrets, API types, compatibility
overrides, effort levels, and the `Subagents` delegation config
(definitions, model priority, limits, tools, CLI control).

Run `altlas init` for a starter template, and `/config` inside Altlas to
print the path of the file that is actually loaded.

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
| `/todo [action]` | `todos`, `plan` | Show the plan, or edit it without the model: `done <id>`, `start <id>`, `reset <id>`, `add <text>`, `remove <id>`, `clear` |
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
❯ refactor the parser                              ⏳ sub:1 · cmd:2 · 3m12s
```

It shows how many subagents (`sub:N`) and commands (`cmd:N`) are still running plus the
longest elapsed time, so it is clear at a glance that work is in progress and how long
it has been going. The indicator disappears when everything finishes. `/subagents` and
`/commands` list the details (state, elapsed, task text) of everything tracked.

### The todo list

For multi-step work the agent keeps a plan, shown live in both front ends.

```text
  Todo list (1/3 completed, 1 in progress, 1 pending):
  [x] 1. Add the parser test
  [~] 2. Fix the parser
  [ ] 3. Run the suite
```

- **CLI** — the list is printed whenever a todo tool runs, the prompt line carries the
  progress (`⏳ todo 1/3 · Fix the parser`) while anything is unfinished, the status line
  includes `todo:1/3`, and `/todo` shows or edits the plan by hand.
- **GUI** — a `TODOS` panel in the sidebar lists every item with a click-to-toggle marker,
  a start button and a remove button; the status bar shows a progress bar and the counts.

The plan belongs to the session: it survives a model switch, a working-directory switch,
`/clear` saves it with the conversation, and `/resume` restores it.

### Keyboard

| Key | Action |
|-----|--------|
| `Enter` | Submit |
| `↑` / `↓` | Recall history (`~/.altlas/history`) |
| `Tab` | Complete commands, model references, session ids |
| `ESC` | Interrupt the running turn and cancel all subagents |
| `Ctrl+C` | Exit Altlas (cancels any running turn) |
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
      --log-level <lvl>  Log verbosity: debug, info, warn, error, none
      --no-log           Disable file logging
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
| `ALTLAS_LOG_DIR` | Relocate the log directory (default: `logs` beside the executable) |
| `ALTLAS_LOG_LEVEL` | Minimum level written: `debug`, `info`, `warn`, `error`, `none` |
| `ALTLAS_LOG_RETAIN_DAYS` | Days of log files kept before old ones are deleted (default `14`) |
| `ALTLAS_NO_LOG` | Disable file logging entirely (any value except `0`) |

## Logging

Altlas writes one log file per session to `logs\<sessionId>.log` beside the executable
(override with `ALTLAS_LOG_DIR`), so a problem can be diagnosed after the fact instead of
from a red line that scrolled away. The session id is `yyyyMMdd-HHmmss-XXXX`, so the file
name carries its date and a log can be matched to the session it describes by name — the
session store keeps `~/.altlas/sessions/<id>.jsonl` alongside it. Each instance — the CLI,
a second CLI, the GUI — gets its own file, so concurrent runs can never interleave or
overwrite each other's lines.

The log follows the conversation: `/new` switches to a fresh file named after the new
session, `/resume <id>` (and `--resume` / `--continue`) switches back to that session's
file, and restarting a session appends to the file it already has. A session that is still
going after midnight keeps logging to the same file. Files older than
`ALTLAS_LOG_RETAIN_DAYS` (default 14) are deleted at startup; only names shaped like a
session id are touched (plus the old `altlas-yyyyMMdd.log` files), so other files in a
relocated log directory are left alone.

```
2026-12-15 21:30:29.468 INF engine  Turn started (User): "read the file README.md" | history 0 message(s), ~2,333 tokens (0% of 1,024,000)
2026-12-15 21:30:30.611 DBG tool    Glob <- pattern=**/README.md
2026-12-15 21:30:32.829 DBG tool    ReadFile <- path=D:\Projects\Altlas\README.md
2026-12-15 21:30:38.450 INF engine  Turn finished in 9s | 4 model request(s), 3 tool call(s), 2187 answer character(s), context ~8,379 tokens (1%)
2026-12-15 21:30:38.482 INF session Saved '20261215-213038-f055' ...: 8 message(s), 12 transcript event(s)
```

| Level | Records |
|---|---|
| `debug` | Every tool call with its full arguments and result, every model request, token counts, compression decisions |
| `info` (default) | Startup, config, credential sources, model selection, turn start/end, session saves, subagent lifecycle |
| `warn` | Recoverable problems: HTTP 429 retries, non-zero command exits, failed compaction, unreadable session lines |
| `error` | Failures, with the exception, its inner exceptions and stack trace |

```bash
altlas --log-level debug          # full tool traffic for this run
altlas --no-log                   # no file logging
ALTLAS_LOG_LEVEL=debug altlas     # same, via the environment
```

What is always captured:

- **Startup** — the config file actually loaded, every provider's API key *source* (never
  the key), the model and endpoint, the tool list, the system-prompt size.
- **Turns** — the prompt, history size and context usage before and after, model request
  and tool-call counts, wall-clock time, cancellation and turn-limit stops.
- **Tool calls** — arguments and results (`debug`), every failure at `warn`/`error`, and
  which files were snapshotted for `/undo`.
- **Shell commands** — the command, working directory, exit code, and stdout/stderr of
  anything that exits non-zero or times out.
- **Model layer** — HTTP 429 retries with the provider's own message and the backoff,
  empty replies to tool results (with each resend), failed requests, and streaming failures
  (including how far the answer had got).
- **Subagents** — start (model, allowed tools, budget), steering, timeout, cancellation,
  and final turn/tool counts.
- **Sessions** — save/load, damaged lines skipped, and why a session could not be loaded.

Logging never interferes with a run: entries are queued to a background thread, the
queue is bounded, and any I/O failure disables the sink instead of throwing. If the
program directory is not writable (an installed build under `Program Files`), the logger
falls back to `%LOCALAPPDATA%\Altlas\logs` and records why in `altlas-diagnostics.log`.

## Confirmation and Undo

File writes, edits and patch tools run without prompting; every file they touch is
snapshotted **before** it changes, and `/undo` restores the files from the last turn
(up to 10 turns, 4 MB per turn).

Shell commands (`ExecuteCommand` and `StartBackgroundCommand`) are checked before they run:

- Commands that only read, or that write/delete inside the working directory, run straight
  away.
- Commands that may write or delete **outside** the working directory — such as
  `Remove-Item C:\Users\...`, `~`, a `cd ..` followed by a delete, or system-level commands
  like `format`, `reg delete`, `sc delete` — pause and ask for confirmation (`y/N` in the
  CLI, a confirmation dialog in the GUI).
- Declining returns an `[ERROR] Command was not approved ...` result to the model so it can
  adjust and show the user what it wanted to do.
- Without a way to ask (piped stdin, or background subagents) flagged commands are blocked
  instead of running unconfirmed.

The check is a best-effort heuristic (commands, paths, redirections, simple variables,
`cd`, nested `cmd /c` / `bash -c` / PowerShell `-EncodedCommand` / `Invoke-Expression`, and
script blocks), not an OS sandbox: it cannot see what external programs such as Python or
compiled tools do internally. Treat it as protection against slips, not as a security
boundary.

What else keeps a run safe:

- `ExecuteCommand` kills its whole process tree on timeout or cancellation.
- Background commands keep running across turns, but Altlas kills them when it exits.
- Tool lines name what is about to be acted on (a path, a command, a task id) and what came back, so you can audit after the fact without wading through file contents.

```
→ ExecuteCommand dotnet test
✓ ExecuteCommand: [ExitCode: 0] 42 passed  (11.3s)
→ WriteFile src/a.cs (1.2 KB)
✓ WriteFile
→ StartBackgroundCommand dotnet run --project Altlas.Ui
✓ StartBackgroundCommand: [Started: cmd-001 | pid 8124] dotnet run --project Altlas.Ui
→ GetBackgroundCommandOutput cmd-001
✓ GetBackgroundCommandOutput: [Task: cmd-001 | exit 0 | elapsed: 12.4s] Now listening on localhost:5000
```

> The call line is deliberately thin: `EditFile src/a.cs` never echoes `oldString`/`newString`,
> and `ReadFile src/a.cs` omits a default `offset`. Full arguments are still recorded —
> `--log-level debug` logs every tool request with complete arguments and results.

> File tools print their call line as soon as the model has streamed the path, then count the
> payload as it arrives on the line below (`22 lines`), so a large `EditFile`/`WriteFile`
> shows real progress before it touches anything. Which argument names the call and which
> carries the counted payload is declared by the tool itself (`ITool.Progress`), so another
> tool can opt in without the renderer knowing its name. The invocation itself prints nothing
> extra: its line is already on screen.

> In a piped run (`altlas -p "..."`) there is no terminal to confirm on, so flagged commands
> are blocked rather than run; file tools can still modify your workspace. Point `-c` at a
> scratch directory when running unattended.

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
| `ReadFile` | Read file contents with line numbers; 1-based `offset`/`limit` for large files, encoding auto-detected (BOM, else UTF-8), capped per call (2000 lines / 32000 chars) with a continue hint, binary files rejected |
| `WriteFile` | Write content to a file (creates parent directories if needed) |
| `EditFile` | Replace an exact string in a file (`path`, `oldString`, `newString`, optional `replaceAll`) |
| `FilePatch` | Replace a 1-based inclusive line range (`path`, `startLine`, `endLine`, `newContent`) |
| `ExecuteCommand` | Run shell commands; `timeoutSeconds` (default 60); commands touching paths outside the working directory require confirmation |
| `StartBackgroundCommand` | Start a command detached from the turn; returns a task id immediately |
| `GetBackgroundCommandOutput` | Read a task's state and stdout/stderr; `tail` and `waitSeconds` narrow/block |
| `ListBackgroundCommands` | List tracked tasks, newest first, with state and elapsed time |
| `KillBackgroundCommand` | Terminate a running task's whole process tree |
| `CleanupBackgroundCommands` | Forget finished tasks; running ones are untouched |
| `Grep` | Search file contents by regex; supports `include`/`exclude` globs, `-i`, `-C`, `-l`; skips `bin`/`obj`/`node_modules`/`.git` by default |
| `Glob` | Find files by glob pattern (`**`, `*`, `?`, `{a,b}`); `exclude` list, case-insensitive by default; skips `bin`/`obj`/`node_modules`/`.git` by default |
| `WebFetch` | Fetch an http(s) resource with browser-like headers (User-Agent, Accept, Sec-Fetch-*, cookies) so ordinary anti-bot checks accept it; HTML is converted to readable text (raw=true for the original body), follows redirects, decompresses gzip/br, and pages long pages with `startChar` |
| `TodoWrite` | Declare or replace the whole plan (`todos` with `content`, `status`, optional `activeForm`); unchanged items keep their id, and only one item may be `in_progress` |
| `TodoAdd` | Append tasks without touching the existing ones; duplicates and blanks are skipped and reported |
| `TodoUpdate` | Mark one item `pending` / `in_progress` / `completed` (by id or exact text) and/or rewrite its text |
| `TodoList` | Show the plan with ids and statuses, plus what is still open |
| `TodoRemove` | Drop one item from the plan |
| `TodoClear` | Empty the plan |

## Running Tests

```bash
dotnet test
```

The suite covers the engine, tools, configuration, session persistence, compaction,
the renderer, Markdown streaming, the line editor, snapshots and CLI parsing.

### Fake LLM endpoint for end-to-end tests

`test/Altlas.LlmSimulator` is an OpenAI-compatible server that answers both
`POST /v1/chat/completions` and `POST /v1/responses`, streamed or not. Each request
picks a scripted case with a `[sim:<case>]` tag in its latest user message (for example
`[sim:tool-call]`, `[sim:reasoning]`, `[sim:flaky-429]`); `GET /sim/cases` lists them all.
Output is streamed as real o200k_base token pieces, and every incoming request is printed
to the console in full (headers and body).

```bash
dotnet run --project test/Altlas.LlmSimulator -- --urls http://127.0.0.1:5187
```

`test/Altlas.LlmSimulator.Tests` runs the simulator in-process and also drives it through
`ChatClientFactory`, so the E2E checks cover both API types.

See `docs/ux-research-and-plan.md` for the UX audit that motivated these changes.
