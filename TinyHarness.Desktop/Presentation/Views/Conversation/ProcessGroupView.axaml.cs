using Avalonia.Controls;
using Avalonia.VisualTree;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views.Conversation;

public partial class ProcessGroupView : UserControl
{
    private ProcessGroupItemViewModel? _observed;

    public ProcessGroupView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Observe(DataContext as ProcessGroupItemViewModel);
        DetachedFromVisualTree += (_, _) => Observe(null);
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree()) Observe(DataContext as ProcessGroupItemViewModel);
        };
    }

    private void Observe(ProcessGroupItemViewModel? group)
    {
        if (_observed is not null) _observed.MeasuringWindow -= MeasureWindow;
        _observed = group;
        if (group is not null) group.MeasuringWindow += MeasureWindow;
    }

    /// <summary>
    ///     <para>在批次替换前读取已布局的行高。共享段头仅在整段被移出时占位。</para>
    ///     <para>Samples arranged rows before replacement. A shared header is reserved only when its entire segment leaves.</para>
    /// </summary>
    private void MeasureWindow(bool evictLater)
    {
        if (_observed is not { } group) return;
        var list = this.GetVisualDescendants().OfType<ItemsControl>()
                       .FirstOrDefault(c => ReferenceEquals(c.ItemsSource, group.SegmentedItems));
        if (list?.ItemsPanelRoot is not { } panel) return;
        foreach (var row in panel.Children)
        {
            if (row.DataContext is MessageItemViewModel message)
                group.MeasureRow(message, row.Bounds.Height);
            if (row.DataContext is not ProcessSegmentItemViewModel { Items.Count: > 0 } segment) continue;

            var remaining = row.Bounds.Height;
            if (segment.IsExpanded && segment.HasMultipleItems)
            {
                var nested = row.GetVisualDescendants().OfType<ItemsControl>()
                                .FirstOrDefault(c => ReferenceEquals(c.ItemsSource, segment.Items));
                if (nested?.ItemsPanelRoot is { } children)
                    foreach (var child in children.Children)
                    {
                        if (child.DataContext is not ConversationItemViewModel item) continue;
                        group.MeasureRow(item, child.Bounds.Height);
                        remaining -= child.Bounds.Height;
                    }
            }
            group.MeasureRow(evictLater ? segment.Items[0] : segment.Items[^1], remaining);
        }
    }
}
