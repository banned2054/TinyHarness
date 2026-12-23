# 会话存储持久化、查询、版本与保护契约（R1-B）

> 状态：R1-B **已完成并通过独立 Review**（R1 整体已完成）。
> 本文在 [R1-A 存储语义契约](session-storage-contract.md)（已完成并通过独立 Review）的基础上，冻结 **R1-B** 六项存储契约：逻辑表结构、正文共享与附件归属、查询窗口与游标、版本与备份切换协议、存储错误分类及旧客户端误写保护。
> 本文**没有**建立真实 SQLite 会话正文后端、**没有**修改生产读写路径或默认存储格式、**没有**实施真实迁移或操作真实用户数据；R1-C（[R1-C 双后端契约对照](session-storage-r1c-contract.md)）已完成并通过独立 Review，R2～R6 尚未实施。

---

## 0. 文档约定与三态区分

与 [R1-A §0](session-storage-contract.md#0-文档约定与三态区分) 一致，本文在每项契约中严格区分：

1. **当前生产行为（Current Production）**：直接核对自 `TinyHarness.Core` / `TinyHarness.Desktop` 源码与基线测试的现状。
2. **R1-B 目标契约（Target Contract）**：后续 R1-C 双后端测试、R2 SQLite 验证与 R3～R5 实施必须共同遵守的确定性规则。
3. **验证层次与后续阶段（Verification & Handoff）**：明确区分“已通过真实 SQLite 执行验证”、“已通过测试侧契约模型验证”与“尚需真实旧客户端 / 真实多进程 / 断电 / GUI 验证”。

---

## 1. 逻辑表结构与持久化约束（SQLite Schema v3）

### 1.1 现状事实与核心架构决策

- **当前生产行为**：`SessionStoreDatabase`（`TinyHarness.Core/Services/Persistence/SessionStoreDatabase.cs`）已冻结 `session-store.db` 的 `schema_version = 2`，包含 `store_meta`、`project`、`project_order`、`pinned_project`、`pinned_session`、`archived_session`、`session_order`、`session_placement`、`collapsed_group`（v1）与 `session_tombstone`（v2）。会话正文、协议消息、执行事实与检查点仍存放在逐会话 `.session.jsonl`。
- **R1-B 确定性结论**：
  1. **复用单业务库，升级至 `schema_version = 3`**：在既有 `session-store.db` 上通过单一原子迁移（v2 → v3）增量扩展会话正文与执行事实表，**不修改、不 DROP 任何 v1/v2 表及其约束**。
  2. **合并无独立生命周期对象**：不机械为每种枚举或子字段建独立表；例如 `session_summary` 作为 `session` 行的同事务派生投影列（或轻量视图）不另建表；`permission_event` 与 `audit_event` 合并为结构化 `session_audit_event`（按 `event_kind` 区分）；`tool_call` 的逐文件补丁状态归入 `tool_patch_file`（仅补丁调用有行，避免 JSON 累计复制）。
  3. **零累计复制**：`session_run` **严禁**保存累计 `tool_calls` 数组；每次工具状态推进仅追加 1 行 `tool_call_event` 并在同事务就地更新 `tool_call` 当前投影行及 `row_version`。
  4. **连接与耐久性强制要求**：沿用 `SessionSqlite`（`Pooling=false`、Windows `win32-longpath` VFS）、`PRAGMA foreign_keys = ON`、`PRAGMA journal_mode = WAL`、`PRAGMA synchronous = FULL`、`PRAGMA busy_timeout = 5000`。

### 1.2 表清单、职责与权威边界

下表列出 v3 新增的 19 张表（加上 v1/v2 既有的 10 张组织与墓碑表，共 29 张表；新增 `batch_event_slot` 统一批次事件槽与 `session_image_input` 图片输入归属表），并明确权威事实与派生投影边界：

| 表名 | 职责 | 权威 / 投影 | 独立生命周期 |
| --- | --- | --- | --- |
| `content_blob` | 会话内同源可复用正文（UTF-8 原文、字节长、SHA-256、业务来源域、显式作用域前缀 `source_owner_id`，外键归属 `session`） | **权威事实**（只追加） | 是（按 `(session_id, content_id)` 归属） |
| `session` | 会话身份、执行根、初始模型、当前提交上界、完整协议边界、当前确认上界、标题及轻量摘要投影 | 身份与边界为**权威**；标题/计数为**同事务投影** | 是（PK: `session_id`） |
| `commit_batch` | 提交批次账本：稳定 `commit_id` 幂等键、单调 `commit_position`、载荷指纹 `payload_sha256`、来源映射 | **权威事实**（只追加） | 是（幂等与顺序锚点） |
| `batch_event_slot` | 统一批内事件槽：PK `(session_id, commit_position, event_index)`、`UNIQUE(session_id, event_id)`、`event_table` 类型绑定与 `event_index < event_count` 触发器，禁止不同权威事件表占用同一批内位置 | **权威事实**（只追加） | 是（跨表事件唯一序号根） |
| `session_image_input` | 会话图片输入事实根：PK `(session_id, input_id)`，作为 `session_turn`、`protocol_message`、`timeline_entry` 与 `session_attachment` 的统一外键目标，杜绝悬空 `image_input_id` | **权威事实**（只追加） | 是 |
| `session_turn` | 用户回合身份、顺序、用户原文引用、可选图片输入引用 | **权威事实**（只追加） | 是（归属 `session`） |
| `session_run` | Run 生命周期、起止状态、模型选择版本、最终回复引用、预算与错误（**不含工具数组**） | **权威事实**（终态只写一次） | 是（归属 `(session, turn)`） |
| `protocol_message` | 规范化协议消息头：`message_id`、`protocol_index`、角色、工具调用 ID、图片输入引用、完整边界归属 | **权威事实**（仅允许显式恢复回退未配对尾部） | 是（协议续聊根） |
| `protocol_message_part` | 消息内有序分段：正文引用、`assistant textItems`（含原始 `phase`/`protocol_message_id`）、推理文本、`opaque` 载荷与 `opaque_sha256`、工具声明参数引用 | **权威事实**（只追加） | 随 `protocol_message` |
| `tool_call` | 工具调用当前投影：联合唯一 `(session_id, run_id, invocation_id)`、协议 `call_id`、声明序、规范化 `capability`、`side_effects`、五维状态、`display_entry_id`、`row_version` | **同事务当前投影**（可由 `tool_call_event` 重建校验） | 是（按调用身份） |
| `tool_call_event` | 工具调用不可变增量事件流：声明、准备、授权、事务 A 意图、未启动、确认结果、未知结果，记录 `commit_position` 与 `event_index` | **权威事实**（只追加） | 是（恢复真源） |
| `tool_patch_file` | `apply_patch` / 补丁工具的逐文件结果：路径、操作类型、diff 正文引用、`confirmed`/`unknown` 状态 | **权威事实**（随事务 B 写入） | 随 `tool_call` |
| `inspection_acknowledgement` | 检查确认不可变记录：`acknowledgement_id`、`acknowledged_through_commit_position`、`acknowledged_utc` | **权威事实**（只追加） | 是 |
| `model_request` | 单次可观测模型请求（主请求/摘要/辅助视觉/子任务/重试）：起止时间、模型、协议、原始 usage、可信度与预算估算分列 | **权威事实**（只追加） | 是（供用量统计复用） |
| `context_checkpoint` | 上下文压缩检查点：`checkpoint_id`、连续序号、折叠区间 `[fold_start, fold_end)`、摘要正文引用、适用模型版本、有效/失效状态 | **权威事实**（只追加） | 是 |
| `context_checkpoint_retained_span` | 检查点保留原话引用：`message_id`、`protocol_index`、截取单位（`utf16_code_unit`/`utf8_byte`）、起止偏移与原文 SHA-256 | **权威事实**（随检查点） | 随 `context_checkpoint` |
| `timeline_entry` | 主时间线与长 Run 窗口定位表：`display_entry_id`、首次展示位置 `(first_commit_position, first_event_index)`、最新结算位置 `last_settled_commit_position`、`row_version`、展示种类、轻量摘要、正文引用及不可派生展示字段 | 不可派生展示事实为**权威**；其余字段为**同事务投影** | 是（UI/窗口定位根） |
| `session_attachment` | 会话级外部图片原件元数据：`input_id`、`attachment_id`、相对路径、MIME、`byte_length`、`sha256`、状态（`active`/`missing`/`deleted`） | **权威事实** | 是（归属 `session`） |
| `session_control_event` | 会话级版本化控制与审计事实：模型选择、权限选择/迁移、项目指令、补充输入、工作项、图片观察、脱敏审计与授权审计，按 `kind` + `revision` + `payload_json` 保存 | **权威事实**（只追加） | 是（合并低频控制与审计记录，避免表爆炸） |

> **说明**：`session_index.db` 继续作为独立可重建列表缓存保留，不迁入业务事实；重建列表失败不得影响 `session-store.db`。

### 1.3 R1-A 核心身份持久化核对表

| R1-A 身份 | 持久化表与列 | 唯一 / 外键约束 | 缺失与旧记录映射 |
| --- | --- | --- | --- |
| `MessageId` 与 `ProtocolIndex` | `protocol_message(session_id, message_id)` & `(session_id, protocol_index)` | PK `(session_id, message_id)` + `UNIQUE(session_id, protocol_index)` + `CHECK(protocol_index >= 0)` | 旧 JSONL 按 `"{sessionId}:msg:{protocolIndex:D10}"` 确定性派生，不随机生成 |
| `CommitId` 与 `CommitPosition` | `commit_batch(session_id, commit_id)` & `(session_id, commit_position)` | PK `(session_id, commit_position)` + `UNIQUE(session_id, commit_id)` + `CHECK(commit_position >= 1)` | 旧 JSONL：`BatchId` → `commit_id`，`Sequence` → `commit_position`；同批事件 `event_index` 从 0 连续 |
| `InvocationId` 与协议 `CallId` | `tool_call(session_id, run_id, invocation_id)` + `call_id` | PK `(session_id, run_id, invocation_id)`；`call_id` 为普通非空列（允许跨轮/跨 Run 复用，不设全局 UNIQUE） | O2-1 双侧缺失保留 `legacy_missing_invocation_id = 1` 且以确定性内部键 `legacy-call:{call_id}` 占位并标记 `invocation_id_is_synthetic = 1`，读出还原 `InvocationId = null` |
| `DisplayEntryId` 与首次显示位置 | `timeline_entry(session_id, display_entry_id)` + `(first_commit_position, first_event_index)` | PK `(session_id, display_entry_id)` + `UNIQUE(session_id, first_commit_position, first_event_index)`；工具调用结算仅更新 `last_settled_commit_position` 与 `row_version`，不改首次显示位置 | 旧 JSONL：`history.id` → `display_entry_id`（含图输入沿用 `{sessionId}:image-input:{inputId:N}`） |
| `AcknowledgementId` 与 `AcknowledgedThroughCommitPosition` | `inspection_acknowledgement(session_id, acknowledgement_id)` + `acknowledged_through_commit_position` | PK `(session_id, acknowledgement_id)` + FK `(session_id, acknowledged_through_commit_position)` → `commit_batch(session_id, commit_position)` + `CHECK(acknowledged_through_commit_position >= 1)` | 旧 JSONL：由 `session-state` 所在批次 `Sequence` 派生 |

### 1.4 关键字段、跨层归属与删除策略

- **跨层归属外键链**：
  - `session_turn(session_id)` → `session(session_id)`
  - `session_run(session_id, turn_id)` → `session_turn(session_id, turn_id)`（通过 `UNIQUE(session_id, turn_id)` 强制跨 Session 归属隔离）
  - `tool_call(session_id, turn_id, run_id)` → `session_run(session_id, turn_id, run_id)`（防止工具挂到错误 Turn 或错误 Session）
  - `tool_call_event(session_id, run_id, invocation_id)` → `tool_call(session_id, run_id, invocation_id)` 且 `(session_id, commit_position)` → `commit_batch(session_id, commit_position)`
  - `timeline_entry(session_id, turn_id)` → `session_turn(session_id, turn_id)`；当 `run_id IS NOT NULL` 时逻辑归属该 Turn 下的 Run（SQLite 复合可空 FK `(session_id, turn_id, run_id)` → `session_run(session_id, turn_id, run_id)`，在 SQLite 中任一列为 NULL 时跳过 FK，全非空时强制校验）
- **删除与墓碑策略**：
  - 所有核心业务表外键统一使用 `ON DELETE RESTRICT`（**禁止 `ON DELETE CASCADE` 隐式清空证据**）。
  - 永久删除必须遵循既有 `session_tombstone` 两阶段协议：先在事务内写入 `session_tombstone(state='pending')` 阻止全部读写与复活，再持会话锁清理外部图片原件与业务表行，最后更新墓碑为 `deleted`；墓碑行**永久保留**。
  - 禁止向命中 `session_tombstone`（无论是 `pending` 还是 `deleted`）的 `session_id` 重新插入 `session` 行（SQL 触发器 `trg_session_reject_tombstoned_insert` 直接拒绝）。
- **首批必需索引与对应读取方式**：
  - `ix_timeline_session_pos` ON `timeline_entry (session_id, first_commit_position, first_event_index)`：主时间线尾部、向前、向后、围绕指定键分页。
  - `ix_timeline_session_run_pos` ON `timeline_entry (session_id, run_id, first_commit_position, first_event_index) WHERE run_id IS NOT NULL`：单个长 Run 内部独立窗口与分段定位（已在真实 SQLite 上通过 `EXPLAIN QUERY PLAN` 命中验证）。
  - `ux_timeline_tool_invocation` ON `timeline_entry (session_id, run_id, invocation_id) WHERE invocation_id IS NOT NULL`：强制单个工具调用永不分裂为多条时间线展示行。
  - `ix_protocol_message_session_idx` ON `protocol_message (session_id, protocol_index)`：严格续聊与检查点区间读取。
  - `ix_tool_call_unsettled_unknown` ON `tool_call (session_id, outcome, last_outcome_commit_position) WHERE side_effects = 1 AND outcome = 'UnknownResult'`：快速定位未确认未知副作用，不扫描历史全表。
  - `ix_model_request_ended` ON `model_request (ended_utc, request_id)` 与 `ix_model_request_session` ON `model_request (session_id, started_utc, request_id)`：用量统计与按会话查询。
  - **覆盖约束**：正文列（`content_blob.body_text`）绝不进入列表或时间线覆盖索引。

### 1.5 SQL 约束 vs 事务/应用层不变量分工

| 约束 / 不变量 | 强制层 | 原因与校验位置 |
| --- | --- | --- |
| 32 位小写 hex ID / 64 位小写 hex SHA-256（`NOT GLOB '*[^0-9a-f]*'`）、非空、枚举取值域、`commit_position >= 1`、`protocol_index >= 0`、`entry_kind` 与 `run_id`/`invocation_id` 合法组合 | **SQL `CHECK`** | 静态值域与可空列组合不变量，由 SQLite 原生拒绝 |
| 跨 Session/Turn/Run/ImageInput/ToolCall 归属、`CommitId` 唯一、`(session_id, commit_position, event_index)` 统一事件槽唯一、`tool_call` ↔ `timeline_entry` 四列复合外键 `(session_id, run_id, invocation_id, display_entry_id)` 一致性、`DisplayEntryId` 首次位置唯一 | **SQL `PRIMARY KEY` / `UNIQUE` / `FOREIGN KEY`** | 引用完整性、单调用单展示 ID 与唯一性由 SQLite 原生保证 |
| 禁止向已墓碑（`pending` 或 `deleted`）会话插入 `session` 或提交新 `commit_batch`；允许受控删除清理业务行 | **SQL `BEFORE INSERT` Trigger + 同事务检查** | `trg_session_reject_tombstoned_insert` + `trg_commit_batch_reject_tombstoned_insert` + 事务内检查，彻底阻止已有会话进入 `pending` 后继续写入 |
| 禁止对 `commit_batch`、`batch_event_slot`、`tool_call_event`、`session_control_event`、`protocol_message`、`inspection_acknowledgement`、`content_blob` 执行 `UPDATE`；禁止改写 `session`/`session_run`/`tool_call`/`timeline_entry`/`context_checkpoint` 全主键、不可变身份及事件槽绑定（含 `IS NOT` 正确处理 `NULL`） | **SQL `BEFORE UPDATE` / `BEFORE INSERT` Trigger** | 共 20 个触发器强制追加只读、五类权威事件表与 `batch_event_slot` 四列外键/表类型/`event_id` 精确 1:1 匹配、以及全主键与不可变身份防篡改（`context_checkpoint` 允许 `status` 合法推进，禁止改写身份与槽位绑定） |
| 同一 `CommitId` 幂等重放 vs 载荷冲突判定（`payload_sha256` 比对）、`batch_event_slot` 连续性（`0..event_count-1`）及槽位 ↔ 事实双向 1:1 完整性核对 | **事务层（写事务内）** | 先查墓碑与 `(session_id, commit_id)`；新提交与幂等重放均在同事务内执行双向完整性与占位槽隔离核对：① 每个槽位在对应权威表中精确匹配 1 行（支持单批多条 `protocol_message`）；② 五类权威表在该批次内无任何未登记槽位的额外事实行。完整业务提交入口 `CommitBatchIdempotently` 在**新提交与幂等重放**中均严禁接受 `session_lifecycle` 占位槽（且幂等重放不重复执行 `writeEvents` 回调）；`session_lifecycle` 仅限测试准备辅助 `SeedTestLifecycleBatch` 及其自身重放使用 |
| `CommitPosition` 严格连续（无断层：`next = last + 1`）、单活动 Run 限制、工具五维状态机合法跃迁、`RequiresMcpImageObservationIntent` 原子性、协议完整边界切点校验、`AcknowledgedThroughCommitPosition` 单调递增 | **事务层 + 应用层状态机（同写事务内校验）** | 涉及多行上下文聚合与状态机逻辑，在排他写事务（`BEGIN IMMEDIATE`）内校验后原子提交 |
| 附件物理文件存在性与 SHA-256 校验 | **应用层（写入前校验 + 读取/备份/恢复时核验）** | 外部文件位于 SQLite 页之外，无法通过纯 SQL 校验字节 |

> 完整可执行 SQLite v2 → v3 DDL 见测试侧权威脚本 [R1BSchemaContract.cs](../../TinyHarness.Tests/SessionStorage/Contracts/R1BSchemaContract.cs)，并已在真实 `Microsoft.Data.Sqlite` 引擎中执行验证（含约束、触发器与升级）。

---

## 2. 正文共享与附件归属

### 2.1 业务来源域与复用规则

每个正文块在 `content_blob` 中具有稳定键 `(session_id, content_id)` 与强制的 `source_scope`（业务来源域），遵守四条硬约束：

1. **允许同源复用**：同一 `(session_id, source_scope, source_owner_id)` 内，当协议记录与展示记录表达同一业务正文且 UTF-8 字节完全一致时（如助手同一 `TextItem` 的 `process`/`final` 正文与协议正文、同一工具调用的参数 JSON、已执行工具的结果正文、同一回合用户输入），共享同一个 `content_id`。
2. **禁止跨域按字符串合并**：**严禁**仅凭文本或 SHA-256 相等跨调用（不同 `InvocationId`）、跨会话（不同 `SessionId`）、跨用户/项目权限域、跨语义角色（如 `user_input` 与 `tool_result`、或 `protocol_tool_result` 与 `audit_summary`）合并引用。
3. **保留全部原始文本差异**：
   - 严格区分 `NULL`（缺失）、`""`（空字符串）与空白字符串；
   - 保留原始换行符（`\r\n` vs `\n`）、尾随空格与非 ASCII UTF-8 字节，不做归一化；
   - **保留 R0 基线 3 条未启动调用差异**：未启动调用的协议 `tool` 消息说明（`source_scope = 'tool_protocol_result'`）与 UI 工具卡空结果（`ui_result_content_id = NULL`、`stdout_content_id = NULL`、`stderr_content_id = NULL`）独立保存，绝不把协议说明误当成 UI 输出，也不把空 UI 输出覆盖协议补齐消息。
4. **单向保真边界**：**严禁**从 Markdown 渲染稿、截断预览或脱敏 `audit` 摘要反推或恢复模型协议输入。

### 2.2 十一类正文来源矩阵

| 正文类型 | `source_scope` | 归属所有者 `source_owner_id` | 可共享范围 | 独立保存原因 |
| --- | --- | --- | --- | --- |
| 用户原始输入 | `user_input` | `turn_id` 或 `amendment_id` | 同回合协议 `User` 消息与 `timeline_entry(user)` | 与补充输入及其他回合隔离 |
| Assistant `process` / `final` 正文 | `assistant_text` | `(run_id, message_id, part_index)` | 同分段协议 `TextItem` 与对应展示行 | 保留逐条 `phase` 分类与拼接恒等式 |
| Assistant 可读思考 | `assistant_reasoning` | `(run_id, message_id, part_index)` | 同分段协议可读推理与展示折叠思考 | 与正文及 `opaque` 严格分离 |
| 协议专用项 / `opaque` 受保护数据 | `protocol_opaque` | `(run_id, message_id, part_index)` | **仅限协议恢复（禁止共享给 UI/审计）** | 受保护推理数据，带 `opaque_sha256` 校验 |
| 工具参数原始 JSON | `tool_arguments` | `(run_id, invocation_id)` | 同调用协议声明、工具事实与展示卡 | 保留原始 JSON 格式（不因 SDK 缩进重排丢原文） |
| 模型可见工具结果 | `tool_protocol_result` | `(run_id, invocation_id)` | 当且仅当 UI 结果与模型结果字节完全相同时可与 UI 共享 | 未启动调用模型说明 ≠ 空 UI 结果；超限截断策略可能不同 |
| UI 工具结果 | `tool_ui_result` | `(run_id, invocation_id)` | 与同调用模型结果同字节时可共享，否则独立 | 独立保留展示原文或 `NULL`（空 UI 结果） |
| 结构化 `stdout` / `stderr` | `tool_stdout` / `tool_stderr` | `(run_id, invocation_id)` | 仅该调用展示与详情读取 | 分别区分流来源、空串与缺失 |
| Patch 逐文件 diff | `tool_patch_diff` | `(run_id, invocation_id, file_index)` | 仅该文件补丁记录与展示详情 | 独立绑定逐文件 `confirmed`/`unknown` 状态 |
| 审计摘要 | `audit_summary` | `(run_id, audit_event_id)` | **仅限审计（禁止共享给协议/原文）** | 已脱敏内容，不可反向替代原文 |
| Context checkpoint 摘要与 retained span | `compaction_summary` | `checkpoint_id` | 仅该检查点（`retained_span` 直接引用原 `protocol_message`，不复制原文） | 历史原文始终可读，不因多轮压缩重复拷贝 |

### 2.3 不可由协议可靠推导的展示事实（必须单独保存）

依据源码与 R0 基线，以下展示事实**无法**从 canonical 协议消息可靠推导，必须在 `timeline_entry` / `tool_call` / `tool_patch_file` 中独立持久化：

1. 历史条目首次展示位置 `(first_commit_position, first_event_index)` 与 `display_entry_id`（特别是工具行从准备到结算的固定行位置）。
2. `process` vs `final` 的明确展示分类（当旧协议无 `phase` 时需保留原落盘分类，不得由恢复端按自然语言猜测）。
3. 3 条未启动调用的**空 UI 结果**（与协议补齐消息不同）以及独立的 `not_started_reason`、`preparation_error`、`approval`、`execution_policy`、`summary`、`target_paths`、脱敏 `mcp_server_id`/`mcp_original_tool_name`。
4. 工具结构化 `stdout`、`stderr`、`exit_code`、`timed_out`、`output_truncated`、`output_incomplete`、`output_warning`。
5. `apply_patch` 逐文件 `path`、`operation`、`diff` 与 `confirmed`/`unknown` 状态。
6. 纯展示历史项（如 `project-instructions` 的 `rules-applied` 展示条目）及图片输入关联的 `display_entry_id`（`{sessionId}:image-input:{inputId:N}`）。

### 2.4 附件归属与一致性边界（明确选型结论）

- **现状核对**：`SessionImageFiles.cs` 当前将原图存放在 `<store>/<sessionId>.images/<attachmentId>.original`，写前校验 PNG/JPEG 魔数、字节长与 SHA-256，使用 `.pending` + `WriteThrough` + `File.Move` 原子提交，并在事务失败时 `RollbackNewOriginals`。
- **R1-B 明确选择**：**图片原件不入 SQLite BLOB，继续作为按会话隔离的外部不可变文件保存**，在 `session-store.db` 的 `session_attachment` 表中保存稳定归属、相对路径、MIME、`byte_length` 与 `sha256`；新内容权威模式下原件存放于隔离根目录 `<store>/content-v2/images/<sessionId>/<attachmentId>.original`（与旧 `<store>/<sessionId>.images/` 隔离，防止旧客户端误删或污染）。
- **选择理由**：避免大图（单图可达数 MiB）膨胀 WAL、拖慢在线备份与主库页面缓存；同时复用既有 `SessionImageFiles` 的流式读写、魔数与 SHA-256 校验。
- **一致性与生命周期契约**：
  - **写入顺序**：先按 `.pending` → `WriteThrough` → 原子重命名为 `.original`，再在 SQLite 事务内写入 `session_attachment` + `user-input` 关联事实；若 SQLite 事务失败，回滚删除本次新建的 `.original` 文件；若进程在落盘原件后、SQLite 提交前崩溃，磁盘上产生未登记的孤立文件。
  - **引用失效与缺失**：读取时核对文件存在、路径叶子无重解析点、`Length == byte_length`、魔数与 `SHA-256`；缺失或损坏时明确返回 `AttachmentMissingOrDamaged`，**不静默跳过**，也不阻断同一会话其他纯文本历史项的只读浏览（严格续聊若模型需要该图则显式失败）。
  - **删除与墓碑**：会话永久删除时先落 `session_tombstone(pending)`，再持会话锁删除外部原件目录及业务表行，最后标记 `deleted`；删除未完成时可重入续删。
  - **孤立文件处理**：未在 `session_attachment` 登记的残留 `.pending` 或孤立 `.original` 文件**不得**自动暴露给任何会话；仅允许在持有 store 租约且无活动写者时经显式清理/核对流程扫描回收。
  - **备份与恢复**：完整备份清单必须逐项登记每个活跃附件的 `(session_id, attachment_id, relative_path, byte_length, sha256)` 并复制原件字节；恢复前必须校验全部清单附件齐全且 SHA-256 一致，缺失或篡改一律拒绝恢复。
  - **图片观察结果（`image-observation`）**：输出有界（`<= 4096` 字符），直接随 `session_control_event` 持久化在库内，保留对原图 `(input_id, attachment_id, sha256)` 的引用。

---

## 3. 查询窗口与游标契约

本契约由未来 SQLite 查询后端与 R1-C JSONL 参考适配器共同遵守，全面覆盖专项计划 §5.1 需求。

### 3.1 游标结构与有效性校验

每个查询游标 `TimelineCursor` 必须携带以下不可伪造的强类型字段（可序列化为不透明令牌，调用方不得解析物理字节偏移）：

| 字段 | 类型 | 职责 |
| --- | --- | --- |
| `StoreIdentity` | `string` | 绑定具体 store 实例；跨 store 或库被替换后立即拒绝 |
| `SessionId` | `string` | 绑定单一会话；跨会话混用立即拒绝 |
| `SelectionGeneration` | `long` | 绑定当前会话选择/打开代次；切换会话或重开后迟到页自动拒绝 |
| `StoreEpoch` | `long` | 绑定迁移/恢复/重建代次；迁移切换或备份恢复后递增，所有旧游标立即失效 |
| `SnapshotUpperCommitPosition` | `long` | 本次历史浏览快照的已提交上界；翻页期间新追加的提交不移动旧窗口边界 |
| `Scope` | `MainTimeline` \| `RunInternal(RunId)` | 明确区分主时间线窗口与长 Run 内部独立窗口 |
| `AnchorPosition` | `(CommitPosition, EventIndex)` | 锚定行的稳定首次展示坐标（不含物理文件偏移） |
| `AnchorDisplayEntryId` | `string` | 锚定行的稳定 `DisplayEntryId`（防止位置复用歧义） |
| `AnchorRowVersion` | `long` | 锚定行在读取时的结算版本号（见 §3.3） |

### 3.2 读取操作、端点语义与排序规则

| 操作 | 端点包含/排除 | 返回顺序 | 边界与预算语义 |
| --- | --- | --- | --- |
| `SelectSessionTail` | 包含末尾行，范围为 `pos <= SnapshotUpperCommitPosition` | **始终正序**（`first_commit_position ASC, first_event_index ASC`） | 返回元数据、最新状态、`SnapshotUpperCommitPosition` 与尾部有界窗口；不触发全正文物化或严格续聊恢复 |
| `ReadEarlier(cursor)` | **严格排除** `cursor.AnchorPosition`（`pos < AnchorPosition`） | **始终正序** | 达到 `MaxItems` 或 `MaxBodyBytes` 先到者截止；空结果时 `Items = []` 且 `HasEarlier = false` |
| `ReadLater(cursor)` | **严格排除** `cursor.AnchorPosition`（`pos > AnchorPosition` 且 `pos <= SnapshotUpperCommitPosition`） | **始终正序** | 达到 `MaxItems` 或 `MaxBodyBytes` 先到者截止；空结果时 `Items = []` 且 `HasLater = false` |
| `ReadAroundKey(displayEntryId)` | **包含**目标键，前后对称取窗口 | **始终正序** | 目标不存在或已删除返回 `CursorInvalidated` / `NotFound`；支持长 Run 内任意位置跳转 |
| `ReadRunWindow(runId, ...)` | 仅限该 `RunId` 内条目，支持 `Tail`/`Earlier`/`Later`/`AroundKey`/`SegmentIndex` | **始终正序** | 覆盖范围与主时间线**完全独立**；支持按轻量分段索引（如每 100 条一段的起止位置键）快速定位，**禁止从第 1 页逐页扫描** |
| `ReadBodiesBatch(displayEntryIds)` | 精确按 ID 集合批量读取 | 与请求顺序或正序对齐 | 批量取可见正文/工具参数/补丁/图片元数据；**单条超预算**单独记入 `OversizedItems`（含 ID 与真实字节长，支持受限分段读取 `ReadItemSlice`），**不得阻断同批其余行** |
| `ReadTurnCopy(turnId, runId, throughPos, ...)` | 目标 `RunId`（缺失时回退 `TurnId`）内 `pos <= throughPos` 的可见 `process`/`final` 正文，按稳定 `DisplayEntryId` 去重合并未落盘回复段 | 严格按首次展示位置正序 | 不依赖当前 UI 挂载项；排除纯思考（空白正文）与工具；取消返回 `null`；超 8 MiB 抛出明确 `BudgetExceeded`（剪贴板保持不变由 Desktop UI 调用方负责） |

- **复杂度约束**：在 SQLite 后端，尾部、前后邻接、围绕键定位、长 Run 内分段定位均必须走 `ix_timeline_session_pos` / `ix_timeline_session_run_pos` 的 B-Tree 范围查找（`O(log N + K)`），禁止全表扫描或 `OFFSET` 深页扫描。

### 3.3 原地可变记录的版本一致性协议（确定性结论）

> **核心问题**：工具条目在首次声明时固定了 `(first_commit_position, first_event_index)`，随后在更高的 `CommitPosition` 经事务 A / 事务 B **原地结算更新**其状态与结果。仅用 `SnapshotUpperCommitPosition` **无法**隔离已经原地更新的历史行（因为旧窗口可能读到已越过快照上界的更新后行，或相反——历史补读拿到较旧投影覆盖了实时终态）。

**R1-B 冻结协议：单调 `RowVersion` + `LastSettledCommitPosition` + 明确冲突处理**：

1. **行版本定义**：每条 `timeline_entry` 与 `tool_call` 维护：
   - `FirstPosition = (first_commit_position, first_event_index)`（永久不可变，决定排序与游标定位）；
   - `LastSettledCommitPosition`（每次状态跃迁/结算时更新为该提交的 `commit_position`）；
   - `RowVersion`（单调递增整数，初始为 `1`，每次结算更新加 `1`）。
2. **历史窗口跨页读取与版本检测**：
   - 当历史窗口读取到某行的 `LastSettledCommitPosition > SnapshotUpperCommitPosition` 时，说明该历史行在快照建立后发生了新的原地结算。
   - 查询层**必须**如实返回该行当前的 `RowVersion` 与 `LastSettledCommitPosition`，并在窗口结果中置位 `ContainsPostSnapshotSettlements = true` 及受影响行键列表 `UpdatedEntryIds`（**不伪造旧态，也不悄悄回退**）。
   - 若请求携带的 `cursor.AnchorRowVersion` 与当前存储中锚定行的 `RowVersion` 不一致，且请求要求严格快照隔离（`RequireStrictRowVersion = true`），返回 `StaleCursor(Reason = AnchorMutated, CurrentRowVersion, RecommendedRelocationKey)`，由调用方按稳定 `DisplayEntryId` 重新定位（`ReadAroundKey`）。
3. **历史补读与实时增量竞争的合并规则（绝对不变量）**：
   - 客户端/视图层按 `DisplayEntryId` 合并历史补读条目与实时增量事件时，**严格以 `(RowVersion, LastSettledCommitPosition)` 较高者胜出**（结合 R1-A 终态单调性：已结算终态永不被更低版本的 `Pending`/`UnknownResult` 覆盖）。
   - 历史补读**绝不**消费实时流式缓冲，**绝不**将较低 `RowVersion` 写回已收到更高 `RowVersion` 实时终态的行。
4. **旧游标拒绝条件**：遇到以下任一情况必须立即拒绝游标并返回 `StaleCursor`：
   - `StoreIdentity` 不匹配；
   - `SessionId` 不匹配；
   - `StoreEpoch` 不匹配（发生迁移、恢复或重建）；
   - `SelectionGeneration` 过期；
   - 目标会话已命中 `session_tombstone`（防止删除竞态复活会话）；
   - `SnapshotUpperCommitPosition > CurrentStoreCommitPosition`（库回退或非同源）；
   - 锚定行已不存在。

---

## 4. 版本、备份、迁移切换与恢复协议

### 4.1 独立版本与状态字段定义（无冗余合并）

| 概念 | 存储位置 | 类型与当前/目标值 | 职责边界 |
| --- | --- | --- | --- |
| `StoreIdentity` | `store_meta('store_identity')` + 外部标记 | 32 位小写 hex | 区分同名文件被替换或他库冒充 |
| `SqliteSchemaVersion` | `store_meta('schema_version')` | `int`（当前生产 `2`，R1-B 目标 `3`） | 业务库表结构与约束版本 |
| `SessionContentFormatVersion` | `store_meta('content_format_version')` | `int`（目标 `1`） | 会话正文/事件/展示编码语义版本，独立于 DDL 版本 |
| `OrganizationMigrationState` | `session-store-migration.json`（v1 或 v2） | `NotStarted` / `InProgress` / `Completed` / `Damaged` | 既有组织数据（项目/归属/归档/置顶/排序）迁移状态；v1（生产现行）无 `isComplete` 字段，由三批次全为 `switched` 且含非空 `sourceFingerprint` 判定；v2 完整保留原 v1 批次与指纹并新增 `upgradedForContentMigrationId` 与 `upgradedUtcMs`，用于 S7 阻断 G1 旧客户端 |
| `OrganizationMigrationId` | `session-store-migration.json` + `store_meta('migration_id')` | 32 位小写 hex | 历史组织迁移过程的独立身份 |
| `ContentMigrationId` | `session-content-authority.json` + `store_meta('content_migration_id')` | 32 位小写 hex | 会话正文迁移过程的独立身份（与 `OrganizationMigrationId` 独立，不要求两者相等） |
| `ContentMigrationState` | `session-content-authority.json` | `NotStarted` / `Importing` / `Switching` / `Completed` / `Damaged` | 会话正文从 JSONL 迁入业务库的独立状态 |
| `DbInternalCutoverState` | `store_meta('content_cutover_state')` | `None` / `Importing` / `Switching` / `Completed` | 数据库内部提交的切换完成证明 |
| `ExternalCutoverMarker` | `<store>/session-content-authority.json` | Schema `tinyharness.session-content-authority/1` | 业务库之外的权威证明，camelCase 严格校验，同时保存 `contentMigrationId`、`organizationMigrationId`、`storeIdentity`、版本与状态 |
| `BackupFormatVersion` | 备份目录 `backup-manifest.json` | Schema `tinyharness.session-store-backup/2` | 完整备份清单格式版本，区分 `OrganizationOnly`（S2 仅组织库）、`AuthoritativeRestorable`（S7 完整会话权威）与 `FaultPreservationSnapshot`（S3～S5 故障现场保全），分别记录 `organizationMigrationId` 与 `contentMigrationId` 及标记 SHA-256 |

> **关键不变量**：
> 1. 不得仅凭 `session-store.db` 存在、`schema_version == 3` 或 `OrganizationMigrationState == Completed` 推断会话正文已迁入；必须同时核验 `ExternalCutoverMarker`、`DbInternalCutoverState`、`StoreIdentity` 与支持的版本号。
> 2. **三类标记职责与身份关联**：
>    - **生产组织标记 v1**（`tinyharness.session-store-migration/1`）：直接复用生产 `SessionStoreMigration.ReadMarkerAsync` 读取与校验；允许用于 S2、S3、S4、S5（切点 C3），**S7 阶段禁止使用**。
>    - **组织标记 v2**（`tinyharness.session-store-migration/2`）：完整保留原 v1 的 `migrationId`、`storeIdentity`、时间戳及三批次 `switched` + `sourceFingerprint` 事实，新增 `upgradedForContentMigrationId`（须等于正文标记 `contentMigrationId`）与 `upgradedUtcMs`；S7 强制要求 v2 以阻断 G1 旧客户端，S2 禁止出现 v2。
>    - **正文权威标记**（`tinyharness.session-content-authority/1`）：独立记录 `contentMigrationId` 与 `organizationMigrationId`；两类迁移身份分别与 `store_meta('migration_id')`、`store_meta('content_migration_id')`、组织标记及备份清单交叉核对，**不要求两类迁移身份相等**。
>    - 新协议标记（v2 组织标记、正文权威标记、备份清单）统一采用严格 UTF-8、camelCase 区分大小写、禁止未知字段、禁止重复属性、禁止错误类型，测试侧通过 NativeAOT 源生成 `R1BMarkerJsonContext` 序列化/反序列化。

### 4.2 状态转换矩阵与允许操作

| 状态组合 | `Org` 标记 | `Content` 外部标记 | DB 内部切换态 | 正常打开/读 | 正常写 | 显式迁移/续作 | 验证/核对 | 备份恢复 | 回退旧源 |
| --- | --- | --- | --- | :---: | :---: | :---: | :---: | :---: | :---: |
| **S1. 纯旧格式** | 缺失 | 缺失 | 无库 | 旧路径 | 旧路径 | 允许（先组织后正文） | 允许 | — | — |
| **S2. 组织已迁、正文仍在 JSONL** | `Completed` (v1) | 缺失 | `None`（v2 或 v3） | 组织走库、正文走 JSONL | 组织走库、正文走 JSONL | 允许（显式正文导入） | 允许 | 仅 `OrganizationOnly` 组织库备份（**不含旧 JSONL 与旧图片，禁止当作完整会话权威备份恢复**） | 组织不可回退 |
| **S3. 正文导入中** | `Completed` (v1) | `Importing` | `None`（启动切点）或 `Importing` | **拒绝生产读** | **拒绝生产写** | 允许（断点续作） | 允许 | 仅允许 `FaultPreservationSnapshot` 保全备份（**禁止当作正常权威恢复**） | 切换前且旧源未变可撤销导入 |
| **S4. 切换进行中** | `Completed` (v1) | `Switching` | `Importing`/`Switching` | **拒绝生产读** | **拒绝生产写** | 允许（复核并完成切换） | 允许 | 仅允许 `FaultPreservationSnapshot` 保全备份（**禁止当作正常权威恢复**） | 同上（核验无新写入） |
| **S5. 库已完成、外部标记未完成（故障切点 C3）** | `Completed` (v1/v2) | `Switching` | `Completed` | **拒绝生产读** | **拒绝生产写** | 允许（补写匹配外部标记） | 允许 | 仅允许 `FaultPreservationSnapshot` 保全备份（**禁止当作正常权威恢复**） | 需显式核验后恢复 |
| **S6. 外部标记已完成、库未完成或缺失（故障切点 C4 / 丢库）** | `Completed` | `Completed` | `!= Completed` 或丢库 | **拒绝生产读** | **拒绝生产写** | **禁止重导旧源** | 允许 | **仅允许从已验证权威备份恢复** | 需独立旧格式备份与授权 |
| **S7. 正常新权威（已切换）** | `Completed` (v2) | `Completed` | `Completed` | **仅新库** | **仅新库** | 已完成（幂等无操作） | 允许 | 允许（`AuthoritativeRestorable`） | **无论 `PostCutoverWriteCount` 为 `null`、`0` 还是 `>0`**，均禁止直接撤销；必须先对当前新库完成完整备份并在明确授权下经迁移前旧格式备份回退 |

> **S3 启动切点说明**：外部正文标记为 `Importing` 且库内 `content_cutover_state` 仍为 `None` 属于合法的导入启动切点（先写外部 `Importing` 证明、尚未推进库内状态前中断），归入 S3 阻断生产读写并允许显式续作或撤销；反之，外部正文标记缺失（`NotStarted`）但库内已为 `Importing` 属于无外部证明的不一致状态，直接进入 S9 全面阻断。
| **S8. 已切换但旧来源发生变化** | `Completed` | `Completed` | `Completed` | 读新库 + **报警** | 新库按策略报警/阻断（**绝不自动合并或双写**） | 拒绝自动覆盖 | 报告漂移文件 | 允许 | 需人工介入 |
| **S9. 标记损坏 / 身份不符 / 未知版本** | 任意 | `Damaged` / 身份不符 / 未知版本 | 任意 | **拒绝** | **拒绝** | **拒绝** | 仅诊断 | 需匹配备份或人工修复 | 拒绝自动回退 |

### 4.3 数据库提交与外部文件标记间的故障切点枚举

数据库事务与外部 JSON 文件替换**不具备跨文件原子事务**。所有切点均定义为确定性恢复规则：

| 切点 | 发生时刻 | 磁盘实际状态 | 恢复决策 |
| --- | --- | --- | --- |
| **C1** | 写外部标记 `Switching` 失败 | DB=`Importing`，标记=`Importing` | 仍在 S3，可安全续作或撤销导入 |
| **C2** | 外部标记已写 `Switching`，DB 尚未提交 `Completed` | DB=`Importing`/`Switching`，标记=`Switching` | 停在 S4，阻止生产读写；重跑显式迁移复核源指纹后提交 DB `Completed` 并推进标记 |
| **C3** | DB 已提交 `Completed`，进程在写外部标记 `Completed` 前崩溃 | DB=`Completed`，标记=`Switching` | 停在 S5，阻止生产读写；重跑显式迁移核对 `StoreIdentity` 与 `MigrationId` 一致后补写外部标记 `Completed` |
| **C4** | 外部标记已写 `Completed`，但数据库文件被旧备份/手工替换或损坏 | DB!=`Completed` 或 `StoreIdentity` 不符，标记=`Completed` | 进入 S6/S9，**禁止重新导入旧 JSONL**，仅允许经校验匹配的备份恢复 |
| **C5** | 切换完成且已产生新写入后用户请求回退 | 新库 `post_cutover_write_count > 0` | **严禁直接删标记回退**；必须先对当前新库执行完整备份并显式披露将丢失的新增写入范围，仅在单独授权下从迁移前旧格式备份恢复 |

### 4.4 完整备份协议与可分享导出的边界

- **完整备份（Full Backup，Schema `tinyharness.session-store-backup/2`）**：
  - **必含内容**：
    1. `session-store.db`：必须经 SQLite **在线备份 API**（`SqliteConnection.BackupDatabase`）生成一致快照，确保 WAL 中已提交但尚未 checkpoint 的页面完整进入目标库，**严禁直接拷贝活动主库文件**；
    2. `attachments/<sessionId>/<attachmentId>.original`：备份快照时刻 `session_attachment` 中全部活跃外部原件；
    3. `markers/session-content-authority.json` 与 `markers/session-store-migration.json`（只读快照副本）；
    4. `backup-manifest.json`：记录 `BackupFormatVersion`、`BackupKind`（`OrganizationOnly`、`AuthoritativeRestorable` 或 `FaultPreservationSnapshot`）、`StoreIdentity`、`SqliteSchemaVersion`、`SessionContentFormatVersion`、`DbCutoverState`、`OrganizationMigrationId`、`ContentMigrationId`、`OrgMarkerSha256`、`ContentAuthorityMarkerSha256`、`CreatedUtc`、`DbSha256`、`DbByteLength`、`DbMaxCommitSummary` 及全部附件清单 `(SessionId, AttachmentId, RelativePath, MimeType, ByteLength, Sha256)`。
  - **备份用途与标记/库一致性规则**：
    - `OrganizationOnly`（仅组织数据库备份）：对应 **S2**（DB=`None` + 生产 v1 组织标记 + 无正文标记），仅含组织业务库与 v1 标记，**不含旧 JSONL 与旧 `.images/` 原件**；默认完整会话恢复入口 `VerifyForRestore` 必须拒绝（即使篡改清单 `BackupKind` 也须按实际库与标记重新判定并拒绝），仅允许通过显式用途入口 `VerifyForPurpose(..., BackupKind.OrganizationOnly)` 校验组织库自身完整性；
    - `AuthoritativeRestorable`（可直接恢复为完整会话正常权威状态）：仅允许 **S7**（DB=`Completed` + 冻结 v2 组织标记 + 正文标记 `Completed`）；
    - `FaultPreservationSnapshot`（可保全的故障现场快照）：允许 **S3**（DB=`None`/`Importing` + v1 + 正文 `Importing`）、**S4**（DB=`Importing`/`Switching` + v1 + 正文 `Switching`）、**S5**（DB=`Completed` + v1/v2 + 正文 `Switching`）；默认恢复入口 `VerifyForRestore` 明确拒绝，仅允许通过 `VerifyForPurpose(..., BackupKind.FaultPreservationSnapshot)` 核验；
    - **旧来源保全边界**：S2 及 S3～S5 在真实迁移完成切换前，仍须独立保全旧 `.session.jsonl`、旧 `.images/` 及相关旧来源文件；R1-B 仅冻结分类与契约校验，真实旧格式完整备份与迁移执行归属 R5；
    - 缺失必需 `OrganizationMigrationId` / `ContentMigrationId`、两份标记与数据库 `store_meta` 或清单迁移身份不符、S7 仍使用 v1 组织标记或其余非法状态组合一律拒绝。
  - **隔离目录恢复验证**：备份创建后必须在独立临时验证目录中核验：① `backup-manifest.json` 完整可解析；② `session-store.db` 的 `PRAGMA integrity_check`、`PRAGMA foreign_key_check`、表结构、`StoreIdentity` 与版本；③ 库内全部活跃 `session_attachment` 与清单和物理文件逐一匹配（字节长 + SHA-256）；未通过前不得宣告备份成功。
  - **恢复前提**：目标 store 必须持租约、停止其他读写、先保全原库 `pre-restore-<unixms>` 副本并隔离旧 `-wal`/`-shm`（沿用既有 `SessionStoreBackup` 与 `SessionStoreRestoreRecovery` 协议）；清单缺失、身份不符、版本不支持、任一附件缺失或 SHA-256 失配一律拒绝恢复。
  - **长路径预算**：备份与恢复校验路径长度时必须计入最长临时后缀（`.pre-restore-<13位unixms>`、`.quarantine-<32位hex>-wal` 与 Windows `win32-longpath` 前缀）。
  - **保留策略**：恢复与迁移永不自动删除原始旧文件或用户备份目录；仅清理可重建的 `session-index.db` 及其 `-wal`/`-shm`。
- **完整备份 vs 可分享导出（Shareable Export）**：
  - **完整备份**包含本地原文、`opaque` 受保护数据、完整工具输出与附件，**不可脱敏**，仅用于同机/受信任环境灾难恢复，不得直接对外分享；
  - **可分享导出**必须走显式脱敏出口（排除 `opaque`、按 [持久化设计 §4.4](session-persistence-design.md#44-按用途和出口处理脱敏) 脱敏敏感字段），并明确标注不可用于严格协议续聊或业务库恢复。

---

## 5. 存储错误分类与决策矩阵

在既有 `SessionStoreFailureKind`（`TinyHarness.Core/Exceptions/SessionStoreFailureKind.cs`）基础上，冻结覆盖会话正文存储的 17 类完整错误分类（含独立 `BudgetExceeded`）：

| 错误类别 | 典型底层原因（SQLite / OS / 契约） | 允许重试 | 重试幂等前提 | 允许继续读 | 允许继续写 | 需要动作 | 保留原始错误 |
| --- | --- | :---: | --- | :---: | :---: | --- | :---: |
| `LockConflictOrBusy` | `SQLITE_BUSY(5)` / `SQLITE_LOCKED(6)` / 租约或文件锁冲突 | 有界重试 | 写操作仅在**同一稳定 `CommitId`** 且未进入 `UncertainCommitOutcome` 时允许 | 视锁释放 | 仅幂等重试 | 耗尽后上报，不关闭锁 | 是 |
| `ReadOnly` | `SQLITE_READONLY(8)` / 只读卷 | 否 | — | 是（若只读一致） | **否** | 上报只读介质 | 是 |
| `DiskFull` | `SQLITE_FULL(13)` / `ERROR_DISK_FULL` | 否 | — | 是（若未损坏） | **否** | 上报空间不足，writer 停写 | 是 |
| `PathTooLong` | `PathTooLongException` / 超出 VFS 或系统路径预算 | 否 | — | 否（该路径） | **否** | 上报路径超限（含临时文件名预算） | 是 |
| `AccessDenied` | `SQLITE_PERM(3)` / `SQLITE_AUTH(23)` / `UnauthorizedAccessException` | 否 | — | 否 | **否** | 上报权限不足 | 是 |
| `IoFailure` | `SQLITE_IOERR(10)` / `SQLITE_CANTOPEN(14)` / `IOException` | 否（写） | 读可在未损坏时显式重试；写后进入不确定态 | 视状态 | **否** | 写 I/O 失败转 `UncertainCommitOutcome` 核对 | 是 |
| `BudgetExceeded` | 整轮复制超 8 MiB、页或单项正文超预算 | 否 | — | 是 | 是 | 返回明确超限错误或分段切片读取，不笼统归为 I/O 故障 | 是 |
| `DataCorruption` | `SQLITE_CORRUPT(11)` / `SQLITE_NOTADB(26)` / 外键或结构残缺 / 投影与事件矛盾 | **否** | — | **否** | **否** | **显式检查与备份恢复**，禁止清空建空库 | 是 |
| `UnsupportedVersion` | `schema_version > 3` / 未知 `content_format_version` / 未知标记 schema | **否** | — | **否** | **否** | 提示升级程序，禁止降级或改写 | 是 |
| `IdentityOrOwnershipConflict` | `StoreIdentity` 不符 / 跨 Session/Turn/Run 归属冲突 / `CommitId` 载荷冲突 / `SQLITE_CONSTRAINT(19)` | **否** | — | 视范围 | **否** | 拒绝冲突写入或要求显式核对 | 是 |
| `InconsistentMigrationState` | 切点 C2/C3/C4/S6/S9 / 外部标记与库内状态矛盾 | **否** | — | **否** | **否** | 显式续作迁移或备份恢复，**禁止回退旧源** | 是 |
| `AttachmentMissingOrDamaged` | 原图文件缺失、大小不符、魔数或 SHA-256 失配 | **否** | — | 纯文本可读；含该图严格续聊**否** | 新写入不覆盖原引用 | 显式报告受影响附件，不静默跳过 | 是 |
| `StaleOrInvalidCursor` | 游标代次/身份/`StoreEpoch` 过期、行版本变化、会话已删除 | 否（原游标） | — | 是（需重建游标） | — | **按稳定键重新定位**或放弃已删除会话 | 是 |
| `UncertainCommitOutcome` | 提交阶段超时、I/O 中断、确认响应丢失 | **禁止盲目重提** | 必须先只读按 `CommitId` 核对；确认未提交前不得重提，**绝不重放外部工具** | 仅只读核对 | **否（writer 毒化停写）** | 重开按 `CommitId` 核对，无法证明则保守阻断 | 是 |
| `CancelledBeforeExecution` | 调用前 `CancellationToken` 已取消 | 是（调用方） | 尚未触碰数据库事务 | 是 | 是 | 正常返回取消，不毒化 writer | 是 |
| `CancelledDuringExecution` | SQL/I/O 执行中途触发取消 | **禁止假定已回滚** | 按 `UncertainCommitOutcome` 处理：必须只读核对 `CommitId` | 仅只读核对 | **否（先核对）** | **取消等待 ≠ 事务已回滚**；先核对再决定 | 是 |
| `CancelledAfterCommit` | 事务已提交成功后返回前检测到取消 | **不重试（已生效）** | — | 是 | 是 | 返回已提交事实或标明已提交，不得误报回滚 | 是 |

**全局禁令**：任何错误处理路径均**禁止**静默降级、回退旧 JSONL 来源、清空业务库重建、关闭文件/数据库锁或降低 `synchronous=FULL` 等级；所有上层包装异常必须保留原始 `InnerException` 或原始错误码与上下文（不含凭据）。

---

## 6. 旧客户端误写保护方案

### 6.1 旧客户端实际访问路径核实（基于生产源码）

经核对 `SessionStorePaths`、`SessionLogStore.cs`、`SessionStoreAuthority.cs`、`SessionStoreDatabase.cs`、`SessionImageFiles.cs` 与 `SessionStoreMigration.cs`，旧客户端按版本分为两代，各自访问的路径与锁如下：

| 旧客户端代次 | 实际读写路径 | 识别的标记与锁 | **实测/源码确认的漏洞** |
| --- | --- | --- | --- |
| **G1：组织迁移感知旧客户端**（当前仓库代码） | `<store>/session-store-migration.json`、`<store>/session-store.db`（仅认 `schema_version <= 2`）、`<store>/<sid>.session.jsonl`、`<store>/<sid>.lock`、`<store>/<sid>.images/`、`<store>/session-index.db` | 识别 `session-store-migration.json`（仅认 `schema = tinyharness.session-store-migration/1`）与 `session-store.db` v2；`SessionStoreWriter.UsesBusinessPlacementAsync` 在标记 `Damaged`/`InProgress` 时调用 `ThrowIfBlocked` 拒绝写入 | 若仅升级 `session-store.db` 到 v3 而保留 `session-store-migration/1` (`Completed`) 与原 `.session.jsonl`，G1 续写既有 `.session.jsonl` 时若不触发归属写入，**可能绕过 `session-store.db` 检查直接向旧 `.session.jsonl` 追加** |
| **G0：更早期旧客户端**（组织迁移之前） | 直接读写 `<store>/<sid>.session.jsonl`、`<store>/<sid>.lock`、`<store>/<sid>.images/`、`<store>/projects.json`、`<store>/archived-sessions.json`、`<store>/pinned-items.json` | **完全不认识** `session-store-migration.json`、`session-content-authority.json`、`session-store-migration.lock` 和 `session-store.db` | 会忽略一切新标记与新锁，并可能在 `<store>` 中重新创建缺失的 `.session.jsonl` 或 JSON 文件 |

### 6.2 确定的多层保护方案（物理隔离 + 协议阻断 + 漂移检测）

单靠新增字段或新锁无法防住 G0/G1 旧客户端。R1-B 冻结四项协同机制：

1. **迁移期间检测活动旧写者（兼容 G0 与 G1）**：
   - 预检除获取 `session-store-migration.lock` 外，必须逐个以独占方式尝试打开待迁移会话的传统 `<store>/<sessionId>.lock`（与 `SessionStoreWriter` 相同的锁文件）。
   - 任一 `<sessionId>.lock` 被占用即立即以 `LockConflictOrBusy` 中止迁移；切换发布前再次复核全部旧源文件指纹，防止切换窗口内被修改。
2. **协议阻断 G1 旧客户端（经真实生产代码验证）**：
   - 业务库 `session-store.db` 升至 `schema_version = 3`：G1 的 `SessionStoreDatabase.GetAvailabilityAsync()` 立即判定 `Unsupported`，阻断全部业务库读写。
   - 切换完成时将 `session-store-migration.json` 的 `schema` 升级为 `tinyharness.session-store-migration/2`（新客户端完全识别，G1 按未知 schema 判定为 `MarkerDamaged` → `SessionStoreMode.Blocked`）：使 G1 的 `SessionStoreAuthority.ResolveAsync` 返回 `Blocked`，从而让 `SessionStoreWriter` 在任何新建或续写提交前即刻抛出阻断异常。
3. **物理路径隔离（保护新权威数据，隔离 G0 与 G1）**：
   - **归档隔离已迁移 `.session.jsonl`**：切换完成并验证备份后，将已迁移的 `<store>/<sessionId>.session.jsonl` 从 `<store>` 根移至 `<store>/.legacy-jsonl-archive/<migrationId>/`（保留原件不删除）。G0/G1 枚举 `<store>/*.session.jsonl` 时不再看到已迁移会话，无法对已迁移会话静默追加分叉。
   - **隔离新图片原件目录**：新权威模式的图片原件存放于 `<store>/content-v2/images/<sessionId>/<attachmentId>.original`，与旧 `<store>/<sessionId>.images/` 物理分离；旧图片目录归档至 `<store>/.legacy-jsonl-archive/<migrationId>/images/`。
   - **保护新权威文件**：`session-store.db`（v3）、`session-content-authority.json` 与 `content-v2/` 不被 G0 读取或写入，彻底隔离新权威数据。
4. **旧根目录漂移检测（发现 G0 重建文件/目录，防止静默分叉）**：
   - `session-content-authority.json` 在切换完成时记录 `LegacyRootSnapshot`（记录 `<store>` 根下全部旧路径的基线集合与指纹，其中已归档的 live `.session.jsonl` 列表为空）。
   - 新客户端每次打开 store 或执行核对时扫描 `<store>` 根下的旧文件模式（`*.session.jsonl`、`*.images`、`projects.json`、`archived-sessions.json`、`pinned-items.json`）。
   - 一旦发现 G0 旧客户端重新创建了新的 `.session.jsonl`、`.images` 目录或改写了旧 JSON 文件，立即报告 `LegacySourceModifiedAfterCutover` 告警（状态 S8）：**绝不静默合并、绝不双写、绝不自动删除该文件**，保护新权威库不被污染，同时明确提示用户排查旧客户端残留。

### 6.3 恢复、回退与验证诚实边界

- **恢复**：从完整备份恢复新权威库时，保留 `.legacy-jsonl-archive/` 与新 `content-v2/images/` 隔离边界，重新核对 `LegacyRootSnapshot`。
- **回退**：仅在用户明确授权并先对当前新库完成完整备份后，方可使用迁移前旧格式备份恢复旧目录结构，并显式披露切换后新增写入的丢失风险。
- **验证边界声明**：
  - **已验证（本阶段）**：真实 `SessionStoreDatabase`（v2 代码）对 v3 库返回 `Unsupported`；真实 `SessionStoreAuthority.ResolveAsync`（当前代码）对 `migration/2` 标记返回 `Blocked`；真实 `<sessionId>.lock` 占用检测；模拟 G0 客户端在 `<store>` 重建 `.session.jsonl` / `projects.json` 时被漂移检测准确捕获且不污染新库。
  - **尚未验证（留待 R5/R6）**：真实编译的旧版本二进制程序（实际 G0/G1 可执行文件）在多进程并发下打开已切换目录的端到端行为，以及真实操作系统文件锁/断电边界。

---

## 7. 自动化测试覆盖与未验证边界

本阶段在 `TinyHarness.Tests/SessionStorage/Contracts/` 新增四组可执行契约模型与测试：

| 文件 | 覆盖内容 | 验证类型 |
| --- | --- | --- |
| `R1BSchemaContract.cs` + `R1BSchemaAndPersistenceTests.cs` | 真实 SQLite v2→v3 升级、19 张新表 DDL/PK/UNIQUE/FK/CHECK、7 个索引、20 个触发器、五类权威事件表与 `batch_event_slot` 双向 1:1 映射、`session_lifecycle` 测试准备隔离、R1-A 全部核心身份持久化、同 `CommitId` 幂等重放与载荷冲突、墓碑防复活与写入阻断、全主键与不可变身份触发器 | **真实 `Microsoft.Data.Sqlite` 执行验证** |
| `R1BContentAndAttachmentContract.cs` + `R1BContentAndAttachmentTests.cs` | 同源正文共享、异源相同文本隔离、原始换行/空串/缺失值区分、3 条未启动调用协议说明与空 UI 结果差异、禁止从脱敏审计/预览恢复协议输入、附件写入/读取/缺失/损坏/删除/孤立/恢复边界 | 测试侧可执行契约模型 + 临时文件真实 SHA-256/I/O 验证 |
| `R1BQueryWindowContract.cs` + `R1BQueryWindowAndCursorTests.cs` | 会话尾窗、双向翻页无重不漏恒正序、超长单 Run（874 项）独立窗口与分段定位、工具原地结算与 `RowVersion` 一致性/重定位、历史补读不覆盖较新实时终态、失效/跨身份/已删除游标拒绝、超大单项与整轮复制 | 测试侧可执行契约模型 |
| `R1BVersionBackupAndProtectionContract.cs` + `R1BVersionBackupErrorAndProtectionTests.cs` | 版本与外部标记全组合及切点 C1～C5、**真实生产 `SessionStoreMigration.MigrateAsync` 生成 v1 标记与 `ReadMarkerAsync` 校验**、冻结 v2 组织标记与正文权威标记严格 NativeAOT JSON 解析、独立组织/正文迁移身份交叉核对与哈希自洽语义冲突测试、**真实 SQLite WAL 在线 `BackupDatabase`** + 外部附件清单双向对账 + `OrganizationOnly`/`AuthoritativeRestorable`/`FaultPreservationSnapshot` 三态分离、17 类存储错误分类与取消三阶段及提交结果未知、**真实当前 `SessionStoreDatabase`/`SessionStoreAuthority` 阻断实测** + 模拟 G0 重建文件漂移检测 | **真实 SQLite WAL 在线备份 + 真实生产 `SessionStoreMigration`/`SessionStoreDatabase`/`SessionStoreAuthority` 实测** + 契约模型 |

**本阶段明确尚未验证的行为**：
1. 真实生产 SQLite 写入路径的并发写竞争、WAL 峰值与 checkpoint 耗时（留待 R2）。
2. R1-C 双后端统一测试适配器（JSONL vs 目标契约逐项对账）与全量 22 种旧记录端到端转换（**已在 R1-C 完成并通过独立 Review**，详见 [R1-C 双后端契约对照](session-storage-r1c-contract.md)）。
3. 真实历史旧版本二进制可执行文件对已切换目录的并发打开与误写拦截（留待 R5/R6）。
4. 真实断电、跨进程 `SIGKILL` 与真实 Desktop GUI 滚动帧率/锚点回归（留待 R4/R6）。

---

## 8. 移交 R2 及后续阶段的明确事项

- **R1-C 承接结果（已完成，通过独立 Review）**：
  - 已复用 `R1BQueryWindowContract` 与 `R1-A` 状态机建立统一双后端契约执行入口；
  - 已将既有 `SessionHistoryCatalog` / `SessionStoreReader` 适配为 JSONL 参考后端，与 R1-A/R1-B 契约完成全量 22 种旧记录、工具矩阵、历史查询与双协议对照（详见 [R1-C 双后端契约对照](session-storage-r1c-contract.md)）。
- **移交 R2**：
  - 以 `R1BSchemaContract` 中的 v2→v3 DDL 作为隔离临时业务库 schema 起点；
  - 实测 `EXPLAIN QUERY PLAN` 验证首批索引无全表扫描/深页扫描，测量单库跨会话写竞争、WAL 增长与 R0 阈值对照。
- **移交 R3～R5**：
  - R3 接入生产 `ChatSessionHost`/`AgentLoop` 事务 A/B、正文共享、MCP 图片原子意图与错误分类；
  - R4 将 Desktop 历史窗口与长 Run 内部窗口接入 §3 查询游标契约；
  - R5 实现真实迁移、S2/S3～S5 迁移前旧 JSONL 与旧 `.images/` 完整保全备份、S7 完整备份 v2、旧客户端保护切换与真机/旧二进制兼容性验收。
