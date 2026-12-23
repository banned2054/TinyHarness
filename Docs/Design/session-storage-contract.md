# 会话存储语义契约（R1-A）

> 状态：R1-A **已完成并通过独立 Review**（R1 整体已完成）。
> 本文仅覆盖 **R1-A（身份、事件、状态机、事务边界及旧记录映射）**，作为后续 R1-B、R1-C、R2 共用的语义依据。
> 本文**没有**修改生产存储行为、**没有**建立真实 SQLite 会话正文后端、**没有**迁移真实用户数据；R1-B（[R1-B 存储持久化与保护契约](session-storage-r1b-contract.md)）与 R1-C（[R1-C 双后端契约对照](session-storage-r1c-contract.md)）均已完成并通过独立 Review，R2 及后续阶段均尚未实施。

---

## 0. 文档约定与三态区分

本文对每项关键语义严格区分三类内容：

1. **当前 JSONL 实现（Current JSONL）**：经源码与现有测试核实的生产行为（`tinyharness.session-log/1`）。
2. **目标契约（Target Contract）**：后续 JSONL 参考适配器、SQLite 新存储、迁移及恢复逻辑必须共同遵守的业务语义。
3. **差异与处理阶段（Gap & Stage）**：当前实现与目标契约的明确差异、保留原因及后续解决阶段（R1-C / R2 / R3 / R5）。

文末第 8 节单列**待主审查 Agent 决策事项**，不将未决项表述为已冻结契约。

---

## 1. 身份模型

### 1.1 核心原则（硬约束）

1. **工具调用稳定身份**：必须由 `(SessionId, RunId, InvocationId)` 联合确定。
2. **协议 `CallId` 语义隔离**：`CallId`（provider raw call ID）仅保留模型协议配对语义，**不得**直接替代存储内部调用身份。
3. **合法作用域内允许 `CallId` 复用**：同一会话内，不同 Turn、不同 Run，甚至同一 Run 内不同 assistant 工具轮次，均允许模型重复发出相同的 `CallId`（源码证据：`AgentLoop.ValidateCallIds` 仅校验单个 assistant 轮次内 `CallId` 唯一；测试证据：`SessionJournalFaultTests.ReusedRawCallIdAcrossRounds_KeepsAppearanceOrderIncludingPreparationFailure`）。
4. **禁止派生伪身份**：`ToolName`、参数内容、时间戳、UI 显示位置均**不能**单独作为工具调用的稳定身份。
5. **三类身份严格分离**：
   - **存储内部身份**：`SessionId`、`TurnId`、`RunId`、`InvocationId`、`CommitId`、`EventId`。
   - **协议身份**：协议消息序号（`ProtocolIndex`）、协议 `CallId`、`AssistantTextItem.MessageId`、`PersistedReasoning.ItemId`。
   - **UI 展示身份**：`DisplayEntryId`（工具调用从准备/执行/结果到最终展示必须关联回同一 `InvocationId` 与同一 `DisplayEntryId`）。
6. **全链路关联**：工具调用从声明、准备、授权、执行意图、结算到展示历史，必须通过 `(SessionId, RunId, InvocationId)` 关联回同一调用与同一展示项。
7. **禁止伪造身份掩盖旧记录歧义**：迁移或读取缺失 `InvocationId` 的旧记录时，**不得**通过重新生成随机 ID 掩盖多候选或单侧冲突。

### 1.2 十二类逻辑对象身份契约表

| 逻辑对象 | 身份来源与形态 | 唯一性作用域 | 创建时机 | 允许为空 | 可修改 | 重开/续聊/压缩/迁移后稳定性 | 旧记录缺失身份处理 | 身份冲突拒绝条件 | 源码与测试依据 |
| --- | --- | --- | --- | :---: | :---: | --- | --- | --- | --- |
| **Storage** | 规范化目录根路径 + 业务库实例身份（`SessionStoreAuthority`） | 本机存储目录 | Storage 初始化 / 迁移建立 | 否 | 否（目录迁移需显式流程） | 跨重开/续聊/压缩稳定；迁移前后以独立版本与身份核对 | 旧目录无业务库身份时按未迁移旧模式处理 | 目录身份不匹配、链接越界或标记冲突时拒绝打开 | `SessionStoreAuthority.cs`、`SessionStorePaths.EnsureStoreLeaf` |
| **Session** | 32 位小写十六进制 `SessionId`（`Guid.NewGuid().ToString("N")`） | Storage 内唯一 | 会话创建（`ChatSessionHost`） | 否 | 否 | 永久稳定；压缩/重开/迁移不变 | 缺失或非 32 位十六进制直接拒绝 | 文件名与 `identity.id` 或批次 `sessionId` 不符、重复 `identity`、命中已删除墓碑时拒绝 | `SessionStoreWriter` ctor、`SessionLogScanner.ValidateBatch`、`SessionStoreReader.ReadAsync` |
| **Turn** | 32 位十六进制 `TurnId` | Session 内唯一 | 提交新用户回合（`ChatSessionHost.SubmitTurnCoreAsync`） | 否 | 否 | 永久稳定 | 旧记录 `turn.id` 缺失或空直接拒绝 | 同一 Session 内重复 `TurnId`，或 `run`/`history`/`user-input` 引用未知 `TurnId` 时拒绝 | `SessionTurn.cs`、`ProjectionBuilder.Apply` (`case "turn"`) |
| **Run** | 32 位十六进制 `RunId` | Session 内唯一（且归属单一 `TurnId`） | 创建回合执行尝试（`SessionRun`） | 否 | 否 | 永久稳定 | 旧记录 `run.id` 缺失直接拒绝 | 同一 Turn 重复 `RunId`、跨 Turn 复用 `RunId`、`ModelSelectionRevision` 变化、已结束 Run 再次 Finish 时拒绝 | `SessionRun.cs`、`ProjectionBuilder.Apply` (`case "run"`) |
| **协议消息及内容部分** | 消息：`ProtocolIndex`（Session 内 0-based 连续递增）+ 目标契约稳定 `MessageId`；内容部分：消息内 `PartIndex` + 可选协议 `MessageId`/`ItemId` | Session 内 `ProtocolIndex`/`MessageId` 唯一；消息内 `PartIndex` 唯一 | 追加 canonical 消息并可靠提交 | 协议可选字段（`AssistantTextItem.MessageId`、`Reasoning.ItemId`）允许为空；存储 `MessageId`/`ProtocolIndex` 不可空 | 不可修改（仅允许不完整尾部在严格边界处整体回退，不得就地改写已提交完整边界） | 压缩不删除或重排原始消息；重开/续聊/迁移保持 `ProtocolIndex` 与原文/opaque 哈希稳定 | 旧 JSONL 无独立 `MessageId`，迁移时按 `(SessionId, ProtocolIndex)` 确定性派生，不随机生成 | 角色非法、`TextItems` 拼接不等于 `Content`、opaque SHA-256 失配、历史中段不完整工具组、压缩区间拆分工具组时拒绝 | `PersistedMessage.ValidateTextItems`、`PersistedReasoning.ComputeOpaqueHash`、`SessionResume.Restore`、`SessionResumeProtocolBaselineTests` |
| **Tool invocation** | 联合键 `(SessionId, RunId, InvocationId)`；现行生成格式：助手调用 `call-{seq:D8}`，宿主 MCP 图片预读 `host-image-{guid:N}` | `(SessionId, RunId)` 内 `InvocationId` 唯一 | Assistant 工具轮声明（`AgentLoop.BeginRound` / `SessionLogRunRecorder.RecordAssistantAsync`）或宿主 MCP 预读准备（`AgentLoop.RegisterImageAsync`） | 新契约不可为空；旧 JSONL 遗留记录可能为 `null` | 身份与工具名/能力/副作用属性不可修改；仅执行生命周期与结算状态按状态机推进 | 永久稳定；压缩不销毁执行事实 | 见 §7.1（O2 规则）：仅在双侧均缺且同 Run 内 `CallId` 唯一时允许兼容关联，**保留 `InvocationId=null`**，不伪造随机 ID | 同 Run 重复 `InvocationId`、跨 Run 误用、同一 `InvocationId` 绑定不同 `CallId`/`ToolName`/`Capability`/`SideEffects` 时拒绝 | `ToolCallRecord.cs`、`SessionLogRunRecorder.cs`、`ProjectionBuilder.ReconcileRun`、`SessionResumeProtocolBaselineTests.LegacyMissingInvocationId_RestorationBehavior` |
| **Tool execution event** | `(SessionId, CommitPosition, EventIndex)` + 稳定 `EventId`（目标契约） | Session 内全局唯一 | 工具生命周期事实提交（准备、授权、意图、未启动、结果等） | 否 | 不可修改（严格追加） | 永久稳定 | 旧 JSONL 由 `record.id = "{sessionId}:{seq:D20}:{idx:D4}"` 映射到确定性来源位置 | 重复 `EventId`、引用不存在的 `InvocationId`、非法状态转换时拒绝 | `SessionStoreWriter.RecordId`、`SessionLogRunRecorder.cs`、本轮 `ToolExecutionStateMachineTests` |
| **展示历史项** | 稳定 `DisplayEntryId`（当前 JSONL 普通项为 `record.id`，含图用户输入为 `{sessionId}:image-input:{imageInputId:N}`；目标契约对工具项统一绑定同一 `DisplayEntryId`） | Session 内唯一 | 历史展示条目首次可靠提交（或未绑定含图输入的只读投影） | 否 | 身份不可修改；工具项的展示状态随同一 `InvocationId` 结算更新，不分裂为多条终态行 | 重开、分页、压缩、迁移后稳定 | 旧 `history.id` 缺失或与 `record.id` 不符直接拒绝 | `history.sessionId`/`id`/`sequence` 与外层批次不符、工具重复终态历史项、未绑定图片历史项时拒绝 | `SessionHistoryItem.cs`、`SessionHistoryItem.ImageInputDisplayId`、`ProjectionBuilder.ApplyHistory` |
| **提交批次** | `CommitId`（目标契约由调用方提供稳定幂等键）+ Session 内单调 `CommitPosition`（当前 JSONL 为 `Sequence` 与 `BatchId = "{sessionId}:{seq:D20}"`） | Session 内 `CommitId` 与 `CommitPosition` 均唯一 | 每次可靠提交边界 | 否 | 不可修改 | 永久稳定 | 旧 JSONL 以 `BatchId` 作为源 `CommitId`，`Sequence` 作为 `CommitPosition` | 序号断层/倒退/重复、相同 `CommitId` 但归属或载荷内容不同时拒绝 | `SessionLogBatch.cs`、`SessionLogScanner.ValidateBatch`、本轮 `CommitIdempotencyAndConflictTests` |
| **检查确认记录** | `AcknowledgementId`（目标契约）+ 绑定的 `AcknowledgedThroughCommitPosition` 与 `AcknowledgedUtc` | Session 内 `AcknowledgementId` 唯一；确认覆盖范围按 `AcknowledgedThroughCommitPosition` 锚定 | 用户显式调用 `AcknowledgeInspectionAsync` 并可靠提交 | 否（确认存在时位置必填） | 不可修改（只追加新确认记录，不改写旧确认） | 重开、续聊、压缩后保持有效，直至更高 `CommitPosition` 出现新的 `UnknownResult` | 旧 JSONL 无独立 ID 与位置字段，仅存 `session-state.inspectionAcknowledgedUtc`，迁移时以该 `session-state` 所在批次 `Sequence` 派生 `AcknowledgedThroughCommitPosition` | 确认位置 `<= 0` 或大于当前已提交最大 `CommitPosition`、或企图篡改历史 `UnknownResult` 为 `ConfirmedResult` 时拒绝 | `ChatSessionHost.AcknowledgeInspectionAsync`、`ProjectionBuilder.Apply` (`case "session-state"`)、本轮 `InspectionAcknowledgementTests` |
| **压缩检查点** | `CheckpointId`（目标契约）+ 连续序号 + 绑定的 `FoldStartMessageIndex` / `FoldEndMessageIndex` / `ModelSelectionRevision` | Session 内唯一 | 上下文压缩成功并可靠提交（`compaction-checkpoint`） | 否 | 不可修改（多次压缩只追加新检查点，旧检查点保留为历史演进记录） | 永久稳定；压缩不删除原始历史消息 | 旧 `compaction-checkpoint` 按所在批次 `Sequence` 派生确定性 `CheckpointId`；旧七字段 `checkpoint` 直接拒绝 | `schema != tinyharness.compaction/1`、引用未知 `ModelSelectionRevision`、折叠边界拆分工具组、保留原话角色或文本不匹配时拒绝 | `SessionLogCheckpoint`、`SessionLogScanner.ValidatePayload`、`ConversationContext.Restore`、`SessionResumeProtocolBaselineTests` |
| **附件及外部正文引用** | 图片输入 `InputId` (`Guid`) + 单图 `AttachmentId` (`Guid`) + 内容 `Sha256`；图片观察 `ObservationId` (`Guid`) + `Key` | `InputId` 在 Session 内唯一；`AttachmentId` 在 Input/Session 内唯一；`ObservationId` 在 Session 内唯一 | 用户提交图片输入（先落原件再提交 `user-input` + 源记录）；观察创建于预读/按需观察 | 否 | 原件内容与 `Sha256` 不可修改；观察记录仅允许从 `Unknown`/`Unread` 推进至终态（同 ID） | 跨重开/续聊/压缩稳定；迁移保留 `InputId`/`AttachmentId`/`Sha256` 与 `ObservationId` 归属 | 缺失 `user-input` 与 `turn`/`run-amendment` 紧邻绑定时拒绝 | 重复 `InputId`、`Sha256` 不符、观察引用未知 Run 或未进入 canonical 的图片、观察从非 `Unknown` 覆盖或改变 `Key`/`RunId`/`ToolCallId`/`McpInvocationId` 时拒绝 | `SessionImageInputFact.cs`、`SessionImageObservation.cs`、`SessionStoreWriter.SaveImagesAsync`、`ProjectionBuilder.Apply` |

