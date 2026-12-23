# 会话存储重构 R0 事实与基线

状态：R0 已完成并通过独立 Review（2026-12-23），R1 尚未开始。本文记录基于当前源码与测试的 R0 事实基线；未实施 R1～R6，未修改生产存储逻辑或用户数据，R0 验收通过不代表文中记录的既有生产缺陷已修复。

## 1. 源码链路与写放大根因

### 1.1 关键写入链路

- `TinyHarness.Core/Services/Persistence/SessionLogStore.cs`：
  - `SessionStoreWriter.PersistRun(SessionRun run)`（约 L1053–L1086）：每次提交活动 Run 时，从 `run.Result?.ToolCalls ?? run.ExecutionRecords` 全量投影为 `PersistedToolCallRecord[]`，并调用 `toolCalls?.Any(...)` 线性计算 `NeedsInspection`。
  - 批提交循环（约 L647–L688）：对新 Turn/Run 以及活动 Run（`activeRun.Id == lastRunId`），每次都调用 `PersistRun` 后立即执行 `JsonSerializer.Serialize(persistedRun, SessionLogJsonContext.Default.PersistedRun)` 与 `lastRunJson` 做字符串全量比较；只要有任意字段变化，就追加一整份包含全部累计 `ToolCalls` 数组的 `run` 记录。
  - **复杂度**：若单 Run 包含 $N$ 次工具调用且每次新增调用均提交一次，`run` 记录中的累计序列化工具条目数为 $N(N+1)/2$（$O(N^2)$）。
- `TinyHarness.Core/Services/Persistence/SessionLogRunRecorder.cs`：
  - 同批写入脱敏 `audit` 与原文 `history`（含工具终态事实）。
  - `result.ToolCalls?.FirstOrDefault(...)`（L482–L483）按 `InvocationId`/`CallId` 线性查找。
- `TinyHarness.Core/Services/Persistence/SessionLogStore.cs`（恢复侧）：
  - `case "run"`（约 L1520–L1550）：每次遇到 `run` 记录均执行 `_turns.FindIndex(...)`、`oldTurn.Runs.ToList()`、`runs.FindIndex(...)`，并调用 `ReconcileRun` 遍历 `incoming.ToolCalls` 与 `previous?.ToolCalls` 做终态对账，再遍历 `run.Run.ToolCalls` 维护 `_unknownSideEffectCalls`。
  - `ReconcileRun`（约 L2187–L2216）：按 `UnknownCallKey` 核对 `_completedToolFacts`，拒绝终态降级、改名或遗漏已完成调用。

### 1.2 扫描、目录与列表索引

- `TinyHarness.Core/Services/Persistence/SessionLogScanner.cs`：顺序扫描可靠前缀，支持起始偏移/序号续扫与批次 SHA-256 回调；严格校验每个必需 `kind`。
- `TinyHarness.Core/Services/Persistence/SessionHistoryCatalog.cs`：单次可靠前缀扫描同步生成元数据与目录；纯文本 1 次扫描，含图片恢复最多 3 次。目录条目硬上限 50,000 条（超限丢弃最旧 25%）。
- `TinyHarness.Core/Services/Persistence/SessionSummaryBuilder.cs`：严格摘要扫描，不物化完整 `PersistedSession`。
- `TinyHarness.Desktop/ViewModels/SessionViewModel.HistoryWindow.cs`：主窗口上限 2,400 条 / 600 顶层项 / 32 MiB，单组驻留上限 400 项 / 4 MiB；超限项暂不挂载并在组头标注。

## 2. 旧记录完整映射表（`tinyharness.session-log/1`）

以下枚举直接核对自 `SessionLogScanner.cs`（L374–L540）与 `SessionLogStore.cs`（L1092–L1145、L1380–L1580）：

| JSONL `kind` | 类型/语义 | 严格续聊 | UI 展示 | 副作用/检查 | 敏感/受保护 | 新模型候选归属 |
| --- | --- | :---: | :---: | :---: | :---: | --- |
| `identity` | 会话身份、初始模型、工作目录（`seq=1`） | 是 | 是 | 否 | 路径/配置 | `session` |
| `model-selection` | 模型选择版本链、协议边界、`ContinuationEpoch` | 是 | 元数据 | 否 | 配置 | `session` / 版本化选择表 |
| `permission-selection` | `/1` 与 `/2` 权限模式选择（共享连续修订链） | 是 | 元数据 | 是 | 策略 | 权限选择事实 |
| `permission-migration` | 权限迁移记录（每会话至多一条） | 校验 | 否 | 否 | 策略 | 迁移/权限事实 |
| `permission-grant-event` | 追加型授权审计（恢复不重建可执行授权） | 校验 | 否 | 审计 | 脱敏审计 | `permission_event` |
| `user-input` | 图片输入事实；**必须同批、紧邻位于源记录之前**（`user-input → turn` 或 `user-input → run-amendment`），并校验 `turnId`/`amendmentId`/`imageInputId`/文本一致性 | 是 | 是 | 否 | 附件引用 | `message` / 附件引用 |
| `image-observation` | 图片观察结果（`SessionImageObservation.Kind`） | 是 | 否 | 否 | 观察事实 | 独立观察事实表 |
| `turn` | 用户回合与原始输入 | 是 | 是 | 否 | 用户原文 | `turn` |
| `run` | Run 生命周期 + **累计 `ToolCalls[]`** | 是 | 元数据 | 是 | 错误/原因脱敏 | `run` + 拆为 `tool_call` / `tool_event` |
| `message` | canonical 协议消息（含 `textItems` / `phase` / opaque） | 是 | 间接 | 否 | 含受保护推理 | `message` / `message_part` |
| `run-amendment` | 运行中补充输入（接受/应用两阶段） | 是 | 是 | 否 | 用户原文 | 独立修订/消息关联 |
| `work-item` | 会话工作项控制记录 | 校验 | 状态 | 否 | 业务文本 | 独立或派生 |
| `project-instructions` | `tinyharness.project-instructions/1`（`rules-applied`/`scopes-tracked`） | 是 | 历史条目 | 否 | 项目规则 | 版本化规则快照 |
| `checkpoint` | **旧七字段压缩检查点（已拒绝，不迁移）** | 拒绝 | 否 | 否 | — | 明确拒绝 |
| `compaction-checkpoint` | `tinyharness.compaction/1` 摘要与保留原话区间 | 是 | 否 | 否 | 摘要/原话 | `context_checkpoint` / `retained_span` |
| `session-state` | `inspectionAcknowledgedUtc` / `pendingInspectionReason` / `executionIntent` | 是 | 否 | 是 | 策略 | `inspection` / 会话状态 |
| `project-binding` | 一次性 `ProjectId` 绑定 | 校验 | 列表归属 | 否 | 否 | 复用 `session-store.db` |
| `project-assignment` | 明确无项目（`no-project`） | 校验 | 列表归属 | 否 | 否 | 复用 `session-store.db` |
| `project-unassignment` | 解除项目归属 | 校验 | 列表归属 | 否 | 否 | 复用 `session-store.db` |
| `session-title` | 会话标题（最后一条非空胜出） | 否 | 列表/标题 | 否 | 用户内容 | `session` / `session_summary` |
| `audit` | 脱敏审计记录 | 校验 | 否 | 审计 | **已脱敏** | 独立审计（禁用于恢复原文） |
| `history` | 本地展示条目（含工具终态、`patchChanges`、原文） | 终态对账 | 是 | 是 | **本地原文** | `timeline_entry` + 共享正文引用 |

## 3. 既有测试复核与语义基线

环境：Windows 10/11（`10.0.26300`）x64，.NET SDK `11.0.101`，`Debug/net11.0`。

**构建问题诊断与解决**：受限环境中默认 `dotnet build` / `dotnet test` 会因 MSBuild 多节点与共享编译器服务导致静默失败（0 警告 0 错误，退出码 1）。改用：

```powershell
dotnet build TinyHarness.Tests/TinyHarness.Tests.csproj --no-restore -m:1 -nodeReuse:false -p:UseSharedCompilation=false -v minimal
```

后可稳定编译通过（0 错误）。

| 测试范围 | 结果 | 备注 |
| --- | --- | --- |
| `SessionResumeTests.CommitAndResume_PreserveProtocolFieldsAndCompactionStateForTheNextRequest(bool compacted)`（`False` / `True`） | **2/2 通过**（重新编译后 `253 ms` / `43 ms`） | 参数为 `bool compacted`（未压缩/已压缩），并非双协议参数；此前 M3/M4 记录的 `True` 失败在当前基线上未复现 |
| `SessionStorageBaselineBenchmarkTests`（新增，2 项） | **2/2 通过**（16.9 s） | 经真实 `SessionStoreWriter`、`SessionHistoryCatalog`、`SessionStoreReader` 路径实测 |
| Core：`SessionHistoryCatalogTests` \| `SessionJournalFaultTests` \| `SessionResumeTests` \| `SessionHistoryPagingTests` | **92/92 通过**（首轮 `--no-build` 产物） | 覆盖目录、故障、恢复与正序分页 |
| Desktop：`DesktopHistoryWindowTests` \| `DesktopHistoryLifecycleTests` \| `DesktopBottomFollowTests` \| `DesktopCollapsedVisualTreeTests` | **76/76 通过**（首轮 `--no-build` 产物） | 覆盖双向窗口、生命周期、追底与折叠懒加载 |
| `MultimodalMcpSessionTests`（受限环境并行测试） | 存在沙箱内失败 | `RejectedImageCallNeverReachesReceiver` 在沙箱内失败，尚未在普通宿主单独复核 |

### 3.1 写放大与恢复实测表（`SessionStorageBaselineBenchmarkTests`）

复现命令：

```powershell
dotnet test TinyHarness.Tests/TinyHarness.Tests.csproj --no-build --filter "FullyQualifiedName~SessionStorageBaselineBenchmarkTests" -v normal
```

| Mode | Runs | Calls | Commits | RunRecords | CumulativeToolEntries | DistinctInvocations | JsonlBytes | WriteMs | CatalogMs | ReadMs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SingleRun | 1 | 250 | 251 | 251 | 31,375 | 250 | 9,148,761 | 478.9 | 128.9 | 127.8 |
| SingleRun | 1 | 500 | 501 | 501 | 125,250 | 500 | 36,286,238 | 1,079.3 | 517.8 | 479.7 |
| SingleRun | 1 | 1,000 | 1,001 | 1,001 | 500,500 | 1,000 | 144,561,179 | 2,592.9 | 1,985.2 | 1,932.7 |
| MultiRun | 10 | 500 | 501 | 500 | 12,750 | 500 | 3,979,794 | 899.9 | 59.6 | 56.3 |

