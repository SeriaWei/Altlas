# Altlas 控制台 UX 调研与优化方案

> 调研方式：通读全部源码（~2000 行产品代码）+ 真实跑通 CLI（含带工具调用的多轮会话）+ 依赖可用性实测。
> 基线状态：`dotnet build` 0 warning，`dotnet test` 155/155 通过。

---

## 一、现状实测记录（证据）

### 1.1 一次真实回合的原始输出（`dotnet Altlas.Cli.dll`，管道输入，`cat -v`）

```
>
  ── Thinking ──
^[[2mThe^[[0m^[[2m user wants me^[[0m^[[2m to use the^[[0m ... reply with just "OK".^[[0m  → Glob({"pattern":"**/*","path":"C:\\Users\\...","maxResults":50})
  ← Glob: a.txt
b.md
out2.txt (7ms)
^[[2mThe^[[0m^[[2m Glob tool^[[0m ... Let me reply^[[0m OK.
^[[0m  ── End Thinking ──

OK. Files found: `a.txt`, `b.md`, `out2.txt`.

> Goodbye!
```

从这段输出可以直接读出 6 个问题：

| # | 现象 | 根因（代码位置） |
|---|---|---|
| 1 | `→ Glob(...)` 接在思考段落末尾同一行 | `PrintThinkingChunk` 用 `Console.Write` 且 chunk 无尾换行；`ConsoleToolLine` 直接 `WriteLine` |
| 2 | 工具结果多行展开，破坏"单行摘要"约定 | `GlobTool.FormatResult` 原样 `AppendLine` 20 行 |
| 3 | 重定向到文件时仍有 `^[[2m` 转义 | `PrintThinkingChunk` 无条件写 ANSI；无 `IsOutputRedirected` / `NO_COLOR` / VT 检测 |
| 4 | 最终答案要等整轮结束才出现 | `AgentEngine.RunAsync` 把流吞进 `StringBuilder`，`Program` 在 `await` 之后才 `WriteLine(response)` |
| 5 | 首个 token 前数秒静默、60s 命令执行期无反馈 | 无 spinner / 无 "working" 状态 |
| 6 | `exit` 后多打一个 `> ` 和 `Goodbye!` | 循环退出路径无清理 |

### 1.2 Banner 实测错位

```
╔══════════════════════════════════════╗   ← 38 字符宽
║ Model: Xing4.1-Preview          ║   ← 实际 36 字符，右边框对不齐
```

`Program.cs` 中边框硬编码 38 宽、内容用 `{modelEntry.DisplayName,-24}` 填充，工具列表写死在字符串里。

### 1.3 ExecuteCommand 超时 = 整轮崩 + 孤儿进程（实测）

用 `Start-Sleep 8` + `timeoutSeconds: 2` 直接调用工具：

```
THREW after 2046ms: OperationCanceledException: The operation was canceled.
still-alive powershell processes: 1
```

`ExecuteCommandTool.Execute` 把 CTS token 传给 `ReadToEndAsync`，超时后异常外泄；
`ToolCallLogger` 对非 `ArgumentException` 一律 rethrow → 整个 turn 失败；
且**从不 `process.Kill()`**，子进程残留。

### 1.4 输入层

`Program.cs` 主循环是 `Console.ReadLine()` + 20 个 `if (input.Equals(...))`：

- 无 ↑↓ 历史、无 Tab 补全、无多行输入、无粘贴保护
- **无 Ctrl+C 处理**（Ctrl+C 直接终止进程，不是中断当前回合）
- 命令拼错（如 `modle foo`）会**静默当成 prompt 发给 LLM**，无任何提示
- 提示符只有 `> `，看不到当前模型 / thinking 等级 / 工作目录 / 上下文占用
- 无命令行参数：不能 `-m model "prompt"`、`--version`、`--help`、非交互一次性模式

### 1.5 状态与信任

