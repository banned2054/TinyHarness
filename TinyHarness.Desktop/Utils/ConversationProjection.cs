using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Utils;

/// <summary>
///     <para>增量同步会话展示集合，保留未变化条目的容器。</para>
///     <para>Synchronizes conversation projections incrementally, retaining containers for unchanged items.</para>
/// </summary>
internal static class ConversationProjection
{
    /// <summary>
    ///     <para>按引用保留顺序不变的重叠行，仅通知窗口差异。真实重排沿用通用同步。</para>
    ///     <para>Retains shared rows in order and reports only window differences. Reorders use general synchronization.</para>
    /// </summary>
    internal static int SynchronizeWindow(ObservableCollection<ConversationItemViewModel> current,
                                           IReadOnlyList<ConversationItemViewModel> desired)
    {
        if (current is not ConversationCollection window || current.Count == 0 || desired.Count == 0)
            return Synchronize(current, desired);

        var positions = new Dictionary<ConversationItemViewModel, int>(current.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < current.Count; i++) positions.Add(current[i], i);

        // 先验证全部交集的相对顺序，再从尾部处理各缺口，避免前插改变尚未处理的下标。
        var shared = new List<(int Old, int New)>();
        for (var i = 0; i < desired.Count; i++)
        {
            if (!positions.TryGetValue(desired[i], out var old)) continue;
            if (shared.Count > 0 && old <= shared[^1].Old) return Synchronize(current, desired);
            shared.Add((old, i));
        }
        if (shared.Count == 0) return Synchronize(current, desired);

        var oldEnd = current.Count;
        var newEnd = desired.Count;
        var visits = oldEnd + newEnd;
        for (var i = shared.Count - 1; i >= -1; i--)
        {
            var (old, next) = i >= 0 ? shared[i] : (-1, -1);
            var removed = oldEnd - old - 1;
            var added   = newEnd - next - 1;
            if (removed == 1 && added == 1)
                window[old + 1] = desired[next + 1];
            else
            {
                if (removed > 0) window.RemoveRows(old + 1, removed);
                if (added > 0) window.InsertRows(old + 1, desired, next + 1, added);
            }
            oldEnd = old;
            newEnd = next;
        }
        return visits;
    }

    /// <summary>
    ///     <para>
    ///         按目标顺序同步集合。小变更保留逐项通知，大规模重排使用一次重置通知。
    ///     </para>
    ///     <para>
    ///         Synchronizes the target order with individual notifications for small changes and one reset for
    ///         large reorders.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>本次同步累计访问的元素次数，供投影基准计量。</para>
    ///     <para>The number of element visits performed, used by projection benchmarks.</para>
    /// </returns>
    internal static int Synchronize(ObservableCollection<ConversationItemViewModel> current,
                                    IReadOnlyList<ConversationItemViewModel>        desired)
    {
        if (current.Count == 0)
        {
            foreach (var item in desired) current.Add(item);
            return desired.Count;
        }

        // 大规模重排使用一次通知，避免逐次移动和维护索引造成二次增长。
        if (current is ConversationCollection bulk && current.Count >= 64 && desired.Count >= 64)
        {
            var differences = 0;
            for (var index = 0; index < Math.Min(current.Count, desired.Count); index++)
                if (!ReferenceEquals(current[index], desired[index])) differences++;
            if (differences >= 64)
            {
                bulk.ReplaceAll(desired);
                return current.Count + desired.Count;
            }
        }

        var desiredItems = new HashSet<ConversationItemViewModel>(desired);
        var positions    = new Dictionary<ConversationItemViewModel, int>(current.Count);
        for (var index = 0; index < current.Count; index++) positions[current[index]] = index;

        var visited = desired.Count + current.Count;
        for (var index = 0; index < desired.Count; index++)
        {
            var item = desired[index];
            visited++;
            if (index < current.Count && ReferenceEquals(current[index], item)) continue;

            if (positions.TryGetValue(item, out var existing))
            {
                current.Move(existing, index);
                // Move 只平移一个区间，同步区间内的映射即可保持索引有效。
                visited += Reindex(positions, current, Math.Min(existing, index), Math.Max(existing, index));
                continue;
            }

            if (index < current.Count && !desiredItems.Contains(current[index]))
            {
                positions.Remove(current[index]);
                current[index] = item;
                positions[item] = index;
                continue;
            }

            current.Insert(index, item);
            positions[item] = index;
            visited += Reindex(positions, current, index + 1, current.Count - 1);
        }

        while (current.Count > desired.Count)
        {
            positions.Remove(current[^1]);
            current.RemoveAt(current.Count - 1);
        }

        return visited;
    }

    /// <summary>
    ///     <para>区间内元素位置变化后同步索引映射，返回访问次数。</para>
    ///     <para>Re-indexes the given range after a positional change and returns the visits performed.</para>
    /// </summary>
    private static int Reindex(Dictionary<ConversationItemViewModel, int> positions,
                               ObservableCollection<ConversationItemViewModel> current, int from, int to)
    {
        if (from > to) return 0;

        for (var index = from; index <= to; index++) positions[current[index]] = index;
        return to - from + 1;
    }
}

internal sealed class ConversationCollection : ObservableCollection<ConversationItemViewModel>
{
    internal ConversationCollection() { }

    internal ConversationCollection(IEnumerable<ConversationItemViewModel> items) : base(items) { }

    internal void RemoveRows(int index, int count)
    {
        CheckReentrancy();
        var rows = (List<ConversationItemViewModel>)Items;
        var removed = rows.GetRange(index, count);
        rows.RemoveRange(index, count);
        NotifyRows(NotifyCollectionChangedAction.Remove, removed, index);
    }

    internal void InsertRows(int index, IReadOnlyList<ConversationItemViewModel> source, int start, int count)
    {
        CheckReentrancy();
        var added = new ConversationItemViewModel[count];
        for (var i = 0; i < count; i++) added[i] = source[start + i];
        ((List<ConversationItemViewModel>)Items).InsertRange(index, added);
        NotifyRows(NotifyCollectionChangedAction.Add, added, index);
    }

    private void NotifyRows(NotifyCollectionChangedAction action, System.Collections.IList rows, int index)
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(action, rows, index));
    }

    internal void ReplaceAll(IReadOnlyList<ConversationItemViewModel> desired)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in desired) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
