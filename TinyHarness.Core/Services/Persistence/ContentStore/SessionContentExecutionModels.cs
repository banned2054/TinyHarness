namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>工具调用执行生命周期阶段（五维状态机第 1 维）。</para>
///     <para>Tool invocation execution lifecycle stage (dimension 1 of the five-dimensional state machine).</para>
/// </summary>
internal enum SessionContentToolLifecycle
{
    Declared,
    Prepared,
    Authorized,
    IntentCommitted,
    Settled
}

/// <summary>
///     <para>工具调用持久化结果状态（五维状态机第 2 维）。</para>
///     <para>Persisted tool invocation outcome state (dimension 2 of the five-dimensional state machine).</para>
/// </summary>
internal enum SessionContentToolOutcome
{
    Pending,
    KnownNotStarted,
    ConfirmedResult,
    UnknownResult,
    Corrupted
}

/// <summary>
///     <para>结构化工具授权结论，禁止仅凭任意非空字符串放行副作用或作为未启动依据。</para>
///     <para>Structured tool authorization status; never infers approval or non-execution from arbitrary strings.</para>
/// </summary>
internal enum SessionContentAuthorizationStatus
{
    None,
    NotRequired,
    PolicyAutoAllowed,
    ExplicitlyAllowed,
    ExplicitlyDenied
}

/// <summary>
///     <para>补丁单文件操作类型。</para>
///     <para>Per-file patch operation kind.</para>
/// </summary>
internal enum SessionContentPatchOperation
{
    Create,
    Modify,
    Delete,
    Rename
}

/// <summary>
///     <para>补丁单文件结果确认状态（confirmed 或 unknown）。</para>
///     <para>Per-file patch confirmation state (confirmed or unknown).</para>
/// </summary>
internal enum SessionContentPatchFileState
{
    Confirmed,
    Unknown
}

/// <summary>
///     <para>补丁工具单文件结果输入。</para>
///     <para>Per-file patch result input for a tool settlement.</para>
/// </summary>
internal sealed record SessionContentPatchFileInput(
    string                       TargetPath,
    SessionContentPatchOperation Operation,
    SessionContentPatchFileState State,
    string?                      DiffText = null);

/// <summary>
///     <para>MCP 图片观察中单张图片的不可变身份引用（多图请求必须完整保留全部图片审计）。</para>
///     <para>Immutable identity reference for a single image in an MCP image observation (multi-image requests must retain all image audits).</para>
/// </summary>
internal sealed record SessionContentMcpImageReferenceFact(
    string InputId,
    string AttachmentId,
    int    Number,
    string Sha256);

/// <summary>
///     <para>MCP 图片观察事实（可作为事务 A 原子意图或事务 B / 宿主预读终态）。</para>
///     <para>MCP image observation fact used as atomic intent in TxA or terminal state in TxB / host pre-read.</para>
/// </summary>
internal sealed record SessionContentMcpImageObservationFact(
    string                                              ObservationId,
    string                                              Key,
    string                                              State,
    string?                                             OutputText      = null,
    string?                                             InputId         = null,
    string?                                             AttachmentId    = null,
    string?                                             Sha256          = null,
    IReadOnlyList<SessionContentMcpImageReferenceFact>? Images          = null,
    string?                                             Profile         = null,
    string?                                             Model           = null,
    string?                                             Endpoint        = null,
    string?                                             Protocol        = null,
    string?                                             ToolCallId      = null,
    string?                                             McpInvocationId = null,
    string?                                             McpMapping      = null,
    string?                                             Question        = null,
    string?                                             Background      = null,
    string?                                             SourceText      = null,
    string?                                             CreatedUtc      = null);

/// <summary>
///     <para>单张外部图片附件的不可变登记元数据。</para>
///     <para>Immutable registration metadata for one external image attachment.</para>
/// </summary>
internal sealed record SessionContentImageAttachmentInput(
    string AttachmentId,
    string RelativePath,
    string MimeType,
    int    ByteLength,
    string Sha256);

