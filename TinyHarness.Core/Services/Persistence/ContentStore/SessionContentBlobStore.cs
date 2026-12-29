using Microsoft.Data.Sqlite;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Exceptions;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>正文业务来源域：与冻结 schema v3 的 <c>content_blob.source_scope</c> 一一对应。</para>
///     <para>Content business source scope matching <c>content_blob.source_scope</c> in frozen schema v3.</para>
/// </summary>
internal enum SessionContentSourceScope
{
    UserInput,
    AssistantText,
    AssistantReasoning,
    ProtocolOpaque,
    ToolArguments,
    ToolProtocolResult,
    ToolUiResult,
    ToolStdout,
    ToolStderr,
    ToolPatchDiff,
    AuditSummary,
    CompactionSummary,
    ProjectInstructions
}

/// <summary>
///     <para>正文主键引用；缺失值用可空 <c>null</c> 表示，空字符串则拥有独立有效引用（<c>byte_length = 0</c>）。</para>
///     <para>Primary-key content blob reference; null denotes absence while empty string has a valid zero-byte reference.</para>
/// </summary>
internal readonly record struct SessionContentBlobRef(string SessionId, string ContentId);

/// <summary>
///     <para>从真实 SQLite <c>content_blob</c> 读出的不可变正文记录。</para>
///     <para>Immutable content blob record read from real SQLite <c>content_blob</c>.</para>
/// </summary>
internal sealed record SessionContentBlobRecord(
    SessionContentBlobRef     Ref,
    SessionContentSourceScope Scope,
    string                    SourceOwnerId,
    string                    BodyText,
    int                       ByteLength,
    string                    Sha256,
    long                      CreatedUtcMs);

