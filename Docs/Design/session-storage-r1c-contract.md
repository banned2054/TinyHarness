# 会话存储双后端契约与兼容对照（R1-C）

> 状态：R1-C **已完成并通过第四轮独立 Review**（R0、R1-A、R1-B、R1-C 均已完成并通过独立 Review，**R1 整体已完成**）。
> 本文在已通过独立 Review 的 [R0 基线报告](session-storage-baseline.md)、[R1-A 存储语义契约](session-storage-contract.md) 与 [R1-B 存储持久化与保护契约](session-storage-r1b-contract.md) 基础上，建立 R1-C 双后端共用契约测试入口、全量 22 种旧记录兼容矩阵、R0 工具矩阵诚实迁移投影与显式证据状态机联验、§5.1 历史查询对照、双协议三路径等价验证以及压缩与用量对账。
> **R2～R6 尚未实施**，尚未建立真实 SQLite 会话正文后端，未修改任何生产存储、协议、GUI、公开 API 或依赖，未迁移用户数据。

---

## 1. 双后端共用测试入口与三层隔离架构

实现位于 [R1CDualBackendContractHarness.cs](../../TinyHarness.Tests/SessionStorage/Contracts/R1CDualBackendContractHarness.cs)，未来 R2 SQLite 后端可直接实现 `IContractStorageParticipant` 接入同一套场景与逐字段深度比较器：

1. **原始来源层（`RawJournalSource` / `RawJournalSourceLoader`）**：直接从磁盘读取顺序 `.session.jsonl` 批次，参照生产 `SessionLogScanner` 逐批校验格式、文件/请求与批次 `SessionId` 一致性、`BatchId` 唯一与格式、连续 `Sequence`、非空批次、`Record.Id` 格式、中段空行/损坏与无换行尾行（`HasTrailingPartialLine`）；`MapFromRawSource` 再次逐批复核信封，防范内存中篡改 `SessionId`。
2. **参与者 1（`LegacyJsonlReferenceParticipant`）**：严格经由生产 `SessionStoreReader.ReadAsync`、`SessionStoreWriter.OpenExistingAsync`、`SessionResume.Restore`、`SessionHistoryReader.ReadPageAsync` 与 `SessionHistoryCatalog.LoadAsync` / `ReadWindowAsync` 观察，分离**严格续聊**（含尾部回退后的有效消息边界 `EffectiveCanonicalMessages`）与**历史浏览**。
3. **参与者 2（`TargetContractMappingParticipant`）**：仅从 `RawJournalSource` 独立映射目标契约事实：
   - 消费 `LegacyRunSnapshotConverter` 返回的增量事实构建诚实迁移工具投影 `MigratedToolFactProjection`（零伪造：原样保留可空 `BusinessSucceeded`、`Approval`、失败正文/`Stderr`、逐文件 `PatchChanges` 与缺失的 `InvocationId`，绝不为强塞进状态机而伪造授权、准备、结果或执行意图；冻结五维状态机 `ReferenceContractStateMachine` 与 `ContractToolExecutionDriver` 仅用于证据充分的显式场景）；
   - 使用强类型命名空间隔离键 `LegacyToolKey(RunId, HasInvocationId, KeyValue)` 防止缺失 `InvocationId` 的 `CallId` 与真实 `InvocationId` 碰撞；严禁跳过未匹配事实、严禁跨 Run 广播 `executionIntent=true`、严禁跨 Turn 复用 `RunId`；
   - 逐个校验全部演进 `compaction-checkpoint`、完整还原 `scopes-tracked` 文档快照、按原始 `(Sequence, RecordIndex)` 将未绑定含图用户输入写入 `TimelineWindowContractStore`；用量对账按 `(Sequence, RecordIndex)` 幂等去重并拒绝同来源冲突。
