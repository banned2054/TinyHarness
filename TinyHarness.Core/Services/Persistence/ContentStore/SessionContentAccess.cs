using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentCutover;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>描述 S7 或 S8 权威访问判定结果及停用独立列表索引的状态。</para>
///     <para>Describes the S7/S8 authority access evaluation and disabled state of the standalone list index.</para>
/// </summary>
internal sealed record SessionContentAccessResult(
    MigrationState State,
    SessionContentAuthority Authority,
    long StoreEpoch,
    string StoreIdentity,
    string? Warning,
    bool IndexDisabled,
    ImmutableHashSet<string> DeletedSessions);

/// <summary>
///     <para>描述已存在目录的无写权威判定结果（供 S7/S8 打开与运行时分流复用）。</para>
///     <para>Describes the non-writing authority evaluation of an existing directory, shared by S7/S8 access and runtime routing.</para>
/// </summary>
internal sealed record SessionContentEvaluationResult(
    MigrationState State,
    SessionContentAuthority Authority,
    long? StoreEpoch,
    string? StoreIdentity,
    string? Warning,
    bool IndexDisabled,
    ImmutableHashSet<string> DeletedSessions,
    string LegacySourceFingerprint,
    ImmutableHashSet<string> EntryNames);

/// <summary>
///     <para>统一 S7/S8 打开与写前检查：重验旧根漂移、墓碑状态，并在隔离 S7/S8 停用独立列表索引。</para>
///     <para>Unifies S7/S8 open and pre-write checks for legacy drift, tombstones, and disabling the standalone list index.</para>
/// </summary>
internal static class SessionContentAccess
{
    internal const string LegacyDriftWarning = "LegacySourceModifiedAfterCutover";

    /// <summary>
    ///     <para>打开并判定 S7/S8 权威状态；S8 仅允许新库只读并返回漂移报警。</para>
    ///     <para>Opens and evaluates S7/S8 authority; S8 permits read-only access on the new store with a drift warning.</para>
    /// </summary>
    internal static async Task<SessionContentAccessResult> OpenAsync(
        string directory, CancellationToken token, string? sessionId = null)
    {
        var evaluated = await EvaluateAsync(directory, token, sessionId, allowNonCutoverStates: false)
            .ConfigureAwait(false);
        return evaluated.State switch
        {
            MigrationState.S7 or MigrationState.S8 => new(
                evaluated.State,
                evaluated.Authority,
                evaluated.StoreEpoch!.Value,
                evaluated.StoreIdentity!,
                evaluated.Warning,
                evaluated.IndexDisabled,
                evaluated.DeletedSessions),
            _ => throw new SessionContentStoreException(
                Error.InconsistentMigrationState,
                $"Store access requires S7 or S8 authority state, found {evaluated.State}.")
        };
    }

    /// <summary>
    ///     <para>在不创建锁或修改文件的前提下读取并核验已存在目录的标记、业务库与旧根快照。</para>
    ///     <para>Reads and evaluates markers, database, and legacy-root snapshot for an existing directory without creating locks or modifying files.</para>
    /// </summary>
    internal static async Task<SessionContentEvaluationResult> EvaluateAsync(
        string directory, CancellationToken token, string? sessionId = null, bool allowNonCutoverStates = false)
    {
        token.ThrowIfCancellationRequested();
        var root = Root(directory);
        if (sessionId != null) Require(IsId(sessionId), Error.IdentityOrOwnershipConflict);

        using var pins = await PinRootAsync(root, token).ConfigureAwait(false);
        var names = Names(root);
        var hasDb = names.Contains(Database);
        var hasOrg = names.Contains(Organization);
        var hasContent = names.Contains(ContentFile);

        if (!allowNonCutoverStates)
            Require(hasDb && hasOrg && hasContent, Error.InconsistentMigrationState);

        var hasWal = names.Contains(Database + "-wal");
        var hasShm = names.Contains(Database + "-shm");
        // WAL/SHM 边车一致性交由 ReadDatabaseEvidenceWithWalRetryAsync 带重试核验，避免并发关闭瞬态误报失败。
        Require(hasDb || !(hasWal || hasShm), Error.InconsistentMigrationState);

        var orgBytes = hasOrg ? await ReadMarkerBytesAsync(root, Organization, token).ConfigureAwait(false) : null;
        var contentBytes = hasContent ? await ReadMarkerBytesAsync(root, ContentFile, token).ConfigureAwait(false) : null;
        var org = orgBytes is null ? null : ParseOrganization(orgBytes);
        var content = contentBytes is null ? null : ParseContent(contentBytes);
        var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);

