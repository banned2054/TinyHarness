namespace TinyHarness.Desktop.ViewModels;

/// <summary>会话时间线条目的界面模型基类；Seq 与后端事件序号对齐。</summary>
public abstract class ConversationItemViewModel : ObservableObject
{
    protected ConversationItemViewModel(long seq)
    {
        Seq = seq;
    }

    /// <summary>
    ///     <para>条目在会话日志中的批次序号；过程组起点取其包含条目的最小值。</para>
    ///     <para>The item's session-log batch sequence; a process group uses the minimum over its items.</para>
    /// </summary>
    public long Seq { get; private set; }

    /// <summary>
    ///     <para>条目在同批次中的原始记录位置，和批次序号一起决定合并顺序。</para>
    ///     <para>The item's original record position inside its batch, ordered together with the sequence.</para>
    /// </summary>
    internal int RecordIndex { get; private set; }

    /// <summary>
    ///     <para>
    ///         登记条目的展示位置；负序号表示尚未定位的占位，与日志位置语义一致。
    ///     </para>
    ///     <para>
    ///         Registers the item's display position; a negative sequence is an unlocated placeholder, matching
    ///         the log position semantics.
    ///     </para>
    /// </summary>
    internal void SetLogPosition(long sequence, int recordIndex)
    {
        Seq         = sequence;
        RecordIndex = recordIndex;
    }

    /// <summary>
    ///     <para>从另一个条目复制日志位置，供投影副本沿用原条目的稳定顺序。</para>
    ///     <para>Copies the log position from another item so projection copies keep the original stable order.</para>
    /// </summary>
    internal void CopyLogPositionFrom(ConversationItemViewModel source)
    {
        Seq         = source.Seq;
        RecordIndex = source.RecordIndex;
    }

    /// <summary>
    ///     <para>
    ///         把展示位置前移到更早的有效日志位置；已定位条目不会被更晚的位置改写。
    ///     </para>
    ///     <para>
    ///         Moves the display position back to an earlier valid log position; a located item is never rewritten
    ///         by a later position.
    ///     </para>
    /// </summary>
    internal bool MoveToEarliest(long sequence, int recordIndex)
    {
        if (sequence < 0) return false;
        if (Seq >= 0 && (sequence > Seq || (sequence == Seq && recordIndex >= RecordIndex))) return false;

        SetLogPosition(sequence, recordIndex);
        return true;
    }

    /// <summary>
    ///     <para>判断一个日志位置是否严格早于另一个位置。</para>
    ///     <para>Indicates whether one log position strictly precedes another.</para>
    /// </summary>
    internal static bool IsEarlierLogPosition(long sequence, int recordIndex, long otherSequence,
                                               int otherRecordIndex) =>
        LogOrderKey(sequence, recordIndex) < LogOrderKey(otherSequence, otherRecordIndex);

    /// <summary>
    ///     <para>比较两个日志位置（批次序号 + 批内位置）的稳定序。</para>
    ///     <para>Compares two log positions (batch sequence plus record position) in stable order.</para>
    /// </summary>
    internal static int CompareLogPosition(long leftSequence, int leftRecordIndex, long rightSequence,
                                           int rightRecordIndex) =>
        LogOrderKey(leftSequence, leftRecordIndex).CompareTo(LogOrderKey(rightSequence, rightRecordIndex));

    /// <summary>
    ///     <para>
    ///         把日志位置折算成可排序的键；正式记录占每个批内槽位的 0 号子位，附着在其后的未落盘临时项占
    ///         1..RecordKeyStride-1 子位，完全未锚定的负序号占位落到键空间末尾。
    ///     </para>
    ///     <para>
    ///         Projects a log position onto a sortable key; recorded items take sub-slot 0 of each record slot,
    ///         anchored ephemeral items take sub-slots 1..RecordKeyStride-1 right after their anchor, and unanchored
    ///         negative placeholders land at the end of the key space.
    ///     </para>
    /// </summary>
    internal static long LogOrderKey(long sequence, int recordIndex, int subOrder = 0)
    {
        if (sequence < 0)
            return subOrder > 0 ? Math.Clamp(subOrder, 1, (int)(RecordKeyStride - 1)) : long.MaxValue;

        // 正式批次从 BatchKeyStride 起步，为紧邻首批之前结束的未落盘项保留 1..RecordKeyStride-1；
        // 每个批内位置保留 RecordKeyStride 个子位，并采用饱和运算避免大序号溢出。
        var clampedSubOrder = Math.Clamp(subOrder, 0, (int)(RecordKeyStride - 1));
        var normalizedIndex = Math.Max(recordIndex, 0);
        var maxSequence     = (long.MaxValue / BatchKeyStride) - 2;
        var batch = sequence > maxSequence
            ? long.MaxValue / 2
            : (sequence + 1) * BatchKeyStride;
        var recordOffset = normalizedIndex > (long.MaxValue - batch) / RecordKeyStride
            ? long.MaxValue - batch
            : normalizedIndex * RecordKeyStride;
        var position = batch + recordOffset;
        return position > long.MaxValue - clampedSubOrder ? long.MaxValue : position + clampedSubOrder;
    }

    private const long RecordKeyStride = 1L << 10;
    private const long BatchKeyStride  = 1L << 28;
}
