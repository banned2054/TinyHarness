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
        var             page    = Page(manager, fixture.Factory, fixture.First);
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
        var             page    = Page(manager, fixture.Factory, fixture.First);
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
            var decoy = Page(manager, fixture.Factory, fixture.First);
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
        var             page    = Page(manager, fixture.Factory, fixture.First);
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
