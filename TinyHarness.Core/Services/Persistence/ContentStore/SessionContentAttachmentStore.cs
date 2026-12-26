using Microsoft.Data.Sqlite;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>已登记的外部图片原件元数据记录。</para>
///     <para>Persisted metadata record for a registered external image attachment original.</para>
/// </summary>
internal sealed record SessionContentAttachmentRecord(
    string SessionId,
    string InputId,
    string AttachmentId,
    string RelativePath,
    string MimeType,
    int    ByteLength,
    string Sha256,
    string State,
    long   CreatedUtcMs);

/// <summary>
///     <para>只读孤立附件扫描结果：将可识别的孤立临时/原件与未知文件严格分列，扫描本身不删除任何文件。</para>
///     <para>
///         Read-only orphan attachment scan result separating recognized orphan pending/original files from unknown
///         entries; scanning never deletes any file.
///     </para>
/// </summary>
internal sealed record SessionContentOrphanScanResult(
    IReadOnlyList<string> OrphanPendingFiles,
    IReadOnlyList<string> OrphanOriginalFiles,
    IReadOnlyList<string> UnknownEntries);

/// <summary>
///     <para>显式孤立附件回收结果：仅删除持锁核验后的孤立临时/原件，绝不触碰未知文件或有登记记录的原件。</para>
///     <para>
///         Explicit orphan reclamation result: deletes only lease-verified orphan pending/original files and never
///         touches unknown entries or any registered original.
///     </para>
/// </summary>
internal sealed record SessionContentOrphanReclaimResult(
    IReadOnlyList<string> DeletedFiles,
    IReadOnlyList<string> SkippedUnknownEntries);

/// <summary>
///     <para>含图用户消息与附件同事务发布请求。</para>
///     <para>Request to atomically publish an external image attachment alongside its user turn and protocol message.</para>
/// </summary>
internal sealed record SessionImageMessagePublishRequest(
    string SessionId,
    string InputId,
    string AttachmentId,
    string MimeType,
    byte[] Bytes,
    int    ModelEpoch,
    string CommitId,
    string TurnId,
    int    TurnOrder,
    string UserText,
    string MessageId,
    int    ProtocolIndex,
    string EventId,
    long   WrittenUtcMs);