4. **逐字段深度比较器（`DualBackendEquivalenceComparator`）**：逐项深度比对原始协议消息与严格恢复有效消息边界 `EffectiveCanonicalMessages` 全字段（含 `ToolCalls` 参数、`TextItems` `phase`、`Reasoning` 受保护载荷脱敏比较）、有序 `Amendments`（不排序掩盖乱序）、模型选择链、权限选择/迁移、工作项及证据、项目规则、图片观察及逐文件补丁详情，并经保持数量的变异反例验证。

---

## 2. 证据到测试名映射表

### 2.1 批次一：22 种旧记录兼容与 R0 工具状态机联验

| 验证主题 | 对应测试文件与测试名 | 归类与关键断言 |
| --- | --- | --- |
| 22 种旧 `kind` 注册表与未知必需 `kind` 双端拒绝 | `R1CLegacy22KindsCompatibilityTests.Frozen22KindsRegistry_IsComplete_AndUnknownKindIsRejectedByBothParticipants` | `MustBeEquivalent` + `ExplicitlyRejected`：核对 22 种完整映射；`unknown-future-kind` 双端精确拒绝 |
| 18 种可共存 `kind` 真实落盘/中间态与最终态双端深度对照 + 保持数量变异反例 + 内存批次 `SessionId` 篡改反例 | `R1CLegacy22KindsCompatibilityTests.Core19Kinds_RealWriteCloseReopen_DualBackendParity_IntermediateStates_AndMutationCounterexamples` | `MustBeEquivalent` + `DeterministicDerived`：验证 `project-binding` 生效中间态（`Project` + `projectId`）及后续 `project-unassignment` 终态；核对 `permission-grant-event` 全字段；验证 `toolCalls[0].Arguments="changed"`、`TextItems[0].Phase`、`Reasoning.ProtectedData`（错误不泄露原串）、`WorkItem.Status`、`Amendment.Text` 变异必败及 `Batches[1] with { SessionId = newGuid }` 拒绝 |
| 磁盘真实篡改：跨会话批次、无换行尾行、跨 Turn 重用 `RunId` | `R1CLegacy22KindsCompatibilityTests.MutatedJournalEnvelope_CrossSession_BadBatchOrRecordId_CrossTurnRun_AndPartialTail_RejectedByBoth` | `ExplicitlyRejected`：验证磁盘变异日志双端精确异常类型与原因 |
| `project-assignment`（明确无项目） | `R1CLegacy22KindsCompatibilityTests.ProjectAssignment_NoProject_DualBackendParity` | `MustBeEquivalent` |
| `user-input` + `image-observation`（含图后仍有后续历史时保持 `HistoryRows` 与 `TimelineWindowContractStore` 原始顺序 + SHA-256/非紧邻拒绝） | `R1CLegacy22KindsCompatibilityTests.UserInputAndImageObservation_WithSubsequentHistory_PreservesTimelineOrderAndRejectsTampering` | `MustBeEquivalent` + `ExplicitlyRejected` |
| 预读 `image-observation`（`ToolCallId=null, Status=Unknown`）阻断、确认解除、新 Run 预读重阻断与 `Completed` 不误阻断双端回归 | `R1CLegacy22KindsCompatibilityTests.PreReadImageObservation_UnknownBlocks_AckClearsOld_NewPreReadReblocks_CompletedDoesNotBlock` | `MustBeEquivalent` |
| 旧七字段 `checkpoint` 精确拒绝 | `R1CLegacy22KindsCompatibilityTests.LegacySevenFieldCheckpoint_IsExplicitlyRejectedByBothParticipants` | `ExplicitlyRejected` |
| `run-amendment` 未接受即应用与 `model-selection` 修订断层拒绝 | `R1CLegacy22KindsCompatibilityTests.RunAmendment_ApplyWithoutAccept_AndSelectionChainGap_AreRejectedWithExactReasons` | `ExplicitlyRejected` |
| 多 Run 多调用累计快照线性去重、诚实迁移投影增量消费、逐文件 `apply_patch` 金标准与状态变异反例 | `R1CToolMatrixAndFaultContractTests.MultiRunMultiCall_CumulativeSnapshots_DeduplicateLinearly_AndVerifyPerFilePatchGoldStandard` | `MustBeEquivalent` + `DeterministicDerived` |
| 已确认旧风险重复快照不复活 + 新增未知风险重新阻断 | `R1CToolMatrixAndFaultContractTests.AcknowledgedUnknown_RepeatedInLaterSnapshot_DoesNotResurrectRisk_WhileNewUnknownReblocks` | `MustBeEquivalent` |
| 已确认后显式 `InspectionAcknowledgedUtc=null` 伴随新 `PendingInspectionReason` 不被旧确认吞掉、双端重新阻断 | `R1CToolMatrixAndFaultContractTests.AcknowledgedThenExplicitNullAckWithNewPendingReason_ReblocksBothParticipants` | `MustBeEquivalent` |
| 尾部不完整工具组整组回退 + 有效消息边界排除不完整组 + 中段损坏拒绝 | `R1CToolMatrixAndFaultContractTests.TrailingIncompleteToolGroup_RewindsWholeGroup_AndEffectiveBoundaryExcludesIncompleteGroup` | `MustBeEquivalent` + `ExplicitlyRejected` |
| 跨 Run 执行意图广播拒绝 + 未知执行状态字符串拒绝 | `R1CToolMatrixAndFaultContractTests.CrossRunIntentBroadcast_AndUnknownToolState_AreRejected` | `ExplicitlyRejected` |
| 负向反例（调用身份冲突、跨 Run 误合并、缺失意图、TxA 失败零派发） | `R1CToolMatrixAndFaultContractTests.NegativeCounterexamples_InvocationConflict_CrossRunMerge_MissingIntent_AreRejected` | `ExplicitlyRejected` |
| 零伪造迁移投影（`ConfirmedResult` 可空 `Succeeded`、缺失与真实 `InvocationId` 命名空间隔离）+ 显式证据五维状态机与 `ContractToolExecutionDriver`（无授权/显式拒绝/失败确认） | `R1CToolMatrixAndFaultContractTests.ExplicitEvidence_5DStateMachine_AndLegacyNoFabrication_Counterexamples` | `MustBeEquivalent` + `ExplicitlyRejected` |

