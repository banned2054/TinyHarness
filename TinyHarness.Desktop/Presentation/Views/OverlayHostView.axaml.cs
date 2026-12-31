using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views;

/// <summary>
///     <para>
///         统一窗口内面板宿主：承担单层遮罩、滚轮拦截、尺寸钳制、焦点保存与恢复、
///         Esc 优先返回上一级以及五个业务面板的切换协调。
///     </para>
///     <para>
///         Unified in-window overlay host: owns the single mask, wheel interception, size clamping, focus save and
///         restore, Escape back-first handling, and coordination across the five business panels.
///     </para>
/// </summary>
public sealed partial class OverlayHostView : UserControl
{
    private const    double                     PanelMargin    = 48;
    private const    double                     MinClampedSize = 240;
    private          MainWindowViewModel?       _model;
    private          WeakReference<IInputElement>? _previousFocus;
    private          int                        _focusVersion;
    private          bool                       _wasOpen;

    public OverlayHostView()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
        Unloaded    += OnUnloaded;

        AboutPanel.CloseRequested             += OnPanelCloseRequested;
        AboutPanel.ThirdPartyNoticesRequested += OnAboutThirdPartyNoticesRequested;
        AboutPanel.CheckUpdatesRequested      += OnAboutCheckUpdatesRequested;

        LicensesPanel.BackRequested  += OnPanelBackRequested;
        LicensesPanel.CloseRequested += OnPanelCloseRequested;

        UpdatePanel.BackRequested  += OnPanelBackRequested;
        UpdatePanel.CloseRequested += OnPanelCloseRequested;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null) _model.PropertyChanged -= OnModelPropertyChanged;
        _model = DataContext as MainWindowViewModel;
        if (_model is not null)
        {
            _model.PropertyChanged += OnModelPropertyChanged;
            SyncBackButtons();
            _wasOpen = _model.IsOverlayOpen;
        }
        else
        {
            _wasOpen = false;
        }
    }

    private void OnUnloaded(object? sender, EventArgs e)
    {
        if (_model is not null) _model.PropertyChanged -= OnModelPropertyChanged;
        _previousFocus = null;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_model is null) return;
        if (e.PropertyName is nameof(MainWindowViewModel.HasOverlayReturn) or
                              nameof(MainWindowViewModel.OverlayReturnTarget))
        {
            SyncBackButtons();
        }

        if (e.PropertyName != nameof(MainWindowViewModel.ActiveOverlay)) return;

        SyncBackButtons();
        var isOpen = _model.IsOverlayOpen;
        if (isOpen && !_wasOpen)
        {
            CapturePreviousFocus();
            FocusActivePanel();
        }
        else if (isOpen)
        {
            FocusActivePanel();
        }
        else if (_wasOpen)
        {
            RestorePreviousFocus();
        }

        _wasOpen = isOpen;
    }

    private void SyncBackButtons()
    {
        var showBack = _model?.HasOverlayReturn == true;
        LicensesPanel.ShowBackButton = showBack;
        UpdatePanel.ShowBackButton   = showBack;
    }

    private void CapturePreviousFocus()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is { } focused)
            _previousFocus = new WeakReference<IInputElement>(focused);
        else
            _previousFocus = null;
    }

    private void FocusActivePanel()
    {
        if (_model is null) return;
        var targetKind = _model.ActiveOverlay;
        var target = targetKind switch
        {
            OverlayKind.Settings => (Control)SettingsPanel,
            OverlayKind.About    => AboutFrame,
            OverlayKind.Licenses => LicensesFrame,
            OverlayKind.Update   => UpdateFrame,
            OverlayKind.Migration => MigrationFrame,
            _                    => null
        };
        if (target is null) return;
        var version = ++_focusVersion;
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _focusVersion || _model?.ActiveOverlay != targetKind || !IsEffectivelyVisible) return;
            target.Focus();
        }, DispatcherPriority.Input);
    }

    private void RestorePreviousFocus()
    {
        var version = ++_focusVersion;
        if (_previousFocus is null) return;
        var reference = _previousFocus;
        _previousFocus = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _focusVersion || _model?.IsOverlayOpen == true) return;
            if (reference.TryGetTarget(out var element) &&
                element is Control control &&
                control.IsAttachedToVisualTree() &&
                control.IsEffectivelyVisible &&
                control.IsEffectivelyEnabled)
            {
                control.Focus();
            }
        }, DispatcherPriority.Input);
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var maxWidth  = Math.Max(MinClampedSize, e.NewSize.Width  - PanelMargin);
        var maxHeight = Math.Max(MinClampedSize, e.NewSize.Height - PanelMargin);
        SettingsFrame.MaxWidth  = maxWidth;
        SettingsFrame.MaxHeight = maxHeight;
        AboutFrame.MaxWidth     = maxWidth;
        AboutFrame.MaxHeight    = maxHeight;
        LicensesFrame.MaxWidth  = maxWidth;
        LicensesFrame.MaxHeight = maxHeight;
        UpdateFrame.MaxWidth    = maxWidth;
        UpdateFrame.MaxHeight   = maxHeight;
        MigrationFrame.MaxWidth  = maxWidth;
        MigrationFrame.MaxHeight = maxHeight;
    }

    private void OnMaskPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        _model?.CloseOverlay();
    }

    private void OnMaskPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        // 阻止滚轮穿透遮罩驱动背景会话滚动。
        e.Handled = true;
    }

    /// <summary>
    ///     <para>尝试按当前面板规则处理 Esc（优先返回上一级，无上一级时关闭）；供宿主兜底调用。</para>
    ///     <para>
    ///         Attempts to handle Escape under the active panel rules (back first, otherwise close); also used as a
    ///         fallback when focus sits outside the overlay host.
    ///     </para>
    /// </summary>
    internal bool TryHandleEscape()
    {
        if (_model is not { IsOverlayOpen: true } model) return false;
        if (model.ActiveOverlay == OverlayKind.Settings)
        {
            if (model.Settings.Catalog.IsDeleteConfirmationOpen)
                model.Settings.Catalog.CancelDeleteConfirmationCommand.Execute(null);
            else
                model.Settings.DismissCommand.Execute(null);
            return true;
        }

        if (model.HasOverlayReturn)
            model.GoBackOverlay();
        else
            model.CloseOverlay();
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        if (TryHandleEscape()) e.Handled = true;
    }

    private void OnPanelBackRequested(object? sender, EventArgs e) => _model?.GoBackOverlay();

    private void OnPanelCloseRequested(object? sender, EventArgs e) => _model?.CloseOverlay();

    private void OnAboutThirdPartyNoticesRequested(object? sender, EventArgs e) =>
        _model?.NavigateFromAboutToLicensesCommand.Execute(null);

    private void OnAboutCheckUpdatesRequested(object? sender, EventArgs e) =>
        _model?.NavigateFromAboutToUpdateCommand.Execute(null);
}