### 1.3 当前 JSONL 与目标契约的身份差异

| 维度 | 当前 JSONL 行为 | 目标契约 | 差异与处理阶段 |
| --- | --- | --- | --- |
| 协议消息身份 | 仅靠数组下标，无持久化 `MessageId` | 稳定 `MessageId` + 连续 `ProtocolIndex` | R1-B 冻结字段，R2/R5 按 `(SessionId, ProtocolIndex)` 确定性映射 |
| 提交幂等键 | `BatchId` 由 writer 按 `Sequence` 生成，不支持调用方重入同一 `CommitId` | 调用方携带稳定 `CommitId`，支持幂等重读与冲突拒绝 | R1-B 定义持久化键，R2 在 SQLite 事务中落地 |
| 检查确认身份 | `session-state` 仅持久化 `InspectionAcknowledgedUtc`；`_acknowledgedThroughSequence` 仅在读取时内存派生 | 独立确认事实，显式持久化 `AcknowledgementId` 与 `AcknowledgedThroughCommitPosition` | R1-B/R2 落地显式字段，R5 迁移时由 `session-state` 批次序号派生 |
| 展示条目与工具调用关联 | `history` 条目在结算时写入，单条 `history` 对应工具终态；运行中流式状态在内存 | 同一 `InvocationId` 绑定唯一稳定 `DisplayEntryId`，准备/意图/结算均归并到同一展示项 | R1-B/R3/R4 统一展示项关联契约 |

---

## 2. 顺序与提交身份

### 2.1 八类顺序冻结与允许差异

> **核心禁令**：**不得**依靠墙钟时间戳（`WrittenUtc`/`StartedUtc`）、数据库未指定 `ORDER BY` 的默认返回顺序、文件系统枚举顺序或工具实际完成顺序来推导协议顺序或恢复阻断范围。

| 顺序维度 | 权威排序键 | 允许与其他顺序存在的差异 | 源码与契约依据 |
| --- | --- | --- | --- |
| 1. Session 内提交批次顺序 | 单调递增 `CommitPosition`（从 1 开始连续递增；旧 JSONL 对应 `Sequence`） | 与墙钟 `WrittenUtc` 可能存在时钟回拨或同毫秒并列，**必须以 `CommitPosition` 为准** | `SessionLogScanner.ValidateBatch` |
| 2. 批次内事件顺序 | `(CommitPosition, EventIndex)`（0-based 连续递增） | 同一事务内原子生效，但批内顺序决定强耦合记录的校验顺序（如 `user-input → turn`、`project-instructions → history`） | `SessionLogScanner.ValidatePayload` |
| 3. Turn 与 Run 顺序 | Session 内 `TurnOrder`（首次提交顺序）；Turn 内 `RunOrder`（首次提交顺序） | 允许一个 Turn 包含多个 Run（重试/重跑）；Run 之间不按 `FinishedUtc` 排序 | `ChatSession.Turns`、`SessionTurn.Runs` |
| 4. 协议消息顺序 | Session 内 `ProtocolIndex`（0-based 连续递增） | 仅在完整协议边界推进；**不等于** `CommitPosition`（控制记录、意图提交、审计与展示提交均消耗 `CommitPosition` 但不增加 `ProtocolIndex`） | `ConversationContext.Messages`、`ChatHistoryInvariants.LastCompleteBoundary` |
| 5. 工具声明及轮内顺序 | Run 内 `DeclarationOrdinal`（即 `InvocationId` 顺序）+ 轮内 `RoundIndex` | 代表模型在 assistant 消息中声明的原始顺序，协议配对以此为准 | `AgentLoop.BeginRound`、`SessionLogRunRecorder.RecordAssistantAsync` |
| 6. 工具实际完成顺序 | 各调用结算事实的 `(CommitPosition, EventIndex)` | 当前 `AgentLoop` 顺序派发；目标契约**允许**未来或并发只读工具的实际完成顺序不同于声明顺序，且**不得**据此重排协议声明顺序 | 本轮多工具契约测试 |
| 7. UI 历史显示顺序 | 稳定 `DisplayPosition`（首次可靠展示位置）与 `LastSettledCommitPosition` | 工具条目按首次出现位置固定显示行，结算更新其状态而不移动行位置；与协议顺序可能不同（例如纯展示的 `project-instructions` 历史、未进入协议的补充输入排队或宿主 MCP 预读） | `SessionHistoryItem`、计划 §2.2 / §5.1 |
| 8. 检查确认生效位置 | `AcknowledgedThroughCommitPosition` | 仅覆盖 `CommitPosition <= AcknowledgedThroughCommitPosition` 的未知事实；**绝不**用墙钟时间比较 | `ProjectionBuilder` (`_acknowledgedThroughSequence`)、本轮 `InspectionAcknowledgementTests` |

### 2.2 提交身份、幂等与冲突处理

1. **稳定 `CommitId`**：每次逻辑提交在进入存储层前由调用方分配唯一且稳定的 `CommitId`（非空字符串，Session 内唯一）。
2. **单调提交位置 `CommitPosition`**：存储层在排他写边界内为新提交分配 `LastCommittedPosition + 1`（首批次为 `1`）；批内每个事件按数组下标分配 `EventIndex = 0..K-1`。
3. **可靠提交边界**：一个批次内的全部事件与对应状态投影更新必须在**同一原子事务**内生效；未提交或中断的批次不得有任意部分事件泄露到恢复结果或投影中。
4. **提交内容等价判定**：当请求携带的 `CommitId` 在目标 Session 中已存在时，必须逐项比对：
   - 归属身份：`SessionId`、`ExpectedParentPosition`（若适用）；
   - 逻辑载荷：批次内事件的精确数量、顺序、事件类型及全部业务字段（忽略非语义性的重试调用时间，但保留原始已提交的 `CommitPosition` 与 `WrittenUtc`）。
5. **同一提交重复请求行为**：
   - **完全等价（Idempotent Replay）**：直接返回原已提交的 `CommitReceipt`（含原 `CommitPosition`），**不追加**新事件，**不递增** `CommitPosition`，**不重复**触发状态变更。
   - **归属不同或内容不同（Commit Conflict）**：**明确拒绝**并报告冲突错误（`CommitIdConflict`），保持已有状态完全不变，禁止静默忽略或覆盖。
6. **提交响应丢失后的重开核对**：
   - 当写入端在落盘/提交阶段发生 I/O 异常、超时或确认丢失时，当前写入器进入不确定/停写态（类似现有 JSONL `_poisoned`），禁止继续盲目追加。
   - 重开会话后，以稳定 `CommitId` 查询已提交事实：若 `CommitId` 已存在且内容匹配，则确认该事务已生效；若不存在，则确认该事务未生效（按可靠前缀恢复）。
7. **旧 JSONL `Sequence` 与新 `CommitPosition` 映射**：
   - `tinyharness.session-log/1` 的 `batch.Sequence`（1-based 连续整数）直接一一映射为源 `CommitPosition`；`batch.BatchId`（`"{sessionId}:{sequence:D20}"`）映射为源 `CommitId`；批内 `recordIndex` 映射为 `EventIndex`。

### 2.3 三类重试的严格区分

