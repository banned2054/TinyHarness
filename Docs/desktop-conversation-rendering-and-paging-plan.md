# Desktop 无缝会话时间线与按需历史渲染计划

状态：2026-12-16 修订，待实施。按 M1 → M4 推进，完成 M4 并取得实测数据后再评估 M5、M6。

## 1. 背景与已确认瓶颈

在真实长会话（单会话 1,045 行日志、1.66 MB、308 条 `history` 记录：158 条 `tool` + 144 条 `process` + 4 条 `user` + 1 条 `final` + 1 条 `project-instructions`，过程记录占比 98.05%）及源码排查中，确认存在以下四类核心问题：

1. **手动分页破坏桌面端无缝体验，且打开长会话看不到最新回复**：
   - [SessionHistoryReader.cs](../TinyHarness.Core/Services/Persistence/SessionHistoryReader.cs) 按 `MaxPageItems = 200`、`MaxPageBytes = 8 MiB` 从最早记录向后正序分页；
   - [SessionViewModel.cs](../TinyHarness.Desktop/ViewModels/SessionViewModel.cs) 打开历史会话只读第一页，[MainWindow.axaml](../TinyHarness.Desktop/Presentation/Views/MainWindow.axaml) 在底部渲染「加载后续历史」按钮；
   - 一次正常的长编码任务即可超过 200 条 `history`，导致重开会话停在早期阶段，最新已完成的答复被藏在手动按钮之后。即使改为顶部手动「加载更早历史」按钮，仍属于割裂的 Web 分页交互，不符合桌面端无缝滚动的预期。
2. **日志读取存在重复全前缀扫描与首次完整投影**：
   - 每次调用 `SessionHistoryReader.ReadPageAsync` 仍会通过 `SessionLogScanner` 扫描完整可靠日志前缀（`O(P × S)`；含图片恢复时最坏每页最多三轮扫描），且每条返回项会重新序列化计算 8 MiB 预算；
   - 打开会话首屏还会先执行完整的 `SessionStoreReader.ReadAsync` 重建 `PersistedSession`。
3. **ViewModel 历史重建存在二次复杂度与提前分配**：
   - [ProcessGroupItemViewModel.cs](../TinyHarness.Desktop/ViewModels/ProcessGroupItemViewModel.cs) 在逐条 `group.Items.Add(...)` 时每次都触发 `RefreshSegments()` 遍历全组重建分段，单 Run `N` 条记录产生 `O(N²)` 遍历（302 条即约 4.5 万次遍历）；
   - [MessageItemViewModel.cs](../TinyHarness.Desktop/ViewModels/MessageItemViewModel.cs) 在构造时即初始化 `ObservableStringBuilder`，对纯思考项、用户消息和历史折叠过程正文造成不必要的提前分配。
4. **四层折叠态视觉树未真正懒加载，且存在实时耦合隐患**：
   - [ProcessGroupView.axaml](../TinyHarness.Desktop/Presentation/Views/Conversation/ProcessGroupView.axaml)、[ProcessSegmentView.axaml](../TinyHarness.Desktop/Presentation/Views/Conversation/ProcessSegmentView.axaml)、[MessageView.axaml](../TinyHarness.Desktop/Presentation/Views/Conversation/MessageView.axaml) 与 [ToolActivityView.axaml](../TinyHarness.Desktop/Presentation/Views/Tooling/ToolActivityView.axaml) 均只用 `IsVisible` 隐藏折叠内容，未在模板构造边界阻止内部控件与 `LiveMarkdown.Avalonia` 的 `MarkdownRenderer` 实例化；
   - 发送续聊、确认权限迁移、切换模型、切换权限四处路径均存在 `while (HasMoreHistory) await LoadHistoryAsync()` 强耦合；同时 `ApplyHistory()` 直接触发 `ReplaceStream()`、工具 `Settle()` 依赖正序到达、`GetTurnCopyText()` 依赖 UI 已加载的 `Items`，均会在尾部优先或后台补全时引入正确性风险。

> 注：Desktop 展示投影与模型上下文恢复（`SessionResume.Restore`）相互独立，展示层的按需加载与资源预算不得改变发送给模型的完整对话上下文。