单 Run 调用翻倍实测倍率（历史 Debug 单次同进程测量，Release 多轮热读取与独立进程冷开见 §9.2–§9.3；旧版使用错误 `"filesystem"` 能力映射的历史数据已作废）：
- `250 → 500`：`CumulativeToolEntries` **3.99×**，`JsonlBytes` **3.97×**，`CatalogMs` **4.02×**，`ReadMs` **3.75×**。
- `500 → 1,000`：`CumulativeToolEntries` **4.00×**，`JsonlBytes` **3.98×**，`CatalogMs` **3.83×**，`ReadMs` **4.03×**。
- 同总量 `SingleRun(500)` 对比 `MultiRun(10 × 50)`：累计工具条目 **9.82×**，JSONL 体积 **9.12×**，目录冷建 **8.69×**，完整读取 **8.52×**。

874 过程等价样本（`RealLongRunEquivalent_874ProcessRecords_ReconcilesAllHistoryAndPositions`，`[Explicit]`，仅副作用调用经真实 `CommitExecutionIntentAsync` 提交 `UnknownResult` 意图；已完成 `ExpectedLongRunManifest.Entries` 对账 JSONL、`SessionHistoryCatalog.ReadPageAsync` 与 `SessionStoreReader.ReadAsync` 恢复后 `Run.ToolCalls` 的三方逐条核对）：
- `genMs=4,039.0`, `jsonlBytes=30,868,510`（约 29.44 MiB，无填充）, `runRecords=522`, `cumulativeToolEntries=123,322`, `restoredInvocations=472`
- `process=402`, `tool=472`, `totalGroup=874`, `catalogReadable=874`
- `confirmed=469`, `notStarted=3`（`run_shell`，协议说明非空、UI `Stdout`/`Stderr` 为空）, `unknown=0`
- `executedReadOnly=423`, `executedSideEffect=46`, `notStartedShell=3`
- `applyPatch=38`, `writeFile=8`, `minEditWritePos=401`, `maxEditWritePos=446`（全部 46 条严格位于第 400 条展示过程之后）
- `catalogMs=621.7`, `readMs=465.4`（单次同进程测量，可能命中系统文件缓存；`SessionStoreReader.ReadAsync` 不等同于完整 `SessionResume.Restore` 严格续聊）

显式 opt-in 验证：默认运行 `--filter FullyQualifiedName~SessionStorageBaselineBenchmarkTests` 仅发现并执行 1/3（`SmallScaleLongRun_WritesRealHistory_AndReconcilesIndependently`，311 ms 通过），2 个大型基准已跳过。

### 3.2 Desktop 长 Run 可达性实测（`DesktopLongRunReachabilityBaselineTests`，已修正工具关联键）

通过真实 `SessionViewModel`、`DesktopSessionFactory`、`EnsureHistoryLoadedAsync`、`HistoryPumpCompletion` 与 `ProcessGroupItemViewModel.ToggleCommand`（组内预算 `400` 项 / `4 MiB`）实测。工具行关联键按生产实现（`SessionViewModel.cs` L1954）使用 `$"{RunId}:{InvocationId ?? CallId}"`，旧版本因误用原始 `CallId` 导致的 `mounted=188 / missing=686` 统计已作废并由下表替代：

| 场景 | Expected | GroupItems | Messages | Tools | Unknown | Duplicates | Missing | TruncatedCount | MountedRanges | MissingRanges |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |
| 单 Run 399 项（`< 4 MiB`） | 399 | 399 | 399 | 0 | 0 | 0 | 0 | 0 | `1-399` | `(none)` |
| 单 Run 400 项（`< 4 MiB`） | 400 | 400 | 400 | 0 | 0 | 0 | 0 | 0 | `1-400` | `(none)` |
| 单 Run 401 项（`< 4 MiB`） | 401 | 400 | 400 | 0 | 0 | 0 | 1 | 1 | `2-401` | `1` |
| 长 Run 874 项（`402 process + 472 tool`） | 874 | 400 | 188 | 212 | 0 | 0 | 474 | 474 | `475-874` | `1-474` |

874 项关键位置与 46 次编辑/写入可达性（`LongRun874_ReopenAndExpand_ReportsReachabilityOfKeyPositionsAndEdits`，`ordered=True`、`hasEarlier=False`、`hasLater=False`）：
- `groupItems=400`（`188 process + 212 tool`），`unknown=0`、`duplicates=0`、`other=0`（与直接计数完全对账）。
- `truncatedCount=474`，`missingRanges=1-474`，`mountedRanges=475-874`（主窗口无组内回读游标）。
- `editWriteExpected=46`（位于 `401-446`），`editWriteReachable=0`（全部落在 `missingRanges=1-474` 内）。
- 关键位置：`pos 1 (process)`=`False`、`pos 400 (read_file)`=`False`、`pos 401 (apply_patch)`=`False`、`pos 446 (write_file)`=`False`、`pos 474 (read_file)`=`False`、`pos 475 (process)`=`True`、`pos 486 (read_file)`=`True`、`pos 874 (run_shell)`=`True`。
- **完整生命周期实测**（`LongRun874_ActiveRunLifecycle_CompletionAndReopen_ReconcilesRanges`，真实持久化历史回放 + 真实 `ApplyLiveEvent` 投影 + 测试侧模拟活动状态结束 + 真实 `SettleHistoryBudgetAsync` 结算）：

| 阶段 | 挂载/可达数 | 范围 | 截断数 | 编辑数 | 写文件数 |
| --- | ---: | --- | ---: | ---: | ---: |
| 活动 399 | 399 | `1-399` | 0 | 0 | 0 |
| 活动 400 | 400 | `1-400` | 0 | 0 | 0 |
| 活动 401 | 401 | `1-401` | 0 | 1 | 0 |
| 活动 874 | 874 | `1-874` | 0 | 38 | 8 |
| 收尾结算 | 400 | `1-400` | 474 | 0 | 0 |
| 收尾后双向补读（`A`） | 400 | `1-400` | 474 | 0 | 0 |
| 重开 | 400 | `475-874` | 474 | 0 | 0 |
| 重开后双向补读（`B`） | 400 | `475-874` | 474 | 0 | 0 |

- **集合分析**：`A=400 (1-400)`、`B=400 (475-874)`、`A ∪ B=800`、`A ∩ B=0`、`全部 - (A ∪ B)=74 (401-474)`，**两条路径均无法访问的编辑 `38/38`、写文件 `8/8`**。
- **源码根因（已核对 `SessionViewModel.HistoryWindow.cs` L1156–L1228）**：
  - `GroupAcceptsHistoryItem`（L1220）对活动 Run（`group.RunId == _activeRunId`）豁免预算，因此活动 874 完整挂载 `1-874`。
  - `SettleHistoryBudgetAsync`（L1156）→ `ConstrainCompletedGroups`（L1187）在 Run 结束后**从 `group.Items` 末尾开始 `RemoveAt(group.Items.Count - 1)`** 裁剪，实测保留 `1-400` 并将组内全部历史 ID 写入 `_historyIds`。
  - 重开路径从尾部向前读，`GroupAcceptsHistoryItem` 在达到 `400` 项后拒收更早记录，实测保留 `475-874`，且 `hasEarlier=False`、`hasLater=False`。
  - 测试边界：本用例验证的是“真实持久化历史回放 + 真实 `ApplyLiveEvent` 投影 + 测试侧清除 `_activeRunId` + 真实 `SettleHistoryBudgetAsync`”，并非完整模型宿主端到端执行验收。

### 3.3 独立 `4 MiB` 正文预算边界与长正文 `874` 项对照

**表一：独立正文预算边界**（`SingleRunByteBudgetBoundary_ReconcilesExactUtf8Bytes`，`128` 条 `< 400` 项，含非 ASCII `"中"` 3 字节 UTF-8 校验）：

| 样本 | 条数 | 实际正文 bytes | 挂载数 | 挂载正文 bytes | 截断数 | 缺失区间 |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| `4 MiB - 1` | 128 | 4,194,303 | 128 | 4,194,303 | 0 | `(none)` |
| `4 MiB`（**含等号**） | 128 | 4,194,304 | 128 | 4,194,304 | 0 | `(none)` |
| `4 MiB + 1` | 128 | 4,194,305 | 127 | 4,161,537 | 1 | `128` |

**表二：短正文（`39,201 B`）与长正文（`4,906,416 B ≈ 4.68 MiB`）874 项统一生命周期对照**（均经过公共 `RunLongRun874LifecycleAsync` 与双端 2 轮 `ProbeBidirectionalAsync`）：

| 样本 | 阶段 | 挂载/可达数 | 挂载正文 bytes | 区间 | 缺失区间 | 编辑数 | 写入数 |
| --- | --- | ---: | ---: | --- | --- | ---: | ---: |
| 短正文 | 活动 399 / 400 / 401 / 874 | 399 / 400 / 401 / 874 | 17,631 / 17,676 / 17,725 / 39,201 | `1-399` .. `1-874` | — | 0 / 0 / 1 / 38 | 0 / 0 / 0 / 8 |
| 短正文 | 收尾结算 / 双向补读 (`A`) | 400 / 400 | 17,676 | `1-400` | `401-874` | 0 | 0 |
| 短正文 | 重开 / 双向补读 (`B`) | 400 / 400 | 18,027 | `475-874` | `1-474` | 0 | 0 |
| 长正文 | 活动 399 / 400 / 401 / 874 | 399 / 400 / 401 / 874 | 2,246,830 / 2,252,476 / 2,258,126 / 4,906,416 | `1-399` .. `1-874` | — | 0 / 0 / 1 / 38 | 0 / 0 / 0 / 8 |
| 长正文 | 收尾结算 / 双向补读 (`A`) | 400 / 400 | 2,252,476 | `1-400` | `401-874` | 0 | 0 |
| 长正文 | 重开 / 双向补读 (`B`) | 400 / 400 | 2,236,360 | `475-874` | `1-474` | 0 | 0 |

- **集合分析**：`A=400 (1-400)`、`B=400 (475-874)`、`A ∪ B=800`、`A ∩ B=0`、`全部 - (A ∪ B)=74 (401-474)`，`UnreachableEdits=38/38`、`UnreachableWrites=8/8`。
- **触发顺序结论**：`4 MiB` 边界为 `<= 4,194,304`（包含等号）；`128` 项样本验证了字节预算独立触发时从尾部截断（`4 MiB + 1` 丢弃第 `128` 项）；均匀长正文 `874` 项样本的前 `400` 项（`2.15 MiB`）与后 `400` 项（`2.13 MiB`）均未达 `4 MiB`，因此**首先触发 `400` 项条数预算**。

## 4. 未验证项与后续补充

1. 真实 GUI 帧时间、滚动锚点误差、触控板惯性与窗口切换（需真机 GUI 验收，留待 R4/M4–M5）。
2. 真实模型宿主端到端执行与真实断电持久性验收（本轮仅覆盖离线确定性合成数据与受控故障注入）。
3. 跨会话 SQLite 写竞争与 WAL 检查点延迟（当前 JSONL 为逐会话独立文件，无单库写竞争基线，需在 R2 实测建立）。
4. 完整 `SessionResume.Restore` 严格续聊耗时（本轮 `SessionStoreReader.ReadAsync` 测量不等于完整 `SessionResume.Restore`）。

## 5. R1 待决策事项与后续移交风险

