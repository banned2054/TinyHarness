# Desktop 会话渲染懒加载与尾部优先分页计划

状态：后续方案（2026-11-27 登记，待 `runtime-tmp-v2` 完成后排期实施）。

## 1. 背景与现场问题

2026-11-26 ～ 2026-11-27 在真实长会话（单会话 1,045 行日志、1.66 MB、308 条 `history` 记录：158 条 `tool` + 144 条 `process` + 4 条 `user` + 1 条 `final` + 1 条 `project-instructions`）中暴露出两类 Desktop 展示与性能问题：

1. **重开超长会话停在最早前 200 条，最新回复不可见**：
   - [SessionHistoryReader.cs](../TinyHarness.Core/Services/Persistence/SessionHistoryReader.cs) 按每页上限 `MaxPageItems = 200`、`MaxPageBytes = 8 MiB` 从最早记录向后正序分页；
   - [SessionViewModel.cs](../TinyHarness.Desktop/ViewModels/SessionViewModel.cs) 打开历史会话只读第一页，[MainWindow.axaml](../TinyHarness.Desktop/Presentation/Views/MainWindow.axaml) 在底部渲染「加载后续历史」按钮；
   - 结果超过 200 条 `history`（长编码任务约 100 步即触发，因每轮思考 `process` 与每次工具 `tool` 各占 1 条）的会话重开时停在较早阶段，最新已完成的答复被藏在分页按钮之后，容易误判为未完成或卡在旧错误上。
2. **折叠态提前实例化全部视觉树，直接放开分页上限存在卡顿与内存风险**：
   - 主时间线为 `BottomFollowScrollViewer` → `StackPanel` → `ItemsControl`，无 UI 虚拟化；
   - [ProcessGroupView.axaml](../TinyHarness.Desktop/Presentation/Views/Conversation/ProcessGroupView.axaml) 仅用 `IsVisible="{Binding IsExpanded}"` 隐藏折叠内容，内部 `ItemsControl` 在折叠态已将全部过程消息与工具卡实例化；
   - [MessageView.axaml](../TinyHarness.Desktop/Presentation/Views/Conversation/MessageView.axaml) 与 [ToolActivityView.axaml](../TinyHarness.Desktop/Presentation/Views/Tooling/ToolActivityView.axaml) 的思考正文、工具参数/结果详情同样在折叠态常驻视觉树，且每条 `MessageView` 均实例化完整的用户/助手分支、`Path` 图标、`BottomFollowScrollViewer` 与 `LiveMarkdown.Avalonia` 的 `MarkdownRenderer`。

> 注：该分页仅影响 Desktop UI 投影展示，不影响恢复后发送给模型的完整对话上下文。

## 2. 目标与非目标

### 目标
1. **折叠态彻底懒加载（零尺寸跳变）**：过程组、思考正文与工具详情在折叠状态下不实例化内部子控件与 `MarkdownRenderer`，显著降低视觉节点与内存占用。
2. **尾部优先历史分页（打开即看最新）**：打开已有会话默认从最新记录往回加载并落底；向上回溯时按需点击顶部「加载更早历史」（与 [Conversation.axaml](../TinyHarness.Desktop/Presentation/Styles/Conversation.axaml) 原定样式注释对齐），并通过锚点补偿保持当前阅读位置不跳动。
3. **保留安全预算边界与离线/NativeAOT 兼容性**：不引入无界内存加载，保持编译期绑定（`AvaloniaUseCompiledBindingsByDefault`）与零 trim/AOT 警告。

### 非目标
- 首版不默认引入全主时间线变高虚拟化，避免与 `BottomFollowScrollViewer` 流式追底及变高 Markdown/代码块测量产生滚动抖动；仅在单会话数百轮以上仍出现明显主列表瓶颈时作为可选阶段评估。
- 不改变底层 `SessionStoreWriter` 日志格式或发送给模型的上下文历史构造逻辑。

