using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using System.ComponentModel;
using System.Xml.Linq;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Presentation.Views;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         一体化标题栏与侧栏折叠的界面级回归：窗口装饰设置、元素命中角色、标题栏按钮可见性、
///         侧栏折叠时列宽变化与宽度偏好分离。
///     </para>
///     <para>
///         UI-level regressions for the integrated title bar and sidebar collapse: window decoration settings,
///         element hit-test roles, title bar button visibility, and collapse width behavior.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DesktopTitleBarTests
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(
        () => HeadlessUnitTestSession.StartNew(typeof(DesktopBottomFollowTests.HeadlessApp)), LazyThreadSafetyMode.ExecutionAndPublication);

    [Test]
    public void MainWindowXamlDeclaresExtendedClientAreaAndSelfDrawnTitleBar()
    {
        var root = FindRepoRoot();
        var window = XDocument.Load(Path.Combine(root.FullName, "TinyHarness.Desktop", "Presentation", "Views", "MainWindow.axaml"));
        XNamespace xns = "http://schemas.microsoft.com/winfx/2006/xaml";
        var element = window.Root!;
        Assert.That((string?)element.Attribute("ExtendClientAreaToDecorationsHint"), Is.EqualTo("True"));
        Assert.That((string?)element.Attribute("ExtendClientAreaTitleBarHeightHint"), Is.EqualTo("36"));
        Assert.That((string?)element.Attribute("WindowDecorationsTheme"), Is.EqualTo("{StaticResource TitleBarDecorationsTheme}"));
        Assert.That((string?)element.Attribute("Background"), Is.EqualTo("{DynamicResource SidebarBackgroundBrush}"));

        var titleBar = element.Descendants().Single(e => (string?)e.Attribute(xns + "Name") == "TitleBar");
        Assert.That(titleBar.Name.LocalName, Is.EqualTo("TitleBarView"));
        var body = element.Descendants().Single(e => (string?)e.Attribute(xns + "Name") == "BodyGrid");
        Assert.That((string?)body.Attribute("Grid.Row"), Is.EqualTo("1"));
    }

    [Test]
    public void TitleBarViewDeclaresWindowDecorationRolesAndButtons()
    {
        var root = FindRepoRoot();
        var document = XDocument.Load(Path.Combine(root.FullName, "TinyHarness.Desktop", "Presentation", "Views", "TitleBarView.axaml"));
        XNamespace xns = "http://schemas.microsoft.com/winfx/2006/xaml";
        var elements = document.Descendants().ToArray();

        Assert.That(RoleOf(elements, xns, "DragRegion"), Is.EqualTo("TitleBar"));
        Assert.That(RoleOf(elements, xns, "MinimizeButton"), Is.EqualTo("MinimizeButton"));
        Assert.That(RoleOf(elements, xns, "MaximizeButton"), Is.EqualTo("MaximizeButton"));
        Assert.That(RoleOf(elements, xns, "CloseButton"), Is.EqualTo("CloseButton"));

        var toggle = elements.Single(e => (string?)e.Attribute(xns + "Name") == "ToggleSidebarButton");
        Assert.That((string?)toggle.Attribute("Click"), Is.EqualTo("OnToggleSidebarClick"));
        var newConversation = elements.Single(e => (string?)e.Attribute(xns + "Name") == "NewConversationButton");
        Assert.That((string?)newConversation.Attribute("Command"), Is.EqualTo("{Binding NewSessionFromTitleBarCommand}"));
        Assert.That((string?)newConversation.Attribute("IsVisible"), Is.EqualTo("{Binding IsSidebarCollapsed}"));

        // 左侧业务按钮不能使用 TitleBar 或系统 caption 角色，否则会误触拖拽或被系统接管。
        var leading = elements.Single(e => (string?)e.Attribute(xns + "Name") == "LeadingButtons");
        Assert.That(RoleOfElement(leading), Is.EqualTo("DecorationsElement"));
        Assert.That(elements.Where(e => (string?)e.Attribute(xns + "Name") is "ToggleSidebarButton" or "NewConversationButton" or "HelpButton")
                            .Select(e => (string?)e.Attribute("WindowDecorationProperties.ElementRole")).Where(r => r is not null),
                    Is.Empty, "业务按钮自身不设置窗口命中角色，由左侧布局承担客户区输入。");
    }

    [Test]
    public void SidebarCollapseTogglesColumnAndCanvasCorner()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp, out var store);
        Run(async window =>
        {
            var model = (MainWindowViewModel)window.DataContext!;
            window.Show();
            await WaitForPreferencesAsync(model);

            var contentGrid = Descendants(window).OfType<Grid>().Single(g => g.Name == "ContentGrid");
            var sidebar     = Descendants(window).OfType<Control>().Single(c => c.Name == "Sidebar");
            var canvas      = Descendants(window).OfType<Border>().Single(b => b.Name == "ChatCanvas");
            var sidebarCol  = contentGrid.ColumnDefinitions[0];

            Assert.That(model.IsSidebarCollapsed, Is.False);
            Assert.That(sidebar.IsVisible, Is.True);
            Assert.That(sidebarCol.Width.Value, Is.EqualTo(280).Within(1));
            Assert.That(canvas.CornerRadius.TopLeft, Is.EqualTo(8));

            model.ToggleSidebarCommand.Execute(null);
            Layout(window);
            Assert.That(model.IsSidebarCollapsed, Is.True);
            Assert.That(sidebar.IsVisible, Is.False);
            Assert.That(sidebarCol.Width.Value, Is.EqualTo(0));
            Assert.That(canvas.CornerRadius.TopLeft, Is.EqualTo(0));

            model.ToggleSidebarCommand.Execute(null);
            Layout(window);
            Assert.That(model.IsSidebarCollapsed, Is.False);
            Assert.That(sidebar.IsVisible, Is.True);
            Assert.That(sidebarCol.Width.Value, Is.EqualTo(280).Within(1));
            Assert.That(canvas.CornerRadius.TopLeft, Is.EqualTo(8));
        }, config);
    }

    [Test]
    public void PreferredWidthSurvivesAutoClampAndCollapse()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp, out var store);
        Run(async window =>
        {
            var model = (MainWindowViewModel)window.DataContext!;
            window.Show();
            await WaitForPreferencesAsync(model);

            var contentGrid = Descendants(window).OfType<Grid>().Single(g => g.Name == "ContentGrid");
            var sidebarCol  = contentGrid.ColumnDefinitions[0];

            // 用户拖拽到 420 并完成一次拖拽：偏好宽度记为 420。
            sidebarCol.Width = new GridLength(420);
            model.SetPreferredSidebarWidth(420);
            Assert.That(model.PreferredSidebarWidth, Is.EqualTo(420));

            // 缩小窗口，自动 clamp 到可用宽度：实际变窄但偏好不变。
            window.Width = 850;
            Layout(window);
            Assert.That(sidebarCol.Width.Value, Is.LessThan(420));
            Assert.That(model.PreferredSidebarWidth, Is.EqualTo(420));

            // 折叠 -> 最大化 -> 展开，仍恢复偏好宽度（在可用约束内）。
            model.ToggleSidebarCommand.Execute(null);
            Layout(window);
            model.ToggleSidebarCommand.Execute(null);
            Layout(window);
            Assert.That(sidebarCol.Width.Value, Is.EqualTo(Math.Min(420, contentGrid.Bounds.Width - 560)).Within(1));
            Assert.That(model.PreferredSidebarWidth, Is.EqualTo(420));

            // 恢复窗口正常尺寸后展开，回到完整 420。
            window.Width = 1220;
            Layout(window);
            Assert.That(sidebarCol.Width.Value, Is.EqualTo(420).Within(1));
        }, config);
    }

    [Test]
    public void TitleBarButtonsRemainEnabledWhilePanelsAreOpen()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp, out var store);
        Run(async window =>
        {
            var model = (MainWindowViewModel)window.DataContext!;
            window.Show();
            await WaitForPreferencesAsync(model);

            Assert.That(model.IsSidebarToggleEnabled, Is.True);
            foreach (var kind in new[] { OverlayKind.Settings, OverlayKind.About, OverlayKind.Licenses, OverlayKind.Update })
            {
                model.OpenOverlay(kind);
                Assert.That(model.IsSidebarToggleEnabled, Is.True, $"{kind} 打开期间标题栏侧栏折叠按钮必须保持可用。");
                Assert.That(model.IsNewConversationEnabled, Is.True, $"{kind} 打开期间标题栏新建按钮必须保持可用。");
                Assert.That(model.IsHelpMenuEnabled, Is.True, $"{kind} 打开期间帮助菜单必须保持可用。");
            }

            model.CloseOverlay();
            Assert.That(model.IsSidebarToggleEnabled, Is.True);
        }, config);
    }

    [Test]
    public void HelpMenuOpensClosesOnEscapeAndRestoresFocusToHelpButton()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp, out var store);
        Run(async window =>
        {
            var model      = (MainWindowViewModel)window.DataContext!;
            window.Show();
            await WaitForPreferencesAsync(model);

            var helpButton = Descendants(window).OfType<Button>().Single(button => button.Name == "HelpButton");
            var menu       = Descendants(window).OfType<Popup>().Single(popup => popup.Name == "HelpMenuPopup");
            Assert.That(menu.IsOpen, Is.False);

            helpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert.That(model.IsHelpMenuOpen, Is.True);
            Assert.That(menu.IsOpen, Is.True);

            menu.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Layout(window);
            Assert.That(model.IsHelpMenuOpen, Is.False);
            Assert.That(menu.IsOpen, Is.False);
            Assert.That(helpButton.IsFocused, Is.True, "关闭帮助菜单后焦点回到帮助按钮。");
        }, config);
    }

    [Test]
    public void HelpMenuItemsTriggerCommandsAndStayAvailableWhileSettingsOpen()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp, out var store);
        Run(async window =>
        {
            var model      = (MainWindowViewModel)window.DataContext!;
            window.Show();
            await WaitForPreferencesAsync(model);

            var helpButton   = Descendants(window).OfType<Button>().Single(button => button.Name == "HelpButton");
            var menu         = Descendants(window).OfType<Popup>().Single(popup => popup.Name == "HelpMenuPopup");
            Assert.That(menu.Child, Is.Not.Null, "帮助菜单应有弹出内容。");
            var popupButtons = menu.Child!.GetVisualDescendants().OfType<Button>().ToArray();
            var aboutItem    = popupButtons.Single(button => button.Name == "AboutMenuItem");
            var updatesItem  = popupButtons.Single(button => button.Name == "CheckUpdatesMenuItem");
            var noticesItem  = popupButtons.Single(button => button.Name == "ThirdPartyNoticesMenuItem");
            var repoItem     = popupButtons.Single(button => button.Name == "GitHubRepositoryMenuItem");

            model.SettingsOpen = true;
            Assert.That(helpButton.IsEnabled, Is.True, "设置页打开期间帮助按钮仍可用。");

            helpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert.That(menu.IsOpen, Is.True);

            // 检查命令入口都会先关闭菜单并打开对应的统一窗口内面板。
            aboutItem.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(model.IsHelpMenuOpen, Is.False);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.About));

            helpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            updatesItem.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(model.IsHelpMenuOpen, Is.False, "选检查更新后菜单关闭。");
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.Update));

            helpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            noticesItem.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(model.IsHelpMenuOpen, Is.False);
            Assert.That(model.ActiveOverlay, Is.EqualTo(OverlayKind.Licenses));

            helpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            repoItem.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(model.IsHelpMenuOpen, Is.False);
        }, config);
    }

    [Test]
    public void HelpMenuArrowNavigationCyclesFocusAndItemsHaveStableOrder()
    {
        using var temp = new TestTempDir();
        var config = WriteConfig(temp, out var store);
        Run(async window =>
        {
            var model = (MainWindowViewModel)window.DataContext!;
            window.Show();
            await WaitForPreferencesAsync(model);

            var helpButton = Descendants(window).OfType<Button>().Single(button => button.Name == "HelpButton");
            var menu       = Descendants(window).OfType<Popup>().Single(popup => popup.Name == "HelpMenuPopup");
            helpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Dispatcher.UIThread.RunJobs();

            var popupButtons = menu.Child!.GetVisualDescendants().OfType<Button>().ToArray();
            Assert.That(popupButtons.Select(button => button.Name),
                        Is.EqualTo(new[]
                        {
                            "CheckUpdatesMenuItem", "GitHubRepositoryMenuItem", "ThirdPartyNoticesMenuItem",
                            "AboutMenuItem"
                        }));
            menu.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
            Layout(window);
            Assert.That(popupButtons.Any(item => item.IsFocused), Is.True, "方向键在菜单项间移动焦点。");
        }, config);
    }

    private static string? RoleOf(IEnumerable<XElement> elements, XNamespace xns, string name) =>
        RoleOfElement(elements.Single(e => (string?)e.Attribute(xns + "Name") == name));

    private static string? RoleOfElement(XElement element) =>
        (string?)element.Attribute("WindowDecorationProperties.ElementRole");

    private static string WriteConfig(TestTempDir temp, out string store)
    {
        store = Path.Combine(temp.Root, "sessions");
        var config = Path.Combine(temp.Root, "user.json");
        Directory.CreateDirectory(store);
        DesktopOfflineConfig.SaveAsync(config, store, "https://offline.invalid/v1").GetAwaiter().GetResult();
        return config;
    }

    private static async Task WaitForPreferencesAsync(MainWindowViewModel model)
    {
        for (var i = 0; i < 100 && !model.SidebarPreferencesReady; i++) await Task.Delay(20);
    }

    private static IEnumerable<Visual> Descendants(Window window) => window.GetVisualDescendants();

    private static void Layout(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Run(Func<Window, Task> body, string config)
    {
        Session.Value.Dispatch(async () =>
        {
            var fixture = new SidebarProjectFixture
            {
                First = "", Second = "", Third = "", Scratch = "", Store = "", Config = config,
                FirstProjectId = "", SecondProjectId = "", ThirdProjectId = ""
            };
            var model = fixture.Window();
            var window = new MainWindow(model) { Width = 1220, Height = 820 };
            try
            {
                await body(window);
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

    private static DirectoryInfo FindRepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "TinyHarness.slnx"))) root = root.Parent;
        Assert.That(root, Is.Not.Null);
        return root!;
    }
}
