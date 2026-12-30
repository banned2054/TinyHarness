using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Models.Session;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>为生产入口保存项目并在恢复边界补齐旧会话归属；归属不改变执行权限。</para>
///     <para>Saves projects for production entries and binds legacy sessions at the restore boundary without changing permissions.</para>
/// </summary>
public static class SessionProjectBinding
{
    /// <summary>
    ///     <para>
    ///         严格恢复成功后按保存的执行根创建/复用项目，仅在业务库尚缺归属行时插入，随后读回最终归属同步内存。
    ///         不追加 JSONL 归属记录，也不同步独立索引。
    ///     </para>
    ///     <para>
    ///         After strict restoration, creates or reuses a project for the saved execution root, inserts a business
    ///         placement only when the row is missing, and reads back the final placement into memory. No JSONL ownership
    ///         record is appended and no standalone index is synced.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         恢复快照可能早于并发写入：后台初始化或另一个进程可能已写入归属，甚至已显式解绑为 NoProject。
    ///         因此这里不能无条件 UPSERT，否则续聊会覆盖更新后的权威；先到者胜出，本次只镜像最终事实。
    ///     </para>
    ///     <para>
    ///         The restored snapshot can predate concurrent writes: background initialization or another process may
    ///         already have written a placement, or explicitly unassigned the session to NoProject. An unconditional
    ///         upsert here would therefore overwrite the newer authority; the first writer wins and this call only
    ///         mirrors the final fact.
    ///     </para>
    /// </remarks>
    public static async Task BindRestoredAsync(
        string storeDirectory, ChatSession session, CancellationToken cancellationToken)
    {
        if (session.ProjectAssignmentState != SessionProjectAssignmentState.PendingInitialization) return;

        // 先读权威归属，已绑定或已显式无项目时不再创建项目；仅缺行时插入并重新读回最终事实。
        // Read the authoritative placement first: skip project creation when bound or explicitly no-project,
        // and insert only when the row is missing before reading back the final fact.
        var placement = await SessionStorePlacementStore.GetAsync(storeDirectory, session.Id, cancellationToken)
                                                       .ConfigureAwait(false);
        if (placement.State == SessionProjectAssignmentState.PendingInitialization)
        {
            var project = await GetProjectAsync(storeDirectory, session.WorkspaceRoot, cancellationToken)
               .ConfigureAwait(false);
            await SessionStorePlacementStore.TryInitializeProjectAsync(storeDirectory, session.Id, project.Id,
                                                                       cancellationToken).ConfigureAwait(false);
            placement = await SessionStorePlacementStore.GetAsync(storeDirectory, session.Id, cancellationToken)
                                                       .ConfigureAwait(false);
        }

        switch (placement.State)
        {
            case SessionProjectAssignmentState.Project when placement.ProjectId is { } projectId :
                session.BindProject(projectId);
                break;
            case SessionProjectAssignmentState.NoProject :
                session.MarkNoProject();
                break;
            default :
                throw new SessionStoreException(
                                                 $"Session '{session.Id}' still has no placement after the restore binding attempt.");
        }
    }

    private static Task<Project> GetProjectAsync(
        string storeDirectory, string workspaceRoot, CancellationToken cancellationToken)
    {
        var directory = SessionStorePaths.ResolveProtected(storeDirectory, workspaceRoot);
        return ProjectStore.GetOrCreateAsync(ProjectStore.FilePath(directory), workspaceRoot,
                                             cancellationToken : cancellationToken);
    }
}