        MigrationDatabase? dbEvidence = null;
        long? epoch = null;
        var deleted = ImmutableHashSet<string>.Empty;
        if (hasDb)
        {
            (dbEvidence, epoch, deleted) = await ReadDatabaseEvidenceWithWalRetryAsync(
                root, sessionId, token).ConfigureAwait(false);
        }

        // 复核标记与旧根在判定期间未发生变化。
        var orgBytesAfter = hasOrg ? await ReadMarkerBytesAsync(root, Organization, token).ConfigureAwait(false) : null;
        var contentBytesAfter = hasContent ? await ReadMarkerBytesAsync(root, ContentFile, token).ConfigureAwait(false) : null;
        Require(BytesEqual(orgBytes, orgBytesAfter) && BytesEqual(contentBytes, contentBytesAfter),
                Error.IdentityOrOwnershipConflict);
        var latest = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);
        if (!snapshot.Compare(latest).IsEmpty)
            snapshot = latest;

        var authority = SessionContentAuthority.Evaluate(org, content, dbEvidence, snapshot);
        if (!allowNonCutoverStates && authority.State is not (MigrationState.S7 or MigrationState.S8))
            throw new SessionContentStoreException(
                Error.InconsistentMigrationState,
                $"Store access requires S7 or S8 authority state, found {authority.State}.");

        var isCutoverActive = authority.State is MigrationState.S7 or MigrationState.S8;
        return new(
            authority.State,
            authority,
            epoch,
            dbEvidence?.StoreIdentity,
            authority.State == MigrationState.S8 ? LegacyDriftWarning : null,
            IndexDisabled: isCutoverActive,
            deleted,
            snapshot.Fingerprint(),
            names.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     <para>
    ///         在允许并发写者共存的 <c>PinLive</c> 身份钉住下只读读取库证据；若探测期间发生 WAL/SHM 边车切换，
    ///         仅重试只读探测（绝不重试写入），防止 <c>FileShare.Read</c> 迫使 SQLite 写连接退化为 <c>SQLITE_READONLY</c>（错误 8）
    ///         或误用过期的 <c>immutable=1</c> 快照。
    ///     </para>
    ///     <para>
    ///         Reads database evidence read-only under a writer-compatible <c>PinLive</c> handle, retrying only the
    ///         read probe if WAL/SHM sidecars transition mid-read so <c>FileShare.Read</c> never forces concurrent
    ///         writers into <c>SQLITE_READONLY</c> (error 8) and stale <c>immutable=1</c> snapshots are never accepted.
    ///     </para>
    /// </summary>
    private static async Task<(MigrationDatabase Evidence, long? Epoch, ImmutableHashSet<string> Deleted)>
        ReadDatabaseEvidenceWithWalRetryAsync(string root, string? sessionId, CancellationToken token)
    {
        const int maxAttempts = 4;
        var dbPath = Resolve(root, Database);
        var walPath = dbPath + "-wal";
        var shmPath = dbPath + "-shm";

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var hasWalBefore = File.Exists(walPath);
            var hasShmBefore = File.Exists(shmPath);
            if (hasWalBefore != hasShmBefore)
            {
                if (attempt < maxAttempts)
                {
                    await Task.Delay(15 * attempt, token).ConfigureAwait(false);
                    continue;
                }

                throw new SessionContentStoreException(
                    Error.InconsistentMigrationState,
                    "WAL/SHM sidecar pair is inconsistent while evaluating session store authority.");
            }

            try
            {
                // PinLive 仅申请 ReadAttributes + FileShare.ReadWrite，防止并发 SQLite 写者因共享冲突退化为只读连接。
                using var dbPin = SessionMigrationReadHandles.PinForPublish(root);
                dbPin.PinLive(dbPath);
                using var db = SessionContentStoreEpoch.Open(dbPath, SqliteOpenMode.ReadOnly, live: hasWalBefore);
                using var tx = db.BeginTransaction(deferred: true);
                var evidence = ReadDatabaseFacts(db, tx);
                var epoch = evidence.Cutover == SessionContentSchema.ContentCutoverCompleted
                    ? SessionContentStoreEpoch.ReadRequired(db, tx)
                    : SessionContentStoreEpoch.Read(db, tx);
                var deleted = ReadAllTombstones(db, tx, sessionId);
                tx.Commit();

                var hasWalAfter = File.Exists(walPath);
                var hasShmAfter = File.Exists(shmPath);
                if (hasWalAfter == hasWalBefore && hasShmAfter == hasShmBefore)
                    return (evidence, epoch, deleted);

                if (attempt == maxAttempts)
                    throw new SessionContentStoreException(
                        Error.LockConflictOrBusy,
                        "WAL/SHM sidecar state changed repeatedly during read-only authority evaluation.");
            }
            catch (SqliteException ex) when (attempt < maxAttempts && IsTransientWalTransitionReadError(ex) &&
                                             (File.Exists(walPath) != hasWalBefore || File.Exists(shmPath) != hasShmBefore))
            {
                await Task.Delay(15 * attempt, token).ConfigureAwait(false);
            }
        }

        throw new SessionContentStoreException(
            Error.LockConflictOrBusy,
            "Unable to capture a consistent read-only authority snapshot across WAL/SHM transitions.");
    }

    private static async Task<SessionMigrationReadHandles> PinRootAsync(string root, CancellationToken token)
    {
        const int sharingViolation = unchecked((int)0x80070020);
        for (var attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return SessionMigrationReadHandles.Pin(root);
            }
            catch (IOException error) when (attempt < 4 && error.HResult == sharingViolation)
            {
                await Task.Delay(15 * attempt, token).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransientWalTransitionReadError(SqliteException ex) =>
        ex.SqliteErrorCode is 5 or 8 or 10 or 14; // BUSY / READONLY (incl. CANTINIT) / IOERR / CANTOPEN

    private static bool BytesEqual(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.SequenceEqual(right);

    /// <summary>
    ///     <para>写前重新核验 S7 与墓碑；遇 S8 旧根漂移立即返回只读错误并阻断写入、合并与自动清理。</para>
    ///     <para>Re-verifies S7 and tombstones before writes; rejects S8 legacy drift as read-only without merging or cleanup.</para>
    /// </summary>
    internal static async Task<SessionContentAccessResult> RequireWritableAsync(
        string directory, CancellationToken token, string? sessionId = null)
    {
        var access = await OpenAsync(directory, token, sessionId).ConfigureAwait(false);
        if (access.State == MigrationState.S8)
            throw new SessionContentStoreException(
                Error.ReadOnly,
                $"{LegacyDriftWarning}: new store is read-only; writes, merges, dual-writes, and automatic cleanup are forbidden.");
        if (access.State != MigrationState.S7)
            throw new SessionContentStoreException(
                Error.InconsistentMigrationState,
                $"Write rejected: store state is {access.State}.");
        return access;
    }

    /// <summary>
    ///     <para>在隔离 S7/S8 下阻断对独立 <c>session-index.db</c> 的任何读写访问。</para>
    ///     <para>Blocks any read or write access to standalone <c>session-index.db</c> under isolated S7/S8.</para>
    /// </summary>
    internal static void EnsureSessionIndexDisabled(SessionContentAccessResult access)
    {
        if (access.IndexDisabled)
            throw new SessionContentStoreException(
                Error.ReadOnly,
                $"Standalone {SessionStorePaths.LegacyIndexDatabaseFileName} is disabled in isolated {access.State}; query session table directly.");
    }

    /// <summary>
    ///     <para>直接从 v3 权威库 <c>session</c> 表读取首屏列表，停用独立 <c>session-index.db</c>。</para>
    ///     <para>Reads the first-screen session list directly from the v3 <c>session</c> table without touching <c>session-index.db</c>.</para>
    /// </summary>
    internal static async Task<IReadOnlyList<SessionContentListEntry>> ListSessionsAsync(
        string directory, int limit, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var root = Root(directory);
        _ = await OpenAsync(root, token).ConfigureAwait(false);

        var dbPath = Resolve(root, Database);
        var hasWal = File.Exists(dbPath + "-wal");
        using var db = SessionContentStoreEpoch.Open(dbPath, SqliteOpenMode.ReadOnly, live: hasWal);
        using var cmd = db.CreateCommand();
        cmd.CommandText = SessionContentQueryStore.ListSessionsFirstPageSql;
        cmd.Parameters.AddWithValue("$upperActivity", long.MaxValue);
        cmd.Parameters.AddWithValue("$limit", limit);

        var entries = new List<SessionContentListEntry>();
        using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            entries.Add(new(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt64(4) != 0,
                reader.GetInt64(5),
                reader.GetInt32(6),
                reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(11))));
        }
        return entries;
    }

    private static ImmutableHashSet<string> ReadAllTombstones(
        SqliteConnection db, SqliteTransaction tx, string? targetSessionId)
    {
        var deleted = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT session_id, state FROM session_tombstone";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            var state = reader.GetString(1);
            Require(IsId(id) && state is "pending" or "deleted", Error.DataCorruption);
            deleted.Add(id);
            if (targetSessionId != null && string.Equals(id, targetSessionId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    Error.StaleOrInvalidCursor,
                    $"Session '{targetSessionId}' is tombstoned ({state}).");
        }
        return deleted.ToImmutable();
    }
}