| 操作类型 | 定义 | 允许条件 | 严禁行为 |
| --- | --- | --- | --- |
| **重试读取 / 查询提交结果** | 在响应丢失或瞬态读锁后，按 `CommitId` 或 `CommitPosition` 重新查询存储状态 | 始终允许（只读、无副作用） | 不得凭缓存猜测结果 |
| **重试数据库提交** | 在明确确认写入尚未生效、且持同一 `CommitId` 时重试提交事务（如 SQLite `SQLITE_BUSY` 锁竞争） | 仅限于幂等提交且能保证冲突检测；事务 A/B 提交失败后仍须受上层毒化/停止策略约束 | 不得更换 `CommitId` 重试导致重复事实；不得在未知写入结果时跳过核对继续追加后续批次 |
| **重新执行外部工具** | 再次调用外部工具或产生工作区/网络副作用 | **禁止由存储层或恢复层自动触发**；只能由用户或模型在新回合重新发起并重新经过 Prepare / Authorize / 事务 A | **任何情况下不得因数据库重试、锁超时或恢复重开而自动重放副作用工具** |

---

## 3. 不可变事实与当前状态投影

### 3.1 最小必要增量事实集合

依据当前源码调用链，去除按次重写的累计 `ToolCalls[]` 数组，定义以下最小增量事实集。每类事实明确其独立性、事务归属与派生边界：

| 事实类别 | 独立事件 / 同事务附属事实 | 关键不可变字段 | 对应现有源码路径 |
| --- | --- | --- | --- |
| **1. Session 建立** | 独立事件（首批次 `CommitPosition=1`） | `SessionId`, `WorkspaceRoot`, `InitialModel`, `CreatedUtc`, 初始归属（若未迁移） | `SessionLogIdentity` |
| **2. Turn 建立** | 独立事件（含图时同批紧邻附属 `UserInputImageFact`） | `TurnId`, `UserInput`, `CreatedUtc`, `ImageInputId?` | `SessionLogTurn`、`SessionImageInputFact` |
| **3. Run 建立与结束** | 独立事件：`RunStarted` / `RunFinished`（**不含累计 `ToolCalls[]`**） | 开始：`TurnId`, `RunId`, `ModelSelectionRevision`, `StartedUtc`；结束：`Status`, `FinalMessageRef?`, `Error(脱敏)?`, `Steps`, `ToolExecutions`, `InputTokens?`, `OutputTokens?`, `Budget?`, `FinishedUtc` | `SessionRun`、`PersistedRun`（拆离 `ToolCalls[]`） |
| **4. 工具调用声明** | 独立事件（每调用一条，可同轮批量提交） | `TurnId`, `RunId`, `InvocationId`, `CallId`, `RoundIndex`, `ToolName`, `ArgumentsRef`, `DisplayEntryId` | `AgentLoop.BeginRound`、`SessionLogRunRecorder.RecordAssistantAsync` |
| **5. 工具准备与授权证据** | 独立过程事实事件：`ToolPrepared` / `ToolAuthorized`（审批拒绝时与 `ToolKnownNotStarted` 同批提交） | `InvocationId`, `Capability`, `SideEffects`, `Summary`, `TargetPaths`, `ExecutionPolicy`, `PermissionDecision`, `ApprovalOutcome`, `ExternalCallTarget?` | `SessionLogRunRecorder.RecordPreparedAsync` / `RecordPermissionAsync`、`PermissionGrantEventRecord` |
| **6. 可靠执行意图（事务 A）** | 独立事件 `ToolExecutionIntentCommitted`（同批附属：协议完整边界锚点；MCP 图片预读同批附属 `ImageObservationIntent`） | `TurnId`, `RunId`, `InvocationId`, `CallId`, `ToolName`, `Capability`, `SideEffects=true`, `CompleteProtocolBoundary`, `PendingInspectionReason` | `ChatSessionHost.CheckpointExecutionAsync`、`RunMcpImageObservation.RecordIntentAsync` |
| **7. 已知未启动** | 独立事件 `ToolKnownNotStarted`（同批附属：展示关联、审计摘要；MCP 预读附属观察终态） | `InvocationId`, `NotStartedReason`, `PreparationError?`, `Approval?`, `ProtocolToolMessage?` | `SessionLogRunRecorder.RecordNotStartedAsync`、`AgentLoop.SettleDeferredCallsAsync` |
| **8. 已确认结果（事务 B）** | 独立事件 `ToolConfirmedResult`（同批附属：逐文件补丁确认状态、展示关联、审计摘要） | `InvocationId`, `Succeeded` (`true`/`false`), `ExitCode?`, `TimedOut`, `OutputTruncated`, `ResultContentRef`, `StdoutRef?`, `StderrRef?`, `PatchChanges[]`（全部为 `confirmed`） | `SessionLogRunRecorder.RecordResultAsync`、`ApplyPatchTool` |
| **9. 未知或不完整结果（事务 B）** | 独立事件 `ToolUnknownResult`（同批附属：逐文件补丁状态、不完整原因、展示关联、检查阻断原因） | `InvocationId`, `Succeeded?`, `ExecutionIncomplete`, `OutputIncomplete`, `OutputWarning?`, `PatchChanges[]`（含 `unknown`）, `Reason` | `SessionLogRunRecorder.RecordResultAsync`、`AgentLoop` (`ToolExecutionCanceledException` / `ExecutionIncomplete`) |
| **10. 检查确认** | 独立事件 `InspectionAcknowledged` | `AcknowledgementId`, `AcknowledgedThroughCommitPosition`, `AcknowledgedUtc`, `CoveredInvocationKeys[]` | `ChatSessionHost.AcknowledgeInspectionAsync` |
| **11. 协议消息与完整边界推进** | 独立事件 `ProtocolMessageAppended` + 同批附属 `CompleteProtocolBoundaryAdvanced`（仅完整配对边界推进） | `ProtocolIndex`, `MessageId`, `Role`, `ContentRef`, `TextItems[]`, `ToolCalls[]`, `ToolCallId?`, `Reasoning[]`（含 `OpaqueHash`）, `ImageInputId?` | `SessionLogMessage`、`CompleteContextSnapshot()` |
| **12. 展示历史关联** | 同事务附属事实 `DisplayEntryLinked`（User/Process/Final/ProjectInstructions 为独立展示项；Tool 复用声明时的 `DisplayEntryId`） | `DisplayEntryId`, `Kind`, `TurnId`, `RunId?`, `InvocationId?`, `ContentRef`, `DisplayPosition` | `SessionHistoryItem` |
| **13. 压缩检查点与控制变化** | 独立事件：`CompactionCheckpointCreated` / `CompactionCheckpointInvalidated`；控制事实：`ModelSelectionChanged`、`PermissionSelectionChanged`、`PermissionMigrated`、`ProjectInstructionsApplied` / `ScopesTracked`、`RunAmendmentAccepted` / `Applied`、`WorkItemUpdated`、`SessionTitleUpdated`、`ImageObservationRecorded` | 各控制记录按现有强类型 schema 保留完整修订链与版本引用 | `SessionStoreWriter.ValidateControlRecord`、`ProjectionBuilder.Apply` |

### 3.2 不可变事实 vs 可更新投影与防洗白规则

| 分类 | 成员 | 可变性 | 丢失/损坏处理 |
| --- | --- | --- | --- |
| **不可丢失原始证据（Append-Only）** | 上述 13 类已提交事实、原始协议正文、opaque 载荷与哈希、工具参数/输出/补丁原文、执行意图、检查确认记录 | **严格只追加，永不就地改写或删除** | 任何篡改、缺失、断序或语义矛盾必须拒绝安全恢复 |
| **可更新当前状态投影（Derived Current State）** | `tool_call` 当前状态视图、当前 `UnacknowledgedUnknownCalls` 集合、当前 `CompleteProtocolBoundary`、当前 `SessionSummary`、侧栏列表索引 | 随有效事件在**同一事务内**同步更新，或由有效事件确定性重建 | 仅作为读加速与运行时视图，不具备高于原始事件的权威 |

**关键不变量**：
1. **禁止累计快照伪装成事件**：新增一次工具调用时，仅追加该调用的增量事实，**不得**重新持久化此前全部 `ToolCalls`；禁止把旧 `PersistedRun.ToolCalls[]` 直接改名为事件。
2. **投影与事件一致性**：任意合法前缀下，增量维护的当前状态投影必须与从零重放所有有效事件重建的结果**逐字段一致**。
3. **投影与事件矛盾处理**：若检测到持久化投影与原始事件流不一致，视为存储损坏/数据不一致，**拒绝不安全续聊**并报告诊断错误，不得静默用投影覆盖事件或静默忽略矛盾。
4. **防止损坏事实被重建洗白**：重建投影必须执行完整的状态机校验、身份校验、意图存在性校验与终态冲突校验；包含非法转换、缺失意图、损坏批次或未提交半批的事实流在重建阶段即被拒绝，绝不能通过“清空投影并重建”把错误数据洗成合法状态。

---

## 4. 工具执行状态机

### 4.1 正交语义维度（禁止压缩为单一枚举或布尔）

每个工具调用在任意时刻由以下五个独立维度共同刻画：

| 维度 | 类型 / 取值域 | 语义说明 |
| --- | --- | --- |
| 1. **执行生命周期（Lifecycle）** | `Declared` → `Prepared` → `Authorized` → `IntentCommitted` → `Settled`（或直接从 `Declared`/`Prepared`/`Authorized` 进入 `Settled`） | 记录调用在执行管线中实际经历过的最高过程阶段 |
| 2. **持久化结果状态（Outcome）** | `Pending` \| `KnownNotStarted` \| `ConfirmedResult` \| `UnknownResult` \| `Corrupted` | 恢复与安全判定的核心结果状态；`IntentCommitted` 阶段初始即为 `UnknownResult` |
| 3. **业务执行成功与否（BusinessSucceeded）** | `bool?`（`true` / `false` / `null`） | 工具业务层面是否成功。`KnownNotStarted` 必为 `null`；`ConfirmedResult` 可为 `true` 或 `false`（如文件不存在）；`UnknownResult` 可为 `null` 或 `false`（如部分补丁失败且状态未知） |
| 4. **是否需要人工检查（RequiresInspection）** | `bool`（按调用计算，并汇总到会话未确认集合） | 仅当 `SideEffects == true` 且 `Outcome == UnknownResult` 且该调用的未知事实 `CommitPosition > AcknowledgedThroughCommitPosition` 时为 `true`（以及无 `ToolCallId` 的未解决宿主 MCP 图片预读观察） |
| 5. **恢复与派发资格（Session Eligibility）** | `CanStrictResume` (`bool`)、`CanDispatchSideEffects` (`bool`)、`CanContinueRound` (`bool`) | 严格续聊允许在 `RequiresInspection == true` 时恢复会话但**阻断非只读派发**；一旦出现 `Corrupted`（数据不一致），直接拒绝安全恢复（`CanStrictResume = false`） |

