namespace TinyHarness.Core.Services.Persistence;

internal sealed partial class SessionHistoryCatalog
{
    /// <summary>
    ///     <para>
    ///         旧 JSONL 分段回复补读入口已退役；SQLite v3 会话请使用
    ///         <see cref="ReadContentTurnCopyAsync" /> 读取完整整轮复制文本。
    ///     </para>
    ///     <para>
    ///         Legacy JSONL segmented reply-copy traversal has been retired; SQLite v3 sessions use
    ///         <see cref="ReadContentTurnCopyAsync" /> for exact turn copy.
    ///     </para>
    /// </summary>
    internal Task<bool> VisitReplySegmentsAsync(
        string owner, (long Sequence, int RecordIndex) through, HashSet<string> seen,
        Action<long, int, string> append, CancellationToken cancellationToken) =>
        Task.FromResult(false);
}
