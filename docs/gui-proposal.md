# Altlas GUI 方案调研与设计

> 调研基线：通读 Altlas 全部源码（AgentRuntime / Repl / CommandLibrary / IRenderer / IToolObserver /
> SessionStore / SubagentManager）+ 2026-12 各 .NET GUI 技术栈现状核实。
> 结论先行：**推荐 Avalonia UI 12 桌面应用（方案 A）**，以 `Altlas.Gui` 新项目接入，核心引擎零改动。
>
> **实施状态（2026-12 更新）**：方案已落地。`Altlas.Host` 抽取完成（Cli 行为零变化，322 测试全绿），
> `Altlas.Gui` 已实现 P1–P3：消息流（用户/助手/思考/工具卡片）、流式 Markdown、输入框（斜杠命令补全）、
> 状态栏、会话侧栏（new/resume/save）、模型切换弹窗、thinking 等级、Diff 视图、
> 后台任务面板、深/浅主题。实施细节见 §八。

---

## 一、现状：为什么这个项目做 GUI 成本很低

### 1.1 已有的可复用边界（实测代码）

| 组件 | 位置 | UI 耦合度 | GUI 可复用性 |
|---|---|---|---|
| `AgentEngine` | Altlas.Core | 无 | ✅ 直接复用 |
| `SessionManager` / `SessionStore` | Altlas.Core | 无 | ✅ 直接复用（会话持久化 / resume） |
| `ToolGuard` / `FileSnapshotStore` | Altlas.Core | 无 | ✅ 直接复用（undo 还能为 GUI 产出 diff） |
| `SubagentManager` / `BackgroundCommandManager` | Core / Tools | 无 | ✅ 事件驱动，GUI 可订阅 |
| `AgentRuntime` | Altlas.Cli | **无**（仅依赖 Core/Tools，不引用 Altlas.Ui） | ✅ 但需要搬家（见 1.3） |
| `ConfigLocator` / `ModelManager` / `SubagentFactory` | Altlas.Cli | 无 | ✅ 同上，需要搬家 |
| `Repl` | Altlas.Cli | 深（输入通过 `IPrompt` 注入，终端实现为 Terminal.Gui 的 `InputBroker`） | ❌ 不复用，GUI 重写交互循环 |
| `CommandLibrary` / `CommandRegistry` | Altlas.Cli | 中（`CommandContext` 携带 `IRenderer`、`AgentRuntime` 与取消回调） | ⚠️ 部分思想复用，命令改为 ViewModel 方法 |
| `IRenderer` / `SpectreRenderer` / `IPrompt` / `MarkdownStreamRenderer` | Altlas.Ui | 全是控制台 | ❌ 不复用 |

### 1.2 引擎已经是"推模式"接口，天然适配 GUI 事件循环

`AgentRuntime` 对外暴露的全部通信面：

```
runtime.SetCallbacks(onThinking, onText, onCompression)   // 流式文本/思考/压缩事件
IToolObserver.OnCall / OnResult                            // 工具调用结构化事件（RendererToolObserver 就是先例）
runtime.Subagents.TaskCompleted                            // 后台子代理完成事件（worker 线程触发）
runtime.Engine.RunTurnAsync(input, ct) -> TurnResult       // 一轮对话，可取消
runtime.Background.Running                                 // 后台命令列表（状态轮询源）
```

CLI 的 `Repl` 已经示范了正确的线程纪律：**worker 线程只入队，渲染全在主线程 drain**。
GUI 等价做法是 `Dispatcher.UIThread.Post` + 定时批量刷新（见 §4.3）。

### 1.3 唯一必须做的重构：抽一个 `Altlas.Host` 类库

`Altlas.Cli.csproj` 引用了 `Altlas.Ui`（Spectre.Console）。若 GUI 直接引用 Cli 程序集，
会把整套控制台依赖拖进桌面应用，且 Cli 是 `Exe`。方案：

- 新建 **`Altlas.Host`**（net10.0 类库），把 `AgentRuntime`、`ModelManager`、`SubagentFactory`、
  `ConfigLocator`、`CliOptions` 中与配置定位相关的部分搬入；