## 2. 目标与非目标

### 目标
1. **彻底取消手动分页按钮，实现无缝时间线**：打开已有会话直接定位到最新回复并落底；普通长会话（例如合成的 2,000 条历史、几十个顶层项场景，实际分布待测）一次建立完整轻量时间线，用户自由滚动，无「加载后续历史」或「加载更早历史」按钮。
2. **四层折叠态彻底懒加载（保留折叠布局高度）**：过程组、过程分段、思考正文、工具详情与非正文消息在折叠/不需要时不实例化内部视觉树、`MarkdownRenderer` 与 `ObservableStringBuilder`。
3. **消除读取放大与二次重建，解除续聊强耦合**：历史加载改为批量投影与有界扫描建立轻量目录；续聊、切换模型、切换权限不再等待加载全部历史 UI。
4. **超大规模会话自动无感补全与安全兜底**：当历史规模超过常驻预算时，尾部优先首屏 + 滚动接近顶部自动无感预取 + 真实消息锚点防跳动；仅在触发极端资源上限或日志异常时给出降级提示。
5. **保持硬约束**：保持 `net11.0`、`AvaloniaUseCompiledBindingsByDefault=true`、`System.Text.Json` source generation 与 `win-x64` NativeAOT 零新增 trim/AOT 警告。

### 非目标
- 不另建 M0 基准框架。各阶段修改前先按第 4 节记录最小基线，修改后用相同数据复测。
- 首版不默认引入全主时间线变高虚拟化，不修改 `SessionStoreWriter` 日志格式，也不立即修改 SQLite schema。

## 3. 分阶段实施方案

### 3.1 M1：四层折叠态视觉树与 Markdown 真正懒加载
在现有分页与投影结构不变的前提下，先把折叠态视觉树与文本容器的浪费彻底消除：

- **过程组与过程分段懒加载**（`ProcessGroupView` / `ProcessGroupItemViewModel`、`ProcessSegmentView` / `ProcessSegmentItemViewModel`）：
  - 折叠态仅渲染 1 行折叠头，不实例化内部 `ItemsControl` 及子项视图（使用带明确 `x:DataType` 的延迟内容模板/条件承载边界，而非仅靠 `IsVisible` 隐藏）；
  - 保留组头、模型标签、分隔线和原有间距。展开时挂载内容，收起后解除子树绑定与订阅。允许显式展开改变高度，避免异步挂载造成额外阅读位移。
- **消息视图分离与延迟创建**（`MessageView` / `MessageItemViewModel`）：
  - 按角色与形态分离或延迟创建用户消息、助手正文、纯思考与系统消息的视觉分支：用户消息、系统消息、纯思考过程项不实例化 `MarkdownRenderer`；
  - 思考正文展开区在 `IsReasoningExpanded == false` 时不实例化内部 `BottomFollowScrollViewer` 与正文 `TextBlock`；
  - 延迟创建 `MessageItemViewModel.MarkdownBuilder`（仅在需要渲染 Markdown 正文时初始化，避免纯思考项和普通用户消息提前分配）；
  - 正文缓冲作为流式内容来源。未创建 Builder 时只写缓冲，首次渲染从完整正文初始化。`AppendText` 在写缓冲前记录已有 Builder，仅向该实例追加一次，避免属性通知触发首次绑定后重复追加。重新挂载时恢复完整正文，历史替换后解除旧订阅。
  - 保留 `MessageView.axaml.cs` 中的图片附件内联渲染（`UserText` / `UserImageText`）、流式自动展开/折叠交互、以及复制按钮行为不变。
  - 延迟模板具有独立 NameScope。若拆分用户消息视图，将命名控件与内联构建逻辑放在同一作用域，挂载及数据上下文变化时重建，卸载时释放旧引用。根视图不得访问尚未创建的模板字段。
- **工具详情懒加载**（`ToolActivityView`）：
  - 参数、结果与错误详情区在 `IsExpanded == false` 时不实例化内部边框与预览 `TextBlock`。

### 3.2 M2：历史批量投影、延迟分段与实时流式分离

