using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views;

/// <summary>
///     <para>手动检查更新窗口内面板视图：每个新模型实例挂载时启动一次检查，支持返回上一级或关闭。</para>
///     <para>
///         In-window manual update-check panel view: starts one check per new model instance when loaded and supports
///         navigating back or closing.
///     </para>
/// </summary>
public partial class UpdatePanelView : UserControl
{
    private UpdateDialogViewModel? _startedModel;

    public UpdatePanelView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    internal event EventHandler? BackRequested;
    internal event EventHandler? CloseRequested;

    internal bool ShowBackButton
    {
        get => BackButton.IsVisible;
        set => BackButton.IsVisible = value;
    }

    private UpdateDialogViewModel? Model => DataContext as UpdateDialogViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (Model is null)
        {
            _startedModel = null;
            return;
        }

        if (IsLoaded) StartCheckIfNeeded();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e) => StartCheckIfNeeded();

    private void StartCheckIfNeeded()
    {
        if (Model is not { } model || ReferenceEquals(_startedModel, model)) return;
        _startedModel = model;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(Model, model)) _ = model.CheckAsync();
        }, DispatcherPriority.Input);
    }

    private void OnBackClick(object? sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
