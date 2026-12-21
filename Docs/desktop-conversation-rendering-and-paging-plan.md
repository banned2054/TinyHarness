# Desktop 无缝会话时间线与按需历史渲染计划

状态：M1～M4 已有本地实现和阶段验收记录，真实长会话与 Windows 交互仍有未验项。2026-12-21 新增与[会话存储重构计划](session-storage-refactor-plan.md#timeline)的衔接草案，M5、M6 尚未实施。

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

<a id="history-trace"></a>
#### 长会话冷加载与滚动诊断

默认关闭。先退出已有 Desktop 实例，再在待测版本的发布目录用 PowerShell 7.4 及以上启动。环境变量只传给本次启动的进程，输出目录须已存在且可写。

```powershell
$trace = New-Item -ItemType Directory -Force -Path (Join-Path $env:TEMP 'TinyHarness-HistoryTrace')
Start-Process -FilePath '.\TinyHarness.Desktop.exe' -Environment @{ TINYHARNESS_HISTORY_TRACE = $trace.FullName }
$trace.FullName
```

打开目标会话一次，不滚动、不展开过程组，等内容停止跳动后再等几秒，正常退出。每次进程启动生成独立的 `tinyharness-history-*.jsonl`。比较时保持相同窗口大小、缩放和展开状态，每轮重新启动。进程冷启动不保证系统文件缓存为空。诊断会增加少量开销，分析后可删除对应日志。

按 `session` 和 `selection` 区分匿名会话及本次选中，按 `timestamp_ms` 相对于 `Selection` 的差值对齐。先看 `Catalog` 和各页 `Page` 的耗时，再看 `Projection` 的同步提交开销。方向 0、1、2 分别为尾页、更早、更晚。`FirstPage` 是首批提交完成，实际显示还要等布局。不要把嵌套或重叠的耗时直接相加。

排查闪烁时对照 `Scroll`、`Layout` 与相邻的投影事件。来源 `source` 为 0 偏移变化、1 滚轮、2 手势、3 滚动条、4 键盘、5 追底、6 锚点补偿、7 布局回调。查看 `extent - viewport - offset` 和 `following`、`has_later`，仅在 `anchor_valid` 为真时使用 `anchor_y`。布局回调耗时不等于整帧渲染耗时。若末尾 `Summary.count` 非零，说明有事件丢失。

`Fresh` 记录后续读取前的目录刷新检查。`FirstLayout`（来源 9）是首批就绪后的第一次布局回调。`StableLayout`（来源 8）表示布局回调已暂停约 200 ms，可重复出现，耗时包含等待时间。二者均从选中时计时，无法判断屏幕实际呈现时刻。投影事件中 `allocated_bytes` 是当前线程本批分配增量，`process_allocated_bytes` 和分代 GC 次数为进程累计值，需与选中时的基线相减。

诊断验证使用仓库 `.tmp/history-trace-288fc`，保留一份 win-x64 诊断版、启动脚本和日志目录供本次复现使用。6 项诊断测试通过，包含离线历史和 Headless 滚动控件。NativeAOT 发布未见 trim/AOT 警告，普通宿主 `--offline-smoke` 退出 0，该入口跳过 GUI 诊断初始化。真实长会话仍待采样。

#### M4 复审与实施记录

**2026-12-18 冷加载补页闪烁**。原诊断日志中匿名会话 6 在 239 ms 内追底 5 次，追底开启时有 5 次布局回调仍偏离底部。主时间线已在内容或视口尺寸变化时同步校正纵向偏移，保留排队复核、主动上滚和未到真实尾部的保护。内层思考区沿用原时序。Headless 新增两项测试，检查派发队列执行前的尾部坐标、视口上报、主动阅读和恢复追底。关闭同步校正时两项均失败，恢复后 Release 历史、追底及折叠视觉树定向测试 119/119 通过。win-x64 NativeAOT 发布及普通宿主离线 smoke 通过。仓库 `.tmp/history-follow-2890b` 保留一份对照版、启动脚本及验证日志，`work` 为本轮临时测试目录。原诊断版和日志保留，真实长会话的屏幕闪烁仍待复测。

**2026-12-18 复审修复**。过程组淘汰时释放工具多条事实与截断记录的去重身份。实时追加检查窗口预算，Run 结束后刷新目录并收敛已完成组，对尚未确认能读回的实时内容保留保护。纯实时会话按连续的目录记录建立回读边界。双端预取范围重叠时保持读取方向，阅读方向改变后允许反向读取。视口变化允许失败重试，成功后清除失败提示。滚动控件在仍有较新历史时暂停追底，读到真实尾部后可手动滚到底部恢复跟随。

本轮 Desktop 全量在沙箱内通过 649 项、跳过 4 项、失败 5 项（两个跨进程探针初始化失败、三个 HTTP 监听句柄无效），相同构建的这 5 项在普通宿主单独复跑全部通过。win-x64 NativeAOT 发布未见 trim/AOT 警告，沙箱内原生进程初始化失败，普通宿主离线 smoke 输出 `PASS desktop`，退出码 0，未包含沙箱探针。真机项仍待验收。本轮临时发布和测试使用仓库 `.tmp/m4review-288d6`，验证后清理。

**2026-12-18 本地实施与验证**。Core 在 [SessionHistoryCatalog](../TinyHarness.Core/Services/Persistence/SessionHistoryCatalog.cs) 增加 `ReadWindowAsync`（尾部／更早／更晚三种方向，条目数与 UTF-8 投影字节预算先到者截止，单项超限记入 `Overflow` 报告而不抛出，结果始终正序并附带目录真实批内位置与两端 `HasEarlier`/`HasLater`），`DescribeRange` 按展示位置二分给出两端是否仍有未覆盖记录；目录条目硬上限 50,000 条，超限一次丢弃最旧四分之一并裁剪未再被引用的批次，`TruncationNotice` 与日志半行等读取警告分开维护。Desktop 新增 [SessionViewModel.HistoryWindow.cs](../TinyHarness.Desktop/ViewModels/SessionViewModel.HistoryWindow.cs)：首屏按目录条目数选择完整时间线或尾部有界窗口，`PumpViewportAsync` 单在途合并、方向变化优先当前需求、无进展（边界未严格前移）不提交窗口并停该方向、读取失败只写独立 `HistoryNotice` 并停自动循环、视口或目录变化后重新允许；淘汰只从选定远端进行，远端最外项属于可见键区间、活动 Run 组或流式消息时停止并允许暂时超预算，覆盖位置随剩余窗口挂载项更新，使被淘汰内容可由相邻窗口读回；单组 400 项／4 MiB 上限豁免活动 Run 组，超出计数在组头标注；跨会话预算 3 个未选中会话，按最近未选中顺序释放目录与非实时历史。视图侧移除 `MainWindow.axaml` 的两个历史按钮并新增独立历史警告行，[BottomFollowScrollViewer](../TinyHarness.Desktop/Presentation/Views/Conversation/BottomFollowScrollViewer.cs) 在布局稳定后以 `ViewportChangedCommand` 上报 `TimelineViewport`（几何变化超过半 DIP 才重算，可见键区间取相交会话条目容器的最值），锚点补偿与焦点恢复抑制保持不变。

已验证：`SessionHistoryCatalogTests` 20 项（新增窗口相接往返不重不漏、字节预算截止与 `Overflow`、请求校验、条目上限丢弃与批次裁剪）；`DesktopHistoryWindowTests` 9 项（308 条与 2,000 条分布样本首屏最新回复且无按钮、小预算连续往返不重不漏、首屏不满自动补齐、阅读旧历史期间实时更新独立且返回最新读回、读取失败不写运行状态且不空转、极端单条／单组明确标注、跨会话释放与重建、双向插入期间阅读锚点稳定）；`TinyHarness.Desktop.Tests` 全量 640 通过／4 跳过／0 失败；`TinyHarness.Tests` 全量 3,864 通过／18 跳过／1 失败（仅 M3 已记录的 `SessionResumeTests.CommitAndResume_PreserveProtocolFieldsAndCompactionStateForTheNextRequest(True)` 既有失败）。`dotnet publish TinyHarness.Desktop/TinyHarness.Desktop.csproj -c Release -r win-x64 --self-contained true` 退出 0、无 trim/AOT 警告；原生产物 `--offline-smoke`（进程独立 TEMP/TMP）退出 0，fixture 已清理，产物保留在 `C:\Code\Temp\tinyharness-m4-aot` 与 `C:\Code\Temp\tinyharness-m4-aot-warn`。

未验证：Windows 真机窗口切换／触控板惯性回归（第 4.2 节 M4 真机项，需真实设备）；真实 GUI 中大量追加的滚动帧时间与峰值托管内存实测；`--offline-smoke` 的 `sandbox-components` 行显示发布目录无 `sandbox\` 组件，与 M3 记录一致。

- 移除 [MainWindow.axaml](../TinyHarness.Desktop/Presentation/Views/MainWindow.axaml) 的历史按钮。普通会话一次提交完整轻量时间线并落底。先呈现最新回复或实际末尾的未完成状态，保留过程组和运行提示。首屏不满时在预算内自动补至覆盖视口或到达边界。
- 顶层项目数或常驻正文超预算时启用双向有界窗口。维护首尾位置、`HasEarlierHistory`、`HasLaterHistory`、阅读锚点及两端缓冲。接近任一端时预取相邻范围，初始试验距离为 `max(2 × Viewport.Height, 1200 DIP)`。同会话视口预取最多一个在途请求，合并重叠区间，方向变化时优先当前需求。无进展或失败时停止自动循环。
- 批量插入并淘汰远离视口的一端，保留当前可见项、锚点、展开选择和活动 Run 必要状态。向下滚动自动恢复已淘汰的新内容。阅读旧历史期间，实时更新独立保留，不能将局部窗口底部当成最新位置。返回最新时重建尾窗，确认到达真实底部后恢复追底。

**展示与预取（实施要点，补充上方计划条目）**：

- 完整时间线模式由 `CurrentDemand()` 在预算内持续向更早方向补齐，不依赖视口上报；窗口模式在首屏不满（`Extent < Viewport`）或距任一端不超过预取距离时请求，两端都需要时取距离更近的一端。
- 有界窗口的首尾表示已挂载范围；目录中位于其外的记录由相邻窗口读取挂载，被淘汰的内容因此可按需读回。提交前判定该方向是否让对应边界严格前移，未前移时不提交、置无进展并停止自动循环；读取失败只写 `HistoryNotice` 并同样停止，视口变化、目录版本变化或切换代次后重新允许。
- 淘汰只从选定远端进行；该端最外项属于可见键区间、活动 Run 组、流式消息或其后的最新内容时停止淘汰并允许暂时超预算，不转而丢掉刚补齐的一端。淘汰后覆盖位置按剩余窗口挂载项更新，并重算两端标记。
- 首屏按目录条目数决定模式并只读取窗口预算内的尾部记录（`Math.Clamp(WindowRecords, 1, 200)`）；后续每次非首屏读取先核对追加，目录版本变化时重算两端标记。
- 前插到时间线的顶层项若只是纯插入，`SortTimeline()` 逐项 `Insert` 保留既有容器，避免 Reset 使阅读锚点、展开态与订阅被重建。

#### 滚动稳定性

**2026-12-18 提前独立修复（不构成 M4 完成）**：真机反馈的切换窗口跳动与追底中断已在 M4 之外独立定位并修复，未引入历史分页、双向窗口或虚拟化。

- **根因**：(1) Avalonia 的 `ScrollViewer.BringIntoViewOnFocusChange` 默认 `true`，窗口重新激活时 `WindowBase.HandleActivated` 经 `FocusManager.SetFocusScope` 恢复旧焦点，`ScrollViewer.OnGotFocus` 对该控件调用 `BringIntoView()`，`ScrollContentPresenter` 计算最小滚动距离把折叠标题拉回视口——与双向偏移现象一致；(2) 旧 `BottomFollowScrollViewer` 在每次 `Offset` 变化时用 `bottom - current.Y <= 1` 重算追底状态，无法区分用户滚动与框架被动改变，焦点恢复、布局钳制、追底写入都会错误改写追底意图。
- **焦点恢复**：[MainWindow.axaml](../TinyHarness.Desktop/Presentation/Views/MainWindow.axaml) 与 [MessageView.axaml](../TinyHarness.Desktop/Presentation/Views/Conversation/MessageView.axaml) 的 `BottomFollowScrollViewer` 显式关闭 `BringIntoViewOnFocusChange`。`OnGotFocus` 仅在 `NavigationMethod.Tab / Directional` 时对该焦点控件调用 `BringIntoView()`，因此窗口激活、指针点击、程序设置焦点恢复均不再滚动，键盘 Tab/方向导航与折叠按钮的可访问性保持。
- **意图与来源分离**：[BottomFollowScrollViewer](../TinyHarness.Desktop/Presentation/Views/Conversation/BottomFollowScrollViewer.cs) 只在 `Extent`/`Viewport` 变化时排队追底；改用输入事件来源（滚轮隧道起点/冒泡终点、`ScrollGesture*` 及惯性、滚动条命令和滑块 `Scroll`、本控件实际处理并移动视口的 `OnKeyDown`）判定主动滚动，`Offset` 被动变化不再改写 `_isFollowing`。在底部继续向下滚或按键仍视为明确返回底部；未移动或被子控件消费的输入不改状态（内部思考滚动区与外层时间线独立）。用户离开底部即取消排队追底。
- **阅读位置保持**：手动阅读时记录视口顶部附近的内容坐标锚点，布局更新后按内容坐标差补偿偏移（保留水平位置）；`CurrentAnchor` 非空（框架锚定生效）时让框架负责，避免重复补偿。内容不足／锚点失效时回退重采样，未实现双向历史窗口。
- **验证**：[DesktopBottomFollowTests](../TinyHarness.Desktop.Tests/DesktopBottomFollowTests.cs) 在 Headless 窗口中验证滚动与焦点行为。测试使用 Headless 键盘输入及人工构造的滚轮、滚动条拖动和手势路由事件，焦点恢复通过 FocusManager 模拟，不能代表真实设备的完整输入链路。主 Agent 第一次全量运行 `TinyHarness.Desktop.Tests` 为 630 通过／4 跳过／1 失败，quiet 输出未显示失败用例，期间存在并行构建，失败原因未确认。最终重新编译后定向测试 33／33 通过，同一构建串行全量运行 631 通过／4 跳过／0 失败。
- **Windows 真机验证**。用户已验证本次独立修复，切换应用后暂未再观察到会话滚动位置跳动或自动追底异常。
- **验证边界**。尚无折叠控件焦点恢复前后锚点相对 Y 误差的量化记录，触控板惯性时序也未单独确认。M4 实施双向分页和虚拟化后仍需按 4.2 回归验收。

#### 资源边界

**2026-12-18 实施前预算基线**。依据当前代码与第 4.1 节基线确定：M3 单次读取 200 项／8 MiB UTF-8 投影、日志 256 MiB、批次 8 MiB；真实 308 条样本平均约 5.4 KB／条、最大单组 77 项；合成单 Run 2,000 条 VM 投影约 2 ms、折叠态无视觉成本。

| 层 | 上限 | 计量单位 | 执行点 | 淘汰／降级 |
|---|---|---|---|---|
| 目录 | 50,000 条（硬上限） | 投影后的目录条目（history 记录＋投影输入） | `SessionHistoryCatalog` 建目录与追加合并：超过时丢弃最旧 25% 并裁剪未被引用的批次，`TruncationNotice` 标注可展示范围 | 保留最新；最旧部分不可浏览并明示 |
| 窗口项目 | 完整时间线阈值 2,400 条；窗口硬上限 2,400 条／600 个顶层项 | 已挂载历史记录数（顶层消息＋组内条目）／顶层项 | `SessionViewModel` 每批次提交后 | 淘汰远离视口一端的整条顶层项（组连同子项）；可见键区间、活动 Run 组与流式消息不淘汰 |
| 正文 | 32 MiB | 保留在 VM 的展示字符串 UTF-8 字节（Text／Reasoning／ArgumentsJson／Stdout／Stderr／错误与原因） | 同上 | 同上 |
| Markdown | 不单列：M1 已保证折叠态不实例化渲染器，Builder 只为已挂载正文创建 | — | 间接受正文预算约束 | — |
| 展开组 | 单组 400 项且 4 MiB，先到者生效 | 组内已挂载条目／UTF-8 字节 | `ApplyHistoryRecord` 挂载前；活动 Run 组豁免 | 超出部分不挂载并计数，组头标注「另有 N 项未展示」 |
| 复制临时缓冲 | 8 MiB（沿用 M3） | 合并文本 UTF-8 字节 | `GetTurnCopyTextAsync` | 明确失败，剪贴板不变 |
| 在途读取 | 每会话视口 1 个；页 200 项／8 MiB | 请求数／条目 | `_viewportLoad`；正文超过预算 75% 时页缩至 50 项 | 方向变化时最新需求优先，在途结果按代次合并或丢弃 |
| 跨会话缓存 | 3 个未选中会话 | 保留目录与已挂载窗口的会话数 | `IsSelected=false` 时按最近未选中顺序释放 | 最久未选中者释放目录与全部非实时历史 |

淘汰顺序：先释放远离视口一端的折叠详情与远端缓存（折叠组只持有摘要，展开组随整组释放，展开选择按 Run 记忆），再缩小预取页，最后才把窗口缩到硬上限；可见区间与活动 Run 只受单组上限约束。预取距离为 `max(2 × Viewport.Height, 1200 DIP)`。单项超过 8 MiB 时窗口读取不抛出，而以 `Overflow` 报告位置与大小并由页面明示未展示；正序 `ReadPageAsync` 保持 M3 的明确报错。

- M3 建目录时即检查记录数和累计字节，M4 实施前根据基线确定并记录各层数值上限、计量单位和淘汰顺序。分别限制目录、窗口项目、正文、Markdown、展开组、复制临时缓冲、在途读取及跨会话缓存。后台解析和批次投影不得阻塞 UI，UI 线程仅分批提交结果。
- 优先释放折叠详情和远端缓存，再缩小预取与窗口。单个超长组按预算分段挂载，不能依赖可选 M5 才具备保护。目录或单项超过硬上限时明确标注可展示范围，禁止伪装完整结果。正常分批不提示，极端资源限制或读取异常才提示，历史警告与运行状态分别维护。

<a id="storage-handoff"></a>
#### 2026-12-21 长 Run 样本与存储重构衔接（待实施）

[真实样本](session-storage-refactor-plan.md#baseline)的单个失败 Run 包含 874 条已持久化过程。M4 现有单组 400 项／4 MiB 截断会使部分过程无法从组内读回。之前的“超限已提示”测试只验证了资源限制，不能证明完整可访问。

- 目标是保持所有有效记录可定位、可读回。主窗口和过程组分别跟踪覆盖范围。400 项／4 MiB 先作为驻留预算对照值，超出后自动分块读回，不增加分页按钮。旧目录硬上限的处理也要验收。
- 按[共同读取契约](session-storage-refactor-plan.md#timeline)先在现有目录上验证组内双向浏览，随后对 SQLite 后端复用[相同的验收数据与指标](session-storage-refactor-plan.md#acceptance)。保留 M1～M4 的懒加载、批量投影、实时隔离及用户滚动意图。
- M5 的具体虚拟化方式仍按测量选择。M6 的偏移索引仅针对继续服役且实测有瓶颈的 JSONL 路径。SQLite 主存储方案直接利用表索引。下方两节保留原评估条件，以上补充为后续评审建议。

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

- **M4 真机窗口切换回归**。引入双向分页和虚拟化后，在 Windows 真机上重新验证窗口切换和触控板惯性滚动。展开长过程组和工具结果，让获得焦点的折叠按钮滚出视口，反复切换应用并返回。已完成会话停在中段时，同一可见锚点的相对 Y 误差应 ≤ 1 DIP。运行中分别验证后台无新增和持续流式增长，原先追底时切回后应保持真实底部并继续跟随，主动上滚暂停后应保持阅读位置，手动回到底部后恢复跟随。

- **M1 Headless**：实际挂载并完成布局，统计构造次数和挂载数量。折叠组与分段内部列表、未展开工具详情及思考正文控件构造数为零，用户、系统、纯思考消息不创建 Markdown Renderer 或 Builder。覆盖首片段、空白后首个正文、绑定重入、折叠期间生成、反复展开后继续生成及历史替换，正文逐字一致。验证图片内联、右键再引用、复制和自动展开收起。
- **M2**：折叠历史及实时组不重建分段，展开时一次构建，已展开组每批至多一次整体重建。验证跨批同 Run、工具逆序结算、分段状态保留、旧历史与新流并发、草稿不被误消费。对照累计遍历量排查批处理内部的二次增长。
- **M3**：与旧读取结果逐字段对照元数据、图片补充与缺失历史恢复、警告及整轮复制。验证纯文本一次、图片及兼容恢复至多三次完整扫描，多次滚动不增加完整扫描次数。覆盖正常追加、同长度替换、截断、错误偏移、损坏尾行、墓碑、项目归属、预算临界与单项超限。
- **M3 并发**：阻塞详情读取时四条操作路径均可完成必要检查并进入运行时流程。验证 A → B → A、取消后重试、后台运行不中断、迟到结果丢弃。验证未落盘回复、多条 final 的复制截止和失败时剪贴板不变。
- **M4**：308 条及 2,000 条样本首屏显示最新内容，无双向手动分页按钮。强制小预算连续往返多个窗口，验证首屏不足自动补齐、双向淘汰恢复、不重不漏、返回最新后追底、读取失败不空转。核对各层预算与跨会话释放，极端单组和单条内容不得突破硬限制。
- **真实 Desktop**：覆盖滚轮、触控板惯性、拖动滑块、部分可见超长消息、窗口宽度与 DPI 变化、审批面板、独立思考滚动、展开收起及顶部插入同时底部流式增长。无主动位移且锚点仍在时，稳定布局后相对 Y 误差 ≤ 1 DIP。持续输入按用户位移扣除后评估额外跳动，确认惯性不中断、暂停追底不被覆盖。
- **兼容性**：保持编译期绑定与源码生成，验证 win-x64 NativeAOT 发布零新增 trim/AOT 警告及 `--offline-smoke` 退出码 0。单独记录实际产物的 GUI 结果，Headless 和离线 smoke 不替代真实输入验收。完成 M4 后据测量决定是否进入 M5、M6。
