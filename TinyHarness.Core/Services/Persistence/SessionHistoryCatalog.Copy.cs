using TinyHarness.Core.Models.Persistence;

namespace TinyHarness.Core.Services.Persistence;

internal sealed partial class SessionHistoryCatalog
{
    /// <summary>
    ///     <para>按展示坐标补读未挂载的回复段。回调同步执行复制预算检查，快照变化时丢弃结果。</para>
    ///     <para>Visits missing reply segments in display order. The callback enforces the copy budget synchronously. Discard results on snapshot change.</para>
    /// </summary>
    internal async Task<bool> VisitReplySegmentsAsync(
        string owner, (long Sequence, int RecordIndex) through, HashSet<string> seen,
        Action<long, int, string> append, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
            if (!TryVerifyFileSnapshot()) return false;
            for (var segment = 0; segment <= _earlierSegments.Count; segment++)
            {
                (long Sequence, int RecordIndex)? anchor = null;
                while (true)
                {
                    var chunk = await LoadSegmentChunkAsync(segment, false, anchor, cancellationToken).ConfigureAwait(false);
                    foreach (var entry in chunk.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var position = (entry.DisplaySequence, entry.DisplayRecordIndex);
                        if (position.CompareTo(through) > 0) return TryVerifyFileSnapshot();
                        if ((entry.RunId ?? entry.TurnId) != owner ||
                            entry.IsProjectedInput ||
                            entry.Kind is not (SessionHistoryKind.Process or SessionHistoryKind.Final) ||
                            !seen.Add(entry.DisplayId)) continue;

                        var item = await ReadEntryCoreAsync(entry, new(), cancellationToken, chunk.Batches).ConfigureAwait(false);
                        if (item is null) return false;
                        if (item.Kind == SessionHistoryKind.Process && string.IsNullOrWhiteSpace(item.Text)) continue;
                        append(entry.DisplaySequence, entry.DisplayRecordIndex, item.Text ?? string.Empty);
                    }
                    if (!chunk.HasMoreLater || chunk.Entries.Count == 0) break;
                    var last = chunk.Entries[^1];
                    anchor = (last.DisplaySequence, last.DisplayRecordIndex);
                }
            }
            return TryVerifyFileSnapshot();
        }
        finally
        {
            _gate.Release();
        }
    }
}