/// <summary>
///     <para>含单图或多图的用户图片输入事实（含 <c>SessionImageInputFact</c> 完整元数据 JSON 及全部附件行）。</para>
///     <para>Single- or multi-image user input fact carrying serialized <c>SessionImageInputFact</c> metadata and all attachment rows.</para>
/// </summary>
internal sealed record SessionContentImageInputFact(
    string                                            InputId,
    int                                               ModelEpoch,
    string                                            MetadataJson,
    IReadOnlyList<SessionContentImageAttachmentInput> Attachments);

/// <summary>
///     <para>Assistant 协议消息中的有序文本分段（保留协议项 ID 与 phase）。</para>
///     <para>Ordered text item within an Assistant protocol message preserving protocol item ID and phase.</para>
/// </summary>
internal sealed record SessionContentAssistantTextItemPart(
    string  Text,
    string? ProtocolMessageId = null,
    string? Phase             = null);

/// <summary>
///     <para>Assistant 协议消息中的推理分段（严格区分可读思考与受保护 opaque 载荷）。</para>
///     <para>Reasoning entry within an Assistant protocol message separating readable thinking from protected opaque payloads.</para>
/// </summary>
internal sealed record SessionContentReasoningPart(
    string? Text,
    string? ProtectedData,
    string? ItemId,
    string? OpaqueSha256 = null);

/// <summary>
///     <para>压缩检查点中单条保留用户原话片段引用（绑定稳定消息身份、偏移单位与截取子串 SHA-256）。</para>
///     <para>Single retained user-message span in a compaction checkpoint bound to message identity, offset unit, and excerpt SHA-256.</para>
/// </summary>
internal sealed record SessionContentRetainedSpanInput(
    string MessageId,
    int    ProtocolIndex,
    string OffsetUnit,
    int    StartOffset,
    int    EndOffset,
    string ExcerptSha256);

/// <summary>
///     <para>单次增量业务批次提交请求：仅携带本次新增事实，绝不包含历史前缀数组。</para>
///     <para>Incremental business batch commit request carrying only newly produced facts, never historical prefixes.</para>
/// </summary>
internal sealed record SessionContentBatchRequest(
    string                            SessionId,
    string                            CommitId,
    long?                             ExpectedParentPosition,
    long                              WrittenUtcMs,
    IReadOnlyList<SessionContentFact> Facts);

/// <summary>
///     <para>增量写入事实基类。</para>
///     <para>Base record for incremental write facts.</para>
/// </summary>
internal abstract record SessionContentFact;

/// <summary>
///     <para>创建新用户回合及其真实 <c>protocol_message</c>、用户原文与展示行（可选同批开启新 Run）。</para>
///     <para>Creates a user turn with its real <c>protocol_message</c>, verbatim content, and timeline entry (optionally starting a run in the same batch).</para>
/// </summary>
internal sealed record StartTurnWithUserMessageFact(
    string                        TurnId,
    int                           TurnOrder,
    string                        UserText,
    string                        MessageId,
    int                           ProtocolIndex,
    string                        DisplayEntryId,
    string                        EventId,
    string?                       InitialRunId                  = null,
    int?                          InitialRunOrder               = null,
    long?                         InitialModelSelectionRevision = null,
    SessionContentImageInputFact? ImageInput                    = null,
    bool                          DeferProtocol                 = false) : SessionContentFact;

/// <summary>
///     <para>在同一批次内为已有 Turn 开启新 Run（须与同批真实业务事实共提，不制造占位槽）。</para>
///     <para>Starts a new run for an existing turn inside a batch carrying at least one real authoritative fact.</para>
/// </summary>
internal sealed record StartRunFact(
    string TurnId,
    string RunId,
    int    RunOrder,
    long?  ModelSelectionRevision = null) : SessionContentFact;