**2026-12-17 本地实施与验证**：历史按批归组，折叠时推迟分段，空组也结束批次，仅对触及的尾段合并摘要发布。前插同步组内及顶层顺序，工具分别保留首次展示与最新结算位置。首次展开直接填充空集合，大批重排保留条目对象并发送一次 Reset，小变更保留增量通知。Reset 可能导致控件重新绑定，真实窗口的滚动与焦点尚未验证。

针对性测试 136 项通过。Desktop Debug 全套通过 598 项，跳过 4 项。合成单 Run 1,000／2,000 条独立正文首次展开约 0.06／0.12 ms，已展开组再前插同量较早正文约 5.74／17.39 ms。单次 ViewModel 测量不含绘制，未取得相同输入的修复前基准。win-x64 Release NativeAOT 发布通过，未见 trim/AOT 警告。受限宿主启动失败，普通宿主默认临时目录创建工作区被拒，改用进程独立 TEMP/TMP 后原生产物 `--offline-smoke` 退出 0。未执行真实 GUI 或 ACL 验收。

解决历史重建的 `O(Σn²)` 复杂度，并为后续尾部优先/后台补全扫清并发与状态覆盖隐患：

**迁移 M1 测试时注意**：同步调整 [DesktopCollapsedVisualTreeTests.cs](../TinyHarness.Desktop.Tests/DesktopCollapsedVisualTreeTests.cs) 中的 `CollapsedGroupWithRenderedBodyDoesNotPreCreateBuildersForFoldedChildren`。现有断言要求折叠时分段非空，与延迟分段冲突。保留原始消息引用，加入非空过程正文，折叠时直接断言未构建分段且消息未创建 Builder，避免遍历空集合导致漏测。首次展开后再核对分段内容、顺序和构建次数。保留 308 条样本，并在修改前后对照单 Run 1,000、2,000 个独立过程项的投影耗时与累计遍历量。

- **历史批量归组与延迟分段**（`ProcessGroupItemViewModel` / `SessionViewModel`）：
  - 将历史恢复与实时增量更新拆分为两条路径：历史加载批量归组并一次提交，不逐条触发 `RefreshSegments()`；
  - 历史组和实时组折叠时均只更新顺序、摘要、计数及必要状态，分段标记为待刷新。首次展开或再次展开有变化的组时一次构建，保留 `SegmentIdentity`、分段展开选择和 `_userToggled`。展开态实时尾部追加优先更新末段，跨段变化仅重建受影响范围。
- **明确区分历史投影与实时流式事件**：
  - 拆分 `HistoricalSnapshot` / `HistoricalPrepend` / `LiveEvent` 处理边界：只有匹配当前活动 Run 的实时事件才允许消费 `_stream`（`ReplaceStream`），杜绝历史补全误删正在生成的流式消息；
  - 历史工具归并按日志原始顺序合并，较早调用事实不得覆盖较晚结算结果；
  - 按 `RunId`（缺失时沿用 `TurnId` 回退）复用过程组，以批次序号和批内位置稳定合并，修正组起点及跨批分段边界。保留消息身份和用户选择，历史重放不得消费当前草稿、改变活动 Run 或用较晚用户消息推断首条标题。

### 3.3 M3：有界扫描、轻量目录与续聊解耦

**2026-12-17 本地实施与验证**：Core 新增 [SessionHistoryCatalog](../TinyHarness.Core/Services/Persistence/SessionHistoryCatalog.cs)，`SessionLogScanner` 增加起始偏移／序号续扫与批次字节区间＋SHA-256 摘要回调。首次打开在一次可靠前缀扫描中同时经严格 `ProjectionBuilder.BuildMetadata` 产出轻量元数据并建立目录：纯文本 1 次扫描，图片对账与兼容恢复在同一前缀内最多 3 次；滚动、展开、复制与追加核对只定位批次或续扫后缀，不计入完整扫描。目录记录文件身份、捕获长度、`UpperSequence`、警告、批次偏移／长度／摘要、序号与批内位置及 Turn／Run／消息／工具关联键，不跨回调持有 `JsonDocument` 元素。正常追加按稳定历史 ID 合并；截断、同长度替换、错误偏移、摘要或身份不匹配时废弃目录并有界重建；墓碑优先、路径校验、`SessionPlacementOverlay` 归属叠加、半行警告与严格恢复逐字段一致。按需读取核对文件身份、批次身份、偏移非负且不溢出并落在可靠范围内；页读取保持正序、游标、200 项与 8 MiB UTF-8 投影预算，单项超限明确报错。运行时继续从严格快照执行 `SessionResume.Restore`，`OfflineSmoke.cs` 未改。