## 3. 核心优化方案

### 3.1 阶段 1：折叠态视觉树懒加载（优先落地、零跳变）
- **过程组懒加载**（`ProcessGroupView` / `ProcessGroupItemViewModel`）：
  - 折叠时仅渲染 1 行折叠头，不挂载内部 `ItemsControl` 的子项视图（例如展开时才暴露 `VisibleSegmentedItems` 或使用条件模板创建内容）；
  - 折叠态原本就不占布局高度，卸载/延迟创建子项不会造成任何尺寸跳变；
  - 对 300+ 条过程记录的长会话，折叠态主时间线视觉节点可削减 95% 以上。
- **消息与工具详情懒加载**（`MessageView` / `ToolActivityView`）：
  - `MessageView`：用户消息、助手正文与纯思考过程按角色/形态分离模板或延迟构建 `MarkdownRenderer`（纯思考过程项不创建 `MarkdownRenderer`）；思考正文展开区在 `IsReasoningExpanded == false` 时不实例化内部 `BottomFollowScrollViewer` 与文本块；
  - `ToolActivityView`：参数与结果详情区在 `IsExpanded == false` 时不实例化内部预览控件；
  - 保持流式生成中自动展开/折叠既有交互与复制（`GetTurnCopyText`）行为不变。

### 3.2 阶段 2：尾部优先历史分页与顶部锚点补偿
- **Core 层倒序/尾部页读取**（`SessionHistoryReader`）：
  - 补充从日志尾部向前读取一页的能力（仍受 `MaxPageItems` 与 `MaxPageBytes` 内存预算保护），返回按时间正序排列的末尾页面与指向更早记录的稳定游标；
  - 保留原有正序接口与既有游标契约不破坏调用方/测试，或明确迁移策略。
- **Desktop 顶部「加载更早历史」与锚点补偿**（`SessionViewModel` / `MainWindow.axaml` / `BottomFollowScrollViewer`）：
  - 打开会话默认加载最新一页并贴底显示；
  - 将分页按钮移至时间线顶部（「加载更早历史」），前置插入更早历史页时保留同一 `RunId` 过程组的跨页合并语义（避免把同一个 `Run` 拆成两个过程组）；
  - 前置插入完成后，在同一布局帧按 `Extent.Height` 增量 Δh 同步补偿 `ScrollViewer.Offset.Y += Δh`，确保用户当前视野内的消息不发生跳变；
  - 核对续聊启动路径（当前 `OpenRuntimeAsync` 前会循环拉完剩余历史）在尾部优先分页下的行为，避免无必要阻塞或重复插入。

### 3.3 阶段 3（按需评估）：超长主时间线与超长展开过程组虚拟化
- 仅在阶段 1 + 阶段 2 落地后，若仍出现单会话数百轮对话或单次展开上百条工具记录时的滚动卡顿，再评估：
  - 为展开态 `ProcessGroupView` 内部或主时间线引入 `VirtualizingStackPanel` + 已测高度缓存；
  - 处理变高项向上滚动时的锚点补偿与 `BottomFollowScrollViewer` 流式追底互斥规则。

## 4. 验收要点（待实施时细化）

- **离线单元测试（`TinyHarness.Tests` / `TinyHarness.Desktop.Tests`）**：
  - 尾部优先分页的边界条件（少于 1 页、恰好 1 页、跨多页、字节预算截断、跨页同一 `RunId` 过程组合并、不重不漏）；
  - 折叠态懒加载下 `GetTurnCopyText`、流式替换 `ReplaceStream` 与展开/折叠切换状态保持。
- **Desktop 验证**：
  - 打开 300+ 条 `history` 的真实长会话样本时，首屏直接定位到最新回复，无需手动翻页；
  - 顶部点击「加载更早历史」时，当前阅读锚点无明显跳变；
  - NativeAOT 发布（`win-x64`）零新增 trim/AOT 警告，`--offline-smoke` 退出码 `0`。
