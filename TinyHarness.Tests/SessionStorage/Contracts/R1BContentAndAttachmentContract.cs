using System.Security.Cryptography;
using System.Text;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>正文业务来源域：同源且同所有者允许按精确字节共享，跨域/跨调用/跨会话严禁仅按字符串相等合并。</para>
///     <para>Content business source scope: identical bytes may share within the same source and owner, never across scopes, invocations, or sessions.</para>
/// </summary>
public enum ContentSourceScope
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
///     <para>正文引用键，区分缺失（null）与空字符串（有效 ContentRef 指向 byte_length=0）。</para>
///     <para>Content reference key distinguishing missing (null) from empty string (valid ContentRef with byte_length=0).</para>
/// </summary>
public readonly record struct ContentBlobRef(string SessionId, string ContentId);

/// <summary>
///     <para>已存储的不可变正文记录。</para>
///     <para>Immutable stored content blob record.</para>
/// </summary>
public sealed record StoredContentBlob(
    ContentBlobRef     Ref,
    ContentSourceScope SourceScope,
    string             SourceOwnerId,
    string             BodyText,
    int                ByteLength,
    string             Sha256);

/// <summary>
///     <para>
///         R1-B 正文共享与隔离契约模型：实现同源同内容共享、异源/异调用/异会话隔离、原文换行与空串/缺失值保真，
///         并禁止从脱敏审计或预览恢复协议输入。
///     </para>
///     <para>
///         R1-B content sharing and isolation contract model: shares identical content within the same source owner,
///         isolates across scopes/invocations/sessions, preserves verbatim newlines and empty-vs-null semantics, and
///         forbids recovering protocol input from redacted audit or previews.
///     </para>
/// </summary>
public sealed class ContentBlobContractStore
{
    private readonly Dictionary<ContentBlobRef, StoredContentBlob> _byRef = new();
    private readonly Dictionary<(string SessionId, ContentSourceScope Scope, string OwnerId, string Sha256), ContentBlobRef> _dedupIndex = new();
    private long _nextId;

    public int TotalBlobCount => _byRef.Count;

    /// <summary>
    ///     <para>
    ///         按业务来源写入或复用正文；<paramref name="text" /> 为 null 时返回 null（表示缺失），
    ///         为空字符串 "" 时存储独立空串块。
    ///     </para>
    ///     <para>
    ///         Stores or reuses a content blob by business source; null returns null (absent), while empty string ""
    ///         stores a distinct zero-byte blob.
    ///     </para>
    /// </summary>
    public ContentBlobRef? PutOrShare(
        string sessionId, ContentSourceScope scope, string sourceOwnerId, string? text)
    {
        if (text is null) return null;
        if (!AttachmentPathGuard.IsValidHex32(sessionId))
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Invalid session identifier '{sessionId}'.");
        if (string.IsNullOrWhiteSpace(sourceOwnerId) || !sourceOwnerId.Contains(':'))
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"sourceOwnerId '{sourceOwnerId}' must carry an explicit scoped prefix (e.g. 'turn:t1' or 'run:r1:inv:inv-1').");

        var bytes  = Encoding.UTF8.GetBytes(text);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var key    = (sessionId, scope, sourceOwnerId, sha256);

        if (_dedupIndex.TryGetValue(key, out var existingRef))
        {
            if (string.Equals(_byRef[existingRef].BodyText, text, StringComparison.Ordinal))
                return existingRef;
        }

