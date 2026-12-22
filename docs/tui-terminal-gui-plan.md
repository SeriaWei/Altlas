# CLI 体验优化：Terminal.Gui 迁移方案

本文记录用 Terminal.Gui（v2.6.0）替换 CLI 原有终端输入层的方案与实施结果。

## 1. 背景与问题

原交互层由三部分自写代码组成：

- `TerminalScreen`：直接操作控制台输出、光标与重绘。
- `LineEditor`：约 420 行的行编辑器，同步阻塞读键，通过 `IConsoleInput` 抽象测试。
- `Repl`：同时负责读键循环与状态渲染，输入、输出与会话逻辑耦合在一起。

问题是：输入编辑能力有限（光标、历史、粘贴、宽字符都需要自己处理），输入与后台任务
（子代理、命令）的刷新互相干扰，审批与提问只能抢占输入行。

## 2. 目标与决策

与你确认的约束：

| 决策点 | 结论 |
|---|---|
| 显示模式 | **FullScreen 分栏**：上方 `TranscriptView` 自绘消息并自滚动，底部输入/信息栏固定；不再依赖终端原生 scrollback（Inline 模式在追加输出时会把底部区域一起顶动） |
| 旧路径 | **直接替换**，不保留 `--legacy-ui` 之类的回退开关 |
| Markdown 渲染 | 自写统一转换器 `MarkdownLineConverter`，实时预览与 transcript 共用 |
| 右侧面板 | 预留 `TuiHost.SidebarWidth`（当前为 0，折叠），后续用于后台运行信息 |

## 3. 实施结果（P0–P3）

### P0 API 验证

- 通过 `raw.githubusercontent.com/gui-cs/Terminal.Gui/v2.6.0/docfx/docs/inline-output.md`
  与 `cancellable-work-pattern.md` 确认 inline 相关 API（部分 gui-cs.github.io 文档链接 404）。
- 在仓库外用临时工程验证 `Application.Create()`、`AppModel.Inline`、`PrintAboveAsync`、
  `InlineOutputLine`/`InlineOutputSpan`、`Invoke`/`InvokeAsync`、`Runnable` 均可编译使用。

### P1 骨架

新增项目 `Altlas.Tui`（已加入 `Altlas.slnx`）：

- `StyledText.cs`：`TextRole`、`TextStyle` 标志位、`StyledSpan`、`StyledLine`。
- `MarkdownLineConverter.cs`：Markdown 块 → `StyledLine`。
- `InputBroker.cs`：实现 `IPrompt` 的线程安全读取请求栈，支持 `Wake`、`CancelActive`、
  `HandleEscape`、`SetDraft`、`EndInput`。
- `TuiHost.cs`：封装 Terminal.Gui inline 模式，负责输出、预览区、键盘事件与退出。
- `TuiRenderer.cs`：实现 `IRenderer`，委托给 `TuiHost`。

`Altlas.Ui` 中新增 `IPrompt.cs`（由 `LineEditor.cs` 拆出 `LineRead`、`LineReadStatus`、
`PromptFooter`、`IPrompt`）。

### P2 交互迁移

- `Repl` 通过构造参数接收 `IPrompt`，终端场景注入 `InputBroker`。
- `CommandContext` 改为携带 `IRenderer`、`AgentRuntime`、`CancelRequested` 回调，不再依赖编辑器。
- `CliCommandApproval`、`CliQuestionPrompt` 改为基于 `IPrompt` 工作。
- 非交互场景（重定向 stdin、`-p` 单次运行）使用 `PlainPrompt`（基于 `Console.ReadLine`）。
- `IRenderer` 新增默认方法 `UserMessage(string)`，`TuiRenderer` 会剥离其中的 ANSI 序列。
- `Application.cs` 中 TUI 与非 TUI 两条路径：TUI 模式下整个会话包在 `host.Run(...)` 内，
  `Ctrl+C` 经 `host.CtrlCPressed` 转发为 `repl.RequestExit()`。

### P3 清理

- 删除 `Altlas.Ui/LineEditor.cs`、`Altlas.Ui/TerminalScreen.cs`、`Altlas.Tests/LineEditorTests.cs`。
- 删除 `ConsoleCapabilities` 中仅供旧输入层使用的 `VirtualTerminal.TryEnableInput`/`RestoreInput`。
- 更新 `ux-research-and-plan.md` 与 `gui-proposal.md` 中的架构描述。

## 4. 与原方案的偏差

- **审批与提问不再是模态对话框**，改为 inline 优先提示，显示在实时区域中，并使用
  `ignoreWake: true`，以免被子代理通知打断。这是为适配 inline 模式做的调整。
- 旧交互路径没有回退开关，直接移除。

## 5. 验证状态

- `dotnet build Altlas.slnx`：0 错误（仅有既有的 NU1903 包安全告警）。
- `dotnet test Altlas.slnx`：892 通过，0 失败。新增 `MarkdownLineConverterTests` 与
  `InputBrokerTests`。
- 冒烟：`altlas --help` 正常；`/exit` 经管道输入时 REPL 正常启动、退出，返回码为 0。

**尚未验证**：

- FullScreen 分栏在 Windows Terminal 与 conhost 中的显示、窗口缩放后的重绘、退出后的光标
  与残留行。这需要在真实终端中手动测试。
- `TranscriptView` 自绘内容的宽字符截断、滚轮与 PageUp/PageDown 的边界，以及 `Run` 在
  `RequestStop` 后的返回语义。

## 6. 后续建议

1. 在 Windows Terminal 与 conhost 中手动验证分栏渲染、缩放与退出清理。
2. 右侧后台信息面板：把 `TuiHost.SidebarWidth` 调大并给 `_sidebar` 填内容即可。
3. 评估是否需要把 `MarkdownLineConverter` 的表格与代码块渲染补全。