/// <summary>
///     <para>
///         基于真实 SQLite <c>content_blob</c> 的同源正文共享与隔离存储：
///         使用带长度前缀的严格 UTF-8 编码组合 <c>(session_id, source_scope, source_owner_id, body_sha256)</c>
///         生成确定性 <c>content_id</c>，通过主键 <c>(session_id, content_id)</c> 点查复用，不增加额外索引，
///         也不按 session 全表扫描去重；读写均重算并核验确定性身份，阻止篡改 <c>source_scope</c> 或
///         <c>source_owner_id</c> 造成越权泄露。
///     </para>
///     <para>
///         Same-source content sharing and isolation backed by real SQLite <c>content_blob</c>: derives a deterministic
///         <c>content_id</c> via length-prefixed strict UTF-8 over <c>(session_id, source_scope, source_owner_id, body_sha256)</c>,
///         deduplicates via primary-key point lookup without extra indexes or session scans, and recomputes/verifies
///         deterministic identity on both reads and writes to prevent scope/owner tampering.
///     </para>
/// </summary>
internal static class SessionContentBlobStore
{
    private const string DeterministicKeyDomain = "th.content-blob.v1";

    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier : false, throwOnInvalidBytes : true);

    /// <summary>
    ///     <para>将业务来源域映射为冻结 DDL 的规范文本值。</para>
    ///     <para>Maps a business source scope to its canonical frozen-DDL string value.</para>
    /// </summary>
    internal static string ToScopeName(SessionContentSourceScope scope) => scope switch
    {
        SessionContentSourceScope.UserInput           => "user_input",
        SessionContentSourceScope.AssistantText       => "assistant_text",
        SessionContentSourceScope.AssistantReasoning  => "assistant_reasoning",
        SessionContentSourceScope.ProtocolOpaque      => "protocol_opaque",
        SessionContentSourceScope.ToolArguments       => "tool_arguments",
        SessionContentSourceScope.ToolProtocolResult  => "tool_protocol_result",
        SessionContentSourceScope.ToolUiResult        => "tool_ui_result",
        SessionContentSourceScope.ToolStdout          => "tool_stdout",
        SessionContentSourceScope.ToolStderr          => "tool_stderr",
        SessionContentSourceScope.ToolPatchDiff       => "tool_patch_diff",
        SessionContentSourceScope.AuditSummary        => "audit_summary",
        SessionContentSourceScope.CompactionSummary   => "compaction_summary",
        SessionContentSourceScope.ProjectInstructions => "project_instructions",
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown content source scope.")
    };

    /// <summary>
    ///     <para>将冻结 DDL 中的来源域文本还原为强类型枚举。</para>
    ///     <para>Parses a frozen-DDL scope string back into the strongly typed enum.</para>
    /// </summary>
    internal static SessionContentSourceScope ParseScopeName(string scopeName) => scopeName switch
    {
        "user_input"           => SessionContentSourceScope.UserInput,
        "assistant_text"       => SessionContentSourceScope.AssistantText,
        "assistant_reasoning"  => SessionContentSourceScope.AssistantReasoning,
        "protocol_opaque"      => SessionContentSourceScope.ProtocolOpaque,
        "tool_arguments"       => SessionContentSourceScope.ToolArguments,
        "tool_protocol_result" => SessionContentSourceScope.ToolProtocolResult,
        "tool_ui_result"       => SessionContentSourceScope.ToolUiResult,
        "tool_stdout"          => SessionContentSourceScope.ToolStdout,
        "tool_stderr"          => SessionContentSourceScope.ToolStderr,
        "tool_patch_diff"      => SessionContentSourceScope.ToolPatchDiff,
        "audit_summary"        => SessionContentSourceScope.AuditSummary,
        "compaction_summary"   => SessionContentSourceScope.CompactionSummary,
        "project_instructions" => SessionContentSourceScope.ProjectInstructions,
        _ => throw new SessionStoreDatabaseException($"Unknown content_blob source_scope '{scopeName}'.")
    };

    /// <summary>
    ///     <para>
    ///         构造无歧义的长度前缀工具调用归属键，防止 <paramref name="runId" /> 与 <paramref name="invocationId" />
    ///         包含分隔符时发生拼接碰撞。
    ///     </para>
    ///     <para>
    ///         Builds an unambiguous length-prefixed tool-invocation owner key so delimiters inside
    ///         <paramref name="runId" /> or <paramref name="invocationId" /> can never collide.
    ///     </para>
    /// </summary>
    internal static string FormatToolInvocationOwner(string runId, string invocationId)
    {
        if (string.IsNullOrWhiteSpace(runId))
            throw new SessionStoreDatabaseException("runId cannot be empty when building a tool owner key.");
        if (string.IsNullOrWhiteSpace(invocationId))
            throw new SessionStoreDatabaseException("invocationId cannot be empty when building a tool owner key.");

        var runBytes = StrictUtf8.GetByteCount(runId);
        var invBytes = StrictUtf8.GetByteCount(invocationId);
        return $"tool:{runBytes}:{runId}:{invBytes}:{invocationId}";
    }

    /// <summary>
    ///     <para>
    ///         使用无歧义带字节长度前缀的严格 UTF-8 编码组合 <c>(sessionId, scope, sourceOwnerId, bodySha256)</c>，
    ///         生成长度 67 字符的确定性 <c>content_id</c>（满足冻结 DDL 的 <c>1..128</c> 约束）。
    ///     </para>
    ///     <para>
    ///         Computes a 67-character deterministic <c>content_id</c> via length-prefixed strict UTF-8 encoding of
    ///         <c>(sessionId, scope, sourceOwnerId, bodySha256)</c>, fitting the frozen DDL <c>1..128</c> length check.
    ///     </para>
    /// </summary>
    internal static string ComputeDeterministicContentId(
        string sessionId, SessionContentSourceScope scope, string sourceOwnerId, string bodySha256Hex)
    {
        SessionContentBatchCommitter.ValidateSessionId(sessionId);
        ValidateSourceOwnerId(sourceOwnerId);

        var scopeName = ToScopeName(scope);
        var totalBytes = 5 * 4 +
                         StrictUtf8.GetByteCount(DeterministicKeyDomain) + StrictUtf8.GetByteCount(sessionId) +
                         StrictUtf8.GetByteCount(scopeName) + StrictUtf8.GetByteCount(sourceOwnerId) +
                         StrictUtf8.GetByteCount(bodySha256Hex);

        byte[]? rented = null;
        Span<byte> frame = totalBytes <= 1024
            ? stackalloc byte[1024]
            : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes));
        try
        {
            var offset = 0;
            offset += WriteLengthPrefixedUtf8(frame[offset..], DeterministicKeyDomain);
            offset += WriteLengthPrefixedUtf8(frame[offset..], sessionId);
            offset += WriteLengthPrefixedUtf8(frame[offset..], scopeName);
            offset += WriteLengthPrefixedUtf8(frame[offset..], sourceOwnerId);
            offset += WriteLengthPrefixedUtf8(frame[offset..], bodySha256Hex);
            return "cb-" + Convert.ToHexStringLower(SHA256.HashData(frame[..offset]));
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    ///     <para>
    ///         在事务内写入或复用同源正文：<paramref name="text" /> 为 <c>null</c> 时返回 <c>null</c>；
    ///         非空时通过确定性主键点查 <c>(session_id, content_id)</c>，命中后严格校验原文、字节长、摘要与归属，
    ///         冲突立即拒绝。
    ///     </para>
    ///     <para>
    ///         Stores or reuses a same-source content blob in a transaction: returns <c>null</c> for null text;
    ///         otherwise performs a deterministic PK point lookup on <c>(session_id, content_id)</c>, verifying body,
    ///         length, digest, and ownership on hit and rejecting any conflict.
    ///     </para>
    /// </summary>
    internal static SessionContentBlobRef? PutOrShare(
        SqliteConnection          connection,
        SqliteTransaction         tx,
        string                    sessionId,
        SessionContentSourceScope scope,
        string                    sourceOwnerId,
        string?                   text,
        long                      createdUtcMs,
        bool                      tombstoneVerifiedInTransaction = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tx);
        if (text is null) return null;

        SessionContentBatchCommitter.ValidateSessionId(sessionId);
        ValidateSourceOwnerId(sourceOwnerId);

        if (!tombstoneVerifiedInTransaction && SessionContentBatchCommitter.IsSessionTombstoned(connection, tx, sessionId))
            throw new SessionStoreDatabaseException(
                $"Cannot store content blob into tombstoned session '{sessionId}'.");

        byte[]? encoded = null;
        int utf8ByteLength;
        string bodySha256;
        try
        {
            utf8ByteLength = StrictUtf8.GetByteCount(text);
            if (utf8ByteLength <= 1024)
            {
                Span<byte> stackBuf = stackalloc byte[1024];
                StrictUtf8.GetBytes(text.AsSpan(), stackBuf[..utf8ByteLength]);
                bodySha256 = Convert.ToHexStringLower(SHA256.HashData(stackBuf[..utf8ByteLength]));
            }
            else
            {
                encoded = StrictUtf8.GetBytes(text);
                bodySha256 = Convert.ToHexStringLower(SHA256.HashData(encoded));
            }
        }
        catch (EncoderFallbackException ex)
        {
            throw new SessionStoreDatabaseException(
                $"Content text for session '{sessionId}' ({scope}/{sourceOwnerId}) contains invalid UTF-16 surrogates.", ex);
        }

        var scopeName = ToScopeName(scope);
        var contentId = ComputeDeterministicContentId(sessionId, scope, sourceOwnerId, bodySha256);

        // 热路径直接 INSERT OR IGNORE：新建正文只需 1 次 SQL 往返；命中已有主键（变更行数为 0）时再点查并严格核验同源原文一致性。
        var insert = SessionContentCommandCache.Rent(connection, tx, """
            INSERT OR IGNORE INTO content_blob (
                session_id, content_id, source_scope, source_owner_id, body_text, byte_length, sha256, created_utc
            ) VALUES ($sid, $cid, $scope, $owner, CAST($body AS TEXT), $len, $sha, $utc);
            """, "$sid", "$cid", "$scope", "$owner", "$body", "$len", "$sha", "$utc");
        insert[0] = sessionId;
        insert[1] = contentId;
        insert[2] = scopeName;
        insert[3] = sourceOwnerId;
        insert[4] = encoded is not null ? encoded : text.Contains('\0') ? StrictUtf8.GetBytes(text) : text;
        insert[5] = utf8ByteLength;
        insert[6] = bodySha256;
        insert[7] = createdUtcMs;
        if (insert.ExecuteNonQuery() == 1)
            return new SessionContentBlobRef(sessionId, contentId);

        // 主键已存在：点查并严格校验原文、字节长、摘要与归属，任何冲突立即拒绝。
        var lookup = SessionContentCommandCache.Rent(connection, tx, """
            SELECT source_scope, source_owner_id, CAST(body_text AS BLOB), byte_length, sha256
            FROM content_blob
            WHERE session_id = $sid AND content_id = $cid;
            """, "$sid", "$cid");
        lookup[0] = sessionId;
        lookup[1] = contentId;
        using (var reader = lookup.ExecuteReader())
        {
            if (!reader.Read())
                throw new SessionStoreDatabaseException(
                    $"Content blob insert was ignored for ({sessionId}, {contentId}) but no existing row was found.");

            var existingScope = reader.GetString(0);
            var existingOwner = reader.GetString(1);
            var existingBody  = StrictUtf8.GetString(reader.GetFieldValue<byte[]>(2));
            var existingLen   = reader.GetInt32(3);
            var existingSha   = reader.GetString(4);

            if (!string.Equals(existingScope, scopeName, StringComparison.Ordinal) ||
                !string.Equals(existingOwner, sourceOwnerId, StringComparison.Ordinal) ||
                existingLen != utf8ByteLength ||
                !string.Equals(existingSha, bodySha256, StringComparison.Ordinal) ||
                !string.Equals(existingBody, text, StringComparison.Ordinal))
                throw new SessionStoreDatabaseException(
                    $"Content blob identity conflict for ({sessionId}, {contentId}): existing row does not match incoming scope, owner, or verbatim bytes.");
        }

        return new SessionContentBlobRef(sessionId, contentId);
    }

    /// <summary>
    ///     <para>
    ///         工具调用双结果的显式共享入口：使用长度前缀无歧义归属键，仅在同一 <c>(sessionId, runId, invocationId)</c>
    ///         内且模型结果与 UI 结果字节完全一致时复用 <c>tool_protocol_result</c> 的引用；UI 结果为 <c>null</c>
    ///         或字节不同时独立存储。
    ///     </para>
    ///     <para>
    ///         Explicit sharing entry for tool protocol/UI results using an unambiguous length-prefixed owner key:
    ///         reuses the <c>tool_protocol_result</c> reference only within the same invocation when both strings are
    ///         non-null and byte-identical; otherwise keeps them separate.
    ///     </para>
    /// </summary>
    internal static (SessionContentBlobRef? ProtocolResultRef, SessionContentBlobRef? UiResultRef) PutToolResults(
        SqliteConnection  connection,
        SqliteTransaction tx,
        string            sessionId,
        string            runId,
        string            invocationId,
        string?           protocolResultText,
        string?           uiResultText,
        long              createdUtcMs,
        bool              tombstoneVerifiedInTransaction = false)
    {
        var owner       = FormatToolInvocationOwner(runId, invocationId);
        var protocolRef = PutOrShare(connection, tx, sessionId, SessionContentSourceScope.ToolProtocolResult,
                                     owner, protocolResultText, createdUtcMs, tombstoneVerifiedInTransaction);
        if (uiResultText is null)
            return (protocolRef, null);

        if (protocolRef is not null &&
            string.Equals(protocolResultText, uiResultText, StringComparison.Ordinal))
            return (protocolRef, protocolRef);

        var uiRef = PutOrShare(connection, tx, sessionId, SessionContentSourceScope.ToolUiResult,
                               owner, uiResultText, createdUtcMs, tombstoneVerifiedInTransaction);
        return (protocolRef, uiRef);
    }

    /// <summary>
    ///     <para>
    ///         在同一读快照内通过主键点查读取正文，校验会话归属、墓碑状态、UTF-8 字节长、SHA-256，
    ///         并按实际 <c>(session_id, source_scope, source_owner_id, sha256)</c> 重算确定性 <c>content_id</c>
    ///         以阻止篡改 <c>source_scope</c> 或 <c>source_owner_id</c> 绕过出口隔离；纯文本读取不依赖图片健康。
    ///     </para>
    ///     <para>
    ///         Reads a content blob by PK within a single snapshot, validating session ownership, tombstone state,
    ///         UTF-8 byte length, SHA-256, and recomputed deterministic <c>content_id</c> against
    ///         <c>(session_id, source_scope, source_owner_id, sha256)</c> to reject scope/owner tampering; plain-text
    ///         reads never depend on external image health.
    ///     </para>
    /// </summary>
    internal static SessionContentBlobRecord? Read(
        SqliteConnection       connection,
        SqliteTransaction?     tx,
        string                 expectedSessionId,
        SessionContentBlobRef? blobRef)
    {
        ArgumentNullException.ThrowIfNull(connection);
        SessionContentBatchCommitter.ValidateSessionId(expectedSessionId);
        if (blobRef is null) return null;

        if (!string.Equals(blobRef.Value.SessionId, expectedSessionId, StringComparison.Ordinal))
            throw new SessionStoreDatabaseException(
                $"Content reference '{blobRef.Value.ContentId}' belongs to session '{blobRef.Value.SessionId}', not '{expectedSessionId}'.");

        // 无外部事务时开启只读快照事务，确保墓碑判断与正文读取处于同一 SQLite 快照。
        SqliteTransaction? ownedReadTx = null;
        if (tx is null)
            ownedReadTx = connection.BeginTransaction(deferred : true);

        try
        {
            var effectiveTx = tx ?? ownedReadTx!;
            if (SessionContentBatchCommitter.IsSessionTombstoned(connection, effectiveTx, expectedSessionId))
                throw new SessionStoreDatabaseException(
                    $"Session '{expectedSessionId}' is tombstoned; content reads are prohibited.");

            using var cmd = connection.CreateCommand();
            cmd.Transaction = effectiveTx;
            cmd.CommandText = """
                SELECT source_scope, source_owner_id, CAST(body_text AS BLOB), byte_length, sha256, created_utc
                FROM content_blob
                WHERE session_id = $sid AND content_id = $cid;
                """;
            cmd.Parameters.AddWithValue("$sid", expectedSessionId);
            cmd.Parameters.AddWithValue("$cid", blobRef.Value.ContentId);

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                throw new SessionStoreDatabaseException(
                    $"Content blob '{blobRef.Value.ContentId}' does not exist in session '{expectedSessionId}'.");

            var scope   = ParseScopeName(reader.GetString(0));
            var owner   = reader.GetString(1);
            var actualBytes = reader.GetFieldValue<byte[]>(2);
            var byteLen = reader.GetInt32(3);
            var sha256  = reader.GetString(4);
            var created = reader.GetInt64(5);

            var actualSha   = Convert.ToHexStringLower(SHA256.HashData(actualBytes));
            if (actualBytes.Length != byteLen || !string.Equals(actualSha, sha256, StringComparison.Ordinal))
                throw new SessionStoreDatabaseException(
                    $"Content blob '{blobRef.Value.ContentId}' in session '{expectedSessionId}' failed body integrity verification.");

            // 重算确定性 content_id 并核对：若行内 source_scope 或 source_owner_id 被篡改立即拒绝。
            var expectedContentId = ComputeDeterministicContentId(expectedSessionId, scope, owner, actualSha);
            if (!string.Equals(expectedContentId, blobRef.Value.ContentId, StringComparison.Ordinal))
                throw new SessionStoreDatabaseException(
                    $"Content blob '{blobRef.Value.ContentId}' in session '{expectedSessionId}' failed deterministic identity verification (scope or owner mismatch).");

            return new SessionContentBlobRecord(blobRef.Value, scope, owner, StrictUtf8.GetString(actualBytes), byteLen, sha256, created);
        }
        finally
        {
            ownedReadTx?.Dispose();
        }
    }

    /// <summary>
    ///     <para>严格协议恢复出口：拒绝从脱敏审计或纯 UI/结构化输出域恢复模型输入。</para>
    ///     <para>Strict protocol-recovery outlet: rejects deriving model input from redacted audit or UI-only scopes.</para>
    /// </summary>
    internal static string ReadForProtocolRecovery(
        SqliteConnection      connection,
        SqliteTransaction?    tx,
        string                expectedSessionId,
        SessionContentBlobRef blobRef)
    {
        var record = Read(connection, tx, expectedSessionId, blobRef)!;
        if (record.Scope is SessionContentSourceScope.AuditSummary or SessionContentSourceScope.ToolUiResult or
            SessionContentSourceScope.ToolStdout or SessionContentSourceScope.ToolStderr or
            SessionContentSourceScope.ToolPatchDiff)
            throw new SessionStoreDatabaseException(
                $"Protocol recovery cannot read from non-protocol scope '{ToScopeName(record.Scope)}'.");
        return record.BodyText;
    }

    /// <summary>
    ///     <para>UI 展示与诊断出口：严禁泄露受保护推理载荷（<c>protocol_opaque</c>）。</para>
    ///     <para>UI display and diagnostics outlet: strictly refuses to expose protected <c>protocol_opaque</c> payloads.</para>
    /// </summary>
    internal static string ReadForUiDisplay(
        SqliteConnection      connection,
        SqliteTransaction?    tx,
        string                expectedSessionId,
        SessionContentBlobRef blobRef)
    {
        var record = Read(connection, tx, expectedSessionId, blobRef)!;
        if (record.Scope == SessionContentSourceScope.ProtocolOpaque)
            throw new SessionStoreDatabaseException(
                "UI display and diagnostic outlets cannot read 'protocol_opaque' content blobs.");
        return record.BodyText;
    }

    private static void ValidateSourceOwnerId(string sourceOwnerId)
    {
        if (string.IsNullOrWhiteSpace(sourceOwnerId) ||
            sourceOwnerId.Length < 3 ||
            sourceOwnerId.IndexOf(':') <= 0)
            throw new SessionStoreDatabaseException(
                $"sourceOwnerId '{sourceOwnerId}' must carry a non-empty scoped prefix (e.g. 'turn:t1' or 'tool:...').");
    }

    private static int WriteLengthPrefixedUtf8(Span<byte> destination, string value)
    {
        var byteCount = StrictUtf8.GetByteCount(value);
        BinaryPrimitives.WriteInt32BigEndian(destination[..4], byteCount);
        StrictUtf8.GetBytes(value.AsSpan(), destination.Slice(4, byteCount));
        return byteCount + 4;
    }
}
