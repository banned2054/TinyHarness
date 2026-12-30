using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests.SessionStorage.R2C;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         M3 并发验收：阻塞详情读取时四条操作路径仍进入运行时流程；A → B → A 快速切换丢弃迟到页并允许重试；
///         后台运行不因视口取消中断；异步整轮复制合并未落盘回复并应用多条 final 截止，超限失败不更新剪贴板。
///     </para>
///     <para>
///         M3 concurrency acceptance: the four operation paths still enter the runtime flow while a detail read is
///         blocked; a fast A → B → A switch discards late pages and allows retries; background runs survive viewport
///         cancellation; async turn copy merges unflushed replies with the multi-final cutoff, and overflow failures
///         never touch the clipboard.
///     </para>
/// </summary>
[TestFixture]
public sealed class DesktopHistoryLifecycleTests
{
    private static readonly SessionModelIdentity Identity =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Test]
    public async Task FirstPageBlocked_OperationsProceed_AndLiveHistoryMerges()
    {
        using var fixture = await Fixture.CreateAsync();
        var seed = await fixture.SeedPagedSessionAsync(Notes(3));
        var entered = Signal();
        var finish = Signal();
        var blocked = Signal();
        var release = Signal();
        await using var manager = new DesktopSessionManager();
        var page = NewPage(manager, new DesktopSessionFactory((_, _) => new ScriptedModel(entered, finish),
                                                              new Credentials(), fixture.Config), fixture, seed.SessionId);
        await page.EnsureMetadataLoadedAsync();
        page.CatalogForTests!.TestBeforeWindowRead = async _ =>
        {
            blocked.TrySetResult();
            await release.Task;
        };
        var firstPage = page.LoadHistoryAsync();
        try
        {
            await blocked.Task.WaitAsync(Limit);
            page.Draft = "continue while first page is blocked";
            await page.SendAsync().WaitAsync(Limit);
            await entered.Task.WaitAsync(Limit);
            Assert.That(firstPage.IsCompleted, Is.False);
            finish.TrySetResult();
            await page.Completion.WaitAsync(Limit);
            Assert.That(page.Status, Is.EqualTo("Completed"));
            await page.SelectModelAsync(page.ModelOptions.Single(item => item.ModelId == "offline"), null).WaitAsync(Limit);
        }
        finally
        {
            finish.TrySetResult();
            release.TrySetResult();
        }
        await firstPage.WaitAsync(Limit);
        var messages = page.Items.OfType<MessageItemViewModel>().ToArray();
        Assert.That(messages.Count(item => item.Content == "continue while first page is blocked"), Is.EqualTo(1));
        Assert.That(messages.Count(item => item.Content == "offline answer"), Is.EqualTo(2));
        Assert.That(messages.Select(item => item.Seq), Is.Ordered);
        var notes = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                        .OfType<MessageItemViewModel>().Where(item => item.Content.StartsWith("note ")).ToArray();
        Assert.That(notes, Has.Length.EqualTo(3));
        Assert.That(notes.Select(item => item.Id).Distinct().Count(), Is.EqualTo(3));
    }

    [Test]
    public async Task FirstPageFailure_AllowsRetry()
    {
        using var fixture = await Fixture.CreateAsync();
        var seed = await fixture.SeedPagedSessionAsync(Notes(3));
        await using var manager = new DesktopSessionManager();
        var page = NewPage(manager, new DesktopSessionFactory((_, _) => new ScriptedModel(Signal(), Signal()),
                                                              new Credentials(), fixture.Config), fixture, seed.SessionId);
        await page.EnsureMetadataLoadedAsync();
        var calls = 0;
        page.CatalogForTests!.TestPageGate = _ => ++calls == 1
            ? Task.FromException(new InvalidOperationException("first page failure"))
            : Task.CompletedTask;
        Assert.That(async () => await page.LoadHistoryAsync(), Throws.InvalidOperationException.With.Message.EqualTo("first page failure"));
        await page.LoadHistoryAsync().WaitAsync(Limit);
        Assert.That(calls, Is.EqualTo(2));
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().Single().Items, Has.Count.EqualTo(3));
        Assert.That(page.HasEarlierHistory || page.HasLaterHistory, Is.False, "首屏失败后重试得到完整时间线。");
    }

    [TestCase("permission")]
    [TestCase("migration")]
    [TestCase("model")]
    public async Task FirstPageBlocked_UnopenedConfigurationPathsProceed(string operation)
    {
        using var fixture = await Fixture.CreateAsync();
        var seed = await fixture.SeedPagedSessionAsync(Notes(3));
        var id = operation == "migration" ? await fixture.CreateLegacySessionAsync(seed.SessionId) : seed.SessionId;
        await using var manager = new DesktopSessionManager();
        var page = NewPage(manager, new DesktopSessionFactory((_, _) => new ScriptedModel(Signal(), Signal()),
                                                              new Credentials(), fixture.Config), fixture, id);
        await page.EnsureMetadataLoadedAsync();
        await page.MetadataConfigCompletion.WaitAsync(Limit);
        var blocked = Signal();
        var release = Signal();
        page.CatalogForTests!.TestBeforeWindowRead = async _ =>
        {
            blocked.TrySetResult();
            await release.Task;
        };
        var firstPage = page.LoadHistoryAsync();
        try
        {
            await blocked.Task.WaitAsync(Limit);
            if (operation == "migration")
            {
                Assert.That(page.PermissionMigrationPending, Is.True);
                await page.ConfirmPermissionMigrationCommand.ExecuteAsync().WaitAsync(Limit);
                Assert.That(page.PermissionMigrationPending, Is.False);
            }
            else if (operation == "permission")
            {
                await page.SelectPermissionModeAsync(SessionApprovalMode.AIAutoReview).WaitAsync(Limit);
                Assert.That(page.PermissionMode, Is.EqualTo(SessionApprovalMode.AIAutoReview));
            }
            else
            {
                await page.SelectModelAsync(page.ModelOptions.Single(item => item.ModelId == "offline"), null).WaitAsync(Limit);
                Assert.That(page.SelectedModel?.ModelId, Is.EqualTo("offline"));
            }
            Assert.That(firstPage.IsCompleted, Is.False);
        }
        finally
        {
            release.TrySetResult();
        }
        await firstPage.WaitAsync(Limit);
    }

    [Test]
    public async Task MigrationConfirmationThenSend_BindsSavedModel()
    {
        using var fixture = await Fixture.CreateAsync();
        var seed = await fixture.SeedPagedSessionAsync([]);
        var legacyId = await fixture.CreateLegacySessionAsync(seed.SessionId);
        var entered = Signal();
        var finish = Signal();
        await using var manager = new DesktopSessionManager();
        var page = NewPage(manager, new DesktopSessionFactory((_, _) => new ScriptedModel(entered, finish),
                                                              new Credentials(), fixture.Config), fixture, legacyId);
        await page.EnsureHistoryLoadedAsync();
        Assert.That(page.PermissionMigrationPending, Is.True);
        await page.MetadataConfigCompletion.WaitAsync(Limit);
        await page.ConfirmPermissionMigrationCommand.ExecuteAsync().WaitAsync(Limit);
        Assert.That(page.PermissionMigrationPending, Is.False);
        page.Draft = "after migration";
        try
        {
            await page.SendAsync().WaitAsync(Limit);
            await entered.Task.WaitAsync(Limit);
            finish.TrySetResult();
            await page.Completion.WaitAsync(Limit);
            Assert.That(page.Status, Is.EqualTo("Completed"));
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    /// <summary>
    ///     <para>
    ///         首屏之后的一页被阻塞时，发送、切换模型、切换权限与确认权限迁移都完成必要检查并进入运行时流程；
    ///         切换会话取消视口请求不打断后台运行。
    ///     </para>
    ///     <para>
    ///         While a post-first-screen page is blocked, sending, switching model, switching permission mode, and
    ///         confirming permission migration all finish their checks and enter the runtime flow; switching sessions
    ///         cancels viewport requests without interrupting the background run.
    ///     </para>
    /// </summary>
    [Test]
    public async Task BlockedDetailRead_DoesNotBlockFourOperationPaths_OrBackgroundRuns()
    {
        using var fixture = await Fixture.CreateAsync();
        var       seed    = await fixture.SeedPagedSessionAsync(Notes(205));
        var       id      = seed.SessionId;
        var       entered = Signal();
        var       finish  = Signal();
        var factory = new DesktopSessionFactory((_, _) => new ScriptedModel(entered, finish), new Credentials(),
                                                fixture.Config);
        await using var manager = new DesktopSessionManager();
        var page = NewPage(manager, factory, fixture, id);
        await page.EnsureMetadataLoadedAsync();
        var release = Signal();
        var blocked = Signal();
        var calls   = 0;
        // 第 1 次读取是共享首屏；首屏后的后台补齐在第 2 次读取阻塞，模拟视口详情读取被阻塞。
        // The first read is the shared first screen; the background fill after it blocks at the second read, standing
        // in for a blocked viewport detail read.
        page.CatalogForTests!.TestBeforeWindowRead = async _ =>
        {
            if (++calls != 2) return;
            blocked.TrySetResult();
            await release.Task;
        };
        await page.EnsureHistoryLoadedAsync();
        page.IsSelected = true;
        page.UpdateViewport(new TimelineViewport(600, 0, 600, null, null));
        await blocked.Task.WaitAsync(Limit);
        Assert.That(page.HasEarlierHistory, Is.True, "前置：首屏之后仍有未加载历史。");
        var seedGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        var seedNotes  = seedGroup.Items.Count;
        Assert.That(seedNotes + page.Items.OfType<MessageItemViewModel>().Count(), Is.EqualTo(50),
                    "前置：首屏只挂载最新的 50 条（种子用户消息与回复计入页内）。");

        await fixture.AppendHistoryAsync(id, [Process(id, "late-note", "late", seed.TurnId, seed.RunId)]);
        // 加入同一在途读取：后续路径都不得等待它。
        // Join the same in-flight read: none of the later paths may wait for it.
        var viewport = page.LoadHistoryAsync();
        Assert.That(viewport.IsCompleted, Is.False, "前置：详情页读取被阻塞。");
        Assert.That(page.CanConfigure, Is.True, "前置：运行时尚未打开。");

        // 路径一：发送续聊。运行时打开并进入模型请求，而详情读取仍被阻塞。
        // Path one: continuing the chat. The runtime opens and reaches the model request while the detail read stays blocked.
        page.Draft = "continue";
        var send = page.SendAsync();
        await entered.Task.WaitAsync(Limit);
        Assert.That(viewport.IsCompleted, Is.False, "发送路径不得等待被阻塞的详情读取。");
        Assert.That(page.CanConfigure, Is.False, "发送路径必须进入运行时流程。");

        // 切换会话取消旧视口请求：后台运行不中断，完成后回复照常落地。
        // Switching sessions cancels the old viewport request: the background run is not interrupted and completes normally.
        page.IsSelected = true;
        page.IsSelected = false;
        page.IsSelected = true;
        Assert.That(page.IsRunning, Is.True, "切换视口不得中断后台运行。");
        finish.TrySetResult();
        await page.Completion.WaitAsync(Limit);
        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(item => item.Content == "offline answer"), Is.True);
        await send;

        // 路径二：切换模型。
        // Path two: switching the model.
        await page.SelectModelAsync(page.ModelOptions.Single(item => item.ModelId == "offline"), null).WaitAsync(Limit);
        Assert.That(viewport.IsCompleted, Is.False, "模型切换路径不得等待被阻塞的详情读取。");

        // 路径三：切换权限模式。
        // Path three: switching the permission mode.
        await page.SelectPermissionModeAsync(SessionApprovalMode.AIAutoReview).WaitAsync(Limit);
        Assert.That(page.PermissionMode, Is.EqualTo(SessionApprovalMode.AIAutoReview));
        Assert.That(viewport.IsCompleted, Is.False, "权限路径不得等待被阻塞的详情读取。");

        // 路径四：确认权限迁移。越过历史读取后由运行时给出明确结果（新会话首提交即带迁移记录，拒绝重复确认）。
        // Path four: confirming permission migration. The runtime gives a definite result after the history read
        // (a new session's first commit already carries the migration record, so re-confirmation is rejected).
        await page.ConfirmPermissionMigrationCommand.ExecuteAsync().WaitAsync(Limit);
        Assert.That(page.PermissionMigrationError, Does.Contain("权限迁移"),
                    "迁移路径必须越过历史读取并进入运行时，而不是卡在历史读取。");
        Assert.That(viewport.IsCompleted, Is.False, "迁移路径不得等待被阻塞的详情读取。");

        release.TrySetResult();
        await viewport.WaitAsync(Limit);
        Assert.That(seedGroup.Items, Has.Count.EqualTo(seedNotes),
                    "被切换取消的详情页即使迟到返回也不并入时间线。");
        Assert.That(page.HasEarlierHistory, Is.True);
        Assert.That(page.Notice, Is.Empty, "正常取消不进入错误提示。");

        // 切回后依次请求两端，合并未挂载的旧说明和迟到的说明。
        page.UpdateViewport(new TimelineViewport(600, 0, 12000, null, null));
        await page.LoadHistoryAsync().WaitAsync(Limit);
        page.UpdateViewport(new TimelineViewport(600, 11400, 12000, null, null));
        await page.HistoryPumpCompletion.WaitAsync(Limit);
        var notes = seedGroup.Items.OfType<MessageItemViewModel>()
                         .Where(item => item.Content.StartsWith("note ", StringComparison.Ordinal) || item.Content == "late")
                         .ToArray();
        Assert.That(notes, Has.Length.EqualTo(206), $"释放后 205 条说明与迟到的 1 条按需并入，不重不漏。 historyNotice='{page.HistoryNotice}' notice='{page.Notice}' earlier={page.HasEarlierHistory} later={page.HasLaterHistory} reads={page.CatalogForTests!.BatchReadCount} items={page.Items.Count} groups={page.Items.OfType<ProcessGroupItemViewModel>().Count()} groupSizes={string.Join(",", page.Items.OfType<ProcessGroupItemViewModel>().Select(g => g.Items.Count))} messages={string.Join("|", page.Items.OfType<MessageItemViewModel>().Select(m => m.Content))} firstNote={notes.FirstOrDefault()?.Content} lastNote={notes.LastOrDefault()?.Content} catalogEntries={page.CatalogForTests!.SnapshotEntries().Entries.Count}");
        Assert.That(notes.Select(item => item.Id).Distinct().Count(), Is.EqualTo(206), "按稳定历史 ID 去重。");
        Assert.That(page.HasEarlierHistory, Is.False);
        Assert.That(page.Notice, Is.Empty);
        Assert.That(page.CatalogForTests!.FullScanCount, Is.Zero, "v3 追加核对与补齐不得触发旧日志扫描。");
    }

    /// <summary>
    ///     <para>
    ///         A → B → A 快速切换：被阻塞的旧视口请求在切换后完成时按选择代次丢弃，不进入错误提示；
    ///         切回后可以重新加载并得到完整页。
    ///     </para>
    ///     <para>
    ///         A fast A → B → A switch: a blocked old viewport request that completes after the switch is discarded by
    ///         the selection generation without an error notice; after switching back it reloads and gets the full page.
    ///     </para>
    /// </summary>
    [Test]
    public async Task FastSwitchDiscardsLatePage_AllowsRetry_AndNeverSurfacesCancellation()
    {
        using var fixture = await Fixture.CreateAsync();
        var id      = (await fixture.SeedPagedSessionAsync(Notes(205))).SessionId;
        await using var manager = new DesktopSessionManager();
        var page = NewPage(manager, new DesktopSessionFactory((_, _) => new ScriptedModel(Signal(), Signal()),
                                                              new Credentials(), fixture.Config), fixture, id);
        await page.EnsureMetadataLoadedAsync();
        var release = Signal();
        var blocked = Signal();
        var calls   = 0;
        // 第 1 次读取是共享首屏；首屏后的后台补齐在第 2 次读取阻塞，第 3 次起放行以便重试。
        // The first read is the shared first screen; the background fill after it blocks at the second read, and reads
        // from the third on pass so the retry can succeed.
        page.CatalogForTests!.TestBeforeWindowRead = async _ =>
        {
            if (++calls != 2) return;
            blocked.TrySetResult();
            await release.Task;
        };
        await page.EnsureHistoryLoadedAsync();
        page.IsSelected = true;
        page.UpdateViewport(new TimelineViewport(600, 0, 600, null, null));
        await blocked.Task.WaitAsync(Limit);
        Assert.That(page.HasEarlierHistory, Is.True);
        var noticeBefore = page.Notice;
        Assert.That(page.Notice, Is.Empty, "前置：首屏加载没有错误提示。");
        var firstPage = page.Items.OfType<ProcessGroupItemViewModel>().Single().Items.Count +
                        page.Items.OfType<MessageItemViewModel>().Count();
        Assert.That(firstPage, Is.EqualTo(50));

        page.IsSelected = true;
        // 加入同一在途读取，等待它结束即等待后台补齐结束。
        // Joining the same in-flight read, so awaiting it waits for the background fill to finish.
        var late = page.LoadHistoryAsync();
        Assert.That(late.IsCompleted, Is.False, "前置：补齐读取被阻塞。");

        // A → B：切换触发取消并推进选择代次，但阻塞中的页读取仍会迟到返回；停留在 B 时它必须被丢弃。
        // A → B: switching triggers cancellation and advances the generation, but the blocked page read still returns
        // late; while staying on B it must be discarded.
        page.IsSelected = false;
        release.TrySetResult();
        await late.WaitAsync(Limit);
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().Single().Items.Count +
                    page.Items.OfType<MessageItemViewModel>().Count(),
                    Is.EqualTo(firstPage), "迟到页必须按选择代次丢弃。");
        Assert.That(page.HasEarlierHistory, Is.True);
        Assert.That(page.Notice, Is.EqualTo(noticeBefore), "正常取消不得进入错误提示。");
        Assert.That(page.Status, Is.Not.EqualTo("操作失败"));

        // 切回 A 并重新加载：得到完整时间线，不重不漏。
        // Switching back to A and loading again yields the complete timeline without duplicates or gaps.
        page.IsSelected = true;
        page.UpdateViewport(new TimelineViewport(600, 0, 600, null, null));
        await page.LoadHistoryAsync().WaitAsync(Limit);
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().Single().Items.Count +
                    page.Items.OfType<MessageItemViewModel>().Count(),
                    Is.EqualTo(207), "种子 2 条加 205 条说明全部挂载，不重不漏。");
        Assert.That(page.HasEarlierHistory, Is.False);
        Assert.That(page.Notice, Is.EqualTo(noticeBefore), "重试成功后仍无错误提示。");
    }

    /// <summary>
    ///     <para>
    ///         异步整轮复制：目录中尚未挂载的更早说明段按需读取并入；未可靠落盘的内存回复参与复制；
    ///         多条 final 按本条序号截止；同步提取规则保持不变。
    ///     </para>
    ///     <para>
    ///         Async turn copy: earlier unmounted notes are read on demand from the catalog and merged; replies not yet
    ///         reliably persisted still take part; multiple finals cut off at the reply's sequence; synchronous
    ///         extraction rules stay unchanged.
    ///     </para>
    /// </summary>
    [Test]
    public async Task TurnCopyAsync_MergesCatalogNotesAndUnflushedReplies_WithFinalCutoff()
    {
        using var fixture = await Fixture.CreateAsync();
        var runId   = Guid.NewGuid().ToString("N");
        var turnId  = Guid.NewGuid().ToString("N");
        // 每条记录单独成批，使截止序号在各段之间可区分。
        // Each record lands in its own batch so the cutoff sequence differs between segments.
        var id      = (await fixture.SeedPagedSessionAsync(
            [(SessionHistoryKind.Process, "before"), (SessionHistoryKind.Final, "first"),
             (SessionHistoryKind.Process, "late"), (SessionHistoryKind.Final, "last")], turnId, runId,
            separateBatches : true)).SessionId;
        await using var manager = new DesktopSessionManager();
        var page = NewPage(manager, new DesktopSessionFactory((_, _) => new ScriptedModel(Signal(), Signal()),
                                                              new Credentials(), fixture.Config), fixture, id);
        await page.LoadHistoryAsync();
        var finals = page.Items.OfType<MessageItemViewModel>()
                         .Where(item => item.IsAssistantMessage && item.Content is "first" or "last").ToArray();
        Assert.That(finals.Select(item => item.Content), Is.EqualTo(new[] { "first", "last" }),
                    "种子回复属于更早回合，不参与本 run 的多条 final。");

        // 未可靠落盘的回复：只存在于内存，目录中没有它的记录。
        // An unflushed reply: memory only, absent from the catalog.
        page.ApplyHistory(new SessionHistoryItem
        {
            Id = "live-final", Sequence = 999, SessionId = id, TurnId = turnId, RunId = runId,
            Kind = SessionHistoryKind.Final, Text = "live answer"
        });
        var live = page.Items.OfType<MessageItemViewModel>().Single(item => item.Id == "live-final");

        Assert.That(await page.GetTurnCopyTextAsync(finals[0], CancellationToken.None), Is.EqualTo("before\n\nfirst"),
                    "多条 final：更早回复的复制截止于本条序号。");
        Assert.That(await page.GetTurnCopyTextAsync(finals[1], CancellationToken.None),
                    Is.EqualTo("before\n\nfirst\n\nlate\n\nlast"), "已挂载的说明段与回答段按序合并。");
        Assert.That(await page.GetTurnCopyTextAsync(live, CancellationToken.None),
                    Is.EqualTo("before\n\nfirst\n\nlate\n\nlast\n\nlive answer"), "未落盘的内存回复并入整轮复制。");
        Assert.That(finals[1].TurnCopyText, Is.EqualTo("before\n\nfirst\n\nlate\n\nlast"), "同步提取规则保持不变。");
        Assert.That(finals[0].TurnCopyTextProvider, Is.Not.Null, "视图经注入的异步入口按需读取缺失正文。");
        Assert.That(finals[0].ReportCopyFailure, Is.Not.Null);
        var catalog = page.CatalogForTests!;
        await catalog.TestRebuildWithEntryCapAsync(2, default);
        Assert.That(catalog.HasRelocatableEarlier, Is.True);
        var text = await catalog.ReadContentTurnCopyAsync(turnId, runId, (finals[1].Seq, finals[1].RecordIndex),
                                                          [], default);
        Assert.That(text, Is.Not.Null);
        var copied = text!.Split("\n\n");
        Assert.That(copied, Is.EqualTo(new[] { "before", "first", "late", "last" }));
    }

    /// <summary>
    ///     <para>整轮复制超过预算时明确失败并经会话提示通道报告；取消返回 null，两者都不更新剪贴板。</para>
    ///     <para>
    ///         Turn copy exceeding the budget fails explicitly through the session's notice channel; cancellation
    ///         returns null, and neither path touches the clipboard.
    ///     </para>
    /// </summary>
    [Test]
    public async Task TurnCopyAsync_OverflowFailsExplicitly_AndCancellationKeepsClipboard()
    {
        await using var manager = new DesktopSessionManager();
        var page = NewPage(manager, new DesktopSessionFactory(), new Fixture("unused", "unused", "unused"), null);
        var oversized = new string('x', 8 * 1024 * 1024 / 2 + 1);
        page.ApplyHistory(new SessionHistoryItem
        {
            Id = "big-1", SessionId = "session", Sequence = 1, TurnId = "t", RunId = "r",
            Kind = SessionHistoryKind.Final, Text = oversized
        });
        page.ApplyHistory(new SessionHistoryItem
        {
            Id = "big-2", SessionId = "session", Sequence = 2, TurnId = "t", RunId = "r",
            Kind = SessionHistoryKind.Final, Text = oversized
        });
        var reply = page.Items.OfType<MessageItemViewModel>().Last();

        Assert.That(async () => await page.GetTurnCopyTextAsync(reply, CancellationToken.None),
                    Throws.TypeOf<InvalidOperationException>().With.Message.Contains("预算"));
        reply.ReportCopyFailure!(new InvalidOperationException("整轮复制超过预算"));
        Assert.That(page.Notice, Does.Contain("超过预算"), "失败经会话提示通道明确展示，而不是静默。");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.That(await page.GetTurnCopyTextAsync(reply, cancellation.Token), Is.Null, "取消保留原剪贴板且不提示。");
    }

    [Test]
    public async Task TurnCopyAsync_CountsUtf8AndSeparatorsAtBudgetBoundary()
    {
        await using var manager = new DesktopSessionManager();
        var page = NewPage(manager, new DesktopSessionFactory(), new Fixture("unused", "unused", "unused"), null);
        var text = new string('界', (8 * 1024 * 1024 - 2) / 3);
        page.ApplyHistory(new SessionHistoryItem
        {
            Id = "utf8-first", SessionId = "session", Sequence = 1, TurnId = "t", RunId = "r",
            Kind = SessionHistoryKind.Final, Text = text
        });
        page.ApplyHistory(new SessionHistoryItem
        {
            Id = "utf8-second", SessionId = "session", Sequence = 2, TurnId = "t", RunId = "r",
            Kind = SessionHistoryKind.Final, Text = ""
        });
        var reply = page.Items.OfType<MessageItemViewModel>().Last();
        Assert.That(Encoding.UTF8.GetByteCount((await page.GetTurnCopyTextAsync(reply, CancellationToken.None))!),
                    Is.EqualTo(8 * 1024 * 1024));
        page.ApplyHistory(new SessionHistoryItem
        {
            Id = "utf8-third", SessionId = "session", Sequence = 3, TurnId = "t", RunId = "r",
            Kind = SessionHistoryKind.Final, Text = "x"
        });
        var over = page.Items.OfType<MessageItemViewModel>().Last();
        Assert.That(async () => await page.GetTurnCopyTextAsync(over, CancellationToken.None),
                    Throws.InvalidOperationException.With.Message.Contains("预算"));
    }

    private static SessionViewModel NewPage(DesktopSessionManager manager, DesktopSessionFactory factory,
                                            Fixture fixture, string? id) => new(
        manager, factory, fixture.Root, id, fixture.Store, dispatch : action =>
        {
            action();
            return ValueTask.CompletedTask;
        })
    {
        ModelOptions = [new ModelChoice("offline", "offline")]
    };

    private static SessionHistoryItem Process(string sessionId, string id, string text, string turnId, string runId) =>
        new()
        {
            Id = id, SessionId = sessionId, TurnId = turnId, RunId = runId, Kind = SessionHistoryKind.Process, Text = text
        };

    private static (string Kind, string Text)[] Notes(int count) =>
        Enumerable.Range(0, count).Select(index => (SessionHistoryKind.Process, $"note {index}")).ToArray();

    [Test]
    public async Task R4B_LongRunMatchesAcrossStoresAndSurvivesSelectionChanges()
    {
        using var fixture = await Fixture.CreateAsync();
        await using var workspace = await R2CTestWorkspace.CreateAsync();
        var turn = R2CTestWorkspace.NewHex32();
        var run = R2CTestWorkspace.NewHex32();
        const int count = 875;
        var expected = Enumerable.Range(1, count).Select(i => $"entry-body-{i}").ToArray();
        var seed = await fixture.SeedPagedSessionAsync(expected.Select((text, i) =>
            (i == count - 1 ? SessionHistoryKind.Final : SessionHistoryKind.Process, text)).ToArray(), turn, run);
        await using (var connection = await workspace.OpenAsync())
            R2CTestWorkspace.SeedSessionWithTurnAndEntries(connection, seed.SessionId, turn, run, count);

        await using var manager = new DesktopSessionManager();
        var factory = new DesktopSessionFactory();
        var a = new SessionViewModel(manager, factory, fixture.Root, seed.SessionId, workspace.RootDirectory)
        {
            IsolatedDatabase = workspace.Database, IsSelected = true
        };
        var b = NewPage(manager, factory, fixture, seed.SessionId);
        var resumeReadsBeforeOpen = workspace.Database.StrictResumeReadCount;
        await a.LoadHistoryAsync();
        var catalog = a.CatalogForTests!;
        Assert.That(catalog.ContentRowsRead, Is.EqualTo(50));
        Assert.That(catalog.ContentBodiesMaterialized, Is.EqualTo(50));
        Assert.That(catalog.ContentBodyBytesMaterialized, Is.LessThan(expected.Sum(text => System.Text.Encoding.UTF8.GetByteCount(text))));
        Assert.That(workspace.Database.StrictResumeReadCount, Is.EqualTo(resumeReadsBeforeOpen));
        Assert.That(catalog.EntryCount, Is.LessThanOrEqualTo(201));
        Assert.That(catalog.DescribeRunRange(run, null, null).LogicalCount, Is.EqualTo(count - 1));
        var mounted = a.ResidentRecordCount;
        var blocked = Signal();
        var release = Signal();
        catalog.TestPageGate = async _ =>
        {
            catalog.TestPageGate = null;
            blocked.TrySetResult();
            await release.Task.WaitAsync(Limit);
        };
        a.UpdateViewport(new TimelineViewport(600, 1, 2000, null, null));
        var late = a.HistoryPumpCompletion;
        try
        {
            await blocked.Task.WaitAsync(Limit);
            a.IsSelected = false;
            b.IsSelected = true;
            await b.LoadHistoryAsync();
            b.IsSelected = false;
            a.IsSelected = true;
        }
        finally
        {
            release.TrySetResult();
        }
        await late.WaitAsync(Limit);
        Assert.That(a.ResidentRecordCount, Is.EqualTo(mounted));
        Assert.That(a.Notice, Is.Empty);

        foreach (var page in new[] { a, b })
        {
            var source = page.CatalogForTests!;
            var reply = page.Items.OfType<MessageItemViewModel>().Single(m => m.Content == expected[^1]);
            Assert.That(await page.GetTurnCopyTextAsync(reply, default), Is.EqualTo(string.Join("\n\n", expected)));
            var window = await source.ReadRunWindowAsync(run, new(HistoryWindowDirection.Tail, null, 37, 65536), default);
            var reverse = new List<SessionHistoryItem>();
            while (true)
            {
                Assert.That(window.Items, Is.Not.Empty);
                reverse.AddRange(window.Items.Reverse());
                if (!window.HasEarlier) break;
                window = await source.ReadRunWindowAsync(run,
                    new(HistoryWindowDirection.Earlier, window.DisplayPositions[0], 37, 65536), default);
            }
            reverse.Reverse();
            Assert.That(reverse.Select(item => item.Text), Is.EqualTo(expected[..^1]));
            Assert.That(reverse.Select(item => item.Id).Distinct().Count(), Is.EqualTo(count - 1));
            var forward = new List<string>();
            while (true)
            {
                forward.AddRange(window.Items.Select(item => item.Id));
                if (!window.HasLater) break;
                window = await source.ReadRunWindowAsync(run,
                    new(HistoryWindowDirection.Later, window.DisplayPositions[^1], 37, 65536), default);
                Assert.That(window.Items, Is.Not.Empty);
            }
            Assert.That(forward, Is.EqualTo(reverse.Select(item => item.Id)));
            var middle = await source.ReadRunWindowAroundAsync(run, reverse[400].Id, 11, 65536, default);
            Assert.That(middle!.Items.Select(item => item.Text), Does.Contain(expected[400]));
        }
        Assert.That(catalog.EntryCount, Is.LessThanOrEqualTo(201));
        await using (var connection = await workspace.OpenAsync())
        using (var tx = connection.BeginTransaction())
        {
            var nextRun = R2CTestWorkspace.NewHex32();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            const long appendedPosition = count + 2;
            const long nextPosition = count + 3;
            R2CTestWorkspace.InsertCommitBatch(connection, tx, seed.SessionId, appendedPosition, "old-run-append", 1, now);
            R2CTestWorkspace.InsertCommitBatch(connection, tx, seed.SessionId, nextPosition, "new-run", 1, now);
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO session_run (session_id,turn_id,run_id,run_order,started_commit_pos,started_utc)
                VALUES ($sid,$tid,$rid,1,$pos,$now);
                INSERT INTO timeline_entry (session_id,display_entry_id,first_commit_position,first_event_index,
                    last_settled_commit_position,row_version,turn_id,run_id,entry_kind)
                VALUES ($sid,'old-run-appended',$oldpos,0,$oldpos,1,$tid,$oldrun,'process');
                UPDATE session SET last_commit_position=$pos WHERE session_id=$sid;
                """;
            command.Parameters.AddWithValue("$sid", seed.SessionId);
            command.Parameters.AddWithValue("$tid", turn);
            command.Parameters.AddWithValue("$rid", nextRun);
            command.Parameters.AddWithValue("$pos", nextPosition);
            command.Parameters.AddWithValue("$oldpos", appendedPosition);
            command.Parameters.AddWithValue("$oldrun", run);
            command.Parameters.AddWithValue("$now", now);
            command.ExecuteNonQuery();
            command.CommandText = """
                INSERT INTO timeline_entry (session_id,display_entry_id,first_commit_position,first_event_index,
                    last_settled_commit_position,row_version,turn_id,run_id,entry_kind)
                VALUES ($sid,$id,$pos,$idx,$pos,1,$tid,$rid,'process');
                """;
            var idParameter = command.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
            var indexParameter = command.Parameters.Add("$idx", Microsoft.Data.Sqlite.SqliteType.Integer);
            for (var i = 0; i < 250; i++)
            {
                idParameter.Value = $"new-run-{i}";
                indexParameter.Value = i;
                command.ExecuteNonQuery();
            }
            tx.Commit();
        }
        await catalog.EnsureFreshAsync(default);
        Assert.That(catalog.TryGetExactRunRange(run, null, null, out var oldRange), Is.True);
        Assert.That(oldRange.LogicalCount, Is.EqualTo(count));
        var oldTail = await catalog.ReadRunWindowAsync(run, new(HistoryWindowDirection.Tail, null, 10, 65536), default);
        Assert.That(oldTail.Items[^1].Id, Is.EqualTo("old-run-appended"));
    }

    private sealed record Seed(string SessionId, string TurnId, string RunId);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Fixture(string root, string store, string config) : IDisposable
    {
        public string Root   { get; } = root;
        public string Store  { get; } = store;
        public string Config { get; } = config;

        public void Dispose()
        {
            var parent = Path.GetDirectoryName(Root)!;
            if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var parent = Path.Combine(Path.GetTempPath(), "tinyharness-history-lifecycle-" + Guid.NewGuid().ToString("N"));
            var fixture = new Fixture(Path.Combine(parent, "workspace"), Path.Combine(parent, "sessions"),
                                      Path.Combine(parent, "user.json"));
            try
            {
                Directory.CreateDirectory(fixture.Root);
                Directory.CreateDirectory(fixture.Store);
                await DesktopOfflineConfig.SaveAsync(fixture.Config, fixture.Store, Identity.Endpoint);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        /// <summary>
        ///     <para>写入一个真实回合，再按给定种类与正文追加历史，使首屏之后仍有可分页历史。</para>
        ///     <para>
        ///         Writes one real turn, then appends history of the given kinds and texts so paging continues after the
        ///         first screen.
        ///     </para>
        /// </summary>
        public async Task<Seed> SeedPagedSessionAsync(IReadOnlyList<(string Kind, string Text)> items,
                                                      string? turnId = null, string? runId = null,
                                                      bool separateBatches = false)
        {
            var session    = new ChatSession(Guid.NewGuid().ToString("N"), Root, Identity);
            var client     = new QueuedClient();
            client.EnqueueText("offline answer");
            await DesktopSessionHistory.SubmitV3Async(Store, session, client, "history lifecycle tests", "seed session",
                                                    CancellationToken.None);
            var seededTurn = session.Turns.Single();
            var seededRun  = seededTurn.Runs.Single().Id;
            var history = items.Select(item => new SessionHistoryItem
            {
                Id = string.Empty, SessionId = session.Id, TurnId = turnId ?? seededTurn.Id,
                RunId = runId ?? seededRun, Kind = item.Kind, Text = item.Text
            }).ToArray();
            if (separateBatches)
                foreach (var item in history) await AppendHistoryAsync(session.Id, [item]);
            else if (history.Length > 0)
                await AppendHistoryAsync(session.Id, history);
            return new Seed(session.Id, seededTurn.Id, seededRun);
        }

        public async Task AppendHistoryAsync(string sessionId, IReadOnlyList<SessionHistoryItem> items)
        {
            using var writer = await DesktopSessionHistory.TimelineWriterAsync(Store, sessionId, reopen : true);
            await writer.AppendTimelineAsync(items.Select(item => new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem)))
                                                 .ToArray(), CancellationToken.None);
        }

        public async Task<string> CreateLegacySessionAsync(string sessionId)
        {
            var snapshot = (await DesktopSessionHistory.ReadAsync(Store, sessionId, CancellationToken.None))!;
            var legacy = snapshot with
            {
                Id = Guid.NewGuid().ToString("N"), ModelSelections = [],
                PermissionSelectionV2 = null, PermissionMigration = null, PermissionSelection = null,
                Turns = snapshot.Turns.Select(turn => turn with
                {
                    Runs = turn.Runs.Select(run => run with { ModelSelectionRevision = null }).ToArray()
                }).ToArray(),
                Conversation = snapshot.Conversation! with { CheckpointModelSelectionRevision = null }
            };
            var restored = SessionResume.Restore(legacy, Root, legacy.Conversation.Messages[0].Content);
            using var writer = await DesktopSessionHistory.TimelineWriterAsync(Store, legacy.Id);
            await writer.CommitAsync(restored.Session, restored.Context, CancellationToken.None);
            return legacy.Id;
        }
    }

    private sealed class Credentials : ICredentialStore
    {
        public bool    IsSupported                              => true;
        public string? Read(string   targetName)                => "offline-fixture-key";
        public void    Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool    Delete(string targetName)                => throw new NotSupportedException();
    }

    private sealed class QueuedClient : QueuedChatClient
    {
        protected override string EmptyQueueMessage => "No scripted response.";
    }

    private sealed class ScriptedModel(TaskCompletionSource entered, TaskCompletionSource finish) : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await finish.Task.WaitAsync(cancellationToken);
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "offline answer" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }
}
