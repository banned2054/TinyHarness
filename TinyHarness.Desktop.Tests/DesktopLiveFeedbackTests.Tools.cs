using NUnit.Framework;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

public sealed partial class DesktopLiveFeedbackTests
{
    // ---------- 任务二：Tool call 开始执行时立即显示“运行中…”条目，完成后原地落定 ----------

    [Test]
    public async Task ToolStartedShowsRunningRowThatSettlesInPlaceByInvocationId()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run", "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("text", "run", "checking files"));
        page.ApplyLiveEvent(ToolStarted("run", "call-1", "read_file", """{"path":"a.txt"}"""));

        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(group.IsRunning && group.IsExpanded, Is.True, "活动运行期间组保持运行态并展开。");
        var tool = group.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(tool.IsRunning, Is.True);
        Assert.That(tool.StatusText, Is.EqualTo("运行中…"));
        Assert.That(tool.ShowStatusText, Is.True, "组内运行中条目仍显示状态尾注。");
        Assert.That(tool.Seq, Is.EqualTo(-1), "记录 Seq = -1 占位位置。");
        Assert.That(tool.CallId, Is.EqualTo("run:call-1"), "占位按 Run 与模型 CallId 登记。");
        Assert.That(tool.SummaryText, Does.Contain("a.txt"), "参数 JSON 用于折叠行摘要。");
        Assert.That(tool.HasDetails, Is.True, "参数可在展开态查看。");
        Assert.That(group.Items[^1], Is.SameAs(tool), "运行中条目位于流式正文之后的组尾。");
        Assert.That(page.Status, Is.EqualTo("工具执行中"), "底栏保留“工具执行中”状态语义。");
        Assert.That(page.IsAwaitingResponse, Is.False, "工具活动即视为已有响应。");
        Assert.That(page.ResidentBodyBytes, Is.Zero, "运行中占位尚无历史正文，不提前计入正文字节。");

        // 流式正文与工具先后落盘：占位按 InvocationId 迁移到正式键并原地落定，不新增第二条工具行。
        // The streamed body and the tool are recorded in turn: the placeholder migrates to the formal invocation key
        // and settles in place without a second tool row.
        page.ApplyLiveEvent(new DesktopEvent("history", "run",
                                             History : History("process-1", "run", SessionHistoryKind.Process, "checking files") with
                                             {
                                                 Sequence = 5
                                             }));
        page.ApplyLiveEvent(new DesktopEvent("history", "run",
                                             History : ToolFact("tool-1", 6, "run", "call-00000001", "call-1", "read_file",
                                                                "contents")));

        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().Single(), Is.SameAs(group));
        var settled = group.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(settled, Is.SameAs(tool), "同一条目原地落定。");
        Assert.That(settled.IsSucceeded, Is.True);
        Assert.That(settled.IsRunning, Is.False);
        Assert.That(settled.StatusText, Is.EqualTo("已完成"));
        Assert.That(settled.ResultText, Is.EqualTo("contents"));
        Assert.That(settled.Seq, Is.EqualTo(6));
        Assert.That(settled.CallId, Is.EqualTo("run:call-00000001"), "淘汰与去重按正式键登记。");
        Assert.That(group.Items.OfType<MessageItemViewModel>().Single().Seq, Is.EqualTo(5));
        Assert.That(group.Items[0], Is.InstanceOf<MessageItemViewModel>());
        Assert.That(group.Items[1], Is.SameAs(settled), "流式正文被真实过程条目替换后仍位于工具之前。");
        Assert.That(page.ResidentRecordCount, Is.EqualTo(3), "落定后按真实记录计入预算：组本身加两条记录。");
        Assert.That(page.ResidentBodyBytes, Is.GreaterThan(0));
        Assert.That(group.ResidentBodyBytes, Is.EqualTo(page.ResidentBodyBytes), "正文字节同时登记到组上限。");

        // 同一事实经历史路径重放：按稳定历史 ID 去重，不产生重复工具行。
        // Replaying the same fact through the history path deduplicates by stable history id.
        page.ApplyHistory(ToolFact("tool-1", 6, "run", "call-00000001", "call-1", "read_file", "contents"));
        Assert.That(group.Items.OfType<ToolActivityItemViewModel>().Count(), Is.EqualTo(1));
        page.SortTimeline();
        Assert.That(group.Items[1], Is.SameAs(settled));
    }

    [Test]
    public async Task RepeatedCallIdsAcrossRoundsSettleEachRunningPlaceholderSeparately()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run", "运行中"));
        page.ApplyLiveEvent(ToolStarted("run", "call-1", "read_file", """{"path":"a.txt"}"""));
        page.ApplyLiveEvent(new DesktopEvent("history", "run",
                                             History : ToolFact("tool-1", 2, "run", "call-00000001", "call-1", "read_file",
                                                                "first")));
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        var first = group.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(first.IsSucceeded, Is.True);

        // 第二轮复用同一 CallId：新占位独立登记，不会被已结算的历史条目误合并。
        // The second round reuses the call id: the new placeholder is registered separately and never merges into the
        // settled history row.
        page.ApplyLiveEvent(ToolStarted("run", "call-1", "read_file", """{"path":"b.txt"}"""));
        var tools = group.Items.OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(tools, Has.Length.EqualTo(2));
        Assert.That(tools[1].IsRunning, Is.True);
        Assert.That(tools[1].CallId, Is.EqualTo("run:call-1"));
        Assert.That(tools[0], Is.SameAs(first));

        page.ApplyLiveEvent(new DesktopEvent("history", "run",
                                             History : ToolFact("tool-2", 7, "run", "call-00000009", "call-1", "read_file",
                                                                "second")));
        tools = group.Items.OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(tools, Has.Length.EqualTo(2));
        Assert.That(tools[0], Is.SameAs(first));
        Assert.That(tools[1].IsSucceeded, Is.True);
        Assert.That(tools[1].CallId, Is.EqualTo("run:call-00000009"));
        Assert.That(tools[1].ResultText, Is.EqualTo("second"));
        Assert.That(tools.Select(item => item.Seq), Is.EqualTo(new long[] { 2, 7 }));
    }

    [Test]
    public async Task RunEndConvergesAStartedToolWithoutResultRecordToUnknown()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               entered = Signal();
        var               release = Signal();
        fixture.ClientFactory = (_, _) => new Model(entered, release);
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, fixture.Factory, fixture.First);
        page.Draft = "run with an abandoned tool";
        await page.SendAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 工具开始事件到达，但运行结束时仍没有对应的结果记录。
        // A started event arrives, yet the run ends without a matching result record.
        page.ApplyLiveEvent(new DesktopEvent("tool-started", null, "工具执行中",
                                             ToolStart : new DesktopToolStart("call-orphan", "read_file", """{"path":"x"}""",
                                                                              null, null, null, null)));
        var group  = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        var orphan = group.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(orphan.IsRunning, Is.True);
        Assert.That(group.IsRunning, Is.True);

        release.SetResult();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(orphan.IsRunning, Is.False, "运行结束后不永久停留在“运行中…”。");
        Assert.That(orphan.Status, Is.EqualTo(ToolActivityStatus.Unknown));
        Assert.That(orphan.StatusText, Is.EqualTo("结果未知"));
        Assert.That(orphan.ErrorReason, Does.Contain("未收到此调用的结果记录"));
        Assert.That(group.IsRunning || group.IsExpanded, Is.False, "运行完成后按既有规则收起过程组。");
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(item => item.Items)
                          .OfType<ToolActivityItemViewModel>().All(item => !item.IsRunning), Is.True);
    }

    [Test]
    public async Task SettledRunningPlaceholderSurvivesEvictionAndReplaysFromHistory()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run", "运行中"));
        page.ApplyLiveEvent(ToolStarted("run", "call-1", "read_file", """{"path":"a.txt"}"""));
        var fact = ToolFact("tool-1", 3, "run", "call-00000001", "call-1", "read_file", "contents");
        page.ApplyLiveEvent(new DesktopEvent("history", "run", History : fact));
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();

        // 淘汰按正式键清理索引；之后重放事实必须能重建完整条目，而不是找不到运行中占位。
        // Eviction clears the index by the formal key; replaying the fact afterwards must rebuild the complete row
        // instead of missing the running placeholder.
        typeof(SessionViewModel).GetMethod("EvictTopLevel", BindingFlags.Instance | BindingFlags.NonPublic)!
                                .Invoke(page, [group]);
        Assert.That(page.Items, Is.Empty);
        page.ApplyHistoryBatch([fact]);
        group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        var replayed = group.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(replayed.IsSucceeded, Is.True);
        Assert.That(replayed.ResultText, Is.EqualTo("contents"));
        Assert.That(replayed.CallId, Is.EqualTo("run:call-00000001"));
        Assert.That(replayed.Seq, Is.EqualTo(3));
    }

    [Test]
    public async Task DesktopEventSinkProjectsToolStartedWithRedactedDisplayFields()
    {
        var events = new List<DesktopEvent>();
        var sink   = new DesktopEventSink(update =>
        {
            events.Add(update);
            return ValueTask.CompletedTask;
        }, new Dictionary<string, string> { ["fixture"] = "fixture-secret-key" }, false);
        var preparation = new ToolPreparation
        {
            ToolName   = "mcp_call",
            CallId     = "call-7",
            Arguments  = new JsonObject { ["command"] = "echo fixture-secret-key" },
            Capability = ToolCapabilities.McpCall,
            Summary    = "mcp call: server \"fixture-server\" tool \"lookup\" -> https://mcp.invalid/v1?k=fixture-secret-key",
            ExternalCallTarget = new ExternalCallTarget("fixture-server", "lookup",
                                                        new Uri("https://mcp.invalid/v1?k=fixture-secret-key"))
        };

        await sink.PublishAsync(new HostEvent { Kind = HostEventKind.ToolStarted, RunId = "run-1", Payload = preparation },
                                CancellationToken.None);

        var projected = events.Single();
        Assert.That(projected.Kind, Is.EqualTo("tool-started"));
        Assert.That(projected.RunId, Is.EqualTo("run-1"));
        Assert.That(projected.Text, Is.EqualTo("工具执行中"));
        Assert.That(projected.ToolStart, Is.Not.Null);
        var start = projected.ToolStart!;
        Assert.That(start.CallId, Is.EqualTo("call-7"));
        Assert.That(start.ToolName, Is.EqualTo("mcp_call"));
        Assert.That(start.Capability, Is.EqualTo(ToolCapabilities.McpCall));
        Assert.That(start.ArgumentsJson, Does.Contain("echo [REDACTED]").And.Not.Contain("fixture-secret-key"));
        Assert.That(start.Summary, Does.Contain("\"fixture-server\"").And.Not.Contain("fixture-secret-key"));
        Assert.That(start.McpServerId, Is.EqualTo("fixture-server"));
        Assert.That(start.McpOriginalToolName, Is.EqualTo("lookup"));

        // 负载不是准备计划时退回底栏状态事件，不丢失“工具执行中”语义。
        // Without a preparation payload it falls back to the status event, keeping the "tool running" wording.
        await sink.PublishAsync(new HostEvent { Kind = HostEventKind.ToolStarted, RunId = "run-1", Payload = "other" },
                                CancellationToken.None);
        Assert.That(events[^1].Kind, Is.EqualTo("state"));
        Assert.That(events[^1].Text, Is.EqualTo("工具执行中"));
        Assert.That(events[^1].ToolStart, Is.Null);
    }

    [Test]
    public async Task ToolStartedIsABoundaryEventThatWaitsForStreamedText()
    {
        var frame   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = new List<DesktopEvent[]>();
        var batcher = new StreamingEventBatcher(updates =>
        {
            batches.Add(updates.ToArray());
            return ValueTask.CompletedTask;
        }, () =>
        {
            entered.TrySetResult();
            return frame.Task;
        });
        await batcher.PublishAsync(new DesktopEvent("reasoning", "run", "thinking "));
        await batcher.PublishAsync(new DesktopEvent("text", "run", "checking"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var boundary = batcher.PublishAsync(ToolStarted("run", "call-1", "read_file", "{}")).AsTask();
        Assert.That(boundary.IsCompleted, Is.False, "工具开始事件等待前文流式文本上屏。");
        frame.SetResult();
        await boundary.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(batches, Has.Count.EqualTo(2));
        Assert.That(batches[0].Select(update => update.Kind), Is.EqualTo(new[] { "reasoning", "text" }));
        Assert.That(batches[1][0].Kind, Is.EqualTo("tool-started"));
        await batcher.FlushAsync();
    }

    [Test]
    public async Task SettlingRunningToolViaLiveEventRefreshesSegmentInPlaceWithoutRebuild()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run", "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("reasoning", "run", "thinking"));
        page.ApplyLiveEvent(ToolStarted("run", "call-1", "read_file", """{"path":"a.txt"}"""));

        var group   = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        var segment = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
        Assert.That(group.IsExpanded, Is.True);
        Assert.That(segment.IsExpanded, Is.True);
        Assert.That(segment.SummaryText, Does.Contain("运行中"));
        var buildCountBeforeSettle = group.SegmentBuildCount;

        page.ApplyLiveEvent(new DesktopEvent("history", "run",
                                             History : ToolFact("tool-1", 2, "run", "call-00000001", "call-1",
                                                                "read_file", "contents")));

        Assert.That(group.SegmentBuildCount, Is.EqualTo(buildCountBeforeSettle),
                    "运行中工具落定只原地刷新所属分段，不触发整组重建。");
        Assert.That(segment.IsExpanded, Is.False, "工具落定后分段按规则自动收起。");
        Assert.That(segment.HasRunningTool, Is.False);
        Assert.That(segment.SummaryText, Does.Not.Contain("运行中"));
    }

    [Test]
    public async Task HistoryReplayWithSameRunAndCallIdDoesNotSettleRunningPlaceholder()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = Page(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyLiveEvent(new DesktopEvent("state", "run", "运行中"));
        page.ApplyLiveEvent(ToolStarted("run", "call-1", "read_file", """{"path":"a.txt"}"""));
        var group   = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        var running = group.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(running.IsRunning, Is.True);

        // 历史路径（非实时）重放同一 Run、同一 CallId 的旧工具记录：不得结算正在运行的新占位。
        // A non-live history replay of an old tool record with the same run and call id must not settle the live row.
        page.ApplyHistory(ToolFact("tool-old", 1, "run", "call-legacy", "call-1", "read_file", "old contents"));
        var nodes = group.Items.OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(nodes, Has.Length.EqualTo(2), "历史重放新增独立的历史条目，不改写运行中占位。");
        Assert.That(running.IsRunning, Is.True, "运行中占位不被历史重放误结算。");
        Assert.That(nodes[0], Is.Not.SameAs(running));

        page.ApplyLiveEvent(new DesktopEvent("history", "run",
                                             History : ToolFact("tool-new", 4, "run", "call-00000002", "call-1",
                                                                "read_file", "new contents")));
        Assert.That(running.IsRunning, Is.False);
        Assert.That(running.ResultText, Is.EqualTo("new contents"));
        Assert.That(group.Items.OfType<ToolActivityItemViewModel>().Count(), Is.EqualTo(2));
    }

    [Test]
    public async Task BlockingToolShowsRunningRowAndSettlesInPlaceByInvocationId()
    {
        using var         root    = new TestTempDir();
        var               fixture = await Fixture.CreateAsync(root.Root);
        var               entered = Signal();
        var               release = Signal();
        var               client  = new BlockingToolModel();
        var               tool    = new BlockingTool(entered, release);
        SessionViewModel? page    = null;
        var               batcher = new StreamingEventBatcher(updates =>
        {
            foreach (var update in updates) page!.ApplyLiveEvent(update);
            return ValueTask.CompletedTask;
        });
        var sink = new DesktopEventSink(update => batcher.PublishAsync(update), new Dictionary<string, string>(), false);
        await using var manager = new DesktopSessionManager();
        var             session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.First, Fixture.Identity);
        var             options = new AgentOptions
        {
            Model = "offline", MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 10,
            Context = new ContextOptions()
        };
        await using var contentStore = new SessionContentIncrementalStore(await DesktopSessionHistory.DatabaseAsync(fixture.Store));
        using var writer = SessionContentIsolatedRuntime.CreateLockedWriter(contentStore, session.Id);
        using var host = new ChatSessionHost(session, new ConversationContext(new ContextOptions()), options, client,
                                             new ToolRegistry([tool]), "offline test prompt", events : sink,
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
        page.Draft = "run the blocking tool";
        var sending = page.SendAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var group   = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        var toolRow = group.Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(toolRow.IsRunning, Is.True, "工具阻塞执行期间时间线即可见运行中条目。");
        Assert.That(toolRow.Status, Is.EqualTo(ToolActivityStatus.Running));
        Assert.That(group.IsExpanded, Is.True);

        release.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(20));
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        await batcher.FlushAsync();

        var settled = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(item => item.Items)
                            .OfType<ToolActivityItemViewModel>().ToArray();
        Assert.That(settled, Has.Length.EqualTo(1), "落定后仍只有一条工具项。");
        Assert.That(settled[0], Is.SameAs(toolRow), "同一条目按 InvocationId 原地落定。");
        Assert.That(settled[0].IsSucceeded, Is.True);
        Assert.That(settled[0].IsRunning, Is.False);
        Assert.That(tool.ExecuteCount, Is.EqualTo(1), "阻塞工具只执行一次。");
    }

    private static DesktopEvent ToolStarted(string runId, string callId, string name, string arguments) =>
        new("tool-started", runId, "工具执行中", ToolStart : new DesktopToolStart(callId, name, arguments, null, null, null, null));

    private sealed class BlockingToolModel : IChatCompletionClient
    {
        private int _requests;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
                                                                     [EnumeratorCancellation]
                                                                     CancellationToken cancellationToken)
        {
            if (_requests++ == 0)
            {
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-blocking",
                    ToolCallFunctionName   = "blocking_probe",
                    ToolCallArgumentsDelta = "{}"
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "tool done" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class BlockingTool(TaskCompletionSource entered, TaskCompletionSource release) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name        = "blocking_probe",
            Description = "An offline tool that blocks until the test releases it.",
            Parameters  = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) =>
            new()
            {
                ToolName   = Definition.Name,
                CallId     = call.Id,
                Arguments  = new JsonObject(),
                Capability = "filesystem.read",
                Summary    = "blocking probe"
            };

        public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return new ToolResult { Succeeded = true, Content = "blocking result" };
        }
    }

    // ---------- P0-A / P0-B：空白思考收口与历史工具持久化摘要 ----------

    [TestCase(" ")]
    [TestCase("\n")]
    [TestCase("\u00A0")]
    [TestCase("\u3000")]
    public void DeferredBlankReasoning_ClearsHasReasoningAndCollapsesProjection(string text)
    {
        var message = new MessageItemViewModel(
            new ConversationMessage(1, "m-1", MessageRole.Assistant, "body", DateTimeOffset.UnixEpoch,
                                    Reasoning : " "));
        message.DeferReasoning(() => Task.FromResult<string?>(text));
        var projection = message.GetProcessReasoningProjection();
        Assert.That(projection, Is.Not.Null);
        Assert.That(message.HasReasoning, Is.True);
        Assert.That(projection!.HasReasoning, Is.True);

        projection.ToggleReasoningCommand.Execute(null);
        Assert.That(() => message.HasReasoning, Is.False.After(1000, 10));
        Assert.That(message.IsReasoningExpanded, Is.False);
        Assert.That(message.HasVisibleReasoning, Is.False);
        Assert.That(message.ReasoningSummary, Is.Null);
        Assert.That(message.IsReasoningProjected, Is.False);
        Assert.That(projection.HasReasoning, Is.False);
        Assert.That(projection.HasVisibleReasoning, Is.False);
        Assert.That(projection.IsReasoningExpanded, Is.False);
        Assert.That(projection.ReasoningBodyContent, Is.Null);
    }

    [TestCase("想")]
    [TestCase(".")]
    public void DeferredSingleCharacterReasoning_StaysVisibleWithoutCollapse(string text)
    {
        var message = new MessageItemViewModel(
            new ConversationMessage(1, "m-2", MessageRole.Assistant, "body", DateTimeOffset.UnixEpoch));
        message.DeferReasoning(() => Task.FromResult<string?>(text));
        message.ToggleReasoningCommand.Execute(null);
        Assert.That(() => message.Reasoning, Is.EqualTo(text).After(1000, 10));
        Assert.That(message.HasReasoning, Is.True);
        Assert.That(message.HasVisibleReasoning, Is.True);
        Assert.That(message.IsReasoningExpanded, Is.True);
        Assert.That(message.ReasoningDisplayText, Is.EqualTo(text));
    }

    [Test]
    public void HistoryToolSummary_UsesPersistedSummaryBeforeArgumentsLoadAndDerivedFormatAfterLoad()
    {
        var activity = new ToolActivity(1, "r-1:inv-1", "shell", null, ToolActivityStatus.Succeeded,
                                        "ok", null, DateTimeOffset.UnixEpoch)
        {
            Summary = "历史持久化摘要"
        };
        var tool = new ToolActivityItemViewModel(activity);
        var loads = 0;
        tool.DeferArguments(() =>
        {
            loads++;
            return Task.FromResult<string?>("""{"command":"echo hi"}""");
        });

        Assert.That(tool.SummaryText, Is.EqualTo("历史持久化摘要"));
        Assert.That(loads, Is.Zero, "折叠态绝不触发参数正文批量读取。");
        tool.IsExpanded = true;
        Assert.That(loads, Is.EqualTo(1));
        Assert.That(tool.SummaryText, Is.EqualTo("echo hi"),
                    "参数加载完成后使用 ToolCallText.GetSummary 的专用格式。");
    }

    [Test]
    public void HistoryToolSummary_FallsBackToPersistedSummaryAndPreservesErrorAndDiffPriority()
    {
        var persisted = new ToolActivityItemViewModel(
            new ToolActivity(1, "r-1:inv-1", "shell", "\n{}", ToolActivityStatus.Succeeded,
                             null, null, DateTimeOffset.UnixEpoch) { Summary = "回退摘要" });
        Assert.That(persisted.SummaryText, Is.EqualTo("回退摘要"), "参数推导为空时回退持久化摘要。");
        Assert.That(persisted.SummaryText, Does.Not.Contain("·"));

        var empty = new ToolActivityItemViewModel(
            new ToolActivity(2, "r-1:inv-2", "shell", null, ToolActivityStatus.Succeeded,
                             null, null, DateTimeOffset.UnixEpoch));
        Assert.That(empty.SummaryText, Is.Empty, "确实无摘要时折叠行摘要为空，不显示分隔点。");

        var failed = new ToolActivityItemViewModel(
            new ToolActivity(3, "r-1:inv-3", "shell", null, ToolActivityStatus.Failed,
                             null, "命令被拒绝\n第二行", DateTimeOffset.UnixEpoch) { Summary = "历史摘要" });
        Assert.That(failed.SummaryText, Is.EqualTo("命令被拒绝"), "失败原因优先于持久化摘要。");

        var todo = new ToolActivityItemViewModel(
            new ToolActivity(4, "r-1:inv-4", "todo_write", """{"todos":[]}""", ToolActivityStatus.Succeeded,
                             null, null, DateTimeOffset.UnixEpoch) { Summary = "历史摘要" }, "新增 1 项");
        Assert.That(todo.SummaryText, Does.EndWith("· 新增 1 项"), "todo_write diff 段拼接优先级保留。");
    }
}