- `Altlas.Cli` 改为引用 `Altlas.Host`（对外行为零变化，现有 ~311 个测试是安全网）；
- `Altlas.Gui` 只引用 `Altlas.Host`（传递 Core/Tools），**不引用 Altlas.Ui**。

> 搬移是纯机械操作（命名空间改 `Altlas.Host`），`ToolPresentation.cs` 里的
> `RendererToolObserver` 留在 Cli——GUI 会写自己的 observer。

---

## 二、选型调研（2026-12 核实）

### 2.1 候选技术栈对比

| 维度 | **A. Avalonia 12** | B. MAUI Blazor Hybrid | C. WinUI 3 | D. WPF | E. 本地 Web（Blazor Server / React） |
|---|---|---|---|---|---|
| 最新版本/状态 | **12.2.1（上周发布，活跃）** | .NET 10 GA，桌面端仍偏 Windows | Windows App SDK 持续迭代，仅 Windows | 成熟但停滞，仅 Windows | .NET 10 稳定 |
| 跨平台 | Win/macOS/Linux | Win/macOS/Android/iOS（桌面体验一般） | ❌ 仅 Windows | ❌ 仅 Windows | 任意有浏览器的地方 |
| 原生桌面感 | ✅（Fluent 2 新主题） | 一般 | ✅ 最佳 | 一般 | ❌ 浏览器窗口 |
| 流式文本性能 | ✅ Skia 直绘，虚拟列表成熟 | WebView 桥接，逐 token 有开销 | ✅ | ✅ | 取决于网络回传 |
| Markdown 渲染生态 | **Markdown.Avalonia 12.0 兼容版已发布**；AvaloniaEdit + TextMate 语法高亮 | 直接用前端 JS 生态（最强） | 需自己嵌 WebView 或 Markdig 转 XAML | 同左，库较老 | 前端生态最强 |
| 复用现有 C# 引擎 | ✅ 同进程直接调用 | ✅ 同进程 | ✅ | ✅ | ⚠️ 需加一层本地 API（进程内或 IPC） |
| 分发 | 单文件 self-contained | 各平台打包复杂 | MSIX，仅 Windows | 自包含 | 装个浏览器就行 |
| 团队学习成本 | XAML + MVVM（与 WPF/WinUI 同族） | Razor + C# | XAML + WinRT | 最熟但技术旧 | 需要前端技能 |
| 主要风险 | 无 IDE 可视化设计器（预览器够用） | 桌面 WebView 体积大、macOS 支持弱 | 绑死 Windows | 长期方向不明 | 密钥流经本地 HTTP、体验非"应用" |

### 2.2 结论

**推荐 A：Avalonia UI 12 + MVVM（CommunityToolkit.Mvvm）**，理由：

1. 与项目"通用 Agent"定位一致——Claude Code / Codex 类工具的桌面化都要求跨平台，
   Avalonia 是目前 .NET 唯一一线跨平台桌面框架（12.2 刚落地 Fluent 2 主题、Vulkan 渲染改进）。
2. Agent 类 UI 的三块硬需求全部有现成方案：
   - 流式 Markdown → `Markdown.Avalonia.Tight`（官方兼容表明确支持 Avalonia 12）；
   - 代码块/文件/diff 高亮 → `AvaloniaEdit` + `TextMateSharp.Grammars`；
   - 长会话虚拟滚动 → `ItemsControl` + `DataVirtualization`。
3. 同进程直调 `AgentRuntime`，不需要任何序列化/IPC 层——这是相对 Web 方案的本质优势：
   工具执行、文件快照、取消令牌全部进程内透传。
4. 若未来想要 Web 版，ViewModel 层（§4）可直接被 Blazor 复用，Avalonia 不是死路。

**备选 E（`altlas serve` 本地 Web UI）** 保留为后续增值项：架构上 ViewModel 复用后成本很低，
适合"远程机器上跑 agent"场景，但不作为第一期交付。

不选 B/C/D 的原因：B 桌面端 WebView 依赖与打包复杂度不匹配收益；C/D 绑死 Windows，
而这个项目（OpenAI 兼容、跨 shell 感知）明显有跨平台意图。

---

## 三、产品形态：GUI 应该长什么样

对标 Claude Desktop / Cursor Chat / Codex 类界面，结合 Altlas 已有能力设计：

