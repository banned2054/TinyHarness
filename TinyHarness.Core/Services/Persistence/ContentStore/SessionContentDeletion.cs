using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentCutover;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>联动 store 租约与传统会话锁执行两阶段可续作删除，并防止墓碑会话通过恢复或扫描复活。</para>
///     <para>Performs two-phase resumable deletion under store lease and legacy locks while preventing tombstone resurrection.</para>
/// </summary>
internal static class SessionContentDeletion
{
    private static readonly string[] OrganizationSessionTables =
    [
        "session_placement",
        "pinned_session",
        "archived_session",
        "session_order"
    ];

    internal static Task DeleteAsync(
        string directory, string sessionId, long requestedUtcMs, CancellationToken token, Action<string>? cut = null) =>
        ExecuteAsync(directory, sessionId, requestedUtcMs, isResume: false, token, cut);

    internal static Task ResumeAsync(
        string directory, string sessionId, long updatedUtcMs, CancellationToken token, Action<string>? cut = null) =>
        ExecuteAsync(directory, sessionId, updatedUtcMs, isResume: true, token, cut);

    private static async Task ExecuteAsync(
        string directory, string sessionId, long utcMs, bool isResume, CancellationToken token, Action<string>? cut)
    {
        Require(IsId(sessionId), Error.IdentityOrOwnershipConflict);
        var root = Root(directory);

        // 基于租约实际持有的锁句柄集合补锁，禁止以 File.Exists 推定已取得锁。
        using var lease = new Lease(root, token);
        using var extraLock = AcquireTargetSessionLockIfNotHeld(lease, root, sessionId);

        var names = Names(root);
        Require(names.Contains(Database), Error.InconsistentMigrationState);

        await using var db = OpenReadWriteStoreConnection(root);
        await db.OpenAsync(token).ConfigureAwait(false);
        ConfigureWritePragmas(db);

        string? currentState;
        bool isCompletedCutover;
        using (var tx = db.BeginTransaction(deferred: true))
        {
            var facts = ReadDatabaseFacts(db, tx);
            Require(facts.Version == 3 && facts.Cutover is "None" or "Completed", Error.InconsistentMigrationState);
            isCompletedCutover = facts.Cutover == "Completed";
            currentState = SessionContentAttachmentStore.ReadTombstoneState(db, tx, sessionId);
        }

        // 内标为 Completed 或外标存在时，必须强制执行完整 S7 权威判定（外标缺失严禁绕过）。
        if (isCompletedCutover || names.Contains(ContentFile))
            await EnsureS7BeforeDeleteAsync(root, token).ConfigureAwait(false);

        if (currentState == "deleted") return;

        if (isResume)
        {
            if (currentState != "pending")
                throw new SessionContentStoreException(
                    Error.InconsistentMigrationState,
                    $"Resume deletion requires 'pending' tombstone for '{sessionId}', found '{currentState ?? "(none)"}'.");
        }
        else if (currentState == null)
        {
            cut?.Invoke("before-pending");
            using var pendingTx = SessionContentDatabase.BeginImmediateTransaction(db);
            SessionContentAttachmentStore.MarkSessionTombstonePendingInTransaction(db, pendingTx, sessionId, utcMs);
            pendingTx.Commit();
            cut?.Invoke("after-pending");
        }

        // 1. 删除文件与登记前，先在事务内确认 pending 并核验附件路径无异常。
        using (var checkTx = SessionContentDatabase.BeginImmediateTransaction(db))
        {
            _ = SessionContentAttachmentStore.CollectAndVerifyPendingAttachmentsInTransaction(db, checkTx, sessionId);
        }

        // 2. 幂等删除会话外部附件原件与空目录。
        cut?.Invoke("before-attachments");
        SessionContentAttachmentStore.DeleteSessionAttachmentDirectoryUnderLease(root, sessionId, token);
        cut?.Invoke("after-attachments");

        // 3. 清理派生 session-index.db 中残留的会话摘要行（若索引文件存在）。
        cut?.Invoke("before-index");
        await DeleteIndexResidueIfPresentAsync(root, sessionId, token).ConfigureAwait(false);
        cut?.Invoke("after-index");

        // 4. 单一写事务按外键逆序清理 4 张组织表与 19 张内容表，最终提交永久 deleted 墓碑。
        using var txFinal = SessionContentDatabase.BeginImmediateTransaction(db);
        if (SessionContentAttachmentStore.ReadTombstoneState(db, txFinal, sessionId) != "pending")
            throw new SessionContentStoreException(
                Error.InconsistentMigrationState,
                $"Tombstone state for '{sessionId}' changed before final deletion commit.");

        cut?.Invoke("before-org-tables");
        foreach (var table in OrganizationSessionTables)
        {
            using var del = db.CreateCommand();
            del.Transaction = txFinal;
            del.CommandText = $"DELETE FROM {table} WHERE session_id = $sid;";
            del.Parameters.AddWithValue("$sid", sessionId);
            del.ExecuteNonQuery();
        }

        cut?.Invoke("before-content-tables");
        SessionContentAttachmentStore.DeleteV3SessionRowsInTransaction(db, txFinal, sessionId);

        cut?.Invoke("before-mark-deleted");
        SessionContentAttachmentStore.MarkSessionTombstoneDeletedInTransaction(db, txFinal, sessionId, utcMs);
        if (isCompletedCutover)
            IncrementPostCutoverWriteCountInTransaction(db, txFinal);

        cut?.Invoke("before-final-commit");
        txFinal.Commit();
        CheckpointWalTruncate(db);
        cut?.Invoke("after-final-commit");
    }