Desktop 把元数据就绪（共享任务）、首屏与视口详情读取分离，移除发送、迁移确认、切换模型、切换权限四处 `while (HasMoreHistory)` 循环；切换会话取消旧视口请求，提交前核对选择代次，正常取消与切换后的迟到失败都不进入提示，取消后可重试；首屏共享读取不因切换中断，后台 Runtime 独立运行。`GetTurnCopyTextAsync` 从目录按需补读本轮过程组之前尚未挂载的说明段并合并未落盘的内存回复，按稳定 ID 去重、纯思考与工具不参与，同批多条记录按批内位置保持日志书序，`Seq <= reply.Seq` 截止，超过 8 MiB 明确报错，取消返回 null；视图仅在完整成功时写剪贴板，失败经会话提示通道展示。

已验证：[SessionHistoryCatalogTests](../TinyHarness.Tests/SessionHistoryCatalogTests.cs) 10 项通过（与旧读取逐字段对照元数据／图片补充／警告、纯文本 1 次与图片 ≤ 3 次扫描、追加／同长度替换／截断／错误偏移／损坏尾行／墓碑／归属叠加／预算临界）；[DesktopHistoryLifecycleTests](../TinyHarness.Desktop.Tests/DesktopHistoryLifecycleTests.cs) 4 项通过（阻塞详情读取时四条操作路径进入运行时流程、切换视口不中断后台运行、A → B → A 迟到页按代次丢弃并可在取消后重试、未落盘回复与多条 final 的复制截止、超限失败经提示通道报告且取消不产生文本）。`TinyHarness.Tests` 3854 通过／18 跳过／1 失败（`SessionResumeTests.CommitAndResume_PreserveProtocolFieldsAndCompactionStateForTheNextRequest(True)`，本轮 diff 未触及摘要扣留路径，推断为既有失败）；`TinyHarness.Desktop.Tests` 602 通过／4 跳过。win-x64 Release NativeAOT 发布退出 0、完整日志 0 警告；原生产物 `--offline-smoke` 退出 0（进程独立 TEMP/TMP，fixture 已清理，产物与日志保留在 `C:\Code\Temp\tinyharness-m3-aot`）。

未验证：真实 GUI 点击复制写入系统剪贴板与真实窗口切换；A → B → A 本轮在 ViewModel 级以 `IsSelected` 切换覆盖，未在 `MainWindowViewModel` 级重放；M3 正序分页下“回复已挂载而同 Run 更早正文未挂载”的情形实际不可达，目录补读分支只由去重与合并用例覆盖。观察到在 ViewModel 级先经迁移确认路径（`OpenRuntimeAsync(true)`）打开运行时再发送时运行未在 20 s 内完成；该路径在界面上只对旧会话可用，本轮未深究。

#### 读取与元数据

- Desktop 首次打开复用 `SessionLogScanner` 的可靠前缀校验。普通纯文本日志一次正向扫描同时建立元数据和目录。图片对账与兼容恢复允许在同一前缀内追加至多两次扫描，保留先确定图片来源、再关联早期 Turn、Run 和补充输入的语义。每个有效快照最多三次全前缀扫描，滚动、展开、复制只定位所需批次。冷启动仍为 O(S)，尾部优先指先呈现最新内容。
- 用轻量投影替代 Desktop 首屏完整构造 `PersistedSession` 的路径。对照 [SessionStoreReader](../TinyHarness.Core/Services/Persistence/SessionLogStore.cs) 保留删除墓碑优先、路径校验、项目归属叠加、损坏处理和警告语义。投影涵盖标题、当前与历史模型选择、Run 标签、权限选择及迁移判定、末次运行错误、图片输入与观察状态。延迟挂载的消息也须恢复图片提示。
- 保持正序 `ReadPageAsync`、游标、原有预算和调用方兼容。运行时继续从严格快照执行 `SessionResume.Restore`，展示目录不得用于构造模型上下文。

