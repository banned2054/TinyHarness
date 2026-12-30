using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

public sealed partial class DesktopLiveFeedbackTests
{
    // ---------- Finding 1（P2）：图片消息目录身份与展示身份一致，不误关追底、不永久阻碍淘汰 ----------

    /// <summary>
    ///     <para>
    ///         Finding 1（端到端）：已有纯文本历史且完整覆盖窗口的会话中，发送首条图片消息及图片补充并完成回复后，
    ///         <c>SettleHistoryBudgetAsync()</c> 增量刷新目录时，全程 <see cref="SessionViewModel.HasLaterHistory" />
    ///         不得误切换为 <see langword="true" />，窗口覆盖必须推进至最新回复，不产生虚假覆盖缺口。
    ///     </para>
    ///     <para>
    ///         Finding 1 (end-to-end): in a session with fully covered text history, sending an image turn and an image
    ///         amendment through completion and <c>SettleHistoryBudgetAsync()</c> must never flip
    ///         <see cref="SessionViewModel.HasLaterHistory" /> to <see langword="true" /> at any intermediate point and
    ///         must advance window coverage through the newest reply without false gaps.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ImageTurnAndImageAmendmentAfterTextHistory_NeverFlipHasLaterHistoryAndAdvanceWindowCoverage()
    {
        using var root          = new TestTempDir();
        var       fixture       = await Fixture.CreateAsync(root.Root, supportsImageInput : true);
        var       waitForAmend  = Signal();
        var       releaseAmend  = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            // Turn 1：纯文本基线历史。
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "text reply 1" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }),
            // Turn 2 请求 1（含图首发）：阻塞等待图片补充。
            StreamThenWaitThenEnd(waitForAmend, releaseAmend,
                                  new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "saw image 1" }),
            // Turn 2 请求 2（含图补充后回复）。
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "saw image 2" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        // 已通过 Fixture.CreateAsync(..., supportsImageInput: true) 启用原生图片路由。

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.IsSelected = true;

        // 1. 建立纯文本历史并加载目录，使当前窗口完整覆盖已有历史。
        page.Draft = "plain turn 1";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await page.LoadHistoryAsync();
        Assert.That(page.HasHistoryCatalog, Is.True);
        Assert.That(page.HasLaterHistory, Is.False);
        var coverageBeforeImage = page.WindowCoverage.Last;
        Assert.That(coverageBeforeImage, Is.Not.Null);

        var hasLaterHistoryValues = new List<bool>();
        page.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SessionViewModel.HasLaterHistory))
                hasLaterHistoryValues.Add(page.HasLaterHistory);
        };

        // 2. 发送图片消息，并在运行中追加一条图片补充。
        await PrepareImageDraftAsync(page, "first image ");
        await page.SendAsync();
        await waitForAmend.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();

        await PrepareImageDraftAsync(page, "second image ");
        await page.SendAsync();

        releaseAmend.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        // 3. 验证整个运行与 SettleHistoryBudgetAsync 期间 HasLaterHistory 从未误置为 true，且窗口覆盖推进到真实尾部。
        Assert.That(hasLaterHistoryValues, Has.None.EqualTo(true),
                    "已有纯文本历史后追加图片消息与图片补充，全程 HasLaterHistory 绝不得出现 true。");
        Assert.That(page.HasLaterHistory, Is.False);
        Assert.That(page.HasEarlierHistory, Is.False);
        Assert.That(page.WindowCoverage.Last, Is.Not.Null);
        Assert.That(ConversationItemViewModel.CompareLogPosition(
                        page.WindowCoverage.Last!.Value.Sequence, page.WindowCoverage.Last.Value.RecordIndex,
                        coverageBeforeImage!.Value.Sequence, coverageBeforeImage.Value.RecordIndex),
                    Is.GreaterThan(0), "图片消息及回复必须完整纳入 WindowCoverage，不能停留在旧纯文本尾部。");

        var imageUsers = page.Items.OfType<MessageItemViewModel>()
                             .Where(m => m.IsUserMessage && m.ImageInput is not null)
                             .ToArray();
        Assert.That(imageUsers, Has.Length.EqualTo(2), "两条不同图片输入 ID 必须各自保留一次。");
        Assert.That(imageUsers.Select(m => m.ImageInput!.Id).Distinct().Count(), Is.EqualTo(2));
    }

    /// <summary>
    ///     <para>
    ///         Finding 1（淘汰预算与重挂载）：小窗口预算下，已落盘并进入目录的实时图片消息（涵盖普通图片目录与恢复图片目录）
    ///         不得因目录身份不匹配而被永久保护、阻碍窗口淘汰；淘汰后能通过相邻目录窗口重新挂载且同一图片输入 ID 仅展示一次，
    ///         阅读旧历史时真实存在的较新历史仍保持 <see cref="SessionViewModel.HasLaterHistory" /> 为 <see langword="true" />。
    ///     </para>
    ///     <para>
    ///         Finding 1 (eviction budget &amp; remount): under a small window budget, persisted live image messages (in both
    ///         normal and recovery catalogs) must not stay permanently protected from eviction due to identity mismatch;
    ///         once evicted they remount cleanly with each image input shown once, while reading older history keeps
    ///         <see cref="SessionViewModel.HasLaterHistory" /> <see langword="true" />.
    ///     </para>
    /// </summary>
    [Test]
    public async Task LiveImageMessage_UnderSmallWindowBudget_CanBeEvictedAndRemountedWithoutPermanentProtection()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root, supportsImageInput : true);

        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "reply 1" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "reply 2" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "reply 3" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.IsSelected = true;

        // 强制小顶层预算（保留 3 个顶层项：首轮用户+过程组+最终回复可完整容纳，第 2 轮完成后首轮图片用户消息必须被淘汰）。
        page.TestHistoryBudget = new HistoryBudget(FullTimelineRecords: 3, WindowRecords: 4, WindowTopLevelItems: 3,
                                                   WindowBodyBytes: 32L * 1024 * 1024, GroupItems: 400,
                                                   GroupBodyBytes: 4L * 1024 * 1024);

        await PrepareImageDraftAsync(page, "img-turn-1 ");
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        var img1Id = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsUserMessage && m.ImageInput is not null).ImageInput!.Id;

        page.Draft = "text-turn-2";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        page.Draft = "text-turn-3";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        // 此时图片消息在最旧端且已落盘入目录：不得因为目录身份不匹配而被 IsProtectedFromEviction 永久卡住！
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.ImageInput?.Id == img1Id), Is.False,
                    "已落盘入目录的图片消息在小预算下必须能够按预算被淘汰，不得被永久误保护。");
        Assert.That(page.HasEarlierHistory, Is.True);
        Assert.That(page.HasLaterHistory, Is.False, "当前窗口停留在真实尾部，HasLaterHistory 必须为 false。");

        // 向上滚动至顶部预取更早历史：图片消息必须重新挂载且不重复，同时窗口淘汰尾部使 HasLaterHistory = true。
        page.UpdateViewport(new TimelineViewport(600, 0, 2000, null, null));
        await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        var mountedImg = page.Items.OfType<MessageItemViewModel>().Where(m => m.ImageInput?.Id == img1Id).ToArray();
        Assert.That(mountedImg, Has.Length.EqualTo(1), "淘汰后的图片消息必须能从目录重新挂载且只出现一次。");
        Assert.That(page.HasLaterHistory, Is.True, "阅读旧历史时真实存在较新历史，HasLaterHistory 必须保持 true。");
    }

    /// <summary>
    ///     <para>
    ///         Finding 1（Headless 滚动联动）：真实 <see cref="BottomFollowScrollViewer" /> 绑定
    ///         <see cref="SessionViewModel.HasLaterHistory" /> 后，用户在底部发送图片消息并完成 <c>SettleHistoryBudgetAsync</c>
    ///         时追底意图不得被意外关闭；用户主动上滚离开底部后，后续目录刷新也不得强制恢复追底。
    ///     </para>
    ///     <para>
    ///         Finding 1 (Headless scroll integration): with a real <see cref="BottomFollowScrollViewer" /> bound to
    ///         <see cref="SessionViewModel.HasLaterHistory" />, completing an image turn and <c>SettleHistoryBudgetAsync</c>
    ///         while at the bottom must keep bottom-follow enabled, whereas manually scrolling away from the bottom must
    ///         stay unfollowed across later catalog refreshes.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ImageMessageCatalogSettle_HeadlessBottomFollowStaysEnabledAndRespectsManualScrollUp()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root, supportsImageInput : true);
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "reply 1" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "reply 2" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "reply 3" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.IsSelected = true;

        var                       state  = new HeadlessFollowState();
        Window?                   window = null;
        BottomFollowScrollViewer? viewer = null;
        StackPanel?               panel  = null;
        var                       sync   = new object();

        void PushUiState()
        {
            var hasLater = page.HasLaterHistory;
            var count    = page.Items.Count;
            lock (sync)
            {
                SharedSession.Value.Dispatch(() =>
                {
                    if (window is null || panel is null || viewer is null) return true;
                    state.HasLaterHistory = hasLater;
                    while (panel.Children.Count < count)
                        panel.Children.Add(new Border { Height = 90, Width = 500 });
                    while (panel.Children.Count > count)
                        panel.Children.RemoveAt(panel.Children.Count - 1);
                    viewer.UpdateLayout();
                    Layout(window);
                    return true;
                }, CancellationToken.None).GetAwaiter().GetResult();
            }
        }

        await SharedSession.Value.Dispatch(() =>
        {
            window = new Window { Width = 640, Height = 480 };
            panel  = new StackPanel();
            viewer = new BottomFollowScrollViewer
            {
                Height                      = 180,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content                     = panel,
                DataContext                 = state
            };
            viewer.Bind(BottomFollowScrollViewer.HasLaterHistoryProperty,
                        new Binding(nameof(HeadlessFollowState.HasLaterHistory)));
            window.Content = viewer;
            window.Show();
            Layout(window);
            return true;
        }, CancellationToken.None);

        page.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SessionViewModel.HasLaterHistory)) PushUiState();
        };
        page.Items.CollectionChanged += (_, _) => PushUiState();

        try
        {
            // 1. 纯文本首轮并加载目录，使窗口完整覆盖并产生可滚动高度。
            page.Draft = "first text";
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await page.LoadHistoryAsync();
            PushUiState();

            // 2. 用户在底部发送图片轮次：结束后 HasLaterHistory 保持 false，追底保持开启。
            await PrepareImageDraftAsync(page, "img prompt ");
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            PushUiState();

            double manualOffset = 0;
            await SharedSession.Value.Dispatch(() =>
            {
                Layout(window!);
                var bottomAfterImage = Math.Max(0, viewer!.Extent.Height - viewer.Viewport.Height);
                Assert.That(bottomAfterImage, Is.GreaterThan(20), "前置：内容高度必须大于视口高度以便验证滚动与追底。");
                Assert.That(viewer.HasLaterHistory, Is.False, "图片轮次完成并刷新目录后，HasLaterHistory 必须保持 false。");
                var isFollowing = (bool)typeof(BottomFollowScrollViewer)
                    .GetField("_isFollowing", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(viewer)!;
                Assert.That(isFollowing, Is.True, "图片消息目录刷新不得错误关闭 BottomFollowScrollViewer 的追底意图。");
                Assert.That(viewer.Offset.Y, Is.EqualTo(bottomAfterImage).Within(1.5),
                            "图片轮次完成并刷新目录后，用户仍应保持在底部追底。");

                // 3. 用户主动上滚离开底部：下一轮完成与目录刷新不得强制拉回底部。
                var presenter = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
                var pointer   = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
                presenter.RaiseEvent(new PointerWheelEventArgs(presenter, pointer, window!, default, 0, default,
                                                               KeyModifiers.None, new Vector(0, 3)));
                Dispatcher.UIThread.RunJobs();
                manualOffset = viewer.Offset.Y;
                Assert.That(manualOffset, Is.LessThan(bottomAfterImage - 1));
                return true;
            }, CancellationToken.None);

            page.Draft = "third turn after scroll up";
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            PushUiState();

            await SharedSession.Value.Dispatch(() =>
            {
                Layout(window!);
                Assert.That(viewer!.Offset.Y, Is.EqualTo(manualOffset).Within(1.5),
                            "用户主动离开底部后，目录刷新与新消息不得强制恢复追底。");
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            await SharedSession.Value.Dispatch(() =>
            {
                if (window is not null)
                {
                    window.Content = null;
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }

                window = null;
                viewer = null;
                panel  = null;
                return true;
            }, CancellationToken.None);
        }
    }

    private sealed class HeadlessFollowState : System.ComponentModel.INotifyPropertyChanged
    {
        private bool _hasLaterHistory;

        public bool HasLaterHistory
        {
            get => _hasLaterHistory;
            set
            {
                if (_hasLaterHistory == value) return;
                _hasLaterHistory = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasLaterHistory)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    // ---------- Finding 2（P3）：未绑定纯文本投影在正式历史追加与 Run 结束后不得重新出现 ----------

    /// <summary>
    ///     <para>
    ///         Finding 2（真实 MCP discovery 端到端）：含图 Run 在 MCP discovery 阻塞期间提交两条同正文纯文本补充
    ///         （正式 history 尚未写入），经缓存淘汰与重载使目录进入恢复路径；随后分别验证 discovery 正常完成、取消
    ///         与失败收尾——同一目录实例经 <c>EnsureFreshAsync()</c> 增量刷新且 Run 结束后再次读取或淘汰重载，
    ///         绝不得把旧未绑定来源投影与正式历史同时挂载出重复气泡。
    ///     </para>
    ///     <para>
    ///         Finding 2 (real MCP discovery end-to-end): during blocked MCP discovery in an image run, two same-body
    ///         plain-text amendments persist without formal history and a cache eviction/reload builds a recovery
    ///         catalog; after discovery completes (as well as cancel/fail outcomes), refreshing the same catalog
    ///         instance via <c>EnsureFreshAsync()</c> and reading/reloading after run end must never mount stale
    ///         unbound projections alongside formal history.
    ///     </para>
    /// </summary>
    [TestCase("complete")]
    [TestCase("cancel")]
    [TestCase("fail")]
    public async Task UnboundPlainTextAmendmentsDuringMcpDiscovery_DoNotDuplicateAfterFormalHistoryAppendAndRunEnd(string outcome)
    {
        using var root             = new TestTempDir();
        var       fixture          = await Fixture.CreateAsync(root.Root);
        var       discoveryBlocked = Signal();
        var       releaseDiscovery = Signal();
        var       turnCommitted    = Signal();

        var mcpProvider = new ScriptedMcpToolProvider(async (_, token) =>
        {
            discoveryBlocked.TrySetResult();
            await releaseDiscovery.Task.WaitAsync(token).ConfigureAwait(false);
            if (outcome == "fail") throw new InvalidOperationException("simulated discovery failure");
            return new EmptyMcpToolSet();
        });

        var model = new ScriptedInterruptModel([
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "answer after discovery" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        SessionViewModel? page = null;
        var batcher = new StreamingEventBatcher(updates =>
        {
            foreach (var update in updates) page!.ApplyLiveEvent(update);
            return ValueTask.CompletedTask;
        });
        var sink    = new DesktopEventSink(update => batcher.PublishAsync(update), new Dictionary<string, string>(), false);
        var session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.First, Fixture.Identity);
        var options = new TinyHarness.Core.Models.Agent.AgentOptions
        {
            Model                     = Fixture.Identity.ModelId,
            MaxAgentSteps             = 4,
            DefaultToolTimeoutSeconds = 10,
            Context                   = new TinyHarness.Core.Models.Context.ContextOptions()
        };
        var writer      = await DesktopSessionHistory.WriterAsync(fixture.Store, session.Id);
        var permissions = new TinyHarness.Core.Services.Permissions.PermissionEngine(fixture.First);
        using var host = new ChatSessionHost(
            session, new ConversationContext(options.Context), options, model,
            new TinyHarness.Core.Services.Tools.ToolRegistry([]), "offline test prompt", permissions : permissions,
            events : sink, sessionWriter : writer, mcpTools : mcpProvider);
        await host.ChangeModelAsync(new SessionModelBinding(Fixture.Identity, model, options.Context, null, null, null,
                                                            null, false) { SupportsImageInput = true },
                                    CancellationToken.None);
        host.UserTurnCommitted += () => turnCommitted.TrySetResult();

        await using var manager   = new DesktopSessionManager();
        var             approvals = new DesktopApprovalProvider(_ => ValueTask.CompletedTask, text => text);
        var             runtime   = new DesktopSession(host, approvals);
        page = new SessionViewModel(manager, fixture.Factory, fixture.First, session.Id, fixture.Store,
                                    dispatch : action =>
                                    {
                                        action();
                                        return ValueTask.CompletedTask;
                                    });
        typeof(SessionViewModel).GetField("_runtime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .SetValue(page, runtime);
        page.IsSelected = true;

        // 1. 发送含图首发消息并阻塞在 MCP discovery（此时正式 history 尚未写入）。
        await PrepareImageDraftAsync(page, "img-start ");
        await page.SendAsync();
        await turnCommitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await discoveryBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 2. 在 MCP discovery 阻塞期间连续提交两条同正文纯文本补充：run-amendment 落盘，但正式 history 推迟写入。
        page.Draft = "继续";
        await page.SendAsync();
        page.Draft = "继续";
        await page.SendAsync();
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.IsPendingConfirmation), Is.EqualTo(3));

        // 3. 阻塞期间触发真实缓存淘汰并重载，使当前 SessionHistoryCatalog 实例进入 RequiresRecovery 并包含未绑定投影。
        EvictViaRealSessionSwitches(page, manager, fixture);
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        var activeCatalog = page.CatalogForTests!;
        Assert.That(activeCatalog.FullScanCount, Is.Zero);
        var inputs = activeCatalog.SnapshotEntries().Entries.Where(e => e.Kind == SessionHistoryKind.User).ToArray();
        Assert.That(inputs, Has.Length.EqualTo(3));
        Assert.That(inputs.All(e => !e.IsProjectedInput && e.SourceSequence == e.Sequence && e.Sequence > 0), Is.True,
                    "v3 在发布实时事件之前就应持久化三条正式输入。");
        // 待确认占位存在期间，未绑定投影被跳过，仍为 3 条待确认气泡。
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).Count(), Is.EqualTo(3));

        // 4. 解除 MCP discovery（分别覆盖完成、取消、失败），宿主补写并发布正式 history，Run 结束并调用 SettleHistoryBudgetAsync。
        if (outcome == "cancel") page.CancelCommand.Execute(null);
        else releaseDiscovery.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();

        Assert.That(page.IsRunning, Is.False);
        Assert.That(ReferenceEquals(page.CatalogForTests, activeCatalog), Is.True, "Run 收尾应在同一目录实例上增量刷新。");

        // 5. Run 结束后直接从同一目录实例再次读取窗口并应用，以及再次淘汰并重新加载，均不得重新冒出未绑定重复气泡！
        var postRunWindow = await activeCatalog.ReadSegmentedWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryPagingLimits.MaxPageBytes),
            CancellationToken.None);
        Assert.That(postRunWindow.Items.Count(item => item.Kind == SessionHistoryKind.User), Is.EqualTo(3),
                    "同一目录实例在 EnsureFreshAsync 后不得同时保留未绑定来源投影和正式历史记录。");
        page.ApplyHistoryBatch(postRunWindow.Items);
        var usersAfterReapply = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(usersAfterReapply, Has.Length.EqualTo(3), "Run 结束后再次读取目录不得产生重复用户消息。");
        Assert.That(usersAfterReapply.Count(m => m.Content == "继续"), Is.EqualTo(2));
        Assert.That(usersAfterReapply.Select(m => m.Id).Distinct().Count(), Is.EqualTo(3));
        Assert.That(usersAfterReapply.All(m => !m.IsPendingConfirmation), Is.True);
        Assert.That(page.HasEarlierHistory, Is.False);
        Assert.That(page.HasLaterHistory, Is.False);

        // 再次缓存淘汰并重载。
        EvictViaRealSessionSwitches(page, manager, fixture);
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray(), Has.Length.EqualTo(3));
    }

    /// <summary>
    ///     <para>
    ///         Finding 2（异步旧快照竞态）：在正式 history 落盘前已建立旧目录窗口快照（含未绑定纯文本投影），随后正式
    ///         history 实时确认且 Run 结束（<see cref="SessionViewModel.IsRunning" /> 变为 <see langword="false" />），
    ///         最后旧窗口才提交到 Desktop——旧未绑定投影不得再挂载成重复气泡；而真实从未落盘正式历史的输入仍正常显示。
    ///     </para>
    ///     <para>
    ///         Finding 2 (stale-window race): when an older window snapshot carrying an unbound plain-text projection is
    ///         captured before formal history arrives, then formal history confirms live and the run ends before that
    ///         stale window commits, the stale unbound projection must not mount as a duplicate bubble, while genuinely
    ///         missing historical inputs still display.
    ///     </para>
    /// </summary>
    [Test]
    public async Task StaleWindowWithUnboundProjection_CommittedAfterFormalHistoryAndRunEnd_DoesNotDuplicate()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       token   = TestContext.CurrentContext.CancellationToken;

        var sessionId = Guid.NewGuid().ToString("N");
        var turnId    = Guid.NewGuid().ToString("N");
        var runId     = Guid.NewGuid().ToString("N");
        var img1      = SinglePreparedImageInput("img-turn ");
        var fact1     = new SessionImageInputFact(SessionImageInputFact.SchemaName, turnId, null, 0, img1.Input);
        var session   = new ChatSession(sessionId, fixture.First, Fixture.Identity);
        var turn      = new SessionTurn(turnId, fact1.ValidateAndGetText()) { ImageInput = fact1 };
        turn.AddRun(new SessionRun(runId, sessionId, turnId));
        session.AddTurn(turn);

        using var writer = await DesktopSessionHistory.WriterAsync(fixture.Store, sessionId);
        await writer.SaveImagesAsync(img1, token);
        await writer.CommitBeforeMcpApprovalAsync(session, new ConversationContext(), token);
        await writer.AppendRecordsAsync([AmendmentLogRecord(turnId, runId, "补充A")], token);

        // 1. 捕获正式 history 落盘前的旧目录窗口快照（UpperSequence 停留在 run-amendment 批次）。
        var staleCatalog = (await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), sessionId, token))!;
        var staleWindow  = await staleCatalog.ReadSegmentedWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(staleWindow.Items.Count(i => i.Kind == SessionHistoryKind.User && !i.IsProjectedInput), Is.EqualTo(2));
        var original = staleWindow.Items;
        staleWindow = staleWindow with { Items = original.Select(item => item with { IsProjectedInput = true }).ToArray() };

        // 2. 随后正式 history 落盘并经实时事件确认，且 Run 结束（IsRunning = false）。
        var formalInit = original[0];
        var formalA = original[1];

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        SetRunning(page);
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : formalInit));
        page.ApplyLiveEvent(new DesktopEvent("state", runId, "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : formalA));
        // 模拟 Run 结束。
        SetRunning(page, false);
        typeof(SessionViewModel).GetMethod("ClearActiveRunTracking", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, null);

        // 3. Run 结束后旧窗口才通过 CommitWindow 提交：不得把旧快照里的未绑定 "补充A" 重复挂载！
        typeof(SessionViewModel).GetMethod("CommitWindow", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, [staleWindow, HistoryWindowDirection.Tail]);

        var users = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(users, Has.Length.EqualTo(2), "Run 结束后迟到提交的旧窗口不得把未绑定投影重复挂载在正式历史旁边。");
        Assert.That(users.Select(m => m.Id), Is.EqualTo(new[] { formalInit.Id, formalA.Id }));
    }

    // ---------- Finding 3（P3）：恢复目录不得混用正式历史序号与来源批内位置 ----------

    /// <summary>
    ///     <para>
    ///         Finding 3（真实目录与窗口端到端）：较早轮次触发全局恢复路径；当前轮次依次提交图片补充 A（来源批内位置 1）、
    ///         纯文本补充 B（来源批内位置 0）、同正文纯文本补充 C（来源批内位置 0）与图片补充 D（来源批内位置 1），
    ///         随后它们的正式 history 在同一批次统一补写。验证 Desktop 时间线顺序、强制 <c>SortTimeline()</c>、
    ///         实时与目录混合挂载以及小窗口预算逐页往返均严格保持 A → B → C → D，不颠倒、不重复、不停滞。
    ///     </para>
    ///     <para>
    ///         Finding 3 (real catalog &amp; window end-to-end): an earlier turn triggers global recovery; the current
    ///         turn submits image amendment A (source index 1), text amendment B (source index 0), same-body text
    ///         amendment C (source index 0), and image amendment D (source index 1), all receiving formal history in one
    ///         batch. Verifies exact A → B → C → D order in Desktop items, after forced <c>SortTimeline()</c>, when
    ///         mixing live and catalog items, and across small-budget bidirectional paging without stalling or duplicates.
    ///     </para>
    /// </summary>
    [Test]
    public async Task RecoveryCatalog_SameBatchFormalMixedAmendments_KeepExactOrderAcrossSortLiveMixAndSmallWindowPaging()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       token   = TestContext.CurrentContext.CancellationToken;

        var sessionId = Guid.NewGuid().ToString("N");
        var turn1Id   = Guid.NewGuid().ToString("N");
        var run1Id    = Guid.NewGuid().ToString("N");
        var turn2Id   = Guid.NewGuid().ToString("N");
        var run2Id    = Guid.NewGuid().ToString("N");

        var imgT1 = SinglePreparedImageInput("t1-img ");
        var imgT2 = SinglePreparedImageInput("t2-init ");
        var imgA  = SinglePreparedImageInput("amend-A ");
        var imgD  = SinglePreparedImageInput("amend-D ");

        var factT1 = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, null, 0, imgT1.Input);
        var factT2 = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn2Id, null, 0, imgT2.Input);
        var idA    = Guid.NewGuid().ToString("N");
        var idD    = Guid.NewGuid().ToString("N");
        var factA  = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn2Id, idA, 0, imgA.Input);
        var factD  = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn2Id, idD, 0, imgD.Input);

        var session = new ChatSession(sessionId, fixture.First, Fixture.Identity);
        var turn1   = new SessionTurn(turn1Id, factT1.ValidateAndGetText()) { ImageInput = factT1 };
        turn1.AddRun(new SessionRun(run1Id, sessionId, turn1Id));
        session.AddTurn(turn1);

        SessionHistoryItem formalT2;
        SessionHistoryItem formalA;
        SessionHistoryItem formalB;
        SessionHistoryItem formalC;
        SessionHistoryItem formalD;
        using (var writer = await DesktopSessionHistory.WriterAsync(fixture.Store, sessionId))
        {
            // Turn 1 故意缺少正式 User history，触发全局 RequiresRecovery。
            await writer.SaveImagesAsync(imgT1, token);
            await writer.CommitBeforeMcpApprovalAsync(session, new ConversationContext(), token);
            await writer.AppendRecordsAsync([
                UserHistoryLogRecord(sessionId, turn1Id, run1Id, "t1-reply", kind : SessionHistoryKind.Final)
            ], token);

            turn1.Runs.Single().Finish(new TinyHarness.Core.Models.Agent.AgentResult { Status = TinyHarness.Core.Models.Agent.AgentStatus.Completed });
            await writer.CommitAsync(session, new ConversationContext(), token);

            // Turn 2：依次写入首发 turn、图片补充 A(idx=1)、纯文本 B(idx=0)、同正文纯文本 C(idx=0)、图片补充 D(idx=1)。
            var turn2 = new SessionTurn(turn2Id, factT2.ValidateAndGetText()) { ImageInput = factT2 };
            turn2.AddRun(new SessionRun(run2Id, sessionId, turn2Id));
            session.AddTurn(turn2);
            await writer.SaveImagesAsync(imgT2, token);
            await writer.CommitBeforeMcpApprovalAsync(session, new ConversationContext(), token);

            await writer.SaveImagesAsync(imgA, token);
            await writer.AppendRecordsAsync([
                factA.ToRecord(),
                AmendmentLogRecord(turn2Id, run2Id, factA.ValidateAndGetText(), id : idA, imageInputId : imgA.Input.Id)
            ], token);
            var idB = Guid.NewGuid().ToString("N");
            var idC = Guid.NewGuid().ToString("N");
            await writer.AppendRecordsAsync([AmendmentLogRecord(turn2Id, run2Id, "继续", idB)], token);
            await writer.AppendRecordsAsync([AmendmentLogRecord(turn2Id, run2Id, "继续", idC)], token);
            await writer.SaveImagesAsync(imgD, token);
            await writer.AppendRecordsAsync([
                factD.ToRecord(),
                AmendmentLogRecord(turn2Id, run2Id, factD.ValidateAndGetText(), id : idD, imageInputId : imgD.Input.Id)
            ], token);

            var batch = await PublishDeferredAsync(writer, sessionId, turn2Id, run2Id, token,
                (factT2.ValidateAndGetText(), imgT2.Input, null), (factA.ValidateAndGetText(), imgA.Input, idA),
                ("继续", null, idB), ("继续", null, idC), (factD.ValidateAndGetText(), imgD.Input, idD));
            Assert.That(batch, Has.Length.EqualTo(5));
            (formalT2, formalA, formalB, formalC, formalD) = (batch[0], batch[1], batch[2], batch[3], batch[4]);
            Assert.That(batch.Select(item => item.Text), Is.EqualTo(new[]
            {
                factT2.ValidateAndGetText(), factA.ValidateAndGetText(), "继续", "继续", factD.ValidateAndGetText()
            }));
        }

        var expectedRun2Ids = new[] { formalT2.Id, formalA.Id, formalB.Id, formalC.Id, formalD.Id };

        // 1. 完整加载 + 强制 SortTimeline：顺序必须严格为 T2 -> A -> B -> C -> D。
        await using var manager = new DesktopSessionManager();
        var page = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                        dispatch : action =>
                                        {
                                            action();
                                            return ValueTask.CompletedTask;
                                        });
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        Assert.That(page.CatalogForTests!.FullScanCount, Is.Zero);

        var loadedRun2 = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage && m.RunId == run2Id).ToArray();
        Assert.That(loadedRun2.Select(m => m.Id), Is.EqualTo(expectedRun2Ids),
                    "同批补写的混合补充在恢复目录加载后必须严格保持 T2 -> A -> B -> C -> D 顺序，不得因混用序号与来源批内位置颠倒。");
        page.SortTimeline();
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage && m.RunId == run2Id).Select(m => m.Id),
                    Is.EqualTo(expectedRun2Ids), "强制 SortTimeline() 后顺序必须保持 T2 -> A -> B -> C -> D。");

        // 2. 实时挂载 A 后再加载恢复目录（验证已挂载实时项与目录项坐标对齐，不会把 B/C 排到 A 之前）。
        var mixedPage = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                             dispatch : action =>
                                             {
                                                 action();
                                                 return ValueTask.CompletedTask;
                                             });
        mixedPage.IsSelected = true;
        SetRunning(mixedPage);
        mixedPage.ApplyLiveEvent(new DesktopEvent("state", run2Id, "运行中"));
        mixedPage.ApplyLiveEvent(new DesktopEvent("history", run2Id, History : formalA));
        await mixedPage.LoadHistoryAsync();
        mixedPage.SortTimeline();
        Assert.That(mixedPage.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage && m.RunId == run2Id).Select(m => m.Id),
                    Is.EqualTo(expectedRun2Ids), "实时已挂载项与目录恢复项混合后仍须保持 T2 -> A -> B -> C -> D 顺序。");

        // 3. 小预算窗口逐页前插与尾部补齐：不能因混用坐标导致重复读取、错误停滞或漏项。
        var paged = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                         dispatch : action =>
                                         {
                                             action();
                                             return ValueTask.CompletedTask;
                                         });
        paged.TestHistoryBudget = new HistoryBudget(FullTimelineRecords: 2, WindowRecords: 2, WindowTopLevelItems: 2,
                                                    WindowBodyBytes: 32L * 1024 * 1024, GroupItems: 400,
                                                    GroupBodyBytes: 4L * 1024 * 1024);
        paged.IsSelected = true;
        await paged.LoadHistoryAsync();
        Assert.That(paged.HasEarlierHistory, Is.True);
        Assert.That(paged.HasLaterHistory, Is.False);

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        paged.Items.CollectionChanged += (_, args) =>
        {
            if (args.NewItems is null) return;
            foreach (var added in args.NewItems.OfType<MessageItemViewModel>()) seenIds.Add(added.Id);
        };
        foreach (var msg in paged.Items.OfType<MessageItemViewModel>()) seenIds.Add(msg.Id);
        // 连续向上滚动直到到达起点（每一步都应严格推进覆盖，不因混用坐标提前停滞）。
        for (var step = 0; step < 10 && paged.HasEarlierHistory; step++)
        {
            paged.UpdateViewport(new TimelineViewport(600, 0, 2000, null, null));
            await paged.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var msg in paged.Items.OfType<MessageItemViewModel>()) seenIds.Add(msg.Id);
            // 每次前插后当前挂载项自身必须按目录正序排列。
            var mountedRun2 = paged.Items.OfType<MessageItemViewModel>()
                                   .Where(m => m.IsUserMessage && m.RunId == run2Id)
                                   .Select(m => m.Id)
                                   .ToArray();
            var expectedSlice = expectedRun2Ids.Where(id => mountedRun2.Contains(id)).ToArray();
            Assert.That(mountedRun2, Is.EqualTo(expectedSlice));
        }

        Assert.That(paged.HasEarlierHistory, Is.False, "小预算连续向前翻页必须能够顺利推进到真实起点，不得因混用坐标卡死。");
        Assert.That(seenIds, Is.SupersetOf(expectedRun2Ids), "逐页遍历必须完整覆盖 Turn 2 的全部 5 条用户消息。");
        Assert.That(paged.HasLaterHistory, Is.True);

        // 再从起点滚回底部（尾部补齐 Later）：必须顺利恢复到真实尾部并保持顺序一致。
        for (var step = 0; step < 10 && paged.HasLaterHistory; step++)
        {
            paged.UpdateViewport(new TimelineViewport(600, 1400, 2000, null, null));
            await paged.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(10));
            var mountedRun2 = paged.Items.OfType<MessageItemViewModel>()
                                   .Where(m => m.IsUserMessage && m.RunId == run2Id)
                                   .Select(m => m.Id)
                                   .ToArray();
            var expectedSlice = expectedRun2Ids.Where(id => mountedRun2.Contains(id)).ToArray();
            Assert.That(mountedRun2, Is.EqualTo(expectedSlice));
        }

        Assert.That(paged.HasLaterHistory, Is.False, "小预算向尾部补齐必须顺利回到真实尾部。");
        Assert.That(paged.Items.OfType<MessageItemViewModel>().Any(m => m.Id == formalD.Id), Is.True);
    }

    /// <summary>
    ///     <para>
    ///         综合回归（Finding 1 + 2 + 3）：恢复目录中，较早轮次真实缺史的含图输入必须持续保留，当前轮次的首条
    ///         消息与两条补充正文完全相同且混有图片补充时各自保留独立身份与严格顺序，且在小窗口预算下恢复目录中
    ///         的图片消息同样可被正常淘汰并无重复重挂载。
    ///     </para>
    ///     <para>
    ///         Combined regression (Findings 1 + 2 + 3): in a recovery catalog, a genuinely missing earlier image turn
    ///         remains visible, a current turn whose initial message and two amendments share the same body alongside an
    ///         image amendment preserves distinct identities and exact order, and recovery-catalog image messages evict
    ///         and remount cleanly without duplication under a small budget.
    ///     </para>
    /// </summary>
    [Test]
    public async Task RecoveryCatalog_ImageEvictionRemountAndSameTextFirstWithAmendments_StayConsistent()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       token   = TestContext.CurrentContext.CancellationToken;

        var sessionId = Guid.NewGuid().ToString("N");
        var turn1Id   = Guid.NewGuid().ToString("N");
        var run1Id    = Guid.NewGuid().ToString("N");
        var turn2Id   = Guid.NewGuid().ToString("N");
        var run2Id    = Guid.NewGuid().ToString("N");

        var imgT1    = SinglePreparedImageInput("missing-history-img ");
        var imgAmend = SinglePreparedImageInput("turn2-img-amend ");
        var factT1   = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, null, 0, imgT1.Input);
        var idImg    = Guid.NewGuid().ToString("N");
        var factImg  = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn2Id, idImg, 0, imgAmend.Input);

        var session = new ChatSession(sessionId, fixture.First, Fixture.Identity);
        var turn1   = new SessionTurn(turn1Id, factT1.ValidateAndGetText()) { ImageInput = factT1 };
        turn1.AddRun(new SessionRun(run1Id, sessionId, turn1Id));
        session.AddTurn(turn1);

        SessionHistoryItem formalFirst;
        SessionHistoryItem formalA1;
        SessionHistoryItem formalImg;
        SessionHistoryItem formalA2;
        using (var writer = await DesktopSessionHistory.WriterAsync(fixture.Store, sessionId))
        {
            // Turn 1 真实缺少正式 User history（触发全局 RequiresRecovery 并必须持续保留展示）。
            await writer.SaveImagesAsync(imgT1, token);
            await writer.CommitBeforeMcpApprovalAsync(session, new ConversationContext(), token);
            await writer.AppendRecordsAsync([
                UserHistoryLogRecord(sessionId, turn1Id, run1Id, "t1-final", kind : SessionHistoryKind.Final)
            ], token);

            turn1.Runs.Single().Finish(new TinyHarness.Core.Models.Agent.AgentResult { Status = TinyHarness.Core.Models.Agent.AgentStatus.Completed });
            await writer.CommitAsync(session, new ConversationContext(), token);

            // Turn 2：首条消息正文为“继续”，随后两条纯文本补充也为“继续”，中间夹带一条图片补充，全部同批补写正式 history。
            var turn2 = new SessionTurn(turn2Id, "继续");
            turn2.AddRun(new SessionRun(run2Id, sessionId, turn2Id));
            session.AddTurn(turn2);
            await writer.CommitBeforeMcpApprovalAsync(session, new ConversationContext(), token);
            var idA1 = Guid.NewGuid().ToString("N");
            var idA2 = Guid.NewGuid().ToString("N");
            await writer.AppendRecordsAsync([AmendmentLogRecord(turn2Id, run2Id, "继续", idA1)], token);
            await writer.SaveImagesAsync(imgAmend, token);
            await writer.AppendRecordsAsync([
                factImg.ToRecord(),
                AmendmentLogRecord(turn2Id, run2Id, factImg.ValidateAndGetText(), id : idImg, imageInputId : imgAmend.Input.Id)
            ], token);
            await writer.AppendRecordsAsync([AmendmentLogRecord(turn2Id, run2Id, "继续", idA2)], token);
            var batch = await PublishDeferredAsync(writer, sessionId, turn2Id, run2Id, token,
                ("继续", null, null), ("继续", null, idA1), (factImg.ValidateAndGetText(), imgAmend.Input, idImg),
                ("继续", null, idA2));

            using var timeline = await DesktopSessionHistory.TimelineWriterAsync(fixture.Store, sessionId, reopen : true);
            await timeline.AppendTimelineAsync([UserHistoryLogRecord(sessionId, turn2Id, run2Id, "t2-final",
                                                                     kind : SessionHistoryKind.Final)], token);
            Assert.That(batch, Has.Length.EqualTo(4));
            (formalFirst, formalA1, formalImg, formalA2) = (batch[0], batch[1], batch[2], batch[3]);
            Assert.That(batch.Select(item => item.Text), Is.EqualTo(new[] { "继续", "继续", factImg.ValidateAndGetText(), "继续" }));
        }

        await using var manager = new DesktopSessionManager();
        var fullPage = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                            dispatch : action =>
                                            {
                                                action();
                                                return ValueTask.CompletedTask;
                                            });
        fullPage.IsSelected = true;
        await fullPage.LoadHistoryAsync();
        Assert.That(fullPage.CatalogForTests!.FullScanCount, Is.Zero);

        var allUsers = fullPage.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(allUsers, Has.Length.EqualTo(5), "缺史 Turn 1 必须保留，Turn 2 首条与全部补充各自独立展示。");
        Assert.That(allUsers[0].ImageInput?.Id, Is.EqualTo(imgT1.Input.Id), "真实缺少正式历史的含图 Turn 1 必须继续保留。");
        Assert.That(allUsers.Skip(1).Select(m => m.Id),
                    Is.EqualTo(new[] { formalFirst.Id, formalA1.Id, formalImg.Id, formalA2.Id }));
        Assert.That(fullPage.HasEarlierHistory, Is.False);
        Assert.That(fullPage.HasLaterHistory, Is.False);

        // 小预算下验证恢复目录中的图片消息也能正常淘汰并无重复重挂载。
        var smallPage = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                             dispatch : action =>
                                             {
                                                 action();
                                                 return ValueTask.CompletedTask;
                                             });
        smallPage.TestHistoryBudget = new HistoryBudget(FullTimelineRecords: 2, WindowRecords: 2, WindowTopLevelItems: 2,
                                                        WindowBodyBytes: 32L * 1024 * 1024, GroupItems: 400,
                                                        GroupBodyBytes: 4L * 1024 * 1024);
        smallPage.IsSelected = true;
        await smallPage.LoadHistoryAsync();
        Assert.That(smallPage.HasEarlierHistory, Is.True);
        Assert.That(smallPage.HasLaterHistory, Is.False);
        Assert.That(smallPage.Items.OfType<MessageItemViewModel>().Any(m => m.ImageInput?.Id == imgT1.Input.Id), Is.False);

        // 滚向起点：恢复目录中的两张图片都能重新挂载且各自只出现一次。
        var observedImgT1    = 0;
        var observedImgAmend = 0;
        smallPage.Items.CollectionChanged += (_, args) =>
        {
            if (args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add || args.NewItems is null)
                return;
            foreach (var msg in args.NewItems.OfType<MessageItemViewModel>())
            {
                if (msg.ImageInput?.Id == imgT1.Input.Id) observedImgT1++;
                if (msg.ImageInput?.Id == imgAmend.Input.Id) observedImgAmend++;
            }
        };
        smallPage.UpdateViewport(new TimelineViewport(600, 0, 2000, null, null));
        await smallPage.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(smallPage.HasEarlierHistory, Is.False);
        Assert.That(smallPage.HasLaterHistory, Is.True);
        Assert.That(observedImgT1, Is.EqualTo(1));
        Assert.That(observedImgAmend, Is.EqualTo(1));
        Assert.That(smallPage.Items.OfType<MessageItemViewModel>().Count(m => m.ImageInput?.Id == imgT1.Input.Id), Is.EqualTo(1));
    }

    private static async Task<SessionHistoryItem[]> PublishDeferredAsync(
        TinyHarness.Core.Services.Persistence.ContentStore.SessionContentLockedWriter writer,
        string sessionId, string turnId, string runId, CancellationToken token,
        params (string Text, UserImageInput? Image, string? Amendment)[] inputs)
    {
        var records = inputs.Select(input =>
        {
            var id = input.Image is not null ? SessionHistoryItem.ImageInputDisplayId(sessionId, input.Image.Id)
                : input.Amendment is null ? $"{sessionId}:turn:{turnId}:user" : $"{sessionId}:amend:{input.Amendment}";
            var record = UserHistoryLogRecord(sessionId, turnId, runId, input.Text, imageInput : input.Image);
            var item = DeserializeHistory(record) with { Id = id };
            return record with { Payload = JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem) };
        }).ToArray();
        var published = (await writer.AppendRecordsAsync(records, token)).Select(DeserializeHistory).ToArray();
        Assert.That(published.Select(item => item.Id), Is.EqualTo(records.Select(record => DeserializeHistory(record).Id)));
        Assert.That(published.Select(item => item.Sequence), Is.Ordered.Ascending.And.Unique);
        return published;
    }

    private static PreparedUserImageInput SinglePreparedImageInput(string leadingText)
    {
        const string pngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC";
        var          bytes     = Convert.FromBase64String(pngBase64);
        var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", bytes.Length,
                                            Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, 1);
        ImmutableArray<UserInputPart> parts = string.IsNullOrEmpty(leadingText)
            ? [UserInputPart.FromImage(image.Id)]
            : [UserInputPart.FromText(leadingText), UserInputPart.FromImage(image.Id)];
        return new PreparedUserImageInput(new UserImageInput(Guid.NewGuid(), parts, [image]),
                                          ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty.Add(
                                              image.Id, ImmutableArray.CreateRange(bytes)));
    }
}
