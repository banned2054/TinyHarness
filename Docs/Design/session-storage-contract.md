# 会话存储统一契约（R1）

> 状态：**R1、R2-A、R2-B 与 R2-C 均已完成并通过独立 Review**。本文统一收拢 R1 冻结的全部语义、持久化、查询、版本保护与双后端对照契约，作为 R2（隔离 SQLite 验证）及 R3～R5 实施的契约依据。
> 基线事实与规模样本仍独立见 [R0 事实与基线](session-storage-baseline.md)。当前 **R2-D 本轮实施与收尾已通过独立复核（仅实施审查），性能优化延期；但原冻结性能准入 3 项写入阈值未通过、零退避 40 次压力对照失败保留**（详见 [§9 R2-D 实测结论与架构决策](#r2-d-decisions)）。[R3-A～R3-D](../session-storage-refactor-plan.md#r3-plan) 已完成隔离实施与验收。[R4-A～R4-D](#r4-decisions) 已隔离收口，综合验收部分完成，真机待测，M6 暂缓。[R5-A～R5-D](#r5-decisions) 已完成隔离演练与复核修复。[R6 综合评审](../session-storage-refactor-plan.md#r6-plan) 尚未实施。生产默认仍用 JSONL（`schema_version = 2`），真实迁移、生产切换、废止生产 `session-index.db` 与发布均未授权。

- [1. 身份模型、顺序与提交幂等](#1-身份模型顺序与提交幂等) · [2. 不可变事实、工具状态机与事务 A/B](#2-不可变事实工具状态机与事务-ab) · [3. SQLite Schema v3、正文共享与附件](#3-sqlite-schema-v3正文共享与附件)
- [4. 查询窗口、游标与行版本一致性](#4-查询窗口游标与行版本一致性) · [5. 版本、备份切换、错误分类与旧客户端保护](#5-版本备份切换错误分类与旧客户端保护)
- [6. 旧 JSONL 兼容与转换规则](#6-旧-jsonl-兼容与转换规则) · [7. 已确认的核心设计决策](#7-已确认的核心设计决策) · [8. 共用契约测试入口与验证边界](#8-共用契约测试入口与验证边界)
- [9. R2-D 实测结论与架构决策](#r2-d-decisions) · [10. R4 综合验收结论与 M6 决策](#r4-decisions) · [11. R5 隔离演练验收结论与运维边界](#r5-decisions)

---

## 0. 文档约定

本文对每项关键语义严格区分三层含义：

1. **当前生产 JSONL（Current JSONL）**：经 `TinyHarness.Core` / `TinyHarness.Desktop` 源码与基线测试核实的现行行为（`tinyharness.session-log/1`）。
2. **目标契约（Target Contract）**：JSONL 参考适配器、未来 SQLite 新存储、迁移与恢复逻辑必须共同遵守的冻结语义。
3. **验证与实施边界（Scope & Verification）**：明确区分已验证契约、差异处理阶段与尚需 R2～R6 在真实环境验证的行为。

---

<a id="1-身份模型顺序与提交幂等"></a>
## 1. 身份模型、顺序与提交幂等

### 1.1 核心身份原则（硬约束）

1. **工具调用稳定身份**：必须由 `(SessionId, RunId, InvocationId)` 联合确定。
2. **协议 `CallId` 语义隔离**：`CallId`（provider raw call ID）仅保留模型协议配对语义，**不得**直接替代存储内部调用身份。
3. **合法作用域内允许 `CallId` 复用**：同一会话内，不同 Turn、不同 Run，甚至同一 Run 内不同 assistant 工具轮次，均允许模型重复发出相同的 `CallId`（`AgentLoop.ValidateCallIds` 仅校验单个 assistant 轮次内 `CallId` 唯一）。
4. **禁止派生伪身份**：`ToolName`、参数内容、时间戳、UI 显示位置均**不能**单独作为工具调用的稳定身份。
5. **三类身份严格分离**：
   - **存储内部身份**：`SessionId`、`TurnId`、`RunId`、`InvocationId`、`CommitId`、`EventId`。
   - **协议身份**：协议消息序号（`ProtocolIndex`）、协议 `CallId`、`AssistantTextItem.MessageId`、`PersistedReasoning.ItemId`。
   - **UI 展示身份**：`DisplayEntryId`（工具调用从准备、意图、结算到最终展示必须关联回同一 `InvocationId` 与同一 `DisplayEntryId`）。
6. **全链路关联**：工具调用从声明、准备、授权、执行意图、结算到展示历史，必须通过 `(SessionId, RunId, InvocationId)` 关联回同一调用与同一展示项。
7. **禁止伪造身份掩盖旧记录歧义**：迁移或读取缺失 `InvocationId` 的旧记录时，**不得**通过重新生成随机 ID 掩盖多候选或单侧冲突。

### 1.2 十二类逻辑对象身份契约表

| 逻辑对象 | 身份来源与形态 | 唯一性作用域 | 创建时机 | 允许为空 | 可修改 | 重开/续聊/压缩/迁移后稳定性 | 旧记录缺失身份处理 | 身份冲突拒绝条件 | 源码依据 |
| --- | --- | --- | --- | :---: | :---: | --- | --- | --- | --- |
| **Storage** | 规范化目录根路径 + 业务库实例身份（`SessionStoreAuthority`） | 本机存储目录 | Storage 初始化 / 迁移建立 | 否 | 否（目录迁移需显式流程） | 跨重开/续聊/压缩稳定；迁移前后以独立版本与身份核对 | 旧目录无业务库身份时按未迁移旧模式处理 | 目录身份不匹配、链接越界或标记冲突时拒绝打开 | `SessionStoreAuthority.cs`、`SessionStorePaths.EnsureStoreLeaf` |
| **Session** | 32 位小写十六进制 `SessionId`（`Guid.NewGuid().ToString("N")`） | Storage 内唯一 | 会话创建（`ChatSessionHost`） | 否 | 否 | 永久稳定；压缩/重开/迁移不变 | 缺失或非 32 位十六进制直接拒绝 | 文件名与 `identity.id` 或批次 `sessionId` 不符、重复 `identity`、命中已删除墓碑时拒绝 | `SessionStoreWriter`、`SessionLogScanner.ValidateBatch`、`SessionStoreReader.ReadAsync` |
| **Turn** | 32 位十六进制 `TurnId` | Session 内唯一 | 提交新用户回合（`ChatSessionHost.SubmitTurnCoreAsync`） | 否 | 否 | 永久稳定 | 旧记录 `turn.id` 缺失或空直接拒绝 | 同一 Session 内重复 `TurnId`，或 `run`/`history`/`user-input` 引用未知 `TurnId` 时拒绝 | `SessionTurn.cs`、`ProjectionBuilder.Apply` |
| **Run** | 32 位十六进制 `RunId` | Session 内唯一（且归属单一 `TurnId`） | 创建回合执行尝试（`SessionRun`） | 否 | 否 | 永久稳定 | 旧记录 `run.id` 缺失直接拒绝 | 同一 Turn 重复 `RunId`、跨 Turn 复用 `RunId`、`ModelSelectionRevision` 变化、已结束 Run 再次 Finish 时拒绝 | `SessionRun.cs`、`ProjectionBuilder.Apply` |
| **协议消息及内容部分** | 消息：`ProtocolIndex`（Session 内 0-based 连续递增）+ 稳定 `MessageId`；内容部分：消息内 `PartIndex` + 可选协议 `MessageId`/`ItemId` | Session 内 `ProtocolIndex`/`MessageId` 唯一；消息内 `PartIndex` 唯一 | 追加 canonical 消息并可靠提交 | 协议可选字段允许为空；存储 `MessageId`/`ProtocolIndex` 不可空 | 不可修改（仅允许不完整尾部在严格边界处整体回退，不得就地改写已提交完整边界） | 压缩不删除或重排原始消息；重开/续聊/迁移保持 `ProtocolIndex` 与原文/opaque 哈希稳定 | 旧 JSONL 无独立 `MessageId`，按 `"{sessionId}:msg:{protocolIndex:D10}"` 确定性派生 | 角色非法、`TextItems` 拼接不等于 `Content`、opaque SHA-256 失配、历史中段不完整工具组、压缩区间拆分工具组时拒绝 | `PersistedMessage.ValidateTextItems`、`PersistedReasoning.ComputeOpaqueHash`、`SessionResume.Restore` |
| **Tool invocation** | 联合键 `(SessionId, RunId, InvocationId)`；现行格式：助手调用 `call-{seq:D8}`，宿主 MCP 预读 `host-image-{guid:N}` | `(SessionId, RunId)` 内 `InvocationId` 唯一 | Assistant 工具轮声明或宿主 MCP 预读准备 | 新契约不可为空；旧 JSONL 遗留记录可能为 `null` | 身份与工具名/能力/副作用属性不可修改；仅生命周期与结算状态按状态机推进 | 永久稳定；压缩不销毁执行事实 | 见 [§6.3](#63-旧-invocationid-缺失o2-系列规则)：双侧均缺且同 Run `CallId` 唯一时允许兼容关联，保留 `InvocationId=null`，不伪造随机 ID | 同 Run 重复 `InvocationId`、跨 Run 误用、同一 `InvocationId` 绑定不同 `CallId`/`ToolName`/`Capability`/`SideEffects` 时拒绝 | `ToolCallRecord.cs`、`SessionLogRunRecorder.cs`、`ProjectionBuilder.ReconcileRun` |
| **Tool execution event** | `(SessionId, CommitPosition, EventIndex)` + 稳定 `EventId` | Session 内全局唯一 | 工具生命周期事实提交（准备、授权、意图、未启动、结果等） | 否 | 不可修改（严格追加） | 永久稳定 | 旧 JSONL 由 `record.id = "{sessionId}:{seq:D20}:{idx:D4}"` 映射到确定性来源位置 | 重复 `EventId`、引用不存在的 `InvocationId`、非法状态转换时拒绝 | `SessionStoreWriter.RecordId`、`SessionLogRunRecorder.cs` |
| **展示历史项** | 稳定 `DisplayEntryId`（旧 JSONL 普通项为 `record.id`，含图用户输入为 `{sessionId}:image-input:{imageInputId:N}`；目标契约工具项统一绑定同一 `DisplayEntryId`） | Session 内唯一 | 历史展示条目首次可靠提交（或未绑定含图输入的只读投影） | 否 | 身份不可修改；工具项的展示状态随同一 `InvocationId` 原地更新，不分裂为多条终态行 | 重开、分页、压缩、迁移后稳定 | 旧 `history.id` 缺失或与 `record.id` 不符直接拒绝 | `history.sessionId`/`id`/`sequence` 与外层批次不符、工具重复终态历史项、未绑定图片历史项时拒绝 | `SessionHistoryItem.cs`、`ProjectionBuilder.ApplyHistory` |
| **提交批次** | `CommitId`（调用方稳定幂等键）+ Session 内单调 `CommitPosition`（旧 JSONL 源坐标为 `Sequence` 与 `BatchId = "{sessionId}:{seq:D20}"`） | Session 内 `CommitId` 与 `CommitPosition` 均唯一 | 每次可靠提交边界 | 否 | 不可修改 | 永久稳定 | 旧 JSONL 以 `BatchId` 作源 `CommitId`、`Sequence` 作源坐标；导入 SQLite 时映射为连续目标 `commit_position` 并保留可逆来源映射 | 序号断层/倒退/重复、相同 `CommitId` 但归属或载荷内容不同时拒绝 | `SessionLogBatch.cs`、`SessionLogScanner.ValidateBatch` |
| **检查确认记录** | `AcknowledgementId` + 绑定的 `AcknowledgedThroughCommitPosition` 与 `AcknowledgedUtc` | Session 内 `AcknowledgementId` 唯一；覆盖范围按 `AcknowledgedThroughCommitPosition` 锚定 | 用户显式调用 `AcknowledgeInspectionAsync` 并可靠提交 | 否（确认存在时位置必填） | 不可修改（只追加新确认记录，不改写旧确认） | 重开、续聊、压缩后保持有效，直至更高 `CommitPosition` 出现新的 `UnknownResult` | 旧 JSONL 源坐标覆盖上界为该批次 `Sequence`；导入 SQLite 时确认行必须指向严格早于本行的已证明被确认前缀末尾（`acknowledged_through_commit_position < commit_position`），不补造占位事实，同批新增未知风险无法证明顺序时拒绝 | 确认位置 `<= 0`、大于等于本行或大于当前已提交最大 `CommitPosition`、或企图篡改历史 `UnknownResult` 为 `ConfirmedResult` 时拒绝 | `ChatSessionHost.AcknowledgeInspectionAsync`、`ProjectionBuilder.Apply` |
| **压缩检查点** | `CheckpointId` + 连续序号 + `FoldStartMessageIndex` / `FoldEndMessageIndex` / `ModelSelectionRevision` | Session 内唯一 | 上下文压缩成功并可靠提交（`compaction-checkpoint`） | 否 | 不可修改（多次压缩只追加新检查点，旧检查点保留为历史演进记录） | 永久稳定；压缩不删除原始历史消息 | 旧 `compaction-checkpoint` 按所在批次 `Sequence` 派生确定性 `CheckpointId`；旧七字段 `checkpoint` 直接拒绝 | `schema != tinyharness.compaction/1`、引用未知 `ModelSelectionRevision`、折叠边界拆分工具组、保留原话角色或文本不匹配时拒绝 | `SessionLogCheckpoint`、`SessionLogScanner.ValidatePayload`、`ConversationContext.Restore` |
| **附件及外部正文引用** | 图片输入 `InputId` (`Guid`) + 单图 `AttachmentId` (`Guid`) + 内容 `Sha256`；图片观察 `ObservationId` (`Guid`) + `Key` | `InputId`、`AttachmentId`、`ObservationId` 均在 Session 内唯一 | 用户提交图片输入（先落原件再提交 `user-input` + 源记录）；观察创建于预读/按需观察 | 否 | 原件内容与 `Sha256` 不可修改；观察记录仅允许从 `Unknown`/`Unread` 推进至终态（同 ID） | 跨重开/续聊/压缩稳定；迁移保留 `InputId`/`AttachmentId`/`Sha256` 与 `ObservationId` 归属 | 缺失 `user-input` 与 `turn`/`run-amendment` 紧邻绑定时拒绝 | 重复 `InputId`、`Sha256` 不符、观察引用未知 Run 或未进入 canonical 的图片、观察从非 `Unknown` 覆盖或改变 `Key`/`RunId`/`ToolCallId`/`McpInvocationId` 时拒绝 | `SessionImageInputFact.cs`、`SessionImageObservation.cs`、`SessionStoreWriter.SaveImagesAsync` |

### 1.3 当前 JSONL 与目标契约的身份差异

| 维度 | 当前 JSONL 行为 | 目标契约 | 差异与处理阶段 |
| --- | --- | --- | --- |
| 协议消息身份 | 仅靠数组下标，无持久化 `MessageId` | 稳定 `MessageId` + 连续 `ProtocolIndex` | R2/R5 按 `"{sessionId}:msg:{protocolIndex:D10}"` 确定性映射 |
| 提交幂等键 | `BatchId` 由 writer 按 `Sequence` 生成，不支持调用方重入同一 `CommitId` | 调用方携带稳定 `CommitId`，支持幂等重读与冲突拒绝 | R2 在 SQLite 事务中落地 |
| 检查确认身份 | `session-state` 仅持久化 `InspectionAcknowledgedUtc`；`_acknowledgedThroughSequence` 仅在读取时内存派生 | 独立确认事实，显式持久化 `AcknowledgementId` 与 `AcknowledgedThroughCommitPosition` | R2 落地显式字段，R5 迁移时由 `session-state` 批次序号派生 |
| 展示条目与工具调用关联 | `history` 条目在结算时写入，单条 `history` 对应工具终态；运行中流式状态在内存 | 同一 `InvocationId` 绑定唯一稳定 `DisplayEntryId`，准备/意图/结算均归并到同一展示项 | R2/R3/R4 统一展示项关联契约 |

### 1.4 八类权威顺序与允许差异

> **核心禁令**：**不得**依靠墙钟时间戳（`WrittenUtc`/`StartedUtc`）、数据库未指定 `ORDER BY` 的默认返回顺序、文件系统枚举顺序或工具实际完成顺序来推导协议顺序或恢复阻断范围。

| 顺序维度 | 权威排序键 | 允许与其他顺序存在的差异 | 源码依据 |
| --- | --- | --- | --- |
| 1. Session 内提交批次顺序 | 单调递增 `CommitPosition`（从 1 开始连续递增；旧 JSONL 对应 `Sequence`） | 与墙钟 `WrittenUtc` 可能存在时钟回拨或同毫秒并列，**必须以 `CommitPosition` 为准** | `SessionLogScanner.ValidateBatch` |
| 2. 批次内事件顺序 | `(CommitPosition, EventIndex)`（0-based 连续递增） | 同一事务内原子生效，但批内顺序决定强耦合记录的校验顺序（如 `user-input → turn`、`project-instructions → history`） | `SessionLogScanner.ValidatePayload` |
| 3. Turn 与 Run 顺序 | Session 内 `TurnOrder`（首次提交顺序）；Turn 内 `RunOrder`（首次提交顺序） | 允许一个 Turn 包含多个 Run；Run 之间不按 `FinishedUtc` 排序 | `ChatSession.Turns`、`SessionTurn.Runs` |
| 4. 协议消息顺序 | Session 内 `ProtocolIndex`（0-based 连续递增） | 仅在完整协议边界推进；**不等于** `CommitPosition`（控制记录、意图提交、审计与展示提交均消耗 `CommitPosition` 但不增加 `ProtocolIndex`） | `ConversationContext.Messages`、`ChatHistoryInvariants.LastCompleteBoundary` |
| 5. 工具声明及轮内顺序 | Run 内 `DeclarationOrdinal`（即 `InvocationId` 顺序）+ 轮内 `RoundIndex` | 代表模型在 assistant 消息中声明的原始顺序，协议配对以此为准 | `AgentLoop.BeginRound`、`SessionLogRunRecorder.RecordAssistantAsync` |
| 6. 工具实际完成顺序 | 各调用结算事实的 `(CommitPosition, EventIndex)` | 目标契约允许并发只读工具的实际完成顺序不同于声明顺序，且**不得**据此重排协议声明顺序 | 契约要求 |
| 7. UI 历史显示顺序 | 稳定 `DisplayPosition`（首次可靠展示位置）与 `LastSettledCommitPosition` | 工具条目按首次出现位置固定显示行，结算更新其状态而不移动行位置；与协议顺序可不同（如纯展示 `project-instructions` 或宿主 MCP 预读） | `SessionHistoryItem` |
| 8. 检查确认生效位置 | `AcknowledgedThroughCommitPosition` | 仅覆盖 `CommitPosition <= AcknowledgedThroughCommitPosition` 的未知事实；**绝不**用墙钟时间比较 | `ProjectionBuilder` |

### 1.5 提交身份、幂等、冲突与三类重试

1. **稳定 `CommitId`**：每次逻辑提交在进入存储层前由调用方分配唯一且稳定的 `CommitId`（非空字符串，Session 内唯一）。
2. **单调 `CommitPosition`**：存储层在排他写边界内为新提交分配 `LastCommittedPosition + 1`（首批次为 `1`）；批内事件按数组下标分配 `EventIndex = 0..K-1`。
3. **原子边界**：一个批次内的全部事件与对应状态投影更新必须在**同一原子事务**内生效；未提交或中断的批次不得泄露任意部分事件。
4. **重复 `CommitId` 判定**：
   - **完全等价（Idempotent Replay）**：归属身份（`SessionId` 及适用的 `ExpectedParentPosition`）与全部逻辑载荷（事件数量、顺序、类型、业务字段，忽略重试调用时间）一致时，返回原 `CommitReceipt`（含原 `CommitPosition`），不追加事件、不递增位置、不重复状态跃迁。
   - **归属或载荷不同（Commit Conflict）**：明确拒绝（`CommitIdConflict`），保持已有状态完全不变，禁止静默忽略或覆盖。
5. **提交响应丢失后的核对**：写入阶段出现 I/O 异常、超时或确认丢失时，当前写入器进入毒化停写态，禁止继续盲目追加；重开后按稳定 `CommitId` 只读核对事务是否已生效。
6. **旧 JSONL 源坐标与导入映射**：`batch.Sequence`、`batch.BatchId` 与批内 `recordIndex` 属于旧 JSONL **源坐标**（R1 目标映射中的确认源覆盖上界仍记为 `batch.Sequence`）。导入 SQLite 时必须建立可逆来源映射，在同一 SQLite 事务内按需将来源批次映射为连续目标 `commit_position` 并保持源批次原子性与来源幂等；不得削弱 `inspection_acknowledgement` 的 `acknowledged_through_commit_position < commit_position` 约束，也不得补造占位事实。

| 操作类型 | 定义 | 允许条件 | 严禁行为 |
| --- | --- | --- | --- |
| **重试读取 / 查询提交结果** | 在响应丢失或瞬态读锁后，按 `CommitId` 或 `CommitPosition` 重新查询存储状态 | 始终允许（只读、无副作用） | 不得凭缓存猜测结果 |
| **重试数据库提交** | 在明确确认写入尚未生效、且持同一 `CommitId` 时重试提交事务（如 `SQLITE_BUSY`） | 仅限于幂等提交且具备冲突检测；事务 A/B 失败后仍受上层停写策略约束 | 不得更换 `CommitId` 重试；不得在未知结果时跳过核对继续追加后续批次 |
| **重新执行外部工具** | 再次调用外部工具或产生工作区/网络副作用 | **禁止由存储层或恢复层自动触发**；只能由用户或模型在新回合重新发起并经过 Prepare / Authorize / 事务 A | **任何情况下不得因数据库重试、锁超时或恢复重开而自动重放副作用工具** |

---

<a id="2-不可变事实工具状态机与事务-ab"></a>
## 2. 不可变事实、工具状态机与事务 A/B

### 2.1 最小必要增量事实集合与防洗白不变量

去除按次重写的累计 `PersistedRun.ToolCalls[]` 数组，定义 13 类最小增量事实：

| 事实类别 | 独立事件 / 同事务附属事实 | 关键不可变字段 | 对应现有源码路径 |
| --- | --- | --- | --- |
| **1. Session 建立** | 独立事件（首批次 `CommitPosition=1`） | `SessionId`, `WorkspaceRoot`, `InitialModel`, `CreatedUtc`, 初始归属（若未迁移） | `SessionLogIdentity` |
| **2. Turn 建立** | 独立事件（含图时同批紧邻附属 `UserInputImageFact`） | `TurnId`, `UserInput`, `CreatedUtc`, `ImageInputId?` | `SessionLogTurn`、`SessionImageInputFact` |
| **3. Run 建立与结束** | `RunStarted` / `RunFinished`（**不含累计 `ToolCalls[]`**） | 开始：`TurnId`, `RunId`, `ModelSelectionRevision`, `StartedUtc`；结束：`Status`, `FinalMessageRef?`, `Error(脱敏)?`, `Steps`, `ToolExecutions`, `InputTokens?`, `OutputTokens?`, `Budget?`, `FinishedUtc` | `SessionRun`、`PersistedRun` |
| **4. 工具调用声明** | 独立事件（可同轮批量提交） | `TurnId`, `RunId`, `InvocationId`, `CallId`, `RoundIndex`, `ToolName`, `ArgumentsRef`, `DisplayEntryId` | `AgentLoop.BeginRound`、`SessionLogRunRecorder.RecordAssistantAsync` |
| **5. 工具准备与授权证据** | `ToolPrepared` / `ToolAuthorized`（审批拒绝时与 `ToolKnownNotStarted` 同批提交） | `InvocationId`, `Capability`, `SideEffects`, `Summary`, `TargetPaths`, `ExecutionPolicy`, `PermissionDecision`, `ApprovalOutcome`, `ExternalCallTarget?` | `SessionLogRunRecorder.RecordPreparedAsync` / `RecordPermissionAsync`、`PermissionGrantEventRecord` |
| **6. 可靠执行意图（事务 A）** | `ToolExecutionIntentCommitted`（同批附属：协议完整边界锚点；MCP 图片预读同批附属 `ImageObservationIntent`） | `TurnId`, `RunId`, `InvocationId`, `CallId`, `ToolName`, `Capability`, `SideEffects=true`, `CompleteProtocolBoundary`, `PendingInspectionReason` | `ChatSessionHost.CheckpointExecutionAsync`、`RunMcpImageObservation.RecordIntentAsync` |
| **7. 已知未启动** | `ToolKnownNotStarted`（同批附属：展示关联、审计摘要；MCP 预读附属观察终态） | `InvocationId`, `NotStartedReason`, `PreparationError?`, `Approval?`, `ProtocolToolMessage?` | `SessionLogRunRecorder.RecordNotStartedAsync`、`AgentLoop.SettleDeferredCallsAsync` |
| **8. 已确认结果（事务 B）** | `ToolConfirmedResult`（同批附属：逐文件补丁确认状态、展示关联、审计摘要） | `InvocationId`, `Succeeded` (`true`/`false`), `ExitCode?`, `TimedOut`, `OutputTruncated`, `ResultContentRef`, `StdoutRef?`, `StderrRef?`, `PatchChanges[]`（全部为 `confirmed`） | `SessionLogRunRecorder.RecordResultAsync`、`ApplyPatchTool` |
| **9. 未知或不完整结果（事务 B）** | `ToolUnknownResult`（同批附属：逐文件补丁状态、不完整原因、展示关联、检查阻断原因） | `InvocationId`, `Succeeded?`, `ExecutionIncomplete`, `OutputIncomplete`, `OutputWarning?`, `PatchChanges[]`（含 `unknown`）, `Reason` | `SessionLogRunRecorder.RecordResultAsync`、`AgentLoop` |
| **10. 检查确认** | `InspectionAcknowledged` | `AcknowledgementId`, `AcknowledgedThroughCommitPosition`, `AcknowledgedUtc`, `CoveredInvocationKeys[]` | `ChatSessionHost.AcknowledgeInspectionAsync` |
| **11. 协议消息与完整边界推进** | `ProtocolMessageAppended` + 同批附属 `CompleteProtocolBoundaryAdvanced`（仅完整配对边界推进） | `ProtocolIndex`, `MessageId`, `Role`, `ContentRef`, `TextItems[]`, `ToolCalls[]`, `ToolCallId?`, `Reasoning[]`（含 `OpaqueHash`）, `ImageInputId?` | `SessionLogMessage`、`CompleteContextSnapshot()` |
| **12. 展示历史关联** | 同事务附属 `DisplayEntryLinked`（Tool 复用声明时的 `DisplayEntryId`） | `DisplayEntryId`, `Kind`, `TurnId`, `RunId?`, `InvocationId?`, `ContentRef`, `DisplayPosition` | `SessionHistoryItem` |
| **13. 压缩检查点与控制变化** | `CompactionCheckpointCreated` / `Invalidated`；控制事实（模型/权限选择、权限迁移、项目指令、补充输入、工作项、标题、图片观察、审计） | 按现有强类型 schema 保留完整修订链与版本引用 | `SessionStoreWriter.ValidateControlRecord`、`ProjectionBuilder.Apply` |

**权威与防洗白不变量**：
- 上述 13 类已提交事实严格只追加、永不就地改写或删除；`tool_call` 当前投影、未确认未知集合、`CompleteProtocolBoundary`、`SessionSummary` 与侧栏索引仅为同事务派生视图。
- 禁止累计快照伪装成事件；任意合法前缀下，增量维护的当前投影必须与从零重放所有有效事件的结果逐字段一致。
- 若投影与原始事件矛盾，视为数据损坏并拒绝不安全续聊；重建投影必须执行完整状态机、身份、意图与终态冲突校验，绝不能通过清空投影重建将损坏事实洗成合法状态。

### 2.2 工具执行五维正交状态机

每个工具调用由以下五个独立维度共同刻画（禁止压缩为单一枚举或布尔）：

| 维度 | 取值域 | 语义说明 |
| --- | --- | --- |
| 1. **执行生命周期（Lifecycle）** | `Declared` → `Prepared` → `Authorized` → `IntentCommitted` → `Settled` | 记录调用实际经历过的最高过程阶段 |
| 2. **持久化结果状态（Outcome）** | `Pending` \| `KnownNotStarted` \| `ConfirmedResult` \| `UnknownResult` \| `Corrupted` | 恢复与安全判定的核心结果状态；`IntentCommitted` 初始即为 `UnknownResult` |
| 3. **业务执行成功与否（BusinessSucceeded）** | `bool?`（`true` / `false` / `null`） | `KnownNotStarted` 必为 `null`；`ConfirmedResult` 可为 `true`/`false`；`UnknownResult` 可为 `null`/`false` |
| 4. **是否需要人工检查（RequiresInspection）** | `bool` | 当 `SideEffects == true` 且 `Outcome == UnknownResult` 且未知事实 `CommitPosition > AcknowledgedThroughCommitPosition` 时为 `true`（含无 `ToolCallId` 的未解决宿主 MCP 预读观察） |
| 5. **恢复与派发资格（Session Eligibility）** | `CanStrictResume`、`CanDispatchSideEffects`、`CanContinueRound` | `RequiresInspection == true` 时允许恢复会话但阻断非只读派发；出现 `Corrupted` 直接拒绝安全恢复（`CanStrictResume = false`） |

> **能力契约**：副作用属性严禁仅凭 `ToolName` 猜测，必须依据规范化 `Capability`（`ToolCapabilities.IsReadOnly`：`filesystem.list`、`filesystem.search`、`filesystem.read`、`session.work`、`permission.rules.read` 为只读；其余一切包括 `mcp.call`、未知字符串与 `null` 均按非只读处理）。只读工具不要求事务 A，可直接从 `Authorized`/`Prepared` 结算为 `ConfirmedResult` 或 `KnownNotStarted`。

**状态转换表**（`SE` = `SideEffects == true`；`RO` = `SideEffects == false`；`TxA` = 事务 A；`TxB` = 事务 B；`AckPos` = 当前 `AcknowledgedThroughCommitPosition`）：

| # | 当前事实与状态 | 输入事件 | 身份与能力前提 | 必须持久化的事实 | 事务边界 | 转换后状态 `(Lifecycle, Outcome, Succeeded)` | 允许派发 | 需要检查 | 允许严格续聊 | 允许后续工具 | 非法转换失败行为 |
| --- | --- | --- | --- | --- | --- | --- | :---: | :---: | :---: | :---: | --- |
| T1 | 无记录 | `ToolDeclared` | `(Session, Run, InvocationId)` 唯一；`CallId`/`ToolName` 非空 | 声明事实 + `DisplayEntryId` | 轮次声明批 | `(Declared, Pending, null)` | 否 | 否 | 是（尾部未配对需回退） | 否（需先准备） | 重复 `InvocationId` → 拒绝 |
| T2 | `(Declared, Pending)` | `ToolPrepared` | 同 `InvocationId`/`CallId`/`ToolName`；`Capability` 非空 | 准备事实（能力、摘要、目标路径、策略） | 准备批（事务外） | `(Prepared, Pending, null)` | 否 | 否 | 是（不推断已执行/不自动派发） | 否 | 缺失、已终态或改名 → 拒绝 |
| T3 | `(Declared, Pending)` | `ToolPreparationFailed` | 同 `InvocationId`；`PreparationError` 非空 | `ToolKnownNotStarted` + 展示项 | 结算批 | `(Settled, KnownNotStarted, null)` | 否 | 否 | 是 | 准备失败整轮不执行 | 已进意图或已终态 → 拒绝 |
| T4 | `(Prepared, Pending)` | `ToolAuthorized(Allow)` | 同 `InvocationId`/`Capability` | 授权审计事实（不存可执行 grant） | 授权批（事务外） | `(Authorized, Pending, null)` | RO 可派发；SE 需先 TxA | 否 | 是（不复活授权/不自动派发） | 是 | 未准备、已终态或能力冲突 → 拒绝 |
| T5 | `(Prepared, Pending)` | `ToolAuthorized(Deny)` | 同 `InvocationId`；拒绝原因非空 | 授权拒绝审计 + `ToolKnownNotStarted` + 展示项 | 结算批 | `(Settled, KnownNotStarted, null)` | 否 | 否 | 是 | 同轮其余获批工具可继续 | 已进意图或已终态 → 拒绝 |
| T6 | `(Authorized\|Prepared, Pending)` | `ToolExecutionIntentCommitted` | `SE == true`（或特殊能力）；同身份与能力 | `ToolExecutionIntentCommitted` + 初始 `UnknownResult` + `PendingInspectionReason` + 完整协议边界（+ MCP 观察意图） | **事务 A（原子）** | `(IntentCommitted, UnknownResult, null)` | **是（TxA 确认后）** | **是** | 是（阻断非只读） | 当前调用派发中 | TxA 失败 → **禁止派发**；身份/能力不符或已终态 → 拒绝 |
| T7 | `(Declared\|Prepared\|Authorized, Pending)` | `ToolKnownNotStarted` | 明确 `NotStartedReason` 非空；未经过派发 | `ToolKnownNotStarted` + 原因 + 展示项 | 结算批 | `(Settled, KnownNotStarted, null)` | 否 | 否 | 是 | 按中止原因决定 | 原因为空或已有结果 → 拒绝 |
| T8 | `(IntentCommitted, UnknownResult)` | `ToolKnownNotStarted`（意图后派发前取消/拦截） | 确定未派发证据且 `NotStartedReason` 非空 | `ToolKnownNotStarted` + 清除本调用检查阻断 + 展示项（+ MCP 观察 `NotDispatched`） | **事务 B（原子）** | `(Settled, KnownNotStarted, null)` | 否 | 否（仅本调用） | 是 | 取消时剩余调用均结为 `KnownNotStarted` | 缺未启动原因或已有结果 → 拒绝 |
| T9 | `(IntentCommitted, UnknownResult)` [SE] 或 `(Authorized\|Prepared, Pending)` [RO] | `ToolConfirmedResult(Succeeded=true)` | `SE` 必须已过 TxA；`RO` 无需 TxA；`ExecutionIncomplete=false` 且无 `unknown` 补丁 | `ToolConfirmedResult` + 正文/补丁 + 展示项 + 审计（+ MCP 观察终态） | **事务 B（原子）** | `(Settled, ConfirmedResult, true)` | 否 | 否 | 是 | 是 | `SE` 或未知能力缺 TxA → 拒绝（`MissingExecutionIntent`） |
| T10 | 同 T9 | `ToolConfirmedResult(Succeeded=false)` | 同 T9；失败但结果明确（无不完整执行/未知补丁） | `ToolConfirmedResult(Succeeded=false)` + 错误/退出码 + 展示项 + 审计 | **事务 B（原子）** | `(Settled, ConfirmedResult, false)` | 否 | 否 | 是 | 是 | `SE` 缺 TxA 或含未知补丁标 Confirmed → 拒绝 |
| T11 | `(IntentCommitted, UnknownResult)` | `ToolUnknownResult`（执行不完整/中断/部分补丁未知/清理失败） | 已过 TxA；保留不完整原因或未知补丁列表 | `ToolUnknownResult` + 部分输出/补丁状态 + 保持阻断 + 展示项 + 审计 | **事务 B（原子）** | `(Settled, UnknownResult, false\|null)` | 否 | **是** | 是（阻断非只读） | **否（立即停止同轮后续派发，剩余结为 `KnownNotStarted`）** | 试图降级为 `ConfirmedResult` 或 `KnownNotStarted` → 拒绝 |
| T12 | `(Settled, X, S)` | 重复提交完全一致的同一 `CommitId` | 同 `CommitId`、归属与载荷 | 无（幂等返回原收据） | 幂等核对 | 不变 | 否 | 不变 | 不变 | 不变 | 不同 `CommitId` 重复写终态 → 拒绝 |
| T13 | `(Settled, X, S)` | 任何不同终态 / 降级 / 改名 / 改能力 / 旧快照回退 | — | 无（事务拒绝） | 拒绝 | `Corrupted` / 抛出冲突，不改既有投影 | 否 | 拒绝恢复 | **否** | **否** | 严格拒绝，禁止 last-write-wins |
| T14 | 含 `UnknownResult`（`CommitPos <= AckPos`） | `InspectionAcknowledged(AckPos)` | `1 <= AckPos <= CurrentCommitPosition` | `InspectionAcknowledged` 记录 | 独立控制事务 | 历史调用仍保持 `UnknownResult`；仅解除 `<= AckPos` 阻断 | 新回合非只读恢复允许 | 否（若无 `> AckPos` 未知项） | 是 | 是 | `AckPos <= 0` 或越界 → 拒绝 |
| T15 | 已确认（`AckPos`）后 | 新调用提交 `ToolExecutionIntentCommitted` 或 `ToolUnknownResult`（`CommitPos > AckPos`） | 新 `InvocationId` | 新意图/未知事实 | 事务 A / B | 新调用 `RequiresInspection = true`，会话重新阻断 | 再次阻断 | **是** | 是（阻断非只读） | 按 T6/T11 规则 | 不得沿用旧 `AckPos` 放行新未知调用 |

**核心语义细则**：
- **结构化授权**：审批结论使用结构化枚举（`NotRequired` / `PolicyAutoAllowed` / `ExplicitlyAllowed` / `ExplicitlyDenied`），严禁仅凭任意非空审批字符串放行已拒绝调用的事务 A 或作为 `KnownNotStarted` 依据。
- **`UnknownResult` 不可无证据降级**：事务 A 已提交而缺可信结算时必须保持 `UnknownResult` 与阻断，不得自动降级或重放。
- **`KnownNotStarted` 必须有确定依据**：不得仅因“无结果”、“异常”、“缺完成事件”或“用户取消”推断为 `KnownNotStarted`。
- **`ConfirmedResult` 与 `Succeeded` 独立**：明确业务失败（`Succeeded=false`）属于 `ConfirmedResult` 不阻断检查；反之，`ExecutionIncomplete=true` 或任意 `PatchChange.UnknownState` 即使有输出也必须保持 `UnknownResult` 并阻断检查。
- **终态冲突禁止 Last-Write-Wins**：不同 `CommitId` 重复终态、不同终态覆盖、旧快照回退/遗漏、`InvocationId`/`CallId`/工具名/能力冲突、副作用缺意图、孤立 `history` 终态均严格拒绝。

**检查确认及再次阻断（8 类必覆场景）**：
1. 单未知调用：绑定 `AckPos >= unknown.CommitPos`，解除阻断但保留 `UnknownResult`。
2. 多未知调用：单次确认覆盖所有 `CommitPos <= AckPos` 的未知调用。
3. 确认后重开：按 `AckPos` 计算未确认集合为空，不重复阻断。
4. 确认后新未知调用：新调用 `CommitPos > AckPos` 立即再次阻断（含显式 `InspectionAcknowledgedUtc=null` 伴随新 `PendingInspectionReason` 或新 Run 预读未知图片观察）。
5. 多轮确认：只追加且 `AckPos_2 > AckPos_1`，仅覆盖至最新 `AckPos_2`。
6. 旧确认重复读取：幂等回放或 `AckPos_old <= CurrentAckPos` 不扩展、不回退。
7. 顺序冲突：严禁用墙钟时间替代 `CommitPosition`；禁止确认声明覆盖尚未发生的提交。
8. 非法/越界位置：`AckPos <= 0`、`AckPos > LatestCommitPosition` 或 `AckPos < PreviousAckPos` 一律拒绝。

### 2.3 事务 A / B、多工具轮次与故障切点

#### 事务 A（派发前可靠提交）
- **适用对象**：所有非只读工具调用（含 `mcp.call` 与未知能力）及宿主 MCP 图片预读；只读工具不要求事务 A。
- **原子事实**：调用身份 `(SessionId, TurnId, RunId, InvocationId)` 与 `CallId`、工具名/能力/`SideEffects=true`、执行意图标记、初始 `UnknownResult`、`PendingInspectionReason`、最后完整协议边界（对应 `CompleteContextSnapshot()`：截断到 `ChatHistoryInvariants.LastCompleteBoundary`，不提前暴露未配对工具组、不补造 Run 终态），以及 MCP 图片调用的 `image-observation(Unknown)` 原子意图。
- **门禁硬约束**：事务 A 未获存储可靠确认前，**严禁派发工具**（外部执行次数为 `0`）；若事务 A 命中已有 `CommitId`（幂等重放）或调用已进 `IntentCommitted`/`Settled`，绝不重新派发。
- **协议完整边界与单活动 Run**：
  - 状态机维护已验证完整切点集合 `VerifiedCompleteProtocolBoundaries`（仅在 `System`、`User`、无工具 `Assistant` 或开放工具组全部 `Tool` 配齐时登记）；普通边界推进与事务 A 共用同一切点校验（禁止负数、回退、越界或落入工具组内部）。
  - 同一 Session 同一时刻最多一个活动 Run；禁止跨 Run 追加协议消息或仅凭 `RunId` 切换清除未配对协议尾部。
  - 仅在显式恢复（`SessionRecoveredEvent`）且目标等于最近已验证完整边界时脱离悬空活动 Run（不补造 Run 终态）并回退未配对协议尾部，同时完整保留旧 Run 事实、`UnknownResult` 与阻断；已结束/已脱离 Run 禁止再追加业务事件。

#### 事务外执行
- 等待用户审批、模型请求与网络 I/O、外部工具实际执行、权限版本复核、项目指令复查与派发前取消检查，均**必须在数据库事务外执行**。
- 数据库事务无法回滚外部副作用，系统不承诺对外部系统恰好执行一次，而是承诺**先有意图门禁、执行后可靠结算、未知时保守阻断且绝不自动重放**。

#### 事务 B（结果结算）
- **原子事实**：调用身份、终态类型与 `Succeeded`/`NotStartedReason`、执行完整性与逐文件 `PatchChanges[]`、当前投影更新、复用原 `DisplayEntryId` 的展示关联、脱敏审计、阻断变化、整轮配齐时的完整协议边界推进，以及 MCP 图片 `image-observation` 终态。
- **取消独立性**：工具返回结果后，事务 B 必须使用独立于运行取消的 `CancellationToken.None` 提交。
- **失败处理**：立即停止同轮后续派发（剩余结为 `KnownNotStarted`），报告 `PersistenceWarning` 且不向 UI 宣告已保存，绝不重放已执行工具；重开按已落盘事实恢复（事务 B 未生效则保留事务 A 的 `UnknownResult` 阻断）。

#### 多工具轮次与 Run 收尾（10 类场景）
1. **同轮多只读**：均无需事务 A，各自独立结算，整轮配齐后推进协议边界。
2. **同轮多副作用**：逐个经事务 A→执行→事务 B，任一失败/未知立即停止后续派发，剩余结为 `KnownNotStarted` 并补齐配对后推进边界。
3. **混合工具（只读 + 副作用）**：严格按各自 `Capability` 决定是否走事务 A。
4. **完成顺序 ≠ 声明顺序**：事件按实际完成顺序落盘，协议与 UI 按声明身份关联，不破坏协议配对。
5. **部分完成 + 未知 + 剩余未启动**：保留已完成 `ConfirmedResult`、未知 `UnknownResult` 阻断，剩余逐个结为 `KnownNotStarted` 并补齐协议消息。
6. **整轮取消**：派发前取消全部 `KnownNotStarted`；派发中取消保留当前调用真实状态，后续结为 `KnownNotStarted`。
7. **工具全结算后、协议提交前中断**：各调用终态保留、不重放；尾部未配对协议回退至上一完整边界。
8. **轮次提交后、Run 收尾前中断**：保留已推进的完整边界，Run 保持 `Status = null`（不补造终态）。
9. **Run 收尾重复提交**：同 `CommitId` 且等价 → 幂等；不同 `CommitId` 重复结束 → 拒绝。
10. **Run 收尾与既有终态矛盾**：禁止覆盖、降级、改名或遗漏既有工具终态，直接拒绝恢复。

#### 故障切点矩阵（F1～F13）

> 严格区分三类故障层次：**模拟中断**（进程存活、可执行受控 `finally`）、**真实进程终止（SIGKILL）**（无 `finally`，依赖事务边界与 OS 页缓存）与**真实断电**（涉设备写缓冲与元数据落盘，需在 R6 独立验证）。

| 切点 | 故障类型 | 可靠事实集合 | 外部执行次数 | 恢复状态 | 未确认集合 | 可续聊边界 | 继续当前 Run | 允许 DB 重试 | 允许重派工具 | 要求检查 |
| --- | --- | --- | :---: | --- | --- | --- | :---: | :---: | :---: | :---: |
| F1. 准备后中断 | 模拟取消 / 进程终止 | `Declared` + `Prepared` | 0 | 模拟取消→`KnownNotStarted`；进程终止→`Pending` | 空 | 上一完整边界（或补齐后当前边界） | 否 | 否 | 否 | 否 |
| F2. 审批后、TxA 前中断 | 模拟取消 / 进程终止 | `Prepared` + `Authorized` | 0 | 授权不复活；模拟取消→`KnownNotStarted`；进程终止→`Pending` | 空 | 上一完整边界 | 否 | 否 | 否 | 否 |
| F3. TxA 前拦截 | 守卫/指令/预算拦截 | `KnownNotStarted` | 0 | `KnownNotStarted` | 空 | 补齐未启动后推进 | 否 | 否 | 否 | 否 |
| F4. TxA 提交失败 | I/O 失败 / 空间满 | 无意图事实 | **0** | `KnownNotStarted` 或上一可靠前缀 | 空 | 上一完整边界 | **否** | 仅未毒化前幂等锁冲突 | **否** | 否 |
| F5. TxA 已落盘但响应丢失 | 确认丢失 / 进程终止 | **已含意图 + `UnknownResult`** | **0**（未获确认严禁派发） | `UnknownResult`（保守阻断） | `{inv}` | 上一完整边界 | **否（毒化停写）** | **重开按 `CommitId` 核对** | **否** | **是** |
| F6. TxA 后、派发前取消（D2） | 模拟取消 | TxA 意图 → TxB `KnownNotStarted` | **0** | `KnownNotStarted` | 空 | 补齐未启动后推进 | 否 | 否 | 否 | 否 |
| F7. 工具执行中中断 | 模拟取消 / 进程终止 | TxA 意图（或取消写 `UnknownResult`） | **1** | `UnknownResult` | `{inv}` | 上一完整边界（或补齐后） | 否 | 否 | **绝对禁止** | **是** |
| F8. 工具已返回、TxB 未提交 | 进程终止 / 断电 | 仅 TxA 意图（`UnknownResult`） | **1** | `UnknownResult` | `{inv}` | 上一完整边界 | 否 | 否 | **绝对禁止** | **是** |
| F9. TxB 提交失败 | I/O 失败 | 仅 TxA 意图（`UnknownResult`） | **1** | `UnknownResult`（重开后） | `{inv}` | 上一完整边界 | **否（停后续）** | 仅可证明未提交瞬态锁冲突 | **绝对禁止** | **是** |
| F10. TxB 已落盘但响应丢失 | 确认丢失 / 进程终止 | **已含 TxB 终态** | **1** | 重开按 `CommitId` 核对恢复实际终态 | 若 `ConfirmedResult` 则空，否则 `{inv}` | 按磁盘已提交前缀 | **否（毒化停写）** | **重开只读核对 `CommitId`** | **绝对禁止** | 视实际终态 |
| F11. 协议边界提交前/后中断 | 进程终止 | 前：仅有各调用终态；后：含完整协议消息与边界 | 1 | 前：回退未配对尾部、不重放；后：直接可续聊 | 视各调用终态 | 前：上一边界；后：新边界 | 否 | 否 | **绝对禁止** | 视未确认未知 |
| F12. Run 收尾前/后中断 | 进程终止 | 前：`Status=null`；后：含终态 | 1 | 前：保持未结束（不补造）；后：完整终态 | 视各调用终态 | 已提交完整边界 | 否 | 否 | **绝对禁止** | 视未确认未知 |
| F13. 检查确认提交前/后中断 | 进程终止 / I/O 失败 | 前：无确认；后：含 `InspectionAcknowledged` | 0 | 前：仍阻断；后：解除 `<= AckPos` 阻断，不改写 `UnknownResult` | 前：非空；后：空（若无新未知） | 不变 | 否 | 前失败可重试确认 | 否 | 前：**是**；后：否 |

---

<a id="3-sqlite-schema-v3正文共享与附件"></a>
## 3. SQLite Schema v3、正文共享与附件

### 3.1 Schema v3 架构决策与连接约束

1. **复用单业务库（v2 → v3）**：在既有 `session-store.db`（v1/v2 共 10 张组织与墓碑表）上通过单一原子迁移升级至 `schema_version = 3`，增量扩展 **19 张新表**（共 29 张表），**不修改、不 DROP 任何 v1/v2 表及其约束**。
2. **合并无独立生命周期对象**：`session_summary` 作为 `session` 同事务投影列；权限与审计事件归入 `session_control_event`；逐文件补丁归入 `tool_patch_file`。
3. **零累计复制**：`session_run` 严禁保存累计 `tool_calls` 数组；每次工具推进仅追加 1 行 `tool_call_event` 并同事务更新 `tool_call` 当前投影与 `row_version`。
4. **连接与耐久性强制要求**：沿用 `SessionSqlite`（`Pooling=false`、Windows `win32-longpath` VFS）、`PRAGMA foreign_keys = ON`、`PRAGMA journal_mode = WAL`、`PRAGMA synchronous = FULL`、`PRAGMA busy_timeout = 5000`。（R2-D 隔离 v3 写连接另设并核验每连接 `wal_autocheckpoint = 8192` 页以减少提交内同步检查点尾尖峰；不改变上述四项冻结持久性设置，见 R2-D 报告 §2.1。）
5. **列表缓存隔离**：`session-index.db` 继续作为可重建派生列表缓存保留，禁止写入唯一业务事实。

### 3.2 v3 新增 19 张表清单与权威边界

| 表名 | 职责 | 权威 / 投影 |
| --- | --- | --- |
| `content_blob` | 会话内同源可复用正文（UTF-8 原文、字节长、SHA-256、`source_scope`、`source_owner_id`，外键归属 `session`） | **权威事实**（只追加） |
| `session` | 会话身份、执行根、初始模型、当前提交上界、完整协议边界、当前确认上界、标题与轻量摘要投影 | 身份与边界为**权威**；标题/计数为**同事务投影** |
| `commit_batch` | 提交批次账本：`commit_id` 幂等键、单调 `commit_position`、`payload_sha256`、来源映射 | **权威事实**（只追加） |
| `batch_event_slot` | 统一批内事件槽：PK `(session_id, commit_position, event_index)`、`UNIQUE(session_id, event_id)`、`event_table` 绑定与 `event_index < event_count` 触发器 | **权威事实**（只追加） |
| `session_image_input` | 会话图片输入事实根：PK `(session_id, input_id)`，作为 turn/message/timeline/attachment 统一外键目标 | **权威事实**（只追加） |
| `session_turn` | 用户回合身份、顺序、用户原文引用、可选图片输入引用 | **权威事实**（只追加） |
| `session_run` | Run 生命周期、起止状态、模型选择版本、最终回复引用、预算与错误（**不含工具数组**） | **权威事实**（终态只写一次） |
| `protocol_message` | 规范化协议消息头：`message_id`、`protocol_index`、角色、工具调用 ID、图片输入引用、完整边界归属 | **权威事实**（仅允许显式恢复回退未配对尾部） |
| `protocol_message_part` | 消息内有序分段：正文引用、`textItems`（含 `phase`/`protocol_message_id`）、推理文本、`opaque` 载荷与 `opaque_sha256`、工具参数引用 | **权威事实**（只追加） |
| `tool_call` | 工具调用当前投影：PK `(session_id, run_id, invocation_id)`、协议 `call_id`、声明序、`capability`、`side_effects`、五维状态、`display_entry_id`、`row_version` | **同事务当前投影**（可由 `tool_call_event` 重建校验） |
| `tool_call_event` | 工具调用不可变增量事件流：声明、准备、授权、事务 A 意图、未启动、确认结果、未知结果 | **权威事实**（只追加） |
| `tool_patch_file` | `apply_patch` / 补丁工具逐文件结果：路径、操作、diff 引用、`confirmed`/`unknown` 状态 | **权威事实**（随事务 B） |
| `inspection_acknowledgement` | 检查确认不可变记录：`acknowledgement_id`、`acknowledged_through_commit_position`、`acknowledged_utc` | **权威事实**（只追加） |
| `model_request` | 单次可观测模型请求（主请求/摘要/辅助视觉/子任务/重试）：起止时间、模型、协议、原始 usage、可信度与预算估算分列 | **权威事实**（只追加） |
| `context_checkpoint` | 上下文压缩检查点：`checkpoint_id`、连续序号、`[fold_start, fold_end)`、摘要引用、适用模型版本、有效/失效状态 | **权威事实**（只追加） |
| `context_checkpoint_retained_span` | 检查点保留原话引用：`message_id`、`protocol_index`、截取单位（`utf16_code_unit`/`utf8_byte`）、起止偏移与原文 SHA-256 | **权威事实**（随检查点） |
| `timeline_entry` | 主时间线与长 Run 窗口定位表：`display_entry_id`、首次位置 `(first_commit_position, first_event_index)`、`last_settled_commit_position`、`row_version`、种类、摘要、正文引用及不可派生字段 | 不可派生展示事实为**权威**；其余为**同事务投影** |
| `session_attachment` | 会话级外部图片原件元数据：`input_id`、`attachment_id`、相对路径、MIME、`byte_length`、`sha256`、状态（`active`/`missing`/`deleted`） | **权威事实** |
| `session_control_event` | 会话级版本化控制与审计事实：模型/权限选择、权限迁移、项目指令、补充输入、工作项、图片观察、脱敏审计与授权审计 | **权威事实**（只追加） |

### 3.3 核心身份持久化、外键、索引与约束分工

- **核心身份持久化**：
  - `protocol_message`：PK `(session_id, message_id)` + `UNIQUE(session_id, protocol_index)` + `CHECK(protocol_index >= 0)`；旧 JSONL 确定性派生 `"{sessionId}:msg:{protocolIndex:D10}"`。
  - `commit_batch`：PK `(session_id, commit_position)` + `UNIQUE(session_id, commit_id)` + `CHECK(commit_position >= 1)`。
  - `tool_call`：PK `(session_id, run_id, invocation_id)`；`call_id` 非空不设全局 UNIQUE；O2-1 双侧缺失保留 `legacy_missing_invocation_id = 1` + 确定性占位键 `legacy-call:{call_id}`（`invocation_id_is_synthetic = 1`），读出还原 `InvocationId = null`。
  - `timeline_entry`：PK `(session_id, display_entry_id)` + `UNIQUE(session_id, first_commit_position, first_event_index)`；工具结算仅更新 `last_settled_commit_position` 与 `row_version`。
  - `inspection_acknowledgement`：PK `(session_id, acknowledgement_id)` + FK `(session_id, acknowledged_through_commit_position)` → `commit_batch`。
- **跨层外键与墓碑删除**：`session_turn` → `session`、`session_run` → `session_turn`、`tool_call` → `session_run`、`tool_call_event` → `tool_call` + `commit_batch`、`timeline_entry` → `session_turn` + 可空复合 FK `session_run`；**全部使用 `ON DELETE RESTRICT`（禁止 `ON DELETE CASCADE`）**；永久删除遵循 `session_tombstone` 两阶段协议（`pending` → 持锁清理原件与业务行 → `deleted` 永久保留），触发器 `trg_session_reject_tombstoned_insert` 与 `trg_commit_batch_reject_tombstoned_insert` 彻底阻断复活与续写。
- **必需索引（8 个）**（正文列 `content_blob.body_text` 绝不进入覆盖索引）：
  - `ix_timeline_session_pos` ON `timeline_entry(session_id, first_commit_position, first_event_index)`
  - `ix_timeline_session_run_pos` ON `timeline_entry(session_id, run_id, first_commit_position, first_event_index) WHERE run_id IS NOT NULL`
  - `ux_timeline_tool_invocation` ON `timeline_entry(session_id, run_id, invocation_id) WHERE invocation_id IS NOT NULL`
  - `ix_protocol_message_session_idx` ON `protocol_message(session_id, protocol_index)`
  - `ix_tool_call_unsettled_unknown` ON `tool_call(session_id, outcome, last_outcome_commit_position) WHERE side_effects = 1 AND outcome = 'UnknownResult'`
  - `ix_model_request_ended` ON `model_request(ended_utc, request_id)` 与 `ix_model_request_session` ON `model_request(session_id, started_utc, request_id)`
  - `ix_session_activity_keyset` ON `session(last_activity_utc DESC, session_id ASC)`：会话列表有界键集翻页支撑索引。设计动机是使按 `(last_activity_utc DESC, session_id ASC)` 排序的会话列表首页与深页键集范围查询直接通过索引范围定位并借索引顺序输出，消除主表全表扫描、同时间戳并列组从头过滤与临时 B-Tree 排序，不在索引中包含任何正文列。
- **SQL vs 事务/应用层约束分工**：
  - **SQL `CHECK` / `PK` / `UNIQUE` / `FK`**：32 位 hex ID、64 位 hex SHA-256、枚举域、跨层归属、`tool_call` ↔ `timeline_entry` 四列复合外键 `(session_id, run_id, invocation_id, display_entry_id)` 一致性。
  - **SQL Triggers（20 个）**：禁止对只追加表执行 `UPDATE`；禁止改写全主键、不可变身份与事件槽绑定；强制五类权威事件表与 `batch_event_slot` 四列外键/表类型/`event_id` 精确 1:1 匹配；阻断墓碑会话插入与提交。
  - **事务层（`BEGIN IMMEDIATE` 内）**：先查墓碑与 `(session_id, commit_id)`；对**新提交与幂等重放**均在同事务内执行 `batch_event_slot` 连续性（`0..event_count-1`）及槽位与五类权威事件表的**双向 1:1 完整性核对**（① 每个槽位在目标权威表中精确匹配 1 行，支持单批多条 `protocol_message`；② 五类权威表在该批次内无任何未登记槽位的额外事实行）；`CommitId` 幂等重放经 `payload_sha256` 校验等价后直接返回原收据且**不重复执行 `writeEvents` 回调**，载荷或归属冲突一律拒绝；正式提交入口 `CommitBatchIdempotently` 在新提交与幂等重放中均严禁接受 `session_lifecycle` 占位槽（仅限测试准备辅助 `SeedTestLifecycleBatch` 及其自身重放使用）；同时校验 `CommitPosition` 连续性、单活动 Run、五维状态机与完整协议边界切点。
  - **应用层**：外部附件文件存在性、无重解析点、魔数、字节长与 SHA-256 核验。

### 3.4 正文共享与外部附件归属

#### 正文共享四条硬约束
1. **允许同源复用**：同一 `(session_id, source_scope, source_owner_id)` 内，协议与展示表达同一正文且 UTF-8 字节完全一致时共享 `content_id`。
2. **禁止跨域按字符串合并**：严禁仅凭文本或 SHA-256 相等跨调用、跨会话、跨权限域或跨语义角色合并。
3. **保留全部原始差异**：严格区分 `NULL`、`""` 与空白；保留原始换行（`\r\n`/`\n`）与字节；保留 R0 基线 3 条未启动调用的协议说明（`tool_protocol_result`）与 UI 空结果（`NULL`）差异。
4. **单向保真边界**：严禁从 Markdown 渲染稿、截断预览或脱敏 `audit` 摘要反推模型协议输入。

#### 十一类正文来源矩阵

| 正文类型 | `source_scope` | 归属所有者 `source_owner_id` | 共享与隔离边界 |
| --- | --- | --- | --- |
| 用户原始输入 | `user_input` | `turn_id` 或 `amendment_id` | 同回合协议 `User` 与 `timeline_entry(user)` 可共享 |
| Assistant `process` / `final` 正文 | `assistant_text` | `(run_id, message_id, part_index)` | 同分段协议 `TextItem` 与展示行可共享，保留 `phase` |
| Assistant 可读思考 | `assistant_reasoning` | `(run_id, message_id, part_index)` | 同分段可读推理与折叠思考可共享，与 `opaque` 隔离 |
| 协议专用项 / `opaque` | `protocol_opaque` | `(run_id, message_id, part_index)` | **仅限协议恢复（禁止共享给 UI/审计）**，带 `opaque_sha256` |
| 工具参数原始 JSON | `tool_arguments` | `(run_id, invocation_id)` | 同调用协议声明、工具事实与展示卡可共享 |
| 模型可见工具结果 | `tool_protocol_result` | `(run_id, invocation_id)` | 仅当与同调用 UI 结果字节完全一致时共享 |
| UI 工具结果 | `tool_ui_result` | `(run_id, invocation_id)` | 同上，否则独立保存或 `NULL` |
| 结构化 `stdout` / `stderr` | `tool_stdout` / `tool_stderr` | `(run_id, invocation_id)` | 仅该调用展示与详情读取 |
| Patch 逐文件 diff | `tool_patch_diff` | `(run_id, invocation_id, file_index)` | 独立绑定逐文件 `confirmed`/`unknown` 状态 |
| 审计摘要 | `audit_summary` | `(run_id, audit_event_id)` | **仅限审计（禁止共享给协议/原文）** |
| 压缩检查点摘要 | `compaction_summary` | `checkpoint_id` | 仅该检查点（`retained_span` 直接引用原消息，不复制原文） |

#### 不可由协议推导的展示事实（必须独立持久化）
1. 首次展示位置 `(first_commit_position, first_event_index)` 与 `display_entry_id`。
2. `process` vs `final` 的明确展示分类。
3. 未启动调用的空 UI 结果及 `not_started_reason`、`preparation_error`、`approval`、`execution_policy`、`summary`、`target_paths`、脱敏 MCP 元数据。
4. 工具结构化 `stdout`/`stderr`、`exit_code`、`timed_out`、`output_truncated`/`output_incomplete`/`output_warning`。
5. `apply_patch` 逐文件 `path`/`operation`/`diff` 与 `confirmed`/`unknown` 状态。
6. 纯展示历史项（如 `project-instructions` `rules-applied`）及图片输入关联 `display_entry_id`。

#### 附件归属与一致性（冻结选型）
- **外部不可变文件**：图片原件不入 SQLite BLOB，在 `session_attachment` 保存元数据；新内容权威模式下存放于隔离目录 `<store>/content-v2/images/<sessionId>/<attachmentId>.original`（与旧 `<store>/<sessionId>.images/` 物理分离）。
- **写入与回滚**：先 `.pending` → `WriteThrough` → 原子重命名 `.original`，再在 SQLite 事务内提交 `session_attachment` + `user-input`；DB 事务失败则回滚删除本次新建原件；落盘后提交前崩溃产生的孤立文件不得自动暴露给会话，仅持 store 租约且无活动写者时显式回收。
- **读取与缺失**：校验存在性、无重解析点、`byte_length`、魔数与 SHA-256；缺失或损坏返回 `AttachmentMissingOrDamaged`，不静默跳过，不阻断同会话纯文本只读浏览，严格续聊需该图时显式失败。
- **图片观察（`image-observation`）**：输出有界（`<= 4096` 字符），直接随 `session_control_event` 落库，保留对原图 `(input_id, attachment_id, sha256)` 的引用。

---

<a id="4-查询窗口游标与行版本一致性"></a>
## 4. 查询窗口、游标与行版本一致性

### 4.1 强类型游标（`TimelineCursor`）

游标为不透明逻辑令牌（禁止暴露或解析物理文件偏移），必须绑定 9 个字段：
`StoreIdentity`、`SessionId`、`SelectionGeneration`、`StoreEpoch`（正 `long`，迁移/恢复/重建时递增）、`SnapshotUpperCommitPosition`、`Scope`（`MainTimeline` \| `RunInternal(RunId)`）、`AnchorPosition = (CommitPosition, EventIndex)`、`AnchorDisplayEntryId`、`AnchorRowVersion`。

### 4.2 七类读取契约

| 操作 | 端点语义 | 顺序 | 预算与复杂度边界 |
| --- | --- | --- | --- |
| `SelectTail`（选择会话尾窗） | `pos <= SnapshotUpperCommitPosition`，含尾行 | 始终正序 | 返回元数据、最新状态、快照上界与有界尾窗；**不触发全正文物化或严格续聊恢复** |
| `ReadEarlier(cursor)` | 严格排除 `AnchorPosition`（`pos < Anchor`） | 始终正序 | 受 `maxItems` 与统一 UTF-8 `maxBodyBytes` 双重预算约束；单条超 `maxBodyBytes` 时返回可定位占位行（`BodyText = null` 且 `IsBodyOmittedDueToBudget = true`，与真实缺失 `null` 区分）并记入 `OversizedItems(DisplayEntryId, ActualUtf8Bytes, BudgetBytes)` 以保证游标前进；空时 `HasEarlier = false` |
| `ReadLater(cursor)` | 严格排除 `AnchorPosition`（`Anchor < pos <= SnapshotUpper`） | 始终正序 | 同上；空时 `HasLater = false` |
| `ReadAroundKey(scope, displayEntryId, ...)` | 包含目标键，以目标行为中心向两侧**严格连续**扩展 | 始终正序 | 遵守统一 UTF-8 `maxBodyBytes`：绝不突破总预算，绝不跳过中间普通行制造窗口内部缺口，范围内超限单项按 `IsBodyOmittedDueToBudget = true` + `OversizedItems` 处理；目标缺失、已删除、`snapshotUpper` 越界或 `selectionGeneration` 过期一律抛出 `StorageContractException(StaleOrInvalidCursor)` |
| `ReadRunWindow` / `DescribeRunSegments` | 仅限该 `RunId`，支持 `Tail`/`Earlier`/`Later`/`AroundKey` 及轻量分段 `RunSegmentDescriptor` | 始终正序 | 覆盖范围与主时间线完全独立；按分段位置键直达，禁止逐页扫描 |
| `ReadBodiesBatch(ids, maxSingleItemBytes)` | 精确按 ID 批量读取 | 对齐请求或正序 | 单条超限隔离至 `OversizedItems(DisplayEntryId, ActualUtf8Bytes, BudgetBytes)`，**不阻断同批其余行**；超限项经 `ReadItemBodySlice(displayEntryId, charOffset, maxChars)` 受限切片读取（禁止从 UTF-16 低代理项起切，代理对边界要求 `maxChars >= 2` 以保证前向推进） |
| `ReadTurnCopy(turnId, runId, throughPosition, ...)` | 目标 `RunId`（缺时回退 `TurnId`）内 `FirstPosition <= throughPosition` 可见 `process`/`final`，按 `DisplayEntryId` 去重合并 `UnflushedReplySegment` | 按首次展示位置正序 | 不依赖 UI 挂载；排除纯思考（空白正文 `process`）与工具；取消返回 `null`；超 8 MiB（`MaxTurnCopyBytes`）抛出 `StorageContractException(BudgetExceeded)`，**剪贴板保持不变由上层 Desktop UI 调用方负责** |

- **SQLite 复杂度**：尾部、前后邻接、围绕键与长 Run 分段定位均须命中 `ix_timeline_session_pos` / `ix_timeline_session_run_pos`（`O(log N + K)`），禁止全表扫描或 `OFFSET` 深页扫描。

### 4.3 原地可变记录的行版本一致性协议

工具项首次声明固定 `FirstPosition`，后续在更高 `CommitPosition` 原地结算更新。冻结协议如下：
1. **单调版本**：每条 `timeline_entry` 与 `tool_call` 维护 `LastSettledCommitPosition` 与单调递增 `RowVersion`（初始 `1`，每次结算 `+1`）；同位置同内容幂等重放不递增 `RowVersion`，同位置冲突或终态降级抛出 `TerminalStateConflict`。
2. **跨快照结算披露与重定位**：若窗口读取到 `LastSettledCommitPosition > SnapshotUpperCommitPosition`，`TimelineWindowResult` 如实返回当前 `RowVersion` 与 `LastSettledCommitPosition` 并置位 `ContainsPostSnapshotSettlements = true` 及 `PostSnapshotSettledEntryIds`；若 `requireStrictRowVersion = true` 且 `cursor.AnchorRowVersion` 不匹配，抛出 `StorageContractException(StaleOrInvalidCursor)`，由调用方按稳定 `DisplayEntryId` 经 `ReadAroundKey` 重定位。
3. **历史补读 vs 实时增量合并（`ReconcileEntry`）**：假定外层已绑定同一 Store/Session，合并前校验完整不可变归属（`DisplayEntryId`、`FirstPosition`、`Kind`、`TurnId`、`RunId`、`InvocationId`，不符抛 `ConflictingToolIdentity`）；拒绝 `RowVersion` 与 `LastSettledCommitPosition` 方向矛盾的记录（抛 `TerminalStateConflict`）；严格以较高 `RowVersion` 胜出，禁止更高版本降级或翻转已确认终态（`ConfirmedResult` / `KnownNotStarted`），且绝不用旧版本正文回填新版本行；**同版本且同 `LastSettledCommitPosition`** 下校验 `ToolOutcome` 与 `Summary` 一致，区分 `IsBodyOmittedDueToBudget`（预算省略）与真实 `null`（缺失），**双向保留已加载正文**（已加载覆盖预算省略），若双方均为已加载正文但内容不同则抛 `TerminalStateConflict`。历史补读不消费实时流。
4. **旧游标拒绝条件**：`StoreIdentity` / `SessionId` / `StoreEpoch` / `SelectionGeneration` 不匹配、会话命中 `session_tombstone`、`SnapshotUpperCommitPosition > CurrentStoreCommitPosition`、`AnchorPosition` 超出上界或与行不符、锚定行跨 Run 作用域或已不存在时，一律抛出 `StorageContractException(StaleOrInvalidCursor)`。

---

<a id="5-版本备份切换错误分类与旧客户端保护"></a>
## 5. 版本、备份切换、错误分类与旧客户端保护

### 5.1 独立版本、标记与状态转换矩阵

| 概念 | 位置 | 值 / 约束 |
| --- | --- | --- |
| `StoreIdentity` | `store_meta('store_identity')` + 外部标记 | 32 位小写 hex，防替换/冒充 |
| `SqliteSchemaVersion` | `store_meta('schema_version')` | 当前生产 `2`，目标 `3` |
| `SessionContentFormatVersion` | `store_meta('content_format_version')` | 目标 `1`（独立于 DDL 版本） |
| `OrganizationMigrationState` / `Id` | `session-store-migration.json`（v1/v2）+ `store_meta('migration_id')` | v1 为生产现行（三批次 `switched` + `sourceFingerprint`）；v2 保留 v1 全量事实并新增 `upgradedForContentMigrationId` 与 `upgradedUtcMs`（S7 强制 v2 阻断 G1，S2 禁止 v2） |
| `ContentMigrationState` / `Id` | `session-content-authority.json`（`tinyharness.session-content-authority/1`）+ `store_meta('content_migration_id')` | 与 `OrganizationMigrationId` 独立，分别交叉核对，不要求相等 |
| `DbInternalCutoverState` | `store_meta('content_cutover_state')` | `None` / `Importing` / `Switching` / `Completed` |
| `BackupFormatVersion` | `backup-manifest.json`（`tinyharness.session-store-backup/2`） | 区分 `OrganizationOnly`（S2）、`AuthoritativeRestorable`（S7）与 `FaultPreservationSnapshot`（S3～S5） |

> 严禁仅凭 `session-store.db` 存在、`schema_version == 3` 或组织迁移完成推断正文已迁入；新协议 JSON 标记统一严格 UTF-8、camelCase、禁止未知/重复字段与错误类型（NativeAOT 源生成序列化）。

| 状态组合 | Org 标记 | Content 外部标记 | DB 内部态 | 正常读 | 正常写 | 显式迁移/续作 | 备份用途 | 回退旧源 |
| --- | --- | --- | --- | :---: | :---: | :---: | --- | --- |
| **S1. 纯旧格式** | 缺失 | 缺失 | 无库 | 旧路径 | 旧路径 | 先组织后正文 | — | — |
| **S2. 组织已迁、正文仍在 JSONL** | `Completed`(v1) | 缺失 | `None`(v2/v3) | 组织库 + JSONL | 组织库 + JSONL | 显式正文导入 | 仅 `OrganizationOnly`（不含旧 JSONL/图片，禁作完整会话恢复） | 组织不可回退 |
| **S3. 正文导入中** | `Completed`(v1) | `Importing` | `None`(启动切点)/`Importing` | **拒绝** | **拒绝** | 断点续作 | 仅 `FaultPreservationSnapshot`（禁作正常权威恢复） | 切换前且旧源未变可撤销 |
| **S4. 切换进行中** | `Completed`(v1) | `Switching` | `Importing`/`Switching` | **拒绝** | **拒绝** | 复核完成切换 | 仅 `FaultPreservationSnapshot` | 核验无新写可撤销 |
| **S5. 库已完成、外标未完成（C3）** | `Completed`(v1/v2) | `Switching` | `Completed` | **拒绝** | **拒绝** | 补写匹配外标 | 仅 `FaultPreservationSnapshot` | 需显式核验 |
| **S6. 外标已完成、库未完成/缺失（C4）** | `Completed` | `Completed` | `!= Completed`/丢库 | **拒绝** | **拒绝** | **禁重导旧源** | **仅限匹配权威备份恢复** | 需独立旧备份与授权 |
| **S7. 正常新权威（已切换）** | `Completed`(v2) | `Completed` | `Completed` | **仅新库** | **仅新库** | 已完成 | `AuthoritativeRestorable` | **无论 `PostCutoverWriteCount` 为何值**，禁直接撤销；须先完整备份新库并在明确授权下经旧备份回退 |
| **S8. 已切换但旧源漂移** | `Completed`(v2) | `Completed` | `Completed` | 读新库 + **报警** | 阻断（禁合并/双写） | 拒绝覆盖 | 允许 | 人工介入 |
| **S9. 损坏 / 身份不符 / 未知版本 / 无外标仅库 Importing** | 任意 | `Damaged`/不符/未知/缺失 | 任意 | **拒绝** | **拒绝** | **拒绝** | 仅诊断 | 拒绝自动回退 |

R5-A 只读诊断区分缺失和损坏。S2 遇 `pending` 墓碑或 `.pending-session-deletions/` 残留即阻断，不清理、不复活；`deleted` 会话列入排除集，跳过导入并对账。S1 由 R5-B 预保全，R5-C 编排组织迁移后重新核验 S2。

隔离预检发现 `session-store-restore-recovery.json` 立即阻断，保留原文件，不执行自动恢复。R5-A 安全句柄保护当前仅支持 Windows，逐级固定目录、拒绝重解析点，读取前核对文件身份与最终路径，数据库保护句柄保持到最终证据复核和权威判定完成。其他平台保守拒绝预检（`UnsupportedVersion`），不降级为仅检查路径。缺锁禁止迁移推进，S8 仍可只读新库并报警。诊断仅输出分类与数值原码，不输出异常链。

单份组织或正文标记最多 4 MiB（含 BOM），旧根快照最多 16,384 项（含目录），超限报 `BudgetExceeded`。正文标记 `Completed` 必含 `legacyRootSnapshot.legacyFileFingerprints`，以相对路径（分隔符 `/`）映射小写 SHA-256，图片目录键以 `/` 结尾、值为 `directory`。递归监测旧 JSON、日志和图片，排除权威标记、归档、`content-v2/` 和 `attachments/`。拒绝重解析点。S8 仅允许新库只读并报警，禁止写入。

**数据库与外部标记故障切点（C1～C5）**：
- **C1**：写外标 `Switching` 失败（DB=`Importing`, 标=`Importing`）→ 停在 S3，可续作或撤销。
- **C2**：外标已写 `Switching`、DB 未提交 `Completed` → 停在 S4 阻断生产，重跑迁移复核源指纹后推进。
- **C3**：DB 已提交 `Completed`、外标仍 `Switching` → 停在 S5 阻断生产，核对身份后补写外标 `Completed`。
- **C4**：外标 `Completed`、DB 缺失/替换/非 `Completed` → 进入 S6/S9，禁重导旧 JSONL，仅允许匹配权威备份恢复。
- **C5**：切换后有新写入要求回退 → 严禁删标记回退；先完整备份新库并披露丢失范围，仅在单独授权下经迁移前旧格式备份恢复。

> 切点续作、备份用途与撤销条件见 [§11 R5 隔离演练验收结论与运维边界](#r5-decisions)。

### 5.2 完整备份 v2 与可分享导出边界

- R5-B 的 `SessionContentBackupV2` 与生产备份 v1 分离。S1 旧文件预保全另设 SHA-256 清单，登记相对路径、类型、长度、SHA-256 与源指纹，拒绝越界、重名、缺件。`store_epoch` 使用正 `long` 的规范十进制文本（无符号、空白或前导零），v2 禁用，未持久化代次的隔离样本允许缺省。恢复时持久化高于备份及当前库代次的新值，溢出阻断，旧游标失效。
- **完整备份必含内容**：① 经 SQLite **在线备份 API**（`SqliteConnection.BackupDatabase`）生成的 `session-store.db`（覆盖 WAL，禁直接复制活动主库）；② 全部活跃 `attachments/<sid>/<aid>.original`；③ 标记快照副本；④ `backup-manifest.json`（含 `BackupKind`、独立迁移 ID、标记与库 SHA-256、附件清单）。
- **分类校验与隔离验证**：默认恢复入口 `VerifyForRestore` **仅接受 `AuthoritativeRestorable`（S7）**，按实际库与标记重判（即使篡改清单 `BackupKind` 也拒绝 S2/S3～S5）；S2/S3～S5 须经显式 `VerifyForPurpose` 核验且迁移前仍须独立保全旧 JSONL 与旧 `.images/`。备份后必须在隔离目录核验 `integrity_check`、`foreign_key_check`、身份版本与全部附件 SHA-256。
- **恢复前提与长路径**：持租约、停读写、先保全 `pre-restore-<unixms>` 并隔离旧 `-wal`/`-shm`；路径预算计入最长临时后缀与 `win32-longpath` 前缀；永不自动删除原始旧文件或用户备份，仅清理可重建的 `session-index.db`。
- **完整备份 vs 可分享导出**：完整备份含原文与 `opaque` 不可脱敏，仅用于受信任灾难恢复；可分享导出必须走 [持久化设计 §4.4](session-persistence-design.md#44-按用途和出口处理脱敏) 脱敏出口并排除 `opaque`，明确标注不可用于严格续聊或业务库恢复。

### 5.3 17 类存储错误分类与决策矩阵

| 错误类别 | 典型底层原因 | 允许重试 | 允许继续读 | 允许继续写 | 强制动作 |
| --- | --- | :---: | :---: | :---: | --- |
| `LockConflictOrBusy` | `SQLITE_BUSY`/`SQLITE_LOCKED`/文件锁冲突 | 有界（同 `CommitId` 且未进不确定态） | 视锁释放 | 仅幂等重试 | 耗尽上报，不关锁 |
| `ReadOnly` | `SQLITE_READONLY`/只读卷 | 否 | 是（若一致） | **否** | 上报只读介质 |
| `DiskFull` | `SQLITE_FULL`/`ERROR_DISK_FULL` | 否 | 是（若未损） | **否** | writer 停写并上报 |
| `PathTooLong` | `PathTooLongException`/超路径预算 | 否 | 否（该路径） | **否** | 上报（含临时后缀预算） |
| `AccessDenied` | `SQLITE_PERM`/`SQLITE_AUTH`/权限不足 | 否 | 否 | **否** | 上报权限不足 |
| `IoFailure` | `SQLITE_IOERR`/`SQLITE_CANTOPEN`/`IOException` | 读可显式重试；写否 | 视状态 | **否** | 写失败转 `UncertainCommitOutcome` |
| `BudgetExceeded` | 整轮复制超 8 MiB / 页或单项超预算 | 否 | 是 | 是 | 返回明确超限或分段切片，不归为 I/O |
| `DataCorruption` | `SQLITE_CORRUPT`/外键残缺/投影事件矛盾 | **否** | **否** | **否** | 显式检查与备份恢复，禁清空建空库 |
| `UnsupportedVersion` | `schema_version > 3`/未知格式或标记版本 | **否** | **否** | **否** | 提示升级，禁降级改写 |
| `IdentityOrOwnershipConflict` | `StoreIdentity`/归属/`CommitId` 冲突/`SQLITE_CONSTRAINT` | **否** | 视范围 | **否** | 拒绝冲突写入 |
| `InconsistentMigrationState` | 切点 C2～C4 / S6 / S9 / 内外标记矛盾 | **否** | **否** | **否** | 显式续作或备份恢复，禁退旧源 |
| `AttachmentMissingOrDamaged` | 原图缺失/大小/魔数/SHA-256 失配 | **否** | 纯文本可读；含图续聊**否** | 不覆盖原引用 | 显式报告，不静默跳过 |
| `StaleOrInvalidCursor` | 游标代次/身份/`StoreEpoch`/行版本过期/已删除 | 否（原游标） | 是（重建游标） | — | 按稳定键重定位或放弃已删会话 |
| `UncertainCommitOutcome` | 提交超时/I/O 中断/响应丢失 | **禁盲目重提** | 仅只读核对 | **否（毒化停写）** | 重开按 `CommitId` 核对，绝不重放外部工具 |
| `CancelledBeforeExecution` | 调用前已取消 | 调用方决定 | 是 | 是 | 正常返回取消，不毒化 writer |
| `CancelledDuringExecution` | SQL/I/O 中途取消 | **禁假定已回滚** | 仅只读核对 | **否（先核对）** | 按 `UncertainCommitOutcome` 先核对 `CommitId` |
| `CancelledAfterCommit` | 提交成功后返回前取消 | 不重试（已生效） | 是 | 是 | 返回已提交事实，不误报回滚 |

> **全局禁令**：所有错误路径禁止静默降级、回退旧 JSONL、清空业务库重建、关闭锁或降低 `synchronous=FULL`；必须保留原始错误码与上下文（不含凭据）。

### 5.4 旧客户端误写保护方案（G0 / G1 多层防护）

- **威胁模型**：**G1**（当前组织迁移感知客户端，仅认 `schema_version <= 2` 与 `migration/1`，若仍留 `migration/1` + live `.session.jsonl` 可能绕过业务库直接追加旧日志）；**G0**（更早期客户端，完全不认新标记与业务库，直接读写 `.session.jsonl` / `.images/` / 旧 JSON）。
- **四项协同机制**：
  1. **传统锁预检（G0 + G1）**：迁移预检除 `session-store-migration.lock` 外，逐个独占探测 `<store>/<sessionId>.lock`；R5-A 仅打开已有锁，缺失或占用均阻断推进，不创建、不证明持续独占或可写。切换前复核全部旧源指纹。R5-D 删除须联动统一租约和传统会话锁。
  2. **协议阻断 G1**：库升至 `schema_version = 3`（G1 `SessionStoreDatabase` 判 `Unsupported`）且切换完成将 `session-store-migration.json` 升至 `tinyharness.session-store-migration/2`（G1 `SessionStoreAuthority` 判 `Blocked`，`SessionStoreWriter` 写前即拒）。
  3. **物理路径隔离（G0 + G1）**：已迁移 `.session.jsonl` 移至 `<store>/.legacy-jsonl-archive/<migrationId>/`（保留不删）；新图片原件存 `<store>/content-v2/images/<sid>/<aid>.original`，旧图片目录归档至 `.legacy-jsonl-archive/<migrationId>/images/`。
  4. **旧根漂移检测（发现 G0 重建）**：切换完成时在 `session-content-authority.json` 记录 `LegacyRootSnapshot`；后续打开/核对扫描旧根模式，发现 G0 重建 `.session.jsonl` / `.images` / 旧 JSON 即报 `LegacySourceModifiedAfterCutover`（S8），**绝不合并、双写或自动删除**。

---

<a id="6-旧-jsonl-兼容与转换规则"></a>
## 6. 旧 JSONL 兼容与转换规则

R5-C 不改冻结 v3 DDL。用 `store_meta` 的 `content_migration_v1.source` 保存源指纹，`content_migration_v1.progress.<sid>` 与 `content_migration_v1.mapping.<sid>` 保存逐会话进度和来源映射，与目标批次同事务提交。`commit_batch.legacy_batch_id` 用无歧义编码（如 JSON 数组 `[BatchId, part]`）保存原批次与分片号。独立记录 `Sequence`、`recordIndex`、目标位置和零事件映射，禁止仅凭 `#part` 反推。

v2 禁残留新键；v3 的 `None` 禁正文迁移 ID、进度及切换计数。进入迁移后须核对键版本、会话标识、源指纹与库身份，分别匹配组织和正文迁移 ID，续作前逐项复核进度和映射。诊断只读打开静止副本，遇 WAL、SHM 或回滚日志暂拒判定，交一致备份流程处理。

### 6.1 全部 22 种旧 `kind` 逐项映射矩阵

核对自 `SessionLogScanner.ValidatePayload` 与 `SessionStoreReader.ProjectionBuilder.Apply`（任何未知必需 `kind` 均双端明确拒绝）：

| # | 旧 `kind` | 目标事实 | 直接迁移 / 派生 / 保留规则 | 明确拒绝条件 |
| --- | --- | --- | --- | --- |
| 1 | `identity` | `SessionCreated` | 迁移 `id`/`workspaceRoot`/`model`/`createdUtc`，源 `CommitPosition=1` | 缺失必填、`id != sessionId`、`seq != 1`、重复 |
| 2 | `model-selection` | `ModelSelectionChanged` | 全字段迁移；`/1` 由前驱链推 `previousRevision` | 修订断层、前驱不符、边界落入不完整工具组 |
| 3 | `permission-selection` | `PermissionSelectionChanged` | 区分 `/1` 与 `/2` 迁移，保留修订链 | 未知 `schema` 或修订不连续 |
| 4 | `permission-migration` | `PermissionMigrated` | 全字段迁移，保留迁移证据 | 缺 `revision`、重复超过 1 条、修订失配 |
| 5 | `permission-grant-event` | `PermissionGrantAudited` | 仅保留脱敏授权审计（不重建授权） | payload 非法 |
| 6 | `user-input` | `UserImageInputRecorded` | 迁移附件引用与 `Sha256` | 缺图、重复 `input.id`、非紧邻位于 `turn`/`run-amendment` 前、文本/`modelEpoch` 不符 |
| 7 | `image-observation` | `ImageObservationRecorded` | 迁移来源引用、状态与有界输出；无 `ToolCallId` 且 `Unknown` 须参与检查阻断 | 引用未知 Run/未入 canonical 图、从非 `Unknown` 覆盖、篡改不可变身份 |
| 8 | `turn` | `TurnCreated` | 迁移 `id`/`userInput`/`createdUtc`/`imageInputId?`，派生 `TurnOrder` | 缺必填、重复 `TurnId`、含 `imageInputId` 但前一条非 `user-input` |
| 9 | `run` | `RunStarted` + **增量 `Tool*`** + `RunFinished` | 迁移 Run 元数据/终态/预算；累计 `ToolCalls[]` 按 [§6.2](#62-累计-run-快照到增量事实的转换规则) 差分 | 未知 `turnId`、`ModelSelectionRevision` 变化、重复/冲突 `InvocationId`、终态回退/遗漏 |
| 10 | `message` | `ProtocolMessageAppended` | 迁移原文、`TextItems`、`ProtectedData`、`OpaqueHash`；派生 `ProtocolIndex`/`MessageId` | 未知角色、`TextItems` 拼接失配、非 assistant 含 `TextItems`、`OpaqueHash` 失配 |
| 11 | `run-amendment` | `RunAmendmentAccepted` / `Applied` | 全字段迁移，保留顺序与生效下标 | 未接受即应用、重复应用、内容改写、绑定消息不符或非完整边界 |
| 12 | `work-item` | `WorkItemUpdated` | 全字段迁移，保留修订链与工具证据下标 | 修订断层、初值非 1、超 128 项、引用未知 Turn/Run/非 Tool 消息 |
| 13 | `project-instructions` | `ProjectInstructionsRecorded` | 迁移规则快照/哈希；`scopes-tracked` 继承上一修订文档列表 | `rules-applied` 缺紧邻 `history`、修订链断、渲染失配、位于不完整工具组 |
| 14 | `checkpoint` | **不迁移（拒绝）** | 旧七字段结构化检查点，保留原文件不改写 | **无条件拒绝** |
| 15 | `compaction-checkpoint` | `CompactionCheckpointCreated` | 全字段迁移（支持多检查点演进），派生 `CheckpointId` | 缺 `state`/非 `tinyharness.compaction/1`、未知 `modelSelectionRevision`、拆工具组、保留原话角色或正文失配 |
| 16 | `session-state` | `InspectionAcknowledged` / 意图锚点 / 阻断原因 | R1 源坐标覆盖上界为 `batch.Sequence`；区分显式 `null` 确认伴随新阻断原因。导入 SQLite 时确认行必须指向严格早于本行的已落库位置（禁止填本行或机械减一）：在同一事务内将确认覆盖映射到已证明被确认的真实前缀末尾，确认单独落后继位置，后续风险严格在覆盖外；纯确认批次映射到此前真实前缀（不补造占位事实） | 字段类型非法；同批新增未知风险且无法证明顺序与覆盖范围时拒绝不安全转换 |
| 17 | `project-binding` | 复用业务库归属 | 迁移 `projectId`（32 hex） | 已有归属或已标记无项目时重复绑定 |
| 18 | `project-assignment` | 复用业务库归属 | 迁移 `state="no-project"` | 已有项目或重复声明无项目 |
| 19 | `project-unassignment` | 复用业务库归属 | 解除 `projectId` → `NoProject` | 当前未绑定或 `projectId` 不匹配 |
| 20 | `session-title` | `SessionTitleUpdated` | 最后一条非空名称胜出；待生成标记不清除已保存非空名称 | payload 非法 |
| 21 | `audit` | 独立审计事件 | 保留脱敏审计（禁用于恢复原文）；`model.request` 与 `model_usage` 仅双向唯一非空证据才合并去重，按 `(Sequence, RecordIndex)` 幂等且拒绝冲突，保留 308/309 异常 | `runId`/`kind` 缺失 |
| 22 | `history` | `DisplayEntryLinked` + 工具终态对账 | 迁移正文、`Stdout`/`Stderr`、`PatchChanges`、3 条未启动空 UI 结果；不代替协议 | 工具项缺必填、重复终态、副作用缺意图、与 `run` 冲突、未知 `state` |

<a id="62-累计-run-快照到增量事实的转换规则"></a>
### 6.2 累计 Run 快照到增量事实的转换规则

- **线性差分**：首次出现发 1 条增量；已存在且全部语义字段不变发 **0 条**；合法状态变化（仅允许 `UnknownResult → ConfirmedResult / KnownNotStarted`）发 1 条；整份重复快照发 **0 条**。
- **严格拒绝**：旧快照将已确认/未启动回退为 `UnknownResult` 或遗漏已完成调用；同 `InvocationId` 改变 `CallId`/`ToolName`/`Capability`/`SideEffects`；重排既有调用声明顺序（见 [§7](#7-已确认的核心设计决策)）；与既有 `history` 终态矛盾；未知状态字符串、无充分证据的 `KnownNotStarted` 或同状态附属冲突；中段任意损坏/截断与严格恢复中的无换行尾行。
- **原子暂存**：单次快照或 `history` 转换在单 Run 暂存副本上通过全部验证后才原子替换。
- **三类旧 JSONL 意图信号**（核对自 `SessionStoreWriter.CommitCoreAsync`）：
  1. `ExplicitBatchIntent`：本批显式携带 `session-state(executionIntent=true)` 且 `snapshot.Status is null`；
  2. `SameRunDeduplicatedIntent`：同未结束 Run 内连续两次 `CommitExecutionIntentAsync` 时，第 2 批因 `lastSessionState == state` 省略重复 `session-state`（跨 Run、Run 结束、重开及普通 `CommitAsync` 均重置，不会混淆）；
  3. `None`：普通提交或已结束 Run 快照不证明事务 A，后续副作用结算一律按 `MissingExecutionIntent` 拒绝。

<a id="63-旧-invocationid-缺失o2-系列规则"></a>
### 6.3 旧 `InvocationId` 缺失（O2 系列规则）

| 场景 | 旧 JSONL 实际行为 | 目标契约规则 |
| --- | --- | --- |
| **O2-1** 双侧缺失 `InvocationId`，同 Run `CallId` 唯一（只读） | 按 `CallId` 关联，保留 `InvocationId=null` | 同 `(SessionId, TurnId, RunId)` 内按唯一 `CallId` 关联，保留 `InvocationId=null`（不伪造随机 ID），并强校验 `ToolName`/`Capability`/`SideEffects` |
| **O2-2 / O2-3** 双侧缺失且 `CallId` 重复或同为 `[REDACTED]` | 抛出 `duplicate terminal history` | 明确拒绝（`AmbiguousLegacyCorrelation`）；单条 `[REDACTED]` 多候选亦拒绝 |
| **O2-4** 单侧缺失 `InvocationId` | 旧实现存在绕过能力与意图校验的缺陷 | **已冻结**：仅允许**只读调用**在同作用域经唯一 `CallId` 及能力/身份完整复核后关联并记录告警；多候选、身份矛盾或证据不足一律拒绝；**副作用单侧缺失一律拒绝** |
| **O2-5 / O2-6** 两侧 `InvocationId` 不一致，或工具名/能力冲突 | 单侧缺失时漏检 | 无论是否缺失，一律明确拒绝（`InvocationIdMismatch` / `ConflictingToolIdentity`） |
| **O2-7** 不同 Turn / Run 复用 `CallId` | 合法 | 合法；严禁跨 Run 猜测关联；缺失与真实 `InvocationId` 使用强类型命名空间隔离键防止同字串碰撞 |

---

<a id="7-已确认的核心设计决策"></a>
## 7. 已确认的核心设计决策

以下四项核心设计决策已在 R1 独立 Review 中正式冻结，后续 R2～R5 必须严格遵守：

1. **O2-4 单侧缺失 `InvocationId`**：允许**只读调用**在同一合法作用域内，经唯一 `CallId` 匹配、`ToolName`/`Capability`/`SideEffects` 及必要证据完整复核后关联，保留已有 `InvocationId` 并记录兼容告警；多候选、身份矛盾或证据不足时拒绝；**不自动放宽副作用工具的迁移要求**。
2. **悬空准备及审批记录（A1 / B）**：保留为审计和过程事实，**默认不额外增加 UI 提示**；不得恢复授权、自动派发或自动推断为 `KnownNotStarted`，也不得阻塞后续独立合法 Run 推进协议边界。
3. **MCP 图片事务合并**：**R1 冻结原子性契约，R2 使用隔离 SQLite 验证，R3 接入 Core 隔离路径**；R1～R3 期间保持旧 JSONL 生产写入路径不变。
4. **旧 Run 快照工具顺序重排**：**默认严格拒绝**；除非后续发现确切历史格式及生产源码证据证明存在合法重排路径，否则不增加放宽规则。

---

<a id="8-共用契约测试入口与验证边界"></a>
## 8. 共用契约测试入口与验证边界

### 8.1 三层隔离测试架构（供 R2 SQLite 直接接入）

契约测试位于 `TinyHarness.Tests/SessionStorage/Contracts/`，各后端参与者实现 `IContractStorageParticipant` 接入同一套场景与逐字段深度比较器（R2-C 已新增隔离 SQLite 参与者 `TinyHarness.Tests/SessionStorage/R2C/SqliteContractStorageParticipant.cs`）：

1. **原始来源层（`RawJournalSource` / `RawJournalSourceLoader`）**：直接读取磁盘顺序 `.session.jsonl` 批次，参照 `SessionLogScanner` 校验信封、会话/批次/记录身份、连续序号、中段损坏与无换行尾行。
2. **参与者 1（`LegacyJsonlReferenceParticipant`）**：经由生产 `SessionStoreReader`、`SessionStoreWriter`、`SessionResume.Restore`、`SessionHistoryReader` 与 `SessionHistoryCatalog` 观察，分离严格续聊有效边界（`EffectiveCanonicalMessages`）与历史浏览。
3. **参与者 2（`TargetContractMappingParticipant`）**：仅从 `RawJournalSource` 独立映射目标契约事实（零抄袭生产输出、零伪造旧证据：诚实迁移工具投影保留可空 `BusinessSucceeded`/失败正文/补丁/缺失 `InvocationId`，显式证据场景由五维状态机与 `ContractToolExecutionDriver` 驱动）。
4. **逐字段深度比较器（`DualBackendEquivalenceComparator`）**：逐字段比对原始与有效协议消息（含工具参数原文、`TextItems.Phase`、脱敏受保护推理）、有序 `Amendments`、选择链、规则、观察、补丁，并用六类明确归类取代全局豁免：
   - `MustBeEquivalent` · `DeterministicDerived` · `LegacyLimitation` · `TargetAddition` · `ExplicitlyRejected` · `CannotReliablyInfer`。

### 8.2 可执行契约与测试文件指针

| 模块 | 文件位置（均位于 `TinyHarness.Tests/SessionStorage/Contracts/`） | 覆盖主题 |
| --- | --- | --- |
| 语义与状态机模型 | `StorageContractModels.cs`、`ReferenceContractStateMachine.cs`、`LegacyRunSnapshotConverter.cs`、`ContractToolExecutionDriver.cs` | 身份、提交幂等、五维状态机、事务 A/B、检查确认、累计快照与 O2 转换 |
| 语义契约测试 | `ToolExecutionStateMachineTests.cs`、`CommitIdempotencyAndConflictTests.cs`、`InspectionAcknowledgementTests.cs`、`LegacyJsonlConversionTests.cs`、`R1AReviewRegressionTests.cs` | 状态跃迁、故障切点、幂等冲突、确认范围与旧转换正反例 |
| 持久化与保护契约及测试 | `R1BSchemaContract.Ddl.cs`、`R1BSchemaContract.cs`、`R1BContentAndAttachmentContract.cs`、`R1BQueryWindowContract.cs`、`R1BMarkerProtocolContract.cs`、`R1BStorageErrorAndAuthorityContract.cs`、`R1BVersionBackupAndProtectionContract.cs` 及对应 `*Tests.cs` | 真实 SQLite v2→v3 升级/约束/20 触发器/WAL 在线备份、正文共享与附件、查询游标与 `RowVersion`、标记/备份 v2、17 类错误、真实 G1 阻断与 G0 漂移检测 |
| 双后端共用入口与对照测试 | `R1CDualBackendContractHarness.cs`、`R1CTargetContractMappingParticipant.cs`、`R1CTargetContractMappingParticipant.Helpers.cs`、`R1CDualBackendEquivalenceComparator.cs`、`R1CLegacy22KindsCompatibilityTests.cs`、`R1CToolMatrixAndFaultContractTests.cs`、`R1CHistoryQueryParityTests.cs`、`R1CDualProtocolCompactionAndUsageTests.cs` | 22 种旧记录、预读图片阻断、工具矩阵与故障回退、历史分页/长 Run/整轮复制、双协议×压缩 4 组合三路径（A/B/C）canonical 与 HTTP JSON 等价、压缩与用量独立对账 |

### 8.3 验证边界声明（如实记录）

- **已验证（R1 验收范围）**：
  - 真实 `Microsoft.Data.Sqlite` v2→v3 DDL/外键/20 触发器/WAL 在线备份，以及 **长 Run 内部窗口索引（`ix_timeline_session_run_pos`）的 `EXPLAIN QUERY PLAN` 命中验证**（其余核心查询的 `EXPLAIN QUERY PLAN` 已在 R2-C 验证，见下）；
  - 真实生产 `SessionStoreMigration`/`SessionStoreDatabase`/`SessionStoreAuthority` 阻断与 G0 漂移检测；
  - JSONL 参考参与者与独立目标映射参与者的 22 种旧记录、工具矩阵、历史查询、双协议×压缩 4 组合三路径（本地 SSE HTTP 已于普通宿主完整验证）与用量对账（独立验收共 265 项通过：134 契约 + 17 协议基线于普通宿主通过，114 恢复与历史回归于沙箱通过）。
- **验证条件与引用边界**：
  - **本地 SSE HTTP 运行环境条件**：`ThreePathEquivalence_*` 与 `SessionResumeProtocolBaselineTests.NextRequest_*` 依赖 `HttpListener.Start()`（仅本地环回端口，无网络外发）；受限沙箱因系统句柄限制报 `ErrorCode: 6`，需在普通宿主运行并已在普通宿主验收通过。
  - **R0 规模行为证据引用**：Desktop 旧单组 400 项 / 4 MiB 截断与 Catalog 50,000 条硬上限行为继续引用 R0 `DesktopLongRunReachabilityBaselineTests` 与 `SessionStorageBaselineBenchmarkTests.CatalogEntryCapBoundary_49999_50000_50001_ReconcilesRetentionAndUnreachableRange` 实证。
- **已验证（R2-C 验收范围，通过独立 Review）**：
  - 真实 SQLite 参与者接入 `IContractStorageParticipant`：22 种旧记录、工具矩阵、历史窗口（含按需可见推理读取比对）与双协议 × 压缩 4 组合双后端契约对账全通过；普通宿主指定回归 **265 项全过（0 跳过，含本机本地 SSE HTTP）**，受限环境 `--no-build` 指定子集独立复跑 **22 项全过**（子集结果，非 265 全集）；
  - 全部核心查询的实际 `EXPLAIN QUERY PLAN` 命中索引或主键，无全表/索引 `SCAN`、无临时排序与 `OFFSET`；会话列表具备有界稳定键集分页及 `ix_session_activity_keyset` 支撑索引（见 §3.3），长 Run 分段有界且不遍历全 Run，深段支持位置键直达与反向游标；同值并列深页 VM 步数与浅页一致；窗口总预算流式控制、分块 UTF-8 切片、严格恢复拒绝与展示来源白名单隔离均有自动化断言与先红后绿负测。详见 [专项计划 R2-C 独立复核与验收边界](../session-storage-refactor-plan.md#r2-c-review)。
- **R2-D 实施收尾与准入门禁状态**：见 [§9 R2-D 实测结论与架构决策](#r2-d-decisions)（本轮实施与收尾已通过独立复核，仅实施审查，未发现需继续改代码的问题；原冻结性能准入 3 项写入阈值未通过、零退避 40 次压力对照失败保留，性能优化延期，未授权生产切换；`StrictResumePartsSql` 已修复为声明只读 `tc.arguments_content_id` 并校验身份/引用一致性）。
- **尚未验证（移交 R4～R6）**：
  1. **真实环境项（移交 R4～R6）**：真实历史旧版本二进制程序并发误写、真实 Desktop GUI 滚动帧率/锚点、真实断电/SIGKILL、真实磁盘满、真实模型与真实用户迁移。
  2. **受限环境全量指定回归**：本轮 287 项指定回归在普通宿主通过，未声称在受限沙箱完成全量 287 项复跑。

---

<a id="r2-d-decisions"></a>
## 9. R2-D 实测结论与架构决策

### 9.1 状态与准入边界

- **实施与收尾复核通过（仅实施审查）≠ 原冻结性能准入通过**：R2-D 隔离库实施、两轮性能审查修复与收尾归档已通过独立复核，未发现需继续修改代码的问题；进一步性能优化延期。
- **准入约束保持不变**：不放宽 `synchronous=FULL (2)`、不放宽原冻结写入阈值、不冒称性能准入通过；3 项原冻结写入门槛仍未通过，独立 `[Explicit]` 零退避 40 次乐观并发压力对照失败保留。**R3 隔离验收已完成，未授权生产切换或用户数据迁移**（生产 `schema_version` 仍为 `2`）。

### 9.2 环境、SQLite 配置与统计口径

- **宿主与构建**：Windows 11 x64（`10.0.26300`）/ `AMD Ryzen 9 8945HX`（32 逻辑处理器），`平衡` 电源计划，`.NET SDK 11.0.101` / `.NET 11.0.1`，`Release` / `net11.0`；`Microsoft.Data.Sqlite 11.0.0`（`e_sqlite3`，`page_size=4096`）。
- **连接与 PRAGMA 冻结口径**：`Pooling=false`、`DefaultTimeout=5`、`journal_mode=WAL`、`synchronous=FULL (2)`、`busy_timeout=5000`、`foreign_keys=ON`、`wal_autocheckpoint=8192`（约 32 MiB，仅影响 checkpoint 调度、不改变提交持久性）。
- **统计口径**：
  - 热读：预热 5 次后 `n=30`，报中位数、范围与 nearest-rank P95；冷开：每项 `n=5` 独立 OS 进程（按 PID + 启动时间去重），报中位数与范围。
  - 自然关闭写入：单一连续外层 `Stopwatch` 覆盖 store 构造、`CreateSessionAsync`、全量提交循环与自然 `DisposeAsync`（含最后连接自然 checkpoint），计时内无显式诊断 checkpoint。
  - 跨进程写门禁（`SessionContentWriteFairnessGate`）：基于规范化库路径的 Windows `Local\` 命名内核 `Mutex`（仅限同一 Windows 登录会话，不宣称内核严格 FIFO 保证，交替与有界尾延迟为实测观察结果）；`beginImmediateSql` 与 2W1R 排队指标均**包含门禁等待耗时**。

### 9.3 单库与列表缓存架构决策及依据

1. **单业务库（`session-store.db` v3）**：**保留为首选架构方向、暂不拆库**（R3 沿用该方案进行隔离验证，原冻结写入门槛仍未通过）。依据：跨会话 2W1R 探索性竞争经 Track 2 公平门禁治理后已全项 MET（`tight` 最大 `47.01 ms`、`paced` P95 `5.24 ms` / 最大 `31.86 ms`、`busy 0/2400`、写锁重叠 `0` 对、checkpoint 后 WAL 为 `0`）；单会话写入超原固定绝对门槛源于 `FULL` 同步提交与冻结 19 表每批约 52–54 WAL 页写入，拆库无法降低单会话每批提交开销，反而破坏项目归属、墓碑与一致性备份。
2. **独立列表缓存（`session-index.db`）**：**仅在新权威库切换前过渡期保留作可重建派生缓存；切换完成且 R4 列表切到 v3 `ix_session_activity_keyset` 键集分页后废止独立文件、不再双写**。依据：2,000 会话基准中，v3 键集分页热中位 **`0.13 / 0.18 ms`**，独立 `session-index.db` 热查询 **`3.39 ms`**、每次 upsert **`15.36 ms`**（额外独立事务/同步）。R5-D 已在隔离 S7/S8 停用独立索引读写（直接查询 v3 `session` 表并在删除时清理派生残留），生产废止 `session-index.db` 留 R6 评审与单独授权。当前生产 `session-index.db` 未动。

### 9.4 恢复正常后 8 格复测、读取/空间/并发基线与回归汇总

- **读取与空间（全部 MET）**：
  - 热读（n=30）与冷开（100 个独立 SQLite 冷进程）**15/15 项冻结阈值全 MET**（`RealLongRun874` 首屏热中位 `0.934 ms`、冷开 `opMs` 中位 `65.89 ms`）。
  - 空间核算（主库含内部索引，checkpoint 后 WAL 均归 0）：`RealLongRun874` `3.21 MiB`（`<=12 MiB`）、精确 `59.28 MiB` 等价样本（`3,085` 批、`403` `model.request`）含附件 `11.45 MiB`（`<=12 MiB`）、`Single(1x1000)` `4.55 MiB`（`<=35 MiB`）、`Multi(40x50)` `8.99 MiB`（`<=23 MiB`）。
- **干净环境串行 8 格 × 5 轮自然关闭复测（`FULL=2`，5 MET / 3 UNMET，退出码 1）**：

| 检查项 | 冻结门槛 | 干净环境 5 轮实测中位 [范围] | 判定 |
| --- | --- | --- | :---: |
| `Multi(5×50)` 自然 `WriteTotal`（260 批） | `<= 575.00 ms` | **1284.35 ms** [1188.11..1350.58] | **UNMET** |
| `Single(1×1000)` 自然 `WriteTotal`（1,002 批） | `<= 2106.33 ms` | **3101.05 ms** [2906.53..3146.13] | **UNMET** |
| 全 8 格提交 P95 中位最大值 | `<= 4.000 ms` | **6.009 ms** | **UNMET** |
| `Single(1×1000)` / `Single(1×2000)` 漂移比 | `<= 1.25` | **0.8575** / **0.7865** | **MET** |
| `Single(1×2000)` 进程写增长倍率（1000→2000） | `<= 2.50` | **2.0951** | **MET** |
| 检查点后 DB+WAL（`Single1000` / `Multi40x50`） | `<= 35 / 23 MiB` | **4.55 MiB** / **8.99 MiB** | **MET** |

  其余成长格自然 `WriteTotal` 5 轮中位：`Single(1×250)` `941.16 ms`、`Single(1×500)` `1609.19 ms`、`Single(1×2000)` `8073.53 ms`、`Multi(10×50)` `2324.23 ms`、`Multi(20×50)` `4338.49 ms`、`Multi(40×50)` `8666.13 ms`。
- **跨会话 2W1R 探索性竞争基线（干净环境复测，含门禁等待，全项 MET）**：
  - 空闲 `BEGIN IMMEDIATE` 基线（n=200）：中位 **`0.0078 ms`** / P95 **`0.0150 ms`** / Max `0.0259 ms`。
  - `tight-unthrottled`（3 轮 × 2 写 × 400 批 + 1 读）：`w0/w1` P95 **`5.882 / 5.847 ms`**，Max **`47.01 ms`**（`<=300 ms`），`>100ms 0%`，`busy 0/2400`，交替 `799/799`（3 轮均 100%），写锁重叠 `0` 对，WAL 峰 `32.28..32.35 MiB`、checkpoint 后全 0。
  - `paced-jitter-out-of-tx`：`w0/w1` P95 **`5.203 / 5.239 ms`**，Max **`31.86 ms`**（`<=300 ms`），`>100ms 0%`，`busy 0/2400`，交替 `559..581/799`（~72%），写锁重叠 `0` 对，WAL 峰 `32.26..32.28 MiB`、checkpoint 后全 0。
- **常规回归与 NativeAOT**：全量存储+双协议回归 **287/287 通过（0 失败，0 跳过）**（含 `R2DWriteFairnessTests` 8/8、`R2DConcurrencyAndWalTests` 7/7、`R2DConcurrencyBaselineTests` 1/1、本机本地 SSE）；`win-x64` NativeAOT `TinyHarness.Cli` 与 `TinyHarness.IndexProbe` 均 0 警告完成 `Generating native code` 并通过原生离线 smoke（`TinyHarness.exe help`、`content-native-smoke`、`content-natural-write-total` `walAfter=0, sync=2`）。

### 9.5 同机同窗 JSONL 归因与钉住 WAL 二进制帧诊断

- **同机同窗串行轮转 4 臂归因（2 种负载 × 5 轮 × 4 臂 = 40 次全退出 0，保留首轮与离群样本）**：

| 负载 | 臂 | 提交数 | `WriteTotal` 中位 [范围] (ms) | 单提交 P50 / P95 (ms) | 吞吐 (/s) | 进程写 (MiB) |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| `Multi(5×50)` | `R0-JSONL` | 251 | **612.07** [596.25..746.84] | 1.855 / 2.913 | 410.1 | 1.90 |
| `Multi(5×50)` | `R2D-SQLite-FULL` | 260 | **856.67** [735.99..1035.49] | 3.012 / 4.501 | 303.5 | 51.01 |
| `Multi(5×50)` | `MinSQLite-FULL` | 260 | **501.91** [493.29..646.22] | 1.438 / 2.479 | 518.0 | 1.10 |
| `Multi(5×50)` | `MinSQLite-NORMAL` *(仅同步归因)* | 260 | **85.78** [75.10..92.39] | 0.037 / 0.115 | 3,031.0 | 1.10 |
| `Single(1×1000)` | `R0-JSONL` | 1,001 | **4517.51** [4173.59..4589.32] | 4.396 / 6.508 | 221.6 | 137.86 |
| `Single(1×1000)` | `R2D-SQLite-FULL` | 1,002 | **2745.82** [2675.27..2957.57] | 2.352 / 3.559 | 364.9 | 222.61 |
| `Single(1×1000)` | `MinSQLite-FULL` | 1,002 | **1733.32** [1728.70..1816.62] | 1.418 / 2.474 | 578.1 | 4.18 |
| `Single(1×1000)` | `MinSQLite-NORMAL` *(仅同步归因)* | 1,002 | **120.54** [118.14..146.31] | 0.037 / 0.111 | 8,312.8 | 4.18 |

  - **观察与口径边界**：① 同机同窗下 `Single(1×1000)` `R2D-SQLite-FULL` 较 `R0-JSONL` 快 **39.2%（`0.608×`）** 且 P95 `3.559 ms < 4.0 ms`；`Multi(5×50)` `R0-JSONL` 本身已 `612.07 ms > 575 ms`，`R2D-SQLite-FULL` 为其 `1.40×`。② 最小单行事务由 `NORMAL` 切至 `FULL` 时 `commit` 阶段均值由 `~0.032 ms` 增至 `~1.63 ms`。③ **不将 `commit` 阶段等同于纯物理 `fsync`，也不将 `MinSQLite-FULL` 当作物理下界**；`MinSQLite-NORMAL` 仅作同步开销归因，绝不用于验收或产品配置；四臂提交数、写入量与 ACID 语义不同，仅作同窗归因参考。
- **钉住 WAL 二进制帧与表/索引诊断**：直接解析 `-wal` 帧头并遍历 B-tree 内部页映射表/索引（非进程写字节推算）：
  - `Multi(5×50)`（261 批）：实际 WAL `50,927,352 B` 占进程写 `99.51%`，总计 `12,361` 帧，**稳态末 200 批均值 `51.62` 帧/批**（不同页均值同为 `51.62`，不以四舍五入均值宣称绝对零重复）。
  - `Single(1×1000)`（1,003 批）：实际 WAL `221,800,232 B` 占进程写 `99.45%`，总计 `53,835` 帧，**稳态末 200 批均值 `53.92` 帧/批**（不同页均值同为 `53.92`）。
  - 主要表/索引贡献（`Multi` / `Single` 末 200 批均值帧/批）：`protocol_message`（表+4索引）+ `protocol_message_part` `13.48 / 13.59`、`batch_event_slot`（表+2自动索引）`10.55 / 11.26`（其中 `UNIQUE(session_id, event_id)` 5 前缀散落占 `6.46 / 7.04`）、`timeline_entry`（表+4索引）`6.80 / 6.86`、`tool_call_event`（表+自动索引）`6.04 / 6.54`、`tool_call`（表+3自动索引）`5.22 / 5.87`、`content_blob`（SHA-256 随机键）`4.13 / 4.47`、`commit_batch`（表+自动索引）`2.68 / 2.71`、`session` + `ix_session_activity_keyset` `2.00 / 2.00`、`sqlite_schema(page1)` `0.60 / 0.67`。全部约 52–54 页/批均属冻结 v3 schema 契约与调用方 `EventId` 幂等约束，故在不改动冻结 schema/`FULL`/事务粒度前提下停止进一步优化。

### 9.6 已知限制

1. **原冻结写入门槛 3 项未通过**：受当前宿主 `FULL` 同步提交成本与冻结 19 表每批约 52–54 页写入共同制约，进一步性能优化延期。
2. **零退避 40 次乐观并发压力对照失败保留**：公平写门禁 1:1 交替下，零退避同会话乐观 CAS 因胜者 `fsync`（~2.5 ms）与败者冲突回滚/重读（~0.07 ms）存在相位锁定，独立 `[Explicit]` 用例 `SameSessionTwoProcess_OptimisticZeroBackoff_40Retry_StressComparison` 复现失败（`Operation 11/15 did not commit`）。常规用例 `SameSessionTwoProcess_ExecutionLockMutualExclusion_AndOptimisticContention` 在保留 40 次上限/50 操作/完整断言前提下，由探针在确认父位置冲突后、重读头前做有界递增带抖动退避后 5/5 通过（最大尝试 `1..10`）；该改善仅位于调用方探针，生产同会话并发契约仍须使用 `session-lock`。
3. **统一 5s 写锁预算的 `<1s` 保守取舍**：`Microsoft.Data.Sqlite` `DefaultTimeout` 最小非无限粒度为 `1s`（`0` 为无限等待），当门禁等待后剩余预算 `< 1,000 ms` 时保守直接返回 `LockConflictOrBusy`（无毒化），避免 provider 二次重试越界或超时后成功；恢复 `PRAGMA` 失败时按「释放 `tx` → 释放门禁 → 关闭未知配置连接」严格顺序执行并保留主/恢复错误。

### 9.7 可复现入口命令

以下为仓库内直接可执行的标准命令（`Release` / `net11.0`，不依赖临时文件）：

```powershell
# 1. 全量存储 + 双协议常规回归（含本地 SSE，需普通宿主）
dotnet test TinyHarness.Tests\TinyHarness.Tests.csproj -c Release --filter "FullyQualifiedName~SessionStorage|FullyQualifiedName~SessionResumeProtocolBaselineTests"

# 2. 公平门禁、混合竞争预算与同批跨状态缓存失效专项回归（8 项）
dotnet test TinyHarness.Tests\TinyHarness.Tests.csproj -c Release --filter "FullyQualifiedName~R2DWriteFairnessTests"

# 3. 跨会话 2W1R 探索性竞争基线与空闲 BEGIN IMMEDIATE 基线
dotnet test TinyHarness.Tests\TinyHarness.Tests.csproj -c Release --filter "FullyQualifiedName~R2DConcurrencyBaselineTests"

# 4. 8 格 × 5 轮自然关闭 WriteTotal 基准（[Explicit]，按冻结门槛 3 项未达标预期退出码 1）
dotnet test TinyHarness.Tests\TinyHarness.Tests.csproj -c Release --filter "FullyQualifiedName~R2D_WriteAndGrowth_AtLeastFiveRounds_FullSync" -- NUnit.Explicit=true

# 5. 同会话原零退避 40 次乐观并发压力对照（[Explicit]，如实复现相位锁定失败）
dotnet test TinyHarness.Tests\TinyHarness.Tests.csproj -c Release --filter "FullyQualifiedName~SameSessionTwoProcess_OptimisticZeroBackoff_40Retry_StressComparison" -- NUnit.Explicit=true

# 6. NativeAOT 离线 smoke（发布 TinyHarness.IndexProbe win-x64 后执行）
TinyHarness.IndexProbe.exe content-native-smoke <fresh-dir>
TinyHarness.IndexProbe.exe content-natural-write-total <fresh-dir> 250 5
```

> **临时探针区分说明**：§9.5 的 4 臂最小 SQLite 同步归因探针与钉住 WAL 二进制帧解析脚本为一次性隔离诊断工具（位于未入库的本地临时目录），不作为仓库常规测试入口。

<a id="r4-decisions"></a>
## 10. R4 综合验收结论与 M6 决策

以下为 R4-D Desktop 隔离验收记录。Windows 真机滚动回跳仍待验收，复现步骤与 `TINYHARNESS_HISTORY_TRACE` 开关见[长执行过程滚动回跳](desktop-long-run-scroll.md)。

2026-12-27，代码基于 `265d4771`。**部分验收，暂缓 M6**。隔离 v3 冷开明显缩短，反向遍历却慢于当前 JSONL。原对照中 JSONL 短会话两项中位数超线，补校验后复测仅首屏超线。保留生产默认 JSONL、`schema_version = 2` 和 `session-index.db`。R2-D 三项写入门槛仍未达标，当时未实施 M6，未进入 R5。

后续隔离演练准入依据 R3 已过和 R4 隔离收口，允许在隔离副本推进 R5-A～D。生产切换准入留 R6 统一评审，保留 R2-D 写入门槛、R4 真机未测项和独立授权要求。

### 10.1 环境与复测

Windows NT 10.0.26300 x64，Ryzen 9 8945HX，32 逻辑处理器，SDK 11.0.101，Release，NUnit 5 / Adapter 6.3.1。托管测量在受限环境运行，系统文件缓存未清空，无真实模型。独立根 `.tmp/r4d-a9137` 下的 base、data、各轮日志和追踪、results、Desktop、Cli 均为本轮临时资源，验收后清理。复测用新根，TEMP、TMP、DOTNET_CLI_HOME、VSTEST_ARTIFACTS_DIRECTORY 指向该根，DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0、DOTNET_GENERATE_ASPNET_CERTIFICATE=false、UseSharedCompilation=false、MSBUILDDISABLENODEREUSE=1。

1. 对 [测量入口](../../TinyHarness.Desktop.Tests/DesktopR4AcceptanceMeasurements.cs) 用 `dotnet test TinyHarness.Desktop.Tests -c Release --no-build --filter FullyQualifiedName=TinyHarness.Desktop.Tests.DesktopR4AcceptanceMeasurements.Seed --logger "console;verbosity=detailed"`。R4D_DATA 指向尚不存在的 data 子目录。仅 Seed 生成一次，后续按方法名替换过滤器，每次 TINYHARNESS_HISTORY_TRACE 指向独立的已建空目录。
2. `git archive ab93c03` 独立导出，仅在导出副本附加同一测试、测试项目源码链接，移去旧版没有的 IsolatedDatabase 赋值。基线 exe 测试宿主启动失败，普通宿主重试报父进程访问拒绝，导出副本改用 testhost.dll。三个版本复用同一份数据，未改生产逻辑。
3. A、J、S 分别为基线 JsonLong、当前 JsonLong、当前 ContentLong。轮序 AJS / JSA / SAJ / AJS / JSA，15 个不同 PID。冷开从选择至元数据、历史和 pump 完成，排除进程启动、造数和页面构造。每进程 7 次取消选择再选回、双向遍历，第一次展开后再做 6 次折叠重展。同步 dispatch，模拟视口高 600、总高 12000，未挂窗口。计时单位 ms，表中为中位数 [min–max]，热操作末列数字为最近秩 P95。只取以 R4D 开头的无缩进行，避免 NUnit 重复回显。
4. ShortReads 按 R2-D Multi 10×50 造数，预热一次后交替测 30 轮。JSONL 首屏为新建目录加读取尾窗，完整为 SessionStoreReader；隔离 v3 首屏复用已验证连接查列表和尾窗（200 项、8 MiB），完整为新建增量 store 读快照。

### 10.2 59.28 MiB 长 Run

R2DDatasets 的 realisticBodies，JSONL 62,155,466 字节、目标 3,085 批，v3 由同一 manifest 构建。每格 n=5。HistoryTrace 的 Catalog、Page、Projection 和 FirstPage 取第一次事件，分段有包含关系，不相加。

| 指标 | A · ab93c03 | J · 当前 JSONL | S · 隔离 v3 |
|---|---:|---:|---:|
| 冷开至 pump 完成 | 1517.47 [1469.91–1863.08] | 1480.73 [1431.34–1738.88] | 150.54 [139.27–178.02] |
| 目录构建／打开 | 1358.01 [1297.41–1649.68] | 1315.53 [1264.71–1562.62] | 64.08 [59.88–75.07] |
| 首次查询和正文解码合计 | 60.02 [59.44–75.49] | 61.04 [59.31–75.32] | 36.06 [34.03–58.65] |
| 首次投影 | 13.32 [12.68–19.53] | 14.58 [13.83–17.09] | 14.54 [13.25–19.56] |
| 首页就绪 | 1455.82 [1400.93–1779.61] | 1416.71 [1365.60–1668.87] | 148.10 [136.84–174.71] |
| 冷开后首次展开 | 4.46 [4.06–5.43] | 4.26 [3.79–5.15] | 4.36 [3.81–4.75] |
| pump 完成后组内驻留 | 400 [400–400] | 400 [400–400] | 50 [50–50] |
| 测试进程峰值工作集 MiB | 125.51 [122.05–129.42] | 125.93 [125.42–126.62] | 113.07 [112.64–113.70] |
| 往返后托管内存 MiB | 29.45 [28.17–31.26] | 19.51 [19.36–19.72] | 21.76 [21.54–21.94] |

首次 Page 抽查 J 为 200 项、1,113,673 字节，S 为 50 项、223,534 字节。目录计数分别 874、201。首屏没有全组投影或挂载。JSONL 仍全扫描，不能据此断言底层从未解析其他正文。Page 包围 ReadSegmentedWindowAsync，纯 SQL、独立解码和 UI 队列等待未单独测到。托管内存取 GC.GetTotalMemory(false)，受 GC 时机影响。R0 的 620 ms 只适用于原样本同口径 Catalog+Tail，不能直接套用。

| 热操作 · n | A | J | S |
|---|---:|---:|---:|
| Task.Yield 调度间隔 · 35 | 0.013 [0.009–0.397] 0.319 | 0.014 [0.010–0.264] 0.259 | 0.016 [0.009–0.261] 0.254 |
| 同页热重选 · 35 | 0.015 [0.011–0.425] 0.365 | 0.030 [0.023–0.532] 0.505 | 0.039 [0.023–0.573] 0.534 |
| 折叠重展 · 30 | 0.397 [0.263–1.166] 1.129 | 0.385 [0.281–1.290] 1.007 | 0.085 [0.054–0.788] 0.698 |
| 向前加载至组首 · 35 | 120.02 [87.73–170.32] 152.28 | 120.24 [89.05–151.47] 149.77 | 161.01 [125.72–511.34] 473.25 |
| 返回组尾 · 35 | 118.86 [86.07–158.93] 153.12 | 117.96 [89.21–146.71] 137.56 | 151.21 [122.88–186.80] 186.56 |

另以 JsonReopens / ContentReopens 顺序执行 A、J、S，每组单进程、每次新建 manager 和页面，丢弃首轮预热，统计 30 次。首次试跑与 Core 回归重叠，以下仅用回归后单独重跑数据。

| 热进程操作 · n=30 | A | J | S |
|---|---:|---:|---:|
| 新页面打开 | 491.227 [455.050–1020.240] 652.303 | 531.913 [467.229–1070.324] 721.257 | 34.071 [30.648–39.386] 39.235 |
| 新页面首次展开 | 0.262 [0.145–17.300] 0.468 | 0.292 [0.146–3.001] 0.543 | 0.065 [0.040–0.097] 0.097 |

反向、返回分别累加视口更新到 pump 完成的时间，排除 ID 校验。S 从更小的尾窗开始，不能将遍历差异归结为单条 SQL。热重选只切换同一页的选中状态，Task.Yield 仅反映测试宿主调度。

### 10.3 短会话门槛

[冻结标准](session-storage-baseline.md)按中位数判断，n=30，格式同上。

| 操作 | A | J | S |
|---|---:|---:|---:|
| 首屏 ≤43 | 50.101 [32.130–169.774] 137.219 | 49.917 [32.679–140.998] 126.757 | 2.421 [1.334–3.542] 3.463 |
| 完整 ≤47 | 45.935 [29.200–138.235] 133.075 | 47.005 [29.815–135.645] 129.988 | 11.510 [6.731–22.833] 18.906 |

A 首屏超线，J 两项超线，S 两项通过。J 完整读取仅高出 0.005 ms，样本区间重叠，尚不能归因于 R4 改动。长样本冷开 J 相比 A 约快 2.4%，区间也重叠。

### 10.4 完整性与 Headless

Seed 校验 402 条过程、472 次调用、469 次确认结果、3 次未启动、38 次 apply_patch 编辑和 8 次 write_file 写入。每次遍历按 manifest 顺序比较整个驻留窗口，各方向独立核对 874 个唯一键。过程按 JSONL 历史 ID 或 v3 展示 ID，工具按 Run 和 invocation 关联。第 1 条对应 JSONL 第 2 批第 0 项及 disp-1，第 400、401、486、874 条依次为 run-1 的 inv-200、201、266、472。执行状态计数来自生成清单，未逐项重验两库执行状态字段。补校验复测时，J、S 各往返 7 次，每个窗口逐项比对实际工具名与清单，两个方向按唯一键分别核实 38 次编辑和 8 次写入，共 46 次。原 A 仅核对身份与次序。

#### 补校验复测

独立根 `.tmp/r4d-fix1`，Release 测量入口 6/6 通过。仅复测 J、S，未重跑 A，保留上文三组交错结果。ShortReads 每轮在计时结束后核对目标会话、JSONL 纯工具快照的空目录与空尾窗、v3 共 519 行的最后 200 个展示 ID 及顺序，并核对两端完整读取均为 10 Run、500 次调用。校验通过才输出耗时。

| ms · 中位数 [范围] P95，n=30 | J | S |
|---|---:|---:|
| 短首屏 | 45.567 [32.744–162.497] 155.561 | 2.200 [1.408–3.647] 3.360 |
| 短完整 | 41.815 [30.006–148.990] 144.082 | 10.714 [6.764–22.972] 16.366 |
| 长 Run 热重开 | 487.095 [457.990–1136.408] 706.894 | 29.162 [25.424–37.002] 32.720 |
| 热重开后首次展开 | 0.229 [0.137–0.856] 0.571 | 0.048 [0.041–0.077] 0.075 |

J 首屏仍超过 43 ms，完整读取本次低于 47 ms，S 两项均通过。长 Run 冷开各一次，J 1568.338 ms、S 151.339 ms。反向遍历各 7 次，J 127.706 [97.268–141.251] ms、S 172.791 [155.044–437.131] ms。

- 308 项折叠测量 n=1，投影 4.7 ms，挂载加首次布局 63.1 ms。4 组 302 项、158 个工具模型、0 工具视图、1 Builder 和 1 Renderer。
- DesktopProcessWindowMeasurements 使用 800×480 Headless 窗口，每种 6 轮，每轮 40 次滚轮加布局，单 Run 分 5 页，20 Run 同页。下表为首次展开至布局和各轮滚轮中位数的中位数 [范围]，资源取各轮最大值。插入 73 DIP 后锚点误差两组均输出 0.00 DIP。

| 2,000 项 | 展开至布局 ms | 滚轮加布局 ms | 驻留行 / 控件 / Builder / Renderer | 托管采样峰值 MiB |
|---|---:|---:|---:|---:|
| 单 Run | 163.64 [128.85–372.86] | 8.74 [7.36–22.68] | 53 / 936 / 10 / 10 | 68.2 |
| 20 Run | 182.65 [141.35–265.72] | 7.19 [6.37–8.35] | 53 / 1392 / 10 / 10 | 103.5 |

### 10.5 M6 决策

J 的目录构建中位数占冷开中位数约 88.8%。若完全消除目录耗时且其他成本不变，理论最多节省约 1,316 ms，余约 165 ms。这个估算忽略索引加载、校验、失效和重建成本。目录确为瓶颈，但旧 JSONL 长期承担长会话读取的期限尚未确定，**暂缓 M6**。若确认需长期服务旧格式且冷开仍受目录限制，再另立可重建偏移索引评估。v3 沿用业务索引，保留生产列表缓存。

### 10.6 构建与验收边界


- Release `--no-restore` 构建 Desktop、Desktop.Tests、Tests 成功。前两者最终均零警告，Tests 有 98 条 CA1416 和 1 条 CS8602。中途测试宿主锁定测试 DLL，退出后重建成功。
- Desktop 191/191，覆盖历史窗口、生命周期、追底、过程窗口、变高锚定、隔离 v3、折叠视图及长 Run。含 50/100 小预算淘汰、稳定键重定位、运行收尾与重开、2,000 项双向往返。另计 Headless 测量 2/2。Core 130/130，覆盖 SessionHistoryCatalog、SessionResumeTests、工具状态机、R2-A 与 R2-C。未运行全量 solution。
- win-x64 Release NativeAOT 在普通宿主发布（沙箱无法读取 NuGet 配置），两个目录均含 1,972,224 字节的 e_sqlite3.dll，发布日志未见 trim/AOT 警告。沙箱两产物启动均返回 0xC0000142。普通宿主 Desktop `--offline-smoke` 返回 0，CLI `--offline-smoke` 报未知参数并返回 2，实际入口 `TinyHarness.exe smoke` 返回 0，17 步、16 次工具执行，离线存储检查通过。冒烟不证明生产迁移或 v3 已切换。
- **未测** Windows 真机窗口切换、触控板惯性、跨显示器 DPI、实际帧呈现和帧耗时、真实模型、真实 ACL、真实历史旧二进制、真实进程终止（R5-D 未测）、生产迁移、断电。Headless 布局不代表真实帧。真实 A→B→A 会话热切换与长 Markdown 尚未完成三组同口径测量。同页热重选和新页面重开均未覆盖真实会话切换。未对三个版本分别重做 308/2,000 项布局对照，也未完成计划 §9 全部成长、异常和并发矩阵。

<a id="r5-decisions"></a>
## 11. R5 隔离演练验收结论与运维边界

2026-12-28，基于 `7f23c9aa..fb31b3d6` 共 17 个提交。**两类旧来源已完成隔离演练与复核修复**。生产默认仍用 JSONL（`schema_version = 2`），冻结 Schema v3 DDL、`SessionContentMigrationProbe` 与 G1 阻断保持不变。状态与切点沿用 [§5](#5-版本备份切换错误分类与旧客户端保护)。

### 11.1 R5-A 只读预检

- 严格解析源生成 JSON 契约，交叉核对库身份、组织与内容迁移 ID、内外标记及源指纹，按 S1～S9 判定权威。错误分类由 9 类扩为 17 类，诊断只留分类与数值原码。
- 停旧写者后只瞬时独占探测已有迁移锁和会话锁，缺锁或占用阻断推进。预检不建锁，不承诺持续独占或可写。未完成恢复、待删墓碑或待删目录残留阻断，已删会话排除并对账。
- Windows 逐级固定目录和文件句柄，拒绝重解析点，复核最终路径与文件身份，保护至判定结束。非 Windows 预检以 `UnsupportedVersion` 拒绝。

### 11.2 R5-B 备份用途与恢复

S1 先独立保全旧项目文件、日志与图片，以相对路径、类型、长度、SHA-256 和源指纹核验。隔离 `SessionContentBackupV2` 与生产 v1 分离，在线备份纳入未 checkpoint 的 WAL 已提交内容。数据库与旁文件在写入期间保持句柄保护，防止检查后被替换。

| 来源 | v2 用途 | 恢复限制 |
| --- | --- | --- |
| S2 | `OrganizationOnly` | 仅组织数据，须另备旧日志与图片 |
| S3～S5 | `FaultPreservationSnapshot` | 仅保全故障现场 |
| S7 | `AuthoritativeRestorable` | 核对实际库、标记、附件和剩余旧根文件后才可完整恢复 |
| S8 | `DriftedReadOnlySnapshot` | 只读保全漂移证据，禁止作为 S7 恢复 |

按用途执行 `VerifyForPurpose`，`VerifyForRestore` 只接受重判为 S7 的权威备份。持租约停读写，保全恢复前现场并隔离旧 WAL／SHM，在独立目录核验身份、版本、`integrity_check`、`foreign_key_check` 和附件散列。恢复持久化高于当前库及备份的 `store_epoch`（规范正 `long` 十进制），溢出阻断，旧游标失效。完整备份含原文和 `opaque`，脱敏分享导出不能恢复或严格续聊。

### 11.3 R5-C 导入与独立对账

- S1 在组织迁移前将原始来源与保全指纹写入 `content-v2/.origin-source.v1`，迁组织后按 S2 复核。原生 S2 沿用业务库的归属、排序与墓碑。两路均以 `content-v2/.import-source.v1` 绑定原始状态、两类迁移 ID、库身份和导入源指纹，重开不凭当前布局猜测来源。
- 按 [§6](#6-旧-jsonl-兼容与转换规则) 转换 22 类记录。按 Run 联合校验快照与 history，仅生成增量。O2-1～O2-7 覆盖缺失与歧义，合成 ID 避让跨批真实 ID。严格恢复拒绝无换行尾行、中段损坏和终态冲突。
- `store_meta` 使用 `content_migration_v1.*` 点分键。保存 `source` 指纹，逐会话 `progress.<sid>`、`mapping.<sid>` 与目标批次同事务提交。`commit_batch.legacy_batch_id` 编码原批次与分片，保留 Sequence、recordIndex、目标位置及零事件映射。续作复核源，已提交批次不重复，漂移即停。
- 独立重读旧源逐会话全量对账，核对双协议序列与离线下一请求、展示行、调用身份、全部终态的 8 个字段、未确认副作用、用量、归属、标题、权限、检查点与附件。迁移对账期间模型与工具调用均为零。

### 11.4 R5-D 切换、删除与回退

| 状态 | 允许操作与阻断条件 |
| --- | --- |
| C1／S3 | 外标进入导入而库尚未跟进，或写 Switching 失败，保持阻断，显式续作或核验后撤销 |
| C2／S4 | 外标 Switching，库未完成。续作必须复核源指纹并重新全量对账，通过后才提交库内 Completed 与内容版本 |
| C3／S5 | 库已完成，禁止重导。组织标记 v1 升 v2 保留原事实，在 S5 按句柄将日志和图片归档到 `.legacy-jsonl-archive/<migrationId>/`。归档清单绑定完整原源指纹，核对剩余旧根快照与身份后补齐外标 Completed，重开确认 S7 |
| C4／S6 或 S9 | 完成外标对应的库缺失、被替换或未完成，仅允许匹配权威备份恢复。其他 S9 仅诊断，禁止自动回退 |
| C5／S7 | 只服务新库。无论有无新写均禁删标记撤销。先完整备份新库，披露恢复时间点与可能丢失的增量，单独授权后用配套旧格式备份回退 |
| S8 | 旧根漂移报 `LegacySourceModifiedAfterCutover`，新库只读，禁止写入、合并、重导或自动删除 |

- **漂移保全**　S8 新增日志缺少传统锁时仅允许只读保全，不补锁。只在备份副本的 `store_meta` 写入 `backup_snapshot_kind` 和 `backup_observed_legacy_fingerprint`，同时绑定快照用途与实测旧根指纹，校验不符即拒绝。
- **撤销与回退**　仅 S3／S4 可在确认旧源未变且无新写后撤销。按持久化来源选择恢复材料，S1 核验原始保全，S2 必须将旧文件与匹配的 `OrganizationOnly` v2 备份联合恢复。S7 授权回退演练沿用两类来源分流。
- **删除防复活**　实际持有统一租约与传统会话锁，先以墓碑阻断访问，按 v2／v3 分流校验，缺少必需外标即停。建锁、移动与删除按句柄保护，防止路径替换。中断重试、恢复与回退均须复核墓碑。隔离 S7／S8 停用独立索引读写，生产列表缓存保留。

### 11.5 验证与未测边界

- Windows 普通宿主 R5 **211/211 通过，0 跳过**，含 NTFS 硬链接、联接点与本地 `HttpListener`。`CutoverTests` 修复假阳性后复跑 25/25 通过。既有存储、删除、墓碑、备份、迁移、权威、保护及 R1C／R2C／R3 回归 **247/248**，0 失败，1 项符号链接特权用例跳过。
- Core／CLI Debug 0 警告、0 错误，Tests 无新增警告。CLI win-x64 Debug + `Optimize=true` NativeAOT 无新增 trim/AOT 警告，`help` 与离线 `smoke` 均退出 0（17 步，16 次工具执行）。
- R5-D 验证了进程内故障注入与真实句柄保护。**未测**真实进程终止（kill/SIGKILL）、真实断电、历史旧二进制并发误写、非 Windows 真实宿主、真实模型、ACL 和真实用户数据迁移。R4 Windows 真机滚动、触控板、跨屏 DPI 和帧呈现仍待验，JSONL 短首屏仍超线，M6 暂缓。
- R2-D 原冻结三项写入门槛仍未达标。真实迁移、生产切换、生产废止 `session-index.db` 和发布留 [R6 综合评审](../session-storage-refactor-plan.md#r6-plan)，各自单独授权。
