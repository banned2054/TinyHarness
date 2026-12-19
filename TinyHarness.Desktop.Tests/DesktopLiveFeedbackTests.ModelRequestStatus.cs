using Microsoft.Extensions.AI;
using NUnit.Framework;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;
using ApplyPatchTool = TinyHarness.Core.Services.Tools.ApplyPatchTool;
using ChatToolCall = TinyHarness.Core.Models.ChatCompletions.ChatToolCall;
using CoreChatMessage = TinyHarness.Core.Models.ChatCompletions.ChatMessage;

namespace TinyHarness.Desktop.Tests;

public sealed partial class DesktopLiveFeedbackTests
{
    // ---------- 问题二：模型请求等待与工具参数接收阶段反馈、计时器生命周期与工具实时落定 ----------

    [Test]
    public async Task WaitingBeforeFirstEventCountsUpAndStopsOnFinish()
    {
        var             clock   = new ManualProgressClock();
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.TestTimeProvider = clock;
        page.IsSelected       = true;

        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.WaitingForResponse, 0));

        Assert.That(page.Status, Is.EqualTo("等待模型响应"));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);

        clock.Advance(TimeSpan.FromSeconds(12));
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 12 秒"));

        clock.Advance(TimeSpan.FromSeconds(53));
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 1 分 5 秒"));

        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.WaitingForResponse, 65_000,
                                              isFinished : true, outcome : "completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False, "请求结束后必须释放计时器。");
        Assert.That(page.Status, Is.EqualTo("运行中"), "请求结束后不得残留等待模型响应文案。");
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.That(page.Status, Is.EqualTo("运行中"), "计时器停止后时间推进不得再改写状态。");
    }

    [Test]
    public async Task SilentWaitAfterPartialTextDistinguishesIdleTimeFromTotalTimeWithoutGuessingTools()
    {
        var             clock   = new ManualProgressClock();
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.TestTimeProvider = clock;
        page.IsSelected       = true;

        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.WaitingForResponse, 0));

        // 前 8 秒持续输出正文（复现真实场景：正文提到补写 large-test.txt，但协议尚未发出任何工具调用）。
        clock.Advance(TimeSpan.FromSeconds(3));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingText, 3_000,
                                              firstEventMs : 3_000, lastEventMs : 3_000, phaseStartedMs : 3_000));
        page.ApplyLiveEvent(new DesktopEvent("text", "run-1", "现在补写 large-test.txt，一次性写入全部 500 行。"));
        Assert.That(page.Status, Is.EqualTo("正在接收回复 · 请求已耗时 3 秒"));

        clock.Advance(TimeSpan.FromSeconds(5));
        page.ApplyLiveEvent(new DesktopEvent("text", "run-1", "准备中。"));
        Assert.That(page.Status, Is.EqualTo("正在接收回复 · 请求已耗时 8 秒"));
        Assert.That(page.Status, Does.Not.Contain("write_file").And.Not.Contain("工具"),
                    "未收到协议工具调用事件前，不得根据正文猜测正在调用工具。");

        // 随后长时间无新数据（35 秒）：明确区分距上次收到数据时长与请求总耗时。
        clock.Advance(TimeSpan.FromSeconds(35));
        Assert.That(page.Status, Is.EqualTo("模型响应中 · 距上次收到数据 35 秒 · 请求已耗时 43 秒"));
        Assert.That(page.Status, Does.Not.Contain("write_file").And.Not.Contain("工具").And.Not.Contain("%"));

        // 达到 146 秒静默（总耗时 154 秒，与真实故障日志一致）。
        clock.Advance(TimeSpan.FromSeconds(111));
        Assert.That(page.Status, Is.EqualTo("模型响应中 · 距上次收到数据 2 分 26 秒 · 请求已耗时 2 分 34 秒"));

        // 未真正进入工具执行前，时间线中不出现运行中工具条目。
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                          .OfType<ToolActivityItemViewModel>(), Is.Empty);
    }

    [Test]
    public async Task StreamingToolArgumentsShowsToolPhaseSeparatelyFromToolExecutionAndApproval()
    {
        var             clock   = new ManualProgressClock();
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.TestTimeProvider = clock;
        page.IsSelected       = true;

        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.WaitingForResponse, 0));

        // 协议发出工具调用起始（先未知工具名，再已知 write_file）。
        clock.Advance(TimeSpan.FromSeconds(4));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 4_000,
                                              firstEventMs : 4_000, lastEventMs : 4_000, phaseStartedMs : 4_000,
                                              activeToolName : null));
        Assert.That(page.Status, Is.EqualTo("正在接收工具参数 · 请求已耗时 4 秒"));

        clock.Advance(TimeSpan.FromSeconds(1));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 5_000,
                                              firstEventMs : 4_000, lastEventMs : 5_000, phaseStartedMs : 4_000,
                                              activeToolName : "write_file"));
        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（write_file） · 已接收 1 秒 · 请求已耗时 5 秒"));

        // 参数持续逐步到达（每秒刷新 lastEventMs）。
        for (var step = 1; step <= 7; step++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var elapsed = (5 + step) * 1000L;
            page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, elapsed,
                                                  firstEventMs : 4_000, lastEventMs : elapsed, phaseStartedMs : 4_000,
                                                  activeToolName : "write_file"));
        }

        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（write_file） · 已接收 8 秒 · 请求已耗时 12 秒"));

        // 此时仅在接收工具参数，工具尚未执行，不得出现工具条目。
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                          .OfType<ToolActivityItemViewModel>(), Is.Empty);

        // 工具参数阶段突然静默 6 秒：切换为静默等待文案。
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（write_file） · 距上次收到数据 6 秒 · 请求已耗时 18 秒"));

        // 请求完成后进入工具执行阶段：严格切换为“工具执行中”并出现运行中工具条目。
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 18_000,
                                              firstEventMs : 4_000, lastEventMs : 12_000, phaseStartedMs : 4_000,
                                              activeToolName : "write_file", isFinished : true, outcome : "completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);

        page.ApplyLiveEvent(ToolStarted("run-1", "call-w1", "write_file", """{"path":"large-test.txt","content":"..."}"""));
        Assert.That(page.Status, Is.EqualTo("工具执行中"));
        var runningTool = page.Items.OfType<ProcessGroupItemViewModel>().Single()
                              .Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(runningTool.IsRunning, Is.True);
        Assert.That(runningTool.Name, Is.EqualTo("write_file"));
    }

    [Test]
    public async Task RetryIgnoresStaleRequestEventsAndSessionSwitchPausesAndResumesTimerCleanly()
    {
        var             clock   = new ManualProgressClock();
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.TestTimeProvider = clock;
        page.IsSelected       = true;

        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.WaitingForResponse, 0));
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 9 秒"));

        // 自动重试：第 1 次请求结束，第 2 次请求开始，计时从 0 重新开始。
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.WaitingForResponse, 9_000,
                                              isFinished : true, outcome : "failed"));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 2, ModelRequestPhase.WaitingForResponse, 0));
        Assert.That(page.Status, Is.EqualTo("等待模型响应"));

        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 4 秒"));

        // 迟到的旧请求 #1 事件与旧 Run 事件均不得覆盖当前请求 #2 状态。
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingText, 99_000,
                                              firstEventMs : 1_000, lastEventMs : 99_000));
        page.ApplyLiveEvent(ModelRequestEvent("run-old", 5, ModelRequestPhase.ReceivingTools, 50_000,
                                              firstEventMs : 1_000, lastEventMs : 50_000, activeToolName : "old_tool"));
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 4 秒"));

        // 切换会话：后台未选中会话释放计时器，不进行后台刷新；切回后立即同步真实耗时并恢复计时器。
        page.IsSelected = false;
        Assert.That(page.HasActiveModelRequestTimer, Is.False, "未选中会话不得保留活动计时器。");
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 4 秒"), "未选中期间不触发 UI 刷新。");

        page.IsSelected = true;
        Assert.That(page.HasActiveModelRequestTimer, Is.True);
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 14 秒"), "切回后立即反映完整已等待时长。");

        // 窗口关闭清理必须立即释放计时器。
        page.ClearModelRequestProgress();
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
    }

    [Test]
    public async Task CancelAndApprovalClearModelRequestTimerAndPreventOverwritingControlStatus()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               entered = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) => new ScriptedInterruptModel([
            StreamThenWait(entered, release)
        ]);

        var             clock   = new ManualProgressClock();
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.TestTimeProvider = clock;
        page.IsSelected       = true;

        page.Draft = "wait then cancel";
        await page.SendAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await page.FlushStreamingAsync();

        Assert.That(page.HasActiveModelRequestTimer, Is.True);
        clock.Advance(TimeSpan.FromSeconds(7));
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 7 秒"));

        // 用户取消：立即停止计时器并进入取消状态，后续时钟推进或迟到等待事件都不得覆盖。
        page.CancelCommand.Execute(null);
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.Status, Is.EqualTo("取消中，等待清理和保存"));
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.That(page.Status, Is.EqualTo("取消中，等待清理和保存"));

        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.Status, Is.EqualTo("Cancelled"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
    }

    [Test]
    public async Task ApprovalRequestClearsModelRequestTimerAndKeepsWaitingForApprovalDistinct()
    {
        var             clock   = new ManualProgressClock();
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.TestTimeProvider = clock;
        page.IsSelected       = true;

        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 5_000,
                                              firstEventMs : 1_000, lastEventMs : 5_000, phaseStartedMs : 2_000,
                                              activeToolName : "write_file"));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);
        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（write_file） · 已接收 3 秒 · 请求已耗时 5 秒"));

        var onApproval = typeof(SessionViewModel).GetMethod("OnApprovalAsync",
                                                            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var approval = new DesktopApproval("approval-1", "write_file", "write large-test.txt", "{}",
                                           ["large-test.txt"], "policy", PermissionLevel.Level2,
                                           [GrantScope.SingleOperation], "review");
        await (ValueTask)onApproval.Invoke(page, [approval])!;

        Assert.That(page.HasApproval, Is.True);
        Assert.That(page.HasActiveModelRequestTimer, Is.False, "等待审批时必须停止模型请求计时器。");
        Assert.That(page.Status, Is.EqualTo("等待审批"));
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.That(page.Status, Is.EqualTo("等待审批"), "审批等待期间时间推进不得覆盖为模型等待状态。");
    }

    [Test]
    public async Task DesktopEventSinkRedactsActiveToolNameAndNeverExposesRawArguments()
    {
        var events = new List<DesktopEvent>();
        var sink   = new DesktopEventSink(update =>
        {
            events.Add(update);
            return ValueTask.CompletedTask;
        }, new Dictionary<string, string> { ["k"] = "top-secret-token" }, false);

        await sink.PublishAsync(new HostEvent
        {
            Kind  = HostEventKind.ModelRequestActivity,
            RunId = "run-1",
            Payload = new ModelRequestProgress(1, false, 6_000)
            {
                Phase                        = ModelRequestPhase.ReceivingTools,
                FirstStreamEventMilliseconds = 1_000,
                LastStreamEventMilliseconds  = 6_000,
                PhaseStartedMilliseconds     = 2_000,
                ActiveToolName               = "mcp_top-secret-token_tool"
            }
        }, CancellationToken.None);

        var projected = events.Single();
        Assert.That(projected.Kind, Is.EqualTo("model-request"));
        Assert.That(projected.ModelRequest, Is.Not.Null);
        Assert.That(projected.ModelRequest!.Phase, Is.EqualTo(ModelRequestPhase.ReceivingTools));
        Assert.That(projected.ModelRequest.ActiveToolName, Is.EqualTo("mcp_[REDACTED]_tool"));
        Assert.That(projected.ModelRequest.ActiveToolName, Does.Not.Contain("top-secret-token"));
    }

    [Test]
    public async Task FastWriteFileEditFileAndApplyPatchAllEnterToolStartedAndSettleInPlaceWithoutDuplicates()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       ws      = new Workspace(fixture.First);
        var       tools   = new ITool[] { new WriteFileTool(ws), new EditFileTool(ws), new ApplyPatchTool(ws) };
        var       patch   = "--- a/large-test.txt\n+++ b/large-test.txt\n@@ -1,2 +1,2 @@\n-line-1-edited\n+line-1-patched\n line-2\n";
        var       client  = new ScriptedInterruptModel([
            // 第 1 次请求：先输出正文再集中返回 write_file（模拟真实故障的延迟后集中返回）。
            StreamEvents(
                new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted },
                new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "正在补写文件。" },
                new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallFunctionName = "write_file"
                },
                new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-write",
                    ToolCallFunctionName   = "write_file",
                    ToolCallArgumentsDelta = """{"path":"large-test.txt","content":"line-1\nline-2\n"}"""
                },
                new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }),
            // 第 2 次请求：edit_file
            StreamEvents(
                new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-edit",
                    ToolCallFunctionName   = "edit_file",
                    ToolCallArgumentsDelta = """{"path":"large-test.txt","target":"line-1","replacement":"line-1-edited"}"""
                },
                new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }),
            // 第 3 次请求：apply_patch
            StreamEvents(
                new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-patch",
                    ToolCallFunctionName   = "apply_patch",
                    ToolCallArgumentsDelta = new JsonObject { ["patch"] = patch }.ToJsonString()
                },
                new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }),
            // 第 4 次请求：最终答复
            StreamEvents(
                new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "三步写入与修改全部完成。" },
                new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);

        var               seenToolStarted = new List<string>();
        var               seenReceivingTools = new List<string?>();
        SessionViewModel? page = null;
        var               batcher = new StreamingEventBatcher(updates =>
        {
            foreach (var update in updates)
            {
                if (update is { Kind: "tool-started", ToolStart: { } start }) seenToolStarted.Add(start.ToolName);
                if (update is { Kind: "model-request", ModelRequest: { Phase: ModelRequestPhase.ReceivingTools, IsFinished: false } req })
                    seenReceivingTools.Add(req.ActiveToolName);
                page!.ApplyLiveEvent(update);
            }

            return ValueTask.CompletedTask;
        });
        var sink = new DesktopEventSink(update => batcher.PublishAsync(update), new Dictionary<string, string>(), false);
        await using var manager = new DesktopSessionManager();
        var             session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.First, Fixture.Identity);
        var             options = new AgentOptions
        {
            Model = "offline", MaxAgentSteps = 8, DefaultToolTimeoutSeconds = 10,
            Context = new ContextOptions()
        };
        var writer = new SessionStoreWriter(fixture.Store, session.Id);
        using var host = new ChatSessionHost(session, new ConversationContext(new ContextOptions()), options, client,
                                             new ToolRegistry(tools), "offline test prompt", events : sink,
                                             sessionWriter : writer);
        var approvals = new DesktopApprovalProvider(_ => ValueTask.CompletedTask, text => text);
        var runtime   = new DesktopSession(host, approvals);
        page = new SessionViewModel(manager, fixture.Factory, fixture.First, session.Id, fixture.Store,
                                    dispatch : action =>
                                    {
                                        action();
                                        return ValueTask.CompletedTask;
                                    });
        typeof(SessionViewModel).GetField("_runtime", BindingFlags.Instance | BindingFlags.NonPublic)!
                                .SetValue(page, runtime);

        page.Draft = "write, edit, and patch large-test.txt";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));

        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       ws      = new Workspace(fixture.First);
        var       tools   = new ITool[] { new WriteFileTool(ws), new EditFileTool(ws) };

        var switched1      = Signal();
        var release1       = Signal();
        var req2Waiting    = Signal();
        var releaseReq2    = Signal();
        var switchedCancel = Signal();
        var neverRelease   = Signal();

        var client = new DeferredFlushDesktopModel(clock, switched1, release1, req2Waiting, releaseReq2,
                                                   switchedCancel, neverRelease);
        await using var harness = CreateFullChainHarness(fixture, client, tools, clock);
        var             page    = harness.Page;
        page.IsSelected = true;

        // 1. 第一轮：t=0 write_file，t=0.2s 切到 edit_file，随后不再发任何流事件。
        page.Draft = "switch tools then stay silent";
        await page.SendAsync();
        await switched1.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        // t=0.2s 刚被限频，当前仍显示 write_file。
        Assert.That(page.Status, Does.StartWith("正在接收工具参数（write_file）"));

        // 不发任何额外流事件，仅推进可控时钟 1 秒（t=0.2s -> t=1.2s）：Desktop 必须自动切换为 edit_file！
        clock.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => page.Status.StartsWith("正在接收工具参数（edit_file，第 2 个调用）", StringComparison.Ordinal));
        Assert.That(page.Status, Does.Not.Contain("write_file"));
        Assert.That(page.Status, Does.Not.Contain("距上次收到数据"));

        // 推进 4 秒到 t=5.2s（1Hz 界面定时器在 t=5.0s 刷新，距最后一次真实数据 t=0.2s 仅 4.8s < 5s，不得提前误报静默）。
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.That(page.Status, Does.Not.Contain("距上次收到数据"),
                    "t=5.0s 距最后一次真实数据 t=0.2s 不足 5 秒，不得按 t=0.0s 提前误报静默。");

        // 再推进 1 秒到 t=6.2s（t=6.0s 刷新时距 t=0.2s 为 5.8s -> 5 秒）：显示 edit_file 且静默 5 秒！
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（edit_file，第 2 个调用） · 距上次收到数据 5 秒 · 请求已耗时 6 秒"));

        // 放行请求 1，立刻进入同一 Run 的请求 2（等待首包）：验证无迟到补发污染请求 2。
        release1.TrySetResult();
        await req2Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        Assert.That(page.Status, Does.StartWith("等待模型响应"));

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 2 秒"), "请求 1 的状态不得污染请求 2。");

        releaseReq2.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        await harness.Batcher.FlushAsync();
        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(clock.ActiveTimerCount, Is.Zero, "第一轮结束后不得残留任何计时器。");

        // 2. 第二轮：t=0.2s 切换工具后（仍在补发等待窗口内）立刻取消，确认无迟到补发与计时器泄漏。
        page.Draft = "switch tools then cancel immediately";
        await page.SendAsync();
        await switchedCancel.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        clock.Advance(TimeSpan.FromMilliseconds(300));
        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Cancelled"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(clock.ActiveTimerCount, Is.Zero, "取消后所有请求与界面计时器必须完全释放。");

        // 再推进时钟验证绝无迟到补发把状态改回工具参数接收。
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That(page.Status, Is.EqualTo("Cancelled"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutSeconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                Assert.Fail("Timed out waiting for expected desktop state transition.");
            await Task.Delay(10);
        }
    }

    private static MicrosoftAiChatClient CreateRealSdkClient(HttpClient http, ChatApiKind api)
    {
        var transport = new HttpClientPipelineTransport(http);
        var endpoint  = new Uri("https://replay.invalid/v1");
        var key       = new ApiKeyCredential("offline-test-key");
        if (api == ChatApiKind.ChatCompletions)
            return new MicrosoftAiChatClient(new ChatClient("mock-model", key, new OpenAIClientOptions
            {
                Endpoint    = endpoint,
                Transport   = transport,
                RetryPolicy = new ClientRetryPolicy(0)
            }).AsIChatClient(), api);

#pragma warning disable OPENAI001
        var options = new ResponsesClientOptions
        {
            Endpoint    = endpoint,
            Transport   = transport,
            RetryPolicy = new ClientRetryPolicy(0)
        };
        return new MicrosoftAiChatClient(new ResponsesClient(key, options).AsIChatClient("mock-model"), api);
#pragma warning restore OPENAI001
    }

    private static FullChainHarness CreateFullChainHarness(
        Fixture fixture, IChatCompletionClient client, IReadOnlyList<ITool> tools, ManualProgressClock clock,
        ConversationContext? context = null, ContextOptions? contextOptions = null, bool includeReasoning = false,
        Action<DesktopEvent>? onEvent = null, Action? onDispatch = null)
    {
        SessionViewModel? page = null;
        ValueTask Dispatch(Action action)
        {
            onDispatch?.Invoke();
            action();
            return ValueTask.CompletedTask;
        }
        var batcher = new StreamingEventBatcher(updates => Dispatch(() =>
        {
            foreach (var update in updates)
            {
                onEvent?.Invoke(update);
                page!.ApplyLiveEvent(update);
            }
        }));
        var sink    = new DesktopEventSink(update => batcher.PublishAsync(update), new Dictionary<string, string>(), includeReasoning);
        var manager = new DesktopSessionManager();
        var session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.First, Fixture.Identity);
        var effectiveContextOptions = contextOptions ?? new ContextOptions();
        var options = new AgentOptions
        {
            Model                     = Fixture.Identity.ModelId,
            MaxAgentSteps             = 8,
            DefaultToolTimeoutSeconds = 15,
            Context                   = effectiveContextOptions
        };
        var writer = new SessionStoreWriter(fixture.Store, session.Id);
        var host = new ChatSessionHost(session, context ?? new ConversationContext(effectiveContextOptions), options,
                                       client, new ToolRegistry(tools), "offline test prompt", events : sink,
                                       sessionWriter : writer)
        {
            ModelRequestTimeProvider = clock
        };
        var approvals = new DesktopApprovalProvider(_ => ValueTask.CompletedTask, text => text);
        var runtime   = new DesktopSession(host, approvals);
        page = new SessionViewModel(manager, fixture.Factory, fixture.First, session.Id, fixture.Store,
                                    dispatch : Dispatch)
        {
            TestTimeProvider = clock
        };
        typeof(SessionViewModel).GetField("_runtime", BindingFlags.Instance | BindingFlags.NonPublic)!
                                .SetValue(page, runtime);
        return new FullChainHarness(manager, host, batcher, page);
    }

    private sealed class FullChainHarness(
        DesktopSessionManager manager, ChatSessionHost host, StreamingEventBatcher batcher, SessionViewModel page)
        : IAsyncDisposable
    {
        public StreamingEventBatcher Batcher => batcher;
        public SessionViewModel      Page    => page;

        public async ValueTask DisposeAsync()
        {
            if (page.IsRunning)
            {
                page.CancelCommand.Execute(null);
                try { await page.Completion.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch { /* 清理阶段忽略原运行异常。 */ }
            }
            page.ClearModelRequestProgress();
            host.Dispose();
            await manager.DisposeAsync();
        }
    }

    private sealed class GatedSseReplayHandler(params GatedSseStream[] streams) : HttpMessageHandler
    {
        private readonly Lock _lock = new();
        private readonly List<TaskCompletionSource> _requestSignals =
            Enumerable.Range(0, streams.Length)
                      .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                      .ToList();
        private int _index;



                clock.Advance(TimeSpan.FromSeconds(1));
                yield return new ChatStreamEvent
                {
                    Kind         = ChatStreamEventKind.ContentDelta,
                    ContentDelta = "run-B body"
                };
                textGate.TrySetResult();
                await allowTool.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                clock.Advance(TimeSpan.FromSeconds(1));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 0,
                    ToolCallId           = "call-b1",
                    ToolCallFunctionName = "write_file"
                };
                toolGate.TrySetResult();
                await allowFinish.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-b1",
                    ToolCallFunctionName   = "write_file",
                    ToolCallArgumentsDelta = """{"path":"runb.txt","content":"ok"}"""
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "run-B final" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class PacedDesktopSdkClient(
        IChatCompletionClient inner, ManualProgressClock clock, int stallAfterToolActivities, TimeSpan step,
        TaskCompletionSource stalled, TaskCompletionSource resume, TaskCompletionSource resumedAck,
        TaskCompletionSource allowEnd) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var isFirst        = _calls++ == 0;
            var toolActivities = 0;
            var didStall       = false;
            var didResumeAck   = false;
            await foreach (var evt in inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false))
            {
                if (isFirst && evt.Kind == ChatStreamEventKind.ToolCallActivity)
                {
                    if (didStall && !didResumeAck)
                    {
                        didResumeAck = true;
                        clock.Advance(TimeSpan.FromMilliseconds(500));
                        yield return evt;
                        resumedAck.TrySetResult();
                        await allowEnd.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    clock.Advance(step);
                    toolActivities++;
                    yield return evt;
                    if (!didStall && toolActivities >= stallAfterToolActivities)
                    {
                        didStall = true;
                        stalled.TrySetResult();
                        await resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                yield return evt;
            }
        }
    }

    private static DesktopEvent ModelRequestEvent(
        string runId, int requestNumber, ModelRequestPhase phase, long elapsedMs,
        long? firstEventMs = null, long? lastEventMs = null, long? phaseStartedMs = null,
        string? activeToolName = null, bool summaryRequest = false, bool isFinished = false, string? outcome = null) =>
        new("model-request", runId)
        {
            ModelRequest = new DesktopModelRequestState(requestNumber, summaryRequest, phase, elapsedMs,
                                                        firstEventMs, lastEventMs, phaseStartedMs, activeToolName,
                                                        isFinished, outcome)
        };

    private sealed class ManualProgressClock : TimeProvider
    {
        private readonly Lock         _lock   = new();
        private readonly List<Entry>  _timers = [];
        private          DateTimeOffset _now  = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public int ActiveTimerCount
        {
            get
            {
                lock (_lock) return _timers.Count;
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
}
