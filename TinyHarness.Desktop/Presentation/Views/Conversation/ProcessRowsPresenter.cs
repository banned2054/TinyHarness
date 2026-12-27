using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using System.Collections.Specialized;
using System.ComponentModel;
using TinyHarness.Desktop.Presentation.Views.Tooling;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views.Conversation;

/// <summary>
///     <para>在正文窗口内挂载视口及前后各一屏，未挂载行只贡献高度。</para>
///     <para>Mounts the viewport and one screen on either side within resident history. Other rows contribute height only.</para>
/// </summary>
internal sealed class ProcessRowsPresenter : StackPanel
{
    private (int Start, int End, int Version) _range;
    private (int Created, int Removed, int Renderers, int Builders) _snapshot;
    private readonly Border _before = new() { IsHitTestVisible = false };
    private readonly Border _after = new() { IsHitTestVisible = false };
    private readonly List<Row> _rows = [];
    private readonly List<ProcessSegmentItemViewModel> _segments = [];
    private const int HeightCapacity = 800;
    private readonly Dictionary<string, (double Height, int Index, int Version)> _heights = [];
    private readonly Dictionary<Row, Control> _mounted = [];
    private ProcessGroupItemViewModel? _group;
    private ScrollViewer? _host;
    private (double Width, double Scale, int Version) _layout;
    private int _layoutVersion;
    private int _version;
    private bool _dirty;

    private sealed record Row(string Key, ConversationItemViewModel Item, ProcessSegmentItemViewModel? Parent)
    {
        internal double Estimate => Item is MessageItemViewModel { HasProcessBody: true } ? 64 : 32;
    }

    internal int Created { get; private set; }
    internal int Removed { get; private set; }
    internal double MeasurementDelta { get; private set; }
    internal int Mounted => _mounted.Count;
    internal int CachedHeightCount => _heights.Count;

