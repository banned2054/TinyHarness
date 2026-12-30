using TinyHarness.Core.Models.Permissions;

namespace TinyHarness.Core.Models.Persistence;

/// <summary>
///     <para>
///         会话列表摘要：只承载列表与会话行实际消费的轻量元数据，不携带对话正文、运行事实或可执行授权。
///     </para>
///     <para>
///         A session-list summary carrying only the lightweight metadata the list and session rows consume, without
///         conversation content, run facts, or executable authorization.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         权威来源仍是会话 JSONL；摘要只是可重建投影，<see cref="CommitSequence" /> 与 <see cref="IndexedBytes" />
///         必须对应同一来源快照中最后完整有效批次。标题优先使用已保存名称，否则取首回合用户输入首行，可能包含用户内容。
///     </para>
///     <para>
///         The session JSONL stays authoritative; the summary is a rebuildable projection whose
///         <see cref="CommitSequence" /> and <see cref="IndexedBytes" /> must match the last complete valid batch of
///         one source snapshot. The title prefers a saved name, falling back to the first input line, and may contain user content.
///     </para>
/// </remarks>
public sealed record SessionSummary
{
    public string Id { get; init; } = string.Empty;

    public string WorkspaceRoot { get; init; } = string.Empty;

    /// <summary>
    ///     <para>日志 project-binding 记录的项目归属；未绑定的旧日志为 null，不支持转移。</para>
    ///     <para>Project ownership from the log's project-binding record; null for unbound legacy logs and never transferred.</para>
    /// </summary>
    public string? ProjectId { get; init; }

    public SessionProjectAssignmentState ProjectAssignmentState { get; init; }
        = SessionProjectAssignmentState.PendingInitialization;

    /// <summary>
    ///     <para>侧栏标题：优先使用已保存名称，否则取首回合输入首行（最多 48 字符）；尚无回合时为会话 ID 前 8 位。</para>
    ///     <para>
    ///         Sidebar title: the saved name, otherwise the first input line (48 characters at most), or the first
    ///         8 id characters until a turn exists.
    ///     </para>
    /// </summary>
    public string Title { get; init; } = string.Empty;

    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>
    ///     <para>最后一个已索引批次的提交时间；纯归属维护批次同样推进。</para>
    ///     <para>The commit time of the last indexed batch; ownership-only batches advance it too.</para>
    /// </summary>
    public DateTimeOffset UpdatedUtc { get; init; }

    /// <summary>
    ///     <para>最近一次对话活动时间；纯归属或命名维护批次不推进，排序与归档筛选依赖它。</para>
    ///     <para>
    ///         The latest conversation-activity time; ownership-only or title-only batches do not advance it, and ordering and
    ///         archive filtering depend on it.
    ///     </para>
    /// </summary>
    public DateTimeOffset LastActivityUtc { get; init; }

    public int TurnCount { get; init; }

    /// <summary>
    ///     <para>日志中最近一次权限模式选择；旧日志未记录时为 null。</para>
    ///     <para>The latest journaled permission mode; null for legacy logs without a selection.</para>
    /// </summary>
    public string? PermissionModeName { get; init; }

    /// <summary>
    ///     <para>已索引的最后完整有效批次序号；半行不算完成。</para>
    ///     <para>The last complete valid indexed batch sequence; a partial line never counts.</para>
    /// </summary>
    public long CommitSequence { get; init; }

    /// <summary>
    ///     <para>已索引的日志字节数；必须等于该序号前的完整字节前缀。</para>
    ///     <para>The indexed log byte count; it must equal the complete byte prefix through that sequence.</para>
    /// </summary>
    public long IndexedBytes { get; init; }
}

/// <summary>
///     <para>会话列表的一条轻量条目：摘要或该条目的失败原因；供列表读取与行投影复用。</para>
///     <para>
///         One lightweight session-list entry carrying either a summary or the entry's failure reason, shared by
///         list reads and row projections.
///     </para>
/// </summary>
/// <param name="Id">
///     <para>会话 ID（小写十六进制）。</para>
///     <para>The session id (lowercase hexadecimal).</para>
/// </param>
/// <param name="Summary">
///     <para>读取成功时的会话摘要；失败时为 null。</para>
///     <para>The session summary on success; null on failure.</para>
/// </param>
/// <param name="Error">
///     <para>失败时不含凭据的原因；成功时为 null。</para>
///     <para>The credential-free failure reason; null on success.</para>
/// </param>
public sealed record SessionListScanEntry(string Id, SessionSummary? Summary, string? Error);
