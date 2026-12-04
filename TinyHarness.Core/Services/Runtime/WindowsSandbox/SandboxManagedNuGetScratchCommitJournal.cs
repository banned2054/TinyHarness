using System.Text;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>归属声明提交日志的状态：prepared 表示仍可恢复，completed 表示整套声明已提交完成。</para>
///     <para>
///         State of an ownership commit journal: prepared means still recoverable, completed means the whole set of
///         declarations has been committed.
///     </para>
/// </summary>
internal enum SandboxManagedNuGetScratchCommitState
{
    Prepared,
    Completed
}

/// <summary>
///     <para>日志中的单项声明：保存预检得到的期望字节、提交前的原字节与已提交进度。</para>
///     <para>
///         One declaration inside the journal: the prechecked expected bytes, the original bytes before the commit,
///         and the committed progress.
///     </para>
/// </summary>
internal sealed class SandboxManagedNuGetScratchCommitItem
{
    /// <summary>
    ///     <para>建立日志项；<paramref name="committed" /> 表示进入日志时该项是否已无需写入。</para>
    ///     <para>
    ///         Creates a journal item; <paramref name="committed" /> tells whether the item already needs no write
    ///         when it enters the journal.
    ///     </para>
    /// </summary>
    internal SandboxManagedNuGetScratchCommitItem(
        string path, byte[] expectedBytes, byte[] originalBytes, bool committed)
    {
        Path          = path;
        ExpectedBytes = expectedBytes;
        OriginalBytes = originalBytes;
        Committed     = committed;
    }

    internal string Path { get; }

    internal byte[] ExpectedBytes { get; }

    internal byte[] OriginalBytes { get; }

    internal bool Committed { get; set; }
}

/// <summary>
///     <para>
    ///         受管 scratch 归属声明的提交日志：以同目录临时文件和覆盖移动持久化，记录预检后的期望内容、原内容、
    ///         逐项进度与完成标记。日志只由持有协调锁的宿主写入，内容使用带严格 UTF-8 与定长边界的文本格式，
    ///         解析失败即 fail-closed。
    ///     </para>
    ///     <para>
    ///         Commit journal for managed scratch ownership declarations: persisted with a sibling temporary file and
    ///         an overwrite move, it records the prechecked expected content, the original content, per-item progress,
    ///         and the completion marker. Only the host holding the coordination lock writes it; the text format uses
    ///         strict UTF-8 and bounded fields, and a parse failure fails closed.
    ///     </para>
/// </summary>
internal sealed class SandboxManagedNuGetScratchCommitJournal
{
    private const string Magic             = "THSCRATCHCOMMITJOURNAL1";
    private const int    MaximumItems      = 16;
    private const int    MaximumItemBytes  = 64 * 1024;
    private const int    MaximumPathBytes  = 128 * 1024;
    internal const int   MaximumJournalBytes = 5 * 1024 * 1024;

    /// <summary>
    ///     <para>建立指定状态与项的日志；调用方负责在协调锁内原子持久化。</para>
    ///     <para>
    ///         Creates a journal with the given state and items; the caller persists it atomically under the
    ///         coordination lock.
    ///     </para>
    /// </summary>
    internal SandboxManagedNuGetScratchCommitJournal(
        SandboxManagedNuGetScratchCommitState state, IEnumerable<SandboxManagedNuGetScratchCommitItem> items)
    {
        State = state;
        Items.AddRange(items);
    }

    internal SandboxManagedNuGetScratchCommitState State { get; set; }

    internal List<SandboxManagedNuGetScratchCommitItem> Items { get; } = [];

    /// <summary>
    ///     <para>序列化为确定顺序的文本；字段用 Base64 编码，避免路径或内容中的分隔符破坏格式。</para>
    ///     <para>
    ///         Serializes to a deterministic text layout; fields are Base64 encoded so separators in paths or content
    ///         cannot corrupt the format.
    ///     </para>
    /// </summary>
    internal string Serialize()
    {
        var builder = new StringBuilder();
        builder.Append(Magic).Append('\n');
        builder.Append("state=")
               .Append(State == SandboxManagedNuGetScratchCommitState.Completed ? "completed" : "prepared")
               .Append('\n');

        foreach (var item in Items)
        {
            builder.Append("item=")
                   .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(item.Path))).Append('|')
                   .Append(Convert.ToBase64String(item.ExpectedBytes)).Append('|')
                   .Append(Convert.ToBase64String(item.OriginalBytes)).Append('|')
                   .Append(item.Committed ? '1' : '0').Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>
    ///     <para>
    ///         严格解析日志文本；版本、状态、项数、字段编码、长度或重复路径任一不符都返回 null，让调用方 fail-closed。
    ///     </para>
    ///     <para>
    ///         Parses journal text strictly; any mismatch in version, state, item count, field encoding, length, or
    ///         duplicate paths returns null so the caller fails closed.
    ///     </para>
    /// </summary>
    internal static SandboxManagedNuGetScratchCommitJournal? TryParse(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaximumJournalBytes ||
            Encoding.UTF8.GetByteCount(text) > MaximumJournalBytes)
            return null;

        var lines = text.Split('\n');
        if (lines.Length < 3 || !string.Equals(lines[0].TrimEnd('\r'), Magic, StringComparison.Ordinal)) return null;

        var stateLine = lines[1].TrimEnd('\r');
        SandboxManagedNuGetScratchCommitState state;
        if (stateLine == "state=prepared") state = SandboxManagedNuGetScratchCommitState.Prepared;
        else if (stateLine == "state=completed") state = SandboxManagedNuGetScratchCommitState.Completed;
        else return null;

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var items      = new List<SandboxManagedNuGetScratchCommitItem>();
        var seenPaths  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 2; index < lines.Length; index++)
        {
            var line = lines[index].TrimEnd('\r');
            if (line.Length == 0)
            {
                // 仅允许末尾换行产生的空行；日志中途出现空行视为损坏。
                if (index != lines.Length - 1) return null;
                continue;
            }
            if (!line.StartsWith("item=", StringComparison.Ordinal)) return null;

            var parts = line["item=".Length..].Split('|');
            if (parts.Length != 4) return null;
            if (!TryDecode(parts[0], out var pathBytes) || pathBytes.Length is 0 or > MaximumPathBytes ||
                Convert.ToBase64String(pathBytes) != parts[0])
                return null;
            if (!TryDecode(parts[1], out var expected) || expected.Length > MaximumItemBytes) return null;
            if (!TryDecode(parts[2], out var original) || original.Length > MaximumItemBytes) return null;
            if (parts[3] is not ("0" or "1")) return null;
            if (state == SandboxManagedNuGetScratchCommitState.Completed && parts[3] != "1") return null;
            if (Convert.ToBase64String(expected) != parts[1] || Convert.ToBase64String(original) != parts[2])
                return null;

            string path;
            try
            {
                path = strictUtf8.GetString(pathBytes);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
            if (!seenPaths.Add(path)) return null;
            items.Add(new SandboxManagedNuGetScratchCommitItem(path, expected, original, parts[3] == "1"));
        }

        return items.Count is < 1 or > MaximumItems ? null : new SandboxManagedNuGetScratchCommitJournal(state, items);
    }

    private static bool TryDecode(string value, out byte[] bytes)
    {
        try
        {
            bytes = Convert.FromBase64String(value);
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }
}