    public ProcessRowsPresenter()
    {
        Children.Add(_before);
        Children.Add(_after);
        AttachedToVisualTree += (_, _) =>
        {
            _host = this.FindAncestorOfType<ScrollViewer>();
            Observe(DataContext as ProcessGroupItemViewModel);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _host = null;
            Observe(null);
        };
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree()) Observe(DataContext as ProcessGroupItemViewModel);
        };
        LayoutUpdated += (_, _) => UpdateWindow();
    }

    private void Observe(ProcessGroupItemViewModel? group)
    {
        if (_group == group) return;
        if (_group is not null) _group.SegmentedItems.CollectionChanged -= Changed;
        Unsubscribe();
        _rows.Clear();
        _heights.Clear();
        Removed += Mounted;
        _mounted.Clear();
        Children.RemoveRange(1, Children.Count - 2);
        TraceWindow();
        _group = group;
        if (group is not null) group.SegmentedItems.CollectionChanged += Changed;
        MarkDirty();
    }

    private void Unsubscribe()
    {
        foreach (var segment in _segments)
        {
            segment.Items.CollectionChanged -= Changed;
            segment.PropertyChanged -= ExpansionChanged;
        }
        _segments.Clear();
    }

    private void Changed(object? sender, NotifyCollectionChangedEventArgs e) => MarkDirty();

    private void ExpansionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ProcessSegmentItemViewModel.IsExpanded)) return;
        _layoutVersion++;
        MarkDirty();
    }

    private void MarkDirty()
    {
        _dirty = true;
        InvalidateMeasure();
    }

    private void Project(ProcessGroupItemViewModel group)
    {
        _dirty = false;
        _version++;
        Unsubscribe();
        _rows.Clear();
        foreach (var item in group.SegmentedItems)
        {
            _rows.Add(new Row(BottomFollowScrollViewer.StableAnchorKey(item)!, item, null));
            if (item is not ProcessSegmentItemViewModel segment) continue;
            _segments.Add(segment);
            segment.Items.CollectionChanged += Changed;
            segment.PropertyChanged += ExpansionChanged;
            if (!segment.HasMultipleItems || !segment.IsExpanded) continue;
            foreach (var child in segment.Items)
                _rows.Add(new Row(BottomFollowScrollViewer.StableAnchorKey(child)!, child, segment));
        }
        for (var i = 0; i < _rows.Count; i++)
        {
            var key = _rows[i].Key;
            if (_heights.TryGetValue(key, out var entry)) _heights[key] = (entry.Height, i, _version);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_dirty && _group is not null)
        {
            Project(_group);
            if (_host is not null && Mounted == 0)
            {
                _before.Height = 0;
                _after.Height = _rows.Sum(HeightOf);
            }
            else UpdateWindow();
        }
        return base.MeasureOverride(availableSize);
    }

    private double HeightOf(Row row) => _heights.TryGetValue(row.Key, out var entry) ? entry.Height : row.Estimate;

    /// <summary>
    ///     <para>写入前优先淘汰已离开正文窗口的键，其次淘汰距挂载区中心最远的测量。</para>
    ///     <para>Before insertion, evicts a nonresident key first, then the measurement farthest from the mounted center.</para>
    /// </summary>
    private void MeasureRow(Row row, int index, double height)
    {
        if (_heights.Count >= HeightCapacity && !_heights.ContainsKey(row.Key))
        {
            var center = (_range.Start + _range.End) / 2;
            var farthest = Math.Abs(index - center);
            string? victim = null;
            foreach (var (key, entry) in _heights)
            {
                if (entry.Version != _version)
                {
                    victim = key;
                    break;
                }
                var distance = Math.Abs(entry.Index - center);
                if (distance <= farthest) continue;
                farthest = distance;
                victim = key;
            }
            if (victim is null) return;
            _heights.Remove(victim);
        }
        MeasurementDelta += height - HeightOf(row);
        _heights[row.Key] = (height, index, _version);
    }

    internal void MeasureWindow(bool evictLater)
    {
        foreach (var row in _rows)
        {
            var item = row.Item is ProcessSegmentItemViewModel { Items.Count: > 0 } segment
                ? evictLater ? segment.Items[0] : segment.Items[^1]
                : row.Item;
            _group?.MeasureRow(item, HeightOf(row));
        }
    }

    internal bool ContainsRow(string key) => _rows.Any(row => row.Key == key);

    private void UpdateWindow()
    {
        if (_group is null) return;
        if (_dirty) return;
        var layout = (Bounds.Width, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1, _layoutVersion);
        if (_layout != layout)
        {
            _layout = layout;
            _heights.Clear();
        }
        if (_range.Version == _version)
        {
            for (var i = _range.Start; i < _range.End; i++)
            {
                var row = _rows[i];
                var control = _mounted[row];
                if (control.IsArrangeValid && control.Bounds.Height > 0)
                    MeasureRow(row, i, control.Bounds.Height);
            }
        }

        var screen = _host?.Viewport.Height ?? 768;
        if (screen <= 0) screen = 768;
        var y = _host is null ? 0 : -(this.TranslatePoint(default, _host)?.Y ?? 0);
        if (_host is BottomFollowScrollViewer viewer && viewer.ReadingPosition(_group.RunId) is { } anchor)
        {
            // 几何突变可能先把原行推出预实现区。按原目标选择窗口，交给唯一宿主校正偏移。
            var top = 0d;
            foreach (var row in _rows)
            {
                if (row.Key == anchor.Key)
                {
                    y = top - anchor.Y;
                    break;
                }
                top += HeightOf(row);
            }
        }
        var start = 0;
        var end = 0;
        var total = 0d;
        for (var i = 0; i < _rows.Count; i++)
        {
            if (total < y + 2 * screen) end = i + 1;
            total += HeightOf(_rows[i]);
            if (total <= y - screen) start = i + 1;
        }
        var before = 0d;
        var after = 0d;
        for (var i = 0; i < start; i++) before += HeightOf(_rows[i]);
        for (var i = end; i < _rows.Count; i++) after += HeightOf(_rows[i]);
        _before.Height = before;
        _after.Height = after;
        if (_range == (start, end, _version))
        {
            TraceWindow();
            return;
        }
        _range = (start, end, _version);
        var desired = _rows.GetRange(start, end - start);
        foreach (var row in _mounted.Keys.ToArray())
        {
            if (desired.Contains(row)) continue;
            Children.Remove(_mounted[row]);
            _mounted.Remove(row);
            Removed++;
        }
        var index = 1;
        foreach (var row in desired)
        {
            if (!_mounted.TryGetValue(row, out var control)) Children.Insert(index, Create(row));
            else if (Children[index] != control) Children.Move(Children.IndexOf(control), index);
            index++;
        }
        TraceWindow();
    }

    private void TraceWindow()
    {
        if (!HistoryTrace.Enabled || _group is null) return;
        var renderers = this.GetVisualDescendants().OfType<LiveMarkdown.Avalonia.MarkdownRenderer>().Count();
        var builders = _group.Items.OfType<MessageItemViewModel>().Count(message => message.HasMarkdownBuilder);
        if (_snapshot == (Created, Removed, renderers, builders)) return;
        _snapshot = (Created, Removed, renderers, builders);
        HistoryTrace.Record(new TraceEvent(TraceKind.VisualWindow, InstanceId: HistoryTrace.Instance(_group),
            Count: _group.Items.Count, Bytes: _group.ResidentBodyBytes, Mounted: Mounted,
            Headers: _mounted.Keys.Count(row => row.Item is ProcessSegmentItemViewModel { HasMultipleItems: true }),
            Renderers: renderers, Builders: builders, Created: Created, Removed: Removed,
            EarlierSpacer: _before.Height, LaterSpacer: _after.Height));
    }

    private static void ReleaseEstimate(object? sender, EventArgs args)
    {
        if (sender is not Control control ||
            !control.GetVisualDescendants().OfType<LiveMarkdown.Avalonia.MarkdownRenderer>().Any(r => r.Bounds.Height > 0)) return;
        control.LayoutUpdated -= ReleaseEstimate;
        control.MinHeight = 0;
    }

    private Control Create(Row row)
    {
        Control control = row.Item switch
        {
            ProcessSegmentItemViewModel => new ProcessSegmentView(),
            ToolActivityItemViewModel => new ToolActivityView(),
            _ => new MessageView()
        };
        // Markdown 初次排版前只有上下边距。保留上次测量，避免卸载后按空行反复扩缩窗口。
        if (row.Item is MessageItemViewModel { HasProcessBody: true })
        {
            control.MinHeight = HeightOf(row);
            control.LayoutUpdated += ReleaseEstimate;
        }
        control.DataContext = row.Item;
        if (row.Parent is not null) control.Margin = new Thickness(22, 0, 0, 0);
        _mounted.Add(row, control);
        Created++;
        return control;
    }
}