```
┌─────────────────────────────────────────────────────────────────┐
│ Altlas                                    [gpt-6-luna ▾] [⚙]    │  标题栏：模型切换、设置
├──────────────┬──────────────────────────────────────────────────┤
│ 会话列表      │  ChatView（虚拟滚动）                              │
│ ● 重构方案    │  ┌ 用户 ────────────────────────────────┐         │
│ ○ README 翻译│  └──────────────────────────────────────┘         │
│ + 新建       │  ┌ Thinking（折叠，流式灰字）───────────▾┐         │
│              │  └──────────────────────────────────────┘         │
│ ─────────    │  ┌ 🔧 Glob(**/*.cs) ✓ 7ms ▸ 展开结果 ───┐         │
│ 后台任务      │  └──────────────────────────────────────┘         │
│ ▸ sub:2 运行 │  ┌ 助手（Markdown 渲染，代码块带复制）──┐           │
│ ▸ cmd:1 运行 │  └──────────────────────────────────────┘         │
│              ├──────────────────────────────────────────────────┤
│ 变更文件      │  [输入框：斜杠命令补全 ↑↓历史 多行粘贴 ]  (发送/停止)│
│ M README.md  ├──────────────────────────────────────────────────┤
│ A src/App.cs │  状态栏: gpt-6-luna · think:high · ctx 38% · 🗂 D:\Projects\Altlas │
└──────────────┴──────────────────────────────────────────────────┘
```

核心视图与现有能力的映射：

| GUI 区域 | 复用的现有能力 | 新增 |
|---|---|---|
| 消息流（文本/思考/工具卡片） | `SetCallbacks` + `IToolObserver` + `MarkdownStreamRenderer` 的分块思想 | 工具结果可展开面板、代码块复制 |
| **Diff 视图**（GUI 独有的增值） | `FileSnapshotStore` 已有 turn 级快照 | unified diff 渲染 + "仅回滚某文件" |
| 输入框 | `HistoryStore`（上下键历史）；`CommandRegistry.Names/Suggest` 的补全与纠错逻辑 | Avalonia `AutoCompleteBox` |
| 状态栏 | `Session.UsageRatio`、`IsCompressed`、`Subagents.List()`、`Background.Running`（与 `Repl.MaybePrintStatus` 同一数据源） | — |
| 会话侧栏 | `SessionStore.List/Load/Save`（`/resume` 的底层） | 重命名/删除 |
| 模型侧栏/弹窗 | `ModelManager.TrySelectModel`、`Config.GetAllModelRefs` | 密钥来源提示（`/model` 空参已有逻辑） |
| 设置页 | `ConfigLocator`、`UserAuthStore` | JSON 编辑 + 校验 |
| 斜杠命令 | `CommandLibrary` 的行为改为 `ChatViewModel` 上的方法（clear/model/undo/context…），输出走消息流而非 renderer | — |

---

## 四、技术架构

### 4.1 工程结构（新增两个项目）

```
Altlas.slnx
├── Altlas.Core      (不动)
├── Altlas.Tools     (不动)
├── Altlas.Ui        (不动，CLI 专用)
├── Altlas.Host      (新) AgentRuntime / ModelManager / ConfigLocator / SubagentFactory 搬入
├── Altlas.Cli       (改引用 Altlas.Host，其余不动)
└── Altlas.Gui       (新) Avalonia 12.2 + CommunityToolkit.Mvvm
    ├── Models/          ChatItem 层次：UserItem / AssistantItem / ThinkingItem / ToolCallItem / SystemItem
    ├── Services/        AgentSessionService（包住 AgentRuntime 的主线程安全门面）
    ├── ViewModels/      MainViewModel, ChatViewModel, InputViewModel, StatusBarViewModel,
    │                    SessionsViewModel, ModelsViewModel, BackgroundTasksViewModel, DiffViewModel
    └── Views/           MainWindow, ChatView, MessageBubble, ToolCallCard, InputBar, DiffView, SettingsView
```

### 4.2 关键接缝：`AgentSessionService`（GUI 侧唯一的引擎入口）