/// <summary>
///     <para>T1：声明工具调用（写入 <c>tool_call</c>、<c>tool_call_event('Declared')</c> 与首次 <c>timeline_entry('tool')</c>）。</para>
///     <para>T1: Declares a tool call (<c>tool_call</c>, <c>tool_call_event('Declared')</c>, and initial <c>timeline_entry('tool')</c>).</para>
/// </summary>
internal sealed record DeclareToolCallFact(
    string  TurnId,
    string  RunId,
    string  InvocationId,
    string  CallId,
    int     DeclarationOrdinal,
    int     RoundIndex,
    string  ToolName,
    string  DisplayEntryId,
    string? ArgumentsJson,
    string  EventId,
    bool    Synthetic = false) : SessionContentFact;

/// <summary>
///     <para>T2：记录工具准备与能力分类（副作用严格由 <c>ToolCapabilities.IsReadOnly</c> 推导）。</para>
///     <para>T2: Records tool preparation and capability classification (side effects strictly derived via <c>ToolCapabilities.IsReadOnly</c>).</para>
/// </summary>
internal sealed record PrepareToolCallFact(
    string TurnId,
    string RunId,
    string InvocationId,
    string CallId,
    string ToolName,
    string Capability,
    string Summary,
    bool   RequiresMcpImageObservationIntent,
    string EventId,
    string? ExecutionPolicy = null,
    string? TargetPathsJson = null) : SessionContentFact;

/// <summary>
///     <para>T3：工具准备失败并结算为 <c>KnownNotStarted</c>。</para>
///     <para>T3: Settles a failed tool preparation as <c>KnownNotStarted</c>.</para>
/// </summary>
internal sealed record FailToolPreparationFact(
    string  TurnId,
    string  RunId,
    string  InvocationId,
    string  PreparationError,
    string? ProtocolExplanationText,
    string  EventId,
    string? McpServerId = null,
    string? McpOriginalToolName = null) : SessionContentFact;

/// <summary>
///     <para>T4 / T5：记录结构化授权决定（拒绝时同批结算为 <c>KnownNotStarted</c>，不持久化可执行 grant）。</para>
///     <para>T4 / T5: Records structured authorization decision (settling as <c>KnownNotStarted</c> on denial without persisting executable grants).</para>
/// </summary>
internal sealed record AuthorizeToolCallFact(
    string                            TurnId,
    string                            RunId,
    string                            InvocationId,
    SessionContentAuthorizationStatus Status,
    string                            Outcome,
    string?                           DeniedReason,
    string?                           ProtocolExplanationText,
    string                            EventId,
    string? ExecutionPolicy = null) : SessionContentFact;

/// <summary>
///     <para>
///         T6（事务 A）：派发前原子提交副作用执行意图、初始 <c>UnknownResult</c>、检查原因、
///         已验证完整协议边界切点（对应 <c>CompleteContextSnapshot</c>），以及 MCP 图片调用的原子
///         <c>image-observation(Unknown)</c> 意图。
///     </para>
///     <para>
///         T6 (Transaction A): Atomically commits pre-dispatch side-effect intent, initial <c>UnknownResult</c>,
///         inspection reason, verified complete protocol boundary, and atomic MCP <c>image-observation(Unknown)</c> intent.
///     </para>
/// </summary>
internal sealed record CommitExecutionIntentFact(
    string                                 TurnId,
    string                                 RunId,
    string                                 InvocationId,
    string                                 CallId,
    string                                 ToolName,
    string?                                Capability,
    int                                    CompleteProtocolBoundary,
    string                                 PendingInspectionReason,
    string                                 EventId,
    SessionContentMcpImageObservationFact? McpImageObservationIntent = null,
    string?                                McpObservationEventId     = null) : SessionContentFact;

