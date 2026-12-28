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
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

public sealed partial class DesktopLiveFeedbackTests
{
    // ---------- Finding 1：含图恢复路径下已绑定正式历史身份的记录不得被正文去重误删 ----------

    /// <summary>
    ///     <para>
    ///         Finding 1 场景 A：当前活动 Run 自身含图并触发 <see cref="SessionUserHistoryProjection.RequiresRecovery" />，
    ///         同时包含两条正文完全相同、各有独立正式历史 ID 的纯文本补充；缓存淘汰与重载后所有独立正式消息均保留，
    ///         再次加载与后续正式实时历史到达均不产生重复。
    ///     </para>
    ///     <para>
    ///         Finding 1 scenario A: the active run itself carries an image and enters
    ///         <see cref="SessionUserHistoryProjection.RequiresRecovery" /> while holding two same-body plain-text
    ///         amendments with distinct formal history IDs; cache eviction and reload keep every formal message, and
    ///         neither reloading the same catalog nor later formal live history creates duplicates.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ImageSessionRecovery_BoundSameTextAmendmentsInActiveRunSurviveEvictionAndReloadWithoutDropping()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       token   = TestContext.CurrentContext.CancellationToken;

        var sessionId = Guid.NewGuid().ToString("N");
        var turnId    = Guid.NewGuid().ToString("N");
        var runId     = Guid.NewGuid().ToString("N");
        var prepared  = SinglePreparedImageInput();
        var imageFact = new SessionImageInputFact(SessionImageInputFact.SchemaName, turnId, null, 0, prepared.Input);
        var imageText = imageFact.ValidateAndGetText();

        var session = new ChatSession(sessionId, fixture.First, Fixture.Identity);
        var turn    = new SessionTurn(turnId, imageText) { ImageInput = imageFact };
        turn.AddRun(new SessionRun(runId, sessionId, turnId));
        session.AddTurn(turn);

