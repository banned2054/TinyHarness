using Avalonia.Controls;
using NUnit.Framework;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

public sealed partial class DesktopLiveFeedbackTests
{
    // ---------- 问题一：中断后的回复稳定保留在所属轮次的原始位置，不被后续轮次插到前面 ----------

    [Test]
    public async Task InterruptedStreamedTextStaysBeforeNextTurnInLiveRun()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               turn1Streamed = Signal();
        var               turn1Release  = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamThenWait(turn1Streamed, turn1Release,
                           new ChatStreamEvent
                           {
                               Kind           = ChatStreamEventKind.ReasoningDelta,
                               ReasoningDelta = "first turn thought"
                           },
                           new ChatStreamEvent
                           {
                               Kind         = ChatStreamEventKind.ContentDelta,
                               ContentDelta = "partial first reply"
                           }),
            StreamEvents(new ChatStreamEvent
                         {
                             Kind         = ChatStreamEventKind.ContentDelta,
                             ContentDelta = "second turn answer"
                         },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.IsSelected = true;

        page.Draft = "turn 1 prompt";
        await page.SendAsync();
        await turn1Streamed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();

        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(page.Status, Is.EqualTo("Cancelled"));
        Assert.That(page.Items, Has.Count.EqualTo(2));
        var turn1User  = (MessageItemViewModel)page.Items[0];
        var turn1Group = (ProcessGroupItemViewModel)page.Items[1];
        Assert.That(turn1User.IsUserMessage && turn1User.Content == "turn 1 prompt", Is.True);
        Assert.That(turn1Group.Seq, Is.EqualTo(-1), "中断回复不得伪造持久化历史序号。");
        var interrupted = turn1Group.Items.OfType<MessageItemViewModel>().Single();
        Assert.That(interrupted.IsInterrupted, Is.True);
        Assert.That(interrupted.IsStreaming, Is.False);
        Assert.That(interrupted.Content, Is.EqualTo("partial first reply"));
        Assert.That(interrupted.Reasoning, Is.EqualTo("first turn thought"));

        // 紧接着发送第二轮：时间线必须保持 Turn 1 用户 -> Turn 1 中断回复 -> Turn 2 用户 -> Turn 2 过程组 -> Turn 2 回复。
        page.Draft = "你写进去了吗？";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        AssertTimelineOrder(page, [
            "user:turn 1 prompt",
            "group:interrupted:partial first reply",
            "user:你写进去了吗？",
            "group:completed",
            "assistant:second turn answer"
        ]);

        // 显式重排及切换会话重新加载历史后均保持顺序且不重复。
        page.SortTimeline();
        AssertTimelineOrder(page, [
            "user:turn 1 prompt",
            "group:interrupted:partial first reply",
            "user:你写进去了吗？",
            "group:completed",
            "assistant:second turn answer"
        ]);

        page.IsSelected = false;
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        AssertTimelineOrder(page, [
            "user:turn 1 prompt",
            "group:interrupted:partial first reply",
            "user:你写进去了吗？",
            "group:completed",
            "assistant:second turn answer"
        ]);
    }

    [Test]
    public async Task InterruptedReasoningOnlyReplyStaysBeforeNextTurn()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               entered = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamThenWait(entered, release,
                           new ChatStreamEvent
                           {
                               Kind           = ChatStreamEventKind.ReasoningDelta,
                               ReasoningDelta = "thinking only before cancel"
                           }),
            StreamEvents(new ChatStreamEvent
                         {
                             Kind         = ChatStreamEventKind.ContentDelta,
                             ContentDelta = "turn 2 final"
                         },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.IsSelected = true;

        page.Draft = "first reasoning turn";
        await page.SendAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();

        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        page.Draft = "second turn";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(page.Items, Has.Count.EqualTo(5));
        Assert.That(((MessageItemViewModel)page.Items[0]).Content, Is.EqualTo("first reasoning turn"));
        var group1 = (ProcessGroupItemViewModel)page.Items[1];
        Assert.That(group1.Seq, Is.EqualTo(-1));
        var msg1 = group1.Items.OfType<MessageItemViewModel>().Single();
        Assert.That(msg1.IsInterrupted, Is.True);
        Assert.That(msg1.HasReasoning, Is.True);
        Assert.That(msg1.HasContent, Is.False);
        Assert.That(((MessageItemViewModel)page.Items[2]).Content, Is.EqualTo("second turn"));
        Assert.That(page.Items[3], Is.InstanceOf<ProcessGroupItemViewModel>());
        Assert.That(((MessageItemViewModel)page.Items[4]).Content, Is.EqualTo("turn 2 final"));
    }

    [Test]
    public async Task FailedMidStreamReplyStaysBeforeNextTurn()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamThenThrow(new IOException("simulated mid-stream disconnect"),
                            new ChatStreamEvent
                            {
                                Kind         = ChatStreamEventKind.ContentDelta,
                                ContentDelta = "partial before failure"
                            }),
            StreamEvents(new ChatStreamEvent
                         {
                             Kind         = ChatStreamEventKind.ContentDelta,
                             ContentDelta = "recovered answer"
                         },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.IsSelected = true;

        page.Draft = "turn 1 fail";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Status, Is.EqualTo("Failed"));

