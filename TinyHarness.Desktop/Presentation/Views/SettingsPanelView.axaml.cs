using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using System.ComponentModel;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views;

/// <summary>
///     <para>
///         设置面板视图的界面行为：子面板（模型选择与删除确认）遮罩点击关闭与焦点管理。
///         外层遮罩、居中外框、尺寸钳制与面板级 Esc 由 <see cref="OverlayHostView" /> 承担。
///     </para>
///     <para>
///         Presentation behavior of the settings panel: mask dismissal and focus management for its child dialogs.
///         The outer mask, centered frame, size clamping, and panel-level Escape are owned by
///         <see cref="OverlayHostView" />.
///     </para>
/// </summary>
public partial class SettingsPanelView : UserControl
{
    private CatalogSettingsViewModel? _catalog;

    public SettingsPanelView()
    {
        InitializeComponent();
    }

    /// <summary>
    ///     <para>跟随目录弹层状态，在打开时聚焦搜索框，关闭后恢复设置面板的键盘导航。</para>
    ///     <para>
    ///         Follows catalog dialog state, focusing search when opened
    ///         and restoring settings keyboard navigation when closed.
    ///     </para>
    /// </summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_catalog is not null) _catalog.PropertyChanged -= OnCatalogPropertyChanged;
        _catalog = (DataContext as SettingsPanelViewModel)?.Catalog;
        if (_catalog is not null) _catalog.PropertyChanged += OnCatalogPropertyChanged;
    }

    private void OnCatalogPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CatalogSettingsViewModel.IsModelPickerOpen))
            Dispatcher.UIThread.Post(() =>
            {
                if (_catalog?.IsModelPickerOpen == true) ModelDiscoveryDialog.FocusSearch();
                else if (IsEffectivelyVisible) PanelRoot.Focus();
            }, DispatcherPriority.Input);
        if (e.PropertyName == nameof(CatalogSettingsViewModel.IsDeleteConfirmationOpen))
            Dispatcher.UIThread.Post(() =>
            {
                if (_catalog?.IsDeleteConfirmationOpen == true) DeleteCancelButton.Focus();
                else if (IsEffectivelyVisible) PanelRoot.Focus();
            }, DispatcherPriority.Input);
    }

    /// <summary>
    ///     <para>覆盖层由宿主以 IsVisible 开合：变为可见后聚焦面板根，让 Esc 与键盘导航立即可用。</para>
    ///     <para>Focuses the panel when its visibility changes so Escape and keyboard navigation are available.</para>
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsVisibleProperty && e.NewValue is true)
            Dispatcher.UIThread.Post(() =>
            {
                if (IsVisible && IsEffectivelyVisible) PanelRoot.Focus();
            }, DispatcherPriority.Input);
    }

    /// <summary>
    ///     <para>删除确认框的遮罩点击取消；点击消息框本身不会关闭。</para>
    ///     <para>Clicks on the deletion confirmation mask cancel it; clicks inside the message box do not.</para>
    /// </summary>
    private void OnDeleteConfirmationMaskPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;

        e.Handled = true;
        if (DataContext is SettingsPanelViewModel viewModel)
            viewModel.Catalog.CancelDeleteConfirmationCommand.Execute(null);
    }

    /// <summary>
    ///     <para>遮罩左键点击优先关闭模型选择；没有子面板时关闭设置。</para>
    ///     <para>Left clicks on a mask dismiss model selection first, or settings when no child dialog is open.</para>
    /// </summary>
    private void OnMaskPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;

        e.Handled = true;
        if (DataContext is SettingsPanelViewModel viewModel) viewModel.DismissCommand.Execute(null);
    }
}
