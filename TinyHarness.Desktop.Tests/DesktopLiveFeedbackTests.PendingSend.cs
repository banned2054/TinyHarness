using Avalonia.Controls;
using Avalonia.Controls.Documents;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

public sealed partial class DesktopLiveFeedbackTests
{
    private const string SendingHint = "正在发送…";
    private const string AmendmentQueuedHint = "补充已排队，等待生效";

    // ---------- 任务一：Composer 发消息后立即出现用户气泡、清空草稿并显示加载中 ----------

    [Test]
    public async Task SendShowsUnconfirmedBubbleAndWaitingStateBeforeTheHostOpens()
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
        page.Draft = "hello live";
        var sending = page.SendAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var pending = page.Items.OfType<MessageItemViewModel>().Single();
        Assert.That(page.Items[^1], Is.SameAs(pending), "占位位于时间线末尾。");
        Assert.That(pending.IsPendingConfirmation, Is.True);
        Assert.That(pending.IsUserMessage, Is.True);
        Assert.That(pending.Content, Is.EqualTo("hello live"));
        Assert.That(pending.Seq, Is.EqualTo(-1));
        Assert.That(pending.HasPendingHint, Is.True);
        Assert.That(pending.PendingHint, Is.EqualTo(SendingHint));
        Assert.That(page.Status, Is.EqualTo("正在打开会话…"));
        Assert.That(page.IsRunning, Is.True);
        Assert.That(page.IsAwaitingResponse, Is.True);
        Assert.That(page.ShowWaitingText, Is.False, "待确认气泡自身已显示“正在发送…”，尾部等待提示隐藏，避免重复两行。");
        Assert.That(page.WaitingText, Is.EqualTo("正在等待响应…"), "尾部提示在待确认阶段隐藏，文案固定为等待响应。");
        Assert.That(page.ResidentRecordCount, Is.Zero, "占位不是已挂载的日志记录，不计入历史淘汰预算。");
        Assert.That(page.Draft, Is.Empty, "插入乐观气泡的同时立即清空草稿。");
        Assert.That(page.ImageDraft.HasImages, Is.False);

        // 等待期间窗口前插旧历史：占位不参与排序、去重或淘汰，始终留在末尾。
        // A window prepend while waiting: the placeholder takes no part in ordering, deduplication or eviction and
        // stays at the tail.
        page.ApplyHistoryBatch([History("old-user", "run-0", SessionHistoryKind.User, "older question") with { Sequence = 1 }],
                               isPrepend: true);
        Assert.That(page.Items[^1], Is.SameAs(pending));
        Assert.That(((MessageItemViewModel)page.Items[0]).Id, Is.EqualTo("old-user"));
        Assert.That(page.ResidentRecordCount, Is.EqualTo(1));
        page.SortTimeline();
        Assert.That(page.Items[^1], Is.SameAs(pending), "顶层排序不把占位重排到历史之前。");