/// <summary>
///     <para>
///         隔离目录 <c>content-v2/images/&lt;sessionId&gt;/&lt;attachmentId&gt;.original</c> 下的外部附件与墓碑生命周期存储：
///         外层统一获取一次 <see cref="SessionStoreMigration.AcquireLeaseAsync" />，内部无重入，固定锁序为“先租约、后写事务”；
///         每次访问均通过常规 v3 连接核验版本、格式、切换态与一致的 <c>store_identity</c>；
///         重放在任何磁盘发布前核对全字段载荷、已提交事实与磁盘原件，新输入不可绑定多回合且校验序号连续；
///         文件读取先核对规范路径与长度上限再有界异步读取；确定失败仅回滚本次新建且无 DB 引用的文件，
///         不确定提交或提交后读回失败保留原件并毒化停写。
///     </para>
///     <para>
///         External attachment and tombstone lifecycle store under isolated <c>content-v2/images/&lt;sessionId&gt;/&lt;attachmentId&gt;.original</c>:
///         acquires <see cref="SessionStoreMigration.AcquireLeaseAsync" /> once at the outer boundary with no reentrancy
///         and a fixed lock order (lease first, then write transaction); validates v3 metadata and consistent
///         <c>store_identity</c> on every operation; verifies full-field payload, committed facts, and disk original on
///         replay before any disk writes; enforces single-turn input ownership and contiguous ordinals; reads files with
///         bounded async I/O against canonical paths; rolls back only newly created unreferenced files on deterministic
///         failure while preserving originals and poisoning the writer on uncertain outcomes.
///     </para>
/// </summary>
internal sealed partial class SessionContentAttachmentStore
{
    private const string ContentV2DirectoryName = "content-v2";
    private const string ImagesDirectoryName    = "images";
    private const string OriginalSuffix         = ".original";
    private const string PendingSuffix          = ".pending";
    private const string CanonicalPayloadDomain = "th.image-msg-publish.v1";

    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier : false, throwOnInvalidBytes : true);

    private readonly SessionContentDatabase _database;
    private readonly Lock                   _poisonLock = new();
    private          bool                   _isWritePoisoned;

    internal SessionContentAttachmentStore(SessionContentDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <summary>
    ///     <para>写入器是否因提交结果不确定或提交后读回失败而进入停写毒化态。</para>
    ///     <para>Whether this writer entered a poisoned stop-write state after an uncertain commit or post-commit readback failure.</para>
    /// </summary>
    internal bool IsWritePoisoned
    {
        get
        {
            lock (_poisonLock) return _isWritePoisoned;
        }
    }

    internal string ContentV2ImagesRoot =>
        Path.Combine(_database.StoreDirectory, ContentV2DirectoryName, ImagesDirectoryName);

    internal static string GetCanonicalRelativePath(string sessionId, string attachmentId)
    {
        RequireValidHex32(sessionId, nameof(sessionId));
        RequireValidHex32(attachmentId, nameof(attachmentId));
        return Path.Combine(ContentV2DirectoryName, ImagesDirectoryName, sessionId, $"{attachmentId}{OriginalSuffix}");
    }

    internal string GetAttachmentFullPath(string sessionId, string attachmentId)
    {
        var relativePath = GetCanonicalRelativePath(sessionId, attachmentId);
        return ResolveContainedRelativePath(_database.StoreDirectory, relativePath);
    }

    /// <summary>
    ///     <para>
    ///         原子发布外部图片原件并同事务提交 <c>session_image_input</c>、<c>session_attachment</c>、
    ///         <c>session_turn</c> 与真实 <c>protocol_message</c>。
    ///     </para>
    ///     <para>
    ///         Atomically publishes an external image original and commits <c>session_image_input</c>,
    ///         <c>session_attachment</c>, <c>session_turn</c>, and a real <c>protocol_message</c> in one transaction.
    ///     </para>
    /// </summary>
    internal async Task<(SessionContentAttachmentRecord Attachment, SessionContentCommitReceipt Receipt)>
        PublishImageUserMessageAsync(
            SessionImageMessagePublishRequest            request,
            CancellationToken                            cancellationToken,
            Action<SqliteConnection, SqliteTransaction>? beforeCommitFaultHook = null,
            Action?                                      afterCommitUncertainHook = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Bytes);
        EnsureNotPoisoned();

        // 等待租约前固定输入字节快照，防止调用方在排队期间篡改可变数组。
        var bytesSnapshot = request.Bytes.ToArray();

        RequireValidHex32(request.SessionId, nameof(request.SessionId));
        RequireValidHex32(request.InputId, nameof(request.InputId));
        RequireValidHex32(request.AttachmentId, nameof(request.AttachmentId));
        if (string.IsNullOrWhiteSpace(request.CommitId) || request.CommitId.Length > 128)
            throw new SessionStoreDatabaseException($"Invalid CommitId '{request.CommitId}'.");
        if (string.IsNullOrWhiteSpace(request.TurnId))
            throw new SessionStoreDatabaseException("TurnId cannot be empty.");
        if (request.TurnOrder < 0)
            throw new SessionStoreDatabaseException($"TurnOrder must be non-negative, got {request.TurnOrder}.");
        if (request.ModelEpoch < 0)
            throw new SessionStoreDatabaseException($"ModelEpoch must be non-negative, got {request.ModelEpoch}.");
        if (string.IsNullOrWhiteSpace(request.MessageId))
            throw new SessionStoreDatabaseException("MessageId cannot be empty.");
        if (request.ProtocolIndex < 0)
            throw new SessionStoreDatabaseException($"ProtocolIndex must be non-negative, got {request.ProtocolIndex}.");
        if (string.IsNullOrWhiteSpace(request.EventId))
            throw new SessionStoreDatabaseException("EventId cannot be empty.");
        ArgumentNullException.ThrowIfNull(request.UserText);

        ValidateImageBytes(request.MimeType, bytesSnapshot);

        var incomingSha      = Convert.ToHexStringLower(SHA256.HashData(bytesSnapshot));
        var canonicalRelPath = GetCanonicalRelativePath(request.SessionId, request.AttachmentId);
        var finalPath        = ResolveContainedRelativePath(_database.StoreDirectory, canonicalRelPath);
        var canonicalPayload = BuildCanonicalPublishPayload(request, incomingSha, bytesSnapshot.Length);
        var expectedPayloadSha = SessionContentBatchCommitter.ComputeSha256Hex(canonicalPayload);

        // 外层获取一次 store 租约，覆盖重放检查、磁盘发布、DB 写事务与结果核对/回滚全程，内部绝不重入。
        await using var lease = await _database.AcquireStoreLeaseAsync(cancellationToken).ConfigureAwait(false);

        // 进入租约后再次检查毒化，阻止排队调用越过停写边界。
        EnsureNotPoisoned();

        await using var connection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);

        // 1. 在任何磁盘发布前，先核对墓碑、已有 CommitId 重放与新输入/附件唯一性。
        var replayResult = await TryVerifyIdempotentReplayBeforeDiskPublishAsync(
            connection, request, bytesSnapshot, incomingSha, canonicalRelPath, finalPath, expectedPayloadSha, cancellationToken)
            .ConfigureAwait(false);
        if (replayResult is not null)
            return replayResult.Value;

        // 新提交前提校验：禁止新输入绑定多回合或复用已有附件 ID。
        if (ExistsImageInput(connection, tx : null, request.SessionId, request.InputId))
            throw new SessionStoreDatabaseException(
                $"Image input '{request.InputId}' in session '{request.SessionId}' already exists and cannot be bound to another turn.");

        if (ReadAttachmentRow(connection, tx : null, request.SessionId, request.AttachmentId) is not null)
            throw new SessionStoreDatabaseException(
                $"Attachment '{request.AttachmentId}' in session '{request.SessionId}' already exists.");

        // 2. 磁盘准备与无覆盖发布（在开启 DB 写事务前完成文件落盘）。
        var sessionDir = Path.GetDirectoryName(finalPath)!;
        EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, sessionDir, createMissingDirectories : true);

        string? pendingPath = null;
        var     createdFile = false;
        var     committed   = false;
        var     uncertain   = false;

        try
        {
            if (File.Exists(finalPath))
            {
                EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, finalPath, createMissingDirectories : false);
                await VerifyDiskFileMatchesAsync(
                    finalPath, request.MimeType, bytesSnapshot.Length, incomingSha, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                pendingPath = Path.Combine(sessionDir, $"{Guid.NewGuid():N}{PendingSuffix}");
                EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, pendingPath, createMissingDirectories : false);

                await using (var stream = new FileStream(
                    pendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await stream.WriteAsync(bytesSnapshot, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    stream.Flush(flushToDisk : true);
                }

                cancellationToken.ThrowIfCancellationRequested();
                EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, finalPath, createMissingDirectories : false);
                File.Move(pendingPath, finalPath, overwrite : false);
                pendingPath = null;
                createdFile = true;
            }

            // 3. 在已核验的 v3 BEGIN IMMEDIATE 写事务内登记 input/attachment、turn 与真实 protocol_message。
            using var tx = _database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken);

            if (SessionContentBatchCommitter.IsSessionTombstoned(connection, tx, request.SessionId))
                throw new SessionStoreDatabaseException(
                    $"Session '{request.SessionId}' became tombstoned before attachment commit.");

            var receipt = SessionContentBatchCommitter.CommitBatchInTransaction(
                connection,
                tx,
                request.SessionId,
                request.CommitId,
                eventCount : 1,
                canonicalPayload,
                request.WrittenUtcMs,
                (c, t, pos) =>
                {
                    // 校验新回合序与新协议序号连续，防止跳号或错位。
                    var expectedTurnOrder     = ReadNextTurnOrder(c, t, request.SessionId);
                    var expectedProtocolIndex = ReadNextProtocolIndex(c, t, request.SessionId);
                    if (request.TurnOrder != expectedTurnOrder)
                        throw new SessionStoreDatabaseException(
                            $"Non-contiguous turn_order for session '{request.SessionId}': expected {expectedTurnOrder}, got {request.TurnOrder}.");
                    if (request.ProtocolIndex != expectedProtocolIndex)
                        throw new SessionStoreDatabaseException(
                            $"Non-contiguous protocol_index for session '{request.SessionId}': expected {expectedProtocolIndex}, got {request.ProtocolIndex}.");

                    if (ExistsImageInput(c, t, request.SessionId, request.InputId))
                        throw new SessionStoreDatabaseException(
                            $"Image input '{request.InputId}' already exists in session '{request.SessionId}'.");

                    using (var inputCmd = c.CreateCommand())
                    {
                        inputCmd.Transaction = t;
                        inputCmd.CommandText = """
                            INSERT INTO session_image_input (session_id, input_id, model_epoch, created_commit_pos, created_utc)
                            VALUES ($sid, $iid, $epoch, $pos, $utc);
                            """;
                        inputCmd.Parameters.AddWithValue("$sid", request.SessionId);
                        inputCmd.Parameters.AddWithValue("$iid", request.InputId);
                        inputCmd.Parameters.AddWithValue("$epoch", request.ModelEpoch);
                        inputCmd.Parameters.AddWithValue("$pos", pos);
                        inputCmd.Parameters.AddWithValue("$utc", request.WrittenUtcMs);
                        inputCmd.ExecuteNonQuery();
                    }

                    using (var attCmd = c.CreateCommand())
                    {
                        attCmd.Transaction = t;
                        attCmd.CommandText = """
                            INSERT INTO session_attachment (
                                session_id, input_id, attachment_id, relative_path, mime_type, byte_length, sha256, state, created_utc
                            ) VALUES ($sid, $iid, $aid, $rel, $mime, $len, $sha, 'active', $utc);
                            """;
                        attCmd.Parameters.AddWithValue("$sid", request.SessionId);
                        attCmd.Parameters.AddWithValue("$iid", request.InputId);
                        attCmd.Parameters.AddWithValue("$aid", request.AttachmentId);
                        attCmd.Parameters.AddWithValue("$rel", canonicalRelPath);
                        attCmd.Parameters.AddWithValue("$mime", request.MimeType);
                        attCmd.Parameters.AddWithValue("$len", bytesSnapshot.Length);
                        attCmd.Parameters.AddWithValue("$sha", incomingSha);
                        attCmd.Parameters.AddWithValue("$utc", request.WrittenUtcMs);
                        attCmd.ExecuteNonQuery();
                    }

                    var userBlob = SessionContentBlobStore.PutOrShare(
                        c, t, request.SessionId, SessionContentSourceScope.UserInput,
                        $"turn:{request.TurnId}", request.UserText, request.WrittenUtcMs)!;

                    using (var turnCmd = c.CreateCommand())
                    {
                        turnCmd.Transaction = t;
                        turnCmd.CommandText = """
                            INSERT INTO session_turn (
                                session_id, turn_id, turn_order, user_input_content_id, image_input_id, created_commit_pos, created_utc
                            ) VALUES ($sid, $tid, $ord, $cid, $iid, $pos, $utc);
                            """;
                        turnCmd.Parameters.AddWithValue("$sid", request.SessionId);
                        turnCmd.Parameters.AddWithValue("$tid", request.TurnId);
                        turnCmd.Parameters.AddWithValue("$ord", request.TurnOrder);
                        turnCmd.Parameters.AddWithValue("$cid", userBlob.Value.ContentId);
                        turnCmd.Parameters.AddWithValue("$iid", request.InputId);
                        turnCmd.Parameters.AddWithValue("$pos", pos);
                        turnCmd.Parameters.AddWithValue("$utc", request.WrittenUtcMs);
                        turnCmd.ExecuteNonQuery();
                    }

                    SessionContentBatchCommitter.ReserveEventSlot(
                        c, t, request.SessionId, pos, 0, request.EventId, "protocol_message");

                    using (var msgCmd = c.CreateCommand())
                    {
                        msgCmd.Transaction = t;
                        msgCmd.CommandText = """
                            INSERT INTO protocol_message (
                                session_id, message_id, protocol_index, run_id, role, image_input_id,
                                created_commit_pos, created_event_index, event_id
                            ) VALUES ($sid, $mid, $pidx, NULL, 'User', $iid, $pos, 0, $eid);
                            """;
                        msgCmd.Parameters.AddWithValue("$sid", request.SessionId);
                        msgCmd.Parameters.AddWithValue("$mid", request.MessageId);
                        msgCmd.Parameters.AddWithValue("$pidx", request.ProtocolIndex);
                        msgCmd.Parameters.AddWithValue("$iid", request.InputId);
                        msgCmd.Parameters.AddWithValue("$pos", pos);
                        msgCmd.Parameters.AddWithValue("$eid", request.EventId);
                        msgCmd.ExecuteNonQuery();
                    }

                    using (var partCmd = c.CreateCommand())
                    {
                        partCmd.Transaction = t;
                        partCmd.CommandText = """
                            INSERT INTO protocol_message_part (
                                session_id, message_id, part_index, part_kind, content_id
                            ) VALUES ($sid, $mid, 0, 'text', $cid);
                            """;
                        partCmd.Parameters.AddWithValue("$sid", request.SessionId);
                        partCmd.Parameters.AddWithValue("$mid", request.MessageId);
                        partCmd.Parameters.AddWithValue("$cid", userBlob.Value.ContentId);
                        partCmd.ExecuteNonQuery();
                    }
                });

            beforeCommitFaultHook?.Invoke(connection, tx);

            // 提交点后若出现异常（响应丢失、提交不确定或读回失败），保留原件并毒化停写。
            try
            {
                tx.Commit();
                committed = true;
                afterCommitUncertainHook?.Invoke();
                var saved = ReadAttachmentRow(connection, tx : null, request.SessionId, request.AttachmentId)
                         ?? throw new SessionStoreDatabaseException(
                             $"Committed attachment '{request.AttachmentId}' could not be read back.");
                return (saved, receipt);
            }
            catch
            {
                uncertain = true;
                MarkPoisoned();
                throw;
            }
        }
        catch
        {
            if (pendingPath is not null && File.Exists(pendingPath))
            {
                EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, pendingPath, createMissingDirectories : false);
                File.Delete(pendingPath);
            }

            // 仅在确定未提交、本次新建了原件且 DB 确无任何引用时清理新建文件；不确定态保留原件。
            if (!committed && !uncertain && createdFile && File.Exists(finalPath))
            {
                var hasDbRef = ReadAttachmentRow(connection, tx : null, request.SessionId, request.AttachmentId) is not null;
                if (!hasDbRef)
                {
                    EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, finalPath, createMissingDirectories : false);
                    File.Delete(finalPath);
                }
            }

            throw;
        }
    }

    /// <summary>
    ///     <para>
    ///         读取并严格验证外部图片原件：同一快照核对墓碑与 DB 活跃登记、核对规范路径匹配、逐级路径与非重解析点、
    ///         长度上限检查后有界异步读取并核验魔数与 SHA-256。
    ///     </para>
    ///     <para>
    ///         Reads and strictly verifies an external image original: checks tombstone and active DB row in one
    ///         snapshot, enforces canonical relative path, validates path hierarchy and non-reparse, then performs a
    ///         bounded async read verifying length, magic bytes, and SHA-256.
    ///     </para>
    /// </summary>
    internal async Task<byte[]> ReadVerifiedAsync(
        string sessionId, string attachmentId, CancellationToken cancellationToken)
    {
        RequireValidHex32(sessionId, nameof(sessionId));
        RequireValidHex32(attachmentId, nameof(attachmentId));

        var canonicalRelPath = GetCanonicalRelativePath(sessionId, attachmentId);

        SessionContentAttachmentRecord row;
        await using (var connection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            using var readTx = connection.BeginTransaction(deferred : true);
            if (SessionContentBatchCommitter.IsSessionTombstoned(connection, readTx, sessionId))
                throw new SessionStoreDatabaseException(
                    $"Session '{sessionId}' is tombstoned; attachment access is prohibited.");

            var found = ReadAttachmentRow(connection, readTx, sessionId, attachmentId);
            if (found is null || found.State != "active")
                throw new SessionStoreDatabaseException(
                    $"Attachment '{attachmentId}' is not active in session '{sessionId}'.");

            if (!string.Equals(found.RelativePath, canonicalRelPath, StringComparison.Ordinal))
                throw new SessionStoreDatabaseException(
                    $"Attachment '{attachmentId}' in session '{sessionId}' has non-canonical relative_path '{found.RelativePath}' (expected '{canonicalRelPath}').");

            row = found;
        }

        var fullPath = ResolveContainedRelativePath(_database.StoreDirectory, canonicalRelPath);
        EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, fullPath, createMissingDirectories : false);
        return await ReadBoundedVerifiedFileAsync(
            fullPath, row.MimeType, row.ByteLength, row.Sha256, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>核验外部图片字节的长度上限、MIME 魔数与可选 SHA-256 摘要，不匹配时抛出异常。</para>
    ///     <para>Validates external image bytes against length bounds, MIME magic bytes, and optional SHA-256 digest.</para>
    /// </summary>
    internal static void ValidateImageBytes(
        string mimeType, ReadOnlySpan<byte> bytes, int? expectedLength = null, string? expectedSha256 = null)
    {
        if (bytes.Length is <= 0 or > UserImageInput.MaxImageBytes ||
            (expectedLength is not null && bytes.Length != expectedLength.Value))
            throw new SessionStoreDatabaseException(
                $"Attachment byte length invalid or mismatch: expected {expectedLength?.ToString(CultureInfo.InvariantCulture) ?? $"1..{UserImageInput.MaxImageBytes}"}, got {bytes.Length}.");

        ReadOnlySpan<byte> png  = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        ReadOnlySpan<byte> jpeg = [0xff, 0xd8, 0xff];
        var matchesMime = mimeType switch
        {
            "image/png"  => bytes.StartsWith(png),
            "image/jpeg" => bytes.StartsWith(jpeg),
            _            => false
        };
        if (!matchesMime)
            throw new SessionStoreDatabaseException(
                $"Attachment bytes do not match declared MIME type '{mimeType}'.");

        if (expectedSha256 is not null)
        {
            var actualSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actualSha, expectedSha256, StringComparison.Ordinal))
                throw new SessionStoreDatabaseException(
                    $"Attachment SHA-256 mismatch: expected '{expectedSha256}', got '{actualSha}'.");
        }
    }

    private async Task<(SessionContentAttachmentRecord Attachment, SessionContentCommitReceipt Receipt)?>
        TryVerifyIdempotentReplayBeforeDiskPublishAsync(
            SqliteConnection                  connection,
            SessionImageMessagePublishRequest request,
            byte[]                            bytesSnapshot,
            string                            incomingSha,
            string                            canonicalRelPath,
            string                            finalPath,
            string                            expectedPayloadSha,
            CancellationToken                 cancellationToken)
    {
        SessionContentAttachmentRecord attachment;
        SessionContentCommitReceipt    receipt;

        // 按契约在 BEGIN IMMEDIATE 事务内复用批次公共重放校验并精确核对全部已提交事实（含 protocol_message_part）；
        // 磁盘原件核验在事务外、租约内执行。
        using (var replayTx = _database.BeginVerifiedV3WriteTransaction(connection, cancellationToken : cancellationToken))
        {
            var existingReceipt = SessionContentBatchCommitter.TryVerifyExistingBatchReplayInTransaction(
                connection, replayTx, request.SessionId, request.CommitId,
                expectedEventCount : 1, expectedPayloadSha);
            if (existingReceipt is null) return null;

            var pos = existingReceipt.CommitPosition;

            var inputEpoch = ReadImageInputEpoch(connection, replayTx, request.SessionId, request.InputId, pos);
            if (inputEpoch is null || inputEpoch.Value != request.ModelEpoch)
                throw new SessionStoreDatabaseException(
                    $"Idempotent replay failed: session_image_input '{request.InputId}' is missing or has mismatched epoch.");

            var foundAttachment = ReadAttachmentRow(connection, replayTx, request.SessionId, request.AttachmentId);
            if (foundAttachment is null ||
                foundAttachment.State != "active" ||
                !string.Equals(foundAttachment.InputId, request.InputId, StringComparison.Ordinal) ||
                !string.Equals(foundAttachment.RelativePath, canonicalRelPath, StringComparison.Ordinal) ||
                !string.Equals(foundAttachment.MimeType, request.MimeType, StringComparison.Ordinal) ||
                foundAttachment.ByteLength != bytesSnapshot.Length ||
                !string.Equals(foundAttachment.Sha256, incomingSha, StringComparison.Ordinal))
                throw new SessionStoreDatabaseException(
                    $"Idempotent replay failed: committed session_attachment '{request.AttachmentId}' is missing or inconsistent.");

            var expectedBlobId = SessionContentBlobStore.ComputeDeterministicContentId(
                request.SessionId, SessionContentSourceScope.UserInput, $"turn:{request.TurnId}",
                SessionContentBatchCommitter.ComputeSha256Hex(request.UserText));

            if (!MatchesCommittedTurn(connection, replayTx, request.SessionId, request.TurnId, request.TurnOrder,
                                      expectedBlobId, request.InputId, pos))
                throw new SessionStoreDatabaseException(
                    $"Idempotent replay failed: committed session_turn '{request.TurnId}' is missing or inconsistent.");

            if (!MatchesCommittedUserProtocolMessage(connection, replayTx, request.SessionId, request.MessageId,
                                                     request.ProtocolIndex, request.InputId, pos, request.EventId))
                throw new SessionStoreDatabaseException(
                    $"Idempotent replay failed: committed protocol_message '{request.MessageId}' is missing or inconsistent.");

            if (!MatchesExactSingleUserTextMessagePart(connection, replayTx, request.SessionId, request.MessageId, expectedBlobId))
                throw new SessionStoreDatabaseException(
                    $"Idempotent replay failed: committed protocol_message_part for '{request.MessageId}' is missing, mismatched, or has extra parts.");

            var blobRecord = SessionContentBlobStore.Read(
                connection, replayTx, request.SessionId, new SessionContentBlobRef(request.SessionId, expectedBlobId));
            if (blobRecord is null || !string.Equals(blobRecord.BodyText, request.UserText, StringComparison.Ordinal))
                throw new SessionStoreDatabaseException(
                    $"Idempotent replay failed: committed user content blob for turn '{request.TurnId}' does not match.");

            attachment = foundAttachment;
            receipt    = existingReceipt;
        }

        // 磁盘原件核验在事务外、租约内执行；缺失或损坏时绝不补写。
        EnsureHierarchyContainedAndNotReparse(_database.StoreDirectory, finalPath, createMissingDirectories : false);
        await VerifyDiskFileMatchesAsync(
            finalPath, request.MimeType, bytesSnapshot.Length, incomingSha, cancellationToken).ConfigureAwait(false);

        return (attachment, receipt);
    }

    private static string BuildCanonicalPublishPayload(
        SessionImageMessagePublishRequest request, string incomingSha, int byteLength)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendLengthPrefixed(hash, CanonicalPayloadDomain);
        AppendLengthPrefixed(hash, request.SessionId);
        AppendLengthPrefixed(hash, request.InputId);
        AppendLengthPrefixed(hash, request.AttachmentId);
        AppendLengthPrefixed(hash, request.MimeType);
        AppendLengthPrefixed(hash, incomingSha);
        AppendLengthPrefixed(hash, byteLength.ToString(CultureInfo.InvariantCulture));
        AppendLengthPrefixed(hash, request.ModelEpoch.ToString(CultureInfo.InvariantCulture));
        AppendLengthPrefixed(hash, request.TurnId);
        AppendLengthPrefixed(hash, request.TurnOrder.ToString(CultureInfo.InvariantCulture));
        AppendLengthPrefixed(hash, request.UserText);
        AppendLengthPrefixed(hash, request.MessageId);
        AppendLengthPrefixed(hash, request.ProtocolIndex.ToString(CultureInfo.InvariantCulture));
        AppendLengthPrefixed(hash, request.EventId);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void AppendLengthPrefixed(IncrementalHash hash, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, bytes.Length);
        hash.AppendData(prefix);
        hash.AppendData(bytes);
    }

    private void EnsureNotPoisoned()
    {
        if (IsWritePoisoned)
            throw new SessionStoreDatabaseException(
                "Attachment writer is poisoned after an uncertain commit outcome; reopen and verify committed state before writing again.");
    }

    private void MarkPoisoned()
    {
        lock (_poisonLock) _isWritePoisoned = true;
    }

    internal static async Task<byte[]> ReadBoundedVerifiedFileAsync(
        string fullPath, string mimeType, int expectedLength, string expectedSha256, CancellationToken cancellationToken)
    {
        if (expectedLength is <= 0 or > UserImageInput.MaxImageBytes)
            throw new SessionStoreDatabaseException(
                $"Attachment registered byte_length {expectedLength} is outside allowed bounds (1..{UserImageInput.MaxImageBytes}).");

        if (!File.Exists(fullPath))
            throw new SessionStoreDatabaseException($"Attachment original '{fullPath}' is missing on disk.");

        await using var stream = new FileStream(
            fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous);

        if (stream.Length != expectedLength)
            throw new SessionStoreDatabaseException(
                $"Attachment original '{fullPath}' length mismatch: expected {expectedLength}, got {stream.Length}.");

        var buffer = new byte[expectedLength];
        await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);

        // 确认文件在读取期间未意外增长。
        var trailing = new byte[1];
        if (await stream.ReadAsync(trailing, cancellationToken).ConfigureAwait(false) != 0)
            throw new SessionStoreDatabaseException(
                $"Attachment original '{fullPath}' grew beyond expected length {expectedLength} during read.");

        ValidateImageBytes(mimeType, buffer, expectedLength, expectedSha256);
        return buffer;
    }

    private static async Task VerifyDiskFileMatchesAsync(
        string fullPath, string mimeType, int expectedLength, string expectedSha256, CancellationToken cancellationToken) =>
        _ = await ReadBoundedVerifiedFileAsync(fullPath, mimeType, expectedLength, expectedSha256, cancellationToken)
            .ConfigureAwait(false);

}
