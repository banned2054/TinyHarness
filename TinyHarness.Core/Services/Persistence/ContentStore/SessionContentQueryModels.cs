namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>时间线稳定首次展示坐标，由提交批次序号与批内事件位置联合构成。</para>
///     <para>Stable first-display timeline position composed of commit position and in-batch event index.</para>
/// </summary>
internal readonly record struct SessionContentTimelinePosition(long CommitPosition, int EventIndex)
    : IComparable<SessionContentTimelinePosition>
{
    public int CompareTo(SessionContentTimelinePosition other)
    {
        var cmp = CommitPosition.CompareTo(other.CommitPosition);
        return cmp != 0 ? cmp : EventIndex.CompareTo(other.EventIndex);
    }

    public static bool operator <(SessionContentTimelinePosition left, SessionContentTimelinePosition right) =>
        left.CompareTo(right) < 0;

    public static bool operator >(SessionContentTimelinePosition left, SessionContentTimelinePosition right) =>
        left.CompareTo(right) > 0;

    public static bool operator <=(SessionContentTimelinePosition left, SessionContentTimelinePosition right) =>
        left.CompareTo(right) <= 0;

    public static bool operator >=(SessionContentTimelinePosition left, SessionContentTimelinePosition right) =>
        left.CompareTo(right) >= 0;
}

/// <summary>
///     <para>窗口作用域：主时间线或单个长 Run 内部独立窗口。</para>
///     <para>Window scope: either the main session timeline or an independent window inside a single long run.</para>
/// </summary>
internal sealed record SessionContentWindowScope(bool IsRunInternal, string? RunId = null)
{
    public static readonly SessionContentWindowScope Main = new(false, null);
    internal bool ProcessGroupOnly { get; init; }
    internal SessionContentQueryStore.ImageLocations? Images { get; init; }
    internal CancellationToken ImageReadCancellation { get; init; }

    public static SessionContentWindowScope ForRun(string runId) => new(true, runId);
}

/// <summary>
///     <para>强类型时间线游标，绑定存储身份、会话、选择代次、库纪元、快照上界、作用域及锚点行版本。</para>
///     <para>Strongly-typed timeline cursor binding store identity, session, selection generation, store epoch, snapshot upper bound, scope, and anchor row version.</para>
/// </summary>
internal sealed record SessionContentTimelineCursor(
    string                         StoreIdentity,
    string                         SessionId,
    long                           SelectionGeneration,
    long                           StoreEpoch,
    long                           SnapshotUpperCommitPosition,
    SessionContentWindowScope      Scope,
    SessionContentTimelinePosition AnchorPosition,
    string                         AnchorDisplayEntryId,
    long                           AnchorRowVersion);

/// <summary>
///     <para>时间线展示行记录；工具原地结算推进 <c>LastSettledCommitPosition</c> 与 <c>RowVersion</c>。</para>
///     <para>Timeline display entry; in-place tool settlement advances <c>LastSettledCommitPosition</c> and <c>RowVersion</c>.</para>
/// </summary>
internal sealed record SessionContentTimelineEntry(
    string                         DisplayEntryId,
    SessionContentTimelinePosition FirstPosition,
    long                           LastSettledCommitPosition,
    long                           RowVersion,
    string                         TurnId,
    string?                        RunId,
    string?                        InvocationId,
    string                         Kind,
    string                         Summary,
    string?                        BodyText,
    string?                        ReasoningText            = null,
    SessionContentToolOutcome      ToolOutcome              = SessionContentToolOutcome.Pending,
    bool                           IsBodyOmittedDueToBudget = false)
{
    internal string? ImageInputId { get; init; }
    /// <summary>
    ///     <para>是否存在独立可见推理正文（来自 reasoning_content_id 元数据；窗口不物化正文时区分“无推理”与“未加载”）。</para>
    ///     <para>Whether visible reasoning body exists (metadata from reasoning_content_id); distinguishes absent from not-yet-loaded when windows omit bodies.</para>
    /// </summary>
    public bool HasReasoning { get; init; }
    internal bool? BusinessSucceeded { get; init; }
    internal string? CallId { get; init; }
    internal string? ToolName { get; init; }
    internal string? Capability { get; init; }
    internal string? Approval { get; init; }
    internal string? NotStartedReason { get; init; }
    internal string? McpServerId { get; init; }
    internal string? McpOriginalToolName { get; init; }
    internal string? PreparationError { get; init; }
    internal bool HasArguments { get; init; }
    internal string? PreparationSummary { get; init; }
    internal string? ExecutionPolicy { get; init; }
    internal IReadOnlyList<string>? TargetPaths { get; init; }
    internal int? ExitCode { get; init; }
    internal bool TimedOut { get; init; }
    internal bool OutputTruncated { get; init; }
    internal bool OutputIncomplete { get; init; }
    internal string? OutputWarning { get; init; }
}

/// <summary>
///     <para>单条超过页正文预算时的结构化报告项。</para>
///     <para>Structured report entry for a single item exceeding the body byte budget.</para>
/// </summary>
internal sealed record SessionContentOversizedBodyItem(string DisplayEntryId, int ActualUtf8Bytes, int BudgetBytes);

/// <summary>
///     <para>尚未落盘的内存回复段，供整轮复制按稳定 <c>DisplayEntryId</c> 去重合并。</para>
///     <para>An unflushed in-memory reply segment merged into turn copy with stable <c>DisplayEntryId</c> deduplication.</para>
/// </summary>
internal sealed record SessionContentUnflushedReplySegment(
    string                         DisplayEntryId,
    SessionContentTimelinePosition Position,
    string                         TurnId,
    string?                        RunId,
    string                         Kind,
    string                         BodyText);