1. 确定不可派生的展示事实（如 `process`/`final` 分类、`patchChanges` 逐文件状态、3 条未启动调用的空 UI 结果差异）与共享正文的边界。
2. 冻结工具执行状态机、事务 A/B 可靠提交边界、身份及顺序契约，以及旧客户端如何被可靠阻止误写新权威库、附件与 `session-store.db` 备份/恢复的一致性边界。
3. **R1/R5 兼容风险**：旧记录单侧缺失 `InvocationId`（`O2-4-one-sided`，`SessionLogStore.cs:1942` 跳过身份/意图复核）在读取与迁移时存在匹配歧义，须在 R1 契约与 R5 迁移校验中显式处理。
4. **R2/R6 阈值校准**：R0 已完成多轮热读取（30 次）、独立进程冷开（40 个进程）与 §10 回归阈值草案；该阈值当前为草案，须在 R2/R6 同机对照验证并做必要校准，并在 R2 补建 SQLite 跨会话写竞争基线。

## 6. R0 退出条件逐项判定

### 6.1 R0 已完成的退出条件（含独立 Review 通过）

- [x] 盘点写入、恢复、目录、列表索引、Desktop 窗口源码链路与写放大根因。
- [x] 枚举当前全部 `tinyharness.session-log/1` 必需 `kind` 并建立新模型候选映射表（已修正 `user-input → turn/run-amendment` 顺序）。
- [x] 重新编译运行 `SessionResumeTests` 压缩恢复用例（明确为 `bool compacted`）与新增基准测试。
- [x] 实测单 Run 250/500/1,000、多 Run 10×50 的写放大与恢复趋势。
- [x] 生成真实 874 条过程 `history`（402 `process` + 472 `tool`，含 38 `apply_patch` + 8 `write_file` 全在第 400 条之后），独立重读确认 `catalogReadable=874`。
- [x] 在 `TinyHarness.Desktop.Tests` 中完成 399/400/401 条数边界与 874 项重开/展开可达性基线测试（确认 `truncatedCount=474` 且 `hasEarlier=False` / `hasLater=False`）。
- [x] 大型基准标记 `[Explicit]`，默认运行仅执行轻量正确性测试。
- [x] `4 MiB` 独立字节边界已完成（`SingleRunByteBudgetBoundary_ReconcilesExactUtf8Bytes`，含等号 `<= 4,194,304`）。
- [x] 活动 Run 实时追加与预算收尾已完成（`LongRun874_ActiveRunLifecycle_CompletionAndReopen_ReconcilesRanges`）。
- [x] 短正文与长正文双向补读已完成（`RunLongRun874LifecycleAsync` + `ProbeBidirectionalAsync`）。
- [x] P1 修正：256 MiB 总量上限精确异常分类、反向约束与可靠前缀恢复校验；真实尾窗（`ReadWindowAsync(Tail)`）与正向第一页（`ReadPageAsync`）逐 ID 对照与分项计时。
- [x] 4 组代表性样本 × 2 路径 × 5 次独立 OS 进程冷开（共 40 个独立进程，含后置完整性与尾窗 SHA-256 校验）及工作集/分配/GC 统计。
- [x] §9.1 其余规模边界（`2,399/2,400/2,401` 主时间线、`599/600/601` 顶层项、`32 MiB ± 1` 主窗口正文、`49,999/50,000/50,001` 目录上限）。
- [x] 基于修正后实测波动提出 R2/R6 回归阈值草案（含写放大结构性要求），并完成 D2 结构化 JSONL 意图校验与 O2 `SessionResume.Restore` 验证。
- [x] 独立主审查 Agent 完成 R0 综合 Review 并确认 R0 核心验收通过；本轮文档修正后 R0 正式结束，R1 尚未开始。

### 6.2 移交后续阶段的验证与改造事项（R0 未验证，不视为已通过或已修复）

- [ ] **R1**：冻结工具执行状态机、可靠提交边界、身份与顺序契约，以及 `O2-4` 旧记录单侧缺失 `InvocationId` 的兼容校验规则。
- [ ] **R2**：SQLite 存储性能可行性、§10 回归阈值草案同机校准，以及跨会话并发写竞争与 WAL 检查点基线。
- [ ] **R4**：修复长 Run 组内 400 项截断不可达（874 样本 `401–474` 区间）及 50,000 条目录硬上限永久不可达（`1–12,500`）问题。
- [ ] **R4**：真实 GUI 滚动、帧时间、阅读锚点、触控板惯性与窗口切换验收。
- [ ] **R5/R6**：旧会话迁移（含 `O2-4` 单侧身份歧义防范）、在线备份、恢复、回退与真实断电持久性验证。
- [ ] **后续阶段**：真实模型宿主端到端执行验证与完整 `SessionResume.Restore` 耗时基线。

## 7. 严格恢复与双协议对照基线

### 7.1 生产调用链

1. **持久化**：`ChatSessionHost` → `SessionStoreWriter.CommitAsync` → `tinyharness.session-log/1` JSONL 批次写入（含 `identity`、`turn`、`run`、`message`、`compaction-checkpoint` 等）。
2. **严格恢复**：`SessionStoreWriter.OpenExistingAsync`（排他锁与前缀校验）→ `SessionResume.Restore`（opaque SHA-256 校验、工作区/模型/协议/系统提示核对、不完整尾部回退、`NeedsInspection` 推导、`ConversationContext.Restore`）。
3. **请求构造与适配**：`ChatSessionHost.SubmitTurnAsync` → `ConversationContext` 构建视图 → `ModelClientFactory.Create(..., ChatApiKind)` → `MicrosoftAiChatClient` → OpenAI / M.E.AI SDK → `/v1/chat/completions` 或 `/v1/responses` HTTP 请求体。

### 7.2 既有测试覆盖边界

- `SessionResumeTests.CommitAndResume_PreserveProtocolFieldsAndCompactionStateForTheNextRequest(bool compacted)`：
  - 使用默认 `ChatApiKind.ChatCompletions`，`False` / `True` 分别表示未压缩与已压缩。
  - 实际经过 `SessionStoreWriter.CommitAsync`、`OpenExistingAsync`、`SessionResume.Restore` 并重建 `ChatSessionHost`。
  - 但使用 `FakeChatClient`，**仅捕获 canonical `ChatMessage` 列表**，未经过 Chat Completions 或 Responses 协议适配器，也未捕获最终 HTTP 请求体。
- `MicrosoftAiChatClientResponsesTests` 与 `MicrosoftAiChatClientResponsesPhaseTests`：经真实 OpenAI/M.E.AI SDK + `MockSseServer` 覆盖了 Responses 传输契约、`TextItems`/`phase` 分界与无状态回传，但未串联 `SessionStoreWriter` 与 `SessionResume.Restore`。

### 7.3 本轮新增测试与覆盖层次

新增 `TinyHarness.Tests/SessionResumeProtocolBaselineTests.cs`：

- `NextRequest_ContinuousAndStrictlyResumed_MatchAcrossProtocols(ChatApiKind, bool)`：参数化覆盖 `ChatCompletions`/`Responses` × `compacted=false/true` 四组，路径 A（未关闭连续会话）与路径 B（落盘 → 关闭 → 重开 → `SessionResume.Restore` → 重建宿主）**共用同一个 `MockSseServer`**（相同 `BaseUrl` / `SessionModelIdentity`），并经轻量 `CapturingChatClient` 包装器在进入真实 `MicrosoftAiChatClient` 前分别捕获独立 canonical `ChatCompletionRequest` 快照进行逐字段对照，同时对完整 HTTP 请求体执行 `JsonNode.DeepEquals` 结构语义比较。
- `LegacySessionWithoutPermissionSelection_TriggersMigrationPendingAndInjectsPermissionNotice`：独立验证无 `/2` 权限选择且有历史运行时的迁移待确认与权限提示注入行为。
- `Compaction_MultipleCheckpoints_RestoreUsesLatestAndPreservesRawHistory`：真实两次提交 `compaction-checkpoint`（`[1, 3)` 与 `[1, 5)`），逐条核对全部 6 条原始消息的角色、正文及保留原话位置与内容。
- `ConversationContext_Restore_RejectsFoldBoundarySplittingToolGroup`：直接调用 `ConversationContext.Restore` 验证折叠边界不能拆分工具组（上下文校验，抛出 `ArgumentException`）。
- `ConversationContext_Restore_RejectsRetainedUserMessageRoleMismatch`：直接调用 `ConversationContext.Restore` 验证保留原话角色不匹配被拒绝（上下文校验，抛出 `InvalidDataException`）。
- `Restore_RejectsTamperedOpaqueHashWithoutLeakingProtectedData`：验证 opaque 哈希篡改被拒绝且异常信息不泄露受保护载荷。
- `ApplyHistory_UnknownOrNullCapability_WithoutIntent_IsRejected`：验证 `Capability` 为 `null` 或未知字符串且无执行意图时被 `SessionStoreReader` 拒绝。
- `ApplyHistory_ConfirmedResultFailure_RestoresWithoutBlockingInspection`：验证 `ConfirmedResult` 且 `Succeeded=false` 的已知失败可正常恢复且不触发检查阻断。

### 7.4 实际观察到的协议与恢复行为

1. **额外 `system` 消息根因已从源码与测试双确认**：
   - `SessionResume.cs`（约 L228）在恢复时调用 `PermissionSelectionMigration.Evaluate(hasLegacySelection, hasSelection, hasHistoryRuns)`。
   - `PermissionSelectionMigration.cs` 在 `!hasSelection && hasHistoryRuns` 时返回 `MigrationPending`。
   - `ChatSessionHost.cs`（约 L1168）在 `PermissionMigrationPending` 为 `true` 时将 `RecordedApprovalMode` 回退为 `SessionApprovalMode.HumanApproval`，再经 `AgentLoop.Permissions.cs` 的 `BuildPermissionNotice` 注入以 `当前审批模式：` 开头的 `System` 消息。
   - `LegacySessionWithoutPermissionSelection_TriggersMigrationPendingAndInjectsPermissionNotice` 已独立验证：无 `/2` 权限选择且存在历史运行时，`restored.PermissionMigrationPending == true`，请求中注入 `当前审批模式：` `System` 消息，且**未回写**到 `restored.Context.Messages`。
2. **工具参数 JSON 重排**：`MicrosoftAiChatClient` 经 OpenAI/M.E.AI SDK 序列化工具调用参数时，会将紧凑/单行 JSON（如 `{ "path": "src/测试.cs", "mode": "read" }`）重新格式化为缩进多行 JSON（`{\r\n  "path": "src/测试.cs",\r\n  "mode": "read"\r\n}`）；解析后的键值与 Unicode 语义一致。
3. **测试写入 `permission-selection` 的修复**：上一轮测试误用 `SessionStoreWriter.AppendRecordsAsync` 写入 `permission-selection`（抛出 `Unknown required journal record kind 'permission-selection'`），已改为生产控制记录入口 `SessionStoreWriter.CommitControlAsync(session, context, [record], cancellationToken)`，并移除冗余 `CommitAsync`。
4. **验证层次修正**：`ConversationContext_Restore_RejectsFoldBoundarySplittingToolGroup` 与 `ConversationContext_Restore_RejectsRetainedUserMessageRoleMismatch` 直接调用 `ConversationContext.Restore`，属于**上下文校验测试**，不等同于 `SessionResume.Restore` 端到端拒绝测试。
5. **多检查点演进核对**：`Compaction_MultipleCheckpoints_RestoreUsesLatestAndPreservesRawHistory` 解析实际 JSONL 批次中的 `compaction-checkpoint` 记录，确认存在 2 个独立检查点（`[1, 3)` 与 `[1, 5)`），严格恢复采用最新检查点且完整原始消息（6 条）保留无损。
6. **沙箱限制**：`MockSseServer` 依赖 `HttpListener.Start()`，在沙箱内报 `HttpListenerException (ErrorCode: 6)`；在宿主（`BypassSandbox: true`）上可正常绑定本地端口运行。