        page.Draft = "turn 2 recover";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        AssertTimelineOrder(page, [
            "user:turn 1 fail",
            "group:interrupted:partial before failure",
            "user:turn 2 recover",
            "group:completed",
            "assistant:recovered answer"
        ]);
    }

    [Test]
    public async Task InterruptedAfterToolRecordsKeepsToolAndInterruptedReplyInTurnOneBeforeTurnTwo()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());

        // Turn 1：用户消息 -> 已落盘工具调用 -> 再次流式输出后中断。
        page.ApplyLiveEvent(new DesktopEvent("history", "run-1",
                                             History : History("user-1", "run-1", SessionHistoryKind.User, "turn 1") with
                                             {
                                                 Sequence = 1
                                             }));
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        page.ApplyLiveEvent(ToolStarted("run-1", "call-1", "read_file", """{"path":"a.txt"}"""));
        page.ApplyLiveEvent(new DesktopEvent("history", "run-1",
                                             History : ToolFact("tool-1", 2, "run-1", "inv-1", "call-1", "read_file",
                                                                "file data")));
        page.ApplyLiveEvent(new DesktopEvent("text", "run-1", "analyzing file..."));

        // 模拟运行取消收尾。
        typeof(SessionViewModel).GetMethod("StopStream", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, null);
        var group1 = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        group1.Complete();
        typeof(SessionViewModel).GetField("_activeRunId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .SetValue(page, null);

        // Turn 2：正式用户历史与回复落盘。
        page.ApplyLiveEvent(new DesktopEvent("history", "run-2",
                                             History : History("user-2", "run-2", SessionHistoryKind.User, "turn 2") with
                                             {
                                                 Sequence = 3
                                             }));
        page.ApplyLiveEvent(new DesktopEvent("state", "run-2", "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("history", "run-2",
                                             History : History("final-2", "run-2", SessionHistoryKind.Final, "turn 2 ok") with
                                             {
                                                 Sequence = 4
                                             }));

        page.SortTimeline();
        Assert.That(page.Items, Has.Count.EqualTo(5));
        Assert.That(((MessageItemViewModel)page.Items[0]).Content, Is.EqualTo("turn 1"));
        Assert.That(page.Items[1], Is.SameAs(group1));
        Assert.That(group1.Seq, Is.EqualTo(2), "已有工具记录的过程组保持其首个真实日志序号。");
        Assert.That(group1.Items, Has.Count.EqualTo(2));
        Assert.That(group1.Items[0], Is.InstanceOf<ToolActivityItemViewModel>());
        var interrupted = (MessageItemViewModel)group1.Items[1];
        Assert.That(interrupted.IsInterrupted && interrupted.Content == "analyzing file...", Is.True);
        Assert.That(((MessageItemViewModel)page.Items[2]).Content, Is.EqualTo("turn 2"));
        Assert.That(page.Items[3], Is.InstanceOf<ProcessGroupItemViewModel>());
        Assert.That(((MessageItemViewModel)page.Items[4]).Content, Is.EqualTo("turn 2 ok"));
    }

    [Test]
    public async Task ConsecutiveInterruptedTurnsPreserveExactChronologicalOrderAndPrependSafety()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               t1Ready = Signal();
        var               t2Ready = Signal();
        var               never   = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamThenWait(t1Ready, never,
                           new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "cut 1" }),
            StreamThenWait(t2Ready, never,
                           new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "cut 2" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "final 3" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.IsSelected = true;

        page.Draft = "prompt 1";
        await page.SendAsync();
        await t1Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        page.Draft = "prompt 2";
        await page.SendAsync();
        await t2Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        page.Draft = "prompt 3";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        AssertTimelineOrder(page, [
            "user:prompt 1",
            "group:interrupted:cut 1",
            "user:prompt 2",
            "group:interrupted:cut 2",
            "user:prompt 3",
            "group:completed",
            "assistant:final 3"
        ]);

        // 前插更早历史后，原有中断回复与后续轮次不重复、不错位。
        page.ApplyHistoryBatch([
            History("older-user", "run-0", SessionHistoryKind.User, "older 0") with { Sequence = 0 },
            History("older-final", "run-0", SessionHistoryKind.Final, "older reply") with { Sequence = 0 }
        ], isPrepend : true);

        AssertTimelineOrder(page, [
            "user:older 0",
            "group:completed",
            "assistant:older reply",
            "user:prompt 1",
            "group:interrupted:cut 1",
            "user:prompt 2",
            "group:interrupted:cut 2",
            "user:prompt 3",
            "group:completed",
            "assistant:final 3"
        ]);
    }

    [Test]
    public async Task CompletedStreamingReplyStillSettlesInPlaceWithoutDuplicates()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());

        page.ApplyLiveEvent(new DesktopEvent("history", "run-1",
                                             History : History("user-1", "run-1", SessionHistoryKind.User, "hello") with
                                             {
                                                 Sequence = 1
                                             }));
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("reasoning", "run-1", "thinking"));
        page.ApplyLiveEvent(new DesktopEvent("text", "run-1", "working step"));
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(group.Seq, Is.EqualTo(-1));

        page.ApplyLiveEvent(new DesktopEvent("history", "run-1",
                                             History : History("proc-1", "run-1", SessionHistoryKind.Process, "working step") with
                                             {
                                                 Sequence  = 2,
                                                 Reasoning = "thinking"
                                             }));
        page.ApplyLiveEvent(new DesktopEvent("history", "run-1",
                                             History : History("final-1", "run-1", SessionHistoryKind.Final, "all done") with
                                             {
                                                 Sequence = 3
                                             }));

        Assert.That(group.Seq, Is.EqualTo(2), "正式记录到达后过程组绑定真实日志序号。");
        Assert.That(group.Items, Has.Count.EqualTo(1), "临时流被正式历史原地替换，不产生重复条目。");
        Assert.That(((MessageItemViewModel)group.Items[0]).IsInterrupted, Is.False);
        AssertTimelineOrder(page, [
            "user:hello",
            "group:completed",
            "assistant:all done"
        ]);
    }

    [Test]
    public async Task CacheReleaseAndHistoryReloadLeavesNoStaleInterruptedDuplicates()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               t1Ready = Signal();
        var               never   = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamThenWait(t1Ready, never,
                           new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "cut" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.IsSelected = true;

        page.Draft = "first";
        await page.SendAsync();
        await t1Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        page.Draft = "second";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        // 模拟跨会话缓存释放后重新加载：仅从持久化历史重建，不遗留旧占位或重复条目。
        page.IsSelected = false;
        typeof(SessionViewModel).GetMethod("ReleaseHistoryCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, null);
        Assert.That(page.Items, Is.Empty);

        page.IsSelected = true;
        await page.LoadHistoryAsync();
        AssertTimelineOrder(page, [
            "user:first",
            "user:second",
            "group:completed",
            "assistant:done"
        ]);
    }

    [Test]
    public async Task BackgroundRunningSessionEvictedFromCacheBeforeGroupCreationStillOrdersInterruptedReplyCorrectly()
    {
        using var         root         = new TestTempDir();
        var               fixture      = await Fixture.CreateAsync(root.Root);
        var               modelEntered = Signal();
        var               allowStream  = Signal();
        var               streamed     = Signal();
        var               never        = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            WaitThenStreamThenWait(modelEntered, allowStream, streamed, never,
                                   new ChatStreamEvent
                                   {
                                       Kind         = ChatStreamEventKind.ContentDelta,
                                       ContentDelta = "background partial reply"
                                   }),
            StreamEvents(new ChatStreamEvent
                         {
                             Kind         = ChatStreamEventKind.ContentDelta,
                             ContentDelta = "turn 2 answer"
                         },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.LegacyFactory, fixture.First);
        page.IsSelected = true;

        page.Draft = "turn 1 prompt";
        await page.SendAsync();
        await modelEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();

        // 切到后台并在过程组尚未创建前触发跨会话缓存回收：用户消息被逐出时间线，但活动 Run 的锚点必须保留。
        page.IsSelected = false;
        typeof(SessionViewModel).GetMethod("ReleaseHistoryCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, null);
        Assert.That(page.Items, Is.Empty);

        // 后台开始流出正文并取消。
        allowStream.TrySetResult();
        await streamed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        // 切回会话重新加载历史并继续第二轮：顺序必须严格为 U1 -> Group1(interrupted) -> U2 -> Group2 -> A2。
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        page.Draft = "turn 2 prompt";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        AssertTimelineOrder(page, [
            "user:turn 1 prompt",
            "group:interrupted:background partial reply",
            "user:turn 2 prompt",
            "group:completed",
            "assistant:turn 2 answer"
        ]);
        Assert.That(page.TrackedRunAnchorCount, Is.Zero, "运行结束后不应残留活跃 Run 锚点映射。");
    }

    /// <summary>
    ///     <para>
    ///         真实宿主生命周期回归（与上一测试相反的顺序）：正式用户历史已实时确认、模型请求阻塞在首个增量之前且
    ///         过程组尚未创建时，经真实多会话切换逐出时间线并在阻塞期间切回重载历史；目录给出的真实批内位置
    ///         （<c>run.started</c> audit 之后的 1 号位）必须校正当前活动 Run 的用户消息锚点，随后流式正文创建的
    ///         未落盘过程组仍排在所属用户消息之后，中断后下一轮的自动排序与显式排序都不得颠倒。
    ///     </para>
    ///     <para>
    ///         Real host-lifecycle regression in the opposite order: once the formal user history is live-confirmed and
    ///         the model request still blocks before its first delta with no process group, real session switches evict
    ///         the timeline and switching back reloads history while still blocked; the catalog's true in-batch position
    ///         (index 1 after the <c>run.started</c> audit) must correct the active run's user anchor so the unpersisted
    ///         group created by the later stream still sorts after its user message, and neither the automatic nor the
    ///         explicit sort may invert the order after interruption and the next turn.
    ///     </para>
    /// </summary>
    [Test]
    public async Task HistoryReloadBeforeGroupCreationCorrectsActiveRunAnchorRecordIndexSoInterruptedReplyStaysAfterItsUserMessage()
    {
        using var         root         = new TestTempDir();
        var               fixture      = await Fixture.CreateAsync(root.Root);
        var               modelEntered = Signal();
        var               allowStream  = Signal();
        var               streamed     = Signal();
        var               never        = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            WaitThenStreamThenWait(modelEntered, allowStream, streamed, never,
                                   new ChatStreamEvent
                                   {
                                       Kind         = ChatStreamEventKind.ContentDelta,
                                       ContentDelta = "interrupted after reload"
                                   }),
            StreamEvents(new ChatStreamEvent
                         {
                             Kind         = ChatStreamEventKind.ContentDelta,
                             ContentDelta = "turn 2 answer"
                         },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.LegacyFactory, fixture.First);
        page.IsSelected = true;

        // 1-3. 首轮发送，等待正式用户历史实时确认并进入时间线。
        page.Draft = "turn 1 prompt";
        await page.SendAsync();
        await modelEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();

        var confirmed = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsUserMessage);
        Assert.That(confirmed.IsPendingConfirmation, Is.False, "正式用户历史必须已原地替换占位。");
        Assert.That(confirmed.Content, Is.EqualTo("turn 1 prompt"));
        // 实时路径只发布 history 记录：同批 audit 不参与计数，推导出的批内位置为 0。
        Assert.That(confirmed.RecordIndex, Is.Zero, "实时推导的批内位置应为 0。");
        var runId = confirmed.RunId!;
        Assert.That(page.IsRunning, Is.True);

        // 4-5. 模型请求已开始但阻塞在首个正文／思考增量之前：尚无过程组。
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>(), Is.Empty, "首个增量之前不得创建过程组。");
        AssertAnchor(page, runId, confirmed.Seq, 0, "实时用户历史登记的锚点使用推导位置。");

        // 6-7. 切换多个会话触发真实历史缓存淘汰，原用户消息被逐出时间线。
        page.IsSelected = false;
        for (var index = 0; index < 4; index++)
        {
            var decoy = Page(manager, fixture.LegacyFactory, fixture.First);
            decoy.IsSelected = true;
            decoy.IsSelected = false;
        }

        Assert.That(page.HasHistoryCatalog, Is.False, "真实会话切换应已淘汰后台运行会话的历史缓存。");
        Assert.That(page.Items, Is.Empty, "原用户消息应已被逐出时间线。");
        AssertAnchor(page, runId, confirmed.Seq, 0, "运行中的缓存回收不得清除活动 Run 锚点。");

        // 8-9. 模型仍阻塞、过程组仍未创建时切回原会话并完成历史重载。
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        Assert.That(page.IsRunning, Is.True);
        Assert.That(page.HasHistoryCatalog, Is.True);
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>(), Is.Empty, "重载期间模型仍阻塞，不得创建过程组。");

        // 10. 目录恢复后的真实 RecordIndex 与当前显示位置。
        var entry = page.CatalogForTests!.SnapshotEntries().Entries
                           .Single(e => e.Kind == SessionHistoryKind.User && e.RunId == runId);
        Assert.That(entry.RecordIndex, Is.EqualTo(1), "run.started audit 占 0 号位，正式用户历史在批内位于 1。");
        var reloaded = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsUserMessage);
        Assert.That(reloaded.Id, Is.EqualTo(confirmed.Id), "重载挂载的是同一条正式用户历史。");
        Assert.That((reloaded.Seq, reloaded.RecordIndex), Is.EqualTo((entry.Sequence, 1)), "显示位置应使用目录真实批内位置。");
        AssertAnchor(page, runId, entry.Sequence, 1, "历史重载必须用目录真实批内位置校正活动 Run 的用户消息锚点。");


        // 11-12. 解除模型阻塞开始返回流式正文，在尚未落盘 Process／Tool／Final 之前取消。
        allowStream.TrySetResult();
        await streamed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        var interruptedGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(interruptedGroup.RunId, Is.EqualTo(runId));
        Assert.That(interruptedGroup.Seq, Is.EqualTo(-1), "未落盘过程组不得伪造持久化序号。");
        Assert.That(interruptedGroup.DisplayAnchor, Is.EqualTo(((long Sequence, int RecordIndex, int SubOrder)?)(entry.Sequence, 1, 1)),
                    "未落盘过程组应锚定在校正后的用户消息位置之后。");

        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Status, Is.EqualTo("Cancelled"));

        // 13. 发送下一轮消息并正常完成。
        page.Draft = "turn 2 prompt";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        // 14. 自动排序及显式 SortTimeline() 后的最终顺序。
        AssertTimelineOrder(page, [
            "user:turn 1 prompt",
            "group:interrupted:interrupted after reload",
            "user:turn 2 prompt",
            "group:completed",
            "assistant:turn 2 answer"
        ]);
        page.SortTimeline();
        AssertTimelineOrder(page, [
            "user:turn 1 prompt",
            "group:interrupted:interrupted after reload",
            "user:turn 2 prompt",
            "group:completed",
            "assistant:turn 2 answer"
        ]);
        Assert.That(page.TrackedRunAnchorCount, Is.Zero, "运行结束后不应残留活跃 Run 锚点。");
    }

    /// <summary>
    ///     <para>
    ///         精简确定性回归：历史路径对活动 Run 用户消息锚点的 RecordIndex 校正只作用于同一 Run 的已有锚点，
    ///         只接受更晚的有效位置，不为已完成轮次新建锚点，也不被其他 Run 的历史前插污染；校正后创建的未落盘
    ///         过程组排在用户消息之后。过程组已存在时的校正保持不变。
    ///     </para>
    ///     <para>
    ///         Compact deterministic regression: the history path corrects the active run's user-anchor record index only
    ///         for an existing anchor of the same run, only to a later valid position, never creates one for finished
    ///         turns and never lets another run's prepend pollute it; the unpersisted group created afterwards sorts
    ///         after the user message. The correction with an existing group stays unchanged.
    ///     </para>
    /// </summary>
    [Test]
    public async Task HistoryReloadCorrectsOnlyTheSameActiveRunAnchorToItsCatalogRecordIndex()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        SetRunning(page);

        // 实时：批次 7 只发布 history 记录，推导批内位置 0；随后模拟运行中的缓存回收逐出该用户消息。
        page.ApplyLiveEvent(new DesktopEvent("history", "run-1",
                                             History : History("user-1", "run-1", SessionHistoryKind.User, "hello") with
                                             {
                                                 Sequence = 7
                                             }));
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        AssertAnchor(page, "run-1", 7, 0, "实时用户历史以推导位置登记锚点。");
        EvictTopLevel(page, page.Items.OfType<MessageItemViewModel>().Single());
        AssertAnchor(page, "run-1", 7, 0, "运行中淘汰不得清除活动锚点。");

        // 其他 Run 的历史前插不得污染当前活动锚点。
        page.ApplyHistory(History("older-user", "run-0", SessionHistoryKind.User, "older") with { Sequence = 2 },
                          isPrepend : true, recordIndex : 1);
        AssertAnchor(page, "run-1", 7, 0, "其他 Run 的历史前插不得改写活动锚点。");

        // 目录重载以真实批内位置 1 挂载同一条用户历史：锚点必须同步校正。
        page.ApplyHistory(History("user-1", "run-1", SessionHistoryKind.User, "hello") with { Sequence = 7 }, recordIndex : 1);
        AssertAnchor(page, "run-1", 7, 1, "历史重载应用目录真实位置校正同一 Run 的锚点。");

        // 较早的历史记录不得覆盖较晚的有效锚点：同 Run 后续补充已在批次 9，重载较早的批次 7 记录不回退。
        page.ApplyLiveEvent(new DesktopEvent("history", "run-1",
                                             History : History("user-1b", "run-1", SessionHistoryKind.User, "more") with
                                             {
                                                 Sequence = 9
                                             }));
        AssertAnchor(page, "run-1", 9, 0, "同 Run 后续补充以推导位置推进锚点。");
        EvictTopLevel(page, page.Items.OfType<MessageItemViewModel>().Single(m => m.Id == "user-1b"));
        EvictTopLevel(page, page.Items.OfType<MessageItemViewModel>().Single(m => m.Id == "user-1"));
        page.ApplyHistory(History("user-1", "run-1", SessionHistoryKind.User, "hello") with { Sequence = 7 }, recordIndex : 1);
        AssertAnchor(page, "run-1", 9, 0, "较早记录不得覆盖较晚的有效锚点。");
        page.ApplyHistory(History("user-1b", "run-1", SessionHistoryKind.User, "more") with { Sequence = 9 }, recordIndex : 1);
        AssertAnchor(page, "run-1", 9, 1, "较晚记录按真实位置更新锚点。");

        // 流式正文创建的未落盘过程组锚定在校正后的最后一条用户消息之后。
        page.ApplyLiveEvent(new DesktopEvent("text", "run-1", "partial body"));
        StopStream(page);
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        group.Complete();
        Assert.That(group.Seq, Is.EqualTo(-1));
        page.SortTimeline();
        AssertTimelineOrder(page, [
            "user:older",
            "user:hello",
            "user:more",
            "group:interrupted:partial body"
        ]);

        // 过程组已存在时，重载同样按目录真实位置校正组锚点，并保持在用户消息之后。
        EvictTopLevel(page, page.Items.OfType<MessageItemViewModel>().Single(m => m.Id == "user-1b"));
        page.ApplyHistory(History("user-1b", "run-1", SessionHistoryKind.User, "more") with { Sequence = 9 }, recordIndex : 3);
        Assert.That(group.DisplayAnchor, Is.EqualTo(((long Sequence, int RecordIndex, int SubOrder)?)(9L, 3, 1)),
                    "过程组已存在时仍须按目录真实位置校正组锚点。");
        page.SortTimeline();
        AssertTimelineOrder(page, [
            "user:older",
            "user:hello",
            "user:more",
            "group:interrupted:partial body"
        ]);

        // 已完成轮次的历史用户消息不新建锚点。
        var finished = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        finished.ApplyHistory(History("finished-user", "run-9", SessionHistoryKind.User, "done") with { Sequence = 1 },
                              recordIndex : 1);
        Assert.That(finished.TrackedRunAnchorCount, Is.Zero, "已完成轮次不得新建活动锚点。");
    }

    private static void AssertAnchor(SessionViewModel page, string runId, long sequence, int recordIndex, string message)
    {
        Assert.That(page.ActiveRunAnchorForTests, Is.Not.Null, message);
        Assert.That(page.ActiveRunAnchorForTests!.Value, Is.EqualTo((runId, sequence, recordIndex)), message);
    }

    // ---------- 问题二：同一 Run 内内容相同的合法用户补充不得被去重误删 ----------

    /// <summary>
    ///     <para>
    ///         真实宿主回归（场景 A）：运行中连续提交两条与首条消息正文完全相同的补充，每条都独立持久化为正式用户
    ///         历史；经真实会话切换淘汰缓存并重载后，三条正式消息按目录身份各出现一次且顺序与历史一致，待确认
    ///         占位被正式历史原地替换；随后实时发布的补充历史不产生重复气泡，也不误恢复草稿。
    ///     </para>
    ///     <para>
    ///         Real host regression (scenario A): two amendments with exactly the first message's body are queued in one
    ///         run, each persisting as its own formal user history; after real session switches evict the cache and the
    ///         history reloads, all three formal messages appear exactly once in catalog order and the pending placeholders
    ///         are replaced in place; the later live amendment history neither duplicates bubbles nor restores drafts.
    ///     </para>
    /// </summary>
    [Test]
    public async Task SameTextAmendmentsInOneRunSurviveCacheEvictionAndReloadAsDistinctFormalUserMessages()
    {
        using var         root     = new TestTempDir();
        var               fixture  = await Fixture.CreateAsync(root.Root);
        var               streamed = Signal();
        var               release  = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamThenWaitThenEnd(streamed, release,
                           new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "working on it" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "final after amendments" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.LegacyFactory, fixture.First);
        page.IsSelected = true;

        page.Draft = "继续";
        await page.SendAsync();
        await streamed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        var first = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsUserMessage);
        Assert.That(first.IsPendingConfirmation, Is.False, "首条消息必须已被实时正式历史确认。");
        var runId = first.RunId!;

        // 运行中连续提交两条与首条正文完全相同的合法补充：各自独立持久化并保持待确认占位。
        page.Draft = "继续";
        await page.SendAsync();
        page.Draft = "继续";
        await page.SendAsync();
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.IsUserMessage), Is.EqualTo(3));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.IsPendingConfirmation), Is.EqualTo(2));
        Assert.That(page.Status, Is.EqualTo("补充已保存，等待安全边界生效"));

        // 真实会话切换淘汰缓存：已确认的首条消息被逐出，待确认占位保留。
        EvictViaRealSessionSwitches(page, manager, fixture);
        Assert.That(page.HasHistoryCatalog, Is.False);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.IsUserMessage && !m.IsPendingConfirmation), Is.False,
                    "已确认的首条消息应已被逐出时间线。");

        // 仍在运行中切回并重载：三条正式消息按目录身份各出现一次。
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        var catalogIds = page.CatalogForTests!.SnapshotEntries().Entries
                               .Where(e => e.Kind == SessionHistoryKind.User && e.RunId == runId)
                               .Select(e => e.Id)
                               .ToArray();
        Assert.That(catalogIds, Has.Length.EqualTo(3), "磁盘历史必须完整保留三条独立用户消息。");
        Assert.That(catalogIds.Distinct().Count(), Is.EqualTo(3), "每条正式消息拥有独立的历史身份。");
        var reloaded = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(reloaded.Select(m => m.Id), Is.EqualTo(catalogIds), "重载后每条正式消息只出现一次且身份与历史一致。");
        Assert.That(reloaded.Select(m => m.Content), Is.All.EqualTo("继续"));
        Assert.That(reloaded.All(m => !m.IsPendingConfirmation && !m.HasPendingHint), Is.True, "待确认占位应已被正式历史原地替换。");

        // 解除模型阻塞：补充在安全边界生效，补充历史随后实时发布，不得产生重复气泡或误恢复草稿。
        release.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        var settled = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(settled.Select(m => m.Id), Is.EqualTo(catalogIds), "实时发布的补充历史不得复制出重复用户消息。");
        Assert.That(page.Draft, Is.Empty, "成功发送的补充绝不得错误恢复草稿。");
        Assert.That(page.HasPendingDraftRestore, Is.False);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.IsPendingConfirmation), Is.False);
        // 首个请求的完整答复与补充生效后的第二次答复都落盘为正式回复，顺序与日志一致。
        // The first request's complete answer and the second answer after the amendments apply are both recorded
        // replies, in log order.
        AssertTimelineOrder(page, [
            "user:继续",
            "user:继续",
            "user:继续",
            "group:completed",
            "assistant:working on it",
            "assistant:final after amendments"
        ]);
    }

    /// <summary>
    ///     <para>真实宿主回归（场景 B）：首条消息与运行中补充正文完全相同时，缓存淘汰并重载后仍保留两条独立正式消息。</para>
    ///     <para>Real host regression (scenario B): when the first message and a queued amendment share the same body, cache eviction and reload still keep two distinct formal messages.</para>
    /// </summary>
    [Test]
    public async Task FirstMessageAndSameTextAmendmentBothSurviveCacheEvictionAndReload()
    {
        using var         root     = new TestTempDir();
        var               fixture  = await Fixture.CreateAsync(root.Root);
        var               streamed = Signal();
        var               release  = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamThenWaitThenEnd(streamed, release,
                           new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "thinking" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.LegacyFactory, fixture.First);
        page.IsSelected = true;

        page.Draft = "继续";
        await page.SendAsync();
        await streamed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        var first = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsUserMessage);
        var runId = first.RunId!;

        page.Draft = "继续";
        await page.SendAsync();
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.IsUserMessage), Is.EqualTo(2));

        EvictViaRealSessionSwitches(page, manager, fixture);
        page.IsSelected = true;
        await page.LoadHistoryAsync();

        var catalogIds = page.CatalogForTests!.SnapshotEntries().Entries
                               .Where(e => e.Kind == SessionHistoryKind.User && e.RunId == runId)
                               .Select(e => e.Id)
                               .ToArray();
        Assert.That(catalogIds, Has.Length.EqualTo(2), "磁盘上应有首条消息与补充两条独立正式记录。");
        Assert.That(catalogIds[0], Is.EqualTo(first.Id));
        var reloaded = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(reloaded.Select(m => m.Id), Is.EqualTo(catalogIds), "首条消息与同正文补充必须都保留且各出现一次。");
        Assert.That(reloaded.All(m => !m.IsPendingConfirmation), Is.True);

        release.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).Select(m => m.Id), Is.EqualTo(catalogIds));
        Assert.That(page.Draft, Is.Empty);
        Assert.That(page.HasPendingDraftRestore, Is.False);
        AssertTimelineOrder(page, [
            "user:继续",
            "user:继续",
            "group:completed",
            "assistant:thinking",
            "assistant:done"
        ]);
    }

    /// <summary>
    ///     <para>
    ///         真实宿主回归（场景 C）：新的待确认补充与已有正式历史正文相同时，历史路径重投的已有正式消息不得被过滤；
    ///         待确认占位在收到对应正式实时历史后仍正常原地确认，不重复，也不误恢复草稿。
    ///     </para>
    ///     <para>
    ///         Real host regression (scenario C): when a new pending amendment shares its body with existing formal
    ///         history, the formal message re-delivered on the history path is not filtered; the placeholder is still
    ///         confirmed in place by its formal live history without duplicates or erroneous draft restoration.
    ///     </para>
    /// </summary>
    [Test]
    public async Task PendingSameTextAmendmentDoesNotFilterRedeliveredFormalHistoryAndStillConfirmsInPlace()
    {
        using var         root     = new TestTempDir();
        var               fixture  = await Fixture.CreateAsync(root.Root);
        var               streamed = Signal();
        var               release  = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamThenWaitThenEnd(streamed, release,
                           new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "thinking" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.LegacyFactory, fixture.First);
        page.IsSelected = true;

        page.Draft = "继续";
        await page.SendAsync();
        await streamed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();
        var first = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsUserMessage);
        var runId = first.RunId!;

        // 新的待确认补充与已有正式消息正文相同；补充历史已独立落盘，但尚未实时发布。
        page.Draft = "继续";
        await page.SendAsync();
        var pending = page.Items.OfType<MessageItemViewModel>().Single(m => m.IsPendingConfirmation);
        Assert.That(pending.Content, Is.EqualTo("继续"));
        // 直接从会话日志建目录读取真实正式记录，等价于窗口读取送给时间线的条目。
        // Read the real formal records from a catalog built on the session log, equivalent to what a window read delivers.
        var catalog = (await SessionHistoryCatalog.LoadAsync(page.StoreDirectory!, page.Id!, CancellationToken.None))!;
        var (version, entries) = catalog.SnapshotEntries();
        var firstEntry     = entries.Single(e => e.Kind == SessionHistoryKind.User && e.RunId == runId && e.Id == first.Id);
        var amendmentEntry = entries.Single(e => e.Kind == SessionHistoryKind.User && e.RunId == runId && e.Id != first.Id);
        var firstItem = (await catalog.ReadEntryItemAsync(firstEntry, version, CancellationToken.None))!;
        var amendmentItem = (await catalog.ReadEntryItemAsync(amendmentEntry, version, CancellationToken.None))!;
        Assert.That(amendmentItem.IsProjectedInput, Is.False, "纯文本会话的正式补充历史不是目录输入投影。");

        // 已有正式消息被逐出后由历史路径重新挂载：不得因待确认占位正文相同而被过滤，也不得占用该占位。
        EvictTopLevel(page, first);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.Id == first.Id), Is.False);
        page.ApplyHistory(firstItem, recordIndex : firstEntry.DisplayRecordIndex);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.Id == first.Id && !m.IsPendingConfirmation), Is.EqualTo(1),
                    "已有正式消息不得因新的待确认补充正文相同而被过滤或重复。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Single(m => m.IsPendingConfirmation), Is.SameAs(pending),
                    "已实时确认过的正式记录不得占用新的待确认占位。");

        // 待确认占位收到对应正式实时历史后原地确认：不重复，不误恢复草稿。
        page.ApplyLiveEvent(new DesktopEvent("history", runId, History : amendmentItem));
        var users = page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).ToArray();
        Assert.That(users.Select(m => m.Id), Is.EqualTo(new[] { first.Id, amendmentItem.Id }), "占位应被正式历史原地替换且不重复。");
        Assert.That(users.All(m => !m.IsPendingConfirmation && !m.HasPendingHint), Is.True);
        Assert.That(page.Draft, Is.Empty);
        Assert.That(page.HasPendingDraftRestore, Is.False, "正式确认后不得误恢复已发送草稿。");

        // 运行结束时宿主再发布同一条补充历史：按稳定历史 ID 去重。
        release.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Where(m => m.IsUserMessage).Select(m => m.Id),
                    Is.EqualTo(new[] { first.Id, amendmentItem.Id }));
        Assert.That(page.Draft, Is.Empty);
        Assert.That(page.HasPendingDraftRestore, Is.False);
    }

    /// <summary>
    ///     <para>
    ///         精简确定性回归（场景 E）：同正文不同历史 ID 的正式记录在历史前插时均可显示，相同历史 ID 的重复加载
    ///         仍按身份去重；活动 Run 的正式记录不因正文相同被过滤；目录输入投影（含图会话）仍按稳定图片身份或
    ///         正文与待确认占位、已挂载消息对账，不同图片身份的投影正常显示。
    ///     </para>
    ///     <para>
    ///         Compact deterministic regression (scenario E): formal records with the same body but distinct history ids all
    ///         display on prepends while a repeated history id still deduplicates; an active run's formal records are never
    ///         filtered by body; catalog input projections (image sessions) still reconcile with placeholders and mounted
    ///         messages by stable image identity or body, and projections with a distinct image identity display normally.
    ///     </para>
    /// </summary>
    [Test]
    public async Task SameBodyDistinctHistoryIdsDisplayWhileRepeatedIdsDeduplicateAndInputProjectionsStillReconcile()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());

        // 已完成 Run：同正文不同历史 ID 的两条记录在历史前插时均显示；相同 ID 重复加载仍去重。
        page.ApplyHistory(History("e-u1", "run-e", SessionHistoryKind.User, "same body") with { Sequence = 4 },
                          isPrepend : true, recordIndex : 1);
        page.ApplyHistory(History("e-u2", "run-e", SessionHistoryKind.User, "same body") with { Sequence = 6 },
                          isPrepend : true, recordIndex : 1);
        page.ApplyHistory(History("e-u2", "run-e", SessionHistoryKind.User, "same body") with { Sequence = 6 },
                          isPrepend : true, recordIndex : 1);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Select(m => m.Id), Is.EqualTo(new[] { "e-u1", "e-u2" }));

        // 活动 Run 的正式记录：没有待确认占位时，同正文不同 ID 的两条正式记录都必须显示。
        SetRunning(page);
        page.ApplyLiveEvent(new DesktopEvent("state", "run-active", "运行中"));
        page.ApplyHistory(History("a-u1", "run-active", SessionHistoryKind.User, "again") with { Sequence = 8 }, recordIndex : 1);
        page.ApplyHistory(History("a-u2", "run-active", SessionHistoryKind.User, "again") with { Sequence = 9 }, recordIndex : 1);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Select(m => m.Id),
                    Is.EqualTo(new[] { "e-u1", "e-u2", "a-u1", "a-u2" }),
                    "活动 Run 内同正文、不同正式历史 ID 的用户消息不得被判定为重复。");

        // 目录输入投影：与已挂载正式消息图片身份相同的投影被跳过，不同图片身份的投影正常显示。
        var mounted    = ImageInput();
        var projection = History("turn-record", "run-active", SessionHistoryKind.User, mounted.ValidateAndGetText()) with
        {
            Sequence = 7, ImageInput = mounted, IsProjectedInput = true
        };
        page.ApplyLiveEvent(new DesktopEvent("history", "run-active",
                                             History : History("a-image", "run-active", SessionHistoryKind.User, mounted.ValidateAndGetText()) with
                                             {
                                                 Sequence = 10, ImageInput = mounted
                                             }));
        page.ApplyHistory(projection, recordIndex : 0);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.Id == "turn-record"), Is.Zero,
                    "与已挂载正式消息图片身份相同的目录投影不得复制第二条消息。");

        var distinct = ImageInput();
        page.ApplyHistory(History("amend-record", "run-active", SessionHistoryKind.User, distinct.ValidateAndGetText()) with
        {
            Sequence = 11, ImageInput = distinct, IsProjectedInput = true
        }, recordIndex : 0);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.Id == "amend-record"), Is.EqualTo(1),
                    "不同图片身份的目录投影必须正常显示。");

        // 待确认图片占位：同图片身份的投影跳过，等待正式实时历史原地确认。
        var queuedInput = ImageInput();
        var queued = MessageItemViewModel.CreatePendingUser(queuedInput.ValidateAndGetText(), queuedInput, null, _ => { },
                                                            "补充已排队，等待生效");
        AddPendingUserMessage(page, queued);
        page.ApplyHistory(History("queued-record", "run-active", SessionHistoryKind.User, queuedInput.ValidateAndGetText()) with
        {
            Sequence = 12, ImageInput = queuedInput, IsProjectedInput = true
        }, recordIndex : 0);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.Id == "queued-record"), Is.Zero,
                    "与待确认占位图片身份相同的目录投影不得复制第二条消息。");
        page.ApplyLiveEvent(new DesktopEvent("history", "run-active",
                                             History : History("queued-live", "run-active", SessionHistoryKind.User, queuedInput.ValidateAndGetText()) with
                                             {
                                                 Sequence = 12, ImageInput = queuedInput
                                             }));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.IsPendingConfirmation), Is.False, "占位应被正式实时历史原地确认。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.ImageInput?.Id == queuedInput.Id), Is.EqualTo(1));
    }

    private static UserImageInput ImageInput()
    {
        var attachment = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", 1, new string('0', 64), 1, 1);
        return new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(attachment.Id)], [attachment]);
    }

    private static void AddPendingUserMessage(SessionViewModel page, MessageItemViewModel pending)
    {
        ((List<MessageItemViewModel>)typeof(SessionViewModel)
         .GetField("_pendingUserMessages", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
         .GetValue(page)!).Add(pending);
        page.Items.Add(pending);
    }

    private static void EvictViaRealSessionSwitches(SessionViewModel page, DesktopSessionManager manager, Fixture fixture)
    {
        page.IsSelected = false;
        for (var index = 0; index < 4; index++)
        {
            var decoy = Page(manager, fixture.Factory, fixture.First);
            decoy.IsSelected = true;
            decoy.IsSelected = false;
        }
    }

    private static void SetRunning(SessionViewModel page, bool running = true) =>
        typeof(SessionViewModel).GetField("_running", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .SetValue(page, running);

    private static void EvictTopLevel(SessionViewModel page, ConversationItemViewModel item) =>
        typeof(SessionViewModel).GetMethod("EvictTopLevel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, [item]);

    private static void StopStream(SessionViewModel page) =>
        typeof(SessionViewModel).GetMethod("StopStream", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, null);

    [Test]
    public async Task SameRunAmendmentsAndHistoricalEvictionKeepOrderAndAvoidAnchorLeaks()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());

        // 1. 历史加载与淘汰不得向 _runAnchorPositions 累积条目。
        for (var i = 0; i < 20; i++)
        {
            page.ApplyHistory(History($"hist-u-{i}", $"hist-run-{i}", SessionHistoryKind.User, $"q{i}") with
            {
                Sequence = i * 2
            });
            page.ApplyHistory(History($"hist-a-{i}", $"hist-run-{i}", SessionHistoryKind.Final, $"a{i}") with
            {
                Sequence = i * 2 + 1
            });
        }

        Assert.That(page.TrackedRunAnchorCount, Is.Zero, "历史用户消息不得向活跃锚点映射无限积累。");

        // 2. 同一 Run 在过程组创建前到达的用户补充，锚定后续过程组到补充之后；组已创建后到达的补充不移动已有过程组。
        page.ApplyLiveEvent(new DesktopEvent("history", "run-amend",
                                             History : History("u-init", "run-amend", SessionHistoryKind.User, "initial") with
                                             {
                                                 Sequence = 50
                                             }));
        page.ApplyLiveEvent(new DesktopEvent("history", "run-amend",
                                             History : History("u-amend-before", "run-amend", SessionHistoryKind.User, "amend before reply") with
                                             {
                                                 Sequence = 51
                                             }));
        page.ApplyLiveEvent(new DesktopEvent("state", "run-amend", "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("text", "run-amend", "partial after amend"));
        page.ApplyLiveEvent(new DesktopEvent("history", "run-amend",
                                             History : History("u-amend-after", "run-amend", SessionHistoryKind.User, "amend after reply") with
                                             {
                                                 Sequence = 52
                                             }));
        typeof(SessionViewModel).GetMethod("StopStream", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, null);
        page.Items.OfType<ProcessGroupItemViewModel>().Last().Complete();

        page.SortTimeline();
        var tail = page.Items.Skip(page.Items.Count - 4).Select(DescribeItem).ToArray();
        Assert.That(tail, Is.EqualTo(new[]
        {
            "user:initial",
            "user:amend before reply",
            "group:interrupted:partial after amend",
            "user:amend after reply"
        }));

        // 淘汰过程组后锚点映射同步清理。
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Last();
        typeof(SessionViewModel).GetField("_activeRunId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .SetValue(page, null);
        typeof(SessionViewModel).GetMethod("EvictTopLevel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, [group]);
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);
    }

    [Test]
    public Task BottomFollowPreservesManualScrollPositionWhenNextTurnFollowsInterruptedReply() =>
        Run(window =>
        {
            var manager = new DesktopSessionManager();
            try
            {
                var page = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
                for (var index = 0; index < 8; index++)
                {
                    page.ApplyHistory(History($"old-u-{index}", $"old-{index}", SessionHistoryKind.User,
                                              $"earlier question {index}\n" + new string('a', 120)) with
                    {
                        Sequence = index * 2
                    });
                    page.ApplyHistory(History($"old-a-{index}", $"old-{index}", SessionHistoryKind.Final,
                                              $"earlier answer {index}\n" + new string('b', 120)) with
                    {
                        Sequence = index * 2 + 1
                    });
                }

                page.ApplyLiveEvent(new DesktopEvent("history", "run-cut",
                                                     History : History("u-cut", "run-cut", SessionHistoryKind.User, "cut prompt") with
                                                     {
                                                         Sequence = 20
                                                     }));
                page.ApplyLiveEvent(new DesktopEvent("state", "run-cut", "运行中"));
                page.ApplyLiveEvent(new DesktopEvent("text", "run-cut", "partial cut body"));
                typeof(SessionViewModel).GetMethod("StopStream", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                        .Invoke(page, null);
                page.Items.OfType<ProcessGroupItemViewModel>().Last().Complete();

                var viewer = new BottomFollowScrollViewer
                {
                    Height                  = 220,
                    ViewportChangedCommand  = page.ViewportChangedCommand,
                    Content                 = new ItemsControl { ItemsSource = page.Items }
                };
                window.DataContext = page;
                window.Content     = viewer;
                Layout(window);

                // 先确认初始追底，随后模拟用户主动上滚离开底部。
                Assert.That(viewer.Offset.Y, Is.GreaterThan(0));
                viewer.Offset = new Avalonia.Vector(0, 40);
                typeof(BottomFollowScrollViewer).GetMethod("SetFollowing", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                                .Invoke(viewer, [false]);
                typeof(BottomFollowScrollViewer).GetMethod("CaptureAnchor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                                .Invoke(viewer, null);
                var offsetBeforeTurn2 = viewer.Offset.Y;

                // 第二轮追加时不得因排序修复把视口强制拉到底部。
                page.ApplyLiveEvent(new DesktopEvent("history", "run-next",
                                                     History : History("u-next", "run-next", SessionHistoryKind.User, "next prompt") with
                                                     {
                                                         Sequence = 21
                                                     }));
                page.ApplyLiveEvent(new DesktopEvent("history", "run-next",
                                                     History : History("a-next", "run-next", SessionHistoryKind.Final, "next reply") with
                                                     {
                                                         Sequence = 22
                                                     }));
                Layout(window);

                Assert.That(Math.Abs(viewer.Offset.Y - offsetBeforeTurn2), Is.LessThanOrEqualTo(1.0),
                            "用户主动离开底部后，后续轮次追加不得强制跳底。");
                var tail = page.Items.Skip(page.Items.Count - 5).ToArray();
                Assert.That(((MessageItemViewModel)tail[0]).Content, Is.EqualTo("cut prompt"));
                Assert.That(((ProcessGroupItemViewModel)tail[1]).RunId, Is.EqualTo("run-cut"));
                Assert.That(((MessageItemViewModel)tail[2]).Content, Is.EqualTo("next prompt"));
                Assert.That(((ProcessGroupItemViewModel)tail[3]).RunId, Is.EqualTo("run-next"));
                Assert.That(((MessageItemViewModel)tail[4]).Content, Is.EqualTo("next reply"));
            }
            finally
            {
                manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });

    [Test]
    public async Task EarlyCancelDiscoveryFailureAndBudgetExhaustionBeforeRunStartedDoNotLeakRunAnchors()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);

        var runStartedCount    = 0;
        var cancelEntered1     = Signal();
        var cancelEntered2     = Signal();
        var cancelEntered3     = Signal();
        var midStreamEntered   = Signal();
        var neverRelease       = Signal();
        var discoveryStep      = 0;

        // 通过真实 ChatSessionHost + 可控 ISessionMcpToolProvider 模拟进入 AgentLoop 前的取消、失败与预算耗尽：
        // 1-3: 早期取消（不触发 RunStarted，但 finally 持久化并发布正式用户历史）
        // 4-6: MCP 工具发现异常（不触发 RunStarted，同样发布正式用户历史）
        // 7:   正常流式回复
        // 8:   流式输出中途取消
        // 9:   正常续聊恢复
        var mcpProvider = new ScriptedMcpToolProvider(async (_, token) =>
        {
            var step = Interlocked.Increment(ref discoveryStep);
            switch (step)
            {
                case 1 :
                    cancelEntered1.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                    break;
                case 2 :
                    cancelEntered2.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                    break;
                case 3 :
                    cancelEntered3.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                    break;
                case 4 :
                case 5 :
                case 6 :
                    throw new InvalidOperationException($"simulated MCP discovery failure #{step}");
            }

            return new EmptyMcpToolSet();
        });

        var model = new ScriptedInterruptModel([
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "normal reply 7" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }),
            StreamThenWait(midStreamEntered, neverRelease,
                           new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "cut mid stream 8" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "final reply 9" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        SessionViewModel? page = null;
        var batcher = new StreamingEventBatcher(updates =>
        {
            foreach (var update in updates)
            {
                if (update is { Kind: "state", Text: "运行中" }) Interlocked.Increment(ref runStartedCount);
                page!.ApplyLiveEvent(update);
            }

            return ValueTask.CompletedTask;
        });
        var sink    = new DesktopEventSink(update => batcher.PublishAsync(update), new Dictionary<string, string>(), false);
        await using var manager = new DesktopSessionManager();
        var session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.First, Fixture.Identity);
        var options = new TinyHarness.Core.Models.Agent.AgentOptions
        {
            Model                     = Fixture.Identity.ModelId,
            MaxAgentSteps             = 4,
            DefaultToolTimeoutSeconds = 10,
            Context                   = new TinyHarness.Core.Models.Context.ContextOptions()
        };
        var writer      = new TinyHarness.Core.Services.Persistence.SessionStoreWriter(fixture.Store, session.Id);
        var permissions = new TinyHarness.Core.Services.Permissions.PermissionEngine(fixture.First);
        using var host = new TinyHarness.Core.Services.Session.ChatSessionHost(
            session, new TinyHarness.Core.Services.Context.ConversationContext(options.Context), options, model,
            new TinyHarness.Core.Services.Tools.ToolRegistry([]), "offline test prompt", permissions : permissions,
            events : sink, sessionWriter : writer, mcpTools : mcpProvider);
        var approvals = new DesktopApprovalProvider(_ => ValueTask.CompletedTask, text => text);
        var runtime   = new DesktopSession(host, approvals);
        page = new SessionViewModel(manager, fixture.Factory, fixture.First, session.Id, fixture.Store,
                                    dispatch : action =>
                                    {
                                        action();
                                        return ValueTask.CompletedTask;
                                    }) { UseLegacyCatalogForTests = true };
        typeof(SessionViewModel).GetField("_runtime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .SetValue(page, runtime);
        page.IsSelected = true;

        // 连续 3 轮：在 MCP 工具发现期间取消（AgentLoop 尚未启动，未发布 RunStarted）。
        var cancelSignals = new[] { cancelEntered1, cancelEntered2, cancelEntered3 };
        for (var round = 1; round <= 3; round++)
        {
            page.Draft = $"early-cancel-{round}";
            await page.SendAsync();
            await cancelSignals[round - 1].Task.WaitAsync(TimeSpan.FromSeconds(10));
            page.CancelCommand.Execute(null);
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await batcher.FlushAsync();

            Assert.That(page.Status, Is.EqualTo("Cancelled"));
            Assert.That(Volatile.Read(ref runStartedCount), Is.Zero, "进入 AgentLoop 前取消不得产生 RunStarted。");
            Assert.That(page.TrackedRunAnchorCount, Is.Zero, $"第 {round} 轮早期取消后不得残留排序锚点。");
        }

        // 连续 3 轮：MCP 工具发现抛出异常（AgentLoop 尚未启动，未发布 RunStarted）。
        for (var round = 4; round <= 6; round++)
        {
            page.Draft = $"discovery-fail-{round}";
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await batcher.FlushAsync();

            Assert.That(page.Status, Is.EqualTo("Failed"));
            Assert.That(Volatile.Read(ref runStartedCount), Is.Zero, "工具发现失败不得产生 RunStarted。");
            Assert.That(page.TrackedRunAnchorCount, Is.Zero, $"第 {round} 轮发现失败后不得残留排序锚点。");
        }

        // 验证 6 轮早期结束的正式用户消息全部正确保留，且无多余过程组。
        AssertTimelineOrder(page, [
            "user:early-cancel-1",
            "user:early-cancel-2",
            "user:early-cancel-3",
            "user:discovery-fail-4",
            "user:discovery-fail-5",
            "user:discovery-fail-6"
        ]);

        // 独立再验证一轮进入 AgentLoop 前墙钟预算耗尽的路径（真实 ChatSessionHost + 1 秒墙钟预算）。
        {
            var budgetRunStarted = 0;
            SessionViewModel? budgetPage = null;
            var budgetBatcher = new StreamingEventBatcher(updates =>
            {
                foreach (var update in updates)
                {
                    if (update is { Kind: "state", Text: "运行中" }) Interlocked.Increment(ref budgetRunStarted);
                    budgetPage!.ApplyLiveEvent(update);
                }

                return ValueTask.CompletedTask;
            });
            var budgetSession = new ChatSession(Guid.NewGuid().ToString("N"), fixture.First, Fixture.Identity);
            var budgetWriter  = new TinyHarness.Core.Services.Persistence.SessionStoreWriter(fixture.Store, budgetSession.Id);
            var budgetSink    = new DesktopEventSink(update => budgetBatcher.PublishAsync(update), new Dictionary<string, string>(), false);
            using var realBudgetHost = new TinyHarness.Core.Services.Session.ChatSessionHost(
                budgetSession,
                new TinyHarness.Core.Services.Context.ConversationContext(new TinyHarness.Core.Models.Context.ContextOptions()),
                new TinyHarness.Core.Models.Agent.AgentOptions
                {
                    Model                     = Fixture.Identity.ModelId,
                    MaxAgentSteps             = 4,
                    DefaultToolTimeoutSeconds = 10,
                    Budget                    = new TinyHarness.Core.Models.Agent.RunBudgetLimits { MaxWallClockSeconds = 1 },
                    Context                   = new TinyHarness.Core.Models.Context.ContextOptions()
                },
                new ScriptedInterruptModel([]),
                new TinyHarness.Core.Services.Tools.ToolRegistry([]),
                "offline test prompt",
                permissions : new TinyHarness.Core.Services.Permissions.PermissionEngine(fixture.First),
                events : budgetSink,
                sessionWriter : budgetWriter,
                mcpTools : new ScriptedMcpToolProvider(async (_, token) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                    return new EmptyMcpToolSet();
                }));
            budgetPage = new SessionViewModel(manager, fixture.Factory, fixture.First, budgetSession.Id, fixture.Store,
                                              dispatch : action =>
                                              {
                                                  action();
                                                  return ValueTask.CompletedTask;
                                              }) { UseLegacyCatalogForTests = true };
            typeof(SessionViewModel).GetField("_runtime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                    .SetValue(budgetPage, new DesktopSession(realBudgetHost, approvals));
            budgetPage.IsSelected = true;

            budgetPage.Draft = "early-budget-exhausted";
            await budgetPage.SendAsync();
            await budgetPage.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await budgetBatcher.FlushAsync();

            Assert.That(budgetPage.Status, Is.EqualTo("BudgetLimitReached"));
            Assert.That(Volatile.Read(ref budgetRunStarted), Is.Zero);
            Assert.That(budgetPage.TrackedRunAnchorCount, Is.Zero, "预算提前耗尽后不得残留排序锚点。");
            AssertTimelineOrder(budgetPage, ["user:early-budget-exhausted"]);
        }

        // 第 7 轮：正常发送与流式回复。
        page.Draft = "normal-7";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();
        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);

        // 第 8 轮：流式回复中途取消。
        page.Draft = "interrupted-8";
        await page.SendAsync();
        await midStreamEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();
        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();
        Assert.That(page.Status, Is.EqualTo("Cancelled"));
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);

        // 第 9 轮：中断后继续对话，排序必须严格正确。
        page.Draft = "normal-9";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();
        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);

        AssertTimelineOrder(page, [
            "user:early-cancel-1",
            "user:early-cancel-2",
            "user:early-cancel-3",
            "user:discovery-fail-4",
            "user:discovery-fail-5",
            "user:discovery-fail-6",
            "user:normal-7",
            "group:completed",
            "assistant:normal reply 7",
            "user:interrupted-8",
            "group:interrupted:cut mid stream 8",
            "user:normal-9",
            "group:completed",
            "assistant:final reply 9"
        ]);

        // 后台会话缓存释放与重新加载仍然正确且不残留锚点。
        page.IsSelected = false;
        typeof(SessionViewModel).GetMethod("ReleaseHistoryCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(page, null);
        Assert.That(page.Items, Is.Empty);
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);

        page.IsSelected = true;
        await page.LoadHistoryAsync();
        AssertTimelineOrder(page, [
            "user:early-cancel-1",
            "user:early-cancel-2",
            "user:early-cancel-3",
            "user:discovery-fail-4",
            "user:discovery-fail-5",
            "user:discovery-fail-6",
            "user:normal-7",
            "group:completed",
            "assistant:normal reply 7",
            "user:interrupted-8",
            "user:normal-9",
            "group:completed",
            "assistant:final reply 9"
        ]);
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);
    }

    /// <summary>
    ///     <para>
    ///         真实宿主生命周期回归：当前 Run 已持久化但阻塞在 MCP 工具发现（尚未发布 RunStarted）期间，
    ///         通过真实多会话切换触发后台历史缓存淘汰并在阻塞期间切回重载历史后，解除阻塞时 RunStarted、
    ///         模型请求阶段、思考、正文、工具活动和最终结果均正常进入 Desktop，用户消息不重复且草稿不误恢复。
    ///     </para>
    ///     <para>
    ///         Real host-lifecycle regression: while the active run is persisted but blocked in MCP discovery before
    ///         RunStarted, triggering real cross-session cache eviction and reloading history while still blocked must
    ///         not classify the active run as finished; once unblocked, all events flow into Desktop with a single user
    ///         message and no erroneous draft restoration.
    ///     </para>
    /// </summary>
    [Test]
    public async Task HistoryCacheEvictionAndReloadDuringBlockedMcpDiscoveryBeforeRunStartedDoesNotDropActiveRunEvents()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       ws      = new TinyHarness.Core.Services.Runtime.Workspace(fixture.First);
        var       tools   = new TinyHarness.Core.Services.Tools.ITool[] { new TinyHarness.Core.Services.Tools.WriteFileTool(ws) };

        var discoveryRound      = 0;
        var blockedDiscovery    = Signal();
        var releaseDiscovery    = Signal();
        var userTurnCommitted   = Signal();
        var runStartedCount     = 0;
        var observedStatuses    = new List<string>();
        var sawStreamReasoning  = false;
        var sawStreamText       = false;
        var sawRunningToolRow   = false;
        var sawModelRequestBar  = false;

        var mcpProvider = new ScriptedMcpToolProvider(async (_, token) =>
        {
            var round = Interlocked.Increment(ref discoveryRound);
            if (round == 2)
            {
                blockedDiscovery.TrySetResult();
                await releaseDiscovery.Task.WaitAsync(token).ConfigureAwait(false);
            }

            return new EmptyMcpToolSet();
        });

        var model = new ScriptedInterruptModel([
            // Turn 1：先建立一条完整持久化历史轮次。
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "turn-1 reply" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }),
            // Turn 2 请求 1：思考 -> 正文 -> write_file 工具调用。
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "turn-2 thought" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "writing file now" },
                         new ChatStreamEvent
                         {
                             Kind                 = ChatStreamEventKind.ToolCallActivity,
                             ToolCallIndex        = 0,
                             ToolCallId           = "call-mcp-reload",
                             ToolCallFunctionName = "write_file"
                         },
                         new ChatStreamEvent
                         {
                             Kind                   = ChatStreamEventKind.ToolCallDelta,
                             ToolCallIndex          = 0,
                             ToolCallId             = "call-mcp-reload",
                             ToolCallFunctionName   = "write_file",
                             ToolCallArgumentsDelta = """{"path":"mcp-reload.txt","content":"verified-body"}"""
                         },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }),
            // Turn 2 请求 2：最终答复。
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "turn-2 final answer" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        SessionViewModel? page = null;
        var batcher = new StreamingEventBatcher(updates =>
        {
            foreach (var update in updates)
            {
                if (update is { Kind: "state", Text: "运行中" }) Interlocked.Increment(ref runStartedCount);
                page!.ApplyLiveEvent(update);
                if (update.Kind == "model-request" && page.HasActiveModelRequestTimer) sawModelRequestBar = true;
                if (update.Kind == "reasoning" &&
                    page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                        .OfType<MessageItemViewModel>().Any(m => m.Reasoning?.Contains("turn-2 thought", StringComparison.Ordinal) == true))
                    sawStreamReasoning = true;
                if (update.Kind == "text" &&
                    page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                        .OfType<MessageItemViewModel>().Any(m => m.Content.Contains("writing file now", StringComparison.Ordinal)))
                    sawStreamText = true;
                if (update.Kind == "tool-started" &&
                    page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                        .OfType<ToolActivityItemViewModel>().Any(t => t.Name == "write_file" && t.IsRunning))
                    sawRunningToolRow = true;
            }

            return ValueTask.CompletedTask;
        });

        var sink = new DesktopEventSink(update => batcher.PublishAsync(update), new Dictionary<string, string>(), true);
        await using var manager = new DesktopSessionManager();
        var session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.First, Fixture.Identity);
        var options = new TinyHarness.Core.Models.Agent.AgentOptions
        {
            Model                     = Fixture.Identity.ModelId,
            MaxAgentSteps             = 6,
            DefaultToolTimeoutSeconds = 10,
            Context                   = new TinyHarness.Core.Models.Context.ContextOptions()
        };
        var writer      = new TinyHarness.Core.Services.Persistence.SessionStoreWriter(fixture.Store, session.Id);
        var permissions = new TinyHarness.Core.Services.Permissions.PermissionEngine(fixture.First);
        var autoApprove = new AutoApproveProvider();
        using var host = new TinyHarness.Core.Services.Session.ChatSessionHost(
            session, new TinyHarness.Core.Services.Context.ConversationContext(options.Context), options, model,
            new TinyHarness.Core.Services.Tools.ToolRegistry(tools), "offline test prompt", permissions : permissions,
            approver : autoApprove, events : sink, sessionWriter : writer, mcpTools : mcpProvider)
        {
            ModelRequestTimeProvider = clock
        };
        var commitCount = 0;
        host.UserTurnCommitted += () =>
        {
            if (Interlocked.Increment(ref commitCount) == 2) userTurnCommitted.TrySetResult();
        };
        var approvals = new DesktopApprovalProvider(_ => ValueTask.CompletedTask, text => text);
        var runtime   = new DesktopSession(host, approvals);
        page = new SessionViewModel(manager, fixture.Factory, fixture.First, session.Id, fixture.Store,
                                    dispatch : action =>
                                    {
                                        action();
                                        return ValueTask.CompletedTask;
                                    })
        {
            UseLegacyCatalogForTests = true,
            TestTimeProvider = clock
        };
        page.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SessionViewModel.Status)) observedStatuses.Add(page.Status);
        };
        typeof(SessionViewModel).GetField("_runtime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .SetValue(page, runtime);
        page.IsSelected = true;

        // Turn 1 正常完成并加载目录，确保跨会话缓存已建立。
        page.Draft = "turn-1 prompt";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();
        await page.LoadHistoryAsync();
        Assert.That(page.HasHistoryCatalog, Is.True);
        Volatile.Write(ref runStartedCount, 0);
        observedStatuses.Clear();
        sawModelRequestBar = false;
        sawStreamReasoning = false;
        sawStreamText      = false;
        sawRunningToolRow  = false;

        // Turn 2 启动并阻塞在 MCP 工具发现：此时 Run 已持久化到磁盘，但 RunStarted 尚未发布。
        page.Draft = "turn-2 blocked discovery prompt";
        await page.SendAsync();
        await userTurnCommitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await blockedDiscovery.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();

        var persistedRunId = session.Turns[^1].Runs[^1].Id;
        Assert.That(page.IsRunning, Is.True);
        Assert.That(Volatile.Read(ref runStartedCount), Is.Zero, "MCP 发现阻塞期间尚不得发布 RunStarted。");

        // 通过真实会话切换（超过 MaxCachedHistorySessions=3 个未选中会话）触发当前后台会话的历史缓存回收。
        page.IsSelected = false;
        var decoys = Enumerable.Range(0, 4)
                               .Select(_ => Page(manager, fixture.Factory, fixture.First))
                               .ToArray();
        foreach (var decoy in decoys)
        {
            decoy.IsSelected = true;
            decoy.IsSelected = false;
        }

        Assert.That(page.HasHistoryCatalog, Is.False, "真实会话切换应已淘汰后台运行会话的历史缓存。");

        // 仍在 MCP 发现阻塞期间切回当前会话并重载历史与元数据。
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        Assert.That(page.HasHistoryCatalog, Is.True);
        Assert.That(page.CatalogForTests!.Metadata.RunRevisions.Any(r => r.RunId == persistedRunId), Is.True,
                    "重载后的历史元数据必须能够读取到当前已持久化但未完成的 Run。");
        Assert.That(page.Items.OfType<MessageItemViewModel>()
                        .Count(m => m.IsUserMessage && m.Content == "turn-2 blocked discovery prompt"),
                    Is.EqualTo(1), "阻塞期间重载历史不得复制出第二条当前用户消息。");

        // 解除 MCP 发现阻塞，验证完整实时生命周期与最终落定。
        releaseDiscovery.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        await batcher.FlushAsync();

        Assert.That(Volatile.Read(ref runStartedCount), Is.EqualTo(1), "解除阻塞后 RunStarted 必须正常到达。");
        Assert.That(observedStatuses, Does.Contain("运行中"), "RunStarted 必须真实进入 SessionViewModel 而非被 IsFinishedRun 丢弃。");
        Assert.That(sawModelRequestBar, Is.True, "模型请求阶段必须真实激活 Desktop 模型请求状态与计时器。");
        Assert.That(sawStreamReasoning, Is.True, "实时思考增量必须真实进入 SessionViewModel。");
        Assert.That(sawStreamText, Is.True, "实时正文增量必须真实进入 SessionViewModel。");
        Assert.That(sawRunningToolRow, Is.True, "工具启动事件必须真实在 Desktop 过程组中展示运行中工具行。");
        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.Draft, Is.Empty, "成功发送并完成后绝不得错误恢复草稿。");
        Assert.That(page.HasPendingDraftRestore, Is.False);
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.IsPendingConfirmation), Is.False,
                    "待确认用户占位必须已被正式历史替换并消失。");
        Assert.That(page.Items.OfType<MessageItemViewModel>()
                        .Count(m => m.IsUserMessage && m.Content == "turn-2 blocked discovery prompt"),
                    Is.EqualTo(1), "Turn 2 用户消息在时间线上必须只出现一次。");

        var turn2Group = page.Items.OfType<ProcessGroupItemViewModel>().Single(g => g.RunId == persistedRunId);
        var settledTool = turn2Group.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(settledTool.Name, Is.EqualTo("write_file"));
        Assert.That(settledTool.IsSucceeded && !settledTool.IsRunning, Is.True);
        Assert.That(File.ReadAllText(Path.Combine(fixture.First, "mcp-reload.txt")), Is.EqualTo("verified-body"));
        AssertTimelineOrder(page, [
            "user:turn-1 prompt",
            "group:completed",
            "assistant:turn-1 reply",
            "user:turn-2 blocked discovery prompt",
            "group:completed",
            "assistant:turn-2 final answer"
        ]);
    }

    /// <summary>
    ///     <para>
    ///         真实宿主生命周期回归：在阻塞 MCP 工具发现期间经历真实缓存淘汰与历史重载后，取消、工具发现异常
    ///         以及随后的继续发送均须正确确认用户消息、不恢复已落盘草稿、不残留计时器或排序锚点。
    ///     </para>
    ///     <para>
    ///         Real host-lifecycle regression: after real cache eviction and history reload during blocked MCP
    ///         discovery, cancellation, discovery failure and a subsequent turn must each confirm user messages once,
    ///         never erroneously restore persisted drafts, and leave no lingering timers or anchors.
    ///     </para>
    /// </summary>
    [Test]
    public async Task HistoryCacheReloadDuringBlockedMcpDiscoveryHandlesCancelDiscoveryFailureAndSubsequentSend()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();

        var discoveryRound    = 0;
        var cancelBlocked     = Signal();
        var failBlocked       = Signal();
        var releaseFailure    = Signal();

        var mcpProvider = new ScriptedMcpToolProvider(async (_, token) =>
        {
            var round = Interlocked.Increment(ref discoveryRound);
            if (round == 1)
            {
                cancelBlocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            else if (round == 2)
            {
                failBlocked.TrySetResult();
                await releaseFailure.Task.WaitAsync(token).ConfigureAwait(false);
                throw new InvalidOperationException("simulated MCP discovery failure after reload");
            }

            return new EmptyMcpToolSet();
        });

        var model = new ScriptedInterruptModel([
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "recovered turn-3 answer" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        SessionViewModel? page = null;
        var batcher = new StreamingEventBatcher(updates =>
        {
            foreach (var update in updates) page!.ApplyLiveEvent(update);
            return ValueTask.CompletedTask;
        });

        var sink = new DesktopEventSink(update => batcher.PublishAsync(update), new Dictionary<string, string>(), false);
        await using var manager = new DesktopSessionManager();
        var session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.First, Fixture.Identity);
        var options = new TinyHarness.Core.Models.Agent.AgentOptions
        {
            Model                     = Fixture.Identity.ModelId,
            MaxAgentSteps             = 4,
            DefaultToolTimeoutSeconds = 10,
            Context                   = new TinyHarness.Core.Models.Context.ContextOptions()
        };
        var writer      = new TinyHarness.Core.Services.Persistence.SessionStoreWriter(fixture.Store, session.Id);
        var permissions = new TinyHarness.Core.Services.Permissions.PermissionEngine(fixture.First);
        using var host = new TinyHarness.Core.Services.Session.ChatSessionHost(
            session, new TinyHarness.Core.Services.Context.ConversationContext(options.Context), options, model,
            new TinyHarness.Core.Services.Tools.ToolRegistry([]), "offline test prompt", permissions : permissions,
            events : sink, sessionWriter : writer, mcpTools : mcpProvider)
        {
            ModelRequestTimeProvider = clock
        };
        var approvals = new DesktopApprovalProvider(_ => ValueTask.CompletedTask, text => text);
        var runtime   = new DesktopSession(host, approvals);
        page = new SessionViewModel(manager, fixture.Factory, fixture.First, session.Id, fixture.Store,
                                    dispatch : action =>
                                    {
                                        action();
                                        return ValueTask.CompletedTask;
                                    })
        {
            UseLegacyCatalogForTests = true,
            TestTimeProvider = clock
        };
        typeof(SessionViewModel).GetField("_runtime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .SetValue(page, runtime);
        page.IsSelected = true;

        void EvictViaRealSessionSwitches()
        {
            page.IsSelected = false;
            for (var index = 0; index < 4; index++)
            {
                var decoy = Page(manager, fixture.Factory, fixture.First);
                decoy.IsSelected = true;
                decoy.IsSelected = false;
            }
            page.IsSelected = true;
        }

        // 1. 阻塞期间缓存淘汰并重载，然后取消。
        page.Draft = "reload-then-cancel";
        await page.SendAsync();
        await cancelBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        EvictViaRealSessionSwitches();
        await page.LoadHistoryAsync();
        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Cancelled"));
        Assert.That(page.Draft, Is.Empty);
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.IsPendingConfirmation), Is.False);
        AssertTimelineOrder(page, ["user:reload-then-cancel"]);

        // 2. 阻塞期间缓存淘汰并重载，然后工具发现失败。
        page.Draft = "reload-then-discovery-fail";
        await page.SendAsync();
        await failBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        EvictViaRealSessionSwitches();
        await page.LoadHistoryAsync();
        releaseFailure.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Failed"));
        Assert.That(page.Draft, Is.Empty);
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.IsPendingConfirmation), Is.False);
        AssertTimelineOrder(page, [
            "user:reload-then-cancel",
            "user:reload-then-discovery-fail"
        ]);

        // 3. 随后继续发送新一轮，正常完成且排序无误。
        page.Draft = "turn-3-after-reload-failures";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.Draft, Is.Empty);
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.TrackedRunAnchorCount, Is.Zero);
        AssertTimelineOrder(page, [
            "user:reload-then-cancel",
            "user:reload-then-discovery-fail",
            "user:turn-3-after-reload-failures",
            "group:completed",
            "assistant:recovered turn-3 answer"
        ]);
    }

    private static void AssertTimelineOrder(SessionViewModel page, string[] expected)
    {
        var actual = page.Items.Select(DescribeItem).ToArray();
        Assert.That(actual, Is.EqualTo(expected));
    }

    private static string DescribeItem(ConversationItemViewModel item) => item switch
    {
        MessageItemViewModel { IsUserMessage: true } user => $"user:{user.Content}",
        MessageItemViewModel { IsAssistantMessage: true } reply => $"assistant:{reply.Content}",
        ProcessGroupItemViewModel group when group.Items.OfType<MessageItemViewModel>().Any(m => m.IsInterrupted) =>
            $"group:interrupted:{group.Items.OfType<MessageItemViewModel>().First(m => m.IsInterrupted).Content}",
        ProcessGroupItemViewModel => "group:completed",
        _ => item.GetType().Name
    };

    private static Func<CancellationToken, IAsyncEnumerable<ChatStreamEvent>> StreamEvents(
        params ChatStreamEvent[] events)
    {
        return Stream;

        async IAsyncEnumerable<ChatStreamEvent> Stream([EnumeratorCancellation] CancellationToken token)
        {
            foreach (var evt in events)
            {
                token.ThrowIfCancellationRequested();
                yield return evt;
            }

            await Task.CompletedTask;
        }
    }

    private static Func<CancellationToken, IAsyncEnumerable<ChatStreamEvent>> StreamThenWait(
        TaskCompletionSource signaled, TaskCompletionSource release, params ChatStreamEvent[] events)
    {
        return Stream;

        async IAsyncEnumerable<ChatStreamEvent> Stream([EnumeratorCancellation] CancellationToken token)
        {
            foreach (var evt in events)
            {
                token.ThrowIfCancellationRequested();
                yield return evt;
            }

            signaled.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private static Func<CancellationToken, IAsyncEnumerable<ChatStreamEvent>> StreamThenWaitThenEnd(
        TaskCompletionSource signaled, TaskCompletionSource release, params ChatStreamEvent[] events)
    {
        return Stream;

        async IAsyncEnumerable<ChatStreamEvent> Stream([EnumeratorCancellation] CancellationToken token)
        {
            foreach (var evt in events)
            {
                token.ThrowIfCancellationRequested();
                yield return evt;
            }

            signaled.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private static Func<CancellationToken, IAsyncEnumerable<ChatStreamEvent>> WaitThenStreamThenWait(
        TaskCompletionSource entered, TaskCompletionSource allowStream, TaskCompletionSource streamed,
        TaskCompletionSource release, params ChatStreamEvent[] events)
    {
        return Stream;

        async IAsyncEnumerable<ChatStreamEvent> Stream([EnumeratorCancellation] CancellationToken token)
        {
            entered.TrySetResult();
            await allowStream.Task.WaitAsync(token).ConfigureAwait(false);
            foreach (var evt in events)
            {
                token.ThrowIfCancellationRequested();
                yield return evt;
            }

            streamed.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private static Func<CancellationToken, IAsyncEnumerable<ChatStreamEvent>> StreamThenThrow(
        Exception failure, params ChatStreamEvent[] events)
    {
        return Stream;

        async IAsyncEnumerable<ChatStreamEvent> Stream([EnumeratorCancellation] CancellationToken token)
        {
            foreach (var evt in events)
            {
                token.ThrowIfCancellationRequested();
                yield return evt;
            }

            await Task.Yield();
            throw failure;
        }
    }

    private sealed class ScriptedInterruptModel(
        IReadOnlyList<Func<CancellationToken, IAsyncEnumerable<ChatStreamEvent>>> scripts) : IChatCompletionClient
    {
        private int _index;

        public IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, CancellationToken cancellationToken) =>
            scripts[_index++](cancellationToken);
    }

    private sealed class ScriptedMcpToolProvider(
        Func<TinyHarness.Core.Services.Session.SessionMcpToolRequest, CancellationToken, Task<TinyHarness.Core.Services.Session.ISessionMcpToolSet>> createAsync)
        : TinyHarness.Core.Services.Session.ISessionMcpToolProvider
    {
        public Task<TinyHarness.Core.Services.Session.ISessionMcpToolSet> CreateAsync(
            TinyHarness.Core.Services.Session.SessionMcpToolRequest request, CancellationToken cancellationToken) =>
            createAsync(request, cancellationToken);
    }

    private sealed class EmptyMcpToolSet : TinyHarness.Core.Services.Session.ISessionMcpToolSet
    {
        public IReadOnlyList<TinyHarness.Core.Services.Tools.ITool> Tools => [];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AutoApproveProvider : TinyHarness.Core.Services.Permissions.IApprovalProvider
    {
        public Task<TinyHarness.Core.Models.Permissions.ApprovalResolution> PromptAsync(
            TinyHarness.Core.Models.Permissions.ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(TinyHarness.Core.Models.Permissions.ApprovalResolution.Granted(
                TinyHarness.Core.Models.Permissions.GrantScope.SingleOperation));
    }
}
