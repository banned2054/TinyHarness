using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Core.Services.Session;

public sealed partial class ChatSessionHost
{
    /// <summary>
    ///     <para>
    ///         可靠解除项目归属后把内存会话转为无项目；归属只写业务库，不追加 JSONL 归属记录，也不同步独立索引。
    ///         在同一写事务内复核权威归属与存储状态：仅当仍属预期项目或缺行时写入显式无项目，已批量解绑时幂等成功，
    ///         并发改归其他项目则拒绝且不改动归属与内存；不改动执行目录、历史或运行权限。
    ///     </para>
    ///     <para>
    ///         Durably removes project ownership and then changes the in-memory session to no-project; ownership is
    ///         written only to the business database, with no JSONL ownership record or standalone index sync. Placement and
    ///         store state are checked inside the same write transaction: explicit no-project is written only when the session
    ///         is still assigned to the expected project or unplaced, an already-unassigned session succeeds idempotently, and
    ///         a concurrent reassignment to another project is refused without changing stored or in-memory ownership. The
    ///         workspace root, history, and execution permissions are unchanged.
    ///     </para>
    /// </summary>
    /// <param name="projectId">
    ///     <para>必须与会话当前归属一致的项目 ID。</para>
    ///     <para>The project id that must match the session's current assignment.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>取消本次归属写入。</para>
    ///     <para>Cancels this ownership write.</para>
    /// </param>
    public async Task UnassignProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        if (Session.ProjectAssignmentState == SessionProjectAssignmentState.NoProject) return;
        if (Session.ProjectId              != projectId ||
            Session.ProjectAssignmentState != SessionProjectAssignmentState.Project)
            throw new InvalidOperationException(
                                                $"Session '{Session.Id}' is not assigned to project '{projectId}'.");
        if (_sessionWriter is null)
            throw new InvalidOperationException($"Session '{Session.Id}' has no persistent journal writer.");

        // v3 与 v2 均在同一写事务内按预期项目条件解绑；事务成功后才同步内存。
        // Both v3 and v2 conditionally unassign in one write transaction and update memory only after commit.
        var v3Database = _sessionWriter switch
        {
            SessionContentStoreWriter v3Writer => v3Writer.Database,
            SessionContentLockedWriter v3LockedWriter => v3LockedWriter.Database,
            _ => null
        };
        if (v3Database is not null)
        {
            await SessionStoreRuntimeOrganization
                 .UnassignFromProjectIfCurrentAsync(v3Database, Session.Id, projectId, cancellationToken)
                 .ConfigureAwait(false);
        }
        else
        {
            var storeDirectory = _sessionWriter.StoreDirectory;
            await SessionStoreAuthority.RequireMigratedAsync(storeDirectory, cancellationToken).ConfigureAwait(false);
            await SessionStorePlacementStore
                 .UnassignFromProjectIfCurrentAsync(storeDirectory, Session.Id, projectId, cancellationToken)
                 .ConfigureAwait(false);
        }

        Session.UnassignProject(projectId);
    }
}
