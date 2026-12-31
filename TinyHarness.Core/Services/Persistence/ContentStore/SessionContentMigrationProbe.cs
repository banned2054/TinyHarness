using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using TinyHarness.Core.Exceptions;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionLegacyRootSnapshot;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>记录权威判定以外的预检阻断项。</para>
///     <para>Lists preflight blockers independent of authority.</para>
/// </summary>
internal enum ProbeBlock { MissingLock, BusyLock, Space, PendingDeletion, DeletionResidue, DatabaseSidecar, RestorePending, InvalidEvidence }

/// <summary>
///     <para>只记录瞬时观测，报告不授予写权限或持续租约。</para>
///     <para>Records observations without granting write access or a continuing lease.</para>
/// </summary>
internal sealed record MigrationProbeReport(
    SessionContentAuthority Authority, ImmutableHashSet<ProbeBlock> Blocks, ImmutableHashSet<string> Deleted,
    string? SourceFingerprint, long AvailableBytes, Error? Error, MigrationDiagnostic? Diagnostic, long? StoreEpoch)
{
    internal (int Sessions, long Bytes)? SourceSize { get; init; }
    internal bool CanCreateGlobalLock { get; init; }

    internal MigrationOperation Allowed =>
        Blocks.IsEmpty ? Authority.Allowed :
        Authority.State == MigrationState.S8 && Blocks.SetEquals([ProbeBlock.MissingLock])
            ? MigrationOperation.Diagnose | MigrationOperation.ReadContent
            : MigrationOperation.Diagnose;
}

