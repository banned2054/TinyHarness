using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

public sealed partial class DesktopLiveFeedbackTests
{
    // ---------- Review6 F1（P2）：自动前插历史与实时消息交错时不得误置 HasLaterHistory 或关闭追底 ----------

    /// <summary>
    ///     <para>
    ///         Review6 F1（自动前插 + 实时历史交错，涵盖纯文本与图片消息）：在超过两页但未超完整时间线预算的会话中，
    ///         首屏加载尾部后自动前插 <c>Earlier</c> 期间，新正式历史（纯文本或图片）落盘并实时挂载（窗口未超预算）。
    ///         后续 <c>Earlier</c> 触发 <c>EnsureFreshAsync()</c> 推进目录版本时，全程 <see cref="SessionViewModel.HasLaterHistory" />
    ///         不得出现 <see langword="true" />，且覆盖边界准确推进至该实时消息。
    ///     </para>
    ///     <para>
    ///         Review6 F1 (auto-prepend + live history interleaving for both plain text and image messages): in a session
    ///         exceeding two pages yet within full-timeline budget, when a new formal history item (plain text or image)
    ///         persists and mounts live during an in-flight <c>Earlier</c> read while staying within budget, the next
    ///         <c>Earlier</c> refresh via <c>EnsureFreshAsync()</c> must never flip
    ///         <see cref="SessionViewModel.HasLaterHistory" /> to <see langword="true" /> and must advance coverage to
    ///         the live item.
    ///     </para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AutoPrependEarlier_WhenLiveTextOrImageHistoryMountsBelowBudget_NeverFlipsHasLaterHistory(
        bool liveIsImage)
    {
        using var root      = new TestTempDir();
        var       fixture   = await Fixture.CreateAsync(root.Root, supportsImageInput : true);
        var       token     = TestContext.CurrentContext.CancellationToken;
        var       sessionId = Guid.NewGuid().ToString("N");

        var session = new ChatSession(sessionId, fixture.First, Fixture.Identity);
        using var writer = await DesktopSessionHistory.TimelineWriterAsync(fixture.Store, sessionId);
        await writer.CommitAsync(session, new ConversationContext(), token);

        // 写入 410 条小记录（82 轮 × 5 条：User + 3×Process + Final = 410 条记录，仅 246 个顶层项，
        // 超过两页 400 条且严格低于默认 600 顶层项 / 2400 记录完整时间线预算），使首屏后触发两次自动 Earlier 前插。
        var seedRecords = new List<SessionLogRecord>(410);
        for (var turn = 0; turn < 82; turn++)
        {
            var tid = $"t-{turn}";
            var rid = $"r-{turn}";
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"user-{turn}", kind : SessionHistoryKind.User));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"step-{turn}-1", kind : SessionHistoryKind.Process));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"step-{turn}-2", kind : SessionHistoryKind.Process));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"step-{turn}-3", kind : SessionHistoryKind.Process));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"final-{turn}", kind : SessionHistoryKind.Final));
        }

        await writer.AppendTimelineAsync(seedRecords, token);

        await using var manager             = new DesktopSessionManager();
        var             firstEarlierEntered = Signal();
        var             releaseFirstEarlier = Signal();
        var             pageReads           = 0;

        var controlled = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                              dispatch : action =>
                                              {
                                                  action();
                                                  return ValueTask.CompletedTask;
                                              });
        controlled.IsSelected = true;
        await controlled.EnsureMetadataLoadedAsync();
        controlled.CatalogForTests!.TestPageGate = async ct =>
        {
            var readNo = Interlocked.Increment(ref pageReads);
            if (readNo == 2)
            {
                firstEarlierEntered.TrySetResult();
                await releaseFirstEarlier.Task.WaitAsync(ct);
            }
        };

        var hasLaterValues = new List<bool>();
        controlled.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SessionViewModel.HasLaterHistory))
                hasLaterValues.Add(controlled.HasLaterHistory);
        };

        // 启动 LoadHistoryAsync：Tail 立即完成，随后自动前插第 1 次 Earlier 卡在 TestPageGate。
        controlled.UpdateViewport(new TimelineViewport(600, 0, 600, null, null));
        var loadTask = controlled.LoadHistoryAsync();
        await firstEarlierEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(controlled.HasEarlierHistory, Is.True);
        Assert.That(controlled.HasLaterHistory, Is.False);

        // 2. 在第 1 次 Earlier 异步读取进行期间，落盘新正式历史并通过实时事件入口挂载（保持未超窗口预算）。
        var                liveTurnId = Guid.NewGuid().ToString("N");
        var                liveRunId  = Guid.NewGuid().ToString("N");
        SessionHistoryItem liveItem;
        if (liveIsImage)
        {
            var img  = SinglePreparedImageInput("live-img ");
            var fact = new SessionImageInputFact(SessionImageInputFact.SchemaName, liveTurnId, null, 0, img.Input);
            await writer.SaveImagesAsync(img, token);
            var metadata = new SessionContentImageInputFact(img.Input.Id.ToString("N"), 0,
                fact.ToRecord().Payload.GetRawText(), img.Input.Attachments.Select(a =>
                    new SessionContentImageAttachmentInput(a.Id.ToString("N"),
                        SessionContentAttachmentStore.GetCanonicalRelativePath(sessionId, a.Id.ToString("N")),
                        a.MimeType, a.ByteLength, a.Sha256.ToLowerInvariant())).ToArray());
            var displayId = SessionHistoryItem.ImageInputDisplayId(sessionId, img.Input.Id);
            var receipt = await writer.CommitRecorderBatchAsync([
                new StartTurnWithUserMessageFact(liveTurnId, 82, fact.ValidateAndGetText(), "live", 0, displayId,
                                                 "live-turn", liveRunId, 0, ImageInput : metadata, DeferProtocol : true)
            ], 0, null, token);
            liveItem = DeserializeHistory(UserHistoryLogRecord(sessionId, liveTurnId, liveRunId, fact.ValidateAndGetText(),
                                                               imageInput : img.Input)) with
            {
                Id = displayId, Sequence = receipt.CommitPosition
            };
        }
        else
        {
            var batch = await writer.AppendTimelineAsync([
                UserHistoryLogRecord(sessionId, liveTurnId, liveRunId, "live-text-411")
            ], token);
            liveItem = DeserializeHistory(batch[0]);
        }

        SetRunning(controlled);
        controlled.ApplyLiveEvent(new DesktopEvent("state", liveRunId, "运行中"));
        controlled.ApplyLiveEvent(new DesktopEvent("history", liveRunId, History : liveItem));

        // 3. 放行第 1 次 Earlier：提交后自动发起第 2 次 Earlier，其内部的 EnsureFreshAsync 将推进 CatalogVersion。
        releaseFirstEarlier.TrySetResult();
        await loadTask.WaitAsync(TimeSpan.FromSeconds(10));
        await controlled.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(10));

        // 4. 全程 HasLaterHistory 绝不得出现哪怕一次 true，且全部 82 轮历史与新实时消息完整挂载无重复。
        Assert.That(hasLaterValues, Has.None.EqualTo(true),
                    "自动前插期间新正式历史已连续实时挂载且未超预算，目录版本推进时绝不得短暂将 HasLaterHistory 误置为 true。");
        Assert.That(controlled.HasEarlierHistory, Is.False);
        Assert.That(controlled.HasLaterHistory, Is.False);
        Assert.That(controlled.Items.OfType<MessageItemViewModel>().Count(m => m.Id == liveItem.Id), Is.EqualTo(1));
        Assert.That(controlled.Items.OfType<MessageItemViewModel>().Count(m => m.IsUserMessage), Is.EqualTo(83));
    }

    /// <summary>
    ///     <para>
    ///         Review6 F1（真实 Avalonia Headless <see cref="BottomFollowScrollViewer" /> 联动）：自动前插与实时历史
    ///         交错期间，控件追底意图必须保持开启且停留在底部；当磁盘确实出现尚未挂载的新记录（真实缺口）时，
    ///         <see cref="SessionViewModel.HasLaterHistory" /> 必须如实切为 <see langword="true" />；用户主动上滚后，
    ///         后续目录刷新不得强行恢复追底。
    ///     </para>
    ///     <para>
    ///         Review6 F1 (real Avalonia Headless <see cref="BottomFollowScrollViewer" /> integration): interleaving
    ///         auto-prepend with mounted live history must keep bottom-follow enabled at the bottom, whereas a real
    ///         unmounted disk append must still raise <see cref="SessionViewModel.HasLaterHistory" /> to
    ///         <see langword="true" /> and manual scroll-up must never be overridden by later catalog refreshes.
    ///     </para>
    /// </summary>
    [Test]
    public async Task AutoPrependEarlier_WithLiveHistoryMounted_HeadlessBottomFollowStaysEnabledAndRealGapStillDisables()
    {
        using var root      = new TestTempDir();
        var       fixture   = await Fixture.CreateAsync(root.Root);
        var       token     = TestContext.CurrentContext.CancellationToken;
        var       sessionId = Guid.NewGuid().ToString("N");

        var session = new ChatSession(sessionId, fixture.First, Fixture.Identity);
        using var writer = await DesktopSessionHistory.TimelineWriterAsync(fixture.Store, sessionId);
        await writer.CommitAsync(session, new ConversationContext(), token);

        var seedRecords = new List<SessionLogRecord>(410);
        for (var turn = 0; turn < 82; turn++)
        {
            var tid = $"t-{turn}";
            var rid = $"r-{turn}";
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"user-{turn}", kind : SessionHistoryKind.User));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"step-{turn}-1", kind : SessionHistoryKind.Process));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"step-{turn}-2", kind : SessionHistoryKind.Process));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"step-{turn}-3", kind : SessionHistoryKind.Process));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"final-{turn}", kind : SessionHistoryKind.Final));
        }

        await writer.AppendTimelineAsync(seedRecords, token);

        var firstEarlierEntered = Signal();
        var releaseFirstEarlier = Signal();
        var pageReads           = 0;

        await using var manager = new DesktopSessionManager();
        var page = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                        dispatch : action =>
                                        {
                                            action();
                                            return ValueTask.CompletedTask;
                                        });
        page.IsSelected = true;
        await page.EnsureMetadataLoadedAsync();
        page.CatalogForTests!.TestPageGate = async ct =>
        {
            if (Interlocked.Increment(ref pageReads) == 2)
            {
                firstEarlierEntered.TrySetResult();
                await releaseFirstEarlier.Task.WaitAsync(ct);
            }
        };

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
                        panel.Children.Add(new Border { Height = 20, Width = 500 });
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
                Height                      = 200,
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
            // 1. 首屏加载尾部并卡住首次自动 Earlier。
            page.UpdateViewport(new TimelineViewport(600, 0, 600, null, null));
            var loadTask = page.LoadHistoryAsync();
            await firstEarlierEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            PushUiState();

            // 2. 交错追加并实时挂载新正式历史。
            var liveBatch = await writer.AppendTimelineAsync([
                UserHistoryLogRecord(sessionId, "t-live", "r-live", "live-msg-411")
            ], token);
            var liveItem = DeserializeHistory(liveBatch[0]);
            SetRunning(page);
            page.ApplyLiveEvent(new DesktopEvent("state", "r-live", "运行中"));
            page.ApplyLiveEvent(new DesktopEvent("history", "r-live", History : liveItem));

            // 3. 放行自动前插直至完整补齐。
            releaseFirstEarlier.TrySetResult();
            await loadTask.WaitAsync(TimeSpan.FromSeconds(10));
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(10));
            PushUiState();

            // 4. 校验真实 BottomFollowScrollViewer 始终维持追底开启且停在底部。
            await SharedSession.Value.Dispatch(() =>
            {
                Layout(window!);
                var bottom = Math.Max(0, viewer!.Extent.Height - viewer.Viewport.Height);
                Assert.That(bottom, Is.GreaterThan(100));
                Assert.That(viewer.HasLaterHistory, Is.False);
                var isFollowing = (bool)typeof(BottomFollowScrollViewer)
                    .GetField("_isFollowing", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(viewer)!;
                Assert.That(isFollowing, Is.True, "自动前插与已挂载实时历史交错时，BottomFollowScrollViewer 追底意图绝不得被关闭。");
                Assert.That(viewer.Offset.Y, Is.EqualTo(bottom).Within(2.0));

                // 5. 用户主动滚轮上滚离开底部：后续实时挂载与目录结算不得强制拉回底部。
                var presenter = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
                var pointer   = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
                presenter.RaiseEvent(new PointerWheelEventArgs(presenter, pointer, window!, default, 0, default,
                                                               KeyModifiers.None, new Vector(0, 5)));
                Dispatcher.UIThread.RunJobs();
                Assert.That(viewer.Offset.Y, Is.LessThan(bottom - 1));
                return true;
            }, CancellationToken.None);

            // 6. 磁盘新增一条未挂载的真实缺口记录：执行 SettleHistoryBudgetAsync 后 HasLaterHistory 必须如实为 true。
            await writer.AppendTimelineAsync([
                UserHistoryLogRecord(sessionId, "t-gap", "r-gap", "unmounted-disk-record-412")
            ], token);
            var settleTask = (Task)typeof(SessionViewModel)
                .GetMethod("SettleHistoryBudgetAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(page, null)!;
            await settleTask;
            PushUiState();

            Assert.That(page.HasLaterHistory, Is.True, "磁盘确实存在未挂载的新记录（真实缺口）时，HasLaterHistory 必须如实为 true。");
            await SharedSession.Value.Dispatch(() =>
            {
                Assert.That(viewer!.HasLaterHistory, Is.True);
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

    /// <summary>
    ///     <para>
    ///         Review6 F1（真实中间缺口不跨越 + 会话切换代次隔离）：即使实时挂载了更新记录 <c>#412</c>，只要中间
    ///         <c>#411</c> 未挂载，目录版本刷新仍必须报告 <see cref="SessionViewModel.HasLaterHistory" /> 为
    ///         <see langword="true" />；且在 <c>EnsureFreshAsync()</c> 进行期间切换会话，过期刷新结果不得改动状态。
    ///     </para>
    ///     <para>
    ///         Review6 F1 (never bridge real middle gap + session-switch generation isolation): even when live item
    ///         <c>#412</c> is mounted, an unmounted middle item <c>#411</c> must keep
    ///         <see cref="SessionViewModel.HasLaterHistory" /> <see langword="true" />; switching sessions while
    ///         <c>EnsureFreshAsync()</c> is in flight must discard stale refresh notifications.
    ///     </para>
    /// </summary>
    [Test]
    public async Task AutoPrependEarlier_NeverBridgesRealMiddleGapAndDiscardsStaleSwitchRefresh()
    {
        using var root      = new TestTempDir();
        var       fixture   = await Fixture.CreateAsync(root.Root);
        var       token     = TestContext.CurrentContext.CancellationToken;
        var       sessionId = Guid.NewGuid().ToString("N");

        var session = new ChatSession(sessionId, fixture.First, Fixture.Identity);
        using var writer = await DesktopSessionHistory.TimelineWriterAsync(fixture.Store, sessionId);
        await writer.CommitAsync(session, new ConversationContext(), token);

        var seedRecords = new List<SessionLogRecord>(410);
        for (var turn = 0; turn < 82; turn++)
        {
            var tid = $"t-{turn}";
            var rid = $"r-{turn}";
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"user-{turn}", kind : SessionHistoryKind.User));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"step-{turn}-1", kind : SessionHistoryKind.Process));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"step-{turn}-2", kind : SessionHistoryKind.Process));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"step-{turn}-3", kind : SessionHistoryKind.Process));
            seedRecords.Add(UserHistoryLogRecord(sessionId, tid, rid, $"final-{turn}", kind : SessionHistoryKind.Final));
        }

        await writer.AppendTimelineAsync(seedRecords, token);

        // 1. 中间缺口 #411 未挂载，仅实时挂载更晚的 #412：自动前插刷新目录后必须如实报告 HasLaterHistory = true。
        await using var manager = new DesktopSessionManager();
        var page = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                        dispatch : action =>
                                        {
                                            action();
                                            return ValueTask.CompletedTask;
                                        });
        page.IsSelected = true;
        await page.EnsureMetadataLoadedAsync();

        var firstEarlierEntered = Signal();
        var releaseFirstEarlier = Signal();
        var reads               = 0;
        page.CatalogForTests!.TestPageGate = async ct =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                firstEarlierEntered.TrySetResult();
                await releaseFirstEarlier.Task.WaitAsync(ct);
            }
        };

        var hasLaterEvents = new List<bool>();
        page.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SessionViewModel.HasLaterHistory))
                hasLaterEvents.Add(page.HasLaterHistory);
        };

        page.UpdateViewport(new TimelineViewport(600, 0, 600, null, null));
        var loadTask = page.LoadHistoryAsync();
        await firstEarlierEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 写入 #411（不挂载，制造真实中间缺口）和 #412（实时挂载）。
        await writer.AppendTimelineAsync([UserHistoryLogRecord(sessionId, "t-gap", "r-gap", "gap-411")], token);
        var liveBatch = await writer.AppendTimelineAsync([UserHistoryLogRecord(sessionId, "t-live", "r-live", "live-412")], token);
        SetRunning(page);
        page.ApplyLiveEvent(new DesktopEvent("state", "r-live", "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("history", "r-live", History : DeserializeHistory(liveBatch[0])));

        releaseFirstEarlier.TrySetResult();
        await loadTask.WaitAsync(TimeSpan.FromSeconds(10));
        await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(hasLaterEvents, Has.Some.EqualTo(true),
                    "中间存在未挂载记录 #411 时绝不得跨越缺口推进覆盖边界，必须如实报告 HasLaterHistory = true。");

        // 2. 在 EnsureFreshAsync 进行期间切换会话（取消选中）：过期刷新结果不得产生虚假 HasLaterHistory 变化。
        var page2 = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                         dispatch : action =>
                                         {
                                             action();
                                             return ValueTask.CompletedTask;
                                         });
        page2.IsSelected = true;
        await page2.EnsureMetadataLoadedAsync();
        var freshEntered = Signal();
        var releaseFresh = Signal();
        var page2Reads   = 0;
        page2.CatalogForTests!.TestPageGate = async ct =>
        {
            if (Interlocked.Increment(ref page2Reads) == 2)
            {
                await writer.AppendTimelineAsync([UserHistoryLogRecord(sessionId, "t-after-switch", "r-after-switch", "disk-413")], ct);
            }
        };
        page2.CatalogForTests!.TestGate = async ct =>
        {
            freshEntered.TrySetResult();
            await releaseFresh.Task.WaitAsync(ct);
        };

        var staleHasLaterAfterDeselect = new List<bool>();
        var deselected                 = false;
        page2.PropertyChanged += (_, args) =>
        {
            if (deselected && args.PropertyName == nameof(SessionViewModel.HasLaterHistory))
                staleHasLaterAfterDeselect.Add(page2.HasLaterHistory);
        };

        page2.UpdateViewport(new TimelineViewport(600, 0, 600, null, null));
        var load2 = page2.LoadHistoryAsync();
        await freshEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        deselected       = true;
        page2.IsSelected = false;
        releaseFresh.TrySetResult();
        await load2.WaitAsync(TimeSpan.FromSeconds(10));
        await page2.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(staleHasLaterAfterDeselect, Is.Empty,
                    "在 EnsureFreshAsync 期间取消选中会话后，过期的目录刷新结果不得继续推送 HasLaterHistory 变更。");
    }

    /// <summary>
    ///     <para>
    ///         Review6 F2（真实 <see cref="TinyHarness.Core.Services.Session.ChatSessionHost" /> MCP discovery 端到端）：
    ///         含图轮次 T1 完成后，普通纯文本轮次 T2 在 MCP discovery 阻塞期间提交推迟纯文本补充，分别覆盖完成、
    ///         取消与失败三种收尾——同一目录实例经 <c>EnsureFreshAsync()</c> 增量刷新时 <c>FullScanCount</c> 保持零增长。
    ///     </para>
    ///     <para>
    ///         Review6 F2 (real <see cref="TinyHarness.Core.Services.Session.ChatSessionHost" /> MCP discovery end-to-end):
    ///         after an image turn T1 completes, a plain-text turn T2 queues a deferred plain-text amendment while MCP
    ///         discovery is blocked (covering complete, cancel, and fail outcomes); refreshing the same catalog instance
    ///         via <c>EnsureFreshAsync()</c> keeps <c>FullScanCount</c> strictly unchanged.
    ///     </para>
    /// </summary>
    [TestCase("complete")]
    [TestCase("cancel")]
    [TestCase("fail")]
    public async Task RealHost_PlainTextTurnDeferredAmendmentAfterImageTurn_NeverTriggersExtraFullScan(string outcome)
    {
        using var root             = new TestTempDir();
        var       fixture          = await Fixture.CreateAsync(root.Root);
        var       discoveryBlocked = Signal();
        var       releaseDiscovery = Signal();
        var       turnCommitted    = Signal();
        var       discoveryCalls   = 0;

        var mcpProvider = new ScriptedMcpToolProvider(async (_, token) =>
        {
            var call = Interlocked.Increment(ref discoveryCalls);
            if (call == 2)
            {
                discoveryBlocked.TrySetResult();
                await releaseDiscovery.Task.WaitAsync(token).ConfigureAwait(false);
                if (outcome == "fail") throw new InvalidOperationException("simulated discovery failure");
            }

            return new EmptyMcpToolSet();
        });

        var model = new ScriptedInterruptModel([
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "t1-img-reply" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "t2-plain-reply" },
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
        using var host = new TinyHarness.Core.Services.Session.ChatSessionHost(
            session, new ConversationContext(options.Context), options, model,
            new TinyHarness.Core.Services.Tools.ToolRegistry([]), "offline test prompt", permissions : permissions,
            events : sink, sessionWriter : writer, mcpTools : mcpProvider);
        await host.ChangeModelAsync(new SessionModelBinding(Fixture.Identity, model, options.Context, null, null, null,
                                                            null, false) { SupportsImageInput = true },
                                    CancellationToken.None);
        host.UserTurnCommitted += () =>
        {
            if (Volatile.Read(ref discoveryCalls) >= 1) turnCommitted.TrySetResult();
        };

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

        // 1. T1：完整含图轮次并建立目录。
        await PrepareImageDraftAsync(page, "img-turn-1 ");
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await page.LoadHistoryAsync();
        var catalog       = page.CatalogForTests!;
        var baselineScans = catalog.FullScanCount;
        Assert.That(baselineScans, Is.Zero, "v3 含图历史不得触发旧日志扫描。");

        // 2. T2：无关纯文本轮次在 MCP discovery 阻塞期间提交推迟纯文本补充。
        page.Draft = "plain-turn-2";
        await page.SendAsync();
        await discoveryBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        page.Draft = "plain-amend-2";
        await page.SendAsync();

        // 阻塞期间刷新一次同一目录实例：不得触发全量扫描！
        try
        {
            await catalog.EnsureFreshAsync(CancellationToken.None);
            Assert.That(catalog.FullScanCount, Is.EqualTo(baselineScans),
                        "真实宿主下无关纯文本轮次在 MCP discovery 期间提交推迟补充时，EnsureFreshAsync 不得触发全量扫描。");
        }
        finally
        {
            if (outcome == "cancel") page.CancelCommand.Execute(null);
            else releaseDiscovery.TrySetResult();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // 3. 放行／取消／失败收尾并完成 SettleHistoryBudgetAsync：FullScanCount 仍保持零增长！
        await batcher.FlushAsync();

        Assert.That(ReferenceEquals(page.CatalogForTests, catalog), Is.True);
        Assert.That(catalog.FullScanCount, Is.EqualTo(baselineScans),
                    "无关纯文本轮次结束并增量刷新后，FullScanCount 仍须与含图 T1 基线完全一致。");
        var t2Users = page.Items.OfType<MessageItemViewModel>()
                          .Where(m => m.IsUserMessage && m.Content is "plain-turn-2" or "plain-amend-2")
                          .ToArray();
        Assert.That(t2Users.Select(m => m.Content), Is.EqualTo(new[] { "plain-turn-2", "plain-amend-2" }));
    }
}
