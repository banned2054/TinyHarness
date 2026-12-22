using System.Text;

namespace TinyHarness.Desktop.Services;

/// <summary>
///     <para>
///         只读的许可文档模型与文本匹配：记录三个随应用发布的文本文件身份、原子加载结果，并计算
///         不区分大小写的全文匹配位置与当前位置。
///     </para>
///     <para>
///         Read-only license document model and text matching: records the identity of the three texts shipped with the
///         application, the atomic load outcome, and computes case-insensitive full-text match positions and the current
///         position.
///     </para>
/// </summary>
public enum LicenseDocumentKind
{
    ThirdPartyNotices,
    Notice,
    License
}

/// <summary>
///     <para>一个许可文档的显示名、文件名与加载内容。</para>
///     <para>Display name, file name, and loaded content of one license document.</para>
/// </summary>
public sealed record LicenseDocument(LicenseDocumentKind Kind, string Title, string FileName, string Content)
{
    /// <summary>
    ///     <para>返回文档字符数，供正文标签展示篇幅。</para>
    ///     <para>Returns the document's character count for the body tab label.</para>
    /// </summary>
    public int CharacterCount => Content.Length;
}

/// <summary>
///     <para>按应用基目录加载随发布复制的三个许可文本；不联网、不读取配置目录。</para>
///     <para>
///         Loads the three license texts copied with the distribution from the application base directory; it does not
///         touch the network or the config directory.
///     </para>
/// </summary>
internal static class LicenseDocumentLoader
{
    /// <summary>
    ///     <para>单个文件允许读取的最大字节数，避免异常文件撑爆轻量查看器。</para>
    ///     <para>The maximum bytes read for one file so an anomalous file cannot exhaust the lightweight viewer.</para>
    /// </summary>
    private const int MaxDocumentBytes = 16 * 1024 * 1024;

    internal static readonly string[] FileNames = ["THIRD-PARTY-LICENSES.txt", "NOTICE", "LICENSE"];

    /// <summary>
    ///     <para>按固定顺序加载三个文档；任一缺失或读取失败都返回失败原因，不返回部分集合。</para>
    ///     <para>
    ///         Loads the three documents in fixed order; a missing or unreadable file yields a failure reason rather than
    ///         a partial collection.
    ///     </para>
    /// </summary>
    internal static async Task<LicenseLoadResult> LoadAsync(string? baseDirectory, CancellationToken cancellationToken)
    {
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory!;
        var documents = new List<LicenseDocument>(3);
        foreach (var (kind, title, fileName) in Entries())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(root, fileName);
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    return LicenseLoadResult.Failed($"找不到许可文件：“{fileName}”。应用发布内容可能不完整。");

                if (info.Length > MaxDocumentBytes)
                    return LicenseLoadResult.Failed($"许可文件过大，无法在查看器中打开：“{fileName}”（{info.Length} 字节）。");

                var content = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                documents.Add(new LicenseDocument(kind, title, fileName, content));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DecoderFallbackException or ArgumentException)
            {
                return LicenseLoadResult.Failed($"无法读取许可文件“{fileName}”：{exception.Message}");
            }
        }

        return LicenseLoadResult.Success(documents);
    }

    internal static IReadOnlyList<(LicenseDocumentKind Kind, string Title, string FileName)> Entries() =>
    [
        (LicenseDocumentKind.ThirdPartyNotices, "第三方开源声明", "THIRD-PARTY-LICENSES.txt"),
        (LicenseDocumentKind.Notice, "NOTICE", "NOTICE"),
        (LicenseDocumentKind.License, "许可证", "LICENSE")
    ];
}