        var contentRef = new ContentBlobRef(sessionId, $"blob-{++_nextId:D8}");
        var stored     = new StoredContentBlob(contentRef, scope, sourceOwnerId, text, bytes.Length, sha256);
        _byRef.Add(contentRef, stored);
        _dedupIndex[key] = contentRef;
        return contentRef;
    }

    /// <summary>
    ///     <para>
    ///         同调用内若 UI 结果与模型可见结果字节完全一致，允许共享同源正文；否则独立存储。
    ///         未启动调用的模型说明与空 UI 结果（null）严格分开保存。
    ///     </para>
    ///     <para>
    ///         Allows UI and protocol tool results within the same invocation to share when bytes are identical,
    ///         while keeping distinct or null UI results (such as the 3 not-started calls) strictly separate.
    ///     </para>
    /// </summary>
    public (ContentBlobRef? ProtocolResultRef, ContentBlobRef? UiResultRef) PutToolResults(
        string sessionId, string runId, string invocationId, string? protocolResultText, string? uiResultText)
    {
        var owner       = $"run:{runId}:inv:{invocationId}";
        var protocolRef = PutOrShare(sessionId, ContentSourceScope.ToolProtocolResult, owner, protocolResultText);
        if (uiResultText is null)
            return (protocolRef, null);

        if (protocolRef is not null &&
            string.Equals(protocolResultText, uiResultText, StringComparison.Ordinal))
            return (protocolRef, protocolRef);

        var uiRef = PutOrShare(sessionId, ContentSourceScope.ToolUiResult, owner, uiResultText);
        return (protocolRef, uiRef);
    }

    /// <summary>
    ///     <para>读取原始正文；缺失引用返回 null，跨会话越界引用抛出契约冲突。</para>
    ///     <para>Reads verbatim content; returns null for null ref and rejects cross-session references.</para>
    /// </summary>
    public StoredContentBlob? Read(string expectedSessionId, ContentBlobRef? blobRef)
    {
        if (blobRef is null) return null;
        if (blobRef.Value.SessionId != expectedSessionId)
            throw new ContractViolationException(
                ContractErrorKind.UnknownSessionOrRun,
                $"Content ref '{blobRef.Value.ContentId}' belongs to session '{blobRef.Value.SessionId}', not '{expectedSessionId}'.");

        if (!_byRef.TryGetValue(blobRef.Value, out var stored))
            throw new ContractViolationException(
                ContractErrorKind.UnknownInvocation,
                $"Content ref '{blobRef.Value.ContentId}' does not exist in session '{expectedSessionId}'.");
        return stored;
    }

    /// <summary>
    ///     <para>严格协议恢复读取：明确拒绝从脱敏审计（AuditSummary）等非协议来源恢复模型输入。</para>
    ///     <para>Strict protocol recovery read: explicitly rejects deriving model protocol input from redacted AuditSummary or non-protocol sources.</para>
    /// </summary>
    public string ReadForProtocolRecovery(string expectedSessionId, ContentBlobRef blobRef)
    {
        var stored = Read(expectedSessionId, blobRef)!;
        if (stored.SourceScope is ContentSourceScope.AuditSummary or ContentSourceScope.ToolUiResult or
            ContentSourceScope.ToolStdout or ContentSourceScope.ToolStderr or ContentSourceScope.ToolPatchDiff)
            throw new ContractViolationException(
                ContractErrorKind.IllegalStateTransition,
                $"Protocol recovery cannot read from non-protocol scope '{stored.SourceScope}'.");
        return stored.BodyText;
    }
}

/// <summary>
///     <para>统一的附件身份格式、相对路径安全、目录归属与重解析点校验辅助。</para>
///     <para>Unified guard for attachment identifier format, relative-path safety, root containment, and reparse points.</para>
/// </summary>
public static class AttachmentPathGuard
{
    public static bool IsValidHex32(string? value) =>
        value is { Length: 32 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static void RequireValidHex32(string? value, string paramName)
    {
        if (!IsValidHex32(value))
            throw new StorageContractException(
                StorageErrorCategory.IdentityOrOwnershipConflict,
                $"Identifier '{paramName}' must be 32 lowercase hexadecimal characters (got '{value ?? "(null)"}').");
    }

    /// <summary>
    ///     <para>校验相对路径不含根目录、目录穿越或非法分隔符，并解析到目标根内且排除重解析点。</para>
    ///     <para>Validates that a relative path has no rooting, traversal, or illegal segments, stays inside root, and has no reparse points.</para>
    /// </summary>
    public static string ResolveContainedRelativePath(string rootDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               "Relative attachment path cannot be empty.");
        if (Path.IsPathRooted(relativePath) || Path.IsPathFullyQualified(relativePath))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Relative path '{relativePath}' must not be rooted.");

        var segments = relativePath.Split(['\\', '/'], StringSplitOptions.None);
        if (segments.Any(s => s is "" or "." or ".." || s.Contains(':')))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Relative path '{relativePath}' contains illegal traversal or empty segments.");

        var fullRoot = Path.GetFullPath(rootDirectory);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        EnsureContainedAndNotReparse(fullRoot, fullPath);
        return fullPath;
    }