- 写文件 / 改文件 / 跑命令**无任何确认**，用户只能事后从日志里看
- 会话不持久，重启即丢；无 `/save` `/resume` `--continue`
- 压缩静默发生，`/history` 只截 200 字符预览，看不到 token 用量与是否已压缩
- `AgentEngine.RunAsync` 末尾把 `FunctionCallContent` 的**参数**（不是结果）以 `ChatRole.Tool` 塞进 `SessionManager`，同时每轮 `CreateSessionAsync("")`。实测第二轮"凭记忆"正确答出了上一轮 Glob 的文件名 → 说明真实上下文来自 agent 内部 thread，而非 `SessionManager` 的记录。**`/history` 与 `ShouldCompress()` 的估算因此不可信**（此项需进一步验证）。
- 启动失败直接 `throw` 带堆栈（配置缺失 / 默认模型名写错）
- 配置从 `AppContext.BaseDirectory` 读 → 改源码里的 `appsettings.json` 不生效（读的是 `bin/` 副本）；无用户级配置、无 `init`
- `WorkingDirectory: "."` 相对进程 CWD，但界面从不显示它；AGENTS.md 发现与所有工具路径都依赖它

### 1.6 其他小问题

- `ToolCallLogger` 输出中英混杂（`异常` / `共N行` vs 其余全英文）
- 参数绑定失败时打印**两行**结果（异常行 + error 行）
- 只有工具调用的回合 `response` 为空 → 打印两个空行
- 模型输出的 Markdown（``` 代码块、表格、标题）原样倾倒

---

## 二、对标基线

Claude Code / Gemini CLI / Codex CLI / Aider 普遍具备，而 Altlas 缺失的能力：

| 能力 | Claude Code | Gemini CLI | Codex CLI | Aider | Altlas |
|---|---|---|---|---|---|
| 答案流式渲染 | ✅ | ✅ | ✅ | ✅ | ❌ |
| Spinner + 耗时 | ✅ | ✅ | ✅ | ✅ | ❌ |
| ESC / Ctrl+C 中断回合 | ✅ | ✅ | ✅ | ✅ | ❌ |
| 写操作确认 + diff 预览 | ✅ | ✅ | ✅ | ✅ | ❌ |
| 斜杠命令 + Tab 补全 | ✅ | ✅ | ✅ | ✅ | ❌ |
| 状态栏（模型/上下文/token） | ✅ | ✅ | ✅ | ✅ | ❌ |
| Markdown 渲染 | ✅ | ✅ | ✅ | ✅ | ❌ |
| 会话续接 | ✅ | ✅ | ✅ | ✅ | ❌ |
| `/compact` 可见 | ✅ | ✅ | ✅ | ✅ | ❌（静默） |

Altlas **已做得不错、应保持**的部分：AGENTS.md 层级加载、多 provider/多 API 形态、凭据来源可视化（`model` 命令）、AGENTS.md 注入 runtime env block、工具结果 formatter 机制。

---

## 三、依赖选型（已实测可用）

当前 NuGet 源被重定向到 `nuget.azure.cn` 镜像，以下均可正常还原：

| 包 | 版本 | 用途 | 实测 |
|---|---|---|---|
| `Spectre.Console` | 0.57.2 | Panel/Rule/Table/Live/Progress/Style，自带 ANSI 能力探测 | ✅ 已建 scratch 项目编译通过，lib 含 `net10.0` |
| `Markdig` | 1.6.0 | Markdown → 自定义 ANSI renderer | ✅ 源上有 |
| `ReadLine` | 2.0.1 | 行编辑/历史 | ⚠️ 存在但年久，建议自写 |
| `DiffPlex.Writer` | — | 控制台 diff | ❌ 镜像上没有 → diff 自写（行级即可）或调 `git diff --no-index` |

**结论**：推荐引入 Spectre.Console（MIT、官方活跃维护、net10 兼容已验证）。若坚持零依赖，P0/P3 可用约 300 行自写 ANSI 渲染替代，成本 +0.5～1 天。

---

## 四、优化方案（4 期，可独立交付）

### P0 — 输出地基与止血（≈1 天，ROI 最高）

新增 `Altlas.Cli/Ui/`：

- `ConsoleCapabilities`：启动时探测 `Console.IsOutputRedirected`、`NO_COLOR`、`TERM=dumb`、`CI`，Windows 下 `SetConsoleMode(ENABLE_VIRTUAL_TERMINAL_PROCESSING)`，并设 `Console.OutputEncoding = UTF8`
- `IRenderer` 抽象（`SpectreRenderer` / `PlainTextRenderer` 两个实现）：
  `RenderAnswer` / `RenderThinkingChunk` / `RenderToolCall` / `RenderToolResult` / `RenderError` / `RenderBanner` / `RenderStatus`
- `AgentEngine` 改造：新增 `onText` 流式回调、`CancellationToken` 贯穿、`RunTurnAsync` 返回结构化 `TurnResult`（文本 / 工具调用数 / 耗时 / token 估算）

顺带修掉实测到的 bug：

- `ExecuteCommandTool`：超时/取消 → `process.Kill(entireProcessTree: true)` + 返回 `[ERROR] timed out after Ns` 字符串，**不抛异常**；暴露 `timeoutSeconds` 给模型
- thinking 块结束补 `\n`，消除与 `→` 行的黏连
- `Glob`/`Grep` 的 formatter 改为单行摘要（`a.txt, b.md, out2.txt (3 files)`），超量折叠
- 空答案不打印；参数绑定失败只打一行
- Banner 改用 `Panel`/`Rule` 按内容自适应宽度，工具数量从 `ToolRegistry` 动态取

**验收**：答案逐字出现；工具行独占一行；重定向到文件时无任何 ANSI；命令超时不崩整轮、无残留进程。

### P1 — 输入层与命令系统（≈1 天）

- 自写行编辑器（约 200 行，零依赖）：↑↓ 历史（持久化到 `~/.altlas/history`）、Tab 补全命令与 `provider:model`、Ctrl+L 清屏、Ctrl+U/K/W、粘贴保护
- **Ctrl+C / Esc 中断当前回合**（`Console.CancelKeyPress` + CTS，进程存活，回到 `>`）
- `CommandRegistry`（name / aliases / args / completer / handler）替换 if 链，支持 `/model`、`/thinking`、`/help`、`?`；未知命令给出提示而非静默发给模型（保留 `!` 前缀强制发送）
- 提示符/状态行：`⚡ teleai:Xing4.1-Preview · think:high · D:\Projects\Altlas · ctx 12%`
- 命令行参数：`altlas [-m <model>] [--cwd <dir>] [--yolo] [--quiet] [--no-thinking] [-p "<prompt>"] [--continue]`、`--version`、正确退出码

### P2 — 信任、权限与会话（≈1 天）

- `IToolApproval`：对 `WriteFile` / `EditFile` / `FilePatch` / `ExecuteCommand` 弹 `y/n/a`（本次 / 本会话总是 / 拒绝），`a` 记入 allowlist；`--yolo` 跳过；**非交互（管道）模式默认拒绝危险工具**并明确提示
- 写操作前显示行级 diff（红/绿），`/undo` 回滚上一轮的文件改动（工具层记录快照）
- `/context`：显示估算 token、阈值、是否已压缩；压缩时打印 `[Compacting: 42 → 8 messages, ~35k → ~6k tokens]`
- 会话持久化 `~/.altlas/sessions/<id>.jsonl` + `/save` `/resume [id]` `--continue`；transcript 自动落盘
- **验证并修正 §1.5 的历史语义问题**：让 `SessionManager` 成为唯一事实来源（或反过来只用 agent thread），使 `/history`、`ShouldCompress()` 与真实发送内容一致

### P3 — 打磨（≈1 天）

- Markdown → ANSI：代码块加边框+行号、表格、粗体/斜体、链接高亮（Markdig + 自写 ANSI writer）
- 工具输出统一视觉语言：`→` 蓝 / `✓` 绿 / `✗` 红 / `⚠` 黄，路径相对化，耗时右对齐，长输出"显示前 N 行，按 `d` 展开"
- 文案语言统一（全中文或全英文，抽成常量）
- 配置定位顺序：CWD → `~/.altlas/config.json` → exe 目录；`altlas init` 生成模板；启动错误改为友好消息 + 退出码，不打堆栈
- 明确显示 WorkingDirectory 与 AGENTS.md 加载了哪些文件

---

## 五、测试策略

- 渲染层抽象为 `IRenderer` 后，用 `FakeRenderer` 做输出快照测试（现有 155 个测试须保持全绿）
- 新增：`RendererTests`、`CommandRegistryTests`、`ToolApprovalTests`、`ExecuteCommandTimeoutTests`、`StreamingTests`
- `MockChatClient` 已实现 `IAsyncEnumerable<ChatResponseUpdate>`，流式改造可直接被现有测试基建覆盖

---

## 六、风险

| 风险 | 应对 |
|---|---|
| 引入 Spectre.Console 依赖 | 已验证 net10 兼容；如需零依赖，P0/P3 有纯 ANSI 降级方案 |
| 流式改造触及 `AgentEngine` | `onText` 为可选回调，默认 null 保持现有行为；测试基建已支持流式 |
| 权限确认在非交互模式下的语义 | 管道模式显式 deny + 提示，`--yolo` 才放行；写入 README |
| `/history` 语义修正可能改变发给 LLM 的内容 | 先加对照测试（记录真实发送的 messages）再改 |
---

## 七、实施结果（P0–P3 已完成）

### 新增/改动清单

| 项目 | 内容 |
|---|---|
| **新项目 `Altlas.Ui`** | 表现层：`ConsoleCapabilities`、`IRenderer`/`SpectreRenderer`、`MarkdownStreamRenderer`、`DiffView`、`IPrompt`/`PlainPrompt`、`HistoryStore`、`Theme` |
| **Core** | `AgentEngine` 加流式文本 + `TurnResult` + 取消；`SessionManager` 加 token 估算/压缩报告/结构化工具历史；新增 `SessionStore`、`FileSnapshotStore`、`ToolGuard`、`ToolApproval`、`ToolArguments`、`ToolRecords` |
| **Tools** | `ExecuteCommandTool` 重写（`-EncodedCommand`、超时/取消杀进程树、不抛异常、优先 `pwsh`）；`Glob`/`Grep` 结果压成单行 |
| **Cli** | `Program` 重写（参数、`init`、一次性模式、友好错误 + 退出码）；新增 `CliOptions`、`ConfigLocator`、`AgentRuntime`、`Repl`、`CommandRegistry`、`ApprovalPrompt`、`ToolPresentation` |
| **测试** | 155 → **287**，全绿；新增渲染器/Markdown/diff/行编辑器/审批/会话存储/CLI 解析/超时等测试 |

### 调研中发现并修掉的隐藏缺陷

1. **`AIFunctionArguments` 的值是 `JsonElement`，不是 CLR string** —— 原以为 `value is string` 就能拿到 `path`，实际永远为 false，导致快照/预览/路径提取全部静默失效。新增 `ToolArguments` 统一解包，并加回归测试。
2. **会话历史里根本没有工具结果** —— `AgentEngine` 只把 `FunctionCallContent` 的**参数**（`ToString()` 后是 `System.Collections.Generic.Dictionary...` 这种垃圾）以 `ChatRole.Tool` 塞进历史。实测第二轮模型"凭记忆"答对文件名，靠的是上一轮的 **assistant 文本**，不是工具结果。现在按 API 规范写入 assistant(tool calls) + tool(results)，模型后续回合能真正看到工具输出。
3. **`ExecuteCommandTool` 超时抛异常且留孤儿进程** —— 现在返回 `[ERROR] ... timed out` 并 `Kill(entireProcessTree: true)`；取消则向上传播。
4. **Windows 下命令引号被破坏** —— 旧实现 `command.Replace("\"", "'")`，含双引号的命令必然失败。改用 `-EncodedCommand`（Base64 UTF-16LE）。
5. **工具结果被拒绝时用户看不到任何反馈** —— 现在以 `⊘ WriteFile: denied by user` 呈现。

### 与原计划的偏差

| 项 | 决定 |
|---|---|
| Markdig | **未引入**。流式渲染需要逐行输出，Markdig 的整文档解析模型不匹配；改为自写 `MarkdownStreamRenderer`（标题/列表/引用/代码块/表格/行内样式），依赖更少 |
| DiffPlex | 镜像上没有；`DiffView` 自写（公共前后缀裁剪 + LCS + 上下文折叠） |
| ReadLine 包 | 未引入；早期自写 `LineEditor` 已在 Terminal.Gui 迁移中删除，交互输入改由 `Altlas.Tui` 承担（见 [tui-terminal-gui-plan.md](./tui-terminal-gui-plan.md)） |
| "长输出按 `d` 展开" | **未实现**（需要渲染期的键盘监听与另一条输入通路）；已做截断 + `(+N more)` 提示 |

### 验收对照

| 调研问题 | 状态 |
|---|---|
| 答案不流式 | ✅ `onText` 逐块输出 |
| 无工作反馈 | ✅ 空闲 spinner + 阶段标签（Thinking / Running X） |
| thinking 与工具行黏连 | ✅ 块边界补换行 |
| 重定向仍输出 ANSI | ✅ `ConsoleCapabilities` 统一门控（`NO_COLOR`/`TERM=dumb`/CI/重定向/`FORCE_COLOR`） |
| Banner 错位 | ✅ Spectre `Panel` 自适应 |
| 命令超时崩整轮 + 孤儿进程 | ✅ 见上 |
| 无 Ctrl+C 中断 | ✅ `Console.CancelKeyPress` + CTS，二次触发退出 |
| 无历史/补全 | ✅ `~/.altlas/history` + Tab 补全（命令/模型/会话 id） |
| 提示符无状态 | ✅ 状态行（模型 · thinking · ctx% · 审批 · 目录），变化时才刷新 |
| 无参数/版本/退出码 | ✅ `-m/-c/-p/--continue/--resume/--yolo/--quiet/--no-thinking/--no-color/--config/-h/-v`，退出码 0/1/2/130 |
| 写操作零确认 | ✅ `y/n/a` + diff 预览 + `/approve` + 非交互默认拒绝 |
| 会话不持久 | ✅ `~/.altlas/sessions`，`/save` `/resume` `--continue`，退出自动保存 |
| 压缩静默 | ✅ `/context` + 压缩提示（消息数与 token 变化） |
| Markdown 原样倾倒 | ✅ 增量渲染 |
| 工具输出多行/中英混杂 | ✅ 单行 + 图标 + 颜色，文案统一英文 |
| 配置读 exe 目录 | ✅ CWD → `~/.altlas/config.json` → exe 目录，`altlas init`，`/config` 显示来源 |
| 启动失败打堆栈 | ✅ 友好错误 + 退出码 |

---

## 八、后续调整：去掉确认环节

用户反馈"执行命令不需要确认，直接就是 yolo 模式"，因此把整条确认链路移除：

**删除**
- `Altlas.Cli/ApprovalPrompt.cs`（`y`/`n`/`a` 提示）
- `Altlas.Core/ToolApproval.cs` 中的 `IToolApproval` / `ApprovalDecision` / `SessionApproval` / `AllowAllApproval` / `DenyMutatingApproval`
- `/yolo` 命令、`--yolo` 选项、`/approve` 命令
- `Altlas.Ui/DiffView.cs` 与 `ToolPreviewProvider`（diff 预览只服务于确认提示，无提示后无用武之地）
- `ToolOutcome.Denied` 枚举值与 `Theme.ResultDenied` 字形

**保留并强化**
- `ToolPolicy`（独立成文件）：仍然区分"会改文件"的工具，供 `/tools` 展示
- `ToolGuard`：现在只做两件事 —— 通知观察者（UI + 会话历史）、在改动前快照文件
- `FileSnapshotStore` + `/undo`：这是"不询问"之后唯一的兜底手段，`/config` 里新增 `undo depth` 显示
- 超时/取消杀进程树、单行工具摘要、`/context` 等可观测性

**行为变化（重要）**
- 交互与管道模式下，写文件与执行命令都直接执行
- 管道运行（`altlas -p`）因此可能修改工作区，README 已提示用 `-c` 指向临时目录

**测试** 287 → **263**（删除了审批提示、diff 渲染、预览相关用例；新增 `ToolGuardTests` 覆盖快照与观察者）。

**光标修复**（同轮）：`LineEditor.Draw()` 计算光标回退距离时误把提示符宽度和 ANSI 转义字符计入，
导致 caret 停在 `❯` 上（显示成 `|>`）、方向键看起来无效。改为只对缓冲区可见宽度计算，
并新增 `LineEditorCursorTests` 直接断言输出的转义序列。
