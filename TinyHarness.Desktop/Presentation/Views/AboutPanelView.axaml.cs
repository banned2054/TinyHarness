using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using TinyHarness.Desktop.Services;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views;

/// <summary>
///     <para>关于窗口内面板视图：复制版本信息、打开仓库、进入第三方开源声明或检查更新，以及关闭面板。</para>
///     <para>
///         Content view for the in-window About panel: copies version information, opens the repository, navigates to
///         third-party notices or update check, and closes the panel.
///     </para>
/// </summary>
public partial class AboutPanelView : UserControl
{
    public AboutPanelView()
    {
        InitializeComponent();
    }

    internal event EventHandler? CloseRequested;
    internal event EventHandler? ThirdPartyNoticesRequested;
    internal event EventHandler? CheckUpdatesRequested;

    private AboutViewModel? Model => DataContext as AboutViewModel;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnThirdPartyNoticesClick(object? sender, RoutedEventArgs e) =>
        ThirdPartyNoticesRequested?.Invoke(this, EventArgs.Empty);

    private void OnCheckUpdatesClick(object? sender, RoutedEventArgs e) =>
        CheckUpdatesRequested?.Invoke(this, EventArgs.Empty);

    private async void OnCopyVersionClick(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            {
                ShowError("无法访问系统剪贴板。");
                return;
            }

            await clipboard.SetTextAsync(model.VersionText);
            model.CopyFeedback  = "已复制版本信息。";
            ErrorText.IsVisible = false;
        }
        catch (Exception exception)
        {
            ShowError($"复制版本信息失败：{exception.Message}");
        }
    }

    private void OnRepositoryClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            ExternalLinkLauncher.Open(ExternalLinkLauncher.RepositoryUrl);
        }
        catch (Exception exception)
        {
            ShowError($"无法打开浏览器：{exception.Message}");
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text      = message;
        ErrorText.IsVisible = true;
        if (Model is not null) Model.CopyFeedback = string.Empty;
    }
}