/// <summary>
///     <para>只读检查静止副本，不创建锁或恢复日志。</para>
///     <para>Inspects a quiescent copy without creating locks or recovering journals.</para>
/// </summary>
internal static class SessionContentMigrationProbe
{
    /// <summary>
    ///     <para>核对目录、已有锁、标记及业务库，空间需求由调用者提供。</para>
    ///     <para>Checks paths, existing locks, markers and database against caller-supplied space needs.</para>
    /// </summary>
    internal static async Task<MigrationProbeReport> InspectAsync(
        string directory, long requiredBytes, CancellationToken cancellationToken, string? expectedIdentity = null,
        Action<string>? beforeOpen = null, Action? onSqlProgress = null, FileStream? heldGlobalLock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requiredBytes);
        cancellationToken.ThrowIfCancellationRequested();
        var blocks = ImmutableHashSet.CreateBuilder<ProbeBlock>();
        var deleted = ImmutableHashSet.CreateBuilder<string>();
        var locks = new List<FileStream>();
        var canCreateGlobalLock = false;
        (int Sessions, long Bytes)? sourceSize = null;
        long available = 0;
        long? epoch = null;
        MigrationDiagnostic? diagnostic = null;
        string? fingerprint = null;
        ExceptionDispatchInfo? progressFailure = null;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            using var pins = SessionMigrationReadHandles.Pin(root, beforeOpen);
            available = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
            if (available < requiredBytes) blocks.Add(ProbeBlock.Space);
            var paths = ListRoot(root, cancellationToken, blocks);
            if (paths.Contains(SessionStoreRestoreRecovery.RecordFileName))
            {
                blocks.Add(ProbeBlock.RestorePending);
                return Report(SessionContentAuthority.Invalid, Error.InconsistentMigrationState);
            }
            if (heldGlobalLock == null) ProbeLock(SessionStoreMigration.LeaseFileName);
            else
            {
                Require(paths.Contains(SessionStoreMigration.LeaseFileName));
                SessionMigrationReadHandles.VerifyRegularFile(heldGlobalLock.SafeFileHandle,
                    Path.Combine(root, SessionStoreMigration.LeaseFileName));
            }
            var sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (path == SessionStoreMigration.LeaseFileName) continue;
                foreach (var suffix in new[] { SessionLogFormat.LogFileSuffix, ".lock", ".images" })
                    if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && path.Length > suffix.Length &&
                        (suffix != ".lock" || IsId(path[..^suffix.Length])))
                        sessions.Add(path[..^suffix.Length] + ".lock");
            }
            foreach (var name in sessions) ProbeLock(name);

            var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(root, cancellationToken, beforeOpen).ConfigureAwait(false);
            fingerprint = snapshot.Fingerprint();
            sourceSize = (snapshot.LegacyFileFingerprints.Keys.Count(key =>
                !key.Contains('/') && key.EndsWith(SessionLogFormat.LogFileSuffix, StringComparison.OrdinalIgnoreCase)),
                snapshot.SourceBytes);
            var orgBytes = await ReadMarkerAsync(SessionStoreMigration.MarkerFileName).ConfigureAwait(false);
            var contentBytes = await ReadMarkerAsync(ContentFile).ConfigureAwait(false);
            var org = orgBytes == null ? null : ParseOrganization(orgBytes);
            var content = contentBytes == null ? null : ParseContent(contentBytes);
            if (expectedIdentity != null)
                Require(org?.StoreIdentity == expectedIdentity, Error.IdentityOrOwnershipConflict);

            const string database = SessionStoreDatabase.DatabaseFileName;
            if (paths.Contains(database + "-wal") || paths.Contains(database + "-shm") || paths.Contains(database + "-journal"))
            {
                blocks.Add(ProbeBlock.DatabaseSidecar);
                return Report(SessionContentAuthority.Invalid, Error.InconsistentMigrationState);
            }

            MigrationDatabase? db = null;
            // 保持禁止删除和写入的共享模式，直到复核标记、旧根和权威判定全部完成。
            var databasePath = Path.Combine(root, database);
            await using var file = paths.Contains(database) ? SessionMigrationReadHandles.Read(databasePath, beforeOpen) : null;
            if (file != null)
            {
                CheckPath(databasePath);
                var before = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
                db = ReadDatabase(databasePath, blocks, deleted, cancellationToken, CheckProgress, out epoch);
                progressFailure?.Throw();
                CheckPath(databasePath);
                file.Position = 0;
                var after = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
                Require(before.SequenceEqual(after), Error.IdentityOrOwnershipConflict);
            }

            Require(paths.SetEquals(ListRoot(root, cancellationToken, blocks)), Error.IdentityOrOwnershipConflict);
            Require(Same(orgBytes, await ReadMarkerAsync(SessionStoreMigration.MarkerFileName).ConfigureAwait(false)) &&
                    Same(contentBytes, await ReadMarkerAsync(ContentFile).ConfigureAwait(false)), Error.IdentityOrOwnershipConflict);
            var latest = await SessionLegacyRootSnapshot.CaptureAsync(root, cancellationToken, beforeOpen).ConfigureAwait(false);
            Require(snapshot.Compare(latest).IsEmpty, Error.IdentityOrOwnershipConflict);
            if (file != null) CheckPath(databasePath);
            var authority = SessionContentAuthority.Evaluate(org, content, db, snapshot);
            canCreateGlobalLock = (authority.State == MigrationState.S2 ||
                                   authority.State == MigrationState.S1 && !snapshot.LegacyFileFingerprints.IsEmpty) &&
                                  !paths.Contains("content-v2") && !paths.Contains(SessionStoreMigration.LeaseFileName) &&
                                  sessions.All(paths.Contains) && blocks.SetEquals([ProbeBlock.MissingLock]);
            return Report(authority, authority.State == MigrationState.S9 ? Error.InconsistentMigrationState : null);

            void ProbeLock(string name)
            {
                if (!paths.Contains(name))
                {
                    blocks.Add(ProbeBlock.MissingLock);
                    return;
                }
                var path = Path.Combine(root, name);
                CheckPath(path);
                try
                {
                    locks.Add(SessionMigrationReadHandles.Read(path, beforeOpen, exclusive: true));
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11)
                {
                    blocks.Add(ProbeBlock.BusyLock);
                    diagnostic ??= MigrationDiagnostic.From(Error.LockConflictOrBusy, ex);
                }
            }

            async Task<byte[]?> ReadMarkerAsync(string name)
            {
                if (!paths.Contains(name)) return null;
                var path = Path.Combine(root, name);
                CheckPath(path);
                await using var stream = SessionMigrationReadHandles.Read(path, beforeOpen);
                var bytes = await ReadBoundedAsync(stream, cancellationToken).ConfigureAwait(false);
                CheckPath(path);
                return bytes;
            }
        }
        catch (Exception) when (progressFailure != null)
        {
            // 中断码仅用于退出原生调用，向调用方保留钩子的异常及原始堆栈。
            progressFailure.Throw();
            throw;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 9 && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Migration inspection cancelled.", ex, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or
                                    SessionStoreDatabaseException or SessionContentStoreException)
        {
            blocks.Add(ProbeBlock.InvalidEvidence);
            diagnostic = MigrationDiagnostic.From(SessionContentErrorClassifier.ClassifyException(ex), ex);
            return Report(SessionContentAuthority.Invalid, diagnostic.Category);
        }
        finally
        {
            foreach (var handle in locks) handle.Dispose();
        }

        int CheckProgress()
        {
            try
            {
                if (progressFailure != null) return 1;
                onSqlProgress?.Invoke();
                return cancellationToken.IsCancellationRequested ? 1 : 0;
            }
            catch (Exception ex)
            {
                progressFailure ??= ExceptionDispatchInfo.Capture(ex);
                return 1;
            }
        }

        MigrationProbeReport Report(SessionContentAuthority authority, Error? error) =>
            new(authority, blocks.ToImmutable(), deleted.ToImmutable(), fingerprint, available,
                error ?? (blocks.Contains(ProbeBlock.BusyLock) ? Error.LockConflictOrBusy :
                          blocks.Contains(ProbeBlock.Space) ? Error.DiskFull :
                          blocks.Count != 0 ? Error.InconsistentMigrationState : null), diagnostic, epoch)
            { SourceSize = sourceSize, CanCreateGlobalLock = canCreateGlobalLock };
    }

    /// <summary>
    ///     <para>最多读取标记上限加一字节，拒绝读取期间的长度变化。</para>
    ///     <para>Reads at most the marker limit plus one byte and rejects length changes.</para>
    /// </summary>
    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var length = stream.Length;
        Require(length <= MaxMarkerBytes, Error.BudgetExceeded);
        var buffer = new byte[(int)length + 1];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Require(count <= length && stream.Length <= length, Error.BudgetExceeded);
        Require(count == length && stream.Length == length, Error.IdentityOrOwnershipConflict);
        return buffer[..count];
    }

    private static bool Same(byte[]? left, byte[]? right) =>
        left == null ? right == null : right != null && left.SequenceEqual(right);

    private static HashSet<string> ListRoot(
        string root, CancellationToken cancellationToken, ImmutableHashSet<ProbeBlock>.Builder blocks)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.GetFileName(path).Equals(SessionContentBackupFiles.PendingDeletions, StringComparison.OrdinalIgnoreCase) &&
                SessionContentBackupFiles.HasDeletionResidue(path))
                blocks.Add(ProbeBlock.DeletionResidue);
            CheckPath(path);
            Require(names.Add(Path.GetFileName(path)));
        }
        return names;
    }

    private static MigrationDatabase ReadDatabase(
        string path, ImmutableHashSet<ProbeBlock>.Builder blocks, ImmutableHashSet<string>.Builder deleted,
        CancellationToken cancellationToken, Func<int> checkProgress, out long? epoch)
    {
        epoch = null;
        cancellationToken.ThrowIfCancellationRequested();
        // 静止副本已排除旁文件。immutable 避免只读打开 WAL 模式主库时创建共享内存。
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(path).AbsoluteUri + "?immutable=1",
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        using var connection = new SqliteConnection(options.ToString());
        connection.Open();
        cancellationToken.ThrowIfCancellationRequested();
        // 注册晚于连接，注销和等待回调结束后才释放原生句柄。
        using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));

        string? Meta(string key) => SessionContentSchema.ReadMetaString(connection, null, key);
        var version = Meta("schema_version");
        Require(version is "2" or "3", Error.UnsupportedVersion);
        cancellationToken.ThrowIfCancellationRequested();
        var (identity, state) = version == "2"
            ? (SessionContentSchema.VerifyV2UpgradePreconditions(connection, null), "None")
            : SessionContentSchema.VerifyV3Structure(connection, null, requireNormalIsolatedCutoverNone: false);
        cancellationToken.ThrowIfCancellationRequested();
        var migration = Meta("migration_id");
        Require(IsId(migration), Error.IdentityOrOwnershipConflict);

        using var command = connection.CreateCommand();
        cancellationToken.ThrowIfCancellationRequested();
        // 进度检查覆盖发出 interrupt 时尚未开始执行 SQL 的间隙。
        SQLitePCL.raw.sqlite3_progress_handler(connection.Handle, 128, _ => checkProgress(), null);
        command.CommandText = "PRAGMA quick_check(1)";
        Require(command.ExecuteScalar() as string == "ok");
        cancellationToken.ThrowIfCancellationRequested();
        command.CommandText = "PRAGMA foreign_key_check";
        Require(command.ExecuteScalar() == null);
        cancellationToken.ThrowIfCancellationRequested();
        command.CommandText = "SELECT session_id, state FROM session_tombstone";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = reader.GetString(0);
                Require(IsId(id));
                if (reader.GetString(1) == "pending") blocks.Add(ProbeBlock.PendingDeletion);
                else
                {
                    Require(reader.GetString(1) == "deleted");
                    deleted.Add(id);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        command.CommandText = """
            SELECT key, value FROM store_meta WHERE key GLOB 'content_migration_*'
                OR key GLOB 'content_cutover_*' OR key IN ('post_cutover_write_count','store_epoch')
            """;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = reader.GetString(0);
                var value = reader.GetString(1);
                if (key is "content_cutover_state" or "content_migration_id" or "content_migration_v1.source") continue;
                if (key == "store_epoch")
                {
                    Require(long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                            number > 0 && value == number.ToString(CultureInfo.InvariantCulture), Error.InconsistentMigrationState);
                    epoch = number;
                }
                else if (key == "post_cutover_write_count") Require(state == "Completed" && ulong.TryParse(value, out _));
                else
                {
                    var parts = key.Split('.');
                    Require(parts is ["content_migration_v1", "progress" or "mapping", var session] &&
                            IsId(session) && !string.IsNullOrWhiteSpace(value), Error.InconsistentMigrationState);
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(version == "2" ? 2 : 3, identity, migration!, state, Meta("content_migration_id"),
                   Meta("content_migration_v1.source"));
    }
}
