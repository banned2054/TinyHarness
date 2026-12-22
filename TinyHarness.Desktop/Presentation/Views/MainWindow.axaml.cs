using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.Services;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views;

public sealed partial class MainWindow : Window
{
    // 侧栏拖拽常量：宽度上限 = min(480, 可用宽 - 右栏最小 560)；
    // splitter 布局列宽 0，命中区悬跨分界线、不占布局宽度。
    private const    double               SidebarMinWidth     = 240;
    private const    double               SidebarMaxWidth     = 480;
    private const    double               SidebarDefaultWidth = 280;
    private const    double               ContentMinWidth     = 560;
    private readonly DesktopCloseWorkflow _closeWorkflow;

    private readonly MainWindowViewModel _model;
    private          bool                _allowClose;

    public MainWindow() : this(new MainWindowViewModel())
    {
    }

    public MainWindow(MainWindowViewModel model)
    {
        InitializeComponent();
        _model = model;
        _closeWorkflow = new DesktopCloseWorkflow(async () =>
        {
            await _model.DisposeAsync();
            DesktopLifecycleDiagnostics.Record("window-cleanup-completed");
        }, ConfirmExitAsync, Exit);
        DataContext             =  model;
        Closing                 += OnClosing;
        Closed                  += OnWindowClosed;
        ContentGrid.SizeChanged += OnContentGridSizeChanged;
        SidebarSplitter.DragCompleted += OnSidebarSplitterDragCompleted;
        TitleBar.Attach(this);
        _model.CopyTextHandler = CopyToClipboardAsync;
        _model.PropertyChanged += OnModelPropertyChanged;
        ApplySidebarCollapsedState();
        RestoreSidebarWidthFromPreferences();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        ContentGrid.SizeChanged       -= OnContentGridSizeChanged;
        SidebarSplitter.DragCompleted -= OnSidebarSplitterDragCompleted;
        _model.PropertyChanged        -= OnModelPropertyChanged;
        _model.CopyTextHandler        =  null;
    }

    private async Task CopyToClipboardAsync(string text)
    {
        if (Clipboard is not { } clipboard)
            throw new InvalidOperationException("无法访问系统剪贴板。");
        await clipboard.SetTextAsync(text);
    }

    // Avalonia 不为 ColumnDefinition 的 x:Name 生成字段，按位置取列。
    private ColumnDefinition SidebarColumn => ContentGrid.ColumnDefinitions[0];

    private async void PreviewApprovalImage(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control { DataContext: DesktopImageApprovalPreview image } anchor ||
            _model.SelectedSession is not { } session ||
            session.ApprovalId is not { } approvalId ||
            !IsCurrent())
            return;

