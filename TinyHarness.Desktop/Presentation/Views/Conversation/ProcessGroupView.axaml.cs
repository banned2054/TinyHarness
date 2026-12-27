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
        this.GetVisualDescendants().OfType<ProcessRowsPresenter>().FirstOrDefault()?.MeasureWindow(evictLater);
    }
}