> **能力契约约束**：
> - 副作用属性**严禁**仅根据 `ToolName` 猜测，必须依据规范化 `Capability`（源码：`ToolCapabilities.IsReadOnly`：`filesystem.list`、`filesystem.search`、`filesystem.read`、`session.work`、`permission.rules.read` 为只读；其余一切包括 `mcp.call`、未知字符串与 `null` 均按非只读/可能产生副作用处理）。
> - 只读工具不要求经过副作用执行意图（事务 A），可直接从 `Authorized`/`Prepared` 结算为 `ConfirmedResult` 或 `KnownNotStarted`（测试依据：`SessionJournalFaultTests.ReadOnlyTerminalHistoryBeforeFinalRun_RestoresWithoutExecutionIntent`）。
> - 特殊工具（如 `apply_patch`/`edit_file` 的逐文件状态、MCP 图片预读的独立 `image-observation` 意图与终态）须遵守各自的附加事实契约。

### 4.2 状态转换表

说明：`SE` = `SideEffects == true`；`RO` = `SideEffects == false`（已确认只读能力）；`TxA` = 事务 A；`TxB` = 事务 B；`AckPos` = 当前 `AcknowledgedThroughCommitPosition`。

| # | 当前事实与状态 | 输入事件 | 身份与能力前提 | 必须持久化的事实 | 事务边界 | 转换后状态 `(Lifecycle, Outcome, Succeeded)` | 允许派发 | 需要检查 | 允许严格续聊 | 允许后续工具 | 非法转换失败行为 |
| --- | --- | --- | --- | --- | --- | --- | :---: | :---: | :---: | :---: | --- |
| T1 | 无记录 | `ToolDeclared` | `(Session, Run, InvocationId)` 唯一；`CallId`/`ToolName` 非空 | 声明事实 + `DisplayEntryId` | 轮次声明批 | `(Declared, Pending, null)` | 否 | 否 | 是（尾部未配对需回退） | 否（需先准备） | 重复 `InvocationId` → 拒绝（`DuplicateInvocation`） |
| T2 | `(Declared, Pending)` | `ToolPrepared` | 同 `InvocationId`/`CallId`/`ToolName`；`Capability` 非空，按 `ToolCapabilities.IsReadOnly` 确定 `SideEffects` | 准备事实（能力、摘要、目标路径、策略） | 准备批（事务外） | `(Prepared, Pending, null)` | 否（仍需授权） | 否 | 是（不推断已执行、不自动派发） | 否 | `InvocationId` 不存在或已终态或改名 → 拒绝 |
| T3 | `(Declared, Pending)` | `ToolPreparationFailed` | 同 `InvocationId`；`PreparationError` 非空 | `ToolKnownNotStarted`（含 `PreparationError`）+ 展示项 | 结算批 | `(Settled, KnownNotStarted, null)` | 否 | 否 | 是 | 视整轮规则（现行准备失败整轮不执行） | 已进意图或已终态 → 拒绝 |
| T4 | `(Prepared, Pending)` | `ToolAuthorized(Allow)` | 同 `InvocationId`/`Capability` | 授权审计事实（不保存可执行 grant） | 授权批（事务外） | `(Authorized, Pending, null)` | RO 可派发；SE 需先 TxA | 否 | 是（恢复不复活授权、不自动派发） | 是（等待派发） | 未准备或已终态或能力冲突 → 拒绝 |
| T5 | `(Prepared, Pending)` | `ToolAuthorized(Deny)` | 同 `InvocationId`；拒绝原因非空 | 授权拒绝审计 + `ToolKnownNotStarted` + 展示项 | 结算批 | `(Settled, KnownNotStarted, null)` | 否 | 否 | 是 | 是（同轮其余获批工具可继续） | 已进意图或已终态 → 拒绝 |
| T6 | `(Authorized, Pending)` 或 `(Prepared, Pending)` | `ToolExecutionIntentCommitted` | `SE == true`（或特殊能力）；同 `InvocationId`/`CallId`/`ToolName`/`Capability` | `ToolExecutionIntentCommitted` + 初始 `UnknownResult` + `PendingInspectionReason` + 完整协议边界（+ MCP 观察意图） | **事务 A（原子）** | `(IntentCommitted, UnknownResult, null)` | **是（TxA 确认后）** | **是** | 是（但阻断非只读） | 当前调用派发中 | TxA 失败 → **禁止派发**；身份/能力不符或已终态 → 拒绝 |
| T7 | `(Declared\|Prepared\|Authorized, Pending)` | `ToolKnownNotStarted`（取消/预算/规则变更/补充输入） | 明确 `NotStartedReason` 非空；未经过派发 | `ToolKnownNotStarted` + 原因 + 展示项 | 结算批 | `(Settled, KnownNotStarted, null)` | 否 | 否 | 是 | 按中止原因决定 | `NotStartedReason` 为空或已有执行结果 → 拒绝 |
| T8 | `(IntentCommitted, UnknownResult)` | `ToolKnownNotStarted`（**D2：意图后、派发前取消/守卫拦截**） | 具备确定未派发证据（如 `ConfirmedNotDispatched` / `ToolStarted` 前取消）且 `NotStartedReason` 非空 | `ToolKnownNotStarted` + 原因 + 清除本调用检查阻断 + 展示项（+ MCP 观察 `NotDispatched`） | **事务 B（原子）** | `(Settled, KnownNotStarted, null)` | 否 | 否（仅针对本调用） | 是 | 取消时后续工具亦须结算为 `KnownNotStarted` | 缺少明确未启动原因或已有执行结果 → 拒绝 |
| T9 | `(IntentCommitted, UnknownResult)` [SE] 或 `(Authorized\|Prepared, Pending)` [RO] | `ToolConfirmedResult(Succeeded=true)` | `SE` 必须已过 TxA；`RO` 无需 TxA；`ExecutionIncomplete=false` 且无 `unknown` 补丁 | `ToolConfirmedResult` + 正文/补丁 + 展示项 + 审计（+ MCP 观察终态） | **事务 B（原子）** | `(Settled, ConfirmedResult, true)` | 否 | 否 | 是 | 是 | `SE` 缺少 TxA → **拒绝（`MissingExecutionIntent`）**；能力未知/null 且无 TxA → 拒绝 |
| T10 | `(IntentCommitted, UnknownResult)` [SE] 或 `(Authorized\|Prepared, Pending)` [RO] | `ToolConfirmedResult(Succeeded=false)` | 同 T9；失败但结果明确（无不完整执行/未知补丁） | `ToolConfirmedResult(Succeeded=false)` + 明确错误/退出码 + 展示项 + 审计 | **事务 B（原子）** | `(Settled, ConfirmedResult, false)` | 否 | 否 | 是 | 是 | `SE` 缺少 TxA → 拒绝；含未知补丁却标 Confirmed → 拒绝 |
| T11 | `(IntentCommitted, UnknownResult)` | `ToolUnknownResult`（执行不完整 / 取消中断 / 部分补丁未知 / 临时清理失败） | 已过 TxA；保留不完整原因或未知补丁列表 | `ToolUnknownResult` + 部分输出/补丁状态 + 保持检查阻断 + 展示项 + 审计 | **事务 B（原子）** | `(Settled, UnknownResult, false\|null)` | 否 | **是** | 是（但阻断非只读） | **否（立即停止同轮后续派发，剩余调用结为 `KnownNotStarted`）** | 试图降级为 `ConfirmedResult` 或 `KnownNotStarted` → 拒绝 |
| T12 | `(Settled, X, S)` | 重复提交**完全一致**的同一 `CommitId` | 相同 `CommitId`、相同归属与相同载荷 | 无（幂等返回原收据） | 幂等核对 | 不变 `(Settled, X, S)` | 否 | 不变 | 不变 | 不变 | 不同 `CommitId` 重复写终态 → **拒绝（`DuplicateTerminalEvent`）** |
| T13 | `(Settled, X, S)` | 任何不同终态 / 降级 / 改名 / 改能力 / 旧累计快照回退 | — | 无（事务拒绝） | 拒绝 | `Corrupted` / 抛出冲突异常，**不改变既有投影** | 否 | 拒绝恢复 | **否** | **否** | 严格拒绝，禁止 last-write-wins |
| T14 | 任意含 `UnknownResult`（且 `CommitPos <= AckPos`） | `InspectionAcknowledged(AckPos)` | `1 <= AckPos <= CurrentCommitPosition` | `InspectionAcknowledged` 记录 | 独立控制事务 | 历史调用仍保持 `UnknownResult`（不改写为 `ConfirmedResult`）；仅解除 `<= AckPos` 的阻断 | 新回合非只读恢复允许 | 否（若无 `> AckPos` 的未知项） | 是 | 是 | `AckPos <= 0` 或 `AckPos > CurrentCommitPosition` → 拒绝 |
| T15 | 已确认（`AckPos`）后 | 新调用提交 `ToolExecutionIntentCommitted` 或 `ToolUnknownResult`（`CommitPos > AckPos`） | 新 `InvocationId` | 新意图/未知事实 | 事务 A / B | 新调用 `RequiresInspection = true`，会话重新进入检查阻断 | 新回合非只读再次阻断 | **是（再次阻断）** | 是（但阻断非只读） | 按 T6/T11 规则 | 不得沿用旧 `AckPos` 放行新未知调用 |

### 4.3 必须保留的语义细则

1. **准备与审批（A1 / B，已确认决策）**：
   - 仅有准备记录（`tool.prepared`）或仅有审批记录（`tool.permission`）：**不证明已经执行**，**不证明一定没有执行**，**不等同于可靠执行意图**，恢复时**不得**自动派发或复活授权，也**不得**自动推断为 `KnownNotStarted`。
   - **已冻结口径**：悬空准备与审批记录保留为审计与过程事实，**默认不额外增加 UI 提示**；且旧 Run 中残留的悬空 `Prepared`/`Authorized` 记录不得永久阻塞后续独立合法 Run 推进完整协议边界。
   - **结构化授权语义**：审批结论使用结构化枚举（`NotRequired` / `PolicyAutoAllowed` / `ExplicitlyAllowed` / `ExplicitlyDenied`），不要求所有工具均经人工审批，且严禁仅凭任意非空审批字符串（如 `"Allow once"`）作为 `KnownNotStarted` 依据或放行已拒绝调用的事务 A。
2. **`UnknownResult` 不可无证据降级**：
   - 只要可靠副作用意图（事务 A）已提交而缺少可信结算，恢复状态必须保持 `UnknownResult` 与检查阻断，不得因 Run 结束、取消、重开或后续快照覆盖而自动降级，不得自动重放。
3. **`KnownNotStarted` 必须有确定依据**：
   - 仅当存在明确未启动证据（准备失败、审批拒绝、规则变化延期、预算超限拦截、取消于派发前/D2、工具返回 `ConfirmedNotDispatched`）且携带非空 `NotStartedReason`/`PreparationError`/`Approval` 时成立。
   - 不得仅因“没有结果”、“出现异常”、“缺少完成事件”或“用户取消”就推断为 `KnownNotStarted`。