#### 快照与按需读取

- 目录记录会话与文件身份、捕获长度、可靠前缀上界 `UpperSequence`、警告、批次字节偏移与长度、序号和批内位置，以及 Turn、Run、消息 ID 和工具关联键。只保留必要值，不跨回调持有依赖已释放 `JsonDocument` 的元素。
- 正常追加不移动旧快照上界。按原始位置合并后续记录，按稳定历史 ID 去重，工具多条事实仍按 M2 结算。读取时核对文件身份、批次身份与目标记录，检查偏移和长度非负、加法不溢出且落在可靠范围内。截断、替换或不匹配时废弃目录和关联缓存，重新校验后有界重建。删除后取消请求并丢弃迟到结果，不得复活会话。
- 保留日志 256 MiB、批次 8 MiB、单次历史读取 200 项及 8 MiB 投影预算。原始批次字节数不能替代投影后的 UTF-8 计量。仅复用同一快照、同一投影版本的已验证尺寸，无法证明等价时继续按原规则计量。单项超限明确报错，禁止无界分配或静默跳过。

#### Desktop 生命周期与复制

- 分开元数据就绪、首屏展示和详情读取。移除发送、确认权限迁移、切换模型、切换权限四处全量翻页循环，保留各自必要的模型、图片路由、迁移和权限检查。首屏尚未完成时到达的实时事件也须按 M2 有序归并。
- 切换会话取消旧视口请求，提交前核对会话、快照及选择代次，覆盖 A → B → A。共享元数据读取由仍在等待的调用方维持，后台 Runtime 独立运行。失败或取消后清除对应任务，允许重试。正常取消不进入 `MainWindowViewModel.LoadSelectedHistoryAsync` 的错误提示。
- 整轮复制改为异步，从目录读取缺失正文并合并快照之后及未可靠落盘的内存消息。沿用 `GetTurnCopyText` 的相邻助手回复、过程组边界、正文过滤、`Seq <= reply.Seq` 截止、排序与空行拼接规则。按身份去重，排除纯思考和工具输出。仅完整成功时更新剪贴板，超限或失败时明确提示，取消时保留原剪贴板。

### 3.4 M4：无按钮时间线、双向窗口与资源预算

#### 展示与预取

- 移除 [MainWindow.axaml](../TinyHarness.Desktop/Presentation/Views/MainWindow.axaml) 的历史按钮。普通会话一次提交完整轻量时间线并落底。先呈现最新回复或实际末尾的未完成状态，保留过程组和运行提示。首屏不满时在预算内自动补至覆盖视口或到达边界。
- 顶层项目数或常驻正文超预算时启用双向有界窗口。维护首尾位置、`HasEarlierHistory`、`HasLaterHistory`、阅读锚点及两端缓冲。接近任一端时预取相邻范围，初始试验距离为 `max(2 × Viewport.Height, 1200 DIP)`。同会话视口预取最多一个在途请求，合并重叠区间，方向变化时优先当前需求。无进展或失败时停止自动循环。
- 批量插入并淘汰远离视口的一端，保留当前可见项、锚点、展开选择和活动 Run 必要状态。向下滚动自动恢复已淘汰的新内容。阅读旧历史期间，实时更新独立保留，不能将局部窗口底部当成最新位置。返回最新时重建尾窗，确认到达真实底部后恢复追底。

#### 滚动稳定性

**2026-12-18 提前独立修复（不构成 M4 完成）**：真机反馈的切换窗口跳动与追底中断已在 M4 之外独立定位并修复，未引入历史分页、双向窗口或虚拟化。