```csharp
public sealed class AgentSessionService : IToolObserver, IDisposable
{
    private readonly AgentRuntime _runtime;
    private readonly ISubject<AgentEvent> _events = new Subject<AgentEvent>();

    public IObservable<AgentEvent> Events => _events;   // TextChunk/ThinkingChunk/ToolCall/
                                                        // ToolResult/TurnStarted/TurnEnded/
                                                        // Compressed/SubagentCompleted/Error

    public Task SendAsync(string input, CancellationToken ct) { ... } // TurnStarted → Engine.RunTurnAsync → TurnEnded
    public void Cancel();                                       // 等价 Ctrl+C：取消当前 turn CTS
    public bool SwitchModel(string modelRef);                   // runtime.TrySelectModel
    public Task<string> UndoAsync();                            // runtime.Snapshots + Engine 回滚
    // 会话：New / Save / Resume(id) / List()
}
```

- 构造时传 `toolObserver: this`，`SetCallbacks` 指向 `_events.OnNext`；
- 所有事件在 worker 线程产生，**订阅方（ViewModel）负责 `Dispatcher.UIThread.Post`**，
  service 本身保持线程无关，便于单元测试（复用 Altlas.Tests 的 mock 模式）。

### 4.3 流式渲染策略（性能关键点）

逐 token 触发布局会卡 UI。采用与 `MarkdownStreamRenderer` 一致的"按行提交"策略：

1. `TextChunk` 追加进当前 `AssistantItem.Draft`（普通 string，不通知）；
2. 一个 30–50ms 的 `DispatcherTimer` 把 `Draft` 提交为 `Markdown` 属性（一次 `OnPropertyChanged`）；
3. `Markdown.Avalonia` 的 `MarkdownMigrationEnabled=true` 做增量节点复用；
4. 回合结束（`TurnEnded`）强制 flush 一次，保证无残字。

工具卡片：`ToolCallItem` 初始为 running 态，`ToolResult` 事件按 `ToolName + 时序` 配对填充
summary / elapsed / outcome（`ToolResultInfo` 已带全部字段，`RawResult` 用于展开面板）。

### 4.4 取消与后台事件

- 取消：输入框"停止"按钮 / Esc → `_turnCts.Cancel()`（与 Repl 的 Ctrl+C 语义一致）；
- `Subagents.TaskCompleted`（worker 线程）→ 入队 → 主线程 drain → 向消息流插入
  `SystemItem("Subagent 'x' finished")`，点击可展开结果；
- 后台命令面板：`DispatcherTimer` 1s 轮询 `runtime.Background.Running` 的
  `ElapsedSeconds`（与 `BuildRunningSuffix` 同源数据）。

### 4.5 依赖清单

```xml
<!-- Altlas.Gui.csproj -->
<PackageReference Include="Avalonia" Version="12.2.1" />
<PackageReference Include="Avalonia.Desktop" Version="12.2.1" />
<PackageReference Include="Avalonia.Themes.Fluent" Version="12.2.1" />
<PackageReference Include="Avalonia.Fonts.Inter" Version="12.2.1" />
<PackageReference Include="Markdown.Avalonia.Tight" Version="12.*" />
<PackageReference Include="CommunityToolkit.Mvvm" Version="8.*" />
<!-- 可选，Phase 3 diff/编辑器用 -->
<PackageReference Include="Avalonia.AvaloniaEdit" Version="12.*" />
```

---

## 五、实施计划

| 阶段 | 内容 | 验收 | 预估 |
|---|---|---|---|
| **P0 重构** | 抽 `Altlas.Host`，Cli 改引用；`dotnet test` 全绿 | 行为零变化，311 测试通过 | 0.5–1 天 |
| **P1 MVP** | 窗口 + 消息流（用户/助手/思考/工具卡片）+ 输入框 + 取消 + 状态栏；`AgentSessionService`；Markdown 流式渲染 | 完成一次带工具调用的多轮对话，流畅无卡顿 | 2–3 天 |
| **P2 会话/模型** | 会话侧栏（new/resume/save）、模型切换弹窗、thinking 等级、斜杠命令 ViewModel 化（help/model/thinking/context/undo/clear/exit） | `/resume` 的 GUI 等价物可用 | 2 天 |
| **P3 增值** | Diff 视图（FileSnapshotStore → unified diff，逐文件回滚）、后台任务面板、设置页（编辑 config/auth JSON）、主题（深/浅） | undo 可视化 diff 正确 | 2–3 天 |
| **P4 打磨** | 输入历史、粘贴大文本折叠、代码块复制、错误横幅（复用 `RetryingChatClient` 的重试事件若暴露）、self-contained 发布 + 图标 | `dotnet publish -r win-x64 -p:PublishSingleFile=true` | 1–2 天 |