    /// <summary>
    ///     <para>校验绝对路径位于 rootDirectory 之内，且逐级已存在路径段均不是符号链接或联接点（ReparsePoint）。</para>
    ///     <para>Verifies an absolute path stays inside rootDirectory and no existing segment under root is a symlink/junction (ReparsePoint).</para>
    /// </summary>
    public static void EnsureContainedAndNotReparse(string rootDirectory, string fullPath)
    {
        var normRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normPath = Path.GetFullPath(fullPath);
        var prefix   = normRoot + Path.DirectorySeparatorChar;
        if (!normPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(normPath, normRoot, StringComparison.OrdinalIgnoreCase))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Path '{normPath}' escapes root directory '{normRoot}'.");

        var current = normRoot;
        if (Directory.Exists(current) && IsReparsePoint(current))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Root directory '{current}' is a reparse point.");

        if (string.Equals(normPath, normRoot, StringComparison.OrdinalIgnoreCase)) return;

        var remainder = normPath[prefix.Length..];
        foreach (var seg in remainder.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, seg);
            if ((File.Exists(current) || Directory.Exists(current)) && IsReparsePoint(current))
                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Path segment '{current}' is a symlink or reparse point and is forbidden.");
        }
    }

    public static void ValidateImageFormatAndChecksum(string mimeType, byte[] bytes, int? expectedLength = null, string? expectedSha256 = null)
    {
        if (bytes.Length == 0 || (expectedLength is not null && bytes.Length != expectedLength.Value))
            throw new StorageContractException(StorageErrorCategory.AttachmentMissingOrDamaged,
                                               $"Attachment size mismatch: expected {expectedLength?.ToString() ?? ">0"}, got {bytes.Length}.");

        ReadOnlySpan<byte> png  = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        ReadOnlySpan<byte> jpeg = [0xff, 0xd8, 0xff];
        var valid = mimeType switch
        {
            "image/png"  => bytes.AsSpan().StartsWith(png),
            "image/jpeg" => bytes.AsSpan().StartsWith(jpeg),
            _            => false
        };
        if (!valid)
            throw new StorageContractException(StorageErrorCategory.AttachmentMissingOrDamaged,
                                               $"Attachment bytes do not match declared MIME type '{mimeType}'.");

        if (expectedSha256 is not null)
        {
            var actualSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actualSha, expectedSha256, StringComparison.Ordinal))
                throw new StorageContractException(StorageErrorCategory.AttachmentMissingOrDamaged,
                                                   $"Attachment SHA-256 mismatch: expected '{expectedSha256}', got '{actualSha}'.");
        }
    }

    private static bool IsReparsePoint(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        return info.LinkTarget is not null;
    }
}

/// <summary>
///     <para>外部附件状态枚举。</para>
///     <para>External attachment lifecycle state.</para>
/// </summary>
public enum AttachmentState
{
    Active,
    Missing,
    Deleted
}

/// <summary>
///     <para>外部图片原件的持久化元数据记录。</para>
///     <para>Persisted metadata record for an external image attachment original.</para>
/// </summary>
public sealed record RegisteredAttachment(
    string          SessionId,
    string          InputId,
    string          AttachmentId,
    string          RelativePath,
    string          MimeType,
    int             ByteLength,
    string          Sha256,
    AttachmentState State);

/// <summary>
///     <para>
///         R1-B 外部附件归属与生命周期契约实现（隔离目录 <c>content-v2/images/&lt;sessionId&gt;/&lt;attachmentId&gt;.original</c>）：
///         验证 32 位小写十六进制身份、路径归属与重解析点、魔数/长度/SHA-256、同 ID 幂等与冲突拒绝、
///         已有物理文件先校验再复用、事务失败仅回滚新建原件、孤立文件识别与墓碑安全删除。
///     </para>
///     <para>
///         R1-B external attachment ownership and lifecycle contract under isolated root
///         <c>content-v2/images/&lt;sessionId&gt;/&lt;attachmentId&gt;.original</c>: enforces 32-hex IDs, path
///         containment and non-reparse checks, magic/length/SHA-256 validation, idempotent replay vs conflict refusal,
///         verification of pre-existing files, rollback of newly created files only, orphan scanning, and safe deletion.
///     </para>
/// </summary>
public sealed class SessionAttachmentContractStore
{
    private readonly string _storeRoot;
    private readonly Dictionary<(string SessionId, string AttachmentId), RegisteredAttachment> _records = new();
    private readonly HashSet<string> _tombstonedSessions = new(StringComparer.Ordinal);

