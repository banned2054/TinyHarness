using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>读取侧栏文件并校验两种宿主共用的字段，错误携带调用方的文件上下文。</para>
///     <para>Reads sidebar files and checks shared fields using the caller's file-specific errors.</para>
/// </summary>
internal sealed class SidebarPreferencesFormat(Func<string, Exception?, Exception> invalid)
{
    internal const int MaxFileBytes = 1 << 20;

    internal const int MaxStores               = 1000;
    private const int MaxProjectsPerOrder     = 1000;
    internal const int MaxSessionOrderEntries  = 10_000;
    private const int MaxCollapsedGroupKeys   = 10_000;
    private const int MaxPinnedSessions       = 10_000;
    private const int MaxTotalEntries         = 50_000;
    private const int MaxIdentifierLength     = 256;
    private const int MaxStoreDirectoryLength = 32_768;

    /// <summary>
    ///     <para>拒绝非法字节的严格 UTF-8 解码器。</para>
    ///     <para>A strict UTF-8 decoder that rejects invalid byte sequences.</para>
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static StringComparer DirectoryComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    ///     <para>预检长度并至多多读一字节，以检测读取期间增长的文件。</para>
    ///     <para>Checks the length and reads at most one extra byte to detect growth during the read.</para>
    /// </summary>
    internal async Task<byte[]> ReadBoundedAsync(FileStream stream, CancellationToken cancellationToken)
    {
        if (stream.Length > MaxFileBytes) throw FileTooLarge();

        var buffer = new byte[MaxFileBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
        }

        if (length > MaxFileBytes) throw FileTooLarge();
        return buffer.AsSpan(0, length).ToArray();
    }

    private Exception FileTooLarge() =>
        invalid($"The file exceeds its budget of {MaxFileBytes} bytes; keep it and inspect it manually.", null);

    /// <summary>
    ///     <para>严格解码 UTF-8，按入口提供的源生成元数据解析 JSON。</para>
    ///     <para>Strictly decodes UTF-8 and parses JSON with the entry point's source-generated metadata.</para>
    /// </summary>
    internal T Deserialize<T>(byte[] bytes, JsonTypeInfo<T> typeInfo) where T : class
    {
        string json;
        try
        {
            json = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw invalid($"The file is not valid UTF-8: {ex.Message}", ex);
        }

        if (json.Length > 0 && json[0] == '\uFEFF') json = json[1..];
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo) ?? throw invalid("The file must contain a JSON object.", null);
        }
        catch (JsonException ex)
        {
            throw invalid($"The file contains invalid JSON: {ex.Message}", ex);
        }
    }

    internal void ValidateSchema(string? schema)
    {
        const string expected = SessionStoreSidebarPreferencesReader.CurrentSchema;
        if (schema is null) throw invalid("Field 'schema' must not be null.", null);
        if (schema != expected) throw invalid($"Unsupported schema '{schema}'; expected '{expected}'.", null);
    }

    /// <summary>
    ///     <para>校验唯一目录及五组 ID，在调用方已有的条目数上累计预算。</para>
    ///     <para>Checks the unique directory and five ID lists, counting entries against the caller's running total.</para>
    /// </summary>
    internal int ValidateStore(
        int index, HashSet<string> directories, int totalEntries, string? storeDirectory,
        IReadOnlyList<string>? projects, IReadOnlyList<string>? sessions, IReadOnlyList<string>? collapsed,
        IReadOnlyList<string>? pinnedProjects, IReadOnlyList<string>? pinnedSessions)
    {
        if (!directories.Add(NormalizeStoreDirectory(storeDirectory, index)))
            throw invalid($"The file contains duplicate store directory '{storeDirectory}'.", null);

        var prefix = $"stores[{index}].";
        totalEntries += ValidateIds(projects, MaxProjectsPerOrder, prefix + "manualProjectOrder");
        totalEntries += ValidateIds(sessions, MaxSessionOrderEntries, prefix + "manualSessionOrder");
        totalEntries += ValidateIds(collapsed, MaxCollapsedGroupKeys, prefix + "collapsedGroupKeys");
        totalEntries += ValidateIds(pinnedProjects, MaxProjectsPerOrder, prefix + "pinnedProjectOrder");
        totalEntries += ValidateIds(pinnedSessions, MaxPinnedSessions, prefix + "pinnedSessionIds");
        if (totalEntries > MaxTotalEntries)
            throw invalid($"The file exceeds its budget of {MaxTotalEntries} total entries.", null);

        return totalEntries;
    }

    private string NormalizeStoreDirectory(string? storeDirectory, int index)
    {
        if (string.IsNullOrWhiteSpace(storeDirectory))
            throw invalid($"Field 'stores[{index}].storeDirectory' must not be blank.", null);

        if (storeDirectory.Length > MaxStoreDirectoryLength)
            throw invalid($"Field 'stores[{index}].storeDirectory' exceeds its {MaxStoreDirectoryLength}-character budget.", null);

        try
        {
            if (!Path.IsPathFullyQualified(storeDirectory))
                throw invalid($"Field 'stores[{index}].storeDirectory' must be an absolute path.", null);

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(storeDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw invalid($"Field 'stores[{index}].storeDirectory' is not a valid path: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     <para>校验 ID 列表的数量、非空值、长度和唯一性，并返回条目数。</para>
    ///     <para>Validates an ID list's count, nonblank values, lengths, and uniqueness, then returns its entry count.</para>
    /// </summary>
    internal int ValidateIds(IReadOnlyList<string>? values, int maxCount, string field)
    {
        if (values is null)
            throw invalid($"Field '{field}' must not be null.", null);

        if (values.Count > maxCount)
            throw invalid($"Field '{field}' exceeds its budget of {maxCount} entries.", null);

        if (values.Count == 0) return 0;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < values.Count; i++)
        {
            var id = values[i];
            if (string.IsNullOrWhiteSpace(id))
                throw invalid($"Field '{field}[{i}]' must not be blank.", null);

            if (id.Length > MaxIdentifierLength)
                throw invalid($"Field '{field}[{i}]' exceeds its {MaxIdentifierLength}-character budget.", null);

            if (!ids.Add(id))
                throw invalid($"Field '{field}' contains duplicate ID '{id}'.", null);
        }

        return values.Count;
    }
}
