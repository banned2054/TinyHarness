using Microsoft.Data.Sqlite;
using System.Globalization;
using TinyHarness.Core.Exceptions;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal sealed partial class SessionContentAttachmentStore
{
    /// <summary>
    ///     <para>
    ///         只读扫描孤立附件：不获取租约、不创建目录或文件、不删除任何文件；
    ///         任何在 <c>session_attachment</c> 中仍有登记（含 <c>active</c>、<c>missing</c>、<c>deleted</c>）的原件
    ///         均不判为孤立，未知条目单独列报。
    ///     </para>
    ///     <para>
    ///         Read-only scan for orphan attachments: acquires no lease, creates no files, deletes nothing; any original
    ///         still referenced in <c>session_attachment</c> (whether active, missing, or deleted) is never treated as an
    ///         orphan, and unknown entries are reported separately.
    ///     </para>
    /// </summary>
    internal async Task<SessionContentOrphanScanResult> ScanOrphanFilesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var readTx = connection.BeginTransaction(deferred : true);
        return ScanOrphanFilesCore(connection, readTx);
    }

    /// <summary>
    ///     <para>
    ///         显式回收孤立附件：获取与发布相同的 store 租约，在已核验的 v3 <c>BEGIN IMMEDIATE</c> 事务下
    ///         再次核对全部 <c>session_attachment</c> 登记与逐级路径安全，仅删除确认为无登记的孤立 <c>.pending</c> 与
    ///         <c>.original</c>，绝不碰未知文件、有登记记录（含 <c>missing</c>）的原件或旧 <c>&lt;sid&gt;.images</c> 目录。
    ///     </para>
    ///     <para>
    ///         Explicitly reclaims orphan attachments under the same store lease, re-verifying all
    ///         <c>session_attachment</c> rows inside a verified v3 <c>BEGIN IMMEDIATE</c> transaction before deleting
    ///         only unreferenced orphan <c>.pending</c> and <c>.original</c> files; unknown entries, registered originals
    ///         (including <c>missing</c>), and legacy directories are untouched.
    ///     </para>
    /// </summary>
    internal async Task<SessionContentOrphanReclaimResult> ReclaimOrphanFilesAsync(CancellationToken cancellationToken)
    {
        await using var lease      = await _database.AcquireStoreLeaseAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var       tx         = _database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);

        var scan    = ScanOrphanFilesCore(connection, tx);
        var deleted = new List<string>(scan.OrphanPendingFiles.Count + scan.OrphanOriginalFiles.Count);

        foreach (var candidate in scan.OrphanPendingFiles.Concat(scan.OrphanOriginalFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, candidate, createMissingDirectories : false);
            if (!File.Exists(candidate)) continue;
            File.Delete(candidate);
            deleted.Add(candidate);
        }

        tx.Commit();
        return new SessionContentOrphanReclaimResult(deleted, scan.UnknownEntries);
    }

    /// <summary>
    ///     <para>落入 <c>pending</c> 墓碑：经已核验的 v3 连接与写事务立即阻断该会话全部读写与提交。</para>
    ///     <para>Records a <c>pending</c> tombstone through a verified v3 connection and transaction, blocking all access.</para>
    /// </summary>
    internal static void MarkSessionTombstonePendingInTransaction(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long requestedUtcMs)
    {
        RequireValidHex32(sessionId, nameof(sessionId));
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc)
            VALUES ($sid, 'pending', $utc, $utc)
            ON CONFLICT(session_id) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$utc", requestedUtcMs);
        cmd.ExecuteNonQuery();
    }

    internal static string[] CollectAndVerifyPendingAttachmentsInTransaction(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        if (ReadTombstoneState(connection, tx, sessionId) != "pending")
            throw new SessionStoreDatabaseException(
                $"Tombstone state for '{sessionId}' is not 'pending' before cleanup pre-check.");

        VerifyNoAbnormalAttachmentPathsTargetingSession(connection, tx, sessionId);
        var paths = new List<string>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT relative_path FROM session_attachment WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            paths.Add(reader.GetString(0));
        return paths.ToArray();
    }

    internal static void DeleteSessionAttachmentDirectoryUnderLease(
        string storeDirectory, string sessionId, CancellationToken cancellationToken,
        Action<string>? beforeDeleteFile = null)
    {
        var sessionDir = ResolveContainedRelativePath(
            storeDirectory, Path.Combine(ContentV2DirectoryName, ImagesDirectoryName, sessionId));
        if (!ValidateDirectoryChainForCleanup(storeDirectory, sessionDir)) return;

        // 固定目标目录链后按句柄核验并标记 delete-on-close，消除枚举到删除期间的替换/链接重定向窗口。
        var imagesDir = Path.GetDirectoryName(sessionDir)!;
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Handle-pinned attachment cleanup requires Windows.");

        using var dirPins = SessionMigrationReadHandles.PinForPublish(sessionDir);
        var entries = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(sessionDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureHierarchyContainedAndNotReparse(storeDirectory, entry, createMissingDirectories : false);
            var attrs = TryGetAttributesStrict(entry)
                     ?? throw new SessionStoreDatabaseException($"Cleanup entry '{entry}' is unreadable.");
            var ext  = Path.GetExtension(entry);
            var stem = Path.GetFileNameWithoutExtension(entry);
            if ((attrs & FileAttributes.Directory) != 0 ||
                (ext is not (OriginalSuffix or PendingSuffix)) ||
                !IsValidHex32(stem))
                throw new SessionStoreDatabaseException(
                    $"Refusing to delete unexpected entry '{entry}' in session attachment directory '{sessionDir}'.");

            entries.Add(entry);
        }

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SessionMigrationReadHandles.DeleteVerifiedFileByHandle(
                dirPins.DirectoryHandle, Path.GetFileName(entry), entry, beforeDeleteFile);
        }

        dirPins.Dispose();
        using var parentPins = SessionMigrationReadHandles.PinForPublish(imagesDir);
        SessionMigrationReadHandles.DeleteEmptyDirectoryByHandle(
            parentPins.DirectoryHandle, Path.GetFileName(sessionDir), sessionDir);
    }

    internal static void DeleteV3SessionRowsInTransaction(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        foreach (var table in SessionContentSchema.ReverseFkDeleteOrder)
        {
            using var del = connection.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM {table} WHERE session_id = $sid;";
            del.Parameters.AddWithValue("$sid", sessionId);
            del.ExecuteNonQuery();
        }
    }

    internal static void MarkSessionTombstoneDeletedInTransaction(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long updatedUtcMs)
    {
        using var mark = connection.CreateCommand();
        mark.Transaction = tx;
        mark.CommandText = """
            UPDATE session_tombstone
            SET state = 'deleted', updated_utc = $utc
            WHERE session_id = $sid;
            """;
        mark.Parameters.AddWithValue("$utc", updatedUtcMs);
        mark.Parameters.AddWithValue("$sid", sessionId);
        mark.ExecuteNonQuery();
    }

    internal async Task MarkSessionTombstonePendingAsync(
        string sessionId, long requestedUtcMs, CancellationToken cancellationToken)
    {
        RequireValidHex32(sessionId, nameof(sessionId));
        await using var lease      = await _database.AcquireStoreLeaseAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var       tx         = _database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);

        MarkSessionTombstonePendingInTransaction(connection, tx, sessionId, requestedUtcMs);
        tx.Commit();
    }

    /// <summary>
    ///     <para>
    ///         受控清理已落 <c>pending</c> 墓碑的会话（可断点续清）：持 store 租约在已核验的 v3 库上校验
    ///         <c>pending</c> 状态与附件路径组件（路径异常、非目录占位、重解析点或未知条目均严格拒绝，绝不当作不存在），
    ///         安全清理该会话 <c>content-v2/images/&lt;sid&gt;</c> 内的已识别附件后，再在 <c>BEGIN IMMEDIATE</c>
    ///         事务内按外键逆序清理全部 19 张 v3 表并推进墓碑至永久 <c>deleted</c>。
    ///     </para>
    ///     <para>
    ///         Resumable controlled cleanup of a <c>pending</c>-tombstoned session under the store lease on a verified v3
    ///         database: validates path components strictly (refusing non-directory placeholders, reparse points, path
    ///         failures, or unknown entries instead of treating them as absent), deletes recognized session files, then
    ///         clears all 19 v3 tables in reverse FK order inside <c>BEGIN IMMEDIATE</c> and marks <c>deleted</c>.
    ///     </para>
    /// </summary>
    internal async Task CleanupTombstonedSessionAsync(
        string                                       sessionId,
        long                                         updatedUtcMs,
        CancellationToken                            cancellationToken,
        Action<SqliteConnection, SqliteTransaction>? beforeDbCommitFaultHook = null)
    {
        RequireValidHex32(sessionId, nameof(sessionId));
        await using var lease      = await _database.AcquireStoreLeaseAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);

        var tombstoneState = ReadTombstoneState(connection, tx : null, sessionId);
        if (tombstoneState != "pending")
            throw new SessionStoreDatabaseException(
                $"Controlled session cleanup requires a 'pending' tombstone for '{sessionId}', found '{tombstoneState ?? "(none)"}'.");

        // 1. 删除任何文件前，先在 BEGIN IMMEDIATE 核验 DB 中附件路径登记无异常且无跨会话指向本目录。
        using (var checkTx = _database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken))
            _ = CollectAndVerifyPendingAttachmentsInTransaction(connection, checkTx, sessionId);

        // 2. 严格逐级核验路径组件并先全量预检目录内条目，发现任何未知条目或非法占位立即拒绝且不删任何文件。
        DeleteSessionAttachmentDirectoryUnderLease(_database.StoreDirectory, sessionId, cancellationToken);

        // 3. 在已核验的 v3 BEGIN IMMEDIATE 事务内按外键逆序清理全部 19 张 v3 表并推进墓碑至永久 deleted。
        using var tx = _database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);
        if (ReadTombstoneState(connection, tx, sessionId) != "pending")
            throw new SessionStoreDatabaseException(
                $"Tombstone state for '{sessionId}' changed before cleanup commit.");

        DeleteV3SessionRowsInTransaction(connection, tx, sessionId);
        MarkSessionTombstoneDeletedInTransaction(connection, tx, sessionId, updatedUtcMs);

        beforeDbCommitFaultHook?.Invoke(connection, tx);
        tx.Commit();
    }

    internal static bool IsValidHex32(string? value) =>
        value is { Length: 32 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    internal static void RequireValidHex32(string? value, string paramName)
    {
        if (!IsValidHex32(value))
            throw new SessionStoreDatabaseException(
                $"Identifier '{paramName}' must be 32 lowercase hexadecimal characters (got '{value ?? "(null)"}').");
    }

    internal static string ResolveContainedRelativePath(string rootDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new SessionStoreDatabaseException("Relative attachment path cannot be empty.");
        if (Path.IsPathRooted(relativePath) || Path.IsPathFullyQualified(relativePath))
            throw new SessionStoreDatabaseException($"Relative path '{relativePath}' must not be rooted.");

        var segments = relativePath.Split(['\\', '/'], StringSplitOptions.None);
        if (segments.Any(s => s is "" or "." or ".." || s.Contains(':')))
            throw new SessionStoreDatabaseException(
                $"Relative path '{relativePath}' contains illegal traversal or empty segments.");

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        EnsureHierarchyContainedAndNotReparse(fullRoot, fullPath, createMissingDirectories : false);
        return fullPath;
    }

    internal static void EnsureHierarchyContainedAndNotReparse(
        string rootDirectory, string fullPath, bool createMissingDirectories)
    {
        var normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        var normPath = Path.GetFullPath(fullPath);
        var prefix   = normRoot + Path.DirectorySeparatorChar;
        if (!normPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(normPath, normRoot, StringComparison.OrdinalIgnoreCase))
            throw new SessionStoreDatabaseException($"Path '{normPath}' escapes store root '{normRoot}'.");

        if (TryGetAttributesStrict(normRoot) is { } rootAttrs && IsReparsePoint(normRoot, rootAttrs))
            throw new SessionStoreDatabaseException($"Store root '{normRoot}' is a symlink or reparse point.");

        if (string.Equals(normPath, normRoot, StringComparison.OrdinalIgnoreCase)) return;

        var current   = normRoot;
        var remainder = normPath[prefix.Length..];
        var segments  = remainder.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            var attrs = TryGetAttributesStrict(current);
            if (attrs is not null)
            {
                if (IsReparsePoint(current, attrs.Value))
                    throw new SessionStoreDatabaseException(
                        $"Path segment '{current}' is a symlink or reparse point and is forbidden.");
            }
            else if (createMissingDirectories)
            {
                Directory.CreateDirectory(current);
                var createdAttrs = TryGetAttributesStrict(current)
                                ?? throw new SessionStoreDatabaseException($"Created directory '{current}' is inaccessible.");
                if (IsReparsePoint(current, createdAttrs))
                    throw new SessionStoreDatabaseException(
                        $"Created directory '{current}' is a symlink or reparse point and is forbidden.");
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         严格逐级核验清理目标目录链：任何已存在段若不是目录、是重解析点或属性读取失败均抛出异常；
    ///         仅在目录链完全合法且目标目录确定不存在时返回 <c>false</c>。
    ///     </para>
    ///     <para>
    ///         Strictly validates the directory chain for cleanup: throws if any existing segment is a non-directory,
    ///         a reparse point, or unreadable; returns <c>false</c> only when the target directory definitively does not exist.
    ///     </para>
    /// </summary>
    private static bool ValidateDirectoryChainForCleanup(string rootDirectory, string targetSessionDir)
    {
        var normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        var normDir  = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetSessionDir));
        var prefix   = normRoot + Path.DirectorySeparatorChar;
        if (!normDir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new SessionStoreDatabaseException($"Cleanup directory '{normDir}' escapes store root '{normRoot}'.");

        var rootAttrs = TryGetAttributesStrict(normRoot);
        if (rootAttrs is null) return false;
        if ((rootAttrs.Value & FileAttributes.Directory) == 0 || IsReparsePoint(normRoot, rootAttrs.Value))
            throw new SessionStoreDatabaseException($"Store root '{normRoot}' is not a regular non-reparse directory.");

        var current  = normRoot;
        var segments = normDir[prefix.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var seg in segments)
        {
            current = Path.Combine(current, seg);
            var attrs = TryGetAttributesStrict(current);
            if (attrs is null) return false;
            if ((attrs.Value & FileAttributes.Directory) == 0)
                throw new SessionStoreDatabaseException(
                    $"Cleanup path component '{current}' is occupied by a file instead of a directory.");
            if (IsReparsePoint(current, attrs.Value))
                throw new SessionStoreDatabaseException(
                    $"Cleanup path component '{current}' is a symlink or reparse point.");
        }

        return true;
    }

    private static FileAttributes? TryGetAttributesStrict(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                      or PathTooLongException)
        {
            throw new SessionStoreDatabaseException($"Cannot inspect path '{path}': {ex.Message}", ex);
        }
    }

    private SessionContentOrphanScanResult ScanOrphanFilesCore(SqliteConnection connection, SqliteTransaction tx)
    {
        var pending  = new List<string>();
        var original = new List<string>();
        var unknown  = new List<string>();

        var imagesRootAttrs = TryGetAttributesStrict(ContentV2ImagesRoot);
        if (imagesRootAttrs is null)
            return new SessionContentOrphanScanResult(pending, original, unknown);
        if ((imagesRootAttrs.Value & FileAttributes.Directory) == 0)
            throw new SessionStoreDatabaseException(
                $"Attachment images root '{ContentV2ImagesRoot}' is not a directory.");

        EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, ContentV2ImagesRoot, createMissingDirectories : false);

        // 加载全部已登记记录并核验每条 relative_path 与规范路径严格一致；存在任何异常登记时失败关闭，不返回可删候选。
        var registeredKeys = LoadAndVerifyAllRegisteredAttachmentKeys(connection, tx);

        foreach (var entry in Directory.EnumerateFileSystemEntries(ContentV2ImagesRoot))
        {
            EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, entry, createMissingDirectories : false);
            var entryAttrs = TryGetAttributesStrict(entry)
                          ?? throw new SessionStoreDatabaseException($"Enumerated entry '{entry}' disappeared or is unreadable.");
            var sid = Path.GetFileName(entry);
            if ((entryAttrs & FileAttributes.Directory) == 0 || !IsValidHex32(sid))
            {
                unknown.Add(entry);
                continue;
            }

            foreach (var child in Directory.EnumerateFileSystemEntries(entry))
            {
                EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, child, createMissingDirectories : false);
                var childAttrs = TryGetAttributesStrict(child)
                              ?? throw new SessionStoreDatabaseException($"Enumerated entry '{child}' disappeared or is unreadable.");
                if ((childAttrs & FileAttributes.Directory) != 0)
                {
                    unknown.Add(child);
                    continue;
                }

                var ext  = Path.GetExtension(child);
                var stem = Path.GetFileNameWithoutExtension(child);
                if (ext == PendingSuffix && IsValidHex32(stem))
                {
                    pending.Add(child);
                }
                else if (ext == OriginalSuffix && IsValidHex32(stem))
                {
                    if (!registeredKeys.Contains((sid, stem)))
                        original.Add(child);
                }
                else
                {
                    unknown.Add(child);
                }
            }
        }

        return new SessionContentOrphanScanResult(pending, original, unknown);
    }

    private static HashSet<(string SessionId, string AttachmentId)> LoadAndVerifyAllRegisteredAttachmentKeys(
        SqliteConnection connection, SqliteTransaction tx)
    {
        var keys = new HashSet<(string SessionId, string AttachmentId)>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT session_id, attachment_id, relative_path FROM session_attachment;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var sid     = reader.GetString(0);
            var aid     = reader.GetString(1);
            var relPath = reader.GetString(2);
            var expectedRelPath = GetCanonicalRelativePath(sid, aid);
            if (!string.Equals(relPath, expectedRelPath, StringComparison.Ordinal))
                throw new SessionStoreDatabaseException(
                    $"Abnormal attachment relative_path detected for ({sid}, {aid}): '{relPath}' (expected '{expectedRelPath}'); refusing orphan scan/reclamation to prevent data loss.");
            keys.Add((sid, aid));
        }
        return keys;
    }

    private static void VerifyNoAbnormalAttachmentPathsTargetingSession(
        SqliteConnection connection, SqliteTransaction tx, string targetSessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT session_id, attachment_id, relative_path FROM session_attachment;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var sid     = reader.GetString(0);
            var aid     = reader.GetString(1);
            var relPath = reader.GetString(2);
            var expectedRelPath = GetCanonicalRelativePath(sid, aid);
            if (string.Equals(relPath, expectedRelPath, StringComparison.Ordinal))
                continue;

            // 本会话自身登记路径异常，或跨会话异常路径指向本会话目录，均失败关闭以防误删。
            if (string.Equals(sid, targetSessionId, StringComparison.Ordinal) ||
                relPath.Contains(targetSessionId, StringComparison.OrdinalIgnoreCase))
                throw new SessionStoreDatabaseException(
                    $"Abnormal attachment relative_path '{relPath}' for ({sid}, {aid}) prevents safe tombstone cleanup of session '{targetSessionId}'.");
        }
    }

    private static SessionContentAttachmentRecord? ReadAttachmentRow(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, string attachmentId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT session_id, input_id, attachment_id, relative_path, mime_type, byte_length, sha256, state, created_utc
            FROM session_attachment
            WHERE session_id = $sid AND attachment_id = $aid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$aid", attachmentId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        return new SessionContentAttachmentRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetInt64(8));
    }

    private static bool ExistsImageInput(SqliteConnection connection, SqliteTransaction? tx, string sessionId, string inputId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM session_image_input WHERE session_id = $sid AND input_id = $iid LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$iid", inputId);
        return cmd.ExecuteScalar() is not null;
    }

    private static int? ReadImageInputEpoch(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string inputId, long commitPos)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT model_epoch FROM session_image_input
            WHERE session_id = $sid AND input_id = $iid AND created_commit_pos = $pos;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$iid", inputId);
        cmd.Parameters.AddWithValue("$pos", commitPos);
        var val = cmd.ExecuteScalar();
        return val is null or DBNull ? null : Convert.ToInt32(val, CultureInfo.InvariantCulture);
    }

    private static bool MatchesCommittedTurn(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string turnId, int turnOrder,
        string userInputContentId, string imageInputId, long commitPos)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM session_turn
            WHERE session_id = $sid
              AND turn_id = $tid
              AND turn_order = $ord
              AND user_input_content_id = $cid
              AND image_input_id = $iid
              AND created_commit_pos = $pos
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$tid", turnId);
        cmd.Parameters.AddWithValue("$ord", turnOrder);
        cmd.Parameters.AddWithValue("$cid", userInputContentId);
        cmd.Parameters.AddWithValue("$iid", imageInputId);
        cmd.Parameters.AddWithValue("$pos", commitPos);
        return cmd.ExecuteScalar() is not null;
    }

    private static bool MatchesCommittedUserProtocolMessage(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string messageId, int protocolIndex,
        string imageInputId, long commitPos, string eventId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM protocol_message
            WHERE session_id = $sid
              AND message_id = $mid
              AND protocol_index = $pidx
              AND run_id IS NULL
              AND role = 'User'
              AND tool_call_id IS NULL
              AND tool_name IS NULL
              AND image_input_id = $iid
              AND created_commit_pos = $pos
              AND created_event_index = 0
              AND event_id = $eid
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$mid", messageId);
        cmd.Parameters.AddWithValue("$pidx", protocolIndex);
        cmd.Parameters.AddWithValue("$iid", imageInputId);
        cmd.Parameters.AddWithValue("$pos", commitPos);
        cmd.Parameters.AddWithValue("$eid", eventId);
        return cmd.ExecuteScalar() is not null;
    }

    private static bool MatchesExactSingleUserTextMessagePart(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string messageId, string expectedContentId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT part_index, part_kind, content_id, protocol_item_id, phase, opaque_sha256,
                   run_id, invocation_id, tool_call_id, tool_name
            FROM protocol_message_part
            WHERE session_id = $sid AND message_id = $mid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$mid", messageId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return false;

        var matches = reader.GetInt32(0) == 0 &&
                      string.Equals(reader.GetString(1), "text", StringComparison.Ordinal) &&
                      !reader.IsDBNull(2) &&
                      string.Equals(reader.GetString(2), expectedContentId, StringComparison.Ordinal) &&
                      reader.IsDBNull(3) &&
                      reader.IsDBNull(4) &&
                      reader.IsDBNull(5) &&
                      reader.IsDBNull(6) &&
                      reader.IsDBNull(7) &&
                      reader.IsDBNull(8) &&
                      reader.IsDBNull(9);

        // 绝不允许存在额外分段。
        return matches && !reader.Read();
    }

    private static int ReadNextTurnOrder(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(turn_order) + 1, 0) FROM session_turn WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static int ReadNextProtocolIndex(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(protocol_index) + 1, 0) FROM protocol_message WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    internal static string? ReadTombstoneState(SqliteConnection connection, SqliteTransaction? tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT state FROM session_tombstone WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return cmd.ExecuteScalar() as string;
    }

    private static bool IsReparsePoint(string path, FileAttributes attrs)
    {
        if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
        FileSystemInfo info = (attrs & FileAttributes.Directory) != 0
            ? new DirectoryInfo(path)
            : new FileInfo(path);
        return info.LinkTarget is not null;
    }
}