    public SessionAttachmentContractStore(string storeRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeRoot);
        _storeRoot = Path.GetFullPath(storeRoot);
    }

    public string ContentV2ImagesRoot => Path.Combine(_storeRoot, "content-v2", "images");

    public string GetCanonicalRelativePath(string sessionId, string attachmentId)
    {
        AttachmentPathGuard.RequireValidHex32(sessionId, nameof(sessionId));
        AttachmentPathGuard.RequireValidHex32(attachmentId, nameof(attachmentId));
        return Path.Combine("content-v2", "images", sessionId, $"{attachmentId}.original");
    }

    public string GetAttachmentFullPath(string sessionId, string attachmentId)
    {
        var rel = GetCanonicalRelativePath(sessionId, attachmentId);
        return AttachmentPathGuard.ResolveContainedRelativePath(_storeRoot, rel);
    }

    /// <summary>
    ///     <para>
    ///         保存或幂等复用附件原件：同身份同内容幂等返回，同身份不同内容/归属/MIME 拒绝冲突；
    ///         若磁盘已存在同名文件须先验证字节完全一致才允许复用；模拟 DB 提交失败仅回滚本次新建文件。
    ///     </para>
    ///     <para>
    ///         Saves or idempotently reuses an attachment original: same identity + content replays idempotently,
    ///         conflicts reject without overwriting; pre-existing files on disk must verify verbatim before reuse;
    ///         DB commit failure rolls back only files created by this call.
    ///     </para>
    /// </summary>
    public RegisteredAttachment SaveAttachment(
        string sessionId, string inputId, string attachmentId, string mimeType, byte[] bytes,
        bool simulateDbCommitFailure = false)
    {
        AttachmentPathGuard.RequireValidHex32(sessionId, nameof(sessionId));
        AttachmentPathGuard.RequireValidHex32(inputId, nameof(inputId));
        AttachmentPathGuard.RequireValidHex32(attachmentId, nameof(attachmentId));

        if (_tombstonedSessions.Contains(sessionId))
            throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                 $"Cannot save attachment into tombstoned session '{sessionId}'.");

        AttachmentPathGuard.ValidateImageFormatAndChecksum(mimeType, bytes);
        var incomingSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var relPath     = GetCanonicalRelativePath(sessionId, attachmentId);
        var finalPath   = AttachmentPathGuard.ResolveContainedRelativePath(_storeRoot, relPath);

        // 检查内存/数据库已登记记录：同内容/同输入/同 MIME 幂等，任何差异拒绝冲突，绝不覆盖原记录。
        if (_records.TryGetValue((sessionId, attachmentId), out var existing))
        {
            if (existing.State == AttachmentState.Active &&
                existing.InputId == inputId &&
                existing.MimeType == mimeType &&
                existing.ByteLength == bytes.Length &&
                string.Equals(existing.Sha256, incomingSha, StringComparison.Ordinal))
            {
                // 即使命中幂等也核验磁盘原件完好。
                if (!File.Exists(finalPath))
                    throw new StorageContractException(StorageErrorCategory.AttachmentMissingOrDamaged,
                                                       $"Registered attachment original '{finalPath}' is missing on disk.");
                var diskBytes = File.ReadAllBytes(finalPath);
                AttachmentPathGuard.ValidateImageFormatAndChecksum(mimeType, diskBytes, bytes.Length, incomingSha);
                return existing;
            }

            throw new StorageContractException(
                StorageErrorCategory.IdentityOrOwnershipConflict,
                $"Attachment '{attachmentId}' in session '{sessionId}' already exists with different content, input ownership, MIME type, or state.");
        }

        var sessionDir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(sessionDir);
        AttachmentPathGuard.EnsureContainedAndNotReparse(_storeRoot, sessionDir);

        var pendingPath = Path.Combine(sessionDir, $"{Guid.NewGuid():N}.pending");
        var createdFile = false;

        try
        {
            if (File.Exists(finalPath))
            {
                // 磁盘已有同名文件时，必须先验证其内容与即将登记的字节、格式、SHA-256 完全一致。
                AttachmentPathGuard.EnsureContainedAndNotReparse(_storeRoot, finalPath);
                var existingDiskBytes = File.ReadAllBytes(finalPath);
                var existingDiskSha   = Convert.ToHexStringLower(SHA256.HashData(existingDiskBytes));
                if (existingDiskBytes.Length != bytes.Length ||
                    !string.Equals(existingDiskSha, incomingSha, StringComparison.Ordinal))
                    throw new StorageContractException(
                        StorageErrorCategory.IdentityOrOwnershipConflict,
                        $"Pre-existing file at '{finalPath}' does not match incoming attachment bytes; refusing to overwrite or register mismatched metadata.");
                AttachmentPathGuard.ValidateImageFormatAndChecksum(mimeType, existingDiskBytes, bytes.Length, incomingSha);
            }
            else
            {
                AttachmentPathGuard.EnsureContainedAndNotReparse(_storeRoot, pendingPath);
                File.WriteAllBytes(pendingPath, bytes);
                File.Move(pendingPath, finalPath);
                createdFile = true;
            }

            if (simulateDbCommitFailure)
                throw new IOException("Simulated SQLite commit failure after writing attachment original.");

            var record = new RegisteredAttachment(sessionId, inputId, attachmentId, relPath, mimeType, bytes.Length, incomingSha, AttachmentState.Active);
            _records[(sessionId, attachmentId)] = record;
            return record;
        }
        catch
        {
            if (File.Exists(pendingPath)) File.Delete(pendingPath);
            if (createdFile && File.Exists(finalPath)) File.Delete(finalPath);
            throw;
        }
    }

    /// <summary>
    ///     <para>读取并严格验证原件字节（身份格式、路径边界、非重解析点、长度、魔数与 SHA-256）。</para>
    ///     <para>Reads and strictly validates original bytes (ID format, path containment, non-reparse, length, magic, and SHA-256).</para>
    /// </summary>
    public byte[] ReadVerified(string sessionId, string attachmentId)
    {
        AttachmentPathGuard.RequireValidHex32(sessionId, nameof(sessionId));
        AttachmentPathGuard.RequireValidHex32(attachmentId, nameof(attachmentId));

        if (_tombstonedSessions.Contains(sessionId))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Session '{sessionId}' is tombstoned; attachment access is denied.");

        if (!_records.TryGetValue((sessionId, attachmentId), out var record) || record.State == AttachmentState.Deleted)
            throw new StorageContractException(StorageErrorCategory.AttachmentMissingOrDamaged,
                                               $"Attachment '{attachmentId}' is not registered or was deleted for session '{sessionId}'.");

        var path = AttachmentPathGuard.ResolveContainedRelativePath(_storeRoot, record.RelativePath);
        if (!File.Exists(path))
            throw new StorageContractException(StorageErrorCategory.AttachmentMissingOrDamaged,
                                               $"Attachment original '{path}' is missing on disk.");

        var bytes = File.ReadAllBytes(path);
        AttachmentPathGuard.ValidateImageFormatAndChecksum(record.MimeType, bytes, record.ByteLength, record.Sha256);
        return bytes;
    }

    /// <summary>
    ///     <para>扫描目录中未登记在元数据中的孤立原件或残留 .pending 文件。</para>
    ///     <para>Scans for orphan originals or leftover .pending files not registered in metadata.</para>
    /// </summary>
    public IReadOnlyList<string> FindOrphanFiles()
    {
        if (!Directory.Exists(ContentV2ImagesRoot)) return [];
        AttachmentPathGuard.EnsureContainedAndNotReparse(_storeRoot, ContentV2ImagesRoot);
        var orphans = new List<string>();
        foreach (var sessionDir in Directory.EnumerateDirectories(ContentV2ImagesRoot))
        {
            AttachmentPathGuard.EnsureContainedAndNotReparse(_storeRoot, sessionDir);
            var sid = Path.GetFileName(sessionDir);
            foreach (var file in Directory.EnumerateFiles(sessionDir))
            {
                AttachmentPathGuard.EnsureContainedAndNotReparse(_storeRoot, file);
                var ext  = Path.GetExtension(file);
                var name = Path.GetFileNameWithoutExtension(file);
                if (ext == ".pending" ||
                    ext != ".original" ||
                    !_records.TryGetValue((sid, name), out var rec) ||
                    rec.State != AttachmentState.Active)
                    orphans.Add(file);
            }
        }
        return orphans;
    }

    /// <summary>
    ///     <para>按墓碑协议永久删除会话附件：先校验身份与路径归属，再登记墓碑、删除原件目录并标记元数据为 Deleted。</para>
    ///     <para>Permanently deletes session attachments under the tombstone protocol: validates ID/path first, tombstones, removes files, and marks metadata Deleted.</para>
    /// </summary>
    public void DeleteSessionWithTombstone(string sessionId)
    {
        AttachmentPathGuard.RequireValidHex32(sessionId, nameof(sessionId));
        var sessionDir = AttachmentPathGuard.ResolveContainedRelativePath(
            _storeRoot, Path.Combine("content-v2", "images", sessionId));

        _tombstonedSessions.Add(sessionId);
        if (Directory.Exists(sessionDir))
            Directory.Delete(sessionDir, recursive : true);

        foreach (var key in _records.Keys.Where(k => k.SessionId == sessionId).ToArray())
            _records[key] = _records[key] with { State = AttachmentState.Deleted };
    }

    public IReadOnlyList<RegisteredAttachment> GetActiveAttachments() =>
        _records.Values.Where(r => r.State == AttachmentState.Active).ToArray();
}