### 7.5 双协议对照矩阵与实测结果

| 协议 | 压缩 | 权限落盘 | 严格恢复 | canonical | 协议适配 | HTTP 对照 |
| --- | --- | --- | --- | --- | --- | --- |
| Chat Completions | 否 | 已实测通过 | 已实测通过 | 已实测通过 | 已实测通过 | 已实测通过 |
| Chat Completions | 是 | 已实测通过 | 已实测通过 | 已实测通过 | 已实测通过 | 已实测通过 |
| Responses | 否 | 已实测通过 | 已实测通过 | 已实测通过 | 已实测通过 | 已实测通过 |
| Responses | 是 | 已实测通过 | 已实测通过 | 已实测通过 | 已实测通过 | 已实测通过 |

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT="1"
dotnet build TinyHarness.Tests/TinyHarness.Tests.csproj --no-restore -m:1 -nodeReuse:false -p:UseSharedCompilation=false -v minimal
dotnet test TinyHarness.Tests/TinyHarness.Tests.csproj --no-build --filter "FullyQualifiedName~SessionResumeProtocolBaselineTests|FullyQualifiedName~SessionResumeTests|FullyQualifiedName~MicrosoftAiChatClientResponsesTests|FullyQualifiedName~MicrosoftAiChatClientResponsesPhaseTests" -v normal
```

宿主实测结果：**58 项测试，58 通过，0 失败，0 跳过**（耗时 `2.12 s`）：
- `SessionResumeTests`：**21/21 通过**
- `MicrosoftAiChatClientResponsesTests`：**16/16 通过**
- `MicrosoftAiChatClientResponsesPhaseTests`：**12/12 通过**
- `SessionResumeProtocolBaselineTests`：**9/9 通过**（含双协议 × 压缩/未压缩 4 组合 HTTP 等价对照、旧会话权限迁移回归、多检查点演进及 3 项校验/拒绝路径）。

## 8. 工具执行证据与恢复语义基线

### 8.1 真实生产调用链（当前 JSONL 实现）

1. **派发前意图提交**：`ChatSessionHost.CheckpointExecutionAsync`（`ChatSessionHost.cs:894–926`）调用 `CompleteContextSnapshot()` 截取最后完整协议边界，暂设 `Session.PendingInspectionReason` 与清空 `Session.InspectionAcknowledgedUtc`，经 `SessionStoreWriter.CommitExecutionIntentAsync`（`SessionLogStore.cs:274`）可靠提交执行意图（`UnknownResult`）。若提交失败，抛出 `InvalidOperationException`，工具**不启动**。
2. **终态与历史记录**：`SessionLogRunRecorder` 同批追加脱敏 `audit` 与原文 `history`（含工具终态、`patchChanges`）。
3. **恢复与对账**：`SessionStoreReader.ProjectionBuilder.ApplyHistory`（`SessionLogStore.cs:1951`）与 `ReconcileRun`（`SessionLogStore.cs:2187`）核对 `UnknownCallKey` 与 `_completedToolFacts`，拒绝终态降级、改名、遗漏或缺少必要意图的已执行副作用。
4. **检查阻断与确认**：`SessionResume.Restore` 按 `PendingInspectionReason`、`InspectionAcknowledgedUtc` 与未知副作用事实推导 `NeedsInspection`；用户确认后持久化，后续出现新的未知副作用时清空旧确认并重新阻断。

### 8.2 既有故障注入与 MCP 图片复核实测

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT="1"
dotnet test TinyHarness.Tests/TinyHarness.Tests.csproj --no-build --filter "FullyQualifiedName~SessionJournalFaultTests|FullyQualifiedName~ChatSessionPersistenceTests" -v normal
```

- **沙箱内实测**：`SessionJournalFaultTests` + `ChatSessionPersistenceTests`：**43/43 通过**（覆盖执行意图提交失败不启动、准备失败/拒绝/取消为 `KnownNotStarted`、终态历史与 `Run` 快照顺序校验、缺少意图拒绝、重复终态拒绝、部分补丁取消与临时文件清理失败保持 `UnknownResult`、写入故障 poison 不重试、检查确认持久化与新未知结果失效）。
- **`MultimodalMcpSessionTests.RejectedImageCallNeverReachesReceiver` 复核**：
  - 沙箱内：HTTP（`stdio=false`）8/8 通过；stdio（`stdio=true`）8/8 失败（`UnauthorizedAccessException`，沙箱阻止连接 stdio 子进程）。
  - 宿主（`BypassSandbox: true`）：**16/16 全部通过**，确认为沙箱进程隔离限制而非生产缺陷。

### 8.3 A～O 恢复行为矩阵（旧后端，已校正证据等级与 A1/B 判定表述）

> 说明：表中区分「是否实际执行」「是否存在可靠意图」「是否存在终态」「当前恢复逻辑是否阻断」与「是否需要人工检查」。对于仅存在准备记录（A1）或仅存在审批通过记录（B）的场景，**仅凭现有持久化证据无法判定是否实际执行**，不应写成“未执行”。

| 场景 | 已持久化事实 | 实际状态 / 可判定性 | 当前恢复是否阻断 | 拒绝恢复 | 直接测试证据 / 源码依据 | 验证层次 |
| --- | --- | --- | :---: | :---: | --- | --- |
| A1. 仅有准备证据 | 仅有准备记录，无可靠意图、无派发/终态记录 | **仅凭现有持久化证据无法判定是否实际执行**（无可靠意图、无终态；现行恢复逻辑未阻断、未要求人工检查） | 否 | 否 | `SessionResume.PendingInspectionReason` 仅按 `PendingInspectionReason` 与 `UnknownResult` 阻断；缺派发证据本身不能证明未执行，也不能构成终态 | 仅源码确认 |
| A2. 准备期间取消并落盘 | 终态 `KnownNotStarted` | `KnownNotStarted`（已确认未启动，有终态） | 否 | 否 | `CancelDuringToolPreparation_RecordsKnownNotStartedWithoutTriggeringInspection` | 已有测试实测 |
| B. 仅有审批通过证据 | 仅有授权审计记录，无可靠意图、无派发/终态记录 | **仅凭现有持久化证据无法判定是否实际执行**（无可靠意图、无终态；现行恢复逻辑未阻断、未要求人工检查） | 否 | 否 | 授权不等同于执行意图、实际派发或终态；`SessionResume.Restore` 仅按 `PendingInspectionReason` 与 `UnknownResult` 阻断 | 仅源码确认 |
| C. 副作用意图已提交、无结算 | `intent` (`UnknownResult`) | `UnknownResult`（有可靠意图、无终态；需人工检查） | 是 | 否 | `SubmitTurn_SideEffectExecuteSeesDurableInflightIntentAtACompleteBoundary` | 已有测试实测 |
| D1. 执行意图提交失败 | 无 `intent` | `KnownNotStarted`（意图提交失败阻止派发） | 否 | 否 | `SubmitTurn_CheckpointFailureNeverExecutesTheSideEffectAndRecordsKnownNotStarted`、`IntentBeforeWriteFailure_PreventsToolStart` | 已有测试实测 |
| D2. 意图提交成功后派发前取消 | `run` 含 `UnknownResult` + 同批 `session-state(executionIntent=true)` → `ToolStarted` 取消 → `KnownNotStarted` | `KnownNotStarted`（结构化核对同一 `PersistedToolCallRecord` 的 `RunId`/`CallId`/`InvocationId`/`ToolName`/`Capability`/`SideEffects`/`UnknownResult`，且 `InvocationId` 贯通终态） | 否 | 否 | `CancelAfterIntentCommitted_BeforeDispatch_RecordsKnownNotStartedWithoutInspection`（`ExecuteCount=0`，`SessionResume.Restore` 无阻断） | 新增测试实测（结构化 JSONL + Restore） |
| E. 执行成功、结果已知 | 终态 `history` (`Succeeded=true`) | `ConfirmedResult` | 否 | 否 | `CancelRightAfterSingleFileCommit_PersistsConfirmedResultAndAllowsFollowUp` | 已有测试实测 |
| F. 执行失败、结果已知（`filesystem.read`） | 终态 `history` (`Succeeded=false`) | `ConfirmedResult` | 否 | 否 | `ApplyHistory_ConfirmedResultFailure_RestoresWithoutBlockingInspection`（含 `SessionResume.Restore`） | 新增测试实测 |
| G. 部分结果、执行不完整 | `outputIncomplete` / 不完整执行 | `UnknownResult`（需人工检查） | 是 | 否 | `ReturnExecutionIncomplete1176InThreeToolRound_PreservesFirstToolPairsThirdAndBlocksInspection` | 已有测试实测 |
| H. `apply_patch` 含未知逐文件状态 | 未知补丁 / 临时清理失败 | `UnknownResult`（需人工检查） | 是 | 否 | `CancelDuringTempCleanupFailure_RemainsUnknownAndBlocksInspection` | 已有测试实测 |
| I. 只读工具无意图有终态 | 终态 `history` | `ConfirmedResult` | 否 | 否 | `ReadOnlyTerminalHistoryBeforeFinalRun_RestoresWithoutExecutionIntent` | 已有测试实测 |
| J. 未知或缺失工具能力（无意图） | `Capability=null` 或未知字符串 | — | — | **是** | `ApplyHistory_UnknownOrNullCapability_WithoutIntent_IsRejected`（`ToolCapabilities.IsReadOnly` 返回 `false`，`SessionLogStore.cs:1918–1919` 判定 `requiresIntent=true`） | 新增测试实测 |
| K. 副作用缺失必要意图 | 缺少 `intent` | — | — | **是** | `ExecutedSideEffectWithoutIntent_IsRejected`（4 组） | 已有测试实测 |
| L. 身份错配/终态降级/遗漏/重复 | 冲突 `history`/`run` | — | — | **是** | `DuplicateTerminalInvocation_IsRejectedDespiteNewJournalRecordId`、`RunAfterTerminalHistory_CannotDowngradeRenameOrOmitInvocation`（4 组） | 已有测试实测 |
| M. 检查确认持久化 | `InspectionAcknowledgedUtc` | 已确认 | 否 | 否 | `AcknowledgementSurvivesRestartAndNewUnknownResultInvalidatesIt` | 已有测试实测 |
| N. 确认后新未知副作用失效 | 确认后新 `UnknownResult` | `UnknownResult`（需人工检查） | **是** | 否 | `AcknowledgementSurvivesRestartAndNewUnknownResultInvalidatesIt` | 已有测试实测 |
| O1. 旧脱敏 `CallId`（保留 `InvocationId`） | `CallId="[REDACTED]"` + 有效 `InvocationId` | 兼容恢复 | 视状态 | 否 | `DistinctInvocationsRestoreWithOriginalOrLegacyRedactedCallIds`（2 组） | 已有测试实测 |
| O2-1. 双侧缺失 `InvocationId`、`CallId` 唯一 | `Run` 与 `history` 的 `InvocationId` 均为 `null`，`call_a`/`call_b` | 按 `CallId` 恢复；`Reader` 与 `SessionResume.Restore` 均保持 `InvocationId=null`（不伪造） | 否（只读） | 否 | `LegacyMissingInvocationId_RestorationBehavior("O2-1-unique")`（`Reader` + `SessionResume.Restore`） | 新增测试实测（Reader + Restore） |
| O2-2/O2-3. 双侧缺失 `InvocationId`、`CallId` 重复或同为 `[REDACTED]` | `InvocationId=null`，相同 `CallId` | — | — | **是** | `LegacyMissingInvocationId_RestorationBehavior("O2-2-duplicate" / "O2-3-redacted")`（抛出 `duplicate terminal history`） | 新增测试实测 |
| O2-4. 单侧缺失 `InvocationId`（`Run` 保留、`history` 缺失） | `Run` 含 `inv-1`/`inv-2`，`history` 为 `null` | `Reader` 与 `SessionResume.Restore` 均保留原 `Run` 的 `InvocationId`（`inv-1`/`inv-2`），但存在单侧匹配歧义风险 | 否（只读） | 否（歧义风险） | `LegacyMissingInvocationId_RestorationBehavior("O2-4-one-sided")`（`L1942` 身份/意图复核跳过；`Reader` + `SessionResume.Restore` 实测；R1/R5 迁移需警惕） | 新增测试实测（Reader + Restore） |