4. **`ConfirmedResult` 与 `Succeeded` 独立**：
   - `Succeeded = false`（例如 `read_file` 目标不存在、命令明确退出码非 0 且完整结束）属于 `ConfirmedResult`，不触发检查阻断（测试依据：`SessionResumeProtocolBaselineTests.ApplyHistory_ConfirmedResultFailure_RestoresWithoutBlockingInspection`）。
   - 存在返回内容（`result.Content` 非空）不代表结果明确：只要 `ExecutionIncomplete == true` 或 `PatchChanges` 含任意 `PatchChange.UnknownState`（如临时文件清理失败或替换失败 `0x80070498`），结果必须保持 `UnknownResult` 并触发检查阻断（测试依据：`SessionJournalFaultTests.CancelDuringTempCleanupFailure_RemainsUnknownAndBlocksInspection`、`ReturnExecutionIncomplete1176InThreeToolRound_PreservesFirstToolPairsThirdAndBlocksInspection`）。
5. **终态冲突处理（禁止 Last-Write-Wins）**：
   - 同一 `CommitId` 重复提交完全一致终态 → 幂等返回；
   - 不同 `CommitId` 对同一 `InvocationId` 重复提交终态（即使值相同）→ 拒绝；
   - 同一 `InvocationId` 出现不同终态（如 `ConfirmedResult` → `UnknownResult` 或 `KnownNotStarted` ↔ `ConfirmedResult`）→ 拒绝；
   - 已确认终态后出现旧累计快照试图回退或遗漏已完成调用 → 拒绝；
   - `InvocationId` 与 `CallId` 映射冲突 → 拒绝；
   - 工具名、能力或副作用属性冲突 → 拒绝；
   - 副作用调用或未知能力调用缺失必需意图 → 拒绝；
   - 仅有 `history` 终态但缺少对应 `Turn`/`Run`（或对副作用缺少意图事实）→ 拒绝。

### 4.4 检查确认及再次阻断（8 类必覆场景）

| 场景 | 目标契约行为 | 当前 JSONL 对比 |
| --- | --- | --- |
| 1. 单个未知调用 | 确认记录绑定 `AckPos >= unknown.CommitPos`；解除阻断，调用历史仍为 `UnknownResult` | 一致（但 JSONL 仅存 `InspectionAcknowledgedUtc`） |
| 2. 多个未知调用 | 单次确认覆盖所有 `CommitPos <= AckPos` 的未知调用；全部历史均保持 `UnknownResult` | 一致 |
| 3. 确认后重新打开 | 重开后按 `AckPos` 计算未确认集合为空，不重复阻断 | 一致（`AcknowledgementSurvivesRestartAndNewUnknownResultInvalidatesIt`） |
| 4. 确认后出现新的未知调用 | 新调用 `CommitPos > AckPos`，未确认集合非空，立即**再次阻断** | 一致 |
| 5. 多轮确认 | 每次确认追加新记录且 `AckPos_2 > AckPos_1`，仅覆盖至最新 `AckPos_2` | JSONL 用新 `session-state` 覆盖时间戳，无显式位置链 |
| 6. 旧确认记录重复读取 | 幂等回放或遇到 `AckPos_old <= CurrentAckPos` 不扩展覆盖范围、不回退 `CurrentAckPos` | JSONL 顺序扫描遇到旧时间戳可能误清当前集合（若乱序）；新契约按单调 `CommitPosition` 禁止乱序 |
| 7. 确认与新未知事件的顺序冲突 | 确认仅覆盖 `< AckPos`（含同批明确声明覆盖的更早事件）；任何在确认之后提交（`CommitPos > AckPos`）的未知事件不受该确认豁免；若确认记录企图声明覆盖尚未发生的事件则拒绝 | 新契约通过显式 `AcknowledgedThroughCommitPosition` 彻底消除墙钟精度/乱序冲突（特别是现有 `SessionResume` 对 MCP 预读使用 `run.StartedUtc > acknowledged` 的时间戳比较风险） |
| 8. 非法或越界的确认位置 | `AckPos <= 0`、`AckPos > LatestCommitPosition` 或 `AckPos < PreviousAckPos` 一律拒绝 | JSONL 无显式位置字段，无法校验越界位置 |

---

## 5. 事务 A / B 与故障恢复边界

### 5.1 事务 A：派发前可靠提交

- **适用对象**：所有非只读工具调用（`!ToolCapabilities.IsReadOnly(capability)`，含 `mcp.call` 及未知能力）；以及宿主 MCP 图片预读（`AgentLoop.RegisterImageAsync`）。只读工具不要求事务 A。
- **必须原子保存的事实**：
  1. 调用稳定身份 `(SessionId, TurnId, RunId, InvocationId)` 与协议 `CallId`；
  2. 工具名、规范化 `Capability` 与 `SideEffects = true`；
  3. 可靠执行意图标记（`ExecutionIntent`）；
  4. 初始结果状态 `UnknownResult`；
  5. 检查阻断原因（`PendingInspectionReason`）及先前确认的有效范围不被新意图延伸；
  6. 最后完整协议边界（对应当前 `ChatSessionHost.CompleteContextSnapshot()`）；
  7. 特殊工具附加事实：对于 MCP 图片预读与按需 MCP 图片调用，目标契约要求其 `image-observation`（`Status = Unknown`）与工具意图在**同一事务 A** 中原子提交。
- **`CompleteContextSnapshot()` 现有语义核实**（`TinyHarness.Core/Services/Session/ChatSessionHost.Control.cs`）：
  - 调用 `ChatHistoryInvariants.LastCompleteBoundary(_context.Messages)` 截断到最后一个完整工具配对边界，确保当前尚未完成配对的 assistant `tool_calls` 及其部分 `tool` 消息**不会**提前进入已提交的可续聊 canonical 上下文；
  - 仅保留该完整边界之前的 `ProjectInstructionRecords` 与当前有效 `CompactionState`；
  - 不为活动 Run 补造终态（`Status = null`、`FinishedUtc = null`）。
- **门禁硬约束**：事务 A 未获得存储层可靠确认时，**严格禁止派发工具**（外部执行次数必须为 `0`）。
- **当前 JSONL 与目标契约差异（MCP 图片预读，已确认决策）**：
  - 当前 JSONL（`AgentLoop.McpImages.cs`）：先调用 `_executionCheckpoint(...)` 提交一次 JSONL 批次（`run` + `session-state(executionIntent=true)`），再单独调用 `images.RecordIntentAsync(...)` 追加第二个批次（`image-observation(Unknown)`）。若两批之间崩溃，已由第一批的 `UnknownResult` 兜底阻断，但 `image-observation` 仍停留在 `Unread`。
  - **已冻结阶段分工**：**R1 冻结原子性契约**（MCP 图片调用的事务 A 必须原子包含 `image-observation` 未知意图），**R2 在隔离 SQLite 中验证**，**R3 接入生产路径**；R1/R2 期间保持旧 JSONL 生产写入路径零改动。
- **协议完整边界与单活动 Run 统一约束**：
  - **具体完整切点验证**：状态机维护已验证完整协议切点集合 `VerifiedCompleteProtocolBoundaries`（按消息数量计量，初始含 `0`；仅在 `System`、`User`、无工具调用的 `Assistant` 或开放工具组全部 `Tool` 配齐时登记新切点，工具组内部位置永不登记）。普通协议推进（`ProtocolBoundaryAdvancedEvent`）与事务 A（`ToolExecutionIntentCommittedEvent`）**共用同一切点验证规则**：禁止负数、禁止回退、禁止超过 `DerivedCompleteProtocolBoundary`、且**目标边界必须属于已验证完整切点集合**；已完成或后续新增的轮次不会使更早工具组内部的非法切点变成合法边界。
  - **单活动 Run 与显式恢复边界**：与生产 `ChatSessionHost._activeRuns` 一致，同一 Session 同一时刻最多允许一个活动 Run（`ActiveRunId`），禁止并发启动第二个活动 Run。
  - **禁止仅凭 `RunId` 切换清除未完成协议组**：`ProtocolMessageAppendedEvent` 仅允许当前活动 Run 追加，禁止跨 Run 提交 `Tool` 配对消息，也不得仅因 `RunId` 变化自动回退未完成协议尾部。
  - **显式恢复（`SessionRecoveredEvent`）**：仅当存在显式恢复边界事实（崩溃重开脱离悬空活动 Run，或前序 Run 已终止但遗留未配对协议尾部）且恢复目标精确等于最近已验证完整边界 `DerivedCompleteProtocolBoundary` 时，才允许脱离悬空 Run（不补造 Run 终态）并回退未配对协议尾部。恢复严格保留旧 Run 全部原始事实、工具身份、`UnknownResult` 与检查阻断，不将悬空 `Prepared`/`Authorized` 升级为已执行或 `KnownNotStarted`，也不允许通过启动新 Run、切换 `RunId` 或追加消息解除检查阻断。
  - 已结束或已脱离的 Run 禁止再追加新的工具声明、准备、授权、意图、结算、协议消息或边界推进，仅保留 Session 级检查确认、只读查询与相同 `CommitId` 的幂等重试；旧 Run 悬空 `Prepared`/`Authorized` 过程事实保留为审计事实且在合法恢复后不阻塞后续独立 Run。
  - **提交幂等与派发许可分离**：事务 A 命中已有 `CommitId`（`WasIdempotentReplay == true`）或调用已处于 `IntentCommitted`/`Settled` 时，绝不重新派发外部工具；派发前必须核对已持久化的 `(SessionId, TurnId, RunId, InvocationId, CallId, ToolName, Capability, SideEffects)`、授权状态、Run 活动态与既有未确认 `UnknownResult` 阻断。

### 5.2 事务外执行

以下操作**必须**在数据库事务之外执行，**严禁**持有数据库写事务或长读事务：
- 等待用户审批或暂停恢复；
- 模型请求与网络 I/O；
- 外部工具实际执行（文件写入、补丁、Shell 进程、MCP HTTP/stdio 调用）；
- 权限版本复核（`PermissionCompositionGuard`）；
- 项目指令重新检查（`CheckToolRoundAsync` / `RecheckBeforeDispatchAsync` / `EnsureFinalDispatchAsync`）；
- 派发前取消检查。

> **外部副作用声明**：数据库事务**无法**回滚外部工具已经产生的文件系统、进程或远程服务副作用；系统**不承诺**对外部系统恰好执行一次（Exactly-Once）。系统承诺的是：**先有意图门禁、执行后有可靠结算、未知时保守阻断且绝不自动重放**。

### 5.3 事务 B：结果结算