        using var lifetime = new CancellationTokenSource();
        _model.PropertyChanged += OnApprovalContextChanged;
        session.PropertyChanged += OnApprovalContextChanged;
        anchor.DetachedFromVisualTree += OnAnchorDetached;
        try
        {
            await ComposerView.ShowPreviewAsync(anchor, image.Label, image.Bytes.ToArray(), lifetime.Token, IsCurrent);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!lifetime.IsCancellationRequested && IsCurrent()) session.ReportPreviewFailure(approvalId, exception);
        }
        finally
        {
            _model.PropertyChanged -= OnApprovalContextChanged;
            session.PropertyChanged -= OnApprovalContextChanged;
            anchor.DetachedFromVisualTree -= OnAnchorDetached;
        }

        bool IsCurrent() =>
            ReferenceEquals(_model.SelectedSession, session) &&
            session.ApprovalId == approvalId &&
            ReferenceEquals(anchor.DataContext, image) &&
            session.ApprovalImages.Contains(image) && image.IsPending;

        void OnApprovalContextChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(MainWindowViewModel.SelectedSession) or nameof(SessionViewModel.ApprovalId) &&
                !IsCurrent())
                lifetime.Cancel();
        }

        void OnAnchorDetached(object? sender, VisualTreeAttachmentEventArgs args) => lifetime.Cancel();
    }

    private async void BrowseFolder(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control { DataContext: SessionViewModel session } || !session.CanChooseWorkspace) return;
        // 入口可能位于空白页目标菜单内：先收起弹层再打开系统目录选择。
        session.IsWorkspaceMenuOpen = false;
        try
        {
            var folders =
                await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { AllowMultiple = false });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path && session.CanChooseWorkspace &&
                ReferenceEquals(_model.SelectedSession, session)) await _model.OpenProjectAsync(path);
        }
        catch (Exception exception)
        {
            session.ShowError(exception);
        }
    }

    /// <summary>
    ///     <para>先等待协调层完成关闭，再退出桌面消息循环，保证后台回调仍可被 UI 接收。</para>
    ///     <para>
    ///         Awaits coordinator shutdown before exiting the desktop event loop so background callbacks can still reach the
    ///         UI.
    ///     </para>
    /// </summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        DesktopLifecycleDiagnostics.Record("window-close-requested");
        // 仅禁用主体业务区：关闭清理一旦开始（_closing=true），部分资源可能已被释放，
        // 若清理失败且用户选择暂不退出，保持主体禁用但仍保留标题栏关闭按钮及窗口关闭入口。
        BodyGrid.IsEnabled = false;
        try
        {
            await _closeWorkflow.RequestCloseAsync();
        }
        catch (Exception exception)
        {
            DesktopLifecycleDiagnostics.Record("window-close-prompt-failed", exception);
            _model.Notice = "退出确认未完成，请再次关闭窗口。";
        }
    }

    /// <summary>
    ///     <para>清理尝试结束后询问是否仍然退出；默认选择保留窗口，异常详情仅进入诊断。</para>
    ///     <para>
    ///         Asks whether to exit after cleanup attempts finish; defaults to retaining the window and sends exception
    ///         details only to diagnostics.
    ///     </para>
    /// </summary>
    private Task<bool> ConfirmExitAsync(Exception exception)
    {
        DesktopLifecycleDiagnostics.Record("window-cleanup-failed", exception);
        _model.Notice = "关闭清理异常，可能有内容未保存。再次关闭窗口可重新确认退出。";
        var dialog = new Window
        {
            Title                 = "关闭清理异常",
            Width                 = 460,
            SizeToContent         = SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var stay  = new Button { Content = "暂不退出", IsCancel = true, IsDefault = true };
        var leave = new Button { Content = "仍然退出" };
        stay.Click  += (_, _) => dialog.Close(false);
        leave.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel
        {
            Margin  = new Thickness(24),
            Spacing = 20,
            Children =
            {
                new TextBlock
                {
                    Text         = "关闭清理异常，可能有内容未保存，是否仍然退出？\n\n暂不退出后，应用将保持关闭状态；再次关闭窗口可重新确认。",
                    TextWrapping = TextWrapping.Wrap
                },
                new StackPanel
                {
                    Orientation         = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing             = 12,
                    Children            = { stay, leave }
                }
            }
        };
        return dialog.ShowDialog<bool>(this);
    }

    private void Exit()
    {
        _allowClose = true;
        DesktopLifecycleDiagnostics.Record("window-exit-approved");
        if (App.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
        else Close();
    }

    /// <summary>窗口尺寸变化后重新 clamp 左栏宽度。</summary>
    private void OnContentGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ClampSidebarWidth();
    }

    /// <summary>
    ///     <para>模型属性变化时同步侧栏折叠布局、宽度偏好与焦点。</para>
    ///     <para>Synchronizes sidebar collapse layout, width preference and focus when model properties change.</para>
    /// </summary>
    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainWindowViewModel.IsSidebarCollapsed))
        {
            ApplySidebarCollapsedState();
            return;
        }

        if (args.PropertyName == nameof(MainWindowViewModel.PreferredSidebarWidth))
        {
            ClampSidebarWidth();
            return;
        }

        if (args.PropertyName == nameof(MainWindowViewModel.SidebarPreferencesReady))
        {
            ApplySidebarCollapsedState();
        }
    }

    /// <summary>
    ///     <para>按当前折叠状态切换侧栏列、分隔条与画布圆角；折叠时关闭侧栏内弹出菜单并移走焦点。</para>
    ///     <para>
    ///         Applies sidebar visibility, splitter visibility and canvas corners; collapsing also closes
    ///         sidebar-anchored popups and moves focus away from the sidebar.
    ///     </para>
    /// </summary>
    private void ApplySidebarCollapsedState()
    {
        var collapsed = _model.IsSidebarCollapsed;
        Sidebar.IsVisible = !collapsed;
        SidebarSplitter.IsVisible = !collapsed;
        ChatCanvas.CornerRadius = collapsed ? new CornerRadius(0) : new CornerRadius(8, 0, 0, 0);
        ChatCanvas.BorderThickness = collapsed ? new Thickness(0, 1, 0, 0) : new Thickness(1, 1, 0, 0);
        ClampSidebarWidth();

        if (!collapsed)
        {
            // 展开后保持原侧栏内部状态，不强制改变选择或滚动位置。
            return;
        }

        // 折叠时关闭依赖侧栏定位的弹出菜单，避免弹层悬空在新布局之外。
        _model.IsSidebarSettingsMenuOpen = false;
        foreach (var project in _model.Projects) project.IsActionsMenuOpen = false;
        foreach (var session in _model.Sessions) session.IsActionsMenuOpen = false;
        CloseSessionPopups();
        // 焦点原本在侧栏内（或焦点在已关闭的弹层内）时，交还标题栏折叠按钮以保留键盘可达性。
        if (IsFocusWithinSidebar()) TitleBar.FocusToggleSidebarButton();
    }

    /// <summary>
    ///     <para>
    ///         折叠时关闭锚定在会话区域左侧的弹出菜单（模型、工作区、权限）与侧栏项目/会话删除弹窗；
    ///         这些弹层在侧栏宽度归零后位置会随之悬空。
    ///     </para>
    ///     <para>
    ///         Closes popups anchored near the left of the session area (model, workspace, permission) and sidebar
    ///         project/session deletion dialogs when collapsing; their positions drift once the sidebar width is zero.
    ///     </para>
    /// </summary>
    private void CloseSessionPopups()
    {
        if (_model.SelectedSession is { } session)
        {
            session.IsModelMenuOpen      = false;
            session.IsWorkspaceMenuOpen  = false;
            session.IsPermissionMenuOpen = false;
        }

        if (_model.IsSessionDeletionOpen) _model.CancelSessionDeletionCommand.Execute(null);
        if (_model.IsProjectDeletionOpen) _model.CancelProjectDeletionCommand.Execute(null);
        if (_model.IsProjectRenameOpen) _model.CancelProjectRenameCommand.Execute(null);
    }

    /// <summary>
    ///     <para>判断键盘焦点是否位于侧栏子树内。</para>
    ///     <para>Determines whether keyboard focus currently sits inside the sidebar subtree.</para>
    /// </summary>
    private bool IsFocusWithinSidebar()
    {
        var focused = FocusManager?.GetFocusedElement();
        if (focused is not Visual visual) return false;
        for (var current = visual; current is not null; current = current.GetVisualParent())
            if (ReferenceEquals(current, Sidebar))
                return true;
        return false;
    }

    /// <summary>
    ///     <para>用户完成一次侧栏宽度拖拽后，把实际宽度写回偏好；自动布局变化不会写入。</para>
    ///     <para>
    ///         Writes the final width back to the user preference once a sidebar drag completes; automatic
    ///         layout changes never write.
    /// </para>
    /// </summary>
    private void OnSidebarSplitterDragCompleted(object? sender, VectorEventArgs args)
    {
        if (_model.IsSidebarCollapsed) return;
        if (!SidebarColumn.Width.IsAbsolute) return;
        _model.SetPreferredSidebarWidth(SidebarColumn.Width.Value);
    }

    /// <summary>
    ///     <para>加载偏好完成后按首选宽度恢复侧栏列；偏好宽度受当前窗口可用宽度约束。</para>
    ///     <para>
    ///         Restores the sidebar column to the preferred width after preferences load; the preferred width
    ///         stays constrained by the current window's available width.
    ///     </para>
    /// </summary>
    private void RestoreSidebarWidthFromPreferences()
    {
        // 构造阶段偏好通常尚未加载，先按默认宽度应用；偏好加载完成由 SidebarPreferencesReady 变化再次同步。
        ApplySidebarColumnWidth();
    }

    /// <summary>
    ///     <para>按用户偏好（或默认宽度）设置侧栏列宽并重新按窗口约束 clamp；折叠时不改列宽。</para>
    ///     <para>
    ///         Sets the column to the user preference (or default width) and re-clamps to the window;
    ///         the column is untouched while collapsed.
    ///     </para>
    /// </summary>
    private void ApplySidebarColumnWidth()
    {
        if (_model.IsSidebarCollapsed) return;
        ClampSidebarWidth();
    }

    /// <summary>
    ///     <para>
    ///         处理窗口级快捷键：未消费的 Esc 在标题栏获得焦点时兜底关闭或返回面板；
    ///         Ctrl+B 切换侧栏，面板打开时阻止背景快捷键触发。
    ///     </para>
    ///     <para>
    ///         Handles window-level shortcuts: unhandled Escape closes or navigates back from the active panel when
    ///         focus is on the title bar; Ctrl+B toggles the sidebar when no in-window panel is open.
    ///     </para>
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.Escape && _model.IsOverlayOpen && !_model.IsHelpMenuOpen)
        {
            if (OverlayHost.TryHandleEscape()) e.Handled = true;
            return;
        }

        if (e.Key != Key.B || e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Meta)) return;
        if (_model.IsOverlayOpen || !_model.IsSidebarToggleEnabled) return;
        e.Handled = true;
        _model.ToggleSidebarCommand.Execute(null);
    }

    /// <summary>
    ///     <para>
    ///         左栏实际宽度始终由用户偏好宽度（未拖动过时为默认 280）在当前窗口约束下 clamp 到
    ///         [240, min(480, 可用宽-560)] 得出，而不是沿用上一次可能被自动收窄的列宽；上限同步写入列与
    ///         侧栏内容的 MaxWidth，让 GridSplitter 拖拽在右栏最小宽 560 之前停下。折叠期间列宽固定为 0。
    ///     </para>
    ///     <para>
    ///         The actual sidebar width is always derived from the user's preferred width (default 280) clamped to
    ///         [240, min(480, available-560)] under the current window, never carried over from a previously
    ///         auto-narrowed column; the limit also goes to the sidebar surface so dragging stops before the 560px
    ///         minimum of the content column. While collapsed the column stays at 0.
    ///     </para>
    /// </summary>
    private void ClampSidebarWidth()
    {
        if (_model.IsSidebarCollapsed)
        {
            SidebarColumn.MinWidth = 0;
            SidebarColumn.MaxWidth = 0;
            SidebarColumn.Width    = new GridLength(0, GridUnitType.Pixel);
            return;
        }

        SidebarColumn.MinWidth = SidebarMinWidth;
        var preferred = _model.PreferredSidebarWidth ?? SidebarDefaultWidth;
        var available = ContentGrid.Bounds.Width;
        if (available <= 0)
        {
            // 布局前没有可用宽度：先写入偏好宽度，等首次布局后再按窗口约束 clamp。
            SidebarColumn.Width = new GridLength(preferred, GridUnitType.Pixel);
            return;
        }

        var upper = Math.Max(SidebarMinWidth, Math.Min(SidebarMaxWidth, available - ContentMinWidth));
        SidebarColumn.MaxWidth = upper;
        Sidebar.SetSurfaceMaxWidth(upper);
        SidebarColumn.Width = new GridLength(Math.Clamp(preferred, SidebarMinWidth, upper), GridUnitType.Pixel);
    }
}