### 2.2 批次二：§5.1 历史查询、双协议三路径、压缩与用量对账

| 验证主题 | 对应测试文件与测试名 | 归类与关键断言 |
| --- | --- | --- |
| §5.1 完整正向 226 行逐行对照、选择元数据对照、尾窗/双向、`ReadAroundKey` 与长 Run 独立窗口（含可执行差异归类）及整轮复制精确字符串预期 | `R1CHistoryQueryParityTests.Section51_FullForwardPaging_Metadata_TailBidirectional_AroundKey_LongRun_AndExactTurnCopy` | `MustBeEquivalent` + `TargetAddition` + `LegacyLimitation` |
| 超预算省略、批量详情、Unicode 代理对安全切片、`RowVersion` 实时合并与游标失效 | `R1CHistoryQueryParityTests.OversizedBody_UnicodeSlicing_LiveReconciliation_AndCursorInvalidation_Boundaries` | `MustBeEquivalent` + `TargetAddition` |
| R0 规模边界（引用 R0 `DesktopLongRunReachabilityBaselineTests` 与 `CatalogEntryCapBoundary_49999_50000_50001_ReconcilesRetentionAndUnreachableRange` 行为证据）+ 目标单 Run 450 项全量可达验证 | `R1CHistoryQueryParityTests.R0ScaleBounds_CiteBehavioralEvidence_AndVerifyTargetRunFullAddressabilityOver400` | `LegacyLimitation` / `TargetAddition`（明确区分常数核对与 R0 行为测试引用） |
| 双协议 × 已压缩/未压缩 4 组合三路径等价（A/B/C 均经同一生产 HTTP 路径） | `R1CDualProtocolCompactionAndUsageTests.ThreePathEquivalence_Continuous_StrictResumed_And_TargetMapped_MatchCanonicalAndHttpJson` | `MustBeEquivalent`：完整 canonical 与 HTTP JSON `JsonNode.DeepEquals` + 变异反例 |
| 非初始模型切换（v1→v2）、多检查点演进、项目规则三路径重建一致与损坏检查点双端拒绝 | `R1CDualProtocolCompactionAndUsageTests.NonInitialModel_MultiCheckpoint_ProjectInstructions_ThreePathParity_AndCorruptedCheckpointRejection` | `MustBeEquivalent` + `ExplicitlyRejected` |
| 压缩摘要防泄露扣留、Unicode + `\r\n` 后缀保留、工具组不可拆与原话篡改拒绝 | `R1CDualProtocolCompactionAndUsageTests.Compaction_WithholdsLeakedSummary_PreservesUnicodeSuffix_AndRejectsCorruptedState` | `MustBeEquivalent` + `ExplicitlyRejected` |
| 真实落盘 JSONL 端到端用量对账与 308/309 异常保留 | `R1CDualProtocolCompactionAndUsageTests.ModelUsageReconciliation_RealPersistedJournal_EndToEnd_AndPreserves308And309` | `DeterministicDerived` + `CannotReliablyInfer` |
| `model.request` 与 `model_usage` 双向唯一非空关联、同来源 `(Sequence, RecordIndex)` 幂等去重与冲突拒绝（含 1:1、多对一、一对多、全 null、跨批反例） | `R1CDualProtocolCompactionAndUsageTests.ModelUsageReconciliation_EnforcesBijectiveNonNullCorrelation_SourceDedup_AndConflictRejection` | `DeterministicDerived` + `CannotReliablyInfer` + `ExplicitlyRejected` |