总计约 **8–12 人日** 到可日常使用的版本。

## 六、风险与对策

| 风险 | 等级 | 对策 |
|---|---|---|
| `AgentRuntime` 搬家引发 Cli 大面积 using 修改 | 低 | 纯机械 + 测试网兜底；命名空间一次性替换 |
| Markdown.Avalonia 对超长流式文档重排开销 | 中 | §4.3 批量提交；必要时降级为"完成一段渲染一段"（项目已有分块逻辑可移植） |
| 引擎回调线程与 UI 线程竞态 | 中 | 一切跨线程通信只经 `AgentSessionService` 的单一事件流；ViewModel 禁止直接碰 runtime |
| `CommandLibrary` 命令输出依赖 `IRenderer.Table` 等 | 低 | GUI 不复用 handler，改为 ViewModel 方法返回结构化数据（记录列表）再渲染 |
| 无 IDE 设计器拖拽 | 低 | Avalonia 预览器 + 直接写 XAML；本项目 UI 以列表/卡片为主，布局不复杂 |

## 七、被否决/暂缓的备选

- **MAUI Blazor Hybrid**：桌面端本质是 WebView2 壳，体积大、逐 token 流式经 JS 桥接有额外延迟；跨平台收益集中在移动端，而 agent 工具没有移动端需求。
- **WinUI 3**：Windows 原生体验最好，但绑死 Windows，与项目跨 shell/跨平台基因冲突。若明确只做 Windows，可作为 A 的等价替换，ViewModel 层设计不变。
- **本地 Web（`altlas serve`）**：暂缓而非否决。P4 之后若需要"远程机器跑 agent + 浏览器看"，基于 `AgentSessionService` 的事件流加一个 SSE/WebSocket 端点即可，前端直接复用 §3 的界面设计。

---

## 八、实施记录（方案落地后的实际情况）

### 8.1 与方案的差异

- **P0 重构**：`Altlas.Host` 抽取按计划完成（`AgentRuntime` / `ModelManager` / `ConfigLocator` / `SubagentFactory` 四件套搬入），Cli 改为引用 Host，行为零变化，测试数从 ~311 增至 322。
- **P1 MVP**：`AgentSessionService`（§4.2 的设计基本原样落地，唯一调整是构造后通过 `runtime.Guard.AddObserver(this)` 注册 observer，因为 service 由 runtime 构造而来）与 `MainViewModel` 完成；流式渲染采用 §4.3 的"Draft + DispatcherTimer 批量提交"策略。
- **P2 会话/模型**：会话侧栏、模型切换弹窗、thinking 等级、斜杠命令（help/clear/model/thinking/compact/undo/agents/config/exit）全部 ViewModel 化，未复用 Cli 的 `CommandLibrary` handler（按 §六风险表的对策执行）。
- **P3 增值**：Diff 视图（基于 turn 级快照）、后台任务面板（subagent + 后台命令）、深/浅主题切换均已实现。
- **P4 打磨**：尚未开始（输入历史、粘贴大文本折叠、代码块复制、self-contained 发布）。

### 8.2 关键实现位置

| 模块 | 文件 |
|---|---|
| 引擎门面（事件流） | `src/Altlas.Gui/Services/AgentSessionService.cs` |
| 聊天流 / 会话 / 模型 / diff VM | `src/Altlas.Gui/ViewModels/MainViewModel.cs` |
| 消息项层次 | `src/Altlas.Gui/Models/`（User / Assistant / Thinking / ToolCall / System） |
| 主窗口布局 | `src/Altlas.Gui/Views/MainWindow.axaml` |
| 依赖 | Avalonia 12.2.1 + Markdown.Avalonia.Tight 12.0.2 + CommunityToolkit.Mvvm 8.4.2 |

### 8.3 后续

- P4 打磨（发布单文件、图标、错误横幅）；
- 若需要 Web 版：`AgentSessionService` 的事件流直接加 SSE 端点即可，§3 界面设计可复用。