/// <summary>
///     <para>T7 / T8：确定未启动结算（必须携带非空原因；支持意图后派发前取消并同步结算 MCP 观察）。</para>
///     <para>T7 / T8: Settles a call proven not started (requires non-empty reason; supports post-TxA pre-dispatch cancellation).</para>
/// </summary>
internal sealed record SettleToolKnownNotStartedFact(
    string                                 TurnId,
    string                                 RunId,
    string                                 InvocationId,
    string                                 NotStartedReason,
    string?                                ProtocolExplanationText,
    string                                 EventId,
    SessionContentMcpImageObservationFact? McpObservationTerminal = null,
    string?                                McpObservationEventId  = null) : SessionContentFact;

/// <summary>
///     <para>
///         T9 / T10（事务 B）：明确业务成功或明确业务失败的 <c>ConfirmedResult</c> 结算
///         （含逐文件已确认补丁、同调用双结果正文共享、展示投影与可选 MCP 观察终态）。
///     </para>
///     <para>
///         T9 / T10 (Transaction B): Settles a tool call as <c>ConfirmedResult</c> (explicit success or explicit
///         business failure) with confirmed per-file patches, same-invocation dual-result sharing, timeline update,
///         and optional MCP observation terminal state.
///     </para>
/// </summary>
internal sealed record SettleToolConfirmedResultFact(
    string                                        TurnId,
    string                                        RunId,
    string                                        InvocationId,
    bool                                          Succeeded,
    string?                                       ProtocolResultText,
    string?                                       UiResultText,
    string?                                       StdoutText,
    string?                                       StderrText,
    int?                                          ExitCode,
    bool                                          TimedOut,
    bool                                          OutputTruncated,
    IReadOnlyList<SessionContentPatchFileInput>?  PatchFiles,
    string                                        EventId,
    SessionContentMcpImageObservationFact?        McpObservationTerminal = null,
    string?                                       McpObservationEventId  = null,
    string?                                       ExecutionPolicy = null,
    string?                                       OutputWarning = null,
    bool                                          OutputIncomplete = false) : SessionContentFact;

/// <summary>
///     <para>
///         T11（事务 B）：执行不完整、中断或含未知补丁文件的 <c>UnknownResult</c> 结算，保持检查阻断。
///     </para>
///     <para>
///         T11 (Transaction B): Settles an incomplete, interrupted, or partially unknown-patch tool execution as
///         <c>UnknownResult</c>, preserving the inspection block.
///     </para>
/// </summary>
internal sealed record SettleToolUnknownResultFact(
    string                                        TurnId,
    string                                        RunId,
    string                                        InvocationId,
    bool?                                         Succeeded,
    bool                                          ExecutionIncomplete,
    bool                                          OutputIncomplete,
    string?                                       OutputWarning,
    string                                        Reason,
    string?                                       ProtocolResultText,
    string?                                       UiResultText,
    string?                                       StdoutText,
    string?                                       StderrText,
    IReadOnlyList<SessionContentPatchFileInput>?  PatchFiles,
    string                                        EventId,
    SessionContentMcpImageObservationFact?        McpObservationTerminal = null,
    string?                                       McpObservationEventId  = null) : SessionContentFact;

/// <summary>
///     <para>协议 Assistant 消息中声明的显式工具调用引用（携带 <c>InvocationId</c> 与 <c>CallId</c>，避免跨轮次同 <c>CallId</c> 歧义）。</para>
///     <para>Explicit tool call reference declared in an Assistant protocol message carrying both <c>InvocationId</c> and <c>CallId</c> to avoid cross-round ambiguity.</para>
/// </summary>
internal sealed record SessionContentDeclaredToolPart(
    string InvocationId,
    string CallId);

/// <summary>
///     <para>协议消息的附加展示时间线分段（用于多段 Assistant 文本逐条写入 <c>timeline_entry</c>）。</para>
///     <para>Additional display timeline entry for a protocol message (persists each Assistant text item as its own <c>timeline_entry</c>).</para>
/// </summary>
internal sealed record SessionContentDisplayEntryPart(
    string DisplayEntryId,
    string TimelineEntryKind,
    int    TextItemIndex);