---

## 3. 独立验收结果与未验证边界

### 3.1 第四轮独立验收实测结果

- **普通宿主（全量契约与协议基线）**：`134` 项 R1-A/B/C 契约测试 + `17` 项 `SessionResumeProtocolBaselineTests` 协议基线测试全部通过（沙箱内其中 4 项 `ThreePathEquivalence_*` 因本地 `HttpListener.Start()` 受限报 `ErrorCode: 6`）。
- **受限沙箱（恢复与历史回归）**：`114` 项恢复与历史回归测试全部通过。
- **最终合计**：**265 项通过，0 失败，0 跳过**；零生产代码修改，零真实用户数据变更。

### 3.2 未验证边界（如实声明）

1. **尚未建立真实 SQLite 会话正文后端（R2 未实施）**：本阶段目标参与者为基于 R1-A/R1-B 冻结契约模型的独立映射器，尚未对接真实 SQLite 正文表读写或跨会话 WAL 写竞争实测。
2. **本地 SSE HTTP 测试环境边界**：`ThreePathEquivalence_*` 与 `SessionResumeProtocolBaselineTests.NextRequest_*` 依赖 `HttpListener.Start()`，在受限沙箱内会因系统句柄限制失败（`HttpListenerException ErrorCode: 6`），需在普通宿主（无网络外发，仅本地环回端口）运行验证。
3. **R0 规模行为边界引用**：Desktop 旧单组 400 项 / 4 MiB 截断与 Catalog 50,000 条硬上限行为继续引用 R0 `DesktopLongRunReachabilityBaselineTests` 与 `SessionStorageBaselineBenchmarkTests.CatalogEntryCapBoundary_49999_50000_50001_ReconcilesRetentionAndUnreachableRange` 实证。
4. **真实模型调用、真实 GUI 滚动、真实 ACL 与断电持久性**：本阶段严格离线合成测试，不涉及真实模型、浏览器、真实用户数据或真实 ACL。