        SessionHistoryItem initialFormal;
        SessionHistoryItem amend1Formal;
        SessionHistoryItem amend2Formal;
        using (var writer = new SessionStoreWriter(fixture.Store, sessionId))
        {
            await writer.SaveImagesAsync(prepared, token);
            await writer.CommitAsync(session, new ConversationContext(), token);

            // 首条正式用户历史省略 imageInput，真实触发当前轮次的 UseHistoryWithImage 恢复路径。
            var initialBatch = await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit",
                                     JsonSerializer.SerializeToElement(new AuditRecord { RunId = runId, Kind = "run.started" },
                                                                       PersistenceJsonContext.Default.AuditRecord)),
                UserHistoryLogRecord(sessionId, turnId, runId, imageText)
            ], token);
            initialFormal = DeserializeHistory(initialBatch[1]) with { ImageInput = prepared.Input };
            initialFormal = initialFormal.WithImageInputDisplayId();

            var batch1 = await writer.AppendRecordsAsync([
                AmendmentLogRecord(turnId, runId, "继续"),
                UserHistoryLogRecord(sessionId, turnId, runId, "继续")
            ], token);
            amend1Formal = DeserializeHistory(batch1[1]);

            var batch2 = await writer.AppendRecordsAsync([
                AmendmentLogRecord(turnId, runId, "继续"),
                UserHistoryLogRecord(sessionId, turnId, runId, "继续")
            ], token);
            amend2Formal = DeserializeHistory(batch2[1]);
        }

        await using var manager = new DesktopSessionManager();
        var page = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                        dispatch : action =>
                                        {
                                            action();
                                            return ValueTask.CompletedTask;
                                        }) { UseLegacyCatalogForTests = true };
        page.IsSelected = true;

        // 模拟当前活动 Run 正在运行：首条含图消息已实时确认，两条同正文补充仍处于待确认占位（正式历史已落盘但尚未实时发布）。
        SetRunning(page);
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : initialFormal));
        page.ApplyLiveEvent(new DesktopEvent("state", runId, "运行中"));
        var pending1 = MessageItemViewModel.CreatePendingUser("继续", null, null, _ => { }, "补充已排队，等待生效");
        var pending2 = MessageItemViewModel.CreatePendingUser("继续", null, null, _ => { }, "补充已排队，等待生效");
        AddPendingUserMessage(page, pending1);
        AddPendingUserMessage(page, pending2);

        // 运行中触发真实多会话切换淘汰缓存（逐出首条已确认消息，保留待确认占位），再切回重载真实目录。
        EvictViaRealSessionSwitches(page, manager, fixture);
        Assert.That(page.HasHistoryCatalog, Is.False);
        page.IsSelected = true;
        await page.LoadHistoryAsync();

        var catalog = page.CatalogForTests!;
        Assert.That(catalog.FullScanCount, Is.EqualTo(3), "断言目录真实进入 SessionUserHistoryProjection.RequiresRecovery 恢复路径。");
        var entries = catalog.SnapshotEntries().Entries;
        Assert.That(entries, Has.Count.EqualTo(3));
        Assert.That(entries.All(e => e.IsProjectedInput && e.HistorySequence is not null), Is.True,
                    "每条目录项都必须已绑定正式 history 记录。");
        Assert.That(entries[0].UseHistoryWithImage, Is.True);
        Assert.That(entries[1].UseHistoryDirectly && entries[1].Id == amend1Formal.Id, Is.True);
        Assert.That(entries[2].UseHistoryDirectly && entries[2].Id == amend2Formal.Id, Is.True);

        var expectedIds = new[] { initialFormal.Id, amend1Formal.Id, amend2Formal.Id };
        var users = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(users.Select(m => m.Id), Is.EqualTo(expectedIds),
                    "所有独立正式输入均须按真实顺序与稳定 ID 显示，不得被正文去重误删。");
        Assert.That(users.Select(m => m.Content), Is.EqualTo(new[] { imageText, "继续", "继续" }));
        Assert.That(users.All(m => !m.IsPendingConfirmation && !m.HasPendingHint), Is.True,
                    "两条待确认占位应已被各自的正式历史原地替换。");

        // 再次加载相同目录窗口，不得产生重复。
        var repeatedWindow = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryReader.MaxPageBytes), token);
        page.ApplyHistoryBatch(repeatedWindow.Items);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).Select(m => m.Id),
                    Is.EqualTo(expectedIds), "重复加载相同目录不得产生重复消息。");

        // 后续正式实时历史到达时，按稳定 ID 去重，不得产生重复。
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : amend1Formal));
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : amend2Formal));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).Select(m => m.Id),
                    Is.EqualTo(expectedIds), "后续正式实时历史到达不得产生重复消息。");
    }

    /// <summary>
    ///     <para>
    ///         Finding 1 场景 B：较早轮次缺少正式展示历史触发整个目录的全局恢复路径时，当前活动 Run 的含图输入与多条
    ///         同正文正式补充均保持独立身份，不因全局恢复而被误删。
    ///     </para>
    ///     <para>
    ///         Finding 1 scenario B: when an earlier turn without formal display history triggers global catalog
    ///         recovery, the active run's image input and multiple same-body formal amendments keep their distinct
    ///         identities without being dropped.
    ///     </para>
    /// </summary>
    [Test]
    public async Task EarlierTurnTriggersImageRecovery_CurrentActiveRunBoundSameTextAmendmentsPreserveDistinctIdentities()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       token   = TestContext.CurrentContext.CancellationToken;

        var sessionId = Guid.NewGuid().ToString("N");
        var turn1Id   = Guid.NewGuid().ToString("N");
        var run1Id    = Guid.NewGuid().ToString("N");
        var turn2Id   = Guid.NewGuid().ToString("N");
        var run2Id    = Guid.NewGuid().ToString("N");

        var image1     = SinglePreparedImageInput();
        var image2     = SinglePreparedImageInput();
        var imageFact1 = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, null, 0, image1.Input);
        var imageFact2 = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn2Id, null, 0, image2.Input);
        var text1      = imageFact1.ValidateAndGetText();
        var text2      = imageFact2.ValidateAndGetText();

        var session = new ChatSession(sessionId, fixture.First, Fixture.Identity);
        var turn1   = new SessionTurn(turn1Id, text1) { ImageInput = imageFact1 };
        turn1.AddRun(new SessionRun(run1Id, sessionId, turn1Id));
        session.AddTurn(turn1);

        SessionHistoryItem turn2InitialFormal;
        SessionHistoryItem amend1Formal;
        SessionHistoryItem amend2Formal;
        SessionHistoryItem amend3Formal;
        using (var writer = new SessionStoreWriter(fixture.Store, sessionId))
        {
            // Turn 1：只有持久化图片 turn，故意没有正式 User history，触发整个目录的全局 RequiresRecovery。
            await writer.SaveImagesAsync(image1, token);
            await writer.CommitAsync(session, new ConversationContext(), token);
            await writer.AppendRecordsAsync([
                UserHistoryLogRecord(sessionId, turn1Id, run1Id, "turn 1 answer", kind : SessionHistoryKind.Final)
            ], token);

            // Turn 2（当前活动 Run）：含图首发与三条正文完全相同的纯文本补充，每条都有完整正式 history（含 imageInput）。
            var turn2 = new SessionTurn(turn2Id, text2) { ImageInput = imageFact2 };
            turn2.AddRun(new SessionRun(run2Id, sessionId, turn2Id));
            session.AddTurn(turn2);
            await writer.SaveImagesAsync(image2, token);
            await writer.CommitAsync(session, new ConversationContext(), token);

            var initBatch = await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit",
                                     JsonSerializer.SerializeToElement(new AuditRecord { RunId = run2Id, Kind = "run.started" },
                                                                       PersistenceJsonContext.Default.AuditRecord)),
                UserHistoryLogRecord(sessionId, turn2Id, run2Id, text2, imageInput : image2.Input)
            ], token);
            turn2InitialFormal = DeserializeHistory(initBatch[1]).WithImageInputDisplayId();

            var b1 = await writer.AppendRecordsAsync([
                AmendmentLogRecord(turn2Id, run2Id, "继续"),
                UserHistoryLogRecord(sessionId, turn2Id, run2Id, "继续")
            ], token);
            amend1Formal = DeserializeHistory(b1[1]);

            var b2 = await writer.AppendRecordsAsync([
                AmendmentLogRecord(turn2Id, run2Id, "继续"),
                UserHistoryLogRecord(sessionId, turn2Id, run2Id, "继续")
            ], token);
            amend2Formal = DeserializeHistory(b2[1]);

            var b3 = await writer.AppendRecordsAsync([
                AmendmentLogRecord(turn2Id, run2Id, "继续"),
                UserHistoryLogRecord(sessionId, turn2Id, run2Id, "继续")
            ], token);
            amend3Formal = DeserializeHistory(b3[1]);
        }

        var catalog = await SessionHistoryCatalog.LoadAsync(fixture.Store, sessionId, token);
        Assert.That(catalog, Is.Not.Null);
        Assert.That(catalog!.FullScanCount, Is.EqualTo(3), "较早轮次缺少正式历史必须触发全局目录恢复（三次扫描）。");
        var entries = catalog.SnapshotEntries().Entries;
        Assert.That(entries.Single(e => e.TurnId == turn1Id && e.Kind == SessionHistoryKind.User).HistorySequence, Is.Null,
                    "较早轮次确实未绑定正式历史，是恢复触发源。");
        var run2Entries = entries.Where(e => e.RunId == run2Id && e.Kind == SessionHistoryKind.User).ToArray();
        Assert.That(run2Entries, Has.Length.EqualTo(4));
        Assert.That(run2Entries.All(e => e.IsProjectedInput && e.HistorySequence is not null && e.UseHistoryDirectly), Is.True,
                    "当前 Run 的全部输入均进入恢复目录项且已绑定正式历史。");

        await using var manager = new DesktopSessionManager();
        var page = new SessionViewModel(manager, fixture.Factory, fixture.First, sessionId, fixture.Store,
                                        dispatch : action =>
                                        {
                                            action();
                                            return ValueTask.CompletedTask;
                                        }) { UseLegacyCatalogForTests = true };
        page.IsSelected = true;

        // 模拟 run2 正在运行且 amend1 已挂载在时间线上，再经目录重载（不经 pending，验证已挂载消息也不会误删同正文其他正式 ID）。
        SetRunning(page);
        page.ApplyLiveEvent(new DesktopEvent("history", run2Id, History : turn2InitialFormal));
        page.ApplyLiveEvent(new DesktopEvent("state", run2Id, "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("history", run2Id, History : amend1Formal));

        await page.LoadHistoryAsync();
        Assert.That(page.CatalogForTests!.FullScanCount, Is.EqualTo(3));

        var expectedRun2Ids = new[] { turn2InitialFormal.Id, amend1Formal.Id, amend2Formal.Id, amend3Formal.Id };
        var run2Users = page.Items.OfType<MessageItemViewModel>()
                                  .Where(m => m.IsUserMessage && m.RunId == run2Id)
                                  .ToArray();
        Assert.That(run2Users.Select(m => m.Id), Is.EqualTo(expectedRun2Ids),
                    "较早轮次触发全局恢复时，当前活动 Run 的三条同正文正式补充必须全部保留。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.IsUserMessage && m.TurnId == turn1Id),
                    Is.EqualTo(1), "较早轮次的恢复图片输入同样正常展示。");

        // 淘汰并重载，依然全部保留且无重复。
        EvictViaRealSessionSwitches(page, manager, fixture);
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage && m.RunId == run2Id).Select(m => m.Id),
                    Is.EqualTo(expectedRun2Ids));
    }

    /// <summary>
    ///     <para>
    ///         Finding 1 场景 C：真正未绑定正式历史的临时输入投影（未写正式历史的 <c>turn</c> 与 <c>run-amendment</c>）
    ///         在面对待确认占位、已实时确认消息、匹配与不匹配的图片输入 ID 及后续同正文独立输入时，既不造成重复气泡，
    ///         也不误删独立输入。
    ///     </para>
    ///     <para>
    ///         Finding 1 scenario C: genuinely unbound input projections (a persisted <c>turn</c> or <c>run-amendment</c>
    ///         without formal history yet) reconcile with pending placeholders, live-confirmed messages, matching and
    ///         non-matching image input IDs, and later same-body distinct inputs without duplicating bubbles or dropping
    ///         independent inputs.
    ///     </para>
    /// </summary>
    [Test]
    public async Task UnboundInputProjections_ReconcileWithPlaceholdersLiveMessagesImagesAndSameTextDistinctInputs()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       token   = TestContext.CurrentContext.CancellationToken;

        var sessionId = Guid.NewGuid().ToString("N");
        var turnId    = Guid.NewGuid().ToString("N");
        var runId     = Guid.NewGuid().ToString("N");
        var img1      = SinglePreparedImageInput();
        var img2      = SinglePreparedImageInput();
        var fact1     = new SessionImageInputFact(SessionImageInputFact.SchemaName, turnId, null, 0, img1.Input);
        var text1     = fact1.ValidateAndGetText();

        var session = new ChatSession(sessionId, fixture.First, Fixture.Identity);
        var turn    = new SessionTurn(turnId, text1) { ImageInput = fact1 };
        turn.AddRun(new SessionRun(runId, sessionId, turnId));
        session.AddTurn(turn);

        // 构造真实日志：turn（图片 img1，尚无正式 User history）+ 两条尚未写正式 history 的 run-amendment（纯文本与另一张图片 img2）。
        using (var writer = new SessionStoreWriter(fixture.Store, sessionId))
        {
            await writer.SaveImagesAsync(img1, token);
            await writer.CommitAsync(session, new ConversationContext(), token);

            await writer.AppendRecordsAsync([AmendmentLogRecord(turnId, runId, "补充正文")], token);

            var amend2Id = Guid.NewGuid().ToString("N");
            var fact2    = new SessionImageInputFact(SessionImageInputFact.SchemaName, turnId, amend2Id, 0, img2.Input);
            await writer.SaveImagesAsync(img2, token);
            await writer.AppendRecordsAsync([
                fact2.ToRecord(),
                AmendmentLogRecord(turnId, runId, fact2.ValidateAndGetText(), id : amend2Id, imageInputId : img2.Input.Id)
            ], token);
        }

        var catalog = await SessionHistoryCatalog.LoadAsync(fixture.Store, sessionId, token);
        Assert.That(catalog, Is.Not.Null);
        Assert.That(catalog!.FullScanCount, Is.EqualTo(3));
        var window = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryReader.MaxPageBytes), token);
        Assert.That(window.Items, Has.Count.EqualTo(3));
        Assert.That(window.Items.All(item => item.IsProjectedInput), Is.True, "三条输入均无正式 history，全部应为未绑定投影。");

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.LegacyFactory, fixture.First);
        SetRunning(page);
        page.ApplyLiveEvent(new DesktopEvent("state", runId, "运行中"));

        // 1. 首条图片 turn 已有实时确认消息（相同 ImageInput.Id），文本补充已有待确认占位，第二张不同图片 img2 无占位。
        var liveImg1 = History("formal-img-1", runId, SessionHistoryKind.User, text1) with
        {
            SessionId = sessionId, TurnId = turnId, Sequence = 10, ImageInput = img1.Input
        };
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : liveImg1.WithImageInputDisplayId()));
        var pendingText = MessageItemViewModel.CreatePendingUser("补充正文", null, null, _ => { }, "补充已排队，等待生效");
        AddPendingUserMessage(page, pendingText);

        for (var index = 0; index < window.Items.Count; index++)
            page.ApplyHistory(window.Items[index], recordIndex : window.RecordIndexes[index]);

        var usersAfterFirstLoad = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(usersAfterFirstLoad.Count(m => m.ImageInput?.Id == img1.Input.Id), Is.EqualTo(1),
                    "与已实时确认图片同 ID 的未绑定 turn 投影不得复制气泡。");
        Assert.That(usersAfterFirstLoad.Count(m => m.Content == "补充正文"), Is.EqualTo(1),
                    "与待确认占位匹配的未绑定 run-amendment 投影不得复制气泡。");
        Assert.That(usersAfterFirstLoad.Single(m => m.Content == "补充正文"), Is.SameAs(pendingText),
                    "待确认占位应保持等待正式历史确认。");
        Assert.That(usersAfterFirstLoad.Count(m => m.ImageInput?.Id == img2.Input.Id), Is.EqualTo(1),
                    "图片输入 ID 不同的未绑定投影即使正文相似也必须独立展示。");

        // 2. 已存在较早的正式纯文本消息（Seq = 3），随后出现更晚批次的同正文未绑定 run-amendment（Seq = 5，无占位）：
        //    后者来源批次晚于前者正式历史，绝不可能是前者的旧投影，不得被误删。
        page.ApplyLiveEvent(new DesktopEvent("history", runId,
                                             History : History("formal-same-1", runId, SessionHistoryKind.User, "同正文") with
                                             {
                                                 TurnId = turnId, Sequence = 3
                                             }));
        // 2a. 更早或同批次的旧投影（Seq = 2 <= 3）应视为前者的陈旧投影并跳过。
        page.ApplyHistory(History("stale-proj-1", runId, SessionHistoryKind.User, "同正文") with
        {
            TurnId = turnId, Sequence = 2, IsProjectedInput = true
        }, recordIndex : 0);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.Content == "同正文"), Is.EqualTo(1),
                    "早于已确认正式消息的陈旧未绑定投影必须跳过。");

        // 2b. 晚于已确认正式消息的新输入投影（Seq = 5 > 3）是独立输入，不得误删。
        page.ApplyHistory(History("later-proj-2", runId, SessionHistoryKind.User, "同正文") with
        {
            TurnId = turnId, Sequence = 5, IsProjectedInput = true
        }, recordIndex : 0);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.Content == "同正文").Select(m => m.Id),
                    Is.EqualTo(new[] { "formal-same-1", "later-proj-2" }),
                    "晚于已确认正式消息的同正文独立未绑定投影不得被误删。");
    }

    // ---------- Finding 2：目录先于实时事件确认消息后，已确认身份必须完整登记 ----------

    /// <summary>
    ///     <para>
    ///         Finding 2 场景 A &amp; B（真实宿主端到端）：
    ///         补充 A 落盘后实时事件被阻塞，先由目录重载原地确认 A；随后 A 的正式实时事件到达（不重复）；
    ///         在 Run 仍进行期间再次淘汰 A，捕获仅含 A 不含新输入 B 的真实目录快照，在提交窗口前创建同正文
    ///         待确认输入 B，再提交该旧窗口——A 正常恢复且绝不得劫持或移除 B 的待确认占位，随后 B 由自己的正式
    ///         历史完成确认，运行结束后 A、B 各显示一次且不误恢复草稿。
    ///     </para>
    ///     <para>
    ///         Finding 2 scenarios A &amp; B (real host end-to-end):
    ///         amendment A persists while its live event is blocked, and catalog reload confirms A in place; A's live
    ///         event then arrives without duplicating; while the run is still active, A is evicted a second time, a real
    ///         catalog snapshot containing A without new input B is read, a same-body pending amendment B is queued
    ///         before committing that window, and committing the A-only window restores A without hijacking or removing
    ///         B's pending placeholder; B then confirms from its own formal history with zero draft restoration.
    ///     </para>
    /// </summary>
    [Test]
    public async Task CatalogConfirmsAmendmentBeforeLiveEvent_SecondEvictionAndSameTextNewAmendmentNeverHijacksPendingB()
    {
        using var root          = new TestTempDir();
        var       fixture       = await Fixture.CreateAsync(root.Root);
        var       round1Waiting = Signal();
        var       releaseRound1 = Signal();
        var       round2Waiting = Signal();
        var       releaseRound2 = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            // Round 1：等待补充 A 落盘并经首次目录确认，放行后安全边界发布 A 的实时历史并进入 Round 2。
            StreamThenWaitThenEnd(round1Waiting, releaseRound1,
                                  new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "round-1 body" }),
            // Round 2：等待第二次淘汰、快照捕获与同正文新补充 B，放行后安全边界发布 B 的实时历史并进入 Round 3。
            StreamThenWaitThenEnd(round2Waiting, releaseRound2,
                                  new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "round-2 body" }),
            // Round 3：最终收尾。
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "round-3 final" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.LegacyFactory, fixture.First);
        page.IsSelected = true;

        // 启动活动 Run 并等待 Round 1 阻塞。
        page.Draft = "首发问题";
        await page.SendAsync();
        await round1Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        var initial = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsUserMessage);
        var runId   = initial.RunId!;

        // 场景 A：提交补充 A（正文 "继续"），正式 history 已落盘，实时发布仍阻塞在安全边界之前。
        page.Draft = "继续";
        await page.SendAsync();
        var pendingA = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsPendingConfirmation);
        Assert.That(pendingA.Content, Is.EqualTo("继续"));

        // 首次缓存淘汰与目录重载：目录先于实时事件完成 A 的原地确认。
        EvictViaRealSessionSwitches(page, manager, fixture);
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        var afterCatalogConfirmA = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(afterCatalogConfirmA, Has.Length.EqualTo(2));
        Assert.That(afterCatalogConfirmA.All(m => !m.IsPendingConfirmation), Is.True, "目录重载必须已原地确认 A。");
        var formalA = afterCatalogConfirmA[1];
        Assert.That(formalA.Content, Is.EqualTo("继续"));

        // 放行 Round 1：A 的正式实时历史到达（相同正式 ID），随后进入 Round 2 并阻塞。
        releaseRound1.TrySetResult();
        await round2Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).Select(m => m.Id),
                    Is.EqualTo(new[] { initial.Id, formalA.Id }), "A 的实时历史到达后不得产生重复。");

        // 场景 B：再次淘汰 A，建立一个包含 A 但尚不包含新输入 B 的真实目录快照。
        EvictTopLevel(page, page.Items.OfType<MessageItemViewModel>().Single(m => m.Id == formalA.Id));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.Id == formalA.Id), Is.False, "A 已被第二次淘汰。");
        var snapshotBeforeB = (await SessionHistoryCatalog.LoadAsync(page.StoreDirectory!, page.Id!, CancellationToken.None))!;
        var windowWithOnlyA = await snapshotBeforeB.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryReader.MaxPageBytes),
            CancellationToken.None);
        Assert.That(windowWithOnlyA.Items.Any(item => item.Id == formalA.Id), Is.True, "快照必须包含已确认的 A。");
        Assert.That(windowWithOnlyA.Items.Count(item => item.Kind == SessionHistoryKind.User && item.Text == "继续"),
                    Is.EqualTo(1), "快照中此时只有 A，尚未包含 B。");

        // 在提交旧目录窗口之前，发送正文完全相同的新补充 B，建立待确认占位 B。
        page.Draft = "继续";
        await page.SendAsync();
        var pendingB = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsPendingConfirmation);
        Assert.That(pendingB.Content, Is.EqualTo("继续"));

        // 提交仅包含 A 的历史读取结果：A 必须正常恢复，绝不得替换或移除 B 的待确认占位。
        for (var index = 0; index < windowWithOnlyA.Items.Count; index++)
            page.ApplyHistory(windowWithOnlyA.Items[index], recordIndex : windowWithOnlyA.RecordIndexes[index]);

        var usersMidRun = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(usersMidRun.Count(m => m.Id == formalA.Id && !m.IsPendingConfirmation), Is.EqualTo(1),
                    "A 必须恢复为正式已确认消息。");
        Assert.That(usersMidRun.Single(m => m.IsPendingConfirmation), Is.SameAs(pendingB),
                    "A 已经完成确认，重新加载 A 绝不得劫持或移除新补充 B 的待确认占位。");
        Assert.That(usersMidRun, Has.Length.EqualTo(3), "时间线应同时存在首发、已恢复的 A 以及待确认的 B。");

        // 放行 Round 2：B 的对应正式实时历史到达并原地确认 B，运行正常完成。
        releaseRound2.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        var finalUsers = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(finalUsers, Has.Length.EqualTo(3));
        Assert.That(finalUsers.Select(m => m.Content), Is.EqualTo(new[] { "首发问题", "继续", "继续" }));
        Assert.That(finalUsers.Select(m => m.Id).Distinct().Count(), Is.EqualTo(3), "首发、A、B 各自拥有独立正式历史 ID。");
        Assert.That(finalUsers[1].Id, Is.EqualTo(formalA.Id));
        Assert.That(finalUsers[2].Id, Is.Not.EqualTo(formalA.Id));
        Assert.That(finalUsers.All(m => !m.IsPendingConfirmation && !m.HasPendingHint), Is.True);
        Assert.That(page.Draft, Is.Empty, "运行结束后不得错误恢复草稿。");
        Assert.That(page.HasPendingDraftRestore, Is.False);
    }

    /// <summary>
    ///     <para>
    ///         Finding 2 场景 C：A、B、C 三条正文相同但身份不同的补充交错到达（A 已实时确认、B 已目录确认但实时事件
    ///         尚未到达、C 仍为待确认占位），期间穿插缓存回收与目录重载，验证每个中间状态与不同到达顺序下的消息数量、
    ///         身份与顺序均保持准确。
    ///     </para>
    ///     <para>
    ///         Finding 2 scenario C: three same-body amendments A, B, and C with distinct identities interleave (A live-
    ///         confirmed, B catalog-confirmed before its live event, C still pending) across cache evictions and reloads,
    ///         verifying every intermediate state and alternate arrival order preserves exact count, identities, and order.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ThreeSameTextAmendmentsInterleaved_LiveCatalogAndPendingStatesStayConsistent()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        const string    runId   = "run-interleave";
        SetRunning(page);
        page.ApplyLiveEvent(new DesktopEvent("state", runId, "运行中"));

        var pendingA = MessageItemViewModel.CreatePendingUser("继续", null, null, _ => { }, "补充已排队，等待生效");
        var pendingB = MessageItemViewModel.CreatePendingUser("继续", null, null, _ => { }, "补充已排队，等待生效");
        var pendingC = MessageItemViewModel.CreatePendingUser("继续", null, null, _ => { }, "补充已排队，等待生效");
        AddPendingUserMessage(page, pendingA);
        AddPendingUserMessage(page, pendingB);
        AddPendingUserMessage(page, pendingC);

        var formalA = History("hist-a", runId, SessionHistoryKind.User, "继续") with { Sequence = 2 };
        var formalB = History("hist-b", runId, SessionHistoryKind.User, "继续") with { Sequence = 3 };
        var formalC = History("hist-c", runId, SessionHistoryKind.User, "继续") with { Sequence = 4 };

        // 1. A 通过实时事件确认；B 通过目录确认（实时事件尚未到达）；C 仍为待确认。
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : formalA));
        page.ApplyHistory(formalB, recordIndex : 1);

        var mid1 = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(mid1, Has.Length.EqualTo(3));
        Assert.That(mid1[0].Id == "hist-a" && !mid1[0].IsPendingConfirmation, Is.True);
        Assert.That(mid1[1].Id == "hist-b" && !mid1[1].IsPendingConfirmation, Is.True);
        Assert.That(ReferenceEquals(mid1[2], pendingC) && mid1[2].IsPendingConfirmation, Is.True);

        // 2. 在 B 的实时事件到达之前就淘汰 A 与 B，再从只含 A、B 的目录快照重载：B 也不得劫持 C！
        EvictTopLevel(page, mid1[0]);
        EvictTopLevel(page, mid1[1]);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single(), Is.SameAs(pendingC));

        page.ApplyHistoryBatch([formalA, formalB]);
        var mid2 = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(mid2, Has.Length.EqualTo(3), "重载 A、B 后必须保留 A、B 与待确认的 C 共三条。");
        Assert.That(mid2[0].Id == "hist-a" && !mid2[0].IsPendingConfirmation, Is.True);
        Assert.That(mid2[1].Id == "hist-b" && !mid2[1].IsPendingConfirmation, Is.True);
        Assert.That(ReferenceEquals(mid2[2], pendingC) && mid2[2].IsPendingConfirmation, Is.True,
                    "即使 B 的实时事件尚未到达，已由目录确认的 B 也不得再次消费 C。");

        // 3. B 的迟到实时事件到达：按稳定 ID 去重，且 C 保持待确认。
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : formalB));
        var mid3 = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(mid3, Has.Length.EqualTo(3));
        Assert.That(ReferenceEquals(mid3[2], pendingC) && mid3[2].IsPendingConfirmation, Is.True);

        // 4. C 的实时历史到达：原地确认 C，最终顺序为 A -> B -> C。
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : formalC));
        var settled = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(settled.Select(m => m.Id), Is.EqualTo(new[] { "hist-a", "hist-b", "hist-c" }));
        Assert.That(settled.All(m => !m.IsPendingConfirmation), Is.True);
    }

    /// <summary>
    ///     <para>
    ///         Finding 2 场景 D：覆盖旧 Run 迟到隔离、历史前插不消费待确认占位、<c>RunStarted</c> 晚于首条实时用户历史、
    ///         Run 结束清理状态，以及单 Run 满容量（1 条首发 + <see cref="SessionRunControl.MaxAcceptedAmendments" /> 条补充 = 257）
    ///         下不丢失首条已确认身份。
    ///     </para>
    ///     <para>
    ///         Finding 2 scenario D: covers stale-run isolation, prepend safety, <c>RunStarted</c> arriving after the
    ///         first live user history, run-end cleanup, and full single-run capacity (1 initial +
    ///         <see cref="SessionRunControl.MaxAcceptedAmendments" /> amendments = 257) without losing the first
    ///         confirmed identity.
    ///     </para>
    /// </summary>
    [Test]
    public async Task OldRunIsolation_PrependSafety_RunStartedAfterFirstUserHistory_AndFullRunCapacity257()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        SetRunning(page);

        // 1. RunStarted 晚于首条正式用户历史到达：首条身份仍须登记并在绑定 RunStarted 后保留。
        var firstPending = MessageItemViewModel.CreatePendingUser("继续", null, null, _ => { }, "正在发送…");
        AddPendingUserMessage(page, firstPending);
        var firstFormal = History("r1-u-0", "run-1", SessionHistoryKind.User, "继续") with { Sequence = 1 };
        page.ApplyLiveEvent(new DesktopEvent("history", "run-1", History : firstFormal));
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single().Id, Is.EqualTo("r1-u-0"));

        // 2. 历史前插（同正文）不得消费当前 Run 的待确认占位。
        var activePending = MessageItemViewModel.CreatePendingUser("继续", null, null, _ => { }, "补充已排队，等待生效");
        AddPendingUserMessage(page, activePending);
        page.ApplyHistory(History("old-prepend", "run-0", SessionHistoryKind.User, "继续") with { Sequence = 0 },
                          isPrepend : true, recordIndex : 1);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single(m => m.IsPendingConfirmation),
                    Is.SameAs(activePending), "历史前插不得消费当前 Run 的待确认输入。");

        // 3. 模拟旧 Run 迟到实时历史：先登记 run-old 已结束，其迟到事件不得污染当前 Run 或消费占位。
        typeof(SessionViewModel).GetMethod("RememberFinishedRun", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, ["run-old"]);
        page.ApplyLiveEvent(new DesktopEvent("history", "run-old",
                                             History : History("old-late", "run-old", SessionHistoryKind.User, "继续") with
                                             {
                                                 Sequence = 0
                                             }));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single(m => m.IsPendingConfirmation),
                    Is.SameAs(activePending), "旧 Run 迟到历史不得消费当前 Run 的待确认输入。");

        // 4. 满容量测试：当前 Run 接收首条 + 全部 256 条合法补充（共 257 条，对应 SessionRunControl 上限），
        //    不得在达到 256 时清空集合导致首条已确认身份丢失。
        var firstAmend = History("r1-u-1", "run-1", SessionHistoryKind.User, "继续") with { Sequence = 2 };
        page.ApplyLiveEvent(new DesktopEvent("history", "run-1", History : firstAmend));
        for (var i = 2; i <= 256; i++)
            page.ApplyLiveEvent(new DesktopEvent("history", "run-1",
                                                 History : History($"r1-u-{i}", "run-1", SessionHistoryKind.User, "继续") with
                                                 {
                                                     Sequence = i + 1
                                                 }));

        // 淘汰首条 r1-u-0，新增待确认占位，再重载 r1-u-0：第 257 条到达后 r1-u-0 仍必须被识别为已确认，不得劫持新占位！
        EvictTopLevel(page, page.Items.OfType<MessageItemViewModel>().Single(m => m.Id == "r1-u-0"));
        var extraPending = MessageItemViewModel.CreatePendingUser("继续", null, null, _ => { }, "补充已排队，等待生效");
        AddPendingUserMessage(page, extraPending);
        page.ApplyHistory(firstFormal, recordIndex : 1);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single(m => m.IsPendingConfirmation),
                    Is.SameAs(extraPending), "单 Run 257 条合法用户输入达到边界时不得丢失首条已确认身份。");

        // 5. Run 结束时清理临时确认状态。
        typeof(SessionViewModel).GetMethod("ClearActiveRunTracking", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, null);
        var reconciledField = typeof(SessionViewModel).GetField("_liveUserHistoryIds", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                           ?? typeof(SessionViewModel).GetField("_reconciledUserHistoryIds", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.That(reconciledField, Is.Not.Null);
        var reconciledSet = (HashSet<string>)reconciledField!.GetValue(page)!;
        Assert.That(reconciledSet, Is.Empty, "Run 结束后必须清空当前 Run 的临时确认身份集合。");
    }

    private static SessionLogRecord UserHistoryLogRecord(
        string sessionId, string turnId, string runId, string text,
        string kind = SessionHistoryKind.User, UserImageInput? imageInput = null) =>
        new(string.Empty, "history", JsonSerializer.SerializeToElement(new SessionHistoryItem
        {
            Id         = string.Empty,
            SessionId  = sessionId,
            TurnId     = turnId,
            RunId      = runId,
            Kind       = kind,
            Text       = text,
            ImageInput = imageInput
        }, SessionHistoryJsonContext.Default.SessionHistoryItem));

    private static SessionLogRecord AmendmentLogRecord(
        string turnId, string runId, string text, string? id = null, Guid? imageInputId = null) =>
        new(string.Empty, "run-amendment", JsonSerializer.SerializeToElement(new RunAmendment
        {
            Id           = id ?? Guid.NewGuid().ToString("N"),
            TurnId       = turnId,
            RunId        = runId,
            Text         = text,
            DisplayText  = text,
            ImageInputId = imageInputId
        }, SessionLogJsonContext.Default.RunAmendment));

    private static SessionHistoryItem DeserializeHistory(SessionLogRecord record) =>
        record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)!;

    private static PreparedUserImageInput SinglePreparedImageInput()
    {
        const string pngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC";
        var          bytes     = Convert.FromBase64String(pngBase64);
        var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", bytes.Length,
                                            Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, 1);
        return new PreparedUserImageInput(new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(image.Id)], [image]),
                                          ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty.Add(
                                              image.Id, ImmutableArray.CreateRange(bytes)));
    }
}