/// <summary>
///     <para>追加规范协议消息并在全部工具配齐时推进完整协议边界。</para>
///     <para>Appends a canonical protocol message and advances the complete protocol boundary only when paired.</para>
/// </summary>
internal sealed record AppendProtocolMessageFact(
    string?                                             RunId,
    string                                              MessageId,
    int                                                 ProtocolIndex,
    string                                              Role,
    string?                                             TextContent,
    string?                                             ToolCallId               = null,
    string?                                             ToolName                 = null,
    IReadOnlyList<string>?                              DeclaredToolCallIds      = null,
    string?                                             TurnIdForTimeline        = null,
    string?                                             DisplayEntryId           = null,
    string?                                             TimelineEntryKind        = null,
    bool                                                AdvanceCompleteBoundary  = false,
    string                                              EventId                  = "",
    IReadOnlyList<SessionContentDeclaredToolPart>?      DeclaredTools            = null,
    string?                                             ToolInvocationId         = null,
    IReadOnlyList<SessionContentAssistantTextItemPart>? TextItems                = null,
    IReadOnlyList<SessionContentReasoningPart>?         ReasoningParts           = null,
    string?                                             VisibleReasoningText     = null,
    string?                                             ImageInputId             = null,
    IReadOnlyList<SessionContentDisplayEntryPart>?      AdditionalDisplayEntries = null) : SessionContentFact;

/// <summary>
///     <para>Run 收尾事实：记录终态、统计、用量汇总与最终消息引用（绝不覆盖更早的工具终态，不接受已结束/已脱离 Run）。</para>
///     <para>Run completion fact recording terminal status, counters, usage totals, and final message reference without overwriting tool outcomes.</para>
/// </summary>
internal sealed record FinishRunFact(
    string  TurnId,
    string  RunId,
    string  Status,
    string? ErrorRedacted,
    string? FinalMessageId,
    int     Steps,
    int     ToolExecutions,
    string? CompletionAuditEventId = null,
    long?   InputTokens            = null,
    long?   OutputTokens           = null,
    string? BudgetJson             = null) : SessionContentFact;

/// <summary>
///     <para>登记含图输入及全部外部附件行（与同批 <c>run-amendment</c> 等真实事件共提）。</para>
///     <para>Registers a user image input and all external attachment rows alongside an authoritative event in the same batch.</para>
/// </summary>
internal sealed record RecordImageInputFact(
    SessionContentImageInputFact ImageInput) : SessionContentFact;

/// <summary>
///     <para>
///         写入上下文压缩检查点（<c>context_checkpoint</c>、<c>context_checkpoint_retained_span</c> 与
///         <c>compaction_summary</c> 正文），将旧 <c>active</c> 检查点推进为 <c>superseded</c>，
///         绝不删除或改写原始 <c>protocol_message</c>。
///     </para>
///     <para>
///         Records a context compaction checkpoint (<c>context_checkpoint</c>, <c>context_checkpoint_retained_span</c>,
///         and <c>compaction_summary</c> blob), superseding any prior <c>active</c> checkpoint without deleting or
///         rewriting original <c>protocol_message</c> rows.
///     </para>
/// </summary>
internal sealed record RecordCompactionCheckpointFact(
    string                                         CheckpointId,
    int                                            FoldStartMessageIndex,
    int                                            FoldEndMessageIndex,
    long?                                          ModelSelectionRevision,
    string                                         SummaryText,
    IReadOnlyList<SessionContentRetainedSpanInput> RetainedSpans,
    string                                         EventId,
    string?                                        AuditEventId = null,
    int?                                           BeforeTokens = null,
    int?                                           AfterTokens  = null) : SessionContentFact;