- **必须原子保存的事实**：
  1. 调用身份 `(SessionId, TurnId, RunId, InvocationId)`；
  2. 终态类型（`ConfirmedResult` / `KnownNotStarted` / `UnknownResult`）、业务成功与否 `Succeeded` 或未启动原因 `NotStartedReason`；
  3. 执行完整性标记（`ExecutionIncomplete` / `OutputIncomplete` / `OutputWarning`）及逐文件补丁状态（`PatchChanges[]`）；
  4. 当前状态投影同步更新；
  5. 展示项关联（复用同一 `DisplayEntryId`）；
  6. 脱敏审计摘要；
  7. 检查阻断状态变化（`ConfirmedResult` / `KnownNotStarted` 移除该调用的未确认阻断；`UnknownResult` 保持阻断）；
  8. 满足条件时的完整协议边界推进（仅当整轮全部调用均已配对且有效时推进，单工具未结束整轮时不推进完整边界）；
  9. 特殊工具附加事实：MCP 图片调用的 `image-observation` 终态（目标契约与事务 B 同事务提交）。
- **取消独立性**：工具执行已返回结果后，事务 B 的可靠提交**不得**使用原运行的 `CancellationToken`（源码已遵循：`AgentLoop.cs` 中 `_recorder.RecordResultAsync(..., CancellationToken.None)`、`RecordNotStartedAsync(..., CancellationToken.None)`），防止已发生的文件修改因用户刚刚取消而丢失确认事实。
- **事务 B 失败时的强制行为**：
  1. 立即停止同轮后续一切不安全派发（剩余调用标记为 `KnownNotStarted`）；
  2. 不得向 UI 宣告该结果已可靠保存（必须报告 `PersistenceWarning`）；
  3. 不得因提交失败而重放已执行工具；
  4. 重开后严格按磁盘上已可靠提交的事实恢复（若事务 B 未生效，事务 A 的 `UnknownResult` 保留并阻断检查）。

### 5.4 多工具轮次与 Run 收尾（10 类场景）

| 场景 | 目标契约语义 | 协议边界推进 |
| --- | --- | --- |
| 1. 同轮多个只读工具 | 均无需事务 A；各自独立记录终态；全部配对后推进协议边界 | 整轮配对完成后推进 |
| 2. 同轮多个副作用工具 | 逐个（或按派发前门禁）提交事务 A，再执行与事务 B；任一失败/未知即停止后续派发 | 仅当全部调用（含剩余 `KnownNotStarted`）均已配对后推进 |
| 3. 混合工具（只读 + 副作用） | 按各自 `Capability` 决定是否需要事务 A；不因同轮存在副作用而强制只读走事务 A，也不因存在只读而豁免副作用 | 整轮配对完成后推进 |
| 4. 实际完成顺序 ≠ 声明顺序 | 事件按实际完成顺序落盘；协议 `tool` 消息与 UI/恢复核对按声明身份关联，不因完成乱序破坏协议配对 | 全部调用结算完毕后按声明/协议契约推进 |
| 5. 部分完成 + 一个未知 + 剩余未启动 | 已完成保持 `ConfirmedResult`，未知保持 `UnknownResult` 并阻断检查，剩余逐个结算为 `KnownNotStarted` 并补齐协议消息（参考 `CancelSecondToolWithTempCleanupFailureInThreeToolRound`） | 补齐全部配对后推进，避免整组回退丢失已确认结果 |
| 6. 整轮取消（派发前/派发中） | 派发前取消全部为 `KnownNotStarted`；派发中取消保留当前调用真实状态（`ConfirmedResult` 或 `UnknownResult`），后续未派发调用结为 `KnownNotStarted` | 补齐配对后推进；若崩溃未及补齐则尾部回退至上一完整边界 |
| 7. 最后一个工具结算后、协议提交前中断 | 每个调用已有可靠终态；协议边界尚未推进；重开后不重放已完成工具，尾部未配对协议回退（或由完整工具终态确认无未知副作用） | 停留在上一已提交完整协议边界 |
| 8. 轮次完整提交后、Run 收尾前中断 | 协议边界已推进至完整配对处；Run 保持未结束（`Status = null`），恢复端**不补造** Run 终态 | 停留在已提交完整协议边界 |
| 9. Run 收尾重复提交 | 同 `CommitId` 且等价内容 → 幂等；不同 `CommitId` 重复结束已终态 Run → 拒绝 | 不变 |
| 10. Run 收尾与既有终态矛盾 | Run 汇总不得覆盖、降级、改名或遗漏此前任何工具终态证据；出现矛盾直接拒绝恢复 | 拒绝 |

### 5.5 故障切点矩阵（扩充 R0 §8 A～O）

> **故障层次区分**：
> - **模拟中断（In-Process Fault / Cancellation）**：进程存活，可受控执行 `finally` 结算与异常注入（如 `InjectWriteFault`、`CancellationToken`）。
> - **真实进程终止（Process Kill / SIGKILL）**：进程立即消失，无 `finally` 执行，依赖已完成的事务提交边界与 OS 页缓存。
> - **真实断电（Power Loss / Device Fault）**：除进程终止外，还涉及存储设备写缓冲与文件系统元数据落盘；普通 flush/WAL 提交语义需在 R6 独立验证，本文不把模拟中断等同于真实断电证明。

| 切点 | 故障类型 | 可靠事实集合 | 模拟外部执行次数 | 恢复状态 | 未确认调用集合 | 可续聊协议边界 | 允许继续执行（当前 Run） | 允许 DB 提交重试 | 允许重新派发工具 | 要求人工检查 |
| --- | --- | --- | :---: | --- | --- | --- | :---: | :---: | :---: | :---: |
| F1. 准备后中断 | 模拟取消 / 进程终止 | `Declared` + `Prepared`（若已写） | 0 | 模拟取消结算为 `KnownNotStarted`；进程终止保留 `Pending`（不推断已执行） | 空 | 上一完整边界（或补齐未启动后当前边界） | 否 | 否（无需） | 否（新回合可重新决策） | 否（若协议尾部无缺失记录） |
| F2. 审批通过后、事务 A 前中断 | 模拟取消 / 进程终止 | `Prepared` + `Authorized(Allow)` | 0 | 授权不复活；模拟取消结为 `KnownNotStarted`；进程终止保留 `Pending` | 空 | 上一完整边界 | 否 | 否 | 否（不自动派发） | 否 |
| F3. 事务 A 开始前（守卫/指令/预算拦截） | 模拟拦截 | `KnownNotStarted`（含拦截原因） | 0 | `KnownNotStarted` | 空 | 补齐未启动后推进 | 否（按拦截策略结束或重申） | 否 | 否 | 否 |
| F4. 事务 A 提交失败（未落盘） | I/O 失败 / 空间满 | 无意图事实 | **0** | `KnownNotStarted`（模拟路径）或上一可靠前缀 | 空 | 上一完整边界 | **否（立即停止）** | 仅限未毒化前的明确幂等锁冲突；写入失败后停止 | **否** | 否 |
| F5. 事务 A 已持久化但响应丢失 | 确认丢失 / 进程终止 | **已含意图 + `UnknownResult`** | **0**（本进程未收到确认，严禁派发） | `UnknownResult`（保守阻断） | `{inv}` | 上一完整边界 | **否（writer 毒化停止）** | **先重开按 `CommitId` 核对，不得换 ID 重写** | **否** | **是**（重开保守阻断，除非后续人工确认） |
| F6. 事务 A 成功后、派发前取消（D2） | 模拟取消 | 事务 A 意图 → 事务 B `KnownNotStarted` | **0** | `KnownNotStarted` | 空 | 补齐未启动后推进 | 否（Run 取消） | 否 | 否 | 否 |
| F7. 工具执行期间中断 | 模拟取消 / 进程终止 | 仅事务 A 意图（或模拟取消写 `UnknownResult`） | **1** | `UnknownResult` | `{inv}` | 上一完整边界（或模拟取消补齐后边界） | 否 | 否 | **绝对禁止** | **是** |
| F8. 外部工具已返回、事务 B 尚未提交 | 进程终止 / 断电 | 仅事务 A 意图（`UnknownResult`） | **1** | `UnknownResult` | `{inv}` | 上一完整边界 | 否 | 否 | **绝对禁止** | **是** |
| F9. 事务 B 提交失败（未落盘） | I/O 失败 | 仅事务 A 意图（`UnknownResult`） | **1** | `UnknownResult`（重开后） | `{inv}` | 上一完整边界（内存可临时配对但磁盘未推进） | **否（立即停止后续工具）** | 仅限可证明未提交的瞬态锁冲突；失败后停止 | **绝对禁止** | **是** |
| F10. 事务 B 已持久化但响应丢失 | 确认丢失 / 进程终止 | **已含事务 B 终态** | **1** | 重开按 `CommitId` 核对：恢复为事务 B 实际终态（`ConfirmedResult` 或 `UnknownResult`） | 若终态为 `ConfirmedResult` 则为空；否则 `{inv}` | 按磁盘已提交前缀 | **否（writer 毒化停止）** | **重开只读核对 `CommitId`** | **绝对禁止** | 视事务 B 实际终态而定 |
| F11. 协议完整边界提交前 / 后中断 | 进程终止 | 前：仅有各调用终态；后：含完整协议消息与边界 | 1（已完成） | 前：尾部未配对协议回退，已确认工具不重放；后：完整边界直接可续聊 | 视各调用终态 | 前：上一完整边界；后：新完整边界 | 否 | 否 | **绝对禁止** | 仅当存在未确认 `UnknownResult` |
| F12. Run 收尾前 / 后中断 | 进程终止 | 前：Run `Status=null`；后：Run 含终态 | 1（已完成） | 前：Run 保持未结束（不补造终态）；后：完整终态 | 视各调用终态 | 已提交完整边界 | 否 | 否 | **绝对禁止** | 仅当存在未确认 `UnknownResult` |
| F13. 检查确认提交前 / 后中断 | 进程终止 / I/O 失败 | 前：无确认记录；后：含 `InspectionAcknowledged(AckPos)` | 0 | 前：仍阻断；后：解除 `<= AckPos` 阻断，不改写历史 `UnknownResult` | 前：非空；后：空（若无更新未知项） | 不变 | 否 | 前失败保持阻断，用户可重试确认 | 否 | 前：**是**；后：否 |

---

## 6. 旧 JSONL 记录转换规则（`tinyharness.session-log/1`）

### 6.1 全部 22 种旧记录逐项映射表

本表核对自 `SessionLogScanner.ValidatePayload` 与 `SessionStoreReader.ProjectionBuilder.Apply`：