### 8.4 Core 基准生成器修正与复测结果

- `TinyHarness.Tests/SessionStorageBaselineBenchmarkTests.cs` 已修正：
  - 提取共用 `CreateReadOnlyCallRecord` 与 `ResolveCapability`，消除 `MeasureMultiRunAsync` 中遗漏的 `Capability = "filesystem"`（全文件已无裸 `"filesystem"`），并删除 `GenerateLongRunAsync` 中的冗余局部变量 `sideEffects`。
  - 实现 `ExpectedLongRunManifest.Entries` 对 JSONL、`SessionHistoryCatalog.ReadPageAsync` 与 `SessionStoreReader.ReadAsync` 恢复后 `Run.ToolCalls` 的三方逐条对账，不再丢弃恢复结果。
  - `MultiRun` 成长基准断言恢复为 `10` 个 Run、每个 `50` 次 `filesystem.read` 只读调用、`500` 个唯一 `InvocationId`、累计条目 `10 * 50 * 51 / 2 = 12,750`。
- **最新实测结果（与 §3.1 同步，单次同进程测量）**：
  - `SmallScaleLongRun_WritesRealHistory_AndReconcilesIndependently`：**通过**（`256 ms`）。
  - `RealLongRunEquivalent_874ProcessRecords_ReconcilesAllHistoryAndPositions`（`[Explicit]`）：**通过**（`5 s`）：
    - `genMs=4,039.0`, `jsonlBytes=30,868,510`（约 29.44 MiB）, `runRecords=522`, `cumulativeToolEntries=123,322`, `restoredInvocations=472`
    - `process=402`, `tool=472`, `totalGroup=874`, `catalogReadable=874`
    - `confirmed=469`, `notStarted=3`, `unknown=0`, `executedReadOnly=423`, `executedSideEffect=46`, `notStartedShell=3`, `applyPatch=38`, `writeFile=8`, `minEditWritePos=401`, `maxEditWritePos=446`
    - `catalogMs=621.7`, `readMs=465.4`
  - `WriteAmplification_Growth250_To_1000_IsMeasuredIndependently`（`[Explicit]`）：**通过**（`11 s`），数据见 §3.1 表。

## 9. Release 性能基线、独立进程冷开与其余规模边界

测量环境：
- **OS**：Microsoft Windows `10.0.26300`（x64）
- **CPU**：`AMD Ryzen 9 8945HX with Radeon Graphics`（32 逻辑处理器；从普通用户只读注册表 `HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0\ProcessorNameString` 读取，未修改机器配置）
- **Runtime / SDK**：`.NET 11.0.1` / `.NET SDK 11.0.101`
- **构建配置**：`Release/net11.0`（与 §3.1 历史 `Debug` 单次数据严格分开列示，不混合比较）
- **统计口径**：P95 采用 nearest-rank `sorted[Ceiling(0.95 * n) - 1]`（仅对 `n = 30` 热读取与单次提交分布报告 P95；5 次独立进程冷开只报中位数与最小/最大值，不宣称稳定 P95）
- **验证运行标识**：`r0-perf-20261223`（隔离临时工作区 `c:\Code\.Net\TinyHarness\.tmp\r0-perf-20261223`，经子进程独立 `TEMP`/`TMP` 与 `DOTNET_CLI_TELEMETRY_OPTOUT=1` 运行，验证后已核对无测试数据残留并整目录清除）

复现命令：

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT="1"
dotnet build TinyHarness.Tests/TinyHarness.Tests.csproj -c Release --no-restore -m:1 -nodeReuse:false -p:UseSharedCompilation=false -v minimal
dotnet build TinyHarness.Desktop.Tests/TinyHarness.Desktop.Tests.csproj -c Release --no-restore -m:1 -nodeReuse:false -p:UseSharedCompilation=false -v minimal

# 8 组成长矩阵 + 256 MiB 上限与可靠前缀校验
dotnet test TinyHarness.Tests/TinyHarness.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~GrowthMatrix_8Combinations_SingleAndMulti_MeasuresStagesAndValidatesLimit" -v normal

# 30 次同进程热读取 + 真实尾窗与正向第一页对照
dotnet test TinyHarness.Tests/TinyHarness.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~RepresentativeSamples_RepeatWarmReads_AndReportsPercentiles" -v normal

# 40 次独立进程冷开 + 50,000 目录边界
dotnet test TinyHarness.Tests/TinyHarness.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~RepresentativeSamples_ColdStartInSeparateProcesses_MeasuresLatencyAndResources|FullyQualifiedName~CatalogEntryCapBoundary_49999_50000_50001_ReconcilesRetentionAndUnreachableRange" -v normal