/// <summary>
///     <para>
///         写入单次可观测模型请求明细（<c>model_request</c>，按 <c>(session_id, request_id)</c> 去重），
///         原始用量缺失保持 <c>NULL</c>、异常 usage 原样保留并标记 <c>inconsistent</c>，预算估算独立存储。
///     </para>
///     <para>
///         Records one observable model request row (<c>model_request</c>, deduplicated by <c>(session_id, request_id)</c>),
///         keeping missing usage as <c>NULL</c>, preserving inconsistent raw usage verbatim with <c>inconsistent</c>
///         trust level, and storing estimated budget tokens separately.
///     </para>
/// </summary>
internal sealed record RecordModelRequestFact(
    string  RequestId,
    string? RunId,
    string  RequestKind,
    string  ModelId,
    string  Protocol,
    string  Outcome,
    long    StartedUtcMs,
    long    EndedUtcMs,
    int?    RawInputTokens,
    int?    RawCachedInputTokens,
    int?    RawOutputTokens,
    int?    RawReasoningTokens,
    string  UsageTrustLevel,
    int?    EstimatedBudgetTokens,
    string  AuditEventId,
    Models.Session.ModelRequestProgress? Progress = null) : SessionContentFact;

/// <summary>
///     <para>
///         显式恢复边界事实：脱离崩溃遗留的悬空活动 Run（不补造 Run 终态）并回退未配对协议尾部至
///         最近已验证完整协议边界，保留全部既有工具事实、<c>UnknownResult</c> 与检查阻断。
///     </para>
///     <para>
///         Explicit recovery boundary fact detaching a dangling active run without fabricating a run status and
///         rewinding unpaired trailing protocol messages to the last verified complete boundary while preserving
///         all prior tool facts, <c>UnknownResult</c>, and inspection blocks.
///     </para>
/// </summary>
internal sealed record RecoverSessionFact(
    string PreviousRunId,
    int    RewoundToProtocolBoundary,
    string Reason,
    string EventId) : SessionContentFact;

/// <summary>
///     <para>T14：独立控制事务提交检查确认，仅覆盖 <c>commit_position &lt;= AcknowledgedThroughCommitPosition</c> 的风险。</para>
///     <para>T14: Independent control transaction recording inspection acknowledgement covering risks up to <c>AcknowledgedThroughCommitPosition</c>.</para>
/// </summary>
internal sealed record AcknowledgeInspectionFact(
    string AcknowledgementId,
    long   AcknowledgedThroughCommitPosition,
    long   AcknowledgedUtcMs,
    string EventId) : SessionContentFact;

/// <summary>
///     <para>宿主独立发起的 MCP 图片预读观察事实（无工具调用 ID，当状态为 <c>Unknown</c> 时参与检查阻断）。</para>
///     <para>Host-initiated MCP image pre-read observation fact (no tool call ID; blocks inspection while <c>Unknown</c>).</para>
/// </summary>
internal sealed record RecordHostMcpImageObservationFact(
    string?                               RunId,
    SessionContentMcpImageObservationFact Observation,
    string                                EventId) : SessionContentFact;

/// <summary>
///     <para>
///         会话级不可变控制与审计事实（如脱敏授权审计 <c>permission-grant-event</c>、工作项 <c>work-item</c>、
///         权限选择/迁移等）；图片观察必须经专用状态机事实写入，不得经此通用控制事实绕过。
///     </para>
///     <para>
///         Session-level immutable control and audit fact (such as redacted <c>permission-grant-event</c>,
///         <c>work-item</c>, and permission selection/migration); image observations must use dedicated state-machine facts.
///     </para>
/// </summary>
internal sealed record RecordControlEventFact(
    string EventKind,
    string PayloadJson,
    string EventId,
    long?  Revision = null) : SessionContentFact;