    internal static ImmutableHashSet<string> ReadTombstonedSessionIds(
        SqliteConnection db, SqliteTransaction? tx = null)
    {
        var result = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT session_id FROM session_tombstone";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result.ToImmutable();
    }

    internal static IReadOnlyList<string> FilterNonTombstoned(
        IEnumerable<string> sessionIds, SqliteConnection db, SqliteTransaction? tx = null)
    {
        var excluded = ReadTombstonedSessionIds(db, tx);
        return sessionIds.Where(id => !excluded.Contains(id)).ToArray();
    }

    /// <summary>
    ///     <para>阻止旧备份恢复覆盖当前库中更新的删除墓碑或令已删除会话复活。</para>
    ///     <para>Prevents restoring an older backup from overriding newer tombstones or resurrecting deleted sessions.</para>
    /// </summary>
    internal static void VerifyRestorePreservesTombstones(SqliteConnection currentDb, SqliteConnection candidateDb)
    {
        var currentTombstones = ReadTombstonedSessionIds(currentDb);
        if (currentTombstones.IsEmpty) return;

        var candidateVersion = SessionContentSchema.ReadMetaString(candidateDb, null, SessionStoreDatabase.SchemaVersionKey);
        Require(candidateVersion is "2" or "3", Error.UnsupportedVersion);

        var candidateTombstones = ReadTombstonedSessionIds(candidateDb);
        foreach (var id in currentTombstones)
        {
            if (!candidateTombstones.Contains(id))
                throw new SessionContentStoreException(
                    Error.IdentityOrOwnershipConflict,
                    $"Restore rejected: backup would lose tombstone for deleted session '{id}'.");

            foreach (var orgTable in OrganizationSessionTables)
            {
                using var orgCmd = candidateDb.CreateCommand();
                orgCmd.CommandText = $"SELECT 1 FROM {orgTable} WHERE session_id = $sid LIMIT 1";
                orgCmd.Parameters.AddWithValue("$sid", id);
                if (orgCmd.ExecuteScalar() != null)
                    throw new SessionContentStoreException(
                        Error.IdentityOrOwnershipConflict,
                        $"Restore rejected: backup contains residual row in '{orgTable}' for tombstoned session '{id}'.");
            }

            // 冻结 v2 没有 v3 的 session 表，仅在候选库为 v3 时额外核验正文表。
            if (candidateVersion == "3")
            {
                using var cmd = candidateDb.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM session WHERE session_id = $sid LIMIT 1";
                cmd.Parameters.AddWithValue("$sid", id);
                if (cmd.ExecuteScalar() != null)
                    throw new SessionContentStoreException(
                        Error.IdentityOrOwnershipConflict,
                        $"Restore rejected: backup contains live session row for tombstoned session '{id}'.");
            }
        }
    }

    private static FileStream? AcquireTargetSessionLockIfNotHeld(Lease lease, string root, string sessionId)
    {
        var lockName = sessionId + ".lock";
        if (lease.HoldsLock(lockName)) return null;
        var lockPath = Resolve(root, lockName);
        return SessionMigrationReadHandles.OpenOrCreateRegularLockNoFollow(root, lockPath);
    }

    private static async Task EnsureS7BeforeDeleteAsync(string root, CancellationToken token)
    {
        var names = Names(root);
        Require(names.Contains(Organization) && names.Contains(ContentFile), Error.InconsistentMigrationState);
        var org = ParseOrganization(await ReadMarkerBytesAsync(root, Organization, token).ConfigureAwait(false));
        var content = ParseContent(await ReadMarkerBytesAsync(root, ContentFile, token).ConfigureAwait(false));
        var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);
        var dbPath = Resolve(root, Database);
        var hasWal = File.Exists(dbPath + "-wal");
        using var db = SessionContentStoreEpoch.Open(dbPath, SqliteOpenMode.ReadOnly, live: hasWal);
        var evidence = ReadDatabaseFacts(db, null);
        var authority = SessionContentAuthority.Evaluate(org, content, evidence, snapshot);
        if (authority.State == MigrationState.S8)
            throw new SessionContentStoreException(
                Error.ReadOnly,
                $"{SessionContentAccess.LegacyDriftWarning}: cannot delete session while legacy root has drifted.");
        Require(authority.State == MigrationState.S7, Error.InconsistentMigrationState);
    }

    private static async Task DeleteIndexResidueIfPresentAsync(string root, string sessionId, CancellationToken token)
    {
        var indexPath = Resolve(root, SessionIndexStore.DatabaseFileName);
        if (!File.Exists(indexPath)) return;
        SessionLegacyRootSnapshot.CheckPath(indexPath);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = indexPath,
            Pooling = false,
            Mode = SqliteOpenMode.ReadWrite
        };
        if (NeedsLongVfs(indexPath))
        {
            builder.Vfs = "win32-longpath";
            builder.DataSource = @"\\?\" + indexPath;
        }
        await using var indexDb = new SqliteConnection(builder.ToString());
        await indexDb.OpenAsync(token).ConfigureAwait(false);
        using var check = indexDb.CreateCommand();
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='session_summary' LIMIT 1";
        if (check.ExecuteScalar() == null) return;

        using var del = indexDb.CreateCommand();
        del.CommandText = "DELETE FROM session_summary WHERE lower(id) = $sid";
        del.Parameters.AddWithValue("$sid", sessionId);
        await del.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
