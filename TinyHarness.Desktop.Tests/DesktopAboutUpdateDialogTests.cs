using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using TinyHarness.Desktop.Presentation.Views;
using TinyHarness.Desktop.Services;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         统一窗口内面板（设置、关于、版权声明、检查更新）的界面级回归：互斥打开、返回导航、
///         Esc/关闭/遮罩/滚轮拦截、标题栏保持可交互、背景隔离与更新检查取消隔离。
///     </para>
///     <para>
///         UI-level regressions for unified in-window panels (Settings, About, Licenses, Update): mutual exclusion,
///         back navigation, Escape/close/mask/wheel blocking, interactive title bar, background isolation, and update
///         check cancellation isolation.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DesktopAboutUpdateDialogTests
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(
        () => HeadlessUnitTestSession.StartNew(typeof(DesktopBottomFollowTests.HeadlessApp)),
        LazyThreadSafetyMode.ExecutionAndPublication);

    [Test]
    public void AboutPanelViewShowsFactsAndRaisesNavigationEvents()
    {
        Run(async host =>
        {
            var model     = new AboutViewModel();
            var view      = new AboutPanelView { DataContext = model };
            var window    = new Window { Width = 560, Height = 460, Content = view };
            var closed    = 0;
            var notices   = 0;
            var updates   = 0;
            view.CloseRequested             += (_, _) => closed++;
            view.ThirdPartyNoticesRequested += (_, _) => notices++;
            view.CheckUpdatesRequested      += (_, _) => updates++;

            window.Show();
            host.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "TinyHarness"),
                        Is.True);
            Assert.That(window.GetVisualDescendants().OfType<SelectableTextBlock>().Any(text => text.Text == "Apache-2.0"),
                        Is.True);

            var buttons = window.GetVisualDescendants().OfType<Button>().ToArray();
            buttons.Single(b => b.Name == "ThirdPartyNoticesButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            buttons.Single(b => b.Name == "CheckUpdatesButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            buttons.Single(b => b.Name == "CloseButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.That(notices, Is.EqualTo(1));
            Assert.That(updates, Is.EqualTo(1));
            Assert.That(closed, Is.EqualTo(1));

            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
        });
    }

    [Test]
    public void LicenseViewerViewLoadsDocumentsAndRespondsToSearch()
    {
        Run(async host =>
        {
            var model = new LicenseViewerViewModel(
                _ => Task.FromResult(string.Empty), _ => Task.CompletedTask,
                _ => Task.FromResult(LicenseLoadResult.Success([
                    new LicenseDocument(LicenseDocumentKind.ThirdPartyNotices, "第三方开源声明", "THIRD-PARTY-LICENSES.txt",
                                        "Alpha\nbeta match\ngamma match"),
                    new LicenseDocument(LicenseDocumentKind.Notice, "NOTICE", "NOTICE", "notice text"),
                    new LicenseDocument(LicenseDocumentKind.License, "许可证", "LICENSE", "license text")
                ])));
            var view   = new LicenseViewerView { DataContext = model };
            var window = new Window { Width = 900, Height = 660, Content = view };

            window.Show();
            host.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await WaitUntilAsync(() => !model.IsLoading && model.Documents.Count == 3);

            var body = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "DocumentBody");
            Assert.That(body.Text, Does.Contain("Alpha"));
            Assert.That(body.IsReadOnly, Is.True);

            var tabs = window.GetVisualDescendants().OfType<Button>()
                            .Where(button => button.Classes.Contains("license-tab")).ToArray();
            Assert.That(tabs, Has.Length.EqualTo(3));
            tabs[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            host.UpdateLayout();
            Assert.That(model.SelectedIndex, Is.EqualTo(1));
            Assert.That(body.Text, Is.EqualTo("notice text"));

            view.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent  = InputElement.KeyDownEvent,
                Key          = Key.F,
                KeyModifiers = KeyModifiers.Control,
                Source       = view
            });
            host.UpdateLayout();
            model.Query = "match";
            Assert.That(model.MatchCount, Is.EqualTo(0));

            model.SelectDocument(0);
            Assert.That(model.MatchCount, Is.EqualTo(2));
            host.UpdateLayout();
            Assert.That(body.SelectionStart, Is.EqualTo(model.SelectionStart));
            Assert.That(body.SelectionEnd, Is.EqualTo(model.SelectionEnd));

            model.NextMatchCommand.Execute(null);
            host.UpdateLayout();
            Assert.That(model.MatchNumber, Is.EqualTo(2));
            Assert.That(body.SelectionStart, Is.EqualTo(model.SelectionStart));
            Assert.That(body.SelectionEnd, Is.EqualTo(model.SelectionEnd));

            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
        });
    }

    [Test]
    public void OverlayHostCoordinatesMutualExclusionBackNavigationAndIsolation()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp);
        RunMainWindow(config, async (window, model) =>
        {
            model.LicenseDocumentLoaderOverride = _ => Task.FromResult(LicenseLoadResult.Success([
                new LicenseDocument(LicenseDocumentKind.ThirdPartyNotices, "第三方开源声明", "THIRD-PARTY-LICENSES.txt", "third"),
                new LicenseDocument(LicenseDocumentKind.Notice, "NOTICE", "NOTICE", "notice"),
                new LicenseDocument(LicenseDocumentKind.License, "许可证", "LICENSE", "license")
            ]));

            window.Show();
            Layout(window);

            var bodyGrid    = Descendants(window).OfType<Grid>().Single(g => g.Name == "BodyGrid");
            var contentGrid = Descendants(window).OfType<Grid>().Single(g => g.Name == "ContentGrid");
            var noticeText  = Descendants(window).OfType<TextBlock>().Single(t => t.Name == "NoticeText");
            var overlayHost = window.FindControl<OverlayHostView>("OverlayHost")!;
            var overlayMask = overlayHost.FindControl<Border>("OverlayMask")!;
            var titleBar    = window.FindControl<TitleBarView>("TitleBar")!;

            // 初始关闭状态：背景可用、遮罩隐藏。
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.None));
            Assert.That(model.IsOverlayOpen, Is.False);
            Assert.That(contentGrid.IsEnabled, Is.True);
            Assert.That(overlayHost.IsVisible, Is.False);
            Assert.That(Grid.GetRow(overlayHost), Is.EqualTo(0));
            Assert.That(Grid.GetRowSpan(overlayHost), Is.EqualTo(2));
            Assert.That(ReferenceEquals(overlayHost.Parent, bodyGrid), Is.True, "OverlayHost 必须位于标题栏下方的主体区域内。");

            // 依次打开四个面板：互斥且背景被禁用、标题栏保持可用。
            model.OpenOverlay(OverlayKind.Settings);
            Layout(window);
            AssertOnlyPanelVisible(model, OverlayKind.Settings);
            Assert.That(contentGrid.IsEnabled, Is.False);
            Assert.That(noticeText.IsEnabled, Is.False);
            Assert.That(titleBar.IsEffectivelyEnabled, Is.True);
            Assert.That(model.IsSidebarToggleEnabled, Is.True);

            // 面板打开期间侧栏仍可折叠和展开，不关闭面板。
            model.ToggleSidebarCommand.Execute(null);
            Layout(window);
            Assert.That(model.IsSidebarCollapsed, Is.True);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.Settings));
            model.ToggleSidebarCommand.Execute(null);
            Layout(window);
            Assert.That(model.IsSidebarCollapsed, Is.False);

            // 从 About 进入 Licenses：显示返回按钮，Esc 返回 About。
            model.OpenOverlay(OverlayKind.About);
            Layout(window);
            AssertOnlyPanelVisible(model, OverlayKind.About);
            Assert.That(model.HasOverlayReturn, Is.False);

            model.NavigateFromAboutToLicensesCommand.Execute(null);
            Layout(window);
            AssertOnlyPanelVisible(model, OverlayKind.Licenses);
            Assert.That(model.HasOverlayReturn, Is.True);
            var licensesView = overlayHost.FindControl<LicenseViewerView>("LicensesPanel")!;
            Assert.That(licensesView.ShowBackButton, Is.True);

            // 内部控件已消费的 Esc 不应触发面板返回或关闭。
            var handledEsc = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key         = Key.Escape,
                Source      = overlayHost,
                Handled     = true
            };
            overlayHost.RaiseEvent(handledEsc);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.Licenses));

            // 未消费的 Esc 返回上一级 About。
            overlayHost.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key         = Key.Escape,
                Source      = overlayHost
            });
            Layout(window);
            AssertOnlyPanelVisible(model, OverlayKind.About);
            Assert.That(model.HasOverlayReturn, Is.False);

            // 从 About 进入 Update -> 点返回回 About -> 再进 Update -> 滚轮被拦截 -> 点击遮罩关闭整个体系。
            var gate   = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var token  = CancellationToken.None;
            model.UpdateCheckOverride = ct =>
            {
                token = ct;
                return gate.Task;
            };
            model.NavigateFromAboutToUpdateCommand.Execute(null);
            Layout(window);
            AssertOnlyPanelVisible(model, OverlayKind.Update);
            var updateView = overlayHost.FindControl<UpdatePanelView>("UpdatePanel")!;
            Assert.That(updateView.ShowBackButton, Is.True);
            await WaitUntilAsync(() => model.UpdatePanel?.IsChecking == true);

            var wheel = new PointerWheelEventArgs(
                overlayMask, new Avalonia.Input.Pointer(1, PointerType.Mouse, true), overlayMask,
                new Point(10, 10), 0, PointerPointProperties.None, KeyModifiers.None, new Vector(0, -1));
            overlayMask.RaiseEvent(wheel);
            Assert.That(wheel.Handled, Is.True, "滚轮事件必须在遮罩层被拦截。");

            // 关闭整个面板体系：应取消在途更新请求并忽略迟到结果。
            var cancelledModel = model.UpdatePanel!;
            model.CloseOverlay();
            Layout(window);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.None));
            Assert.That(contentGrid.IsEnabled, Is.True);
            Assert.That(noticeText.IsEnabled, Is.True);
            Assert.That(token.IsCancellationRequested, Is.True, "关闭检查更新面板必须取消在途请求。");

            gate.SetResult(new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, null, null, "发现新版本", null, null));
            await Task.Delay(20);
            Assert.That(cancelledModel.Status, Is.Not.EqualTo(UpdateCheckStatus.UpdateAvailable), "迟到结果不得覆盖已取消状态。");
            Assert.That(model.UpdatePanel, Is.Null);
        });
    }

    [Test]
    public void DirectLicensesAndUpdateOpenHideBackButtonAndEscapeCloses()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp);
        RunMainWindow(config, (window, model) =>
        {
            model.LicenseDocumentLoaderOverride = _ => Task.FromResult(LicenseLoadResult.Success([
                new LicenseDocument(LicenseDocumentKind.License, "许可证", "LICENSE", "text")
            ]));
            model.UpdateCheckOverride = _ => Task.FromResult(
                new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, null, "已是最新", null, null));

            window.Show();
            Layout(window);
            var overlayHost = window.FindControl<OverlayHostView>("OverlayHost")!;

            model.OpenThirdPartyNoticesCommand.Execute(null);
            Layout(window);
            AssertOnlyPanelVisible(model, OverlayKind.Licenses);
            Assert.That(model.HasOverlayReturn, Is.False);
            Assert.That(overlayHost.FindControl<LicenseViewerView>("LicensesPanel")!.ShowBackButton, Is.False);

            overlayHost.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key         = Key.Escape,
                Source      = overlayHost
            });
            Layout(window);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.None));

            model.CheckForUpdatesCommand.Execute(null);
            Layout(window);
            AssertOnlyPanelVisible(model, OverlayKind.Update);
            Assert.That(model.HasOverlayReturn, Is.False);
            Assert.That(overlayHost.FindControl<UpdatePanelView>("UpdatePanel")!.ShowBackButton, Is.False);

            overlayHost.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key         = Key.Escape,
                Source      = overlayHost
            });
            Layout(window);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.None));
            return Task.CompletedTask;
        });
    }

    [Test]
    public void ClosingMainWindowWithActiveUpdatePanelCancelsRequestAndShutsDown()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp);
        RunMainWindow(config, async (window, model) =>
        {
            var gate  = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var token = CancellationToken.None;
            model.UpdateCheckOverride = ct =>
            {
                token = ct;
                return gate.Task;
            };

            window.Show();
            Layout(window);
            model.OpenOverlay(OverlayKind.Update);
            Layout(window);
            await WaitUntilAsync(() => model.UpdatePanel?.IsChecking == true);

            await model.DisposeAsync();
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.None));
            Assert.That(token.IsCancellationRequested, Is.True, "应用退出时必须取消在途更新检查。");
            gate.TrySetCanceled(token);
        });
    }

    [Test]
    public void ReopeningActiveOverlayReusesInstanceAndPreservesReturnTarget()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp);
        RunMainWindow(config, async (window, model) =>
        {
            var updateCalls = 0;
            var gate = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            model.UpdateCheckOverride = _ =>
            {
                updateCalls++;
                return gate.Task;
            };

            window.Show();
            Layout(window);
            model.OpenOverlay(OverlayKind.About);
            model.NavigateFromAboutToUpdateCommand.Execute(null);
            Layout(window);
            var firstUpdate = model.UpdatePanel;
            await WaitUntilAsync(() => updateCalls == 1);

            // 重复打开 Update 应复用同一实例且保留 About 返回目标。
            model.OpenOverlay(OverlayKind.Update);
            Layout(window);
            Assert.That(model.UpdatePanel, Is.SameAs(firstUpdate));
            Assert.That(model.OverlayReturnTarget, Is.EqualTo(OverlayKind.About));
            Assert.That(updateCalls, Is.EqualTo(1));

            gate.SetResult(new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, null, "已是最新", null, null));
            await WaitUntilAsync(() => model.UpdatePanel?.Status == UpdateCheckStatus.UpToDate);
        });
    }

    [Test]
    public void TitleBarEscapeAndNewSessionRespectActiveOverlay()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp);
        RunMainWindow(config, (window, model) =>
        {
            window.Show();
            Layout(window);

            // 模拟焦点在标题栏时按 Esc 关闭面板。
            var titleBar = window.FindControl<TitleBarView>("TitleBar")!;
            model.OpenOverlay(OverlayKind.About);
            Layout(window);
            titleBar.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key         = Key.Escape,
                Source      = titleBar
            });
            Layout(window);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.None));

            // 打开面板后点击标题栏新建会话，先关闭面板再执行新建。
            var originalSession = model.SelectedSession;
            model.OpenOverlay(OverlayKind.About);
            Layout(window);
            model.NewSessionFromTitleBarCommand.Execute(null);
            Layout(window);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.None));
            Assert.That(model.SelectedSession, Is.Not.Null);
            Assert.That(model.SelectedSession!.Id, Is.Null);
            Assert.That(originalSession, Is.Not.Null);
            return Task.CompletedTask;
        });
    }

    [Test]
    public void PanelCloseButtonsAreVisibleAndLaidOut()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp);
        RunMainWindow(config, (window, model) =>
        {
            model.UpdateCheckOverride = _ => Task.FromResult(
                new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, null, "已是最新", null, null));
            model.LicenseDocumentLoaderOverride = _ => Task.FromResult(LicenseLoadResult.Success([
                new LicenseDocument(LicenseDocumentKind.License, "许可证", "LICENSE", "text")
            ]));

            window.Show();
            Layout(window);
            var overlayHost = window.FindControl<OverlayHostView>("OverlayHost")!;

            foreach (var (kind, panelName) in new[]
            {
                (OverlayKind.About, "AboutPanel"),
                (OverlayKind.Licenses, "LicensesPanel"),
                (OverlayKind.Update, "UpdatePanel")
            })
            {
                model.OpenOverlay(kind);
                Layout(window);
                var panel = overlayHost.FindControl<UserControl>(panelName)!;
                var closeButton = panel.FindControl<Button>("CloseButton");
                Assert.That(closeButton, Is.Not.Null, $"{panelName} 必须包含 CloseButton。");
                Assert.That(closeButton!.IsVisible, Is.True);
                Assert.That(closeButton.Bounds.Width, Is.GreaterThanOrEqualTo(24));
                Assert.That(closeButton.Bounds.Height, Is.GreaterThanOrEqualTo(24));
            }

            return Task.CompletedTask;
        });
    }

    [Test]
    public void SwitchingFromSettingsToAnotherPanelRunsPrepareClose()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp);
        RunMainWindow(config, (window, model) =>
        {
            window.Show();
            Layout(window);
            model.OpenOverlay(OverlayKind.Settings);
            model.Settings.Network.AddProxyCommand.Execute(null);
            Assert.That(model.Settings.Network.IsProxyEditorOpen, Is.True);

            var before = model.Settings.PrepareCloseCount;
            model.OpenOverlay(OverlayKind.About);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.About));
            Assert.That(model.Settings.Network.IsProxyEditorOpen, Is.False, "从设置切换到其他面板时应执行关闭清理。");
            Assert.That(model.Settings.PrepareCloseCount, Is.EqualTo(before + 1), "切换清理只能执行一次。");

            // 重新打开设置并关闭：PrepareClose 同样只执行一次。
            model.OpenOverlay(OverlayKind.Settings);
            model.Settings.Network.AddProxyCommand.Execute(null);
            var beforeClose = model.Settings.PrepareCloseCount;
            model.CloseOverlay();
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.None));
            Assert.That(model.Settings.PrepareCloseCount, Is.EqualTo(beforeClose + 1), "关闭设置时 PrepareClose 只能执行一次。");
            return Task.CompletedTask;
        });
    }

    [Test]
    public void UpdatePanelInitialLoadAllowsCacheAndRetryCommandForcesRefresh()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp);
        RunMainWindow(config, async (window, model) =>
        {
            var calls = new List<bool>();
            model.UpdateCheckWithRefreshOverride = (forceRefresh, _) =>
            {
                calls.Add(forceRefresh);
                return Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, null, "已是最新", null, null));
            };

            window.Show();
            Layout(window);
            model.OpenOverlay(OverlayKind.Update);
            Layout(window);
            await WaitUntilAsync(() => calls.Count == 1);
            Assert.That(calls[0], Is.False, "面板打开时应允许使用普通成功缓存。");

            await model.UpdatePanel!.RetryCommand.ExecuteAsync();
            Assert.That(calls, Is.EqualTo(new[] { false, true }), "点击重新检查/重试必须传入 forceRefresh=true。");
        });
    }

    private static void AssertOnlyPanelVisible(MainWindowViewModel model, OverlayKind expected)
    {
        Assert.That(model.ActiveOverlay, Is.EqualTo(expected));
        Assert.That(model.IsOverlayOpen, Is.EqualTo(expected != OverlayKind.None));
        Assert.That(model.IsSettingsOpen, Is.EqualTo(expected == OverlayKind.Settings));
        Assert.That(model.IsAboutOpen, Is.EqualTo(expected == OverlayKind.About));
        Assert.That(model.IsLicensesOpen, Is.EqualTo(expected == OverlayKind.Licenses));
        Assert.That(model.IsUpdateOpen, Is.EqualTo(expected == OverlayKind.Update));
    }

    private static string WriteConfig(TestTempDir temp)
    {
        var store  = Path.Combine(temp.Root, "sessions");
        var config = Path.Combine(temp.Root, "user.json");
        Directory.CreateDirectory(store);
        DesktopOfflineConfig.SaveAsync(config, store, "https://offline.invalid/v1").GetAwaiter().GetResult();
        return config;
    }

    private static void RunMainWindow(string config, Func<MainWindow, MainWindowViewModel, Task> body)
    {
        Session.Value.Dispatch(async () =>
        {
            var fixture = new SidebarProjectFixture
            {
                First = "", Second = "", Third = "", Scratch = "", Store = "", Config = config,
                FirstProjectId = "", SecondProjectId = "", ThirdProjectId = ""
            };
            var model  = fixture.Window();
            var window = new MainWindow(model) { Width = 1220, Height = 820 };
            try
            {
                await body(window, model);
                return true;
            }
            finally
            {
                window.Content = null;
                window.Close();
                await model.DisposeAsync();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void Run(Func<Window, Task> body)
    {
        Session.Value.Dispatch(async () =>
        {
            var host = new Window { Width = 640, Height = 640 };
            host.Show();
            try
            {
                await body(host);
                return true;
            }
            finally
            {
                host.Content = null;
                host.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static IEnumerable<Visual> Descendants(Visual root) => root.GetVisualDescendants();

    private static void Layout(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var index = 0; index < 200 && !condition(); index++) await Task.Delay(10);
    }
}