/// <summary>
///     <para>长 Run 轻量分段索引项，用于快速定位到指定逻辑位置。</para>
///     <para>Lightweight run-segment descriptor enabling fast jump positioning without page-by-page scanning.</para>
/// </summary>
internal sealed record SessionContentRunSegmentDescriptor(
    int                            SegmentIndex,
    int                            StartOrdinal,
    int                            Count,
    SessionContentTimelinePosition FirstPosition,
    SessionContentTimelinePosition LastPosition);

/// <summary>
///     <para>有界时间线窗口结果，条目始终正序。</para>
///     <para>Bounded timeline window result with entries always in forward order.</para>
/// </summary>
internal sealed record SessionContentTimelineWindowResult(
    IReadOnlyList<SessionContentTimelineEntry>     Items,
    bool                                           HasEarlier,
    bool                                           HasLater,
    SessionContentTimelineCursor?                  EarlierCursor,
    SessionContentTimelineCursor?                  LaterCursor,
    long                                           SnapshotUpperCommitPosition,
    bool                                           ContainsPostSnapshotSettlements,
    IReadOnlyList<string>                          PostSnapshotSettledEntryIds,
    IReadOnlyList<SessionContentOversizedBodyItem> OversizedItems);

/// <summary>
///     <para>批量正文详情读取结果；超限单项隔离报告，不阻断同批其他行。</para>
///     <para>Batch body read result isolating oversized items without blocking sibling rows.</para>
/// </summary>
internal sealed record SessionContentBatchBodyReadResult(
    IReadOnlyDictionary<string, string?>           Bodies,
    IReadOnlyList<SessionContentOversizedBodyItem> OversizedItems);

/// <summary>
///     <para>UTF-16 代理对安全的正文切片结果。</para>
///     <para>UTF-16 surrogate-pair-safe body slice result.</para>
/// </summary>
internal sealed record SessionContentBodySliceResult(string Text, int NextCharOffset, bool HasMore);

/// <summary>
///     <para>会话列表键集游标，绑定最后一条位置键与首页快照上界以保证跨页稳定排序。</para>
///     <para>Session list keyset cursor binding the last position key and first-page snapshot upper bound for stable paging.</para>
/// </summary>
internal sealed record SessionContentSessionListCursor(long LastActivityUtc, string SessionId, long UpperLastActivityUtc);

/// <summary>
///     <para>有界会话列表页；不携带正文或协议消息。</para>
///     <para>Bounded session list page carrying neither bodies nor protocol messages.</para>
/// </summary>
internal sealed record SessionContentSessionListPage(
    IReadOnlyList<SessionContentSessionListItem> Items,
    bool                                        HasMore,
    SessionContentSessionListCursor?            NextCursor);

/// <summary>
///     <para>会话列表与首屏元数据摘要（不加载协议消息或正文）。</para>
///     <para>Session list and first-screen metadata summary without loading protocol messages or bodies.</para>
/// </summary>
internal sealed record SessionContentSessionListItem(
    string  SessionId,
    string  WorkspaceRoot,
    string  InitialModelId,
    string? Title,
    bool    TitlePendingGeneration,
    long    LastCommitPosition,
    int     CompleteProtocolBoundary,
    long    AcknowledgedThroughCommitPosition,
    string? ActiveRunId,
    long    CreatedUtc,
    long    UpdatedUtc,
    long    LastActivityUtc);

/// <summary>
///     <para>严格续聊恢复所需的协议消息分段。</para>
///     <para>Protocol message part loaded for strict resume recovery.</para>
/// </summary>
internal sealed record SessionContentProtocolPartSnapshot(
    int     PartIndex,
    string  PartKind,
    string? BodyText,
    string? ProtocolItemId,
    string? Phase,
    string? OpaqueSha256,
    string? RunId,
    string? InvocationId,
    string? ToolCallId,
    string? ToolName)
{
    /// <summary>
    ///     <para>正文来源域（用于区分普通文本正文与 protocol_opaque 等受限协议载荷）。</para>
    ///     <para>Body source scope distinguishing plain-text bodies from restricted protocol_opaque payloads.</para>
    /// </summary>
    public string? SourceScope { get; init; }
}

/// <summary>
///     <para>严格续聊恢复所需的协议消息。</para>
///     <para>Protocol message loaded for strict resume recovery.</para>
/// </summary>
internal sealed record SessionContentProtocolMessageSnapshot(
    string                                             MessageId,
    int                                                ProtocolIndex,
    string?                                            RunId,
    string                                             Role,
    string?                                            ToolCallId,
    string?                                            ToolName,
    string?                                            ImageInputId,
    IReadOnlyList<SessionContentProtocolPartSnapshot>  Parts);

/// <summary>
///     <para>严格续聊恢复快照：仅包含已验证完整协议边界内的消息及未确认副作用事实。</para>
///     <para>Strict resume snapshot containing only messages within the verified complete protocol boundary and unsettled side-effect facts.</para>
/// </summary>
internal sealed record SessionContentStrictResumeSnapshot(
    string                                                SessionId,
    string                                                WorkspaceRoot,
    string                                                InitialModelId,
    long                                                  LastCommitPosition,
    int                                                   CompleteProtocolBoundary,
    long                                                  AcknowledgedThroughCommitPosition,
    string?                                               ActiveRunId,
    IReadOnlyList<SessionContentProtocolMessageSnapshot>  EffectiveMessages,
    IReadOnlyList<string>                                 UnsettledUnknownInvocationIds);
