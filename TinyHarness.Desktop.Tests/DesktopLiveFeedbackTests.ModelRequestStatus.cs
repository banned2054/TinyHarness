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
using TinyHarness.Core.Models.Tools;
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
    [Test]
    public async Task AnonymousPreviewIsNotRenamedByOrdinaryActivity()
    {
        await using var manager = new DesktopSessionManager();
        var page = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        var first = ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 0);
        page.ApplyLiveEvent(first with { ModelRequest = first.ModelRequest! with { ToolPreview = (0, null, null) } });
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 1000, activeToolName: "second"));
        var row = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                      .OfType<ToolActivityItemViewModel>().Single();
        Assert.That(row.Name, Is.EqualTo("工具调用"));
        page.ApplyLiveEvent(first with { ModelRequest = first.ModelRequest! with { ToolPreview = (0, null, "first") } });
        Assert.That(row.Name, Is.EqualTo("first"));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 2000, activeToolName: "second"));
        Assert.That(row.Name, Is.EqualTo("first"));
        page.ApplyLiveEvent(first with { ModelRequest = first.ModelRequest! with { ToolPreview = (0, "call-1", "first") } });
        Assert.That(row.Name, Is.EqualTo("first"));
    }

    [Test]
    public async Task SameNameApprovalUpdatesOnlyMatchingCallAndReturnsToWaiting()
    {
        await using var manager = new DesktopSessionManager();
        var page = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        var activity = ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 0);
        page.ApplyLiveEvent(activity with { ModelRequest = activity.ModelRequest! with { ToolPreview = (0, "a", "write_file") } });
        page.ApplyLiveEvent(new DesktopEvent("tool-preview", "run-1")
        {
            ModelRequest = activity.ModelRequest! with { ToolPreview = (1, "b", "write_file") }
        });
        var rows = page.Items.OfType<ProcessGroupItemViewModel>().Single().Items.OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(rows.Select(row => row.StatusText), Is.EqualTo(new[] { "正在接收参数", "正在接收参数" }));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 1,
                                              isFinished: true, outcome: "completed"));
        Assert.That(rows.Select(row => row.StatusText), Is.EqualTo(new[] { "等待执行", "等待执行" }));

        var onApproval = typeof(SessionViewModel).GetMethod("OnApprovalAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var provider = new DesktopApprovalProvider(approval => (ValueTask)onApproval.Invoke(page, [approval])!, text => text);
        var preparation = new ToolPreparation
        {
            ToolName = "write_file", CallId = "b", Arguments = new JsonObject(), Capability = "file.write",
            Summary = "write", TargetPaths = []
        };
        var pending = provider.PromptAsync(new ApprovalRequest(preparation, PermissionLevel.Level2,
                                                               [GrantScope.SingleOperation], null, null), CancellationToken.None);
        Assert.That(rows.Select(row => row.StatusText), Is.EqualTo(new[] { "等待执行", "等待审批" }));
        Assert.That(page.Status, Is.EqualTo("等待审批"));
        var approvalId = page.ApprovalId;
        Assert.That(provider.Respond(approvalId!, ApprovalResolution.Granted(GrantScope.SingleOperation)), Is.True);
        await pending;
        Assert.That(rows.Select(row => row.StatusText), Is.EqualTo(new[] { "等待执行", "等待执行" }));
        page.ApplyLiveEvent(ToolStarted("run-1", "b", "write_file", "{}"));
        Assert.That(rows[0].StatusText, Is.EqualTo("等待执行"));
        Assert.That(rows[1].IsRunning, Is.True);
        Assert.That(rows[1].StatusText, Is.EqualTo("运行中…"));
    }

    [Test]
    public async Task PreviewOverflowDoesNotCarryIntoNextRequestAfterAllRowsAreTaken()
    {
        await using var manager = new DesktopSessionManager();
        var page = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        var activity = ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 0);
        for (var i = 0; i < 64; i++)
        {
            var state = activity.ModelRequest! with { ToolPreview = (i, $"call-{i}", "write_file") };
            page.ApplyLiveEvent(i == 0 ? activity with { ModelRequest = state }
                                      : new DesktopEvent("tool-preview", "run-1") { ModelRequest = state });
        }
        page.ApplyLiveEvent(new DesktopEvent("tool-preview", "run-1")
        {
            ModelRequest = activity.ModelRequest! with { ToolPreview = (-1, null, null) }
        });
        Assert.That(page.Status, Does.Contain("仅展示前 64 个工具预览"));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 1,
                                              isFinished: true, outcome: "completed"));
        for (var i = 0; i < 64; i++)
            page.ApplyLiveEvent(ToolStarted("run-1", $"call-{i}", "write_file", "{}"));
        var next = ModelRequestEvent("run-1", 2, ModelRequestPhase.ReceivingTools, 0);
        page.ApplyLiveEvent(next with { ModelRequest = next.ModelRequest! with { ToolPreview = (0, "next", "write_file") } });
        Assert.That(page.Status, Does.Not.Contain("仅展示前 64 个工具预览"));
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                        .OfType<ToolActivityItemViewModel>().Count(row => row.IsReceivingArguments), Is.EqualTo(1));
    }

    [Test]
    public async Task FailedModelRequestInterruptsUnexecutedPreviews()
    {
        await using var manager = new DesktopSessionManager();
        var page = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        var activity = ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 0);
        page.ApplyLiveEvent(activity with { ModelRequest = activity.ModelRequest! with { ToolPreview = (0, "a", "write_file") } });
        var row = page.Items.OfType<ProcessGroupItemViewModel>().Single().Items.OfType<ToolActivityItemViewModel>().Single();
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 1,
                                              isFinished: true, outcome: "cancelled"));
        Assert.That(row.StatusText, Is.EqualTo("已中断"));
    }

    [Test]
    public async Task CancelDuringApprovalDoesNotRestoreRunningStatusAndInterruptsPendingRow()
    {
        await using var manager = new DesktopSessionManager();
        var page = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        var activity = ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 0);
        page.ApplyLiveEvent(activity with { ModelRequest = activity.ModelRequest! with { ToolPreview = (0, "a", "write_file") } });
        var row = page.Items.OfType<ProcessGroupItemViewModel>().Single().Items.OfType<ToolActivityItemViewModel>().Single();
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 1,
                                              isFinished: true, outcome: "completed"));
        var onApproval = typeof(SessionViewModel).GetMethod("OnApprovalAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var provider = new DesktopApprovalProvider(approval => (ValueTask)onApproval.Invoke(page, [approval])!, text => text);
        var preparation = new ToolPreparation
        {
            ToolName = "write_file", CallId = "a", Arguments = new JsonObject(), Capability = "file.write",
            Summary = "write", TargetPaths = []
        };
        using var cancellation = new CancellationTokenSource();
        var pending = provider.PromptAsync(new ApprovalRequest(preparation, PermissionLevel.Level2,
                                                               [GrantScope.SingleOperation], null, null), cancellation.Token);
        Assert.That(row.StatusText, Is.EqualTo("等待审批"));
        typeof(SessionViewModel).GetField("_cancelRequestedForActiveRun", BindingFlags.Instance | BindingFlags.NonPublic)!
                                .SetValue(page, true);
        await cancellation.CancelAsync();
        Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(page.Status, Is.Not.EqualTo("运行中"));
        typeof(SessionViewModel).GetMethod("SettleAbandonedRunningTools", BindingFlags.Instance | BindingFlags.NonPublic)!
                                .Invoke(page, null);
        Assert.That(row.StatusText, Is.EqualTo("已中断"));
    }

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

        // 只展示参数接收状态，尚未执行。
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                          .OfType<ToolActivityItemViewModel>().Single().StatusText, Is.EqualTo("正在接收参数"));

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
        var writer = await DesktopSessionHistory.WriterAsync(fixture.Store, session.Id);
        using var host = new ChatSessionHost(session, new ConversationContext(new ContextOptions()), options, client,
                                             new ToolRegistry(tools), "offline test prompt", events : sink,
                                       permissions : new TinyHarness.Core.Services.Permissions.PermissionEngine(fixture.First),
                                       approver : new AutoApproveProvider(),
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
        await batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(seenReceivingTools, Does.Contain("write_file"));
        Assert.That(seenToolStarted, Is.EqualTo(new[] { "write_file", "edit_file", "apply_patch" }),
                    "write_file、edit_file、apply_patch 均必须经过通用 ToolStarted 路径。");

        var settledTools = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                               .OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(settledTools.Select(t => t.Name), Is.EqualTo(new[] { "write_file", "edit_file", "apply_patch" }),
                    "每个工具原地落定为一条记录，不重复生成工具条目。");
        Assert.That(settledTools.All(t => t.IsSucceeded && !t.IsRunning), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(fixture.First, "large-test.txt")), Is.EqualTo("line-1-patched\nline-2\n"));
    }

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task DirectStreamingToolArgumentsWithoutLeadingTextEndsWaitingHintAndExecutesThroughFullSdkChain(
        ChatApiKind api)
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       ws      = new Workspace(fixture.First);
        var       tools   = new ITool[] { new WriteFileTool(ws) };

        var firstTurn = new GatedSseStream();
        var secondTurn = new GatedSseStream();
        using var handler = new GatedSseReplayHandler(firstTurn, secondTurn);
        using var http    = new HttpClient(handler);
        using var client  = CreateRealSdkClient(http, api);

        await using var harness = await CreateFullChainHarnessAsync(fixture, client, tools, clock);
        var page = harness.Page;
        page.IsSelected = true;

        page.Draft = "write 500 lines directly without preamble";
        await page.SendAsync();
        await handler.WaitForRequestAsync(1);
        await harness.Batcher.FlushAsync();

        Assert.That(page.IsAwaitingResponse, Is.True);
        Assert.That(page.ShowWaitingText, Is.True, "用户历史落盘后、尚未收到有效响应前显示等待提示。");
        Assert.That(page.Status, Is.EqualTo("等待模型响应"));

        // 1. 纯协议响应头/角色帧（无正文、无工具活动）：不得提前清除首发等待提示。
        clock.Advance(TimeSpan.FromSeconds(2));
        if (api == ChatApiKind.ChatCompletions)
        {
            firstTurn.Write("data: {\"id\":\"cmpl-direct\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"\"},\"finish_reason\":null}]}\n\n");
        }
        else
        {
            firstTurn.Write("event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_direct\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n");
        }

        await WaitUntilAsync(() => page.Status == "模型响应中 · 请求已耗时 2 秒");
        Assert.That(page.IsAwaitingResponse, Is.True, "纯协议响应不得提前清除时间线等待提示。");
        Assert.That(page.ShowWaitingText, Is.True);
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                          .OfType<ToolActivityItemViewModel>(), Is.Empty);

        // 2. 无前置正文，直接开始长时间流式生成 write_file 参数（持续 35 秒）。
        clock.Advance(TimeSpan.FromSeconds(1));
        if (api == ChatApiKind.ChatCompletions)
        {
            firstTurn.Write("data: {\"id\":\"cmpl-direct\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_w1\",\"type\":\"function\",\"function\":{\"name\":\"write_file\",\"arguments\":\"{\\\"path\\\":\\\"direct.txt\\\",\"}}]},\"finish_reason\":null}]}\n\n");
        }
        else
        {
            firstTurn.Write("event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_w1\",\"name\":\"write_file\",\"arguments\":\"\"}}\n\n");
            firstTurn.Write("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_1\",\"output_index\":0,\"delta\":\"{\\\"path\\\":\\\"direct.txt\\\",\"}\n\n");
        }

        await WaitUntilAsync(() => page.Status.StartsWith("正在接收工具参数（write_file）", StringComparison.Ordinal));
        Assert.That(page.IsAwaitingResponse, Is.False, "确认收到真实工具调用活动后必须结束首发等待提示。");
        Assert.That(page.ShowWaitingText, Is.False, "底栏已显示正在接收工具参数时，时间线尾部不得同时显示正在等待响应。");
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                          .OfType<ToolActivityItemViewModel>().Single().StatusText, Is.EqualTo("正在接收参数"));

        // 持续 35 秒参数流式到达（每 1 秒一段，模拟大文件写入参数生成）。
        var contentBuilder = new StringBuilder();
        for (var sec = 1; sec <= 35; sec++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var piece = sec == 1 ? "\\\"content\\\":\\\"line1\\\\n" : $"line{sec}\\\\n";
            contentBuilder.Append($"line{sec}\n");
            if (api == ChatApiKind.ChatCompletions)
            {
                firstTurn.Write($"data: {{\"id\":\"cmpl-direct\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":0,\"function\":{{\"arguments\":\"{piece}\"}}}}]}},\"finish_reason\":null}}]}}\n\n");
            }
            else
            {
                firstTurn.Write($"event: response.function_call_arguments.delta\ndata: {{\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_1\",\"output_index\":0,\"delta\":\"{piece}\"}}\n\n");
            }

            if (sec == 35)
                await WaitUntilAsync(() => page.Status.Contains("已接收 35 秒", StringComparison.Ordinal));
        }

        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（write_file） · 已接收 35 秒 · 请求已耗时 38 秒"));
        Assert.That(page.IsAwaitingResponse, Is.False);
        Assert.That(page.ShowWaitingText, Is.False);
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                          .OfType<ToolActivityItemViewModel>().Single().StatusText, Is.EqualTo("正在接收参数"));

        // 3. 结束工具参数流，模型请求完成 -> 实际执行 write_file 并落定。
        var fullArgs = new JsonObject
        {
            ["path"]    = "direct.txt",
            ["content"] = contentBuilder.ToString()
        }.ToJsonString();
        if (api == ChatApiKind.ChatCompletions)
        {
            firstTurn.Write("data: {\"id\":\"cmpl-direct\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"}\"}}]},\"finish_reason\":null}]}\n\n");
            firstTurn.Write("data: {\"id\":\"cmpl-direct\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n");
            firstTurn.Write("data: [DONE]\n\n");
        }
        else
        {
            var escapedFullArgs = System.Text.Json.JsonSerializer.Serialize(fullArgs);
            firstTurn.Write("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_1\",\"output_index\":0,\"delta\":\"\\\"}\"}\n\n");
            firstTurn.Write($"event: response.function_call_arguments.done\ndata: {{\"type\":\"response.function_call_arguments.done\",\"item_id\":\"fc_1\",\"output_index\":0,\"arguments\":{escapedFullArgs}}}\n\n");
            firstTurn.Write($"event: response.output_item.done\ndata: {{\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_w1\",\"name\":\"write_file\",\"arguments\":{escapedFullArgs}}}}}\n\n");
            firstTurn.Write($"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"resp_direct\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[{{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_w1\",\"name\":\"write_file\",\"arguments\":{escapedFullArgs}}}]}}}}\n\n");
        }
        firstTurn.Complete();

        await handler.WaitForRequestAsync(2);
        if (api == ChatApiKind.ChatCompletions)
        {
            secondTurn.Write("data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000001,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"已写入 direct.txt。\"},\"finish_reason\":null}]}\n\n");
            secondTurn.Write("data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000001,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");
            secondTurn.Write("data: [DONE]\n\n");
        }
        else
        {
            secondTurn.Write("event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_2\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n");
            secondTurn.Write("event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_2\",\"output_index\":0,\"content_index\":0,\"delta\":\"已写入 direct.txt。\"}\n\n");
            secondTurn.Write("event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_2\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[]}}\n\n");
        }
        secondTurn.Complete();

        await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.IsAwaitingResponse, Is.False);
        Assert.That(page.ShowWaitingText, Is.False);
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        var settledTool = page.Items.OfType<ProcessGroupItemViewModel>().Single()
                              .Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(settledTool.Name, Is.EqualTo("write_file"));
        Assert.That(settledTool.IsSucceeded && !settledTool.IsRunning, Is.True);
        Assert.That(File.ReadAllText(Path.Combine(fixture.First, "direct.txt")), Is.EqualTo(contentBuilder.ToString()));
    }

    [Test]
    public async Task LeadingTextThenLargeToolArgumentsAndCancelMidArgumentsNeverStartsWriteFileThroughFullSdkChain()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       ws      = new Workspace(fixture.First);
        var       tools   = new ITool[] { new WriteFileTool(ws) };

        var gatedStream = new GatedSseStream();
        using var handler = new GatedSseReplayHandler(gatedStream);
        using var http    = new HttpClient(handler);
        using var client  = CreateRealSdkClient(http, ChatApiKind.Responses);

        await using var harness = await CreateFullChainHarnessAsync(fixture, client, tools, clock);
        var page = harness.Page;
        page.IsSelected = true;

        page.Draft = "explain briefly then write large-cancel.txt";
        await page.SendAsync();
        await handler.WaitForRequestAsync(1);

        // 先输出少量前置正文（t = 2s）。
        clock.Advance(TimeSpan.FromSeconds(2));
        gatedStream.Write("event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_c1\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n");
        gatedStream.Write("event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":\"准备写入文件。\"}\n\n");
        await WaitUntilAsync(() => page.Status.StartsWith("正在接收回复", StringComparison.Ordinal) &&
                                   !page.IsAwaitingResponse);
        Assert.That(page.IsAwaitingResponse, Is.False);

        // 随后开始生成大段 write_file 工具参数（t = 5s .. 11s）。
        clock.Advance(TimeSpan.FromSeconds(3));
        gatedStream.Write("event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":1,\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_c1\",\"name\":\"write_file\",\"arguments\":\"\"}}\n\n");
        gatedStream.Write("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_1\",\"output_index\":1,\"delta\":\"{\\\"path\\\":\\\"large-cancel.txt\\\",\"}\n\n");
        await WaitUntilAsync(() => page.Status.StartsWith("正在接收工具参数（write_file）", StringComparison.Ordinal));

        for (var sec = 1; sec <= 6; sec++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            gatedStream.Write($"event: response.function_call_arguments.delta\ndata: {{\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_1\",\"output_index\":1,\"delta\":\"\\\"chunk{sec}\\\":\\\"data\\\",\" }}\n\n");
        }

        await WaitUntilAsync(() => page.Status == "正在接收工具参数（write_file） · 已接收 6 秒 · 请求已耗时 11 秒");
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                          .OfType<ToolActivityItemViewModel>().Single().StatusText, Is.EqualTo("正在接收参数"));

        // 参数生成中途用户取消：立即停表，确认未启动任何文件写入。
        page.CancelCommand.Execute(null);
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.Status, Is.EqualTo("取消中，等待清理和保存"));

        await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Cancelled"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(File.Exists(Path.Combine(fixture.First, "large-cancel.txt")), Is.False,
                    "工具参数生成阶段取消时不得写入磁盘文件。");
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                          .OfType<ToolActivityItemViewModel>().Single().StatusText, Is.EqualTo("已中断"));
    }

    [Test]
    public async Task ProtocolFramingHiddenReasoningAndCompactionKeepAwaitingResponseUntilEffectiveResponse()
    {
        var             clock   = new ManualProgressClock();
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.TestTimeProvider = clock;
        page.IsSelected       = true;

        // 模拟发送已确认、进入等待响应状态。
        typeof(SessionViewModel).GetProperty(nameof(SessionViewModel.IsAwaitingResponse))!
                                .SetValue(page, true);
        Assert.That(page.IsAwaitingResponse, Is.True);
        Assert.That(page.ShowWaitingText, Is.True);

        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        // 1. 摘要请求（包括摘要接收正文／思考／工具）不得提前结束首发等待提示。
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.WaitingForResponse, 0,
                                              summaryRequest : true));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingText, 2_000,
                                              firstEventMs : 1_000, lastEventMs : 2_000, phaseStartedMs : 1_000,
                                              summaryRequest : true));
        Assert.That(page.IsAwaitingResponse && page.ShowWaitingText, Is.True, "摘要压缩不得结束首发等待提示。");
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingText, 3_000,
                                              summaryRequest : true, isFinished : true, outcome : "completed"));
        Assert.That(page.IsAwaitingResponse && page.ShowWaitingText, Is.True);

        // 2. 纯协议响应与隐藏思考（无可见 reasoning 事件）均不提前结束等待提示。
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 2, ModelRequestPhase.WaitingForResponse, 0));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 2, ModelRequestPhase.ReceivingResponse, 1_000,
                                              firstEventMs : 1_000, lastEventMs : 1_000, phaseStartedMs : 1_000));
        Assert.That(page.IsAwaitingResponse && page.ShowWaitingText, Is.True, "纯协议响应不得提前结束等待提示。");

        page.ApplyLiveEvent(ModelRequestEvent("run-1", 2, ModelRequestPhase.ReceivingReasoning, 2_000,
                                              firstEventMs : 1_000, lastEventMs : 2_000, phaseStartedMs : 2_000));
        Assert.That(page.IsAwaitingResponse && page.ShowWaitingText, Is.True, "隐藏思考在未展示到时间线前不结束等待提示。");

        // 3. 真实工具调用活动（非摘要）立即结束首发等待提示，且不创建虚假工具行。
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 2, ModelRequestPhase.ReceivingTools, 3_000,
                                              firstEventMs : 1_000, lastEventMs : 3_000, phaseStartedMs : 3_000,
                                              activeToolName : "write_file"));
        Assert.That(page.IsAwaitingResponse, Is.False);
        Assert.That(page.ShowWaitingText, Is.False);
        Assert.That(page.Status, Does.StartWith("正在接收工具参数（write_file）"));
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                          .OfType<ToolActivityItemViewModel>().Single().StatusText, Is.EqualTo("正在接收参数"));
    }

    [Test]
    public async Task CompactionStreamingTextStaysActiveThenDetectsRealSilenceThroughFullChain()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       stalled = Signal();
        var       resume  = Signal();

        var contextOptions = new ContextOptions
        {
            ContextWindowTokens = 5_000, ReservedOutputTokens = 30, CompactionThresholdTokens = 600
        };
        var context = new ConversationContext(contextOptions);
        context.Append(CoreChatMessage.System("offline test prompt"));
        context.Append(CoreChatMessage.User("original prompt"));
        for (var index = 0; index < 5; index++)
        {
            context.Append(CoreChatMessage.Assistant("", [new ChatToolCall("old" + index, "probe", "{}")]));
            context.Append(CoreChatMessage.Tool("probe", "old" + index, new string('x', 1_000)));
        }

        var client = new CompactionDesktopModel(clock, stalled, resume);
        await using var harness = await CreateFullChainHarnessAsync(fixture, client, [], clock, context, contextOptions);
        var page = harness.Page;
        page.IsSelected = true;

        page.Draft = "continue after compaction";
        await page.SendAsync();
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        // 摘要连续输出 8 秒：必须保持“正在压缩上下文 · 请求已耗时 8 秒”，绝不误报静默，且不泄露摘要正文。
        Assert.That(page.Status, Is.EqualTo("正在压缩上下文 · 请求已耗时 8 秒"));
        Assert.That(page.Status, Does.Not.Contain("距上次收到数据"));
        Assert.That(page.IsAwaitingResponse, Is.True, "压缩期间尚未产出主回复，保持等待响应。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(m => m.Content.Contains("Goal:", StringComparison.Ordinal)),
                    Is.False, "摘要正文不得进入对话时间线。");

        // 随后真正停止接收数据 6 秒：准确切换为静默等待。
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.That(page.Status, Is.EqualTo("正在压缩上下文 · 距上次收到数据 6 秒 · 请求已耗时 14 秒"));

        // 恢复接收摘要并完成本轮。
        resume.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Last().Content, Is.EqualTo("compaction done reply"));
    }

    [Test]
    public async Task NonTerminalUiShowErrorPreservesActiveModelRequestProgressAndTimer()
    {
        var             clock   = new ManualProgressClock();
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.TestTimeProvider = clock;
        page.IsSelected       = true;

        // 空闲态调用 ShowError：仍按原有行为展示错误并置为“操作失败”。
        page.ShowError(new InvalidOperationException("idle error"));
        Assert.That(page.Notice, Is.EqualTo("idle error"));
        Assert.That(page.Status, Is.EqualTo("操作失败"));

        // 模型请求进行中发生无关 UI 错误（如复制历史回复、读取图片或剪贴板失败）：
        // 必须保留错误提示，但不得清除活动模型请求、停止计时器或把进度覆盖为“操作失败”。
        page.ApplyLiveEvent(new DesktopEvent("state", "run-1", "运行中"));
        page.ApplyLiveEvent(ModelRequestEvent("run-1", 1, ModelRequestPhase.ReceivingTools, 3_000,
                                              firstEventMs : 1_000, lastEventMs : 3_000, phaseStartedMs : 2_000,
                                              activeToolName : "write_file"));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);
        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（write_file） · 已接收 1 秒 · 请求已耗时 3 秒"));

        page.ShowError(new IOException("clipboard access denied"));
        Assert.That(page.Notice, Is.EqualTo("clipboard access denied"));
        Assert.That(page.HasActiveModelRequestTimer, Is.True, "无关界面错误不得释放模型请求计时器。");
        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（write_file） · 已接收 1 秒 · 请求已耗时 3 秒"));

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（write_file） · 已接收 3 秒 · 请求已耗时 5 秒"));

        // 后续普通正文增量仍能正常更新进度。
        page.ApplyLiveEvent(new DesktopEvent("text", "run-1", "continuing text"));
        Assert.That(page.Status, Is.EqualTo("正在接收回复 · 请求已耗时 5 秒"));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);
    }

    [Test]
    public async Task EmptyResponseRetryAndLateFinishedRequestOrPriorRunEventsStayIsolated()
    {
        // Part A: 真实 AgentLoop 空响应重试（请求 #1 空响应 -> 请求 #2 正常返回）与计时隔离。
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       client  = new ScriptedInterruptModel([
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }),
            StreamEvents(new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "retried answer" },
                         new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" })
        ]);
        await using var harness = await CreateFullChainHarnessAsync(fixture, client, [], clock);
        var             page    = harness.Page;
        page.IsSelected = true;

        page.Draft = "trigger empty retry";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Last().Content, Is.EqualTo("retried answer"));

        // 已结束的上一 Run 迟到事件不得复活活动 Run、改写终态或重启计时器。
        var finishedRunId = page.Items.OfType<ProcessGroupItemViewModel>().Last().RunId;
        page.ApplyLiveEvent(ModelRequestEvent(finishedRunId, 1, ModelRequestPhase.ReceivingTools, 9_000,
                                              firstEventMs : 1_000, lastEventMs : 9_000, activeToolName : "write_file"));
        page.ApplyLiveEvent(new DesktopEvent("state", finishedRunId, "运行中"));
        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);

        // Part B: 同一 Run 内 ModelRequestFinished 之后迟到的同序号 Activity / Waiting 不得重启计时器或覆盖工具状态。
        page.ApplyLiveEvent(new DesktopEvent("state", "run-next", "运行中"));
        page.ApplyLiveEvent(ModelRequestEvent("run-next", 1, ModelRequestPhase.ReceivingTools, 5_000,
                                              firstEventMs : 1_000, lastEventMs : 5_000, phaseStartedMs : 2_000,
                                              activeToolName : "write_file"));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);

        page.ApplyLiveEvent(ModelRequestEvent("run-next", 1, ModelRequestPhase.ReceivingTools, 6_000,
                                              firstEventMs : 1_000, lastEventMs : 5_000, phaseStartedMs : 2_000,
                                              activeToolName : "write_file", isFinished : true, outcome : "completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.Status, Is.EqualTo("运行中"), "ModelRequestFinished 后应退出陈旧的工具参数接收文案。");

        page.ApplyLiveEvent(ModelRequestEvent("run-next", 1, ModelRequestPhase.ReceivingTools, 7_000,
                                              firstEventMs : 1_000, lastEventMs : 7_000, activeToolName : "write_file"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False, "请求结束后迟到的同序号 Activity 不得重启计时器。");
        Assert.That(page.Status, Is.EqualTo("运行中"));

        // 下一请求序号 #2 正常启动。
        page.ApplyLiveEvent(ModelRequestEvent("run-next", 2, ModelRequestPhase.WaitingForResponse, 0));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);
        Assert.That(page.Status, Is.EqualTo("等待模型响应"));
        page.ClearModelRequestProgress();
    }

    [Test]
    public async Task SequentialDifferentAndSameNamedToolsSeparateCallElapsedFromPhaseAndRequestElapsed()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       ws      = new Workspace(fixture.First);
        var       tools   = new ITool[] { new WriteFileTool(ws), new EditFileTool(ws) };

        var gate1Reached = Signal();
        var gate1Release = Signal();
        var gate2Reached = Signal();
        var gate2Release = Signal();
        var gate3Reached = Signal();
        var gate3Release = Signal();

        var client = new SequentialToolsDesktopModel(clock, gate1Reached, gate1Release, gate2Reached, gate2Release,
                                                     gate3Reached, gate3Release);
        await using var harness = await CreateFullChainHarnessAsync(fixture, client, tools, clock);
        var             page    = harness.Page;
        page.IsSelected = true;

        page.Draft = "run write then two edits";
        await page.SendAsync();

        // 1. t=5s write_file 开始，持续到 t=65s（阶段与当前工具均耗时 60 秒）。
        await gate1Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        Assert.That(page.Status, Is.EqualTo("正在接收工具参数（write_file） · 已接收 1 分钟 · 请求已耗时 1 分 5 秒"));
        Assert.That(page.IsAwaitingResponse, Is.False);
        Assert.That(page.ShowWaitingText, Is.False);

        // 2. t=65s 切换到不同工具 edit_file；推进 1 秒到 t=66s：
        //    edit_file 仅耗时 1 秒，不得错误显示“正在接收工具参数（edit_file） · 已接收 1 分 1 秒”。
        gate1Release.TrySetResult();
        await gate2Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(page.Status,
                    Is.EqualTo("正在接收工具参数（edit_file，第 2 个调用） · 当前工具 1 秒 · 参数阶段 1 分 1 秒 · 请求已耗时 1 分 6 秒"));
        Assert.That(page.Status, Does.Not.Contain("已接收 1 分 1 秒"));

        // 3. t=80s 同名工具 edit_file 的独立第 3 个调用（不同 CallId / Index）；推进 2 秒到 t=82s：
        //    当前工具耗时独立为 2 秒，参数阶段累计 1 分 17 秒，请求总耗时 1 分 22 秒。
        gate2Release.TrySetResult();
        await gate3Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.That(page.Status,
                    Is.EqualTo("正在接收工具参数（edit_file，第 3 个调用） · 当前工具 2 秒 · 参数阶段 1 分 17 秒 · 请求已耗时 1 分 22 秒"));

        gate3Release.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(File.ReadAllText(Path.Combine(fixture.First, "seq.txt")), Is.EqualTo("line-1-v2\nline-2-v2\n"));
    }

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task HighFrequencyInterleavedToolCallsBoundDesktopDispatchesPreventFalseSilenceAndRecoverOnResume(
        ChatApiKind api)
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       ws      = new Workspace(fixture.First);
        File.WriteAllText(Path.Combine(fixture.First, "target-b.txt"), "seed\n");
        var tools = new ITool[] { new WriteFileTool(ws), new EditFileTool(ws) };

        var writeContent    = new StringBuilder();
        var editReplacement = new StringBuilder();
        var firstSse        = new StringBuilder();
        if (api == ChatApiKind.ChatCompletions)
        {
            firstSse.Append("data: {\"id\":\"cmpl-il\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"\"},\"finish_reason\":null}]}\n\n");
            firstSse.Append("data: {\"id\":\"cmpl-il\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"type\":\"function\",\"function\":{\"name\":\"write_file\",\"arguments\":\"{\\\"path\\\":\\\"target-a.txt\\\",\\\"content\\\":\\\"\"}}]},\"finish_reason\":null}]}\n\n");
            firstSse.Append("data: {\"id\":\"cmpl-il\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"call_b\",\"type\":\"function\",\"function\":{\"name\":\"edit_file\",\"arguments\":\"{\\\"path\\\":\\\"target-b.txt\\\",\\\"target\\\":\\\"seed\\\",\\\"replacement\\\":\\\"\"}}]},\"finish_reason\":null}]}\n\n");
            for (var index = 0; index < 60; index++)
            {
                var w = $"a{index}_";
                var e = $"b{index}_";
                writeContent.Append(w);
                editReplacement.Append(e);
                firstSse.Append($"data: {{\"id\":\"cmpl-il\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":0,\"function\":{{\"arguments\":\"{w}\"}}}}]}},\"finish_reason\":null}}]}}\n\n");
                firstSse.Append($"data: {{\"id\":\"cmpl-il\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":1,\"function\":{{\"arguments\":\"{e}\"}}}}]}},\"finish_reason\":null}}]}}\n\n");
            }
            writeContent.Append("end");
            editReplacement.Append("end");
            firstSse.Append("data: {\"id\":\"cmpl-il\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"end\\\"}\"}}]},\"finish_reason\":null}]}\n\n");
            firstSse.Append("data: {\"id\":\"cmpl-il\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":1,\"function\":{\"arguments\":\"end\\\"}\"}}]},\"finish_reason\":null}]}\n\n");
            firstSse.Append("data: {\"id\":\"cmpl-il\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n");
            firstSse.Append("data: [DONE]\n\n");
        }
        else
        {
            firstSse.Append("event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_il\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n");
            firstSse.Append("event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"id\":\"fc_a\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_a\",\"name\":\"write_file\",\"arguments\":\"\"}}\n\n");
            firstSse.Append("event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":1,\"item\":{\"id\":\"fc_b\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_b\",\"name\":\"edit_file\",\"arguments\":\"\"}}\n\n");
            firstSse.Append("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_a\",\"output_index\":0,\"delta\":\"{\\\"path\\\":\\\"target-a.txt\\\",\\\"content\\\":\\\"\"}\n\n");
            firstSse.Append("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_b\",\"output_index\":1,\"delta\":\"{\\\"path\\\":\\\"target-b.txt\\\",\\\"target\\\":\\\"seed\\\",\\\"replacement\\\":\\\"\"}\n\n");
            for (var index = 0; index < 60; index++)
            {
                var w = $"a{index}_";
                var e = $"b{index}_";
                writeContent.Append(w);
                editReplacement.Append(e);
                firstSse.Append($"event: response.function_call_arguments.delta\ndata: {{\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_a\",\"output_index\":0,\"delta\":\"{w}\"}}\n\n");
                firstSse.Append($"event: response.function_call_arguments.delta\ndata: {{\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_b\",\"output_index\":1,\"delta\":\"{e}\"}}\n\n");
            }
            writeContent.Append("end");
            editReplacement.Append("end");
            var fullWriteArgs = new JsonObject { ["path"] = "target-a.txt", ["content"] = writeContent.ToString() }.ToJsonString();
            var fullEditArgs  = new JsonObject { ["path"] = "target-b.txt", ["target"] = "seed", ["replacement"] = editReplacement.ToString() }.ToJsonString();
            var escapedWrite  = System.Text.Json.JsonSerializer.Serialize(fullWriteArgs);
            var escapedEdit   = System.Text.Json.JsonSerializer.Serialize(fullEditArgs);
            firstSse.Append("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_a\",\"output_index\":0,\"delta\":\"end\\\"}\"}\n\n");
            firstSse.Append("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_b\",\"output_index\":1,\"delta\":\"end\\\"}\"}\n\n");
            firstSse.Append($"event: response.output_item.done\ndata: {{\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{{\"id\":\"fc_a\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_a\",\"name\":\"write_file\",\"arguments\":{escapedWrite}}}}}\n\n");
            firstSse.Append($"event: response.output_item.done\ndata: {{\"type\":\"response.output_item.done\",\"output_index\":1,\"item\":{{\"id\":\"fc_b\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_b\",\"name\":\"edit_file\",\"arguments\":{escapedEdit}}}}}\n\n");
            firstSse.Append($"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"resp_il\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[{{\"id\":\"fc_a\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_a\",\"name\":\"write_file\",\"arguments\":{escapedWrite}}},{{\"id\":\"fc_b\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_b\",\"name\":\"edit_file\",\"arguments\":{escapedEdit}}}]}}}}\n\n");
        }

        var secondSse = api == ChatApiKind.ChatCompletions
            ? "data: {\"id\":\"cmpl-il-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000001,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"双工具交错完成。\"},\"finish_reason\":null}]}\n\n" +
              "data: {\"id\":\"cmpl-il-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000001,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
              "data: [DONE]\n\n"
            : "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_il_2\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n" +
              "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_2\",\"output_index\":0,\"content_index\":0,\"delta\":\"双工具交错完成。\"}\n\n" +
              "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_il_2\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[]}}\n\n";

        var firstTurn  = new GatedSseStream();
        var secondTurn = new GatedSseStream();
        firstTurn.Write(firstSse.ToString());
        firstTurn.Complete();
        secondTurn.Write(secondSse);
        secondTurn.Complete();

        var stalled    = Signal();
        var resume     = Signal();
        var resumedAck = Signal();
        var allowEnd   = Signal();
        using var handler = new GatedSseReplayHandler(firstTurn, secondTurn);
        using var http    = new HttpClient(handler);
        using var sdk     = CreateRealSdkClient(http, api);
        var       client  = new PacedDesktopSdkClient(sdk, clock, 120, TimeSpan.FromMilliseconds(50),
                                                      stalled, resume, resumedAck, allowEnd);

        var modelRequestToolActivities = 0;
        var uiDispatches               = 0;
        var sawFalseSilence            = false;
        await using var harness = await CreateFullChainHarnessAsync(fixture, client, tools, clock,
            onEvent : update =>
            {
                if (update is { Kind: "model-request", ModelRequest: { Phase: ModelRequestPhase.ReceivingTools, IsFinished: false } })
                    Interlocked.Increment(ref modelRequestToolActivities);
            },
            onDispatch : () => Interlocked.Increment(ref uiDispatches));
        var page = harness.Page;
        page.IsSelected = true;
        page.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SessionViewModel.Status) &&
                !stalled.Task.IsCompleted &&
                page.Status.Contains("距上次收到数据", StringComparison.Ordinal))
                sawFalseSilence = true;
        };

        page.Draft = "interleave write_file and edit_file";
        await page.SendAsync();

        // 1. 等待 120 段交错参数（精确覆盖 6 秒）到达停顿点。
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        Assert.That(sawFalseSilence, Is.False, "持续交错接收 120 段参数期间不得误报静默。");
        Assert.That(page.IsAwaitingResponse, Is.False);
        Assert.That(page.Status, Does.StartWith("正在接收多个工具参数（2 个调用） · 参数阶段 "));
        Assert.That(page.Status, Does.Not.Contain("距上次收到数据"));

        var toolActivitiesDuringStream = Volatile.Read(ref modelRequestToolActivities);
        var dispatchesDuringStream     = Volatile.Read(ref uiDispatches);
        Assert.That(toolActivitiesDuringStream, Is.InRange(6, 8),
                    "120 段高频交错参数覆盖 6 秒，ReceivingTools 观测事件必须按每秒上限有界发布。");
        Assert.That(dispatchesDuringStream, Is.LessThanOrEqualTo(25),
                    "120 段高频交错参数下 Desktop UI 调度次数必须严格有界，绝不逐片段调度。");

        // 2. 真正停止接收 6 秒：准确切换为静默提示。
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.That(page.Status, Does.StartWith("正在接收多个工具参数（2 个调用） · 距上次收到数据 6 秒 · 请求已耗时 "));

        // 3. 恢复接收：立即恢复活动状态，退出静默提示。
        resume.TrySetResult();
        await resumedAck.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        Assert.That(page.Status, Does.StartWith("正在接收多个工具参数（2 个调用） · 参数阶段 "));
        Assert.That(page.Status, Does.Not.Contain("距上次收到数据"));

        // 4. 放行完成本轮：验证工具名、最终拼装参数与磁盘结果完全正确。
        allowEnd.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        var settledTools = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                               .OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(settledTools.Select(t => t.Name).ToArray(), Is.EqualTo(new[] { "write_file", "edit_file" }));
        Assert.That(settledTools.All(t => t.IsSucceeded && !t.IsRunning), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(fixture.First, "target-a.txt")), Is.EqualTo(writeContent.ToString()));
        Assert.That(File.ReadAllText(Path.Combine(fixture.First, "target-b.txt")), Is.EqualTo(editReplacement + "\n"));
    }

    /// <summary>
    ///     <para>
    ///         防御性异常注入测试（生产链路已有单 Run 串行与批处理冲刷保护）：Run A 已完成后，在 Run B 的等待首包、
    ///         接收思考、接收正文、接收工具参数各阶段向消费边界注入 Run A 的迟到事件，验证所有副作用在 Run 身份
    ///         校验前均被彻底拦截。
    ///     </para>
    ///     <para>
    ///         Defensive fault-injection test (production already serializes runs and flushes batches): after Run A
    ///         finishes, injects late Run A events while Run B is awaiting first byte, receiving reasoning, receiving
    ///         text and receiving tool arguments, asserting every side effect is blocked before mutation.
    ///     </para>
    /// </summary>
    [Test]
    public async Task DefensiveStaleRunInjectionDuringActiveRunBIsCompletelyIsolatedBeforeAnySideEffects()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       ws      = new Workspace(fixture.First);
        var       tools   = new ITool[] { new WriteFileTool(ws) };

        var waitingGate    = Signal();
        var allowReasoning = Signal();
        var reasoningGate  = Signal();
        var allowText      = Signal();
        var textGate       = Signal();
        var allowTool      = Signal();
        var toolGate       = Signal();
        var allowFinish    = Signal();

        var client = new PhasedRunBModel(clock, waitingGate, allowReasoning, reasoningGate, allowText, textGate,
                                         allowTool, toolGate, allowFinish);
        await using var harness = await CreateFullChainHarnessAsync(fixture, client, tools, clock, includeReasoning : true);
        var             page    = harness.Page;
        page.IsSelected = true;

        // 先真实完成 Run A。
        page.Draft = "run A prompt";
        await page.SendAsync();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        var runAGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        var runAId    = runAGroup.RunId;
        Assert.That(runAGroup.IsRunning, Is.False);
        Assert.That(runAGroup.Items, Is.Empty);

        // 启动 Run B，并在四个精确实时阶段注入 Run A 的各类迟到事件。
        page.Draft = "run B prompt";
        await page.SendAsync();
        await waitingGate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        // 阶段 1：Run B 等待首包（IsAwaitingResponse == true，计时器运行）。
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 3 秒"));
        Assert.That(page.IsAwaitingResponse, Is.True);
        Assert.That(page.HasActiveModelRequestTimer, Is.True);
        var itemsAtWait = page.Items.Count;

        page.ApplyLiveEvent(new DesktopEvent("state", runAId, "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("error", runAId, "stale run A error"));
        page.ApplyLiveEvent(ModelRequestEvent(runAId, 9, ModelRequestPhase.ReceivingTools, 9_000,
                                              firstEventMs : 1_000, lastEventMs : 9_000, activeToolName : "stale_tool"));
        page.ApplyLiveEvent(new DesktopEvent("text", runAId, "STALE_A_WAIT_TEXT"));
        page.ApplyLiveEvent(new DesktopEvent("reasoning", runAId, "STALE_A_WAIT_REASONING"));
        page.ApplyLiveEvent(ToolStarted(runAId, "call-stale-1", "read_file", """{"path":"stale.txt"}"""));

        Assert.That(page.Items.Count, Is.EqualTo(itemsAtWait), "旧 Run 事件不得新增时间线条目或过程组。");
        Assert.That(runAGroup.IsRunning, Is.False, "旧过程组不得被重新打开。");
        Assert.That(runAGroup.Items, Is.Empty, "旧过程组不得被追加正文、思考或运行中工具。");
        Assert.That(page.Status, Is.EqualTo("等待模型响应 · 已等待 3 秒"));
        Assert.That(page.Notice, Is.Empty);
        Assert.That(page.IsAwaitingResponse, Is.True);
        Assert.That(page.HasActiveModelRequestTimer, Is.True);

        // 阶段 2：Run B 正在接收思考 -> 注入 Run A 迟到思考。
        allowReasoning.TrySetResult();
        await reasoningGate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        var runBGroup   = page.Items.OfType<ProcessGroupItemViewModel>().Last();
        var runBStream  = runBGroup.Items.OfType<MessageItemViewModel>().Single();
        var itemsAtReas = page.Items.Count;
        Assert.That(runBStream.Reasoning, Is.EqualTo("run-B thought"));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);

        page.ApplyLiveEvent(new DesktopEvent("reasoning", runAId, "STALE_A_REASONING"));
        Assert.That(runBStream.Reasoning, Is.EqualTo("run-B thought"), "Run A 迟到思考不得污染 Run B 思考内容。");
        Assert.That(runAGroup.Items, Is.Empty);
        Assert.That(page.Items.Count, Is.EqualTo(itemsAtReas));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);

        // 阶段 3：Run B 正在接收正文 -> 注入 Run A 迟到正文。
        allowText.TrySetResult();
        await textGate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        Assert.That(runBStream.Content, Is.EqualTo("run-B body"));
        var statusAtText = page.Status;

        page.ApplyLiveEvent(new DesktopEvent("text", runAId, "STALE_A_TEXT"));
        Assert.That(runBStream.Content, Is.EqualTo("run-B body"), "Run A 迟到正文不得污染 Run B 正文内容。");
        Assert.That(runAGroup.Items, Is.Empty);
        Assert.That(page.Status, Is.EqualTo(statusAtText));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);

        // 阶段 4：Run B 正在接收工具参数 -> 注入 Run A 迟到 tool-started。
        allowTool.TrySetResult();
        await toolGate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.That(page.Status, Does.StartWith("正在接收工具参数（write_file）"));
        Assert.That(page.HasActiveModelRequestTimer, Is.True);
        var statusAtTool = page.Status;
        var itemsAtTool  = page.Items.Count;

        page.ApplyLiveEvent(ToolStarted(runAId, "call-stale-2", "read_file", """{"path":"stale2.txt"}"""));
        Assert.That(page.Status, Is.EqualTo(statusAtTool), "旧 tool-started 不得覆盖当前工具参数状态。");
        Assert.That(page.HasActiveModelRequestTimer, Is.True, "旧 tool-started 不得停止当前模型请求计时器。");
        Assert.That(page.Items.Count, Is.EqualTo(itemsAtTool));
        Assert.That(runAGroup.IsRunning, Is.False);
        Assert.That(runAGroup.Items, Is.Empty);
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                          .OfType<ToolActivityItemViewModel>().Single().StatusText, Is.EqualTo("正在接收参数"));

        // 阶段 5：放行 Run B 正常执行工具并完成。
        allowFinish.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(page.IsAwaitingResponse, Is.False);
        Assert.That(runAGroup.Items, Is.Empty);
        var settledRunBTool = runBGroup.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(settledRunBTool.Name, Is.EqualTo("write_file"));
        Assert.That(settledRunBTool.IsSucceeded && !settledRunBTool.IsRunning, Is.True);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Last().Content, Is.EqualTo("run-B final"));
    }

    /// <summary>
    ///     <para>
    ///         防御性异常注入测试：连续完成 18 轮（超过 16 轮有界近期集合）且空闲（Run 19 尚未启动）时，注入最早
    ///         Run 1 与最近 Run 18 的各类迟到实时事件均被拦截；同时正常历史前插、历史重载、正式工具落定与
    ///         RunId 为 null 的合法全局状态事件保持完全有效。
    ///     </para>
    ///     <para>
    ///         Defensive fault-injection test: after 18 completed runs (beyond the 16-run bounded recent set) while
    ///         idle, late live events from both Run 1 and Run 18 are rejected while legitimate history prepends,
    ///         history reloads, formal tool settlements and null-RunId global events continue working.
    ///     </para>
    /// </summary>
    [Test]
    public async Task DefensiveStaleRunInjectionWhenIdleAndAfterMoreThanSixteenRunsKeepsHistoryPrependReloadAndToolSettlementIntact()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       scripts = Enumerable.Range(1, 18)
                                      .Select(turn => StreamEvents(
                                                  new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = $"reply-{turn}" },
                                                  new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }))
                                      .ToArray();
        var client = new ScriptedInterruptModel(scripts);
        await using var harness = await CreateFullChainHarnessAsync(fixture, client, [], clock);
        var             page    = harness.Page;
        page.IsSelected = true;

        for (var turn = 1; turn <= 18; turn++)
        {
            page.Draft = $"prompt-{turn}";
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        await harness.Batcher.FlushAsync();

        var groups   = page.Items.OfType<ProcessGroupItemViewModel>().ToArray();
        Assert.That(groups, Has.Length.EqualTo(18));
        var run1Id   = groups[0].RunId;
        var run18Id  = groups[^1].RunId;
        var itemCnt  = page.Items.Count;

        // 空闲态（下一 Run 尚未启动）向最早的 Run 1（已滚出 16 个近期集合）和最近的 Run 18 注入全部类型迟到实时事件。
        foreach (var staleRunId in new[] { run1Id, run18Id })
        {
            page.ApplyLiveEvent(new DesktopEvent("text", staleRunId, "STALE_IDLE_TEXT"));
            page.ApplyLiveEvent(new DesktopEvent("reasoning", staleRunId, "STALE_IDLE_REASONING"));
            page.ApplyLiveEvent(ToolStarted(staleRunId, $"call-stale-{staleRunId}", "read_file", """{"path":"x"}"""));
            page.ApplyLiveEvent(new DesktopEvent("state", staleRunId, "运行中"));
            page.ApplyLiveEvent(ModelRequestEvent(staleRunId, 1, ModelRequestPhase.ReceivingTools, 5_000,
                                                  firstEventMs : 1_000, lastEventMs : 5_000, activeToolName : "write_file"));
            page.ApplyLiveEvent(new DesktopEvent("error", staleRunId, "STALE_IDLE_ERROR"));
        }

        Assert.That(page.Items.Count, Is.EqualTo(itemCnt), "空闲态旧 Run 迟到事件不得改变时间线条目数。");
        Assert.That(groups.All(g => !g.IsRunning && g.Items.Count == 0), Is.True, "旧过程组不得被重新打开或污染。");
        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.Notice, Is.Empty);
        Assert.That(page.IsAwaitingResponse, Is.False);
        Assert.That(page.HasActiveModelRequestTimer, Is.False);

        // 即使跨会话缓存释放了已挂载的过程组，空闲态下 Run 1 仍能通过宿主会话生命周期识别为已结束。
        page.IsSelected = false;
        typeof(SessionViewModel).GetMethod("ReleaseHistoryCache", BindingFlags.Instance | BindingFlags.NonPublic)!
                                .Invoke(page, null);
        Assert.That(page.Items, Is.Empty);
        page.ApplyLiveEvent(new DesktopEvent("text", run1Id, "STALE_AFTER_EVICT"));
        page.ApplyLiveEvent(ToolStarted(run1Id, "call-stale-evict", "read_file", """{"path":"x"}"""));
        page.ApplyLiveEvent(new DesktopEvent("state", run1Id, "运行中"));
        Assert.That(page.Items, Is.Empty, "缓存释放后最早 Run 1 迟到事件仍不得重建过程组或工具条目。");
        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);

        // 正常历史重载仍然有效。
        page.IsSelected = true;
        await page.LoadHistoryAsync();
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(m => m.IsUserMessage), Is.EqualTo(18));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Last().Content, Is.EqualTo("reply-18"));

        // 正常历史前插仍然有效。
        page.ApplyHistoryBatch([
            History("prepend-u-0", "run-0", SessionHistoryKind.User, "earlier-0") with { Sequence = 0 },
            History("prepend-a-0", "run-0", SessionHistoryKind.Final, "earlier-reply-0") with { Sequence = 0 }
        ], isPrepend : true);
        Assert.That(((MessageItemViewModel)page.Items[0]).Content, Is.EqualTo("earlier-0"));

        // 延迟到达的正式工具历史记录（归属旧 Run）不被丢弃，能够正常落定到对应过程组，且不干扰当前等待状态。
        page.ApplyLiveEvent(new DesktopEvent("history", run1Id,
                                             History : ToolFact("delayed-tool-1", 1, run1Id, "inv-delayed-1", "call-d1",
                                                                "read_file", "delayed result")));
        var reloadedRun1Group = page.Items.OfType<ProcessGroupItemViewModel>().Single(g => g.RunId == run1Id);
        var settledTool       = reloadedRun1Group.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(settledTool.Name, Is.EqualTo("read_file"));
        Assert.That(settledTool.IsSucceeded && !settledTool.IsRunning, Is.True);

        // 合法的 RunId 为 null 的全局宿主状态与错误事件仍然被接受。
        page.ApplyLiveEvent(new DesktopEvent("state", null, "AI 审核员正在评估"));
        Assert.That(page.Status, Is.EqualTo("AI 审核员正在评估"));
        page.ApplyLiveEvent(new DesktopEvent("error", null, "全局配置提示"));
        Assert.That(page.Notice, Is.EqualTo("全局配置提示"));
    }

    /// <summary>
    ///     <para>
    ///         超过 16 个工具调用后持续收到大量参数片段、交错与重访时，Desktop 展示明确的降级下界文案
    ///         （“超过 16 个调用”），绝不显示随参数片段膨胀的虚假精确数字，且静默等待、恢复与最终工具执行均准确。
    ///     </para>
    ///     <para>
    ///         Beyond 16 tool calls with many argument fragments, interleaving and revisits, Desktop displays the
    ///         bounded lower-bound label ("over 16 calls") without fabricated exact counts while preserving silent
    ///         waiting, recovery and final tool execution.
    ///     </para>
    /// </summary>
    [Test]
    public async Task OverflowBeyondSixteenToolCallsShowsBoundedAggregatedStatusWithoutInflatedExactCount()
    {
        using var root    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(root.Root);
        var       clock   = new ManualProgressClock();
        var       ws      = new Workspace(fixture.First);
        var       tools   = new ITool[] { new WriteFileTool(ws) };

        var overflowReached = Signal();
        var allowResume     = Signal();
        var resumedReached  = Signal();
        var allowFinish     = Signal();
        var client          = new OverflowDesktopModel(clock, overflowReached, allowResume, resumedReached, allowFinish);

        await using var harness = await CreateFullChainHarnessAsync(fixture, client, tools, clock);
        var             page    = harness.Page;
        page.IsSelected = true;

        page.Draft = "invoke 18 write_file calls";
        await page.SendAsync();

        // 1. 到达溢出停顿点（16 个调用 + 第 17 个调用 80 段参数 + 第 18 个交错 + 重访第 1 个调用）。
        await overflowReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        var receiving = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                            .OfType<ToolActivityItemViewModel>().Where(tool => tool.IsReceivingArguments).ToArray();
        Assert.That(receiving, Has.Length.EqualTo(18));

        // 推进 1 秒确保限频合并的降级状态已补发到 Desktop。
        clock.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => page.Status.StartsWith("正在接收多个工具参数（超过 16 个调用）", StringComparison.Ordinal));
        Assert.That(page.Status, Does.Not.Contain("17 个").And.Not.Contain("80").And.Not.Contain("96"),
                    "超过有界追踪上限后不得显示虚假的精确调用数量。");
        Assert.That(page.Status, Does.Not.Contain("距上次收到数据"));

        // 2. 停顿 6 秒进入静默等待：仍保持降级文案并准确区分距上次收到数据时长与请求总耗时。
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.That(page.Status, Does.StartWith("正在接收多个工具参数（超过 16 个调用） · 距上次收到数据 "));
        Assert.That(page.Status, Does.Contain("请求已耗时 "));

        // 3. 恢复接收后退出静默，继续保持降级下界展示。
        allowResume.TrySetResult();
        await resumedReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        Assert.That(page.Status, Does.StartWith("正在接收多个工具参数（超过 16 个调用） · 参数阶段 "));
        Assert.That(page.Status, Does.Not.Contain("距上次收到数据"));

        // 4. 放行完成本轮：全部 18 次实际工具调用均准确执行与落定。
        allowFinish.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Completed"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(clock.ActiveTimerCount, Is.Zero);
        var settledTools = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(g => g.Items)
                               .OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(settledTools, Has.Length.EqualTo(18));
        Assert.That(settledTools, Is.EquivalentTo(receiving));
        Assert.That(settledTools.All(t => t.IsSucceeded && !t.IsRunning), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(fixture.First, "f17.txt")), Is.EqualTo("body-17"));
        Assert.That(File.ReadAllText(Path.Combine(fixture.First, "f18.txt")), Is.EqualTo("body-18"));
    }

    [Test]
    public async Task PreviewLimitAggregatesWithoutLosingExecutedCalls()
    {
        using var root = new TestTempDir();
        var fixture = await Fixture.CreateAsync(root.Root);
        var clock = new ManualProgressClock();
        var reached = Signal();
        var release = Signal();
        var client = new ManyPreviewModel(reached, release);
        await using var harness = await CreateFullChainHarnessAsync(fixture, client, [new WriteFileTool(new Workspace(fixture.First))], clock);
        var page = harness.Page;
        page.IsSelected = true;
        page.Draft = "write 70 files";
        await page.SendAsync();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();
        var previews = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                           .OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(previews, Has.Length.EqualTo(64));
        Assert.That(previews.All(row => row.IsReceivingArguments), Is.True);
        Assert.That(page.Status, Does.Contain("仅展示前 64 个工具预览"));
        release.TrySetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        await harness.Batcher.FlushAsync();
        var rows = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                       .OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(rows, Has.Length.EqualTo(70));
        Assert.That(rows.All(row => row.IsSucceeded), Is.True);
        Assert.That(previews.All(rows.Contains), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(fixture.First, "many-70.txt")), Is.EqualTo("70"));
    }

    /// <summary>
    ///     <para>
    ///         t=0 收到工具 A、t=0.2s 切换到工具 B 且此后不再有任何流事件时，Desktop 必须在 1 秒刷新周期内收到
    ///         工具 B 的延迟补发状态；随后进入静默等待时准确显示工具 B，且静默时间严格从 t=0.2s 起算；
    ///         补发等待期间取消或进入下一请求不得发生迟到补发，也不残留后台计时器。
    ///     </para>
    ///     <para>
    ///         When tool A arrives at t=0 and switches to tool B at t=0.2s with no further stream events, Desktop must
    ///         receive the deferred tool B flush within 1 second; subsequent silence displays tool B and measures idle
    ///         time from t=0.2s; cancelling or starting the next request during the pending flush emits no late flush
    ///         and leaves zero active timers.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ThrottledToolSwitchFlushesToDesktopWithinOneSecondComputesRealSilenceAndClearsOnCancelOrNextRequest()
    {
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
        await using var harness = await CreateFullChainHarnessAsync(fixture, client, tools, clock);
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

        var previews = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                           .OfType<ToolActivityItemViewModel>().Where(tool => tool.IsReceivingArguments).ToArray();
        Assert.That(previews.Select(tool => tool.Name), Is.EqualTo(new[] { "write_file", "edit_file" }));
        Assert.That(previews.Select(tool => tool.ArgumentsText), Is.All.Null);
        clock.Advance(TimeSpan.FromMilliseconds(300));
        page.CancelCommand.Execute(null);
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Batcher.FlushAsync();

        Assert.That(page.Status, Is.EqualTo("Cancelled"));
        Assert.That(page.HasActiveModelRequestTimer, Is.False);
        Assert.That(previews.Select(tool => tool.StatusText), Is.All.EqualTo("已中断"));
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

    private static async Task<FullChainHarness> CreateFullChainHarnessAsync(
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
        var writer = await DesktopSessionHistory.TimelineWriterAsync(fixture.Store, session.Id);
        if (context is not null)
        {
            var turn = new SessionTurn(Guid.NewGuid().ToString("N"), context.Messages[1].Content!);
            var run = new SessionRun(Guid.NewGuid().ToString("N"), session.Id, turn.Id);
            turn.AddRun(run);
            session.AddTurn(turn);
            var seed = new ConversationContext(effectiveContextOptions);
            seed.Append(context.Messages[0]);
            seed.Append(context.Messages[1]);
            var recorder = writer.CreateRunRecorder(session.Id, turn.Id, run.Id,
                                                    token => writer.CommitAsync(session, seed, token), null);
            await recorder.StartAsync("offline test prompt", turn.UserInput, default);
            for (var index = 2; index < context.Messages.Count; index += 2)
            {
                var assistant = context.Messages[index];
                var call = assistant.ToolCalls!.Single();
                var preparation = new ToolPreparation
                {
                    CallId = call.Id, ToolName = "probe", Capability = "filesystem.read",
                    Summary = "probe", Arguments = new JsonObject()
                };
                await recorder.RecordAssistantAsync(assistant, default);
                await recorder.RecordPreparedAsync(preparation, default);
                await recorder.RecordPermissionAsync(preparation, PermissionDecision.Allow, "allowed", default);
                await recorder.RecordResultAsync(preparation, new ToolResult
                {
                    Succeeded = true, Content = context.Messages[index + 1].Content!
                }, default);
            }
            run.Finish(new AgentResult { Status = AgentStatus.Completed });
            await writer.CommitAsync(session, context, default);
        }
        var host = new ChatSessionHost(session, context ?? new ConversationContext(effectiveContextOptions), options,
                                       client, new ToolRegistry(tools), "offline test prompt", events : sink,
                                       permissions : new TinyHarness.Core.Services.Permissions.PermissionEngine(fixture.First),
                                       approver : new AutoApproveProvider(),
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

        public Task WaitForRequestAsync(int requestNumber) =>
            _requestSignals[requestNumber - 1].Task.WaitAsync(TimeSpan.FromSeconds(10));

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int current;
            lock (_lock) current = _index++;
            _requestSignals[current].TrySetResult();
            var content = new StreamContent(streams[current]);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class GatedSseStream : Stream
    {
        private readonly Channel<byte[]>         _chunks   = Channel.CreateUnbounded<byte[]>();
        private readonly CancellationTokenSource _disposed = new();
        private          byte[]?                 _current;
        private          int                     _offset;

        public void Write(string sseChunk) => _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(sseChunk));
        public void Complete() => _chunks.Writer.TryComplete();

        public override bool CanRead  => true;
        public override bool CanSeek  => false;
        public override bool CanWrite => false;
        public override long Length   => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposed.Token);
            while (_current is null || _offset >= _current.Length)
            {
                if (!await _chunks.Reader.WaitToReadAsync(linked.Token).ConfigureAwait(false))
                    return 0;
                if (_chunks.Reader.TryRead(out var next))
                {
                    _current = next;
                    _offset  = 0;
                }
            }

            var toCopy = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            return toCopy;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _chunks.Writer.TryComplete();
                _disposed.Cancel();
                _disposed.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class CompactionDesktopModel(
        ManualProgressClock clock, TaskCompletionSource stalled, TaskCompletionSource resume) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (_calls++ == 0)
            {
                // 连续 8 秒输出压缩摘要正文（每秒 2 段，每段间隔 500ms）。
                string[] parts =
                [
                    "Goal: finish migration. ", "Modified: a.cs. ", "Decision: keep API. ", "Note 1. ",
                    "Note 2. ", "Note 3. ", "Note 4. ", "Note 5. ",
                    "Note 6. ", "Note 7. ", "Note 8. ", "Note 9. ",
                    "Note 10. ", "Note 11. ", "Note 12. ", "Note 13. "
                ];
                foreach (var part in parts)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(500));
                    yield return new ChatStreamEvent
                    {
                        Kind         = ChatStreamEventKind.ContentDelta,
                        ContentDelta = part
                    };
                }

                stalled.TrySetResult();
                await resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                clock.Advance(TimeSpan.FromMilliseconds(500));
                yield return new ChatStreamEvent
                {
                    Kind         = ChatStreamEventKind.ContentDelta,
                    ContentDelta = "Continue pending work."
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
                yield break;
            }

            yield return new ChatStreamEvent
            {
                Kind         = ChatStreamEventKind.ContentDelta,
                ContentDelta = "compaction done reply"
            };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class SequentialToolsDesktopModel(
        ManualProgressClock clock,
        TaskCompletionSource gate1Reached, TaskCompletionSource gate1Release,
        TaskCompletionSource gate2Reached, TaskCompletionSource gate2Release,
        TaskCompletionSource gate3Reached, TaskCompletionSource gate3Release) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (_calls++ == 0)
            {
                clock.Advance(TimeSpan.FromSeconds(5));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 0,
                    ToolCallId           = "call-1",
                    ToolCallFunctionName = "write_file"
                };

                // 模拟持续 59 秒生成 write_file 参数（t=5s -> t=64s），再推进 1 秒到 t=65s，使 1Hz 计时器显示 1 分钟。
                for (var sec = 1; sec <= 59; sec++)
                {
                    clock.Advance(TimeSpan.FromSeconds(1));
                    yield return new ChatStreamEvent
                    {
                        Kind                 = ChatStreamEventKind.ToolCallActivity,
                        ToolCallIndex        = 0,
                        ToolCallId           = "call-1",
                        ToolCallFunctionName = "write_file"
                    };
                }

                clock.Advance(TimeSpan.FromSeconds(1));
                gate1Reached.TrySetResult();
                await gate1Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                // t=65s: 不同工具 edit_file 开始生成参数（距上次发布 t=64s 已满 1 秒，立即发布）。
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 1,
                    ToolCallId           = "call-2",
                    ToolCallFunctionName = "edit_file"
                };
                gate2Reached.TrySetResult();
                await gate2Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                // gate2 期间时钟已推进到 t=66s；再推进 14 秒到 t=80s，启动同名工具 edit_file 的第 3 个独立调用。
                clock.Advance(TimeSpan.FromSeconds(14));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 2,
                    ToolCallId           = "call-3",
                    ToolCallFunctionName = "edit_file"
                };
                gate3Reached.TrySetResult();
                await gate3Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-1",
                    ToolCallFunctionName   = "write_file",
                    ToolCallArgumentsDelta = """{"path":"seq.txt","content":"line-1\nline-2\n"}"""
                };
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 1,
                    ToolCallId             = "call-2",
                    ToolCallFunctionName   = "edit_file",
                    ToolCallArgumentsDelta = """{"path":"seq.txt","target":"line-1","replacement":"line-1-v2"}"""
                };
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 2,
                    ToolCallId             = "call-3",
                    ToolCallFunctionName   = "edit_file",
                    ToolCallArgumentsDelta = """{"path":"seq.txt","target":"line-2","replacement":"line-2-v2"}"""
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "sequential done" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class PhasedRunBModel(
        ManualProgressClock clock,
        TaskCompletionSource waitingGate, TaskCompletionSource allowReasoning,
        TaskCompletionSource reasoningGate, TaskCompletionSource allowText,
        TaskCompletionSource textGate, TaskCompletionSource allowTool,
        TaskCompletionSource toolGate, TaskCompletionSource allowFinish) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var call = ++_calls;
            if (call == 1)
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "run-A answer" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
                yield break;
            }

            if (call == 2)
            {
                waitingGate.TrySetResult();
                await allowReasoning.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                clock.Advance(TimeSpan.FromSeconds(1));
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted };
                yield return new ChatStreamEvent
                {
                    Kind           = ChatStreamEventKind.ReasoningDelta,
                    ReasoningDelta = "run-B thought"
                };
                reasoningGate.TrySetResult();
                await allowText.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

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
            lock (_lock) return _now;
        }

        public override long GetTimestamp()
        {
            lock (_lock) return _now.UtcTicks;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_lock)
            {
                var nextDue = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _now + dueTime;
                var entry   = new Entry(this, callback, state, nextDue, period);
                _timers.Add(entry);
                return entry;
            }
        }

        public void Advance(TimeSpan delta)
        {
            var target = GetUtcNow() + delta;
            while (true)
            {
                Entry? next;
                lock (_lock)
                {
                    next = _timers.Where(t => !t.Disposed && t.NextDue <= target)
                                  .OrderBy(t => t.NextDue)
                                  .FirstOrDefault();
                    if (next is null)
                    {
                        _now = target;
                        return;
                    }

                    _now = next.NextDue;
                    next.NextDue = next.Period > TimeSpan.Zero && next.Period != Timeout.InfiniteTimeSpan
                        ? _now + next.Period
                        : DateTimeOffset.MaxValue;
                }

                next.Callback(next.State);
            }
        }

        private void Remove(Entry entry)
        {
            lock (_lock)
            {
                entry.Disposed = true;
                _timers.Remove(entry);
            }
        }

        private sealed class Entry(
            ManualProgressClock owner, TimerCallback callback, object? state, DateTimeOffset nextDue, TimeSpan period)
            : ITimer
        {
            public TimerCallback  Callback { get; } = callback;
            public object?        State    { get; } = state;
            public TimeSpan       Period   { get; set; } = period;
            public DateTimeOffset NextDue  { get; set; } = nextDue;
            public bool           Disposed { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._lock)
                {
                    if (Disposed) return false;
                    Period  = period;
                    NextDue = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : owner._now + dueTime;
                    return true;
                }
            }
            public void Dispose() => owner.Remove(this);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class ManyPreviewModel(TaskCompletionSource reached, TaskCompletionSource release) : IChatCompletionClient
    {
        private int _requests;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (++_requests == 1)
            {
                for (var i = 0; i < 70; i++)
                    yield return new ChatStreamEvent
                    {
                        Kind = ChatStreamEventKind.ToolCallActivity, ToolCallIndex = i,
                        ToolCallId = $"many-{i}", ToolCallFunctionName = "write_file"
                    };
                reached.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                for (var i = 0; i < 70; i++)
                    yield return new ChatStreamEvent
                    {
                        Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = i,
                        ToolCallId = $"many-{i}", ToolCallFunctionName = "write_file",
                        ToolCallArgumentsDelta = $"{{\"path\":\"many-{i + 1}.txt\",\"content\":\"{i + 1}\"}}"
                    };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class OverflowDesktopModel(
        ManualProgressClock clock, TaskCompletionSource overflowReached, TaskCompletionSource allowResume,
        TaskCompletionSource resumedReached, TaskCompletionSource allowFinish) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (++_calls == 1)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted };

                for (var i = 1; i <= 16; i++)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(100));
                    yield return new ChatStreamEvent
                    {
                        Kind                 = ChatStreamEventKind.ToolCallActivity,
                        ToolCallIndex        = i - 1,
                        ToolCallId           = $"call-ov-{i}",
                        ToolCallFunctionName = "write_file"
                    };
                }

                // 第 17 个调用持续返回 80 段参数片段。
                for (var chunk = 0; chunk < 80; chunk++)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(25));
                    yield return new ChatStreamEvent
                    {
                        Kind                 = ChatStreamEventKind.ToolCallActivity,
                        ToolCallIndex        = 16,
                        ToolCallId           = "call-ov-17",
                        ToolCallFunctionName = "write_file"
                    };
                }

                // 第 18 个交错并重访第 1 个调用。
                clock.Advance(TimeSpan.FromMilliseconds(50));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 17,
                    ToolCallId           = "call-ov-18",
                    ToolCallFunctionName = "write_file"
                };
                clock.Advance(TimeSpan.FromMilliseconds(50));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 0,
                    ToolCallId           = "call-ov-1",
                    ToolCallFunctionName = "write_file"
                };

                overflowReached.TrySetResult();
                await allowResume.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                // 恢复接收一条新片段。
                clock.Advance(TimeSpan.FromMilliseconds(500));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 17,
                    ToolCallId           = "call-ov-18",
                    ToolCallFunctionName = "write_file"
                };
                resumedReached.TrySetResult();
                await allowFinish.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                for (var i = 1; i <= 18; i++)
                    yield return new ChatStreamEvent
                    {
                        Kind                   = ChatStreamEventKind.ToolCallDelta,
                        ToolCallIndex          = i - 1,
                        ToolCallId             = $"call-ov-{i}",
                        ToolCallFunctionName   = "write_file",
                        ToolCallArgumentsDelta = $"{{\"path\":\"f{i}.txt\",\"content\":\"body-{i}\"}}"
                    };

                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "all 18 written" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class DeferredFlushDesktopModel(
        ManualProgressClock clock,
        TaskCompletionSource switched1, TaskCompletionSource release1,
        TaskCompletionSource req2Waiting, TaskCompletionSource releaseReq2,
        TaskCompletionSource switchedCancel, TaskCompletionSource neverRelease) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var call = ++_calls;
            if (call == 1)
            {
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 0,
                    ToolCallId           = "call-df-1",
                    ToolCallFunctionName = "write_file"
                };

                clock.Advance(TimeSpan.FromMilliseconds(200));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 1,
                    ToolCallId           = "call-df-2",
                    ToolCallFunctionName = "edit_file"
                };

                switched1.TrySetResult();
                await release1.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-df-1",
                    ToolCallFunctionName   = "write_file",
                    ToolCallArgumentsDelta = """{"path":"df.txt","content":"v1\n"}"""
                };
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 1,
                    ToolCallId             = "call-df-2",
                    ToolCallFunctionName   = "edit_file",
                    ToolCallArgumentsDelta = """{"path":"df.txt","target":"v1","replacement":"v2"}"""
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            if (call == 2)
            {
                req2Waiting.TrySetResult();
                await releaseReq2.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "df completed" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
                yield break;
            }

            yield return new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallActivity,
                ToolCallIndex        = 0,
                ToolCallId           = "call-df-c1",
                ToolCallFunctionName = "write_file"
            };
            clock.Advance(TimeSpan.FromMilliseconds(200));
            yield return new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallActivity,
                ToolCallIndex        = 1,
                ToolCallId           = "call-df-c2",
                ToolCallFunctionName = "edit_file"
            };
            switchedCancel.TrySetResult();
            await neverRelease.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