/// <summary>
///     <para>在系统文件管理器中定位随发布携带的许可文件，兼容无扩展名的 LICENSE 与 NOTICE。</para>
///     <para>Reveals a shipped license file in the system file manager, supporting extensionless LICENSE and NOTICE.</para>
/// </summary>
internal static class LicenseFileOpener
{
    /// <summary>
    ///     <para>在文件资源管理器或系统默认文件管理器中定位目标文档；文件不存在时返回空字符串。</para>
    ///     <para>Reveals the document in the system file manager; returns an empty string when the file does not exist.</para>
    /// </summary>
    internal static string RevealInFileManager(LicenseDocument document)
    {
        var path = Path.Combine(AppContext.BaseDirectory, document.FileName);
        if (!File.Exists(path)) return string.Empty;

        System.Diagnostics.ProcessStartInfo startInfo;
        if (OperatingSystem.IsWindows())
        {
            startInfo = new System.Diagnostics.ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add($"/select,{path}");
        }
        else if (OperatingSystem.IsMacOS())
        {
            startInfo = new System.Diagnostics.ProcessStartInfo("open")
            {
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("-R");
            startInfo.ArgumentList.Add(path);
        }
        else if (OperatingSystem.IsLinux())
        {
            var directory = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory;
            startInfo = new System.Diagnostics.ProcessStartInfo("xdg-open")
            {
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(directory);
        }
        else
        {
            throw new PlatformNotSupportedException("当前平台不支持在文件管理器中定位本地文件。");
        }

        System.Diagnostics.Process.Start(startInfo)?.Dispose();
        return path;
    }
}

/// <summary>
///     <para>许可文档加载结果：成功时给出完整三份文档，失败时给出含文件名的中文原因。</para>
///     <para>
///         License load result: the complete three documents on success, or a Chinese reason with the file name on
///         failure.
///     </para>
/// </summary>
public sealed record LicenseLoadResult(IReadOnlyList<LicenseDocument> Documents, string? Error)
{
    public bool Succeeded => Error is null;

    internal static LicenseLoadResult Success(IReadOnlyList<LicenseDocument> documents) => new(documents, null);

    internal static LicenseLoadResult Failed(string error) => new([], error);
}

/// <summary>
///     <para>
///         在一份文档内做不区分大小写的全文查找：通过固定的文档基准快照计算偏移，不复制正文。
///     </para>
///     <para>
///         Case-insensitive full-text search within one document: computes offsets against the fixed document snapshot
///         without copying the body.
///     </para>
/// </summary>
internal sealed class LicenseSearch
{
    private const int        MaxMatches    = 2000;
    private       string?    _query;
    private       int[]      _matches = [];
    private       int        _currentIndex;

    /// <summary>
    ///     <para>当前查询文本；null 或空白表示未搜索。</para>
    ///     <para>The current query text; null or blank means no active search.</para>
    /// </summary>
    internal string? Query => _query;

    /// <summary>
    ///     <para>按给定文档重新计算匹配位置；空查询清空结果，超上限的匹配按前 2000 个截断并标注完整性。</para>
    ///     <para>
    ///         Recomputes matches against the given document; a blank query clears results, and matches beyond the first
    ///         2000 are truncated with completeness flagged.
    ///     </para>
    /// </summary>
    internal bool IsTruncated { get; private set; }

    /// <summary>
    ///     <para>当前匹配序号（从 1 开始）；无匹配时为 0。</para>
    ///     <para>The current match ordinal, starting at 1; 0 when there are no matches.</para>
    /// </summary>
    internal int CurrentNumber => _matches.Length == 0 ? 0 : _currentIndex + 1;

    /// <summary>
    ///     <para>匹配总数（已截断时为前 2000 个）。</para>
    ///     <para>The total match count (the first 2000 when truncated).</para>
    /// </summary>
    internal int Count => _matches.Length;

    /// <summary>
    ///     <para>当前匹配位置；无匹配时为 null。</para>
    ///     <para>The current match offset; null when there are no matches.</para>
    /// </summary>
    internal int? CurrentOffset => _matches.Length == 0 ? null : _matches[_currentIndex];

    /// <summary>
    ///     <para>当前匹配长度（等于查询长度）。</para>
    ///     <para>The current match length, equal to the query length.</para>
    /// </summary>
    internal int CurrentLength => _query?.Length ?? 0;

    /// <summary>
    ///     <para>按给定正文与查询重建匹配；查询未变化且文档身份未变时跳过。</para>
    ///     <para>Rebuilds matches for the given body and query; skipped when neither changed.</para>
    /// </summary>
    internal void Search(string document, string? query)
    {
        _query = string.IsNullOrWhiteSpace(query) ? null : query;
        _matches = [];
        _currentIndex = 0;
        IsTruncated = false;
        if (_query is null || document.Length == 0) return;

        var found = new List<int>();
        var index = 0;
        while (found.Count < MaxMatches && index <= document.Length - _query.Length)
        {
            var match = document.IndexOf(_query, index, StringComparison.OrdinalIgnoreCase);
            if (match < 0) break;
            found.Add(match);
            index = match + 1;
            if (match + _query.Length >= document.Length) break;
        }

        _matches = found.ToArray();
        if (_matches.Length == MaxMatches &&
            document.IndexOf(_query, _matches[^1] + 1, StringComparison.OrdinalIgnoreCase) >= 0) IsTruncated = true;
    }

    /// <summary>
    ///     <para>移动到下一个匹配（循环）；无匹配时不动。</para>
    ///     <para>Moves to the next match, wrapping; does nothing when there are no matches.</para>
    /// </summary>
    internal int? MoveNext()
    {
        if (_matches.Length == 0) return null;
        _currentIndex = (_currentIndex + 1) % _matches.Length;
        return _matches[_currentIndex];
    }

    /// <summary>
    ///     <para>移动到上一个匹配（循环）；无匹配时不动。</para>
    ///     <para>Moves to the previous match, wrapping; does nothing when there are no matches.</para>
    /// </summary>
    internal int? MovePrevious()
    {
        if (_matches.Length == 0) return null;
        _currentIndex = (_currentIndex - 1 + _matches.Length) % _matches.Length;
        return _matches[_currentIndex];
    }

    /// <summary>
    ///     <para>清空查询与匹配状态。</para>
    ///     <para>Clears the query and match state.</para>
    /// </summary>
    internal void Clear()
    {
        _query = null;
        _matches = [];
        _currentIndex = 0;
        IsTruncated = false;
    }
}
