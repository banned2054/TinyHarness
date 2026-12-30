using TinyHarness.Core.Models.Persistence;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>删除项目时逐会话解除项目归属的结果状态。</para>
///     <para>The result state for removing project ownership from each session.</para>
/// </summary>
public enum SessionProjectUnassignmentStatus
{
    /// <summary>
    ///     <para>会话已转为无项目，或本来就没有该项目归属。</para>
    ///     <para>The session is now unassigned or did not carry the project assignment.</para>
    /// </summary>
    Unassigned,

    /// <summary>
    ///     <para>会话归属当前被占用，需稍后重试。</para>
    ///     <para>The session assignment is currently held and must be retried later.</para>
    /// </summary>
    Pending,

    /// <summary>
    ///     <para>会话归属无法安全解除。</para>
    ///     <para>The session assignment could not be safely removed.</para>
    /// </summary>
    Failed
}

/// <summary>
///     <para>一个会话的项目解除归属结果及必要的失败原因。</para>
///     <para>One session's project-unassignment outcome and any failure reason.</para>
/// </summary>
/// <param name="SessionId">
///     <para>session store 中的会话 ID。</para>
///     <para>The session id in the session store.</para>
/// </param>
/// <param name="Status">
///     <para>该会话的解除归属结果状态。</para>
///     <para>The unassignment status for this session.</para>
/// </param>
/// <param name="Detail">
///     <para>失败或占用的说明；成功时为空。</para>
///     <para>The failure or lock detail; null on success.</para>
/// </param>
public sealed record SessionProjectUnassignmentOutcome(
    string                           SessionId,
    SessionProjectUnassignmentStatus Status,
    string?                          Detail);

/// <summary>
///     <para>当前 store 中与指定项目相关的会话解除归属结果。</para>
///     <para>Unassignment outcomes for sessions associated with a project in the current store.</para>
/// </summary>
/// <param name="Outcomes">
///     <para>已处理或未能处理的会话结果。</para>
///     <para>Session outcomes that were completed or could not be completed.</para>
/// </param>
/// <param name="Cancelled">
///     <para>扫描是否因取消而提前停止。</para>
///     <para>Whether scanning stopped early because it was cancelled.</para>
/// </param>
public sealed record SessionProjectUnassignmentResult(
    IReadOnlyList<SessionProjectUnassignmentOutcome> Outcomes,
    bool                                             Cancelled = false)
{
    /// <summary>
    ///     <para>所有已发现的目标归属均已解除。</para>
    ///     <para>Every discovered assignment to the target project has been removed.</para>
    /// </summary>
    public bool IsComplete => !Cancelled &&
                              Outcomes.All(outcome => outcome.Status == SessionProjectUnassignmentStatus.Unassigned);
}

/// <summary>
///     <para>安全、可重试地将当前 session store 中指定项目的会话归属转为无项目；不修改历史正文与执行目录。</para>
///     <para>
///         Safely and resumably changes sessions assigned to a project in the current store to no-project, preserving
///         history content and workspace roots.
///     </para>
/// </summary>
public static class SessionProjectUnbinder
{
    /// <summary>
    ///     <para>
    ///         迁移完成后的解绑路径：归属只改业务库，把仍指向该项目的归属行显式改为无项目；不读、不写 JSONL
    ///         归属，也不同步独立索引，因此运行中会话不会被写锁阻塞。失败向上抛出并保留删除标记供重试。
    ///     </para>
    ///     <para>
    ///         The post-migration unassignment path: only the business database changes, turning placement rows that
    ///         still reference the project into explicitly no-project; no JSONL ownership is read or written and no
    ///         standalone index is synced, so running sessions are not blocked by a write lock. Failures propagate and
    ///         keep the deletion marker for a retry.
    ///     </para>
    /// </summary>
    /// <param name="storeDirectory">
    ///     <para>要扫描的 session store 目录。</para>
    ///     <para>The session-store directory to scan.</para>
    /// </param>
    /// <param name="projectId">
    ///     <para>需要解除归属的规范项目 ID。</para>
    ///     <para>The canonical project id to unassign.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>请求提前停止扫描与解绑。</para>
    ///     <para>Requests early cancellation of scanning and unassignment.</para>
    /// </param>
    /// <returns>
    ///     <para>每个已检查会话的结果；发生取消时标记为未完成。</para>
    ///     <para>Outcomes for checked sessions, marked incomplete if cancellation occurred.</para>
    /// </returns>
    public static async Task<SessionProjectUnassignmentResult> UnassignAsync(
        string storeDirectory, string projectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        if (!SessionLogProjectBinding.IsValidProjectId(projectId))
            throw new ArgumentException("A project id must contain exactly 32 lowercase hexadecimal characters.",
                                        nameof(projectId));

        var directory = Path.GetFullPath(storeDirectory);
        await SessionStoreAuthority.RequireMigratedAsync(directory, cancellationToken).ConfigureAwait(false);
        return await UnassignFromBusinessStoreAsync(directory, projectId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SessionProjectUnassignmentResult> UnassignFromBusinessStoreAsync(
        string directory, string projectId, CancellationToken cancellationToken)
    {
        var sessionIds = await SessionStorePlacementStore.ListProjectSessionIdsAsync(directory, projectId,
                                                                                   cancellationToken)
                                                        .ConfigureAwait(false);
        if (sessionIds.Count > 0)
            await SessionStorePlacementStore.UnassignProjectAsync(directory, projectId, cancellationToken)
                                            .ConfigureAwait(false);

        return new SessionProjectUnassignmentResult(
                                                    sessionIds.Select(id => new SessionProjectUnassignmentOutcome(
                                                                        id, SessionProjectUnassignmentStatus.Unassigned,
                                                                        null)).ToArray());
    }
}