/// <summary>
///     <para>从磁盘真实 SQLite 读取的单个工具调用五维状态投影快照。</para>
///     <para>Disk-backed five-dimensional state projection snapshot for one tool invocation.</para>
/// </summary>
internal sealed record SessionContentToolCallSnapshot(
    string                                       TurnId,
    string                                       RunId,
    string                                       InvocationId,
    string                                       CallId,
    int                                          DeclarationOrdinal,
    int                                          RoundIndex,
    string                                       ToolName,
    string?                                      Capability,
    bool                                         SideEffects,
    string                                       DisplayEntryId,
    SessionContentToolLifecycle                  Lifecycle,
    SessionContentToolOutcome                    Outcome,
    bool?                                        BusinessSucceeded,
    SessionContentAuthorizationStatus            AuthorizationStatus,
    bool                                         HasDurableIntent,
    bool                                         RequiresMcpImageObservationIntent,
    bool                                         HasMcpImageObservationIntent,
    string?                                      NotStartedReason,
    string?                                      PreparationError,
    string?                                      PendingInspectionReason,
    string?                                      ArgumentsContentId,
    string?                                      ProtocolResultContentId,
    string?                                      UiResultContentId,
    string?                                      StdoutContentId,
    string?                                      StderrContentId,
    long                                         LastOutcomeCommitPosition,
    long                                         RowVersion,
    bool                                         RequiresInspection,
    IReadOnlyList<SessionContentPatchFileInput>  PatchFiles);

/// <summary>
///     <para>从磁盘真实 SQLite 读取的 Run 状态快照。</para>
///     <para>Disk-backed run state snapshot read directly from SQLite.</para>
/// </summary>
internal sealed record SessionContentRunSnapshot(
    string  TurnId,
    string  RunId,
    int     RunOrder,
    string? Status,
    bool    IsDetachedByRecovery,
    int     Steps,
    int     ToolExecutions,
    long    StartedCommitPosition,
    long?   FinishedCommitPosition);

/// <summary>
///     <para>从磁盘真实 SQLite 读取的会话完整状态与资格快照（不依赖内存输入对象）。</para>
///     <para>Disk-backed session state and eligibility snapshot read directly from SQLite without relying on in-memory inputs.</para>
/// </summary>
internal sealed record SessionContentSessionSnapshot(
    string                                         SessionId,
    string                                         WorkspaceRoot,
    string                                         InitialModelId,
    long                                           LastCommitPosition,
    int                                            CompleteProtocolBoundary,
    long                                           AcknowledgedThroughCommitPosition,
    string?                                        ActiveRunId,
    bool                                           RequiresInspection,
    bool                                           CanStrictResume,
    bool                                           CanDispatchSideEffects,
    IReadOnlyList<string>                          UnacknowledgedUnknownInvocations,
    IReadOnlyList<string>                          UnacknowledgedHostMcpObservations,
    IReadOnlyList<SessionContentRunSnapshot>       Runs,
    IReadOnlyList<SessionContentToolCallSnapshot>  ToolCalls,
    int                                            ProtocolMessageCount,
    int                                            ToolCallEventCount,
    int                                            TimelineEntryCount);

/// <summary>
///     <para>补充输入受理时原子写入的用户时间线展示条目（不占 <c>batch_event_slot</c> 槽位）。</para>
///     <para>User timeline entry written atomically when a run amendment is accepted (does not consume a <c>batch_event_slot</c>).</para>
/// </summary>
internal sealed record RecordAmendmentTimelineEntryFact(
    string  TurnId,
    string  DisplayEntryId,
    string  UserText,
    string? ImageInputId = null) : SessionContentFact;

/// <summary>
///     <para>导入旧日志中的独立非工具展示条目（保留原始展示身份、种类、正文、可读推理与图片引用）。</para>
///     <para>Imports a standalone non-tool display entry from legacy history, preserving display id, kind, body, readable reasoning, and image reference.</para>
/// </summary>
internal sealed record RecordImportedTimelineEntryFact(
    string  TurnId,
    string? RunId,
    string  DisplayEntryId,
    string  EntryKind,
    string? Text,
    string? Reasoning    = null,
    string? ImageInputId = null) : SessionContentFact;
