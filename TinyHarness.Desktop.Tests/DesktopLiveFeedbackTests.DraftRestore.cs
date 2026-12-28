using NUnit.Framework;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

public sealed partial class DesktopLiveFeedbackTests
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task OpenFailureAndCancelRestorePlainAndImageDraftLosslesslyForRetry(bool withImage, bool cancelOpen)
    {
        using var         root          = new TestTempDir();
        var               fixture       = await Fixture.CreateAsync(root.Root, supportsImageInput: withImage);
        var               opened        = Signal();
        var               release       = Signal();
        var               attempts      = 0;
        fixture.ClientFactory = (_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                opened.TrySetResult();
                release.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                if (!cancelOpen) throw new InvalidOperationException("offline open failure");
            }
            return new Model(null, null);
        };
        await using var manager       = new DesktopSessionManager();
        var             page          = Page(manager, fixture.Factory, fixture.First);
        Guid?           firstFrozenId = null;
        if (withImage)
        {
            var image = await PrepareImageDraftAsync(page, "describe ");
            firstFrozenId = page.ImageDraft.Freeze()!.Input.Id;
            Assert.That(image.Prepared, Is.Not.Null);
        }
        else
        {
            page.Draft = "plain retry text";
        }
        var expectedDraft = withImage ? "describe [图1]" : "plain retry text";
        var failedEvents  = 0;
        page.FirstSendFailed += _ => failedEvents++;

        var sending = page.SendAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Draft, Is.Empty, "打开宿主期间草稿已立即清空。");
        Assert.That(page.ImageDraft.HasImages, Is.False);

        if (cancelOpen) page.CancelCommand.Execute(null);
        release.SetResult();
        if (cancelOpen) await Assert.CatchAsync<OperationCanceledException>(async () => await sending);
        else await Assert.ThrowsAsync<InvalidOperationException>(async () => await sending);

        Assert.That(failedEvents, Is.EqualTo(1));
        Assert.That(page.Draft, Is.EqualTo(expectedDraft), "未落盘失败或取消自动无损回填原草稿。");
        Assert.That(page.ImageDraft.HasImages, Is.EqualTo(withImage));
        Assert.That(page.SendCommand.CanExecute(null), Is.True);
        if (withImage)
        {
            var refrozen = page.ImageDraft.Freeze()!;
            Assert.That(refrozen.Input.Id, Is.Not.EqualTo(firstFrozenId), "回填后产生新输入 ID，不复用失败尝试的 ID。");
            Assert.That(refrozen.Originals.Single().Value, Is.Not.Empty, "已准备好的图片原样保留 Prepared 数据。");
        }

        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Draft, Is.Empty);
        Assert.That(page.ImageDraft.HasImages, Is.False);
        var stored = await DesktopSessionHistory.ReadAsync(fixture.Store, page.Id!, CancellationToken.None);
        Assert.That(stored!.Turns.Single().UserInput, Is.EqualTo(expectedDraft));
        Assert.That(stored.Turns.Single().ImageInput is not null, Is.EqualTo(withImage));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AsyncSubmitFailureBeforeUserCommitRestoresDraft(bool withImage)
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root, supportsImageInput: withImage);
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.Draft = "establish session";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        // 宿主已打开但配置在后台被移除：SendAsync 同步阶段进入 CompleteRunAsync，随后 RefreshCurrentAsync 在用户消息落盘前抛错。
        var user = await UserConfigStore.LoadAsync(fixture.Config, CancellationToken.None);
        await UserConfigStore.SaveAsync(fixture.Config, user with { Profiles = [] }, CancellationToken.None);
        if (withImage) await PrepareImageDraftAsync(page, "retry ");
        else page.Draft = "unsaved follow-up";
        var expected = withImage ? "retry [图1]" : "unsaved follow-up";

        await page.SendAsync();
        Assert.That(page.Draft, Is.Empty, "发送启动时立即清空草稿。");
        Assert.That(page.ImageDraft.HasImages, Is.False);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(page.IsRunning, Is.False);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(item => item.IsPendingConfirmation), Is.False,
                    "未落盘失败移除待确认气泡。");
        Assert.That(page.Draft, Is.EqualTo(expected), "CompleteRunAsync 未确认即失败时自动回填原草稿。");
        Assert.That(page.ImageDraft.HasImages, Is.EqualTo(withImage));
        var stored = await DesktopSessionHistory.ReadAsync(fixture.Store, page.Id!, CancellationToken.None);
        Assert.That(stored!.Turns, Has.Count.EqualTo(1), "失败尝试未写入任何用户回合。");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OpenFailureDoesNotOverwriteNewTypingInClearedComposer(bool clearedBackToEmpty)
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               opened  = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) =>
        {
            opened.TrySetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            throw new InvalidOperationException("offline open failure");
        };
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.Draft = "first failed text";

        var sending = page.SendAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Draft, Is.Empty);

        page.Draft = "new typing";
        if (clearedBackToEmpty) page.Draft = string.Empty;
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await sending);

        Assert.That(page.Draft, Is.EqualTo(clearedBackToEmpty ? string.Empty : "new typing"),
                    "发送清空后只要用户修改过草稿，打开失败绝不覆盖新输入或已主动清空的结果。");
    }

    [Test]
    public async Task LateConfirmationDoesNotClearNewTypingEnteredBeforeConfirmation()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               opened  = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) =>
        {
            opened.TrySetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            return new Model(null, null);
        };
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.Draft = "first message";

        var sending = page.SendAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Draft, Is.Empty);

        page.Draft = "second message typed early";
        release.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(page.Draft, Is.EqualTo("second message typed early"),
                    "RunStarted 与 HistoryItemCompleted 到达时不得误清空发送后新输入的草稿。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single(item => item.IsUserMessage).Content,
                    Is.EqualTo("first message"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PersistedUserMessageIsNotRestoredOnModelFailureOrMidRunCancellation(bool cancelMidRun)
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root, supportsImageInput: true);
        var               entered = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) => new Model(entered, release, failAfterRelease: !cancelMidRun);
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        await PrepareImageDraftAsync(page, "persisted ");

        await page.SendAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        Assert.That(page.Draft, Is.Empty);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single(item => item.IsUserMessage).IsPendingConfirmation,
                    Is.False, "前提：用户消息已落盘并由实时历史确认。");

        if (cancelMidRun) page.CancelCommand.Execute(null);
        release.SetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(page.Draft, Is.Empty, "已落盘消息在模型失败或中途取消后绝不回填回输入框。");
        Assert.That(page.ImageDraft.HasImages, Is.False);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single(item => item.IsUserMessage).Content,
                    Is.EqualTo("persisted [图1]"));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task AmendmentClearsDraftImmediatelyAndRestoresOnFailureWithoutOverwritingNewInput(
        bool withImage, bool userTypedDuringEnqueue)
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root, supportsImageInput: withImage);
        var               entered = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) => new Model(entered, release);
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        try
        {
            page.Draft = "initial";
            await page.SendAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 先排队至队列上限（32 条），使下一条补充在进入异步排队（EnqueueAsync）后超出队列上限并抛出 InvalidOperationException。
            for (var index = 0; index < 32; index++)
            {
                page.Draft = $"queued-{index}";
                await page.SendAsync();
            }

            if (withImage) await PrepareImageDraftAsync(page, "amendment ");
            else page.Draft = "amendment over cap";
            var expected = withImage ? "amendment [图1]" : "amendment over cap";

            var sawClearedWhenQueued = false;
            page.Items.CollectionChanged += (_, args) =>
            {
                if (args.NewItems?.OfType<MessageItemViewModel>()
                        .Any(item => item.IsPendingConfirmation && item.PendingHint == AmendmentQueuedHint) != true)
                    return;
                sawClearedWhenQueued = page.Draft.Length == 0 && !page.ImageDraft.HasImages;
                if (userTypedDuringEnqueue) page.Draft = "typed while enqueueing";
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() => page.SendAsync());
            Assert.That(sawClearedWhenQueued, Is.True, "插入排队占位的同时立即清空草稿。");
            Assert.That(page.Items.OfType<MessageItemViewModel>().Count(item => item.IsPendingConfirmation), Is.EqualTo(32),
                        "排队失败只移除本次失败的补充占位，保留先前已入队的补充占位。");
            Assert.That(page.Draft, Is.EqualTo(userTypedDuringEnqueue ? "typed while enqueueing" : expected),
                        "排队失败时未编辑则无损回填，已有新输入则绝不覆盖。");
            Assert.That(page.ImageDraft.HasImages, Is.EqualTo(withImage && !userTypedDuringEnqueue));
        }
        finally
        {
            release.TrySetResult();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task PendingUserBubbleSurvivesCrossSessionCacheReleaseAndReplaceInPlace()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               opened  = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) =>
        {
            opened.TrySetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            return new Model(null, null);
        };
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.Draft = "keep me pending";
        var sending = page.SendAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var pending = page.Items.OfType<MessageItemViewModel>().Single();
        Assert.That(pending.IsPendingConfirmation, Is.True);
        Assert.That(page.ResidentRecordCount, Is.Zero, "待确认占位不计入已挂载记录。");

        page.ApplyHistoryBatch([History("old-user", "run-0", SessionHistoryKind.User, "older question") with { Sequence = 1 }],
                               isPrepend: true);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(message => message.Id == "old-user"), Is.True,
                    "前提：缓存释放前时间线已挂载旧历史记录。");

        // 模拟跨会话缓存回收：本会话先进入驻留队列，再被后续会话挤出上限而触发释放。
        // Simulate the cross-session cache release: this session joins the residency queue and later sessions
        // push it past the cap, releasing its cache.
        page.IsSelected = true;
        page.IsSelected = false;
        var others = new List<SessionViewModel>();
        for (var index = 0; index < 8; index++)
        {
            var other = new SessionViewModel(manager, fixture.Factory, fixture.First, null, null, null,
                                             action =>
                                             {
                                                 action();
                                                 return ValueTask.CompletedTask;
                                             }) { IsSelected = true };
            others.Add(other);
        }

        foreach (var other in others) other.IsSelected = false;
        Assert.That(page.HasHistoryCatalog, Is.False, "前提：本会话的历史缓存已被跨会话预算释放。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(message => message.Id == "old-user"), Is.False,
                    "前提：旧历史记录已被跨会话缓存回收淘汰。");
        Assert.That(page.Items, Does.Contain(pending), "缓存回收不得误淘汰待确认用户气泡。");

        release.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        var confirmed = page.Items.OfType<MessageItemViewModel>().Single(message => message.IsUserMessage);
        Assert.That(confirmed, Is.Not.SameAs(pending));
        Assert.That(confirmed.IsPendingConfirmation, Is.False);
        Assert.That(confirmed.Content, Is.EqualTo("keep me pending"));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(message => message.Content == "keep me pending"),
                    Is.EqualTo(1));
    }

    [Test]
    public async Task PendingUserBubbleIsExcludedFromWindowTopLevelBudget()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               opened  = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) =>
        {
            opened.TrySetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            return new Model(null, null);
        };
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.Draft = "pending over budget";
        var sending = page.SendAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(message => message.IsPendingConfirmation),
                    Is.EqualTo(1));

        // 顶层预算为 2，恰好容纳两条已挂载历史；待确认占位不得把它推入超预算淘汰。
        // The top-level budget holds exactly two mounted history items; the pending placeholder must not push it
        // over budget.
        page.TestHistoryBudget = HistoryBudget.Default with { WindowTopLevelItems = 2, WindowRecords = 10 };
        page.ApplyLiveEvent(new DesktopEvent("history", "run-other",
                                             History: History("old-history-1", "run-other", SessionHistoryKind.User,
                                                              "old history 1")));
        page.ApplyLiveEvent(new DesktopEvent("history", "run-other",
                                             History: History("old-history-2", "run-other", SessionHistoryKind.User,
                                                              "old history 2")));

        Assert.That(page.IsWindowedHistory, Is.False, "待确认用户占位不计入顶层预算。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(message => message.Content == "pending over budget"),
                    Is.EqualTo(1), "历史到达不淘汰待确认占位。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(message => message.Content.StartsWith("old history ")),
                    Is.EqualTo(2));

        release.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(message => message.Content == "pending over budget"),
                    Is.EqualTo(1));
    }
}