        release.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        var users = page.Items.OfType<MessageItemViewModel>().Where(message => message.IsUserMessage).ToArray();
        Assert.That(users.Select(message => message.Content), Is.EqualTo(new[] { "older question", "hello live" }),
                    "正式用户历史原地替换占位，不出现两条相同用户气泡。");
        var confirmed = users[^1];
        Assert.That(confirmed.IsPendingConfirmation, Is.False);
        Assert.That(confirmed.HasPendingHint, Is.False);
        Assert.That(confirmed.Seq, Is.GreaterThanOrEqualTo(0));
        Assert.That(confirmed.Id, Does.Not.StartWith("pending-"));
        Assert.That(page.IsAwaitingResponse, Is.False, "首个响应到达后不再显示等待提示。");
        Assert.That(page.IsRunning, Is.False);
        Assert.That(page.ResidentRecordCount, Is.EqualTo(page.Items.Count), "替换后的条目按真实记录计入预算。");
        Assert.That(page.Draft, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OpenFailureRemovesUnconfirmedBubbleAndKeepsDraft(bool imageOnly)
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root, supportsImageInput: imageOnly);
        fixture.ClientFactory = (_, _) => throw new InvalidOperationException("offline open failure");
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        if (imageOnly) await PrepareImageDraftAsync(page);
        else page.Draft = "retry me";
        var failed = 0;
        page.FirstSendFailed += _ => failed++;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await page.SendAsync());

        Assert.That(exception!.Message, Is.EqualTo("offline open failure"));
        Assert.That(failed, Is.EqualTo(1), "首发失败仍触发 FirstSendFailed。");
        Assert.That(page.Items, Is.Empty, "打开失败不保留任何未确认气泡，也不伪造已保存消息。");
        Assert.That(page.IsAwaitingResponse, Is.False);
        Assert.That(page.IsRunning, Is.False);
        Assert.That(page.Draft, Is.EqualTo(imageOnly ? "[图1]" : "retry me"), "失败保留原草稿。");
        Assert.That(page.ImageDraft.HasImages, Is.EqualTo(imageOnly));
    }

    [Test]
    public async Task CancelDuringOpenRemovesUnconfirmedBubbleAndKeepsDraft()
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
        page.Draft = "cancel me";
        var sending = page.SendAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single().IsPendingConfirmation, Is.True);

        page.CancelCommand.Execute(null);
        release.SetResult();
        await Assert.CatchAsync<OperationCanceledException>(async () => await sending);

        Assert.That(page.Items, Is.Empty, "取消打开后移除未确认气泡。");
        Assert.That(page.IsAwaitingResponse, Is.False);
        Assert.That(page.IsRunning, Is.False);
        Assert.That(page.Draft, Is.EqualTo("cancel me"));
    }

    [Test]
    public async Task ImageDraftPendingBubbleShowsReferencesWithoutPreviewThenSwitchesToRecordedItem()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root, supportsImageInput: true);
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
        var             image   = await PrepareImageDraftAsync(page, "describe ");
        Assert.That(page.Draft, Is.EqualTo("describe [图1]"));
        var sending = page.SendAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var pending = page.Items.OfType<MessageItemViewModel>().Single();
        Assert.That(pending.IsPendingConfirmation, Is.True);
        Assert.That(pending.Content, Is.EqualTo("describe [图1]"), "占位同样展示文字与图片引用。");
        Assert.That(pending.ImageInput, Is.Not.Null);
        Assert.That(pending.ReadImage, Is.Null, "落盘前不提供读取尚未写入存储的预览。");
        Assert.That(pending.ImageInput!.Attachments.Single().Id, Is.EqualTo(image.Id), "占位引用同一份草稿图片。");
        Assert.That(page.Draft, Is.Empty, "插入含图乐观气泡的同时立即清空草稿。");
        Assert.That(page.ImageDraft.HasImages, Is.False, "插入含图乐观气泡的同时立即清空图片引用。");
        Assert.That(page.ShowWaitingText, Is.False, "待确认气泡已带“正在发送…”，尾部等待提示隐藏。");
        release.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        var confirmed = page.Items.OfType<MessageItemViewModel>().Single(message => message.IsUserMessage);
        Assert.That(confirmed.IsPendingConfirmation, Is.False);
        Assert.That(confirmed.Content, Is.EqualTo("describe [图1]"));
        Assert.That(confirmed.ImageInput, Is.Not.Null);
        Assert.That(confirmed.ImageInput!.Id, Is.EqualTo(pending.ImageInput.Id), "无缝切换到同一次图片输入的真实条目。");
        Assert.That(confirmed.ReadImage, Is.Not.Null, "真实条目可按存储读取预览。");
        Assert.That(confirmed.Seq, Is.GreaterThanOrEqualTo(0));
        Assert.That(page.ImageDraft.HasImages, Is.False);
    }

    [Test]
    public async Task AmendmentShowsQueuedBubbleUntilLiveUserHistoryReplacesIt()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               entered = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) => new Model(entered, release);
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.Draft = "original";
        await page.SendAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(message => message.IsUserMessage), Is.EqualTo(1));
        Assert.That(page.IsAwaitingResponse, Is.True, "尚无流式内容，等待提示继续显示。");
        Assert.That(page.WaitingText, Is.EqualTo("正在等待响应…"));

        page.Draft = "additional constraint";
        await page.SendAsync();

        var queued = page.Items.OfType<MessageItemViewModel>().Single(message => message.IsPendingConfirmation);
        Assert.That(queued.Content, Is.EqualTo("additional constraint"));
        Assert.That(queued.PendingHint, Is.EqualTo(AmendmentQueuedHint));
        Assert.That(page.Items[^1], Is.SameAs(queued), "补充占位位于当前运行内容之后。");
        Assert.That(page.Status, Is.EqualTo("补充已保存，等待安全边界生效"));
        Assert.That(page.WaitingText, Is.EqualTo("正在等待响应…"), "补充排队不改变首发的等待文案。");
        Assert.That(page.Draft, Is.Empty, "补充排队成功后消费草稿。");

        release.SetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        var users = page.Items.OfType<MessageItemViewModel>().Where(message => message.IsUserMessage).ToArray();
        Assert.That(users.Select(message => message.Content), Is.EqualTo(new[] { "original", "additional constraint" }),
                    "真实补充历史替换排队占位，不重复。");
        Assert.That(users.All(message => !message.IsPendingConfirmation && !message.HasPendingHint), Is.True);
        Assert.That(page.IsAwaitingResponse, Is.False);
    }

    [Test]
    public Task PendingUserBubbleRendersHintAndDisabledImageReference() =>
        Run(window =>
        {
            var attachment = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", 1, new string('0', 64), 1, 1);
            var input      = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(attachment.Id)], [attachment]);
            var pending    = MessageItemViewModel.CreatePendingUser("[图1]", input, null, _ => { }, SendingHint);
            window.Content = new MessageView { DataContext = pending };
            Layout(window);

            Assert.That(Texts(window), Does.Contain(SendingHint));
            var imageText = Descendants<UserMessageView>(window).Single().FindControl<TextBlock>("UserImageText")!;
            var button    = (Button)((InlineUIContainer)imageText.Inlines![0]).Child;
            Assert.That(button.IsEnabled, Is.False, "落盘前不读取尚未写入存储的文件。");
            Assert.That(button.ContextMenu, Is.Null, "占位不提供再次引用菜单。");

            var recorded = new MessageItemViewModel(new ConversationMessage(4, "user-4", MessageRole.User, "[图1]",
                                                                          DateTimeOffset.UnixEpoch))
            {
                ImageInput = input,
                ReadImage  = (_, _) => Task.FromException<byte[]>(new InvalidOperationException("unused"))
            };
            window.Content = new MessageView { DataContext = recorded };
            Layout(window);
            Assert.That(Texts(window), Does.Not.Contain(SendingHint));
            var recordedButton = (Button)((InlineUIContainer)Descendants<UserMessageView>(window).Single()
                                                     .FindControl<TextBlock>("UserImageText")!.Inlines![0]).Child;
            Assert.That(recordedButton.IsEnabled, Is.True, "真实条目恢复预览。");
        });
}
