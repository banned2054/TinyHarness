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
        token.ThrowIfCancellationRequested();
        var root = Root(directory);
        if (sessionId != null) Require(IsId(sessionId), Error.IdentityOrOwnershipConflict);

        using var pins = SessionMigrationReadHandles.Pin(root);
        var names = Names(root);
        Require(names.Contains(Database) && names.Contains(Organization) && names.Contains(ContentFile),
                Error.InconsistentMigrationState);

        var hasWal = names.Contains(Database + "-wal");
        var hasShm = names.Contains(Database + "-shm");
        Require(hasWal == hasShm, Error.InconsistentMigrationState);

        var orgBytes = await ReadMarkerBytesAsync(root, Organization, token).ConfigureAwait(false);
        var contentBytes = await ReadMarkerBytesAsync(root, ContentFile, token).ConfigureAwait(false);
        var org = ParseOrganization(orgBytes);
        var content = ParseContent(contentBytes);
        var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);

        var dbPath = Resolve(root, Database);
        await using var dbPin = hasWal ? null : SessionMigrationReadHandles.Read(dbPath);
        using var db = SessionContentStoreEpoch.Open(dbPath, SqliteOpenMode.ReadOnly, live: hasWal);
        MigrationDatabase dbEvidence;
        long epoch;
        ImmutableHashSet<string> deleted;
        using (var tx = db.BeginTransaction(deferred: true))
        {
            dbEvidence = ReadDatabaseFacts(db, tx);
            epoch = SessionContentStoreEpoch.Read(db, tx);
            deleted = ReadAllTombstones(db, tx, sessionId);
        }

        // 复核标记与旧根在判定期间未发生变化。
        var orgBytesAfter = await ReadMarkerBytesAsync(root, Organization, token).ConfigureAwait(false);
        var contentBytesAfter = await ReadMarkerBytesAsync(root, ContentFile, token).ConfigureAwait(false);
        Require(orgBytes.SequenceEqual(orgBytesAfter) && contentBytes.SequenceEqual(contentBytesAfter),
                Error.IdentityOrOwnershipConflict);
        var latest = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);
        if (!snapshot.Compare(latest).IsEmpty)
            snapshot = latest;

        var authority = SessionContentAuthority.Evaluate(org, content, dbEvidence, snapshot);
        return authority.State switch
        {
            MigrationState.S7 => new(MigrationState.S7, authority, epoch, dbEvidence.StoreIdentity,
                                     Warning: null, IndexDisabled: true, deleted),
            MigrationState.S8 => new(MigrationState.S8, authority, epoch, dbEvidence.StoreIdentity,
                                     Warning: LegacyDriftWarning, IndexDisabled: true, deleted),
            _ => throw new SessionContentStoreException(
                Error.InconsistentMigrationState,
                $"Store access requires S7 or S8 authority state, found {authority.State}.")
        };
    }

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
                $"Standalone {SessionIndexStore.DatabaseFileName} is disabled in isolated {access.State}; query session table directly.");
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