| # | 旧 `kind` | 旧关键字段与关联身份 | 目标事实 | 可直接迁移字段 | 可可靠派生字段 | 必须保留的原始证据 | 缺失字段处理 | 矛盾记录处理 | 明确拒绝条件 | 对应契约测试 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `identity` | `id`, `workspaceRoot`, `model`, `createdUtc` | `SessionCreated` | 全部 4 字段 | 源 `CommitPosition=1` | 初始模型身份与工作区根 | 任一必填缺失即拒绝 | 重复或 `seq != 1` 拒绝 | `id != sessionId`、`model == null`、`seq != 1` | `LegacyJsonlConversionTests` |
| 2 | `model-selection` | `revision`, `previousRevision`, `model`, `continuationEpoch`, `messageBoundary`, `reasoningStartMessageIndex` | `ModelSelectionChanged` | 全字段 | `/1` 旧记录由前驱链推导 `previousRevision` | 协议边界与模型版本链 | `revision`/`model` 缺失拒绝 | 修订不连续、前驱不匹配、边界位于不完整工具组 | 非法边界或修订断层 | `SessionResumeProtocolBaselineTests` |
| 3 | `permission-selection` | `schema` (`/1` 或 `/2`), `revision`, `mode`/`approvalMode` | `PermissionSelectionChanged` | 全字段（区分 `/1` 与 `/2`） | 共享修订链尾 | 原始 schema 与修订号 | 未知 `schema` 拒绝 | 修订不连续（`!= latest + 1`） | 未知 schema 或断序 | `PermissionSelectionPersistenceTests` |
| 4 | `permission-migration` | `revision` | `PermissionMigrated` | 全字段 | — | 迁移完成证据 | 缺失 `revision` 拒绝 | 超过 1 条或 `revision` 不等于链尾/链尾+1 | 重复迁移或修订失配 | `PermissionSelectionPersistenceTests` |
| 5 | `permission-grant-event` | 脱敏 `targets`, `reason`, 授权事件类型 | `PermissionGrantAudited` | 全字段 | — | 追加型审计证据（不重建授权） | 校验失败拒绝 | — | payload 非法 | `GrantEventAuditTests` |
| 6 | `user-input` | `turnId`, `amendmentId?`, `modelEpoch`, `input` (`id`, `attachments[]`) | `UserImageInputRecorded` | 全字段 + 附件引用与 `Sha256` | — | 原图引用与校验和 | 缺图或字段非法拒绝 | 重复 `input.id`、未紧邻位于 `turn`/`run-amendment` 之前、`modelEpoch` 不符 | 非紧邻绑定、文本不匹配、重复 `input.id` | `SessionLogScanner`、`Multimodal*Tests` |
| 7 | `image-observation` | `id`, `runId`, `toolCallId?`, `mcpInvocationId?`, `key`, `images[]`, `status`, `output` | `ImageObservationRecorded` | 全字段 | — | 来源图片引用、状态与有界输出 | 必填缺失拒绝 | 引用未知 Run/未入 canonical 的图、从非 `Unknown` 覆盖或改变不可变身份字段 | 身份篡改或来源无效 | `ProjectionBuilder.Apply` |
| 8 | `turn` | `id`, `userInput`, `createdUtc`, `imageInputId?` | `TurnCreated` | 全字段 | Turn 顺序号 | 用户输入原文 | `id`/`userInput` 缺失拒绝 | 重复 `turn.id`、含 `imageInputId` 但前一条非 `user-input` | 重复 `TurnId` 或未绑定图片 | `LegacyJsonlConversionTests` |
| 9 | `run` | `turnId`, `run` (`id`, `status`, `toolCalls[]`, `budget`, ...) | `RunStarted` + **增量 `Tool*` 变化** + `RunFinished` | Run 元数据、状态、统计、预算 | 由前后累计 `ToolCalls[]` 差分提取首次出现与状态变化（见 §6.2） | 每次真实状态变化与 Run 终态 | 引用未知 `turnId` 拒绝 | `ModelSelectionRevision` 变化、重复 `InvocationId`、与已有终态冲突、遗漏已完成调用 | 见 §6.2 全部拒绝条件 | `LegacyJsonlConversionTests` |
| 10 | `message` | `message` (`role`, `content`, `textItems`, `toolCalls`, `toolCallId`, `reasoning`) | `ProtocolMessageAppended` | 全部协议字段（保留原文与 `OpaqueHash`） | `ProtocolIndex`、确定性 `MessageId` | 原始正文、`TextItems`、`ProtectedData`、`OpaqueHash` | `message == null` 或未知角色拒绝 | `TextItems` 与 `Content` 不符、非 assistant 携带 `TextItems` | 角色非法、`TextItems` 失配、`OpaqueHash` 失配 | `SessionResumeProtocolBaselineTests` |
| 11 | `run-amendment` | `id`, `turnId`, `runId`, `text`, `displayText`, `canonicalMessageIndex?`, `imageInputId?` | `RunAmendmentAccepted` / `RunAmendmentApplied` | 全字段 | — | 原文与生效消息下标 | 必填缺失拒绝 | 未接受即应用、重复应用、内容被改写、绑定消息不匹配或不在完整工具边界 | 上述任一冲突 | `SessionRunControlTests` |
| 12 | `work-item` | `id`, `revision`, `sourceTurnId`, `updatedRunId`, `evidenceMessageIndexes[]` | `WorkItemUpdated` | 全字段 | — | 修订链与工具证据下标 | 必填缺失拒绝 | `revision` 不连续、初始非 1、超过 128 项、引用未知 Turn/Run/非 Tool 消息 | 上述任一冲突 | `SessionWorkItemTests` |
| 13 | `project-instructions` | `schema`, `action` (`rules-applied`/`scopes-tracked`), `revision`, `previousRevision`, `canonicalMessageIndex?`, `snapshot` | `ProjectInstructionsRecorded` | 全字段 | `scopes-tracked` 复用上一修订文档列表 | 规则快照、内容哈希、探测目录与渲染绑定 | 字段/哈希缺失拒绝 | `rules-applied` 缺紧邻 `history`、修订链断、消息内容不等于渲染结果、位于不完整工具组 | 上述任一冲突 | `ProjectInstructionPersistenceTests` |
| 14 | `checkpoint` | 旧七字段结构化压缩检查点 | **明确拒绝（不迁移）** | — | — | 保留原文件不改写 | — | — | **无条件拒绝** | `SessionLogScanner` |
| 15 | `compaction-checkpoint` | `state` (`schema=tinyharness.compaction/1`, `summary`, `retainedUserMessages[]`), `hasState`, `foldStartMessageIndex`, `foldEndMessageIndex`, `modelSelectionRevision?` | `CompactionCheckpointCreated` | 全字段 | 确定性 `CheckpointId` | 摘要、保留原话下标与内容、折叠区间 | `hasState=true` 但缺 `state`/非当前 schema 拒绝 | 引用未知 `modelSelectionRevision`、折叠边界拆工具组、保留原话角色/正文不符 | 上述任一冲突 | `SessionResumeProtocolBaselineTests` |
| 16 | `session-state` | `inspectionAcknowledgedUtc?`, `pendingInspectionReason?`, `executionIntent` | `InspectionAcknowledged` / 意图批次锚点 / 阻断原因 | `InspectionAcknowledgedUtc`, `PendingInspectionReason`, `ExecutionIntent` | `AcknowledgedThroughCommitPosition = batch.Sequence` | 确认时间与阻断原因 | 字段类型不符拒绝 | `executionIntent=true` 批次含非空确认时间（由恢复逻辑清空确认） | 类型非法 | `InspectionAcknowledgementTests` |
| 17 | `project-binding` | `schema`, `projectId` (32 hex) | 复用 `session-store.db` 归属 | `projectId` | — | 一次性归属事实 | 字段缺失/多余拒绝 | 已有归属或已标记无项目时重复绑定 | 重复或冲突归属 | `SessionProjectBindingTests` |
| 18 | `project-assignment` | `schema`, `state="no-project"` | 复用 `session-store.db` 归属 | `NoProject` | — | 明确无项目事实 | 字段非法拒绝 | 已有项目或重复声明无项目 | 重复或冲突归属 | `SessionProjectBindingTests` |
| 19 | `project-unassignment` | `schema`, `projectId` | 复用 `session-store.db` 归属 | 解除项目归属 → `NoProject` | — | 解除归属证据 | 字段非法拒绝 | 当前未绑定或 `projectId` 不匹配 | 不匹配的解除归属 | `SessionProjectUnbinderTests` |
| 20 | `session-title` | `name?`, 待生成标记 | `SessionTitleUpdated` | 全字段 | 最后一条非空名称胜出 | 标题演进事实 | 校验失败拒绝 | 待生成标记不得清除已保存非空名称 | payload 非法 | `SessionTitleTests` |
| 21 | `audit` | `runId`, `timestampUtc`, `kind`, 脱敏字段 | 独立审计事件（禁用于恢复原文） | 全字段 | — | 脱敏审计轨迹（`tool.prepared` / `tool.permission` / `model.request` / `model_usage` 等） | `runId`/`kind` 缺失拒绝 | — | 必填字段缺失 | `ChatSessionPersistenceTests` |
| 22 | `history` | `id`, `sequence`, `sessionId`, `turnId`, `runId?`, `kind`, 正文/工具字段/`patchChanges` | `DisplayEntryLinked` + 工具终态对账事实 | 全字段（含工具原文、`Stdout`/`Stderr`、`PatchChanges`、3 条未启动的空 UI 结果） | 展示位置顺序 | 本地原文、工具终态与逐文件补丁状态 | 工具项缺失 `runId`/`callId`/`state` 拒绝 | 重复终态、副作用缺意图、与 `run` 冲突、未知/非法 `state` | 见 §6.2 与 §6.3 | `SessionJournalFaultTests`、`LegacyJsonlConversionTests` |

### 6.2 累计 Run 快照到增量事实的转换规则

旧 JSONL 中同一活动 Run 会多次追加完整的 `PersistedRun.ToolCalls[]` 累计数组。转换（及未来迁移）**禁止**将每份累计快照中的全部调用重复发射为新事件，必须按以下确定性差分规则执行：

