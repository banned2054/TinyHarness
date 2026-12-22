using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views;

/// <summary>
///     <para>
///         一体化自绘标题栏的视图行为：侧栏折叠与新建对话按钮、帮助下拉菜单的打开/键盘焦点/关闭、
///         窗口控制按钮，以及最大化/还原图标同步；窗口级拖拽与 Snap 命中由宿主窗口的角色标记承担。
///     </para>
///     <para>
///         View behavior of the integrated custom title bar: sidebar-collapse and new-conversation buttons, opening,
///         keyboard focus and dismissal of the help drop-down menu, caption buttons, and maximize/restore glyph
///         synchronization; window dragging and snap hit-testing are carried by the decoration role markers.
///     </para>
/// </summary>
public sealed partial class TitleBarView : UserControl
{
    private Window? _host;
    private EventHandler? _hostClosedHandler;

    public TitleBarView()
    {
        InitializeComponent();
        // 帮助菜单内容位于独立弹出层：Esc 与上下方向键在弹出层内处理，关闭后焦点回到帮助按钮。
        HelpMenuPopup.AddHandler(KeyDownEvent, OnHelpMenuKeyDown, RoutingStrategies.Tunnel);
        HelpMenuPopup.Closed += OnHelpMenuClosed;
    }

    /// <summary>
    ///     <para>由宿主窗口在构造时设置，用于窗口控制按钮和最大化状态同步。</para>
    ///     <para>Set by the host window at construction for caption buttons and maximize-state synchronization.</para>
    /// </summary>
    internal void Attach(Window window)
    {
        if (_host is not null)
        {
            _host.PropertyChanged -= OnHostPropertyChanged;
            if (_hostClosedHandler is not null) _host.Closed -= _hostClosedHandler;
        }

        _host = window;
        _hostClosedHandler = (_, _) =>
        {
            window.PropertyChanged -= OnHostPropertyChanged;
            if (_hostClosedHandler is not null) window.Closed -= _hostClosedHandler;
            _hostClosedHandler = null;
            _host = null;
        };
        window.PropertyChanged += OnHostPropertyChanged;
        window.Closed += _hostClosedHandler;
        SyncMaximizeGlyph();
        SyncMaximizeButtonText();
    }

    /// <summary>
    ///     <para>把键盘焦点交回侧栏折叠按钮，便于折叠后继续用键盘操作。</para>
    ///     <para>Returns keyboard focus to the sidebar toggle button so keyboard navigation continues after collapse.</para>
    /// </summary>
    internal void FocusToggleSidebarButton() => ToggleSidebarButton.Focus();

    internal void FocusHelpButton() => HelpButton.Focus();

    private static MainWindowViewModel? Model(Control control) => control.DataContext as MainWindowViewModel;

    private void OnToggleSidebarClick(object? sender, RoutedEventArgs e) => Model(this)?.ToggleSidebarCommand.Execute(null);

    private void OnHelpButtonClick(object? sender, RoutedEventArgs e)
    {
        if (Model(this) is not { } model) return;
        model.IsHelpMenuOpen = !model.IsHelpMenuOpen;
        if (model.IsHelpMenuOpen)
            Dispatcher.UIThread.Post(() => CheckUpdatesMenuItem.Focus(), DispatcherPriority.Input);
        else
            HelpButton.Focus();
    }

    private void OnHelpMenuKeyDown(object? sender, KeyEventArgs e)
    {
        if (Model(this) is not { } model) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            model.IsHelpMenuOpen = false;
            HelpButton.Focus();
            return;
        }

        if (e.Key is not (Key.Down or Key.Up)) return;
        e.Handled = true;
        MoveMenuFocus(e.Key == Key.Down ? 1 : -1);
    }

    private void MoveMenuFocus(int direction)
    {
        var items = HelpMenuItems.Children.OfType<Button>().ToArray();
        if (items.Length == 0) return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        var current = Array.FindIndex(items, item => ReferenceEquals(item, focused));
        var next = current < 0
            ? (direction > 0 ? 0 : items.Length - 1)
            : (current + direction + items.Length) % items.Length;
        items[next].Focus();
    }

    private void OnHelpMenuClosed(object? sender, EventArgs e)
    {
        if (Model(this) is { } model) model.IsHelpMenuOpen = false;
    }

    private void OnCheckUpdatesClick(object? sender, RoutedEventArgs e)
    {
        CloseHelpMenu();
        if (Model(this) is { } model) model.CheckForUpdatesCommand.Execute(null);
    }

    private void OnGitHubRepositoryClick(object? sender, RoutedEventArgs e)
    {
        CloseHelpMenu();
        if (Model(this) is { } model) model.OpenRepositoryCommand.Execute(null);
    }

    private void OnThirdPartyNoticesClick(object? sender, RoutedEventArgs e)
    {
        CloseHelpMenu();
        if (Model(this) is { } model) model.OpenThirdPartyNoticesCommand.Execute(null);
    }

    private void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        CloseHelpMenu();
        if (Model(this) is { } model) model.OpenAboutCommand.Execute(null);
    }

    private void CloseHelpMenu()
    {
        if (Model(this) is { } model) model.IsHelpMenuOpen = false;
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        if (_host is { } host) host.WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClick(object? sender, RoutedEventArgs e)
    {
        if (_host is not { } host) return;
        host.WindowState = host.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        // 走窗口自身的关闭流程，保留清理与退出确认；不与系统命中处理重复执行。
        _host?.Close();
    }

    private void OnHostPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property != Window.WindowStateProperty) return;
        SyncMaximizeGlyph();
        SyncMaximizeButtonText();
    }

    private void SyncMaximizeGlyph()
    {
        var maximized = _host?.WindowState == WindowState.Maximized;
        var key       = maximized ? "Icon.CaptionRestore" : "Icon.CaptionMaximize";
        if (this.TryFindResource(key, ActualThemeVariant, out var resource) && resource is Geometry geometry)
            MaximizeGlyph.Data = geometry;
        else if (Application.Current?.Resources.TryGetValue(key, out var appResource) == true &&
                 appResource is Geometry appGeometry)
            MaximizeGlyph.Data = appGeometry;
    }

    private void SyncMaximizeButtonText()
    {
        var maximized = _host?.WindowState == WindowState.Maximized;
        var name = maximized ? "还原" : "最大化";
        ToolTip.SetTip(MaximizeButton, name);
        AutomationProperties.SetName(MaximizeButton, name);
    }
}
