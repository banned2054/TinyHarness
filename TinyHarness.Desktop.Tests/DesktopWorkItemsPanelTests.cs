using TinyHarness.Core.Services.Persistence.ContentStore;
using NUnit.Framework;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class DesktopWorkItemsPanelTests
{
    private static readonly SessionModelIdentity Identity =
        new("offline", "https://offline.invalid/v1", ChatApiKind.Responses);

    [Test]
    public void WorkItemsPanelIsPinnedOutsideScrollViewerAboveComposer()
    {
        var root = FindRepoRoot();
        var mainWindow = XDocument.Load(Path.Combine(root, "TinyHarness.Desktop", "Presentation", "Views",
                                                     "MainWindow.axaml"));
        XNamespace controls     = "https://github.com/avaloniaui";
        XNamespace conversation = "using:TinyHarness.Desktop.Presentation.Views.Conversation";

        var scrollViewer = mainWindow.Descendants(conversation + "BottomFollowScrollViewer").Single();
        var legacyInline = scrollViewer.Descendants(controls + "ItemsControl")
                                       .Any(element => (string?)element.Attribute("ItemsSource") ==
                                                       "{Binding WorkItems}");
        Assert.That(legacyInline, Is.False, "任务清单不得留在可滚动时间线内。");

        var panel    = mainWindow.Descendants(conversation + "WorkItemsPanelView").Single();
        var composer = mainWindow.Descendants(conversation + "ComposerView").Single();
        Assert.That(panel.Parent, Is.SameAs(composer.Parent));
        Assert.That(panel.Ancestors(), Does.Not.Contain(scrollViewer));
        var panelRow    = int.Parse((string)panel.Attribute("Grid.Row")!);
        var composerRow = int.Parse((string)composer.Attribute("Grid.Row")!);
        Assert.That(panelRow, Is.EqualTo(composerRow - 1), "任务清单面板应紧贴在 Composer 正上方固定行。");
        Assert.That((double)panel.Attribute("MaxWidth")!, Is.LessThanOrEqualTo(520),
                    "任务清单面板应明显窄于 Composer。");

        var panelView = XDocument.Load(Path.Combine(root, "TinyHarness.Desktop", "Presentation", "Views",
                                                    "Conversation", "WorkItemsPanelView.axaml"));
        var list = panelView.Descendants(controls + "ItemsControl")
                            .Single(element => (string?)element.Attribute("ItemsSource") == "{Binding WorkItems}");
        var viewport = list.Parent;
        Assert.That(viewport?.Name, Is.EqualTo(controls + "ScrollViewer"));
        Assert.That((double?)viewport!.Attribute("MaxHeight"), Is.EqualTo(200));
        var header = panelView.Descendants(controls + "Button")
                              .Single(element => (string?)element.Attribute("Command") ==
                                                 "{Binding ToggleWorkItemsCommand}");
        Assert.That(header.Ancestors(), Does.Not.Contain(viewport), "折叠头部应固定在内部滚动区外。");
        var title = header.Descendants(controls + "TextBlock")
                          .Single(element => (string?)element.Attribute("Text") == "{Binding WorkItemsHeaderText}");
        Assert.That((int?)title.Attribute("MaxLines"), Is.EqualTo(1));
        var chevrons = header.Descendants(controls + "Path")
                             .Where(element => (string?)element.Attribute("Classes") == "work-items-chevron")
                             .ToArray();
        Assert.That(chevrons, Has.Length.EqualTo(2));
        Assert.That(chevrons.Single(element => (string?)element.Attribute("Data") == "{StaticResource Icon.RowChevronDown}")
                            .Attribute("IsVisible")?.Value, Is.EqualTo("{Binding IsWorkItemsExpanded}"));
        Assert.That(chevrons.Single(element => (string?)element.Attribute("Data") == "{StaticResource Icon.RowChevronUp}")
                            .Attribute("IsVisible")?.Value, Is.EqualTo("{Binding !IsWorkItemsExpanded}"));
        var itemRow = list.Descendants(controls + "Border")
                          .Single(element => (string?)element.Attribute("Classes") == "work-item-row");
        Assert.That(itemRow.Element(controls + "ToolTip.Tip"), Is.Not.Null, "每条任务行必须配置完整 ToolTip。");
    }

    [Test]
    public async Task SyncWorkItemsUpdatesInPlaceAndControlsSpinnerAnimation()
    {
        using var temp    = new TestTempDir();
        await using var manager = new DesktopSessionManager();
        var session = await CreateSessionAsync(temp.Root, manager);
        session.IsSelected = true;

        Assert.That(session.HasWorkItems, Is.False);
        Assert.That(session.IsWorkItemsExpanded, Is.True, "任务清单应默认展开。");

        var id1 = Guid.NewGuid().ToString("N");
        var id2 = Guid.NewGuid().ToString("N");
        var id3 = Guid.NewGuid().ToString("N");
        var id4 = Guid.NewGuid().ToString("N");

        session.SyncWorkItems([
            MakeItem(id1, "检查文档与工作区", "completed"),
            MakeItem(id2, "运行回归测试", "in_progress"),
            MakeItem(id3, "验证 NativeAOT", "pending"),
            MakeItem(id4, "已取消步骤", "cancelled")
        ]);

        Assert.That(session.HasWorkItems, Is.True);
        Assert.That(session.WorkItems, Has.Count.EqualTo(4));
        Assert.That(session.WorkItemsProgressText, Is.EqualTo("1/3"));
        Assert.That(session.WorkItemsHeaderText, Is.EqualTo("任务清单"));
        Assert.That(session.WorkItems[0].IsCompleted, Is.True);
        Assert.That(session.WorkItems[0].ToolTipText, Is.EqualTo("已完成 · 检查文档与工作区"));
        Assert.That(session.WorkItems[1].IsInProgress, Is.True);
        Assert.That(session.WorkItems[1].ToolTipText, Is.EqualTo("进行中 · 运行回归测试"));
        Assert.That(session.WorkItems[1].IsAnimating, Is.True);
        Assert.That(session.WorkItems[2].IsPending, Is.True);
        Assert.That(session.WorkItems[3].IsCancelled, Is.True);
        Assert.That(session.IsWorkItemsHeaderSpinnerActive, Is.False);

        var activeRef = session.WorkItems[1];

        // 折叠后：头部显示当前进行中标题与头部点阵动画，列表内动画停止。
        session.ToggleWorkItemsCommand.Execute(null);
        Assert.That(session.IsWorkItemsExpanded, Is.False);
        Assert.That(session.WorkItemsHeaderText, Is.EqualTo("运行回归测试"));
        Assert.That(session.IsWorkItemsHeaderSpinnerActive, Is.True);
        Assert.That(activeRef.IsAnimating, Is.False);

        // 后续同步应原地更新并保留用户的折叠选择。
        session.SyncWorkItems([
            MakeItem(id1, "检查文档与工作区", "completed"),
            MakeItem(id2, "运行回归测试（第 2 轮）", "in_progress"),
            MakeItem(id3, "验证 NativeAOT", "pending")
        ]);
        Assert.That(session.IsWorkItemsExpanded, Is.False, "后续更新不应覆盖用户折叠选择。");
        Assert.That(session.WorkItems, Has.Count.EqualTo(3));
        Assert.That(session.WorkItems[1], Is.SameAs(activeRef), "同一 Id 应原地更新而非重建实例。");
        Assert.That(session.WorkItemsHeaderText, Is.EqualTo("运行回归测试（第 2 轮）"));

        // 切走会话后停止头部动画。
        session.IsSelected = false;
        Assert.That(session.IsWorkItemsHeaderSpinnerActive, Is.False);

        // 全部完成后折叠态头部显示已完成摘要。
        session.IsSelected = true;
        session.SyncWorkItems([
            MakeItem(id1, "检查文档与工作区", "completed"),
            MakeItem(id2, "运行回归测试（第 2 轮）", "completed"),
            MakeItem(id3, "验证 NativeAOT", "completed")
        ]);
        Assert.That(session.AreAllWorkItemsCompleted, Is.True);
        Assert.That(session.WorkItemsProgressText, Is.EqualTo("3/3"));
        Assert.That(session.WorkItemsHeaderText, Is.EqualTo("任务清单 · 已完成"));
        Assert.That(session.ShowWorkItemsHeaderCompletedIcon, Is.True);
        Assert.That(session.IsWorkItemsHeaderSpinnerActive, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task WorkItemToolUpdatesCollapsedPanelBeforeRunCompletes(bool legacy)
    {
        using var temp = new TestTempDir();
        await using var manager = new DesktopSessionManager();
        var model = new WorkItemModel();
        var approvals = new DesktopApprovalProvider(_ => ValueTask.CompletedTask, text => text);
        var options = new AgentOptions
        {
            Model = "offline", MaxAgentSteps = 3, DefaultToolTimeoutSeconds = 10, EnableWorkItems = true
        };
        SessionViewModel? vm = null;
        var sink = new DesktopEventSink(update =>
        {
            vm!.ApplyLiveEvent(update);
            return ValueTask.CompletedTask;
        }, new Dictionary<string, string>(), false);
        await using var content = legacy ? null : new SessionContentIncrementalStore(
            await DesktopSessionHistory.DatabaseAsync(temp.Root));
        var host = new ChatSessionHost(temp.Root, Identity, options, model, new ToolRegistry([]), "offline",
                                       approver : approvals, events : sink,
                                       sessionWriterFactory : id => content is null
                                           ? new SessionStoreWriter(temp.Root, id)
                                           : SessionContentIsolatedRuntime.CreateLockedWriter(content, id));
        var session = await manager.OpenAsync(null, _ => Task.FromResult(new DesktopSession(host, approvals)));
        vm = new SessionViewModel(manager, new DesktopSessionFactory(), temp.Root, session.Id, dispatch : action =>
        {
            action();
            return ValueTask.CompletedTask;
        }) { UseLegacyCatalogForTests = legacy, Draft = "plan work", IsWorkItemsExpanded = false };

        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.WorkItemsHeaderText) && vm.HasInProgressWorkItem)
                updated.TrySetResult();
        };

        var timeout = TimeSpan.FromSeconds(10);
        await vm.SendAsync();
        try
        {
            await updated.Task.WaitAsync(timeout);
            Assert.That(vm.IsRunning, Is.True);
            Assert.That(vm.WorkItemsHeaderText, Is.EqualTo("运行测试"));
            Assert.That(vm.WorkItemsProgressText, Is.EqualTo("0/1"));
        }
        finally
        {
            model.Finish.TrySetResult();
            await vm.Completion.WaitAsync(timeout);
        }
    }

    private sealed class WorkItemModel : IChatCompletionClient
    {
        private bool _requested;
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (!_requested)
            {
                _requested = true;
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-1",
                    ToolCallFunctionName   = "work_items",
                    ToolCallArgumentsDelta = """{"action":"update","title":"运行测试","status":"in_progress"}"""
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            // 暂停最终回复，防止运行结束时的同步掩盖实时事件丢失。
            await Finish.Task.WaitAsync(cancellationToken);
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LoadHistoryRestoresPersistedWorkItemsFromCatalogMetadata(bool legacy)
    {
        using var temp       = new TestTempDir();
        await using var manager    = new DesktopSessionManager();
        var       work       = Path.Combine(temp.Root, "work");
        var       store      = Path.Combine(temp.Root, "sessions");
        var       configPath = Path.Combine(temp.Root, "user.json");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(store);
        await SaveOfflineConfigAsync(configPath, store);

        var model = new QueuedChatClient();
        model.Enqueue(
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = 0,
                ToolCallId             = "call-1",
                ToolCallFunctionName   = "work_items",
                ToolCallArgumentsDelta = """{"action":"update","title":"已完成步骤","status":"completed"}"""
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" });
        model.Enqueue(
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = 0,
                ToolCallId             = "call-2",
                ToolCallFunctionName   = "work_items",
                ToolCallArgumentsDelta = """{"action":"update","title":"进行中步骤","status":"in_progress"}"""
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" });
        model.EnqueueText("done");

        var options = new AgentOptions
        {
            Model = "offline", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30, EnableWorkItems = true
        };
        string sessionId;
        await using var content = legacy ? null : new SessionContentIncrementalStore(
            await DesktopSessionHistory.DatabaseAsync(store));
        using (var host = new ChatSessionHost(work, Identity, options, model, new ToolRegistry([]), "sys",
                                              sessionWriterFactory : id => content is null
                                                  ? new SessionStoreWriter(store, id)
                                                  : SessionContentIsolatedRuntime.CreateLockedWriter(content, id)))
        {
            var run = await host.SubmitTurnAsync("plan work", CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            sessionId = host.Session.Id;
        }

        var factory = new DesktopSessionFactory((_, _) => throw new NotSupportedException(), new StubCredentials(),
                                                configPath);
        var vm = new SessionViewModel(manager, factory, work, sessionId, store, "测试会话",
                                      action =>
                                      {
                                          action();
                                          return ValueTask.CompletedTask;
                                      }) { UseLegacyCatalogForTests = legacy };
        await vm.LoadHistoryAsync();

        Assert.That(vm.HasWorkItems, Is.True);
        Assert.That(vm.WorkItems, Has.Count.EqualTo(2));
        Assert.That(vm.WorkItems[0].Title, Is.EqualTo("已完成步骤"));
        Assert.That(vm.WorkItems[0].IsCompleted, Is.True);
        Assert.That(vm.WorkItems[1].Title, Is.EqualTo("进行中步骤"));
        Assert.That(vm.WorkItems[1].IsInProgress, Is.True);
        Assert.That(vm.WorkItemsProgressText, Is.EqualTo("1/2"));
    }

    private static SessionWorkItem MakeItem(string id, string title, string status) => new()
    {
        Id           = id,
        SourceTurnId = "turn-1",
        UpdatedRunId = "run-1",
        Title        = title,
        DisplayTitle = title,
        Status       = status
    };

    private static async Task<SessionViewModel> CreateSessionAsync(string root, DesktopSessionManager manager)
    {
        var work       = Path.Combine(root, "work");
        var store      = Path.Combine(root, "sessions");
        var configPath = Path.Combine(root, "user.json");
        Directory.CreateDirectory(work);
        await SaveOfflineConfigAsync(configPath, store);
        var factory = new DesktopSessionFactory((_, _) => throw new NotSupportedException(), new StubCredentials(),
                                                configPath);
        return new SessionViewModel(manager, factory, work, dispatch : action =>
        {
            action();
            return ValueTask.CompletedTask;
        });
    }

    private static Task SaveOfflineConfigAsync(string configPath, string store) =>
        UserConfigStore.SaveAsync(configPath, new UserConfig
        {
            DefaultProfile = "offline",
            Profiles =
            [
                new UserProfile
                {
                    Name                   = "offline",
                    Endpoint               = Identity.Endpoint,
                    ApiKeyCredentialTarget = "fixture",
                    DefaultModel           = "offline",
                    Models                 = [new UserProfileModel { Id = "offline", ContextWindowTokens = 128_000 }]
                }
            ],
            Settings = new UserConfigSettings { SessionStoreDirectory = store }
        }, CancellationToken.None);

    private static string FindRepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "TinyHarness.slnx"))) root = root.Parent;
        Assert.That(root, Is.Not.Null, "未找到包含界面源码的仓库根目录。");
        return root!.FullName;
    }

    private sealed class StubCredentials : ICredentialStore
    {
        public bool    IsSupported => true;
        public string? Read(string   targetName) => "fixture-secret-key";
        public void    Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool    Delete(string targetName) => throw new NotSupportedException();
    }
}
