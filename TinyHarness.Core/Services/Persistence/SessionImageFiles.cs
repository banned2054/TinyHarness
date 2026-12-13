using System.Security.Cryptography;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>访问受保护存储中按会话隔离的原件。</para>
///     <para>Accesses originals isolated by session in the protected store.</para>
/// </summary>
internal static class SessionImageFiles
{
    private const string DirectorySuffix = ".images";
    private const string OriginalSuffix = ".original";

    /// <summary>
    ///     <para>在 writer 锁内写入原件。已有同一 ID 必须与已登记字节一致。</para>
    ///     <para>Writes an original under the writer lock. An existing ID must match the registered bytes.</para>
    /// </summary>
    internal static async Task<bool> SaveAsync(
        string store, string sessionId, UserImageAttachment attachment, ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        VerifyBytes(attachment, bytes.Span);
        var directory = ImageDirectory(store, sessionId);
        Directory.CreateDirectory(directory);
        SessionStorePaths.EnsureStoreLeaf(store, directory);
        var original = ImagePath(directory, attachment.Id);
        if (File.Exists(original))
        {
            await ReadAsync(store, sessionId, attachment, cancellationToken).ConfigureAwait(false);
            return false;
        }

        var pending = Path.Combine(directory, $"{Guid.NewGuid():N}.pending");
        var created = false;
        try
        {
            await using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                                      64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                created = true;
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            SessionStorePaths.EnsureStoreLeaf(store, directory);
            SessionStorePaths.EnsureStoreLeaf(directory, pending);
            SessionStorePaths.EnsureStoreLeaf(directory, original);
            File.Move(pending, original);
            created = false;
            return true;
        }
        finally
        {
            if (created)
            {
                SessionStorePaths.EnsureStoreLeaf(store, directory);
                SessionStorePaths.EnsureStoreLeaf(directory, pending);
                File.Delete(pending);
            }
        }
    }

    internal static void RollbackNewOriginals(string store, string sessionId, IReadOnlyList<Guid> newOriginals)
    {
        var directory = ImageDirectory(store, sessionId);
        foreach (var id in newOriginals)
        {
            SessionStorePaths.EnsureStoreLeaf(store, directory);
            File.Delete(ImagePath(directory, id));
        }
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    /// <summary>
    ///     <para>读取并验证一次原件，后续使用同一份字节。</para>
    ///     <para>Reads and verifies an original once so consumers use those same bytes.</para>
    /// </summary>
    internal static async Task<byte[]> ReadAsync(
        string store, string sessionId, UserImageAttachment attachment, CancellationToken cancellationToken)
    {
        var directory = ImageDirectory(store, sessionId);
        var path = ImagePath(directory, attachment.Id);
        if (attachment.ByteLength is <= 0 or > UserImageInput.MaxImageBytes)
            throw new InvalidDataException($"{attachment.Label} has an invalid registered image size.");

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                                     64 * 1024, FileOptions.Asynchronous);
            SessionStorePaths.EnsureStoreLeaf(store, directory);
            SessionStorePaths.EnsureStoreLeaf(directory, path);
            if (stream.Length != attachment.ByteLength)
                throw new InvalidDataException($"{attachment.Label} no longer matches its saved size.");

            var bytes = GC.AllocateUninitializedArray<byte>(attachment.ByteLength);
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            VerifyBytes(attachment, bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"The original for {attachment.Label} is unavailable. Add the image again.", ex);
        }
    }

    /// <summary>
    ///     <para>在永久删除持有 writer 锁时清理该会话的原件及临时文件。</para>
    ///     <para>Removes the session's originals and pending files under the permanent-deletion writer lock.</para>
    /// </summary>
    internal static void Delete(string store, string sessionId)
    {
        var directory = ImageDirectory(store, sessionId);
        if (File.Exists(directory))
            throw new SessionStoreException($"The image directory for session '{sessionId}' is not a directory.");
        if (!Directory.Exists(directory)) return;

        List<Exception> failures = [];
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            SessionStorePaths.EnsureStoreLeaf(store, directory);
            SessionStorePaths.EnsureStoreLeaf(directory, path);
            if (Directory.Exists(path) ||
                Path.GetExtension(path) is not (OriginalSuffix or ".pending") ||
                !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _))
                throw new SessionStoreException($"Unexpected entry in the image directory for session '{sessionId}'.");

            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(new IOException($"Could not remove '{Path.GetFileName(path)}': {exception.Message}", exception));
            }
        }
        if (failures.Count > 0)
            throw new SessionStoreException($"Could not delete {failures.Count} image file(s) for session '{sessionId}'. " +
                                            failures[0].Message, new AggregateException(failures));
        Directory.Delete(directory);
    }

    private static string ImageDirectory(string store, string sessionId)
    {
        if (!SessionStorePaths.IsValidSessionId(sessionId))
            throw new ArgumentException("Invalid image store session identifier.", nameof(sessionId));

        var directory = Path.Combine(store, sessionId.ToLowerInvariant() + DirectorySuffix);
        SessionStorePaths.EnsureStoreLeaf(store, directory);
        return directory;
    }

    private static string ImagePath(string directory, Guid id)
    {
        if (id == Guid.Empty) throw new InvalidDataException("A saved image must have an attachment identifier.");
        var path = Path.Combine(directory, $"{id:N}{OriginalSuffix}");
        SessionStorePaths.EnsureStoreLeaf(directory, path);
        return path;
    }

    private static void VerifyBytes(UserImageAttachment attachment, ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        ReadOnlySpan<byte> jpegSignature = [0xff, 0xd8, 0xff];
        var matchesMime = attachment.MimeType switch
        {
            "image/png" => bytes.StartsWith(pngSignature),
            "image/jpeg" => bytes.StartsWith(jpegSignature),
            _ => false
        };
        if (bytes.Length != attachment.ByteLength ||
            !matchesMime ||
            !Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(attachment.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException($"{attachment.Label} does not match the registered image digest, size or MIME type.");
    }
}
