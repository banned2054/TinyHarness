using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         SQLite v3 生产权威库（S7 可读写 / S8 真只读）上的项目目录册、会话归属、置顶、归档、侧栏组织状态与墓碑删除入口。
///         不改动旧 v1/v2 <see cref="SessionStoreAuthority" /> 或 G1 阻断契约；所有写入均经 S7 写门控并递增
///         <c>post_cutover_write_count</c>，S8 一律以 <see cref="SessionContentErrorCategory.ReadOnly" /> 拒写。
///     </para>
///     <para>
///         Project catalog, session placement, pin, archive, sidebar organization, and tombstone-deletion operations
///         over the authoritative SQLite v3 store (S7 read/write, S8 strict read-only). Leaves legacy v1/v2
///         <see cref="SessionStoreAuthority" /> and G1 blocking intact; all writes require S7 and increment
///         <c>post_cutover_write_count</c>, while S8 rejects writes as <see cref="SessionContentErrorCategory.ReadOnly" />.
///     </para>
/// </summary>
internal static class SessionStoreRuntimeOrganization
{
    private const string UnassignmentRosterKeyPrefix = "project_unassigned:";

    /// <summary>
    ///     <para>仅用于并发竞态测试的异步上下文钩子：在写前权威复核后、进入组织写事务前触发。</para>
    ///     <para>Async-local test hook invoked after the pre-write authority check and before entering an organization write transaction.</para>
    /// </summary>
    internal static readonly AsyncLocal<Action?> BeforeWriteTransactionHook = new();

    /// <summary>
    ///     <para>读取 v3 权威库中的项目目录册；S7 与 S8 均可只读访问，不触碰 <c>projects.json</c>。</para>
    ///     <para>Reads the project catalog from the v3 authoritative store; permitted in both S7 and S8 without touching <c>projects.json</c>.</para>
    /// </summary>
    internal static async Task<ProjectCatalog> LoadProjectsAsync(
        SessionContentDatabase database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var connection = await database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                   .ConfigureAwait(false);
        return await SessionStoreProjectCatalogStore.LoadCoreAsync(connection, null, cancellationToken)
                                                    .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>按工作区根目录在 v3 权威库中创建或复用项目；仅 S7 允许写入。</para>
    ///     <para>Creates or reuses a project for the workspace root in the v3 authoritative store; writes require S7.</para>
    /// </summary>
    internal static async Task<Project> GetOrCreateProjectAsync(
        SessionContentDatabase database, string workspaceRoot, DateTimeOffset? utcNow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        var root      = ProjectRoots.Normalize(workspaceRoot);
        var rootKey   = SessionStoreProjectCatalogStore.RootKey(root);
        var timestamp = utcNow ?? DateTimeOffset.UtcNow;

        await database.EnsureProductionWritableAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await database.OpenExistingV3Async(cancellationToken).ConfigureAwait(false);
        using var tx = database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);
        var existing = await SessionStoreProjectCatalogStore
                            .FindByRootKeyAsync(connection, tx, rootKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.IsDeleting)
                throw new ProjectStoreException(
                    $"Project '{existing.Id}' for root '{root}' is being deleted; wait for deletion to finish before creating a session.");
            tx.Rollback();
            return existing;
        }