| 场景 | 判定条件 | 转换结果 |
| --- | --- | --- |
| 1. 首次出现的调用 | 当前 Run 状态表中尚无该调用身份 | 仅发射 1 条增量事件（`UnknownResult` + `SideEffects` 发射 `ToolExecutionIntentCommitted`；其余按初始状态发射声明/初始事实） |
| 2. 已存在且未变化的调用 | 身份已存在且全部语义字段（`CallId`, `ToolName`, `Capability`, `SideEffects`, `State`, `NotStartedReason`, `PreparationError`, `Approval`）与已记录投影完全一致 | **0 条新事件**（跳过重复前缀，确保增量事件数与调用数呈线性关系，不随快照次数 $O(N^2)$ 膨胀） |
| 3. 合法状态变化 | 如 `UnknownResult` → `ConfirmedResult` 或 `UnknownResult` → `KnownNotStarted`（携带 `NotStartedReason`） | 仅发射 1 条对应状态跃迁增量事件 |
| 4. 重复快照 | 整份 `run` 快照与前一份完全等价（无新调用、无状态变化、无 Run 终态变化） | **0 条新事件** |
| 5. 旧快照回退 | 后续 `run` 快照将已处于 `ConfirmedResult` 或 `KnownNotStarted` 的调用回退为 `UnknownResult`，或遗漏此前已确认的调用 | **明确拒绝**（`TerminalStateDowngrade` / `OmittedCompletedInvocation`） |
| 6. 内容变化但身份相同 | 同一 `InvocationId` 的 `CallId`、`ToolName`、`Capability` 或 `SideEffects` 发生变化 | **明确拒绝**（`ConflictingToolIdentity`） |
| 7. 工具顺序变化 | 后续 `run` 快照重排既有 `InvocationId` 的声明顺序 | **默认严格拒绝**（`ToolOrderChanged`，已确认决策：除非后续发现确切历史格式与生产源码证据证明存在合法重排路径，否则不增加放宽规则） |
| 8. 已确认状态被旧快照覆盖 | 已有 `history` 终态事实后，后续 `run` 快照携带矛盾终态 | **明确拒绝**（禁止 last-write-wins） |
| 9. 记录缺失或截断 | 关键字段缺失、空批次、序号断层 | **明确拒绝** |
| 10. 不完整尾批 vs 已损坏中间批 | 末尾半行（无 `\n`）在只读历史浏览可报告可靠前缀警告，但在严格恢复/迁移中按 strict 边界拒绝；中间任意批次损坏/截断一律无条件拒绝 | 严格区分尾批与中间损坏，不跳过中间损坏继续处理 |

**旧 JSONL 意图证据判定规则（源码核对 `SessionLogStore.cs` `SessionStoreWriter.CommitCoreAsync`）**：
- **明确批次意图（`ExplicitBatchIntent`）**：本批次显式携带 `session-state(executionIntent=true)` 且 `snapshot.Status is null`（未结束 Run），为本快照新出现的 `SideEffects && UnknownResult` 调用确立可靠意图。
- **同未结束 Run 去重意图兼容例外（`SameRunDeduplicatedIntent`，已由真实旧 JSONL 写入器离线实测证实）**：源码 `ChatSessionHost.CheckpointExecutionAsync` 将 `PendingInspectionReason` 固定格式化为 `"run '{run.Id}' may have started side-effect tools..."`，`SessionStoreWriter.CommitCoreAsync` 仅在 `lastSessionState != state` 时写 `session-state`；同未结束 Run 内连续两次 `CommitExecutionIntentAsync`（中间仅穿插 `AppendRecordsAsync` 写入 `audit`/`history`）时，第 1 笔意图批含 `run + session-state(executionIntent=true)`，第 2 笔意图批仅含 `run` 而省略重复 `session-state`。跨 Run、Run 结束或 `SeedFromSnapshot` 重开均重置该状态，普通 `CommitAsync`（`executionIntent=false`）必写 `session-state(executionIntent=false)` 不会与去重意图混淆。实测证据见 `R1ARound2RegressionTests.P2_2_RealLegacyJsonlTwoSideEffectCalls_ProvesDeduplicatedIntentBatchAndIndependentReplay`。
- **无意图快照（`None`）**：普通 `CommitAsync` 或已结束 Run 快照即使携带 `UnknownResult` 也**不**证明事务 A 已提交，后续副作用结算一律按 `MissingExecutionIntent` 拒绝。
- **旧快照转换失败原子性与严格白名单**：单次快照或 history 转换在单 Run 暂存副本上完成全部验证后才原子替换；仅允许 `UnknownResult → ConfirmedResult / KnownNotStarted`，拒绝未知状态字符串、无充分证据的 `KnownNotStarted` 及同状态下的附属事实冲突。

### 6.3 旧 `InvocationId` 缺失（O2 系列与 O2-4 冻结决策）

| 场景 | 旧 JSONL `SessionStoreReader` 实际行为 | R1-A 新契约目标行为 | 差异说明 |
| --- | --- | --- | --- |
| **O2-1**：双侧缺失 `InvocationId`，同 Run 内 `CallId` 唯一（只读） | 按 `CallId` 关联恢复，保留 `InvocationId = null`（不伪造） | 允许在**同 `(SessionId, TurnId, RunId)` 作用域**内按唯一 `CallId` 建立兼容关联，保留 `InvocationId = null`（不伪造随机 ID），同时严格校验 `ToolName`、`Capability`、`SideEffects` 及意图要求 | 语义一致，新契约显式强化能力与意图复核 |
| **O2-2**：双侧缺失 `InvocationId`，同 Run 内 `CallId` 重复 | 抛出 `duplicate terminal history` 拒绝 | **明确拒绝**（`AmbiguousLegacyCorrelation`） | 一致 |
| **O2-3**：双侧缺失 `InvocationId`，脱敏后 `CallId` 同为 `[REDACTED]` | 抛出 `duplicate terminal history` 拒绝 | **明确拒绝**（`AmbiguousLegacyCorrelation`）；即使单条 `[REDACTED]` 且存在多候选亦拒绝 | 一致 |
| **O2-4a / O2-4b（已冻结决策）**：单侧缺失 `InvocationId`（Run 保留 / history 缺失，或反之） | **存在生产缺陷**（`SessionLogStore.cs` `ApplyHistory`）：`FindIndex` 回退到 `CallId`，**跳过** `else if (item.InvocationId is not null && calls[callIndex].InvocationId is not null)` 分支，导致工具名/能力一致性校验与 `requiresIntent` 意图校验被绕过 | **已冻结规则**：仅允许**只读调用**在同一合法作用域内，经唯一 `CallId` 匹配及 `ToolName`、`Capability`、`SideEffects` 与必要证据完整复核后关联，保留已有 `InvocationId` 并记录兼容告警；多候选、身份矛盾或证据不足一律拒绝；**不放宽副作用调用的迁移要求（副作用单侧缺失一律拒绝）** | **核心差异**：旧后端放行了单侧缺失时的能力冲突与无意图副作用；新契约严格收紧 |
| **O2-5**：两侧均有 `InvocationId` 但不一致 | 若 `CallId` 相同则可能走 `callIndex < 0`（副作用拒、只读误增重复项）或匹配错误 | **明确拒绝**（`InvocationIdMismatch`） | 新契约严格拒绝 |
| **O2-6**：身份匹配但工具名或能力不一致 | 双侧有 `InvocationId` 时拒绝；单侧缺失时**漏检** | 无论是否单侧缺失，**一律明确拒绝**（`ConflictingToolIdentity`） | 修复旧后端单侧漏检 |
| **O2-7**：不同 Turn / Run 复用相同协议 `CallId` | 合法（`UnknownCallKey` 包含 `turnId` 与 `runId`） | 合法；**严禁跨 Run 猜测关联** | 一致 |

---

## 7. R1-A 可执行契约测试架构与验证依据

本轮在 `TinyHarness.Tests/SessionStorage/Contracts/` 下建立后端无关的契约模型、纯内存参考状态机（仅用于表达和验证契约本身，不作为生产存储实现）及独立预期场景测试，同时通过真实 `SessionStoreWriter`/`SessionStoreReader`/`SessionResume` 建立旧 JSONL 行为锚点：

- `StorageContractModels.cs`：后端无关的身份、提交批次、增量事实、结构化 `ToolAuthorizationStatus`、`LegacyIntentSignal`、五维正交工具投影、事件深冻结与恢复视图定义。
- `ReferenceContractStateMachine.cs`：小型、确定性的纯内存参考状态机（仅测试侧），实现提交深冻结与幂等/冲突校验、工具状态机、统一协议完整边界验证、已结束 Run 约束、MCP 图片观察意图约束、检查确认位置范围及从有效事件重建投影的一致性校验。
- `LegacyRunSnapshotConverter.cs`：旧累计 `PersistedRun.ToolCalls[]` 快照与 `SessionHistoryItem` 到 R1-A 增量事实的确定性转换器（单 Run 暂存副本原子回滚、显式意图证据校验、严格状态白名单与 O2 规则）。
- `ContractToolExecutionDriver.cs`：最小、确定性的测试侧事务 A/B 执行驱动（模型层故障验证），具备真实可调用的模拟工具派发入口与按调用计数。
- `ToolExecutionStateMachineTests.cs`、`CommitIdempotencyAndConflictTests.cs`、`InspectionAcknowledgementTests.cs`、`LegacyJsonlConversionTests.cs`、`R1AReviewRegressionTests.cs`：覆盖上述全部正反向契约场景与旧 JSONL 差异锚点。

---

## 8. 阶段边界与主审查 Agent 已确认的设计决策

### 8.1 阶段边界

- **R1-A（已完成，通过独立 Review）**：冻结身份、顺序、提交幂等、增量事实、工具状态机、事务 A/B、检查确认范围及旧累计快照/O2 转换语义。
- **R1-B（已完成，通过独立 Review，详见 [R1-B 存储持久化与保护契约](session-storage-r1b-contract.md)）**：SQLite 逻辑表结构与字段、正文共享与附件归属、查询窗口与游标、版本与备份协议、存储错误分类、旧客户端误写保护。
- **R1-C（已完成，通过独立 Review，详见 [R1-C 双后端契约对照](session-storage-r1c-contract.md)）**：双后端共用契约测试统一执行入口、JSONL 参考适配器、全量旧记录兼容矩阵、双协议及历史查询完整对照。
- **R2（尚未实施）**：真实 SQLite schema、SQL 事务/约束、WAL/checkpoint、跨会话写竞争与性能空间实测（尚无真实 SQLite 正文后端）。
- **R3 及以后（尚未实施）**：生产 Core 接入、Desktop 读取切换、真实用户迁移与运维。

### 8.2 主审查 Agent 已确认的四项 R1-A 设计决策

1. **O2-4 单侧缺失 `InvocationId`**：允许**只读调用**在同一合法作用域内，经过唯一 `CallId` 匹配、`ToolName`/`Capability`/`SideEffects` 及必要证据完整复核后关联，保留已有 `InvocationId` 并记录兼容告警；存在多候选、身份矛盾或证据不足时拒绝；**不自动放宽副作用工具的迁移要求**。
2. **悬空准备及审批记录（A1 / B）**：保留为审计和过程事实，**默认不额外增加 UI 提示**；不得恢复授权、自动派发或自动推断为 `KnownNotStarted`，也不得阻塞后续独立合法 Run 推进协议边界。
3. **MCP 图片事务合并**：**R1 冻结原子性契约，R2 使用隔离 SQLite 验证，R3 接入生产路径**；R1/R2 保持旧 JSONL 生产写入路径不变。
4. **旧 Run 快照工具顺序重排**：**默认严格拒绝**；除非后续发现确切历史格式及生产源码证据证明存在合法重排路径，否则不增加放宽规则。