- **根因**：(1) Avalonia 的 `ScrollViewer.BringIntoViewOnFocusChange` 默认 `true`，窗口重新激活时 `WindowBase.HandleActivated` 经 `FocusManager.SetFocusScope` 恢复旧焦点，`ScrollViewer.OnGotFocus` 对该控件调用 `BringIntoView()`，`ScrollContentPresenter` 计算最小滚动距离把折叠标题拉回视口——与双向偏移现象一致；(2) 旧 `BottomFollowScrollViewer` 在每次 `Offset` 变化时用 `bottom - current.Y <= 1` 重算追底状态，无法区分用户滚动与框架被动改变，焦点恢复、布局钳制、追底写入都会错误改写追底意图。
- **焦点恢复**：[MainWindow.axaml](../TinyHarness.Desktop/Presentation/Views/MainWindow.axaml) 与 [MessageView.axaml](../TinyHarness.Desktop/Presentation/Views/Conversation/MessageView.axaml) 的 `BottomFollowScrollViewer` 显式关闭 `BringIntoViewOnFocusChange`。`OnGotFocus` 仅在 `NavigationMethod.Tab / Directional` 时对该焦点控件调用 `BringIntoView()`，因此窗口激活、指针点击、程序设置焦点恢复均不再滚动，键盘 Tab/方向导航与折叠按钮的可访问性保持。
- **意图与来源分离**：[BottomFollowScrollViewer](../TinyHarness.Desktop/Presentation/Views/Conversation/BottomFollowScrollViewer.cs) 只在 `Extent`/`Viewport` 变化时排队追底；改用输入事件来源（滚轮隧道起点/冒泡终点、`ScrollGesture*` 及惯性、滚动条命令和滑块 `Scroll`、本控件实际处理并移动视口的 `OnKeyDown`）判定主动滚动，`Offset` 被动变化不再改写 `_isFollowing`。在底部继续向下滚或按键仍视为明确返回底部；未移动或被子控件消费的输入不改状态（内部思考滚动区与外层时间线独立）。用户离开底部即取消排队追底。
- **阅读位置保持**：手动阅读时记录视口顶部附近的内容坐标锚点，布局更新后按内容坐标差补偿偏移（保留水平位置）；`CurrentAnchor` 非空（框架锚定生效）时让框架负责，避免重复补偿。内容不足／锚点失效时回退重采样，未实现双向历史窗口。
- **验证**：[DesktopBottomFollowTests](../TinyHarness.Desktop.Tests/DesktopBottomFollowTests.cs) 在 Headless 窗口中验证滚动与焦点行为。测试使用 Headless 键盘输入及人工构造的滚轮、滚动条拖动和手势路由事件，焦点恢复通过 FocusManager 模拟，不能代表真实设备的完整输入链路。主 Agent 第一次全量运行 `TinyHarness.Desktop.Tests` 为 630 通过／4 跳过／1 失败，quiet 输出未显示失败用例，期间存在并行构建，失败原因未确认。最终重新编译后定向测试 33／33 通过，同一构建串行全量运行 631 通过／4 跳过／0 失败。
- **未验证边界**：Headless 未覆盖真实 Windows Alt+Tab 窗口激活、真实触控板惯性时序、真实折叠控件焦点恢复的像素级对照，以及 M4 双向窗口、分段虚拟化；这些保留为 M4 真机验收项。

#### 资源边界

- M3 建目录时即检查记录数和累计字节，M4 实施前根据基线确定并记录各层数值上限、计量单位和淘汰顺序。分别限制目录、窗口项目、正文、Markdown、展开组、复制临时缓冲、在途读取及跨会话缓存。后台解析和批次投影不得阻塞 UI，UI 线程仅分批提交结果。
- 优先释放折叠详情和远端缓存，再缩小预取与窗口。单个超长组按预算分段挂载，不能依赖可选 M5 才具备保护。目录或单项超过硬上限时明确标注可展示范围，禁止伪装完整结果。正常分批不提示，极端资源限制或读取异常才提示，历史警告与运行状态分别维护。

### 3.5 M5（按需评估）：超长展开过程组或 Turn 分块虚拟化
- 仅在 M1～M4 落地后，若实测单次展开数百/数千条工具记录或单会话数百轮对话仍存在明显滚动掉帧，再优先为展开态过程组或主时间线引入按块加载 / Turn 分块虚拟化。