# Desktop 2,400 / 600 / 32 MiB 主窗口边界
dotnet test TinyHarness.Desktop.Tests/TinyHarness.Desktop.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~MainTimelineRecordBoundary_2399_2400_2401_ReconcilesWindowAndRecovery|FullyQualifiedName~MainWindowTopLevelBoundary_599_600_601_ReconcilesEvictionAndRecovery|FullyQualifiedName~MainWindowBodyBytesBoundary_32MiB_ReconcilesEvictionAndRecovery" -v normal
```

### 9.1 8 组成长规模、原始分阶段统计与 256 MiB 上限实测（单次 Release 测量）

#### 表 9.1a：规模、实际成功调用数与容量状态

| 模式 | Runs | 请求调用 | 实际成功 | 失败序号 | 成功批次 | Run记录 | 累计条目 | 文件字节 | 文件MiB | 剩余容量(B) | 状态 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| Single | 1 | 250 | 250 | — | 251 | 250 | 31,375 | 9,148,370 | 8.72 | 259,287,086 | `OK` |
| Single | 1 | 500 | 500 | — | 501 | 500 | 125,250 | 36,285,841 | 34.60 | 232,149,615 | `OK` |
| Single | 1 | 1,000 | 1,000 | — | 1,001 | 1,000 | 500,500 | 144,560,796 | 137.86 | 123,874,660 | `OK` |
| Single | 1 | 2,000 | 1,363 | 1,364 | 1,364 | 1,363 | 929,566 | 268,412,351 | 255.98 | 23,105 | `TotalLogLimitAtCall1364` |
| Multi | 5 | 250 | 250 | — | 251 | 250 | 6,375 | 1,987,357 | 1.90 | 266,448,099 | `OK` |
| Multi | 10 | 500 | 500 | — | 501 | 500 | 12,750 | 3,979,815 | 3.80 | 264,455,641 | `OK` |
| Multi | 20 | 1,000 | 1,000 | — | 1,001 | 1,000 | 25,500 | 7,965,510 | 7.60 | 260,469,946 | `OK` |
| Multi | 40 | 2,000 | 2,000 | — | 2,001 | 2,000 | 51,000 | 15,988,931 | 15.25 | 252,446,525 | `OK` |

#### 表 9.1b：原始分阶段计时（含未归类开销与端到端口径说明）

| 数据集 | InitialCommitMs | BuildMs | CopyMs | CommitTotalMs | FailedCommitMs | UnclassifiedMs | WriteTotalMs | CommitTotal/WriteTotal | CatalogMs | ReadMs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Single(1x250) | 33.130 | 0.796 | 0.334 | 627.71 | 0.000 | 9.96 | 671.93 | 93.42% | 279.55 | 225.75 |
| Single(1x500) | 2.513 | 1.180 | 0.736 | 1,551.65 | 0.000 | 9.12 | 1,565.21 | 99.13% | 515.22 | 267.03 |
| Single(1x1000) | 2.305 | 0.755 | 1.266 | 2,463.54 | 0.000 | 10.16 | 2,478.03 | 99.42% | 1,175.00 | 1,313.35 |
| Single(1x2000) | 2.484 | 1.244 | 2.574 | 3,940.66 | 3.562 | 14.22 | 3,964.74 | 99.39% | 1,956.38 | 1,789.24 |
| Multi(5x50) | 2.056 | 0.220 | 0.078 | 445.63 | 0.000 | 11.33 | 459.32 | 97.02% | 24.45 | 19.87 |
| Multi(10x50) | 2.716 | 0.413 | 0.160 | 906.48 | 0.000 | 9.20 | 918.97 | 98.64% | 42.10 | 41.41 |
| Multi(20x50) | 3.249 | 0.827 | 0.298 | 1,787.22 | 0.000 | 7.93 | 1,799.53 | 99.32% | 73.64 | 61.60 |
| Multi(40x50) | 2.821 | 1.633 | 0.581 | 3,645.91 | 0.000 | 7.88 | 3,658.83 | 99.65% | 131.81 | 118.17 |

**计时范围说明**：
- `WriteTotalMs` 覆盖 `SessionStoreWriter` 构造（建锁与打开文件）、初始空会话提交（`InitialCommitMs`，序号 1）、全部 `SessionTurn`/`SessionRun` 创建、`BuildMs`、`CopyMs`、全部成功工具调用的 `CommitAsync` 累计耗时（`CommitTotalMs`）、失败提交尝试耗时（`FailedCommitMs`，仅 `Single(1x2000)` 非零）以及 `writer.Dispose()`。
- `UnclassifiedMs = WriteTotalMs - InitialCommitMs - BuildMs - CopyMs - CommitTotalMs - FailedCommitMs`（`7.88–14.22 ms`），包含 writer 打开/释放、Turn/Run 对象创建、循环与 `Stopwatch` 统计开销。
- 在 `Single(1x250)` 中因首个样本包含首次创建/JIT 开销，`InitialCommitMs = 33.130 ms`，使 `CommitTotalMs / WriteTotalMs = 93.42%`；其余 7 组中工具调用 `CommitAsync` 占端到端写入耗时的 **`97.02%–99.65%`**（500 次及以上规模为 **`98.64%–99.65%`**）。

#### 表 9.1c：单次工具调用提交耗时分布（不含初始空会话提交与失败尝试）

| 数据集 | 成功提交数 | 中位数 (ms) | P95 (ms) | 最大值 (ms) | 前 10% 均值 (ms) | 后 10% 均值 (ms) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Single(1x250) | 250 | 2.429 | 3.660 | 14.339 | 2.353 | 3.162 |
| Single(1x500) | 500 | 3.077 | 4.533 | 13.629 | 1.921 | 3.813 |
| Single(1x1000) | 1,000 | 2.412 | 3.687 | 4.990 | 1.851 | 2.982 |
| Single(1x2000) | 1,363 | 2.832 | 4.383 | 18.596 | 1.869 | 3.679 |
| Multi(5x50) | 250 | 1.587 | 2.626 | 3.366 | 1.783 | 1.992 |
| Multi(10x50) | 500 | 1.590 | 2.683 | 4.018 | 1.811 | 1.789 |
| Multi(20x50) | 1,000 | 1.578 | 2.648 | 11.688 | 1.739 | 1.852 |
| Multi(40x50) | 2,000 | 1.614 | 2.679 | 3.490 | 1.838 | 1.803 |

#### 256 MiB 容量限制异常分类与可靠前缀恢复验证（P1 修正）

- **异常精确判定与反向约束**：仅当异常为 `SessionStoreException`、`InnerException is null` 且 `Message` 精确匹配生产常量消息 `"Session log would exceed 268,435,456 bytes; no data was appended."`（`SessionLogStore.cs` L771–L773，`SessionStoreWriter.MaxLogBytes`）时归类为 `TotalLogSizeLimit(SessionStoreException)`；单批 8 MiB 上限（`MaxSnapshotBytes`）、锁冲突、I/O 错误或任何其他异常均直接令测试失败。测试同时施加反向约束：在当前固定生成规则与 256 MiB 上限下，`Single(1x2000)` 必须实际触发总量上限（不硬编码 `1363`/`1364` 作为永久契约，仅断言生产容量不变量与前缀一致性），其余 7 组不得触发总量限制或任何异常。
- **`Single(1x2000)` 实测结果**（`r0-perf-20261223` / `r0-evidence-20261223` 两轮一致复现）：
  - 请求调用数：`2,000`；实际成功调用数：**`1,363`**；失败调用序号：**`1,364`**；已成功提交批次：**`1,364`**（1 次初始空会话提交 + 1,363 次工具调用提交）。
  - 实际文件字节：`268,412,351 B`（首轮） / `268,412,365 B`（复测，差异 14 B 来自批次 `WrittenUtc` 时间戳序列化长度），均约 `255.98 MiB`；生产上限：`268,435,456 B`（`256 MiB`）；剩余容量：`23,105 B` / `23,091 B`；失败前后文件长度严格相等，无半行或额外字节写入。
  - **可靠前缀三方核对**：
    1. `SessionLogScanner.ScanAsync(..., allowIncompleteTail: false)`：`LastSequence = 1,364`、`Warning = null`、`CapturedLength = 268,412,351`，扫描全部批次未见 `inv-1364`。
    2. `SessionHistoryCatalog.LoadAsync`：`ReliableUpperSequence = 1,364`、`Warning = null`（耗时 `1,956.38 ms`）。
    3. `SessionStoreReader.ReadAsync`：恢复 1 个 Turn、1 个 Run、恰好 `1,363` 次工具调用（`inv-1..inv-1363` 顺序与身份逐条匹配），`inv-1364` 未进入已提交事实（耗时 `1,789.24 ms`）。
  - **累计工具条目公式核对**：`1,363 × 1,364 / 2 = 929,566`（按实际成功调用数核对，不使用未达到的 2,000）。

### 9.2 同进程 30 次热读取与真实尾窗对照（P1 修正）

> **旧数据更正**：上一版报告中将 `RealLongRun874` 的 `catalog.ReadPageAsync(200, null)` 误标为 `CatalogLoad+TailPage`（实为正向第一页 `1..200`）。该旧值已作废，以下使用生产真实尾窗契约 `ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200, 8 MiB))` 重新实测。

- **逐 ID 对照验证（`RealLongRun874`，874 条持久化历史）**：
  - `Catalog.EntryCount == 874`（非空）。
  - **正向第一页**（`ReadPageAsync(200, null)`）：返回 200 条，逐 ID 匹配第 `1..200` 条，归属 `run-1`。
  - **真实尾窗**（`ReadWindowAsync(Tail, null, 200, 8 MiB)`）：返回 200 条正序记录，逐 ID 匹配第 `675..874` 条，归属 `run-1`，末项精确为第 `874` 条持久化记录，`HasEarlier = true`、`HasLater = false`、`Overflow = 0`。
  - 正向第一页与真实尾窗 ID 集合完全不相交。
- 注：`Single(500)`、`Single(1000)`、`Multi(10x50)` 为纯工具快照数据集（`Catalog.EntryCount == 0`），不执行尾窗读取。

| 数据集 | 操作 | 样本数 | 中位数 (ms) | 最小值 (ms) | 最大值 (ms) | P95 (ms) | 缓存条件 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| Single(500) | `Catalog.LoadAsync` | 30 | 287.48 | 266.12 | 345.04 | 321.00 | `WarmInProc` |
| Single(500) | `SessionStoreReader.ReadAsync` | 30 | 262.51 | 250.44 | 304.56 | 301.01 | `WarmInProc` |
| Single(1000) | `Catalog.LoadAsync` | 30 | 1,147.12 | 1,010.57 | 1,358.90 | 1,358.76 | `WarmInProc` |
| Single(1000) | `SessionStoreReader.ReadAsync` | 30 | 1,080.54 | 981.51 | 1,356.47 | 1,270.46 | `WarmInProc` |
| Multi(10x50) | `Catalog.LoadAsync` | 30 | 42.99 | 33.57 | 52.75 | 52.33 | `WarmInProc` |
| Multi(10x50) | `SessionStoreReader.ReadAsync` | 30 | 39.26 | 30.39 | 48.73 | 44.69 | `WarmInProc` |
| RealLongRun874 | A. `Catalog.LoadAsync` | 30 | 336.48 | 261.23 | 392.42 | 375.35 | `WarmInProc` |
| RealLongRun874 | B. 首次正向第一页 (`ReadPageAsync 200`) | 30 | 41.02 | 32.92 | 51.78 | 47.73 | `WarmInProc` |
| RealLongRun874 | C. 首次真实尾窗 (`ReadWindowAsync Tail 200`) | 30 | 42.15 | 32.15 | 47.81 | 47.73 | `WarmInProc` |
| RealLongRun874 | D. `Catalog.LoadAsync + TailWindow` | 30 | 377.07 | 293.90 | 440.16 | 417.80 | `WarmInProc` |
| RealLongRun874 | E. 已加载目录重复尾窗 (`RepeatTailWindow`) | 30 | 42.25 | 39.35 | 47.90 | 46.34 | `WarmInProc` |
| RealLongRun874 | F. `SessionStoreReader.ReadAsync` | 30 | 309.69 | 238.00 | 347.57 | 340.72 | `WarmInProc` |

- **关键观察**：在 `RealLongRun874` 上，即便是已加载目录上的重复尾窗读取（E）仍需约 `42.25 ms`，因为 200 条历史分散在 200 个独立 JSONL 批次中，每次尾窗读取仍要对 200 个批次逐次打开 `FileStream`、校验 SHA-256 并解析 JSON。

### 9.3 独立 OS 进程冷开测量（4 组 × 2 路径 × 5 次 = 40 个独立进程）

通过测试侧独立探针 `TinyHarness.IndexProbe`（`cold-read` 模式，不触碰生产 CLI/Desktop 入口）执行：
- 数据在父进程提前生成并关闭写者，子进程仅以只读方式访问同一份隔离数据，不计入 `dotnet build` 或数据生成耗时。
- 每组数据的 `CatalogLoad`（`RealLongRun874` 含 `TailWindow`）与 `SessionStoreReader.ReadAsync` 分别在**完全独立的 5 个新 OS 进程**中运行，避免目录全扫描后预热同一进程的 JIT/托管堆再测完整读取；进程独立性按 `(Pid, ProcessStartTicks)` 校验（避免 Windows 复用已退出进程 PID 造成误判）。
- **统计口径与缓存边界**：
  - **非操作系统文件缓存冷读**：未清空操作系统文件系统页缓存，不修改机器配置；测量反映的是**独立 OS 进程冷启动**（全新 .NET 运行时、全新 JIT、冷托管堆）下可能命中 OS 文件页缓存的首次读取。
  - `StartupMs`：覆盖父进程 `Process.Start` 至子进程进入 `Main` 入口（含 OS 进程创建与 .NET 宿主初始化，不含参数解析与读取）。
  - `OpMs`（`catalogMs` / `readMs`）与 `TailMs`：仅包裹目标生产异步读取调用（含该路径在新进程中的首次 JIT），**不包含**后置完整性校验、SHA-256 摘要计算与标准输出格式化。
  - `AllocMedMiB` 与 `GC0/1/2`：在目标读取调用前后立即采样（`GC.GetTotalAllocatedBytes(precise: true)`、`GC.CollectionCount`），位于后置校验与输出格式化之前。
  - `PeakWorkingSet64`：子进程全生命周期峰值指标，包含进程初始化、JIT、读取及后置校验/输出阶段，不直接等同于单次操作的额外内存分配。
- **样本完整性校验（位于计时/分配区间之外）**：
  - `Single(500)`：期望 `Turns=1, Runs=1, Calls=500, DistinctInvocations=500, CommitSeq=501, EntryCount=0`（纯工具快照样本不写 `history` 记录，通过 `SessionId`/`CommitSeq`/`HasHistoricalRuns=true`/`Warning=false` 验证真实加载）。
  - `Single(1000)`：期望 `Turns=1, Runs=1, Calls=1,000, DistinctInvocations=1,000, CommitSeq=1,001, EntryCount=0`。
  - `Multi(10x50)`：期望 `Turns=10, Runs=10, Calls=500, DistinctInvocations=500, CommitSeq=501, EntryCount=0`。
  - `RealLongRun874`：期望 `Turns=1, Runs=1, Calls=472, DistinctInvocations=472, EntryCount=874, TailCount=200`（`HasEarlier=true, HasLater=false, Overflow=0`），并按完整顺序核对全部 200 条尾窗记录 `(Id|RunId|Kind)` 的 SHA-256 摘要及首末条 ID。
- 5 次样本仅报告中位数、最小值、最大值，不宣称稳定 P95。

#### 复测结果（运行标识 `r0-evidence-20261223`，含完整后置校验与精确分配边界）

| 数据集 | 独立进程操作 | N | 启动中位 (ms) | 操作中位 (ms) | 操作最小 (ms) | 操作最大 (ms) | 尾窗中位 (ms) | 峰值工作集中位 (MiB) | 操作分配中位 (MiB) | GC0/1/2 中位增量 | 实测子进程 PID |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |
| Single(500) | `catalog-only` | 5 | 60.61 | 1,110.21 | 1,056.45 | 1,156.38 | — | 62.03 | 165.71 | `10/1/0` | `49820,27868,4532,26552,9908` |
| Single(500) | `reader-full` | 5 | 59.85 | 1,067.71 | 1,017.02 | 1,078.76 | — | 60.30 | 165.43 | `10/1/0` | `39560,45228,37876,36692,47920` |
| Single(1000) | `catalog-only` | 5 | 58.17 | 2,806.74 | 2,721.32 | 2,920.99 | — | 72.57 | 655.64 | `40/1/0` | `47960,50168,49324,44020,27712` |
| Single(1000) | `reader-full` | 5 | 57.67 | 2,774.73 | 2,751.70 | 3,030.88 | — | 70.43 | 654.99 | `40/1/0` | `37048,18704,50068,10928,18920` |
| Multi(10x50) | `catalog-only` | 5 | 57.93 | 191.56 | 189.25 | 199.45 | — | 58.01 | 18.94 | `1/0/0` | `42276,41672,27656,34020,11096` |
| Multi(10x50) | `reader-full` | 5 | 59.01 | 178.90 | 177.04 | 184.12 | — | 56.86 | 18.75 | `1/0/0` | `16224,27104,27388,39640,15648` |
| RealLongRun874 | `catalog-tail` | 5 | 58.18 | 1,060.04 | 1,034.26 | 1,077.27 | 52.61 | 63.75 | 162.11 | `10/1/0` | `35764,43872,36488,27088,49452` |
| RealLongRun874 | `reader-full` | 5 | 59.42 | 1,091.39 | 1,031.62 | 1,189.25 | — | 60.53 | 145.95 | `9/1/0` | `36256,37680,7308,46536,6924` |

#### 历史初测对照（运行标识 `r0-perf-20261223`，补强完整性校验前）

| 数据集 | 独立进程操作 | N | 启动中位 (ms) | 操作中位 (ms) | 操作最小 (ms) | 操作最大 (ms) | 尾窗中位 (ms) | 峰值工作集中位 (MiB) | 操作分配中位 (MiB) | GC0/1/2 中位增量 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| Single(500) | `catalog-only` / `reader-full` | 5 / 5 | 65.63 / 73.23 | 1,353.54 / 1,173.76 | 1,207.19–1,395.16 / 1,156.31–1,425.54 | — | — | 62.50 / 60.71 | 165.66 / 165.41 | `10/1/0` / `10/1/0` |
| Single(1000) | `catalog-only` / `reader-full` | 5 / 5 | 63.04 / 63.34 | 3,022.84 / 3,123.37 | 2,887.97–3,216.54 / 2,878.99–3,210.78 | — | — | 72.29 / 70.49 | 655.20 / 655.41 | `40/1/0` / `40/1/0` |
| Multi(10x50) | `catalog-only` / `reader-full` | 5 / 5 | 60.36 / 59.64 | 207.12 / 180.46 | 201.45–240.04 / 178.47–189.20 | — | — | 58.24 / 56.66 | 18.92 / 18.73 | `1/0/0` / `1/0/0` |
| RealLongRun874 | `catalog-tail` / `reader-full` | 5 / 5 | 62.71 / 64.74 | 1,182.01 / 1,104.33 | 1,094.70–1,303.64 / 1,018.34–1,142.17 | 56.27 / — | — | 63.96 / 60.31 | 162.11 / 145.95 | `10/1/0` / `9/1/0` |

- **两轮差异说明**：
  - 按 `(首轮中位数 - 本轮中位数) / 首轮中位数 × 100%` 复算，8 组主要操作中位数在 `r0-evidence-20261223` 中较 `r0-perf-20261223` 下降约 **`0.9%～18.0%`**（其中 `Multi(10x50)` `Reader` 降幅 `0.9%`、`RealLongRun874` `Reader` 降幅 `1.2%`、`Single(500)` `Catalog` 降幅 `18.0%`；`RealLongRun874` 尾窗下降约 `6.5%`）。
  - 内存与 GC 方面，两轮各对应样本的操作级分配量**高度接近**（例如 `Single(1000)` `Catalog` 为 `655.64` vs `655.20 MiB`，并非完全相同），各对应样本的 `GC0/1/2` 次数中位数一致；且后置完整性校验位于核心计时与分配/GC 采样区间之后（不能仅凭分配量接近推导绝对不存在任何测量扰动）。
  - 耗时变化属于两轮独立测量之间的波动；宿主负载、热管理、进程初始化与系统缓存状态等均可能产生影响，当前未独立采集 CPU 频率、温度与后台负载，**无法确认具体原因**，也不将两轮差异认定为性能优化成果。
- **独立进程首次读取与同进程热读取倍率（同数据集、同操作逐项对照，严格区分三类缓存层次）**：
  - 以下倍率均基于**同进程热读取**（§9.2，30 次中位数）对比**独立进程首次读取**（`r0-evidence-20261223`，5 次中位数；进程冷运行时/冷 JIT/冷托管堆，未清空 OS 文件页缓存，**非 OS 文件缓存冷读**）：
    - 8 组 `Catalog.LoadAsync` / `SessionStoreReader.ReadAsync` 主操作整体倍率为 **`2.45×～4.56×`**（`r0-perf-20261223` 为 `2.64×～4.82×`）：`Single(1000)` `Catalog` `2.45×` / `Reader` `2.57×`，`RealLongRun874` `Catalog.LoadAsync` `3.15×` / `Reader` `3.52×`，`Single(500)` `Catalog` `3.86×` / `Reader` `4.07×`，`Multi(10x50)` `Catalog` `4.46×` / `Reader` `4.56×`。
    - `RealLongRun874` 单项 `ReadWindowAsync(Tail, 200)`（在同子进程 `Catalog.LoadAsync` 之后读取）：`52.61 ms` 对比同进程首次尾窗 `42.15 ms`，倍率为 **`1.25×`**（`r0-perf-20261223` 为 `1.33×`）。

### 9.4 其余规模边界实测（对照专项计划 §9.1）

| 边界维度 | 样本 | 持久化条数 | 目录可识别 | 首屏已挂载记录 | 首屏窗口计数 (`Resident`/`TopLevel`) | 是否触发淘汰 | 可恢复补读路径 | 永久不可达范围 |
| --- | --- | ---: | ---: | ---: | --- | :---: | --- | --- |
| 主时间线 2,400 记录（24 Run） | `2,399` | 2,399 | 2,399 | 2,300 | `2,323` / `23` | **是**（组头 +24 致 `2,423 > 2,400`） | 双向窗口可完整读回 (`2,399/2,399`) | `(none)` |
| 主时间线 2,400 记录（24 Run） | `2,400` | 2,400 | 2,400 | 2,300 | `2,323` / `23` | **是**（组头 +24 致 `2,424 > 2,400`） | 双向窗口可完整读回 (`2,400/2,400`) | `(none)` |
| 主时间线 2,400 记录（24 Run） | `2,401` | 2,401 | 2,401 | 200 | `202` / `2` | 是（直接进入尾窗模式） | 双向窗口可完整读回 (`2,401/2,401`) | `(none)` |
| 主窗口 600 顶层项（Final 消息） | `599` | 599 | 599 | 599 | `600` / `600` | 否 | 全量已在屏 (`599/599`) | `(none)` |
| 主窗口 600 顶层项（Final 消息） | `600` | 600 | 600 | 599 | `600` / `600` | **是**（含 1 项非历史项致 `601 > 600`） | 双向窗口可完整读回 (`600/600`) | `(none)` |
| 主窗口 600 顶层项（Final 消息） | `601` | 601 | 601 | 599 | `600` / `600` | 是 | 双向窗口可完整读回 (`601/601`) | `(none)` |
| 主窗口 32 MiB 正文（64 顶层项） | `32 MiB - 1` (`33,554,431 B`) | 64 | 64 | 64 | `65` / `65` (`33,554,431 B`) | 否 | 全量已在屏 (`64/64`) | `(none)` |
| 主窗口 32 MiB 正文（64 顶层项） | `32 MiB` (`33,554,432 B`) | 64 | 64 | 64 | `65` / `65` (`33,554,432 B`) | 否（含等号 `<= 32 MiB`） | 全量已在屏 (`64/64`) | `(none)` |
| 主窗口 32 MiB 正文（64 顶层项） | `32 MiB + 1` (`33,554,433 B`) | 64 | 64 | 63 | `64` / `64` (`33,030,145 B`) | 是（淘汰 1 项） | 双向窗口可完整读回 (`64/64`) | `(none)` |
| 历史目录 50,000 条硬上限（轻量批） | `49,999` | 49,999 | 49,999 | — | 文件 `33.48 MiB`，加载 `1,479.29 ms` | 否 | 完整保留 `1–49,999` | `(none)` |
| 历史目录 50,000 条硬上限（轻量批） | `50,000` | 50,000 | 50,000 | — | 文件 `33.48 MiB`，加载 `565.19 ms` | 否（含等号 `<= 50,000`） | 完整保留 `1–50,000` | `(none)` |
| 历史目录 50,000 条硬上限（轻量批） | `50,001` | 50,001 | **37,501** | — | 文件 `33.48 MiB`，加载 `605.59 ms` | **是**（丢弃最旧 25% = `12,500`） | 目录保留 `12,501–50,001`，**无目录补读路径** | **`1–12,500`（经目录永久不可达）** |

- **当前实现行为记录（留待 R4/后续计划处理，R0 不改生产代码）**：
  1. `SessionViewModel.HistoryWindow.cs` 中 `MountedRecordCount()` 对每个 `ProcessGroupItemViewModel` 额外计入 `+1`（组头本身），导致 24 个 Run 的 `2,399`/`2,400` 条记录在补齐时达到 `2,423`/`2,424 > 2,400` 而触发 1 组淘汰（但仍可通过双向补读完整恢复）。
  2. `SessionViewModel.Items` 含有 1 个非历史顶层项，导致 `600` 条 `Final` 顶层消息达到 `601 > 600` 触发淘汰（同样可双向恢复）。
  3. 32 MiB 主窗口正文与 50,000 条目录上限均为含等号（`<=`）。主窗口三个边界（2,400 / 600 / 32 MiB）均有双向补读路径，**永久不可达数为 0**；而 **50,000 目录硬上限**在 `50,001` 时丢弃最旧四分之一（`1–12,500`），通过目录永久不可达（仅保留 `TruncationNotice` 提示）。

## 10. R2 / R6 性能回归阈值草案（对照 SQLite 后端）

本节严格区分四类内容：
1. **实际测量结果**：见 §9.1–§9.4 同机 `Release/net11.0` 数据。
2. **必须满足的结构性与语义要求**：不以百分比妥协，属于准入硬门槛。
3. **建议性能回归阈值**：基于旧版 30 次热读取与 5 次独立进程冷开波动预先设定，供 R2/R6 同机同配置对照。
4. **后续阶段才有条件验证的指标**：当前 JSONL 缺乏对应基线，需在 R2/R4/R6 补建。

### 10.1 必须满足的结构性与语义要求（硬门槛）

- **写放大结构性要求**：固定每次工具调用的状态变化数量时，新增调用**不得重复持久化此前所有工具调用**；单 Run 写入字节数与序列化调用条目数须随调用数 $N$ 呈 $O(N)$ 线性增长（不得保留 $O(N^2)$ 累计 `ToolCalls[]` 快照），且单 Run `2,000` 次只读调用不得再触发 256 MiB 上限中断。
- **恢复与可达性语义要求**：A～O 工具恢复矩阵、双协议 × 压缩/未压缩 HTTP 等价、事务 A/B 故障注入语义不退化；874 条长 Run 与 50,001 条目录场景在 R4 完成后不再存在因 400 项组截断或 50,000 目录硬上限导致的永久不可达范围。

### 10.2 R2 / R6 建议量化回归阈值表

| 指标类别 | 旧实现基线（Release） | 样本数 | 旧版波动范围 | R2/R6 建议阈值 / 可接受回归幅度 | 设定依据 | 未达到时的处理原则 |
| --- | --- | ---: | --- | --- | --- | --- |
| 短会话写入 (`Multi 5x50`, 250 calls) | `WriteTotalMs = 459.32 ms`（单次） | 1（250 次提交） | 单次提交 `1.587 ms` 中位 / `2.626 ms` P95 | 同机 `WriteTotalMs ≤ 1.25×` 旧基线（`≤ 575 ms`）；R2 需跑 ≥ 5 次取中位数对照 | 允许 SQLite WAL + `FULL` 同步的固定事务开销略高于 JSONL 追加，但不可显著劣化短会话体验 | 定位同步/索引/连接池开销，优化事务批次；超阈值不切主存储 |
| 短会话热读取 (`Multi 10x50`) | `Catalog.Load = 42.99 ms`；`Reader = 39.26 ms` | 30 | `33.57–52.75 ms`（约 ±22%）；`30.39–48.73 ms` | 首屏元数据+尾窗 `≤ 1.0×` 旧 `Catalog.Load`（`≤ 43 ms`）；完整读取 `≤ 1.20×` 旧 `Reader`（`≤ 47 ms`） | 旧版 30 次热读取自身波动约 ±22%；索引直查首屏不应慢于旧版全扫描，完整恢复允许少量关系表拼接开销 | 检查查询计划（`EXPLAIN QUERY PLAN`）与 N+1 查询；修正索引后再评估 |
| 长 Run 写入 (`Single 1x1000` / `1x2000`) | `1x1000`: `2,478.03 ms`；`1x2000`: 在 1,364 处失败（`3,964.74 ms`） | 1（1,000 / 1,363 次提交） | `1x1000` 前 10% 均值 `1.851 ms` → 后 10% `2.982 ms`（明显随长度劣化） | `1x1000` 写入 `≤ 0.85×` 旧基线且后 10% 提交均值相对前 10% 漂移 `≤ 1.25×`；`1x2000` 必须完整成功且呈线性扩展 | 去除 $O(N^2)$ 序列化后，长 Run 写入总耗时与尾段提交耗时均应显著改善且无二次漂移 | 视为存在残留全量复制/全量重序列化热点，阻止进入 R3/R6 切换 |
| 单次提交 P95 | `Multi`: `2.63–2.68 ms`；`Single(1000)`: `3.69 ms` | 250–2,000 次提交 | `Multi` 稳定 `2.6–2.7 ms`；`Single` 随长度升至 `4.53 ms` | 各类规模下稳态单次提交 P95 `≤ 4.0 ms`（且不得随 Run 内调用数超线性增长） | 兼容 SQLite `FULL` 同步与单会话短事务；同时防止 WAL 检查点偶发长尾 | 检查是否发生大事务、长读阻塞检查点或多余二级索引写入 |
| 目录构建 / 首屏索引就绪 (`RealLongRun874` / `Single 1000`) | 热：`336.48 ms` / `1,147.12 ms`；冷：`1,182.01 ms` / `3,022.84 ms` | 30（热）/ 5（冷） | 热 `261–392 ms` / `1,011–1,359 ms`；冷 `1,095–1,304 ms` / `2,888–3,217 ms` | SQLite 无需全日志扫描建目录：首屏索引就绪（热）`≤ 0.25×` 旧 `Catalog.Load`（`874` 样本 `≤ 85 ms`） | 消除全文件顺序扫描与 SHA-256 是重构核心收益之一；设定保守 4× 改善门槛而非夸大承诺 | 若未达标，检查是否退化为全表扫描或首屏物化了全部正文 |
| 尾窗读取 (`RealLongRun874` 200 条) | 首次尾窗 `42.15 ms`；重复尾窗 `42.25 ms`；`Load+Tail = 377.07 ms` | 30 | `32.15–47.81 ms`（约 ±18%）；`Load+Tail` `293.9–440.2 ms` | 尾窗 200 条（含首屏就绪）热中位 `≤ 50 ms`（相对旧 `Load+Tail 377 ms` 改善明显；相对旧单次 `ReadWindow 42 ms` 不退化） | 旧版 200 次独立 `FileStream` 打开与 SHA-256 占 ~42 ms；SQLite 范围查询应消除逐批文件打开开销 | 检查是否按行 N+1 查正文或未命中时间线覆盖索引 |
| 完整会话读取 (`SessionStoreReader.ReadAsync`) | `RealLongRun874`: 热 `309.69 ms` / 冷 `1,104.33 ms`；`Single 1000`: 热 `1,080.54 ms` / 冷 `3,123.37 ms` | 30（热）/ 5（冷） | 热 ±15%～20%；冷 ±6%～10% | `Single 1000` 与 `RealLongRun874` 完整读取热/冷中位均 `≤ 0.60×` 旧基线 | 去除累计 `ToolCalls[]` 冗余解析与反复 `ToList/FindIndex` 后应有实测下降 | 排查恢复侧重建投影是否引入新的二次复杂度或逐行查询 |
| 独立进程冷开 (`RealLongRun874` 首屏 `Catalog+Tail`) | 进程启动 `62.71 ms` + 操作 `1,182.01 ms` + 尾窗 `56.27 ms`（总读取 `~1,238 ms`） | 5（每路径） | `1,094.70–1,303.64 ms`（±9%） | 扣除进程启动后，首屏冷开（就绪 + 尾窗 200 条）中位数 `≤ 0.50×` 旧基线（`≤ 620 ms`），R2/R6 同样测 ≥ 5 个独立 OS 进程 | 独立进程冷开包含 SQLite 原生库加载与首次查询编译，设定保守 2× 改善门槛 | 分析 SQLite 初始化、PRAGMA 探测与首屏查询耗时，避免在 R6 前宣称改善 |
| 峰值工作集与托管分配（独立进程冷开） | `Single 1000`: 峰值 `72.29 MiB`，分配 `655.20 MiB`；`874`: 峰值 `63.96 MiB`，分配 `162.11 MiB` | 5 | `PeakWs` 波动 < 3 MiB；`Alloc` 高度稳定 | 首屏冷开峰值工作集 `≤ 1.15×` 旧基线（允许 SQLite 页面缓存固定底噪），托管分配 `≤ 0.50×` 旧基线（`Single 1000` 显著下降） | `PeakWorkingSet64` 包含运行时与原生 SQLite 页缓存，不宜要求绝对小于空进程；托管分配应随去冗余大幅下降 | 检查是否把大正文提前物化进内存或未限制 SQLite cache_size |
| 磁盘占用（主库 + 索引 + WAL 峰值 + 检查点后） | `Single 1000`: `137.86 MiB`；`Single 2000`: `>256 MiB` 失败；`Multi 40x50`: `15.25 MiB`；`874`: `29.44 MiB` | 1（确定性生成） | 确定性，字节波动 < 0.01% | 检查点后总占用（主库+索引）：`Single 1000` `≤ 0.25×` 旧 JSONL（`≤ 35 MiB`）；`Multi 40x50` `≤ 1.50×` 旧 JSONL（`≤ 23 MiB`）；`RealLongRun874` `≤ 0.40×` 旧 JSONL（`≤ 12 MiB`）；同时单列 WAL 峰值 | 长 Run 去除 $O(N^2)$ 累计数组应大幅缩减体积；短多 Run 允许 SQLite 页头与 B-Tree 索引的合理常数膨胀 | 检查是否误存重复正文、冗余索引或未执行 WAL checkpoint |
| 跨会话并发竞争 | **本轮无 JSONL 对照基线**（JSONL 为逐会话独立文件） | 0（待 R2） | — | **待 R2 实测建立**：两进程并行写入不同会话时，短事务排队 P95、忙等待失败率与 WAL 增长需在 R2 给出实测门槛 | SQLite WAL 下同库写入串行，是新架构特有风险，不能凭空预设百分比 | 若短事务+有界调度下仍出现不可接受阻塞，按计划 §6 评估拆库 |

### 10.3 当前状态与 R0 结论

- **R0 已完成并通过独立 Review**：源码链路盘点、`tinyharness.session-log/1` 全量映射、双协议 × 压缩/未压缩 HTTP 等价对照、A～O 工具恢复矩阵（含 D2 结构化 JSONL 校验、O2 `Reader + Restore` 校验与 A1/B 判定校正）、`Release` 8 组成长矩阵与 256 MiB 上限反向约束及可靠前缀核对、真实尾窗与正向第一页 30 次热读取对照、40 次独立 OS 进程冷开（含后置完整性与尾窗 SHA-256 校验、工作集/分配/GC/硬件信息）、§9.1 其余规模边界（`2,400 / 600 / 32 MiB / 50,000`）与 R2/R6 回归阈值草案。
- **明确移交后续阶段的未验事项与既有缺陷**（R0 验收通过不代表已修复或已验证）：R1 契约与状态机冻结、R1/R5 旧记录单侧缺失 `InvocationId`（`O2-4`）歧义风险、R2 SQLite 性能可行性与跨会话写竞争基线及阈值校准、R4 长 Run 组内 400 项截断与 50,000 目录硬上限不可达问题、R4 真实 GUI 滚动/帧时间/资源验收、R5/R6 迁移/备份/恢复/回退/真实断电验证，以及后续真实模型宿主端到端验证。
- **阶段结论**：**R0 正式结束，下一阶段为 R1（契约与状态机冻结，尚未开始）**。尚未切换存储后端，未迁移用户数据。