        var project = Project.CreateNew(root, timestamp);
        await SessionStoreProjectCatalogStore.InsertAsync(connection, tx, project, cancellationToken)
                                             .ConfigureAwait(false);
        database.RecordProductionWriteInTransaction(connection, tx);
        tx.Commit();
        return project;
    }

    /// <summary>
    ///     <para>在 v3 权威库中按基线修订号重命名项目；仅 S7 允许写入。</para>
    ///     <para>Renames a project in the v3 authoritative store using the expected revision; writes require S7.</para>
    /// </summary>
    internal static async Task<Project> RenameProjectAsync(
        SessionContentDatabase database, string projectId, string newName, long expectedRevision,
        DateTimeOffset? utcNow, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        var name = Project.ValidateName(newName);

        await database.EnsureProductionWritableAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await database.OpenExistingV3Async(cancellationToken).ConfigureAwait(false);
        using var tx = database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);
        var project = await SessionStoreProjectCatalogStore
                           .FindByIdAsync(connection, tx, projectId, cancellationToken).ConfigureAwait(false)
                   ?? throw new ProjectStoreException(
                       $"Project '{projectId}' was not found in the v3 catalog of '{database.StoreDirectory}'.");
        var renamed = ProjectLifecycle.Rename(project, name, expectedRevision, utcNow);
        await SessionStoreProjectCatalogStore.UpdateAsync(connection, tx, renamed, cancellationToken)
                                             .ConfigureAwait(false);
        database.RecordProductionWriteInTransaction(connection, tx);
        tx.Commit();
        return renamed;
    }

    /// <summary>
    ///     <para>在单个 v3 写事务内标记项目删除中、解绑会话归属并清除项目置顶与手动顺序引用。</para>
    ///     <para>Marks a project deleting, unassigns session placements, and clears pin and manual-order references in one v3 write transaction.</para>
    /// </summary>
    internal static async Task<SessionProjectDeletionStart> BeginDeleteProjectAndUnassignAsync(
        SessionContentDatabase database, string projectId, long expectedRevision, DateTimeOffset? utcNow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        await database.EnsureProductionWritableAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await database.OpenExistingV3Async(cancellationToken).ConfigureAwait(false);
        using var tx = database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);
        var project = await SessionStoreProjectCatalogStore
                           .FindByIdAsync(connection, tx, projectId, cancellationToken).ConfigureAwait(false)
                   ?? throw new ProjectStoreException(
                       $"Project '{projectId}' was not found in the v3 catalog of '{database.StoreDirectory}'.");

        var deleting = ProjectLifecycle.BeginDeletion(project, expectedRevision, utcNow);
        if (!ReferenceEquals(deleting, project))
            await SessionStoreProjectCatalogStore.UpdateAsync(connection, tx, deleting, cancellationToken)
                                                 .ConfigureAwait(false);

        var stillPlaced = await ListProjectSessionIdsCoreAsync(connection, tx, projectId, cancellationToken)
                               .ConfigureAwait(false);
        var now = (utcNow ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        using (var unassign = connection.CreateCommand())
        {
            unassign.Transaction = tx;
            unassign.CommandText = "UPDATE session_placement SET project_id = NULL, updated_utc = $now " +
                                   "WHERE project_id = $project_id;";
            unassign.Parameters.AddWithValue("$now", now);
            unassign.Parameters.AddWithValue("$project_id", projectId);
            await unassign.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var roster = new SortedSet<string>(stillPlaced, StringComparer.Ordinal);
        roster.UnionWith(await ReadRosterCoreAsync(connection, tx, projectId, cancellationToken)
                              .ConfigureAwait(false));
        await WriteRosterCoreAsync(connection, tx, projectId, roster, cancellationToken).ConfigureAwait(false);

        var state = await SessionStoreOrganizationStore.ReadStateAsync(connection, tx, cancellationToken)
                                                       .ConfigureAwait(false);
        var cleaned = state with
        {
            PinnedProjectIds   = state.PinnedProjectIds.Where(id => !string.Equals(id, projectId, StringComparison.Ordinal)).ToArray(),
            ManualProjectOrder = state.ManualProjectOrder.Where(id => !string.Equals(id, projectId, StringComparison.Ordinal)).ToArray()
        };
        if (!cleaned.PinnedProjectIds.SequenceEqual(state.PinnedProjectIds, StringComparer.Ordinal) ||
            !cleaned.ManualProjectOrder.SequenceEqual(state.ManualProjectOrder, StringComparer.Ordinal))
            await SessionStoreOrganizationStore.ReplaceAllAsync(connection, tx, cleaned, cancellationToken)
                                               .ConfigureAwait(false);

        database.RecordProductionWriteInTransaction(connection, tx);
        tx.Commit();
        return new SessionProjectDeletionStart(deleting, stillPlaced.Count, roster.ToArray());
    }

    /// <summary>
    ///     <para>从 v3 权威库移除已标记删除的项目；仍有引用时受外键拒绝。</para>
    ///     <para>Removes a project marked for deletion from the v3 authoritative store; remaining references fail via foreign key.</para>
    /// </summary>
    internal static async Task CompleteDeleteProjectAsync(
        SessionContentDatabase database, string projectId, long expectedRevision,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        await database.EnsureProductionWritableAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await database.OpenExistingV3Async(cancellationToken).ConfigureAwait(false);
        using var tx = database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);
        var project = await SessionStoreProjectCatalogStore
                           .FindByIdAsync(connection, tx, projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            tx.Rollback();
            return;
        }

        ProjectLifecycle.EnsureDeletionCanComplete(project, expectedRevision);
        using (var del = connection.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM project WHERE id = $id;";
            del.Parameters.AddWithValue("$id", projectId);
            try
            {
                await del.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                throw new ProjectStoreException(
                    $"Project '{projectId}' is still referenced by session placements and cannot be removed.", ex);
            }
        }

        using (var clearRoster = connection.CreateCommand())
        {
            clearRoster.Transaction = tx;
            clearRoster.CommandText = "DELETE FROM store_meta WHERE key = $key;";
            clearRoster.Parameters.AddWithValue("$key", UnassignmentRosterKeyPrefix + projectId);
            await clearRoster.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        database.RecordProductionWriteInTransaction(connection, tx);
        tx.Commit();
    }

    /// <summary>
    ///     <para>读取 v3 权威库中的组织状态快照（S7/S8 只读）。</para>
    ///     <para>Reads the sidebar organization snapshot from the v3 authoritative store (S7/S8 read-only).</para>
    /// </summary>
    internal static async Task<SessionStoreOrganizationState> LoadOrganizationStateAsync(
        SessionContentDatabase database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var connection = await database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                   .ConfigureAwait(false);
        return await SessionStoreOrganizationStore.ReadStateAsync(connection, null, cancellationToken)
                                                  .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>在 S7 写门控事务内更新组织状态；过滤墓碑会话引用，无变化不产生写入，S8 拒写。</para>
    ///     <para>Updates organization state inside an S7 write-gated transaction, filtering tombstoned session references; no-op when unchanged, rejected in S8.</para>
    /// </summary>
    internal static Task<SessionStoreOrganizationState> MutateOrganizationStateAsync(
        SessionContentDatabase database,
        Func<SessionStoreOrganizationState, SessionStoreOrganizationState?> mutate,
        CancellationToken cancellationToken) =>
        MutateOrganizationStateAsync(database, mutate, validateInTransaction : null, cancellationToken);

    private static async Task<SessionStoreOrganizationState> MutateOrganizationStateAsync(
        SessionContentDatabase database,
        Func<SessionStoreOrganizationState, SessionStoreOrganizationState?> mutate,
        Action<SqliteConnection, SqliteTransaction>? validateInTransaction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(mutate);
        await database.EnsureProductionWritableAsync(cancellationToken).ConfigureAwait(false);
        BeforeWriteTransactionHook.Value?.Invoke();
        await using var connection = await database.OpenExistingV3Async(cancellationToken).ConfigureAwait(false);
        using var tx = database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);
        // 在同一写事务内复核目标墓碑，避免写前预检与落盘事务之间出现并发删除竞态。
        validateInTransaction?.Invoke(connection, tx);
        var current = await SessionStoreOrganizationStore.ReadStateAsync(connection, tx, cancellationToken)
                                                         .ConfigureAwait(false);
        var candidate = mutate(current);
        if (candidate is null)
        {
            tx.Rollback();
            return current;
        }

        // 手动排序及组织状态写回前统一剔除已进入 pending/deleted 墓碑的会话 ID。
        var tombstones = SessionContentDeletion.ReadTombstonedSessionIds(connection, tx);
        if (!tombstones.IsEmpty)
        {
            candidate = candidate with
            {
                ManualSessionOrder = candidate.ManualSessionOrder
                                              .Where(id => !tombstones.Contains(id.ToLowerInvariant())).ToArray(),
                PinnedSessionIds   = candidate.PinnedSessionIds
                                              .Where(id => !tombstones.Contains(id.ToLowerInvariant())).ToArray(),
                ArchivedSessionIds = candidate.ArchivedSessionIds
                                              .Where(id => !tombstones.Contains(id.ToLowerInvariant())).ToArray()
            };
        }

        if (candidate.ManualProjectOrder.SequenceEqual(current.ManualProjectOrder, StringComparer.Ordinal) &&
            candidate.ManualSessionOrder.SequenceEqual(current.ManualSessionOrder, StringComparer.Ordinal) &&
            candidate.PinnedProjectIds.SequenceEqual(current.PinnedProjectIds, StringComparer.Ordinal) &&
            candidate.PinnedSessionIds.SequenceEqual(current.PinnedSessionIds, StringComparer.Ordinal) &&
            candidate.ArchivedSessionIds.SequenceEqual(current.ArchivedSessionIds, StringComparer.Ordinal) &&
            candidate.CollapsedGroupKeys.SequenceEqual(current.CollapsedGroupKeys, StringComparer.Ordinal))
        {
            tx.Rollback();
            return current;
        }

        await SessionStoreOrganizationStore.ReplaceAllAsync(connection, tx, candidate, cancellationToken)
                                           .ConfigureAwait(false);
        database.RecordProductionWriteInTransaction(connection, tx);
        tx.Commit();
        return candidate;
    }

    /// <summary>
    ///     <para>读取 v3 权威库中的项目与会话置顶状态（S7/S8 只读）。</para>
    ///     <para>Loads project and session pin state from the authoritative v3 store (S7/S8 read-only).</para>
    /// </summary>
    internal static async Task<SessionStorePins> LoadPinsAsync(
        SessionContentDatabase database, CancellationToken cancellationToken)
    {
        var state = await LoadOrganizationStateAsync(database, cancellationToken).ConfigureAwait(false);
        return ToPins(state);
    }

    /// <summary>
    ///     <para>设置会话置顶状态；置顶时在同一写事务内复核墓碑并拒绝已删除或删除中会话（仅 S7）。</para>
    ///     <para>Sets session pin state; when pinning, re-checks tombstones inside the same write transaction and rejects pending or deleted sessions (S7 only).</para>
    /// </summary>
    internal static async Task<SessionStorePins> SetSessionPinnedAsync(
        SessionContentDatabase database, string sessionId, bool isPinned, CancellationToken cancellationToken)
    {
        SessionStorePlacementStore.ValidateSessionId(sessionId);
        var normalized = sessionId.ToLowerInvariant();
        if (isPinned)
            await database.EnsureProductionWritableAsync(cancellationToken, normalized).ConfigureAwait(false);
        var updated = await MutateOrganizationStateAsync(database, state =>
        {
            var ids      = state.PinnedSessionIds.ToList();
            var contains = ids.Contains(normalized, StringComparer.Ordinal);
            if (contains == isPinned) return null;
            if (isPinned) ids.Insert(0, normalized);
            else ids.Remove(normalized);
            return state with { PinnedSessionIds = ids };
        },
        isPinned ? (conn, tx) => EnsureSessionNotTombstonedInTransaction(conn, tx, normalized) : null,
        cancellationToken).ConfigureAwait(false);
        return ToPins(updated);
    }

    /// <summary>
    ///     <para>设置项目置顶状态（仅 S7）。</para>
    ///     <para>Sets project pin state in the authoritative v3 store (S7 only).</para>
    /// </summary>
    internal static async Task<SessionStorePins> SetProjectPinnedAsync(
        SessionContentDatabase database, string projectId, bool isPinned, CancellationToken cancellationToken)
    {
        SessionStorePlacementStore.ValidateProjectId(projectId);
        var updated = await MutateOrganizationStateAsync(database, state =>
        {
            var ids      = state.PinnedProjectIds.ToList();
            var contains = ids.Contains(projectId, StringComparer.Ordinal);
            if (contains == isPinned) return null;
            if (isPinned) ids.Insert(0, projectId);
            else ids.Remove(projectId);
            return state with { PinnedProjectIds = ids };
        }, cancellationToken).ConfigureAwait(false);
        return ToPins(updated);
    }

    /// <summary>
    ///     <para>调整置顶项目顺序；无变化时不产生写入（仅 S7）。</para>
    ///     <para>Reorders a pinned project; no-op when the order does not change (S7 only).</para>
    /// </summary>
    internal static async Task<SessionStorePins> MovePinnedProjectAsync(
        SessionContentDatabase database, string sourceProjectId, string targetProjectId, bool insertAfter,
        CancellationToken cancellationToken)
    {
        var updated = await MutateOrganizationStateAsync(database, state =>
        {
            var ids = state.PinnedProjectIds.ToList();
            return SidebarOrder.TryMove(ids, sourceProjectId, targetProjectId, insertAfter)
                ? state with { PinnedProjectIds = ids }
                : null;
        }, cancellationToken).ConfigureAwait(false);
        return ToPins(updated);
    }

    /// <summary>
    ///     <para>读取 v3 权威库中的会话归档状态（S7/S8 只读）。</para>
    ///     <para>Loads session archive state from the authoritative v3 store (S7/S8 read-only).</para>
    /// </summary>
    internal static async Task<SessionStoreArchives> LoadArchivesAsync(
        SessionContentDatabase database, CancellationToken cancellationToken)
    {
        var state = await LoadOrganizationStateAsync(database, cancellationToken).ConfigureAwait(false);
        return ToArchives(state);
    }

    /// <summary>
    ///     <para>设置会话归档状态；归档时在同一写事务内复核墓碑并拒绝已删除或删除中会话（仅 S7）。</para>
    ///     <para>Sets session archive state; when archiving, re-checks tombstones inside the same write transaction and rejects pending or deleted sessions (S7 only).</para>
    /// </summary>
    internal static async Task<SessionStoreArchives> SetSessionArchivedAsync(
        SessionContentDatabase database, string sessionId, bool isArchived, CancellationToken cancellationToken)
    {
        SessionStorePlacementStore.ValidateSessionId(sessionId);
        var normalized = sessionId.ToLowerInvariant();
        if (isArchived)
            await database.EnsureProductionWritableAsync(cancellationToken, normalized).ConfigureAwait(false);
        var updated = await MutateOrganizationStateAsync(database, state =>
        {
            var ids      = state.ArchivedSessionIds.ToList();
            var contains = ids.Contains(normalized, StringComparer.Ordinal);
            if (contains == isArchived) return null;
            if (isArchived) ids.Add(normalized);
            else ids.Remove(normalized);
            return state with { ArchivedSessionIds = ids.Order(StringComparer.Ordinal).ToArray() };
        },
        isArchived ? (conn, tx) => EnsureSessionNotTombstonedInTransaction(conn, tx, normalized) : null,
        cancellationToken).ConfigureAwait(false);
        return ToArchives(updated);
    }

    /// <summary>
    ///     <para>仅在会话尚无归属行时写入项目归属；事务内复核墓碑（仅 S7）。</para>
    ///     <para>Inserts a project placement only when absent and verifies the session is not tombstoned inside the write transaction (S7 only).</para>
    /// </summary>
    internal static async Task<bool> TryInitializeProjectPlacementAsync(
        SessionContentDatabase database, string sessionId, string projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        SessionStorePlacementStore.ValidateSessionId(sessionId);
        SessionStorePlacementStore.ValidateProjectId(projectId);
        var normalized = sessionId.ToLowerInvariant();

        await database.EnsureProductionWritableAsync(cancellationToken, normalized).ConfigureAwait(false);
        BeforeWriteTransactionHook.Value?.Invoke();
        await using var connection = await database.OpenExistingV3Async(cancellationToken).ConfigureAwait(false);
        using var tx = database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);
        EnsureSessionNotTombstonedInTransaction(connection, tx, normalized);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO session_placement (session_id, project_id, updated_utc)
            VALUES ($session_id, $project_id, $updated_utc)
            ON CONFLICT(session_id) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$session_id", normalized);
        cmd.Parameters.AddWithValue("$project_id", projectId);
        cmd.Parameters.AddWithValue("$updated_utc", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (rows > 0)
            database.RecordProductionWriteInTransaction(connection, tx);
        tx.Commit();
        return rows > 0;
    }

    /// <summary>
    ///     <para>显式写入会话归属为无项目或指定项目；事务内复核墓碑（仅 S7）。</para>
    ///     <para>Explicitly sets a session placement to no project or the given project after checking tombstones inside the write transaction (S7 only).</para>
    /// </summary>
    internal static async Task SetPlacementAsync(
        SessionContentDatabase database, string sessionId, string? projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        SessionStorePlacementStore.ValidateSessionId(sessionId);
        if (projectId is not null) SessionStorePlacementStore.ValidateProjectId(projectId);
        var normalized = sessionId.ToLowerInvariant();

        await database.EnsureProductionWritableAsync(cancellationToken, normalized).ConfigureAwait(false);
        BeforeWriteTransactionHook.Value?.Invoke();
        await using var connection = await database.OpenExistingV3Async(cancellationToken).ConfigureAwait(false);
        using var tx = database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);
        EnsureSessionNotTombstonedInTransaction(connection, tx, normalized);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO session_placement (session_id, project_id, updated_utc)
            VALUES ($session_id, $project_id, $updated_utc)
            ON CONFLICT(session_id) DO UPDATE SET project_id = excluded.project_id, updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$session_id", normalized);
        cmd.Parameters.AddWithValue("$project_id", (object?)projectId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$updated_utc", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        database.RecordProductionWriteInTransaction(connection, tx);
        tx.Commit();
    }

    /// <summary>
    ///     <para>
    ///         仅在当前归属仍为预期项目或缺行时原子写入显式无项目：已是明确无项目则幂等成功，已改归其他项目则抛
    ///         <see cref="InvalidOperationException" /> 且不改动归属。写事务内复核墓碑并保留 S7、只读与生产写入记录门控。
    ///     </para>
    ///     <para>
    ///         Atomically writes explicit no-project only when the current placement is still the expected project or missing;
    ///         idempotent when already no-project, and throws <see cref="InvalidOperationException" /> without modifying the row
    ///         when concurrently reassigned to another project. Re-checks tombstones in the write transaction and retains S7,
    ///         read-only, and production-write recording gates.
    ///     </para>
    /// </summary>
    internal static async Task UnassignFromProjectIfCurrentAsync(
        SessionContentDatabase database, string sessionId, string expectedProjectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        SessionStorePlacementStore.ValidateSessionId(sessionId);
        SessionStorePlacementStore.ValidateProjectId(expectedProjectId);
        var normalized = sessionId.ToLowerInvariant();

        await database.EnsureProductionWritableAsync(cancellationToken, normalized).ConfigureAwait(false);
        BeforeWriteTransactionHook.Value?.Invoke();
        await using var connection = await database.OpenExistingV3Async(cancellationToken).ConfigureAwait(false);
        using var tx = database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);
        EnsureSessionNotTombstonedInTransaction(connection, tx, normalized);
        var current = await SessionStorePlacementStore
                             .GetCoreAsync(connection, tx, normalized, cancellationToken).ConfigureAwait(false);
        if (current.State == SessionProjectAssignmentState.NoProject)
        {
            tx.Rollback();
            return;
        }

        if (current.State == SessionProjectAssignmentState.Project && current.ProjectId != expectedProjectId)
        {
            tx.Rollback();
            throw new InvalidOperationException(
                                                $"Session '{normalized}' is now assigned to a different project; its placement was not overwritten.");
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO session_placement (session_id, project_id, updated_utc)
            VALUES ($session_id, NULL, $updated_utc)
            ON CONFLICT(session_id) DO UPDATE SET project_id = NULL, updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$session_id", normalized);
        cmd.Parameters.AddWithValue("$updated_utc", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        database.RecordProductionWriteInTransaction(connection, tx);
        tx.Commit();
    }

    /// <summary>
    ///     <para>读取单个会话在 v3 权威库中的项目归属状态（S7/S8 只读）。</para>
    ///     <para>Reads a single session's project placement from the authoritative v3 store (S7/S8 read-only).</para>
    /// </summary>
    internal static async Task<SessionStorePlacement> GetPlacementAsync(
        SessionContentDatabase database, string sessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        SessionStorePlacementStore.ValidateSessionId(sessionId);
        await using var connection = await database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                   .ConfigureAwait(false);
        return await SessionStorePlacementStore.GetCoreAsync(connection, null, sessionId.ToLowerInvariant(),
                                                             cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>列出归属于指定项目的会话 ID（S7/S8 只读）。</para>
    ///     <para>Lists session IDs currently placed under the specified project (S7/S8 read-only).</para>
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ListProjectSessionIdsAsync(
        SessionContentDatabase database, string projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        SessionStorePlacementStore.ValidateProjectId(projectId);
        await using var connection = await database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                   .ConfigureAwait(false);
        return await ListProjectSessionIdsCoreAsync(connection, null, projectId, cancellationToken)
                    .ConfigureAwait(false);
    }

    private static void EnsureSessionNotTombstonedInTransaction(
        SqliteConnection connection, SqliteTransaction tx, string normalizedSessionId)
    {
        var state = SessionContentAttachmentStore.ReadTombstoneState(connection, tx, normalizedSessionId);
        if (state is not null)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.StaleOrInvalidCursor,
                $"Session '{normalizedSessionId}' is tombstoned ({state}); mutation rejected.");
    }

    /// <summary>
    ///     <para>为恢复的 v3 会话补齐归属行；仅在缺失归属行时插入并同步内存会话状态，不写入 JSONL 或索引库。</para>
    ///     <para>Binds a restored v3 session's placement row only when absent and mirrors it into memory without touching JSONL or index files.</para>
    /// </summary>
    internal static async Task BindRestoredAsync(
        SessionContentDatabase database, ChatSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(session);
        if (session.ProjectAssignmentState != SessionProjectAssignmentState.PendingInitialization) return;

        var existing = await GetPlacementAsync(database, session.Id, cancellationToken).ConfigureAwait(false);
        if (existing.State == SessionProjectAssignmentState.PendingInitialization)
        {
            var project = await GetOrCreateProjectAsync(database, session.WorkspaceRoot, null, cancellationToken)
                               .ConfigureAwait(false);
            await TryInitializeProjectPlacementAsync(database, session.Id, project.Id, cancellationToken)
                 .ConfigureAwait(false);
            existing = await GetPlacementAsync(database, session.Id, cancellationToken).ConfigureAwait(false);
        }

        switch (existing.State)
        {
            case SessionProjectAssignmentState.Project when existing.ProjectId is { } projectId :
                session.BindProject(projectId);
                break;
            case SessionProjectAssignmentState.NoProject :
                session.MarkNoProject();
                break;
            default :
                throw new SessionStoreException(
                    $"Session '{session.Id}' still has no placement after v3 restore binding.");
        }
    }

    /// <summary>
    ///     <para>读取全部待收尾（pending）墓碑 ID，供启动恢复续作。</para>
    ///     <para>Reads all pending tombstone session IDs for startup deletion recovery.</para>
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ListPendingTombstonesAsync(
        SessionContentDatabase database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var connection = await database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                   .ConfigureAwait(false);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT session_id FROM session_tombstone WHERE state = 'pending' ORDER BY session_id;";
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var ids = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>
    ///     <para>续作所有 pending 墓碑删除；仅在 S7 可写模式下执行，单项占用保留 pending 待下次重试。</para>
    ///     <para>Resumes all pending tombstone deletions under S7; held sessions remain pending for retry.</para>
    /// </summary>
    internal static async Task<IReadOnlyList<SessionStoreCleanupIssue>> ResumePendingDeletionsAsync(
        SessionContentDatabase database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (database.IsReadOnly) return [];

        var pending = await ListPendingTombstonesAsync(database, cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0) return [];

        var issues = new List<SessionStoreCleanupIssue>();
        var now    = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var sessionId in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await SessionContentDeletion.ResumeProductionAsync(database, sessionId, now, cancellationToken)
                                            .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is SessionContentStoreException or SessionStoreException
                                          or IOException or UnauthorizedAccessException)
            {
                issues.Add(new SessionStoreCleanupIssue(SessionStoreCleanupArea.SessionDeletion, ex.Message));
            }
        }

        return issues;
    }

    private static SessionStorePins ToPins(SessionStoreOrganizationState state) => new()
    {
        Schema           = SessionStorePins.CurrentSchema,
        PinnedProjectIds = state.PinnedProjectIds,
        PinnedSessionIds = state.PinnedSessionIds
    };

    private static SessionStoreArchives ToArchives(SessionStoreOrganizationState state) => new()
    {
        Schema             = SessionStoreArchives.CurrentSchema,
        ArchivedSessionIds = state.ArchivedSessionIds
    };

    private static async Task<IReadOnlyList<string>> ListProjectSessionIdsCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string projectId,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT session_id FROM session_placement WHERE project_id = $project_id ORDER BY session_id;";
        cmd.Parameters.AddWithValue("$project_id", projectId);
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var ids = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            ids.Add(reader.GetString(0));
        return ids;
    }

    private static async Task<IReadOnlyList<string>> ReadRosterCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, string projectId,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT value FROM store_meta WHERE key = $key;";
        cmd.Parameters.AddWithValue("$key", UnassignmentRosterKeyPrefix + projectId);
        if (await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string value ||
            value.Length == 0)
            return [];
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static async Task WriteRosterCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, string projectId,
        IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$key", UnassignmentRosterKeyPrefix + projectId);
        if (sessionIds.Count == 0)
        {
            cmd.CommandText = "DELETE FROM store_meta WHERE key = $key;";
        }
        else
        {
            cmd.CommandText = """
                INSERT INTO store_meta (key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            cmd.Parameters.AddWithValue("$value", string.Join(',', sessionIds));
        }

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