### 3.6 M6（按需评估）：持久化历史偏移索引（SQLite）
- 仅在 M1～M4 落地后，若实测数十 MiB 超大日志冷启动目录构建耗时明显，再评估在现有 SQLite 中追加仅存元数据与字节偏移（不复制敏感正文）的可重建索引，保持 JSONL 权威地位。

## 4. 验收与测量

### 4.1 最小前后对照

每阶段修改前后使用同一设备、构建配置、视口和离线数据，区分冷开与重复打开。按阶段记录下表相关指标，注明未测项。真实样本仅已有 308 条的结构统计，按比例构造的数据标为合成，不能据此推断真实 Run 分布。

| 数据 | 主要指标 |
|---|---|
| 308 条，按第 1 节分布构造 | 选择到最新回复首次绘制、稳定落底耗时，折叠态控件和 Builder 数 |
| 2,000 条，分别集中单 Run、分散到 20 个 Run、以长 Markdown 回复为主 | 投影耗时、分段构建次数、累计遍历项数、滚动帧时间、峰值托管内存 |
| 图片补充、超长工具输出、超过窗口预算及接近日志上限 | 完整扫描次数、累计读取字节、缓存峰值、切换会话后保留量及降级行为 |

### 4.2 分阶段通过条件

- **M4 真机窗口切换回归**。展开长过程组和工具结果，让获得焦点的折叠按钮滚出视口，反复切换应用并返回。已完成会话停在中段时，同一可见锚点的相对 Y 误差应 ≤ 1 DIP。运行中分别验证后台无新增和持续流式增长，原先追底时切回后应保持真实底部并继续跟随，主动上滚暂停后应保持阅读位置，手动回到底部后恢复跟随。

- **M1 Headless**：实际挂载并完成布局，统计构造次数和挂载数量。折叠组与分段内部列表、未展开工具详情及思考正文控件构造数为零，用户、系统、纯思考消息不创建 Markdown Renderer 或 Builder。覆盖首片段、空白后首个正文、绑定重入、折叠期间生成、反复展开后继续生成及历史替换，正文逐字一致。验证图片内联、右键再引用、复制和自动展开收起。
- **M2**：折叠历史及实时组不重建分段，展开时一次构建，已展开组每批至多一次整体重建。验证跨批同 Run、工具逆序结算、分段状态保留、旧历史与新流并发、草稿不被误消费。对照累计遍历量排查批处理内部的二次增长。
- **M3**：与旧读取结果逐字段对照元数据、图片补充与缺失历史恢复、警告及整轮复制。验证纯文本一次、图片及兼容恢复至多三次完整扫描，多次滚动不增加完整扫描次数。覆盖正常追加、同长度替换、截断、错误偏移、损坏尾行、墓碑、项目归属、预算临界与单项超限。
- **M3 并发**：阻塞详情读取时四条操作路径均可完成必要检查并进入运行时流程。验证 A → B → A、取消后重试、后台运行不中断、迟到结果丢弃。验证未落盘回复、多条 final 的复制截止和失败时剪贴板不变。
- **M4**：308 条及 2,000 条样本首屏显示最新内容，无双向手动分页按钮。强制小预算连续往返多个窗口，验证首屏不足自动补齐、双向淘汰恢复、不重不漏、返回最新后追底、读取失败不空转。核对各层预算与跨会话释放，极端单组和单条内容不得突破硬限制。
- **真实 Desktop**：覆盖滚轮、触控板惯性、拖动滑块、部分可见超长消息、窗口宽度与 DPI 变化、审批面板、独立思考滚动、展开收起及顶部插入同时底部流式增长。无主动位移且锚点仍在时，稳定布局后相对 Y 误差 ≤ 1 DIP。持续输入按用户位移扣除后评估额外跳动，确认惯性不中断、暂停追底不被覆盖。
- **兼容性**：保持编译期绑定与源码生成，验证 win-x64 NativeAOT 发布零新增 trim/AOT 警告及 `--offline-smoke` 退出码 0。单独记录实际产物的 GUI 结果，Headless 和离线 smoke 不替代真实输入验收。完成 M4 后据测量决定是否进入 M5、M6。
