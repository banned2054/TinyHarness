using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         针对第二轮 Review 发现的 P1-1（幂等重试不重放、跨驱动共享账本）、P1-2（协议边界跨 Run 绕过与多轮推进）、
///         P1-3（派发前持久化身份/能力/阻断复核）、P2-1（单侧缺失严审）与 P2-2（真实旧 JSONL 意图去重证据）的测试集。
///     </para>
///     <para>
///         Tests for Round-2 review findings: P1-1 (idempotent replay never re-dispatches, shared ledger across drivers),
///         P1-2 (cross-Run protocol boundary bypass & multi-round), P1-3 (pre-dispatch identity/capability/block checks),
///         P2-1 (strict one-sided missing InvocationId), and P2-2 (real legacy JSONL intent-deduplication evidence).
///     </para>
/// </summary>
public sealed class R1ARound2RegressionTests
{
    private const string SessionId = "66666666666666666666666666666666";

    private static ReferenceContractStateMachine CreatePreparedStore(
        params (string InvId, string CallId, string Tool, string Cap, bool Se, ToolAuthorizationStatus Auth)[] calls)
    {
        var sm = new ReferenceContractStateMachine();
        var init = new List<ContractEvent>
        {
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent("t1", "work"),
            new RunStartedEvent("t1", "r1", 1),
            new ProtocolMessageAppendedEvent("r1", 0, "System"),
            new ProtocolMessageAppendedEvent("r1", 1, "User")
        };
        for (var i = 0; i < calls.Length; i++)
        {
            var c = calls[i];
            init.Add(new ToolDeclaredEvent("t1", "r1", c.InvId, c.CallId, i, c.Tool, $"d-{i}"));
            if (!string.IsNullOrEmpty(c.Cap))
                init.Add(new ToolPreparedEvent("t1", "r1", c.InvId, c.CallId, c.Tool, c.Cap, c.Se, $"p-{i}"));
            if (c.Auth != ToolAuthorizationStatus.None)
                init.Add(new ToolAuthorizedEvent("t1", "r1", c.InvId, c.Auth, c.Auth.ToString()));
        }
        sm.Commit(new ContractCommitRequest(SessionId, "c-init", init));
        return sm;
    }

    // --- P1-1: 幂等提交与跨驱动共享账本（A～F + 同 ToolName 多调用） ---

    [Test]
    public void P1_1_SameAndCrossDriverReplay_NeverReplaysExternalToolsAcrossAllFaultAndTerminalStates()
    {
        // A & B + 同 ToolName 两个不同调用：按 InvocationId 独立计数，同驱动与新驱动重复提交总计保持各 1 次。
        var smAB     = CreatePreparedStore(
            ("inv-1", "c1", "apply_patch", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed),
            ("inv-2", "c2", "apply_patch", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed));
        var ledgerAB = new SimulatedExternalToolLedger();
        var drv1     = new ContractToolExecutionDriver(smAB, ledgerAB);
        var callsAB  = new[]
        {
            new ContractToolExecutionDriver.SimulatedCall("inv-1", "c1", "apply_patch", "filesystem.write", true),
            new ContractToolExecutionDriver.SimulatedCall("inv-2", "c2", "apply_patch", "filesystem.write", true)
        };
        drv1.ExecuteRound(SessionId, "t1", "r1", 2, callsAB);
        drv1.ExecuteRound(SessionId, "t1", "r1", 2, callsAB); // A: 同驱动重复
        new ContractToolExecutionDriver(smAB, ledgerAB).ExecuteRound(SessionId, "t1", "r1", 2, callsAB); // B: 新驱动同 CommitId
        new ContractToolExecutionDriver(smAB, ledgerAB).ExecuteRound(SessionId, "t1", "r1", 2, callsAB, commitIdPrefix : "alt-"); // 新驱动不同 CommitId
        Assert.That(ledgerAB.GetCountByInvocation("r1", "inv-1"), Is.EqualTo(1));
        Assert.That(ledgerAB.GetCountByInvocation("r1", "inv-2"), Is.EqualTo(1));
        Assert.That(ledgerAB.GetCountByToolName("apply_patch"), Is.EqualTo(2));

        // C: 事务 A 已持久化但响应丢失 -> 新驱动恢复并重提，总执行次数保持 0。
        var smC     = CreatePreparedStore(("inv-1", "c1", "apply_patch", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed));
        var ledgerC = new SimulatedExternalToolLedger();
        var callsC  = new[] { new ContractToolExecutionDriver.SimulatedCall("inv-1", "c1", "apply_patch", "filesystem.write", true) };
        new ContractToolExecutionDriver(smC, ledgerC).ExecuteRound(SessionId, "t1", "r1", 2, callsC,
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.TxALostResponseAfterCommit, "inv-1"));
        new ContractToolExecutionDriver(smC, ledgerC).ExecuteRound(SessionId, "t1", "r1", 2, callsC);
        Assert.That(ledgerC.TotalExecutions, Is.Zero);
        Assert.That(smC.RebuildFromCommittedEvents().NeedsInspection, Is.True);

        // D: 工具执行后事务 B 失败 -> 新驱动重试，总执行次数保持 1，UnknownResult 不得消失。
        var smD     = CreatePreparedStore(("inv-1", "c1", "apply_patch", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed));
        var ledgerD = new SimulatedExternalToolLedger();
        var callsD  = new[] { new ContractToolExecutionDriver.SimulatedCall("inv-1", "c1", "apply_patch", "filesystem.write", true) };
        new ContractToolExecutionDriver(smD, ledgerD).ExecuteRound(SessionId, "t1", "r1", 2, callsD,
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.TxBFailBeforeCommit, "inv-1"));
        new ContractToolExecutionDriver(smD, ledgerD).ExecuteRound(SessionId, "t1", "r1", 2, callsD);
        Assert.That(ledgerD.GetCountByInvocation("r1", "inv-1"), Is.EqualTo(1));
        Assert.That(smD.RebuildFromCommittedEvents().Invocations[new ToolInvocationKey(SessionId, "r1", "inv-1")].Outcome,
                    Is.EqualTo(ToolOutcomeState.UnknownResult));

        // E: 事务 B 已提交但响应丢失 -> 新驱动重试，总执行次数保持 1。
        var smE     = CreatePreparedStore(("inv-1", "c1", "apply_patch", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed));
        var ledgerE = new SimulatedExternalToolLedger();
        var callsE  = new[] { new ContractToolExecutionDriver.SimulatedCall("inv-1", "c1", "apply_patch", "filesystem.write", true) };
        new ContractToolExecutionDriver(smE, ledgerE).ExecuteRound(SessionId, "t1", "r1", 2, callsE,
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.TxBLostResponseAfterCommit, "inv-1"));
        new ContractToolExecutionDriver(smE, ledgerE).ExecuteRound(SessionId, "t1", "r1", 2, callsE);
        Assert.That(ledgerE.GetCountByInvocation("r1", "inv-1"), Is.EqualTo(1));

        // F: 已 KnownNotStarted 调用重复提交 -> 总执行次数保持 0。
        var smF     = CreatePreparedStore(("inv-1", "c1", "apply_patch", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed));
        var ledgerF = new SimulatedExternalToolLedger();
        var callsF  = new[] { new ContractToolExecutionDriver.SimulatedCall("inv-1", "c1", "apply_patch", "filesystem.write", true) };
        new ContractToolExecutionDriver(smF, ledgerF).ExecuteRound(SessionId, "t1", "r1", 2, callsF,
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.CancelAfterTxABeforeDispatch, "inv-1"));
        new ContractToolExecutionDriver(smF, ledgerF).ExecuteRound(SessionId, "t1", "r1", 2, callsF);
        Assert.That(ledgerF.TotalExecutions, Is.Zero);
    }

    // --- P1-2: 协议完整边界跨 Run 绕过、超大数拒绝与同 Run 多轮推进 ---

    [Test]
    public void P1_2_ProtocolBoundary_RejectsCrossRunBypassAndHugeCounts_AndSupportsMultiRoundSameRun()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-runA", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent("t1", "first"),
            new RunStartedEvent("t1", "run-a", 1),
            new ProtocolMessageAppendedEvent("run-a", 0, "System"),
            new ProtocolMessageAppendedEvent("run-a", 1, "User"),
            new ProtocolBoundaryAdvancedEvent(2, "run-a"),
            new RunFinishedEvent("t1", "run-a", "Completed")
        ]));

        // Run B 启动并进入第一轮未结算工具。
        sm.Commit(new ContractCommitRequest(SessionId, "c-runB-r1-start", [
            new TurnCreatedEvent("t2", "two rounds"),
            new RunStartedEvent("t2", "run-b", 1),
            new ProtocolMessageAppendedEvent("run-b", 2, "User"),
            new ProtocolMessageAppendedEvent("run-b", 3, "Assistant", DeclaredCallIds : ["c1"]),
            new ToolDeclaredEvent("t2", "run-b", "inv-1", "c1", 0, "apply_patch", "d1"),
            new ToolPreparedEvent("t2", "run-b", "inv-1", "c1", "apply_patch", "filesystem.write", true, "p1"),
            new ToolAuthorizedEvent("t2", "run-b", "inv-1", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        var beforePos = sm.LastCommitPosition;

        // 1. 指向已完成旧 Run A 推进 → 拒绝。
        var exFinished = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-bad-runA", [new ProtocolBoundaryAdvancedEvent(3, "run-a")])));
        Assert.That(exFinished!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));

        // 2. 指向不存在的 Run → 拒绝。
        var exUnknown = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-bad-unknown", [new ProtocolBoundaryAdvancedEvent(3, "run-ghost")])));
        Assert.That(exUnknown!.Kind, Is.EqualTo(ContractErrorKind.UnknownSessionOrRun));

        // 3. 任意超大数量 → 拒绝（即使在结算后也无法越过真实消息数）。
        var exHuge = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-bad-huge", [new ProtocolBoundaryAdvancedEvent(99, "run-b")])));
        Assert.That(exHuge!.Kind, Is.EqualTo(ContractErrorKind.InvalidProtocolBoundary));
        Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(2));

        // 4. 同 Run 连续两轮工具调用均合法推进：第 1 轮 TxA 合法携带轮前完整前缀 3 -> 结算推进至 5 -> 第 2 轮 TxA 携带 5 -> 结算推进至 7。
        sm.Commit(new ContractCommitRequest(SessionId, "c-runB-r1-txa", [
            new ToolExecutionIntentCommittedEvent("t2", "run-b", "inv-1", "c1", "apply_patch", "filesystem.write", true, 3, "r1")
        ]));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(3));

        sm.Commit(new ContractCommitRequest(SessionId, "c-runB-r1-txb", [
            new ToolConfirmedResultEvent("t2", "run-b", "inv-1", true, "ok1"),
            new ProtocolMessageAppendedEvent("run-b", 4, "Tool", ToolCallId : "c1"),
            new ProtocolBoundaryAdvancedEvent(5, "run-b")
        ]));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(5));

        sm.Commit(new ContractCommitRequest(SessionId, "c-runB-r2-start", [
            new ProtocolMessageAppendedEvent("run-b", 5, "Assistant", DeclaredCallIds : ["c2"]),
            new ToolDeclaredEvent("t2", "run-b", "inv-2", "c2", 0, "write_file", "d2"),
            new ToolPreparedEvent("t2", "run-b", "inv-2", "c2", "write_file", "filesystem.write", true, "p2"),
            new ToolAuthorizedEvent("t2", "run-b", "inv-2", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once"),
            new ToolExecutionIntentCommittedEvent("t2", "run-b", "inv-2", "c2", "write_file", "filesystem.write", true, 5, "r2")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-runB-r2-txb", [
            new ToolConfirmedResultEvent("t2", "run-b", "inv-2", true, "ok2"),
            new ProtocolMessageAppendedEvent("run-b", 6, "Tool", ToolCallId : "c2"),
            new ProtocolBoundaryAdvancedEvent(7, "run-b")
        ]));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(7));
    }

    // --- P1-3: 派发前身份、能力、授权、Run 状态与既有检查阻断全量复核（8 场景，执行次数全为 0） ---

    [Test]
    public void P1_3_PreDispatchVerification_RejectsAllEightTamperedOrBlockedPathsWithZeroExecutions()
    {
        var ledger = new SimulatedExternalToolLedger();

        // 1-4: 驱动输入伪造 SideEffects=false / Capability=filesystem.read / ToolName / CallId 错配。
        var sm1 = CreatePreparedStore(("inv-1", "c1", "write_file", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed));
        var d1  = new ContractToolExecutionDriver(sm1, ledger);
        Assert.Throws<ContractViolationException>(() => d1.ExecuteRound(SessionId, "t1", "r1", 2,
            [new ContractToolExecutionDriver.SimulatedCall("inv-1", "c1", "write_file", "filesystem.write", false)]));
        Assert.Throws<ContractViolationException>(() => d1.ExecuteRound(SessionId, "t1", "r1", 2,
            [new ContractToolExecutionDriver.SimulatedCall("inv-1", "c1", "write_file", "filesystem.read", false)]));
        Assert.Throws<ContractViolationException>(() => d1.ExecuteRound(SessionId, "t1", "r1", 2,
            [new ContractToolExecutionDriver.SimulatedCall("inv-1", "c1", "read_file", "filesystem.write", true)]));
        Assert.Throws<ContractViolationException>(() => d1.ExecuteRound(SessionId, "t1", "r1", 2,
            [new ContractToolExecutionDriver.SimulatedCall("inv-1", "c_wrong", "write_file", "filesystem.write", true)]));

        // 5: 显式拒绝调用。
        var smDeny = CreatePreparedStore(("inv-d", "cd", "write_file", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyDenied));
        Assert.Throws<ContractViolationException>(() => new ContractToolExecutionDriver(smDeny, ledger).ExecuteRound(
            SessionId, "t1", "r1", 2, [new ContractToolExecutionDriver.SimulatedCall("inv-d", "cd", "write_file", "filesystem.write", true)]));

        // 6: 尚未准备调用。
        var smUnprep = CreatePreparedStore(("inv-u", "cu", "write_file", "", false, ToolAuthorizationStatus.None));
        Assert.Throws<ContractViolationException>(() => new ContractToolExecutionDriver(smUnprep, ledger).ExecuteRound(
            SessionId, "t1", "r1", 2, [new ContractToolExecutionDriver.SimulatedCall("inv-u", "cu", "write_file", "filesystem.write", true)]));

        // 7: Run 已结束。
        var smFin = CreatePreparedStore(("inv-f", "cf", "write_file", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed));
        smFin.Commit(new ContractCommitRequest(SessionId, "c-fin", [new RunFinishedEvent("t1", "r1", "Completed")]));
        Assert.Throws<ContractViolationException>(() => new ContractToolExecutionDriver(smFin, ledger).ExecuteRound(
            SessionId, "t1", "r1", 2, [new ContractToolExecutionDriver.SimulatedCall("inv-f", "cf", "write_file", "filesystem.write", true)]));

        // 8: 既有未确认 UnknownResult 阻断新的副作用派发。
        var smBlk = CreatePreparedStore(
            ("inv-prev", "cp", "apply_patch", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed),
            ("inv-next", "cn", "write_file", "filesystem.write", true, ToolAuthorizationStatus.ExplicitlyAllowed));
        smBlk.Commit(new ContractCommitRequest(SessionId, "c-prev-unk", [
            new ToolExecutionIntentCommittedEvent("t1", "r1", "inv-prev", "cp", "apply_patch", "filesystem.write", true, 2, "prev unknown")
        ]));
        Assert.Throws<ContractViolationException>(() => new ContractToolExecutionDriver(smBlk, ledger).ExecuteRound(
            SessionId, "t1", "r1", 2, [new ContractToolExecutionDriver.SimulatedCall("inv-next", "cn", "write_file", "filesystem.write", true)]));

        Assert.That(ledger.TotalExecutions, Is.Zero);
    }

    // --- P2-1: 单侧缺失 InvocationId 严格复核 ---

    [TestCase(null, "filesystem.read")]
    [TestCase("   ", "filesystem.read")]
    [TestCase("read_file", null)]
    [TestCase("list_files", "filesystem.read")]
    [TestCase("read_file", "filesystem.list")]
    public void P2_1_OneSidedMissingInvocationId_MissingOrConflictingFields_MustReject(string? toolName, string? capability)
    {
        var conv = new LegacyRunSnapshotConverter();
        conv.ConvertRunSnapshot("t1", new PersistedRun
        {
            Id = "r1", ModelSelectionRevision = 1, StartedUtc = DateTimeOffset.UtcNow,
            ToolCalls =
            [
                new PersistedToolCallRecord
                {
                    InvocationId = "inv-1", CallId = "call_ro", ToolName = "read_file",
                    Capability = "filesystem.read", SideEffects = false, Summary = "read",
                    State = nameof(ToolCallExecutionState.ConfirmedResult)
                }
            ]
        }, 2);

        var ex = Assert.Throws<ContractViolationException>(() =>
            conv.ConvertToolHistoryItem(new SessionHistoryItem
            {
                Id = "h1", SessionId = SessionId, TurnId = "t1", RunId = "r1",
                Kind = SessionHistoryKind.Tool, CallId = "call_ro", InvocationId = null,
                ToolName = toolName, Capability = capability,
                State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
            }, 3));

        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.ConflictingToolIdentity));
    }

    // --- P2-2: 真实旧 JSONL 写入器两连副作用调用的去重批次实测证据 ---

    [Test]
    public async Task P2_2_RealLegacyJsonlTwoSideEffectCalls_ProvesDeduplicatedIntentBatchAndIndependentReplay()
    {
        using var ws  = new TestTempDir();
        using var dir = new TestTempDir();
        var identity  = new SessionModelIdentity("legacy-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var options   = new AgentOptions { Model = "legacy-model", MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 };
        var client    = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls("write", 2, "call"));
        client.Enqueue(FakeChatClient.Text("both done"));
        var tool = new FakeTool("write");

        string sessionId;
        using (var host = new ChatSessionHost(ws.Root, identity, options, client, new ToolRegistry([tool]),
                                              "You are a test harness.",
                                              sessionWriterFactory : id => new SessionStoreWriter(dir.Root, id)))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("run two writes", CancellationToken.None);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(tool.ExecuteCount, Is.EqualTo(2));
        }

        // 解析磁盘上真实 JSONL 批次：验证第一笔意图含 session-state(executionIntent=true)，第二笔意图因去重省略 session-state。
        var logPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        var lines   = await File.ReadAllLinesAsync(logPath);
        var batches = lines.Where(l => !string.IsNullOrWhiteSpace(l))
                           .Select(l => JsonSerializer.Deserialize(l, SessionLogJsonContext.Default.SessionLogBatch)!)
                           .ToArray();

        var intentBatches = new List<(long Seq, bool HasSessionStateIntent, int UnknownCount)>();
        var converter     = new LegacyRunSnapshotConverter();
        var activeIntent  = false;
        string? activeRun = null;

        foreach (var batch in batches)
        {
            var batchIntentTrue  = false;
            var batchIntentFalse = false;
            foreach (var rec in batch.Records)
            {
                if (rec.Kind != "session-state") continue;
                var st = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogSessionState)!;
                if (st.ExecutionIntent) batchIntentTrue = true;
                else batchIntentFalse = true;
            }

            if (batchIntentTrue) activeIntent = true;
            if (batchIntentFalse) { activeIntent = false; activeRun = null; }

            foreach (var rec in batch.Records)
            {
                if (rec.Kind == "run")
                {
                    var logRun = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogRun)!;
                    var unknownCount = logRun.Run.ToolCalls?.Count(c => c.State == nameof(ToolCallExecutionState.UnknownResult)) ?? 0;
                    if (logRun.Run.Status is null && unknownCount > 0)
                        intentBatches.Add((batch.Sequence, batchIntentTrue, unknownCount));

                    var signal = batchIntentTrue
                        ? LegacyIntentSignal.ExplicitBatchIntent
                        : activeIntent && activeRun == logRun.Run.Id && logRun.Run.Status is null
                            ? LegacyIntentSignal.SameRunDeduplicatedIntent
                            : LegacyIntentSignal.None;
                    if (batchIntentTrue) activeRun = logRun.Run.Id;
                    converter.ConvertRunSnapshot(logRun.TurnId, logRun.Run, batch.Sequence, signal);
                }
                else if (rec.Kind == "history")
                {
                    var hist = rec.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)!;
                    if (hist.Kind == SessionHistoryKind.Tool)
                        converter.ConvertToolHistoryItem(hist, batch.Sequence);
                }
            }
        }

        // 真实磁盘证据：恰有 2 笔意图批次，第 1 笔显式带 session-state(executionIntent=true)，第 2 笔同 Run 去重省略 session-state。
        Assert.That(intentBatches.Count, Is.EqualTo(2));
        Assert.That(intentBatches[0].HasSessionStateIntent, Is.True);
        Assert.That(intentBatches[1].HasSessionStateIntent, Is.False);

        // 重开真实旧后端验证完整恢复无阻断。
        var read     = await SessionStoreReader.ReadAsync(dir.Root, sessionId, CancellationToken.None);
        var restored = SessionResume.Restore(read!, ws.Root, identity, "You are a test harness.");
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.Session.Turns.Single().Runs.Single().Result!.ToolCalls!.Count, Is.EqualTo(2));
    }

    // --- Round 3 P1-1: 完整协议边界必须验证具体切点（普通推进与事务 A 共用规则） ---

    private static ReferenceContractStateMachine CreateTwoToolCompletedProtocolRound(bool withRound2IntentTarget = false)
    {
        var sm = new ReferenceContractStateMachine();
        var events = new List<ContractEvent>
        {
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent("t1", "two tools"),
            new RunStartedEvent("t1", "r1", 1),
            new ProtocolMessageAppendedEvent("r1", 0, "System"),
            new ProtocolMessageAppendedEvent("r1", 1, "User"),
            new ProtocolBoundaryAdvancedEvent(2, "r1"),
            new ProtocolMessageAppendedEvent("r1", 2, "Assistant", DeclaredCallIds : ["cA", "cB"]),
            new ProtocolMessageAppendedEvent("r1", 3, "Tool", ToolCallId : "cA"),
            new ProtocolMessageAppendedEvent("r1", 4, "Tool", ToolCallId : "cB")
        };
        if (withRound2IntentTarget)
        {
            events.Add(new ToolDeclaredEvent("t1", "r1", "inv-next", "cNext", 0, "apply_patch", "d-next"));
            events.Add(new ToolPreparedEvent("t1", "r1", "inv-next", "cNext", "apply_patch", "filesystem.write", true, "p-next"));
            events.Add(new ToolAuthorizedEvent("t1", "r1", "inv-next", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once"));
        }
        sm.Commit(new ContractCommitRequest(SessionId, "c-init", events));
        return sm;
    }

    [Test]
    public void Round3_P1_1_NormalBoundaryAdvance_RejectsIncompleteCutPoints3And4_Accepts5()
    {
        var sm        = CreateTwoToolCompletedProtocolRound();
        var beforePos = sm.LastCommitPosition;

        // A & B: 位置 3 与 4 位于已完成的双工具组内部，不是合法完整协议切点。
        foreach (var badBoundary in new[] { 3, 4 })
        {
            var ex = Assert.Throws<ContractViolationException>(() =>
                sm.Commit(new ContractCommitRequest(SessionId, $"c-bad-{badBoundary}", [
                    new ProtocolBoundaryAdvancedEvent(badBoundary, "r1")
                ])));
            Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.InvalidProtocolBoundary));
            Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));
            Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(2));
            Assert.That(sm.RebuildFromCommittedEvents().CompleteProtocolBoundary, Is.EqualTo(2));
        }

        // C: 位置 5 为合法完整切点，推进成功。
        sm.Commit(new ContractCommitRequest(SessionId, "c-ok-5", [new ProtocolBoundaryAdvancedEvent(5, "r1")]));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(5));
        Assert.That(sm.RebuildFromCommittedEvents().CompleteProtocolBoundary, Is.EqualTo(5));
    }

    [Test]
    public void Round3_P1_1_TxAProtocolBoundary_RejectsIncompleteCutPoints3And4_Accepts5()
    {
        var sm        = CreateTwoToolCompletedProtocolRound(withRound2IntentTarget : true);
        var beforePos = sm.LastCommitPosition;
        var invKey    = new ToolInvocationKey(SessionId, "r1", "inv-next");

        // D & E: 事务 A 携带不完整切点 3 或 4 → 拒绝且不产生可靠执行意图。
        foreach (var badBoundary in new[] { 3, 4 })
        {
            var ex = Assert.Throws<ContractViolationException>(() =>
                sm.Commit(new ContractCommitRequest(SessionId, $"c-txa-bad-{badBoundary}", [
                    new ToolExecutionIntentCommittedEvent("t1", "r1", "inv-next", "cNext", "apply_patch",
                                                          "filesystem.write", true, badBoundary, "bad cut")
                ])));
            Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.InvalidProtocolBoundary));
            Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));
            Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(2));
            Assert.That(sm.GetRecoveryView().Invocations[invKey].HasDurableIntent, Is.False);
            Assert.That(sm.GetRecoveryView().Invocations[invKey].Outcome, Is.EqualTo(ToolOutcomeState.Pending));
            Assert.That(sm.RebuildFromCommittedEvents().Invocations[invKey].HasDurableIntent, Is.False);
        }

        // F: 事务 A 携带合法切点 5 → 成功。
        sm.Commit(new ContractCommitRequest(SessionId, "c-txa-ok-5", [
            new ToolExecutionIntentCommittedEvent("t1", "r1", "inv-next", "cNext", "apply_patch",
                                                  "filesystem.write", true, 5, "valid cut")
        ]));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(5));
        Assert.That(sm.GetRecoveryView().Invocations[invKey].HasDurableIntent, Is.True);
        Assert.That(sm.RebuildFromCommittedEvents().CompleteProtocolBoundary, Is.EqualTo(5));
    }

    [Test]
    public void Round3_P1_1_ConsecutiveTwoToolRounds_FirstRoundInternalCutPointsRemainInvalid()
    {
        var sm = CreateTwoToolCompletedProtocolRound();
        sm.Commit(new ContractCommitRequest(SessionId, "c-round2", [
            new ProtocolMessageAppendedEvent("r1", 5, "Assistant", DeclaredCallIds : ["cC", "cD"]),
            new ProtocolMessageAppendedEvent("r1", 6, "Tool", ToolCallId : "cC"),
            new ProtocolMessageAppendedEvent("r1", 7, "Tool", ToolCallId : "cD")
        ]));
        var beforePos = sm.LastCommitPosition;

        // 两轮完成后最大完整边界为 8；第一轮内部 3/4 与第二轮内部 6/7 均保持非法。
        foreach (var badBoundary in new[] { 3, 4, 6, 7 })
        {
            var ex = Assert.Throws<ContractViolationException>(() =>
                sm.Commit(new ContractCommitRequest(SessionId, $"c-2r-bad-{badBoundary}", [
                    new ProtocolBoundaryAdvancedEvent(badBoundary, "r1")
                ])));
            Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.InvalidProtocolBoundary));
            Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));
            Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(2));
        }

        sm.Commit(new ContractCommitRequest(SessionId, "c-2r-ok-5", [new ProtocolBoundaryAdvancedEvent(5, "r1")]));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(5));
        sm.Commit(new ContractCommitRequest(SessionId, "c-2r-ok-8", [new ProtocolBoundaryAdvancedEvent(8, "r1")]));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(8));
        Assert.That(sm.RebuildFromCommittedEvents().CompleteProtocolBoundary, Is.EqualTo(8));
    }

    // --- Round 3 P1-2: 禁止仅凭 RunId 变化清除未完成协议组与多活动 Run 并发 ---

    [Test]
    public void Round3_P1_2_ActiveRunWithOpenToolGroup_RejectsStartingRunBAndCrossRunPairing()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-init", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent("t0", "finished turn"),
            new RunStartedEvent("t0", "run-0", 1),
            new ProtocolMessageAppendedEvent("run-0", 0, "System"),
            new ProtocolMessageAppendedEvent("run-0", 1, "User"),
            new ProtocolBoundaryAdvancedEvent(2, "run-0"),
            new RunFinishedEvent("t0", "run-0", "Completed"),
            new TurnCreatedEvent("t1", "active turn"),
            new RunStartedEvent("t1", "run-a", 1),
            new ProtocolMessageAppendedEvent("run-a", 2, "User"),
            new ProtocolMessageAppendedEvent("run-a", 3, "Assistant", DeclaredCallIds : ["cA", "cB"]),
            new ProtocolMessageAppendedEvent("run-a", 4, "Tool", ToolCallId : "cA")
        ]));
        var beforePos = sm.LastCommitPosition;

        // A: Run A 活动中且存在未完成工具组，尝试创建 Run B 并追加消息 → 拒绝，不得绕过 Run A 协议完整性。
        var exStartB = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-bypass-runB", [
                new TurnCreatedEvent("t2", "bypass"),
                new RunStartedEvent("t2", "run-b", 1),
                new ProtocolMessageAppendedEvent("run-b", 3, "User")
            ])));
        Assert.That(exStartB!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));
        Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));

        // B: Run A 未完成时，其他 Run（已结束的 run-0 或未知 run-ghost）尝试提交协议工具结果 → 拒绝，不得跨 Run 配对。
        var exCrossFinished = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-cross-run0", [
                new ProtocolMessageAppendedEvent("run-0", 5, "Tool", ToolCallId : "cB")
            ])));
        Assert.That(exCrossFinished!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));

        var exCrossUnknown = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-cross-ghost", [
                new ProtocolMessageAppendedEvent("run-ghost", 5, "Tool", ToolCallId : "cB")
            ])));
        Assert.That(exCrossUnknown!.Kind, Is.EqualTo(ContractErrorKind.UnknownSessionOrRun));
        Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));

        // 原 Run A 的协议配对状态保持完好，继续补齐 Tool(cB) 仍可正常完成。
        sm.Commit(new ContractCommitRequest(SessionId, "c-runA-complete", [
            new ProtocolMessageAppendedEvent("run-a", 5, "Tool", ToolCallId : "cB"),
            new ProtocolBoundaryAdvancedEvent(6, "run-a")
        ]));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(6));
    }

    [Test]
    public void Round3_P1_2_TerminatedRunWithOpenTail_RequiresExplicitRecovery_PreservesRawFactsAndUnknownBlock()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-runA-init", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent("t1", "interrupted run"),
            new RunStartedEvent("t1", "run-a", 1),
            new ProtocolMessageAppendedEvent("run-a", 0, "System"),
            new ProtocolMessageAppendedEvent("run-a", 1, "User"),
            new ProtocolBoundaryAdvancedEvent(2, "run-a"),
            new ProtocolMessageAppendedEvent("run-a", 2, "Assistant", DeclaredCallIds : ["cA", "cB"]),
            new ProtocolMessageAppendedEvent("run-a", 3, "Tool", ToolCallId : "cA"),
            new ToolDeclaredEvent("t1", "run-a", "inv-a", "cA", 0, "apply_patch", "d-a"),
            new ToolPreparedEvent("t1", "run-a", "inv-a", "cA", "apply_patch", "filesystem.write", true, "p-a"),
            new ToolAuthorizedEvent("t1", "run-a", "inv-a", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once"),
            new ToolExecutionIntentCommittedEvent("t1", "run-a", "inv-a", "cA", "apply_patch",
                                                  "filesystem.write", true, 2, "run-a unknown"),
            new RunFinishedEvent("t1", "run-a", "Cancelled", "interrupted mid-round")
        ]));
        var invAKey = new ToolInvocationKey(SessionId, "run-a", "inv-a");

        // Run A 已终止但未配对尾部尚未显式恢复：直接启动 Run B 仍被拒绝，且已结束 Run A 不得再追加消息。
        var exNoRecovery = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-no-rec", [
                new TurnCreatedEvent("t2", "next"),
                new RunStartedEvent("t2", "run-b", 1)
            ])));
        Assert.That(exNoRecovery!.Kind, Is.EqualTo(ContractErrorKind.InvalidProtocolBoundary));

        var exFinishedMsg = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-fin-msg", [
                new ProtocolMessageAppendedEvent("run-a", 4, "Tool", ToolCallId : "cB")
            ])));
        Assert.That(exFinishedMsg!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));

        // C & D: 显式恢复至最后完整协议边界 2 后合法启动 Run B 并追加消息；
        // 旧 Run A 原始事实不被删除，未确认 UnknownResult 检查阻断仍完整保留。
        sm.Commit(new ContractCommitRequest(SessionId, "c-recover-and-runB", [
            new SessionRecoveredEvent("run-a", 2, "Rewind incomplete tool round after cancelled run-a"),
            new TurnCreatedEvent("t2", "follow-up"),
            new RunStartedEvent("t2", "run-b", 1),
            new ProtocolMessageAppendedEvent("run-b", 2, "User"),
            new ProtocolMessageAppendedEvent("run-b", 3, "Assistant"),
            new ProtocolBoundaryAdvancedEvent(4, "run-b")
        ]));

        var view    = sm.GetRecoveryView();
        var rebuilt = sm.RebuildFromCommittedEvents();

        // F: 当前投影与事件重建完全一致。
        Assert.That(view.CompleteProtocolBoundary, Is.EqualTo(4));
        Assert.That(view.Runs.ContainsKey("run-a"), Is.True);
        Assert.That(view.Runs["run-a"].IsFinished, Is.True);
        Assert.That(view.Runs["run-a"].Status, Is.EqualTo("Cancelled"));
        Assert.That(view.Invocations[invAKey].Outcome, Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(view.NeedsInspection, Is.True);
        Assert.That(view.CanDispatchSideEffects, Is.False);
        Assert.That(view.UnacknowledgedUnknownInvocations, Is.EqualTo(new[] { invAKey }));

        Assert.That(rebuilt.CompleteProtocolBoundary, Is.EqualTo(view.CompleteProtocolBoundary));
        Assert.That(rebuilt.NeedsInspection, Is.EqualTo(view.NeedsInspection));
        Assert.That(rebuilt.CanDispatchSideEffects, Is.EqualTo(view.CanDispatchSideEffects));
        Assert.That(rebuilt.UnacknowledgedUnknownInvocations, Is.EqualTo(view.UnacknowledgedUnknownInvocations));
        Assert.That(rebuilt.Runs["run-a"], Is.EqualTo(view.Runs["run-a"]));
        Assert.That(rebuilt.Invocations[invAKey], Is.EqualTo(view.Invocations[invAKey]));
    }

    [Test]
    public void Round3_P1_2_CrashRecoveryWithDanglingPreparedAndAuthorized_DoesNotUpgradeOrBlockNextRun()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-crash-runA", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent("t1", "crashed"),
            new RunStartedEvent("t1", "run-a", 1),
            new ProtocolMessageAppendedEvent("run-a", 0, "System"),
            new ProtocolMessageAppendedEvent("run-a", 1, "User"),
            new ProtocolMessageAppendedEvent("run-a", 2, "Assistant", DeclaredCallIds : ["cP", "cA"]),
            new ToolDeclaredEvent("t1", "run-a", "inv-prep", "cP", 0, "apply_patch", "d-p"),
            new ToolPreparedEvent("t1", "run-a", "inv-prep", "cP", "apply_patch", "filesystem.write", true, "prep only"),
            new ToolDeclaredEvent("t1", "run-a", "inv-auth", "cA", 1, "write_file", "d-a"),
            new ToolPreparedEvent("t1", "run-a", "inv-auth", "cA", "write_file", "filesystem.write", true, "prep+auth"),
            new ToolAuthorizedEvent("t1", "run-a", "inv-auth", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        // E: 崩溃后经显式恢复脱离悬空 Run A 并回退未配对尾部，随后 Run B 合法推进协议边界。
        sm.Commit(new ContractCommitRequest(SessionId, "c-recover-runB", [
            new SessionRecoveredEvent("run-a", 2, "Crash recovery after process restart"),
            new TurnCreatedEvent("t2", "independent turn"),
            new RunStartedEvent("t2", "run-b", 1),
            new ProtocolMessageAppendedEvent("run-b", 2, "User"),
            new ProtocolMessageAppendedEvent("run-b", 3, "Assistant", DeclaredCallIds : ["cRo"]),
            new ProtocolMessageAppendedEvent("run-b", 4, "Tool", ToolCallId : "cRo"),
            new ToolDeclaredEvent("t2", "run-b", "inv-ro", "cRo", 0, "read_file", "d-ro"),
            new ToolPreparedEvent("t2", "run-b", "inv-ro", "cRo", "read_file", "filesystem.read", false, "read"),
            new ToolConfirmedResultEvent("t2", "run-b", "inv-ro", true, "ok"),
            new ProtocolBoundaryAdvancedEvent(5, "run-b")
        ]));

        var prepKey = new ToolInvocationKey(SessionId, "run-a", "inv-prep");
        var authKey = new ToolInvocationKey(SessionId, "run-a", "inv-auth");
        var view    = sm.GetRecoveryView();
        var rebuilt = sm.RebuildFromCommittedEvents();

        // 旧 Run A 不补造终态，悬空 Prepared/Authorized 不被错误升级为 KnownNotStarted 或 ConfirmedResult。
        Assert.That(view.Runs["run-a"].IsFinished, Is.False);
        Assert.That(view.Runs["run-a"].Status, Is.Null);
        Assert.That(view.Runs["run-a"].IsDetachedByRecovery, Is.True);
        Assert.That(view.Invocations[prepKey].Lifecycle, Is.EqualTo(ToolLifecycleStage.Prepared));
        Assert.That(view.Invocations[prepKey].Outcome, Is.EqualTo(ToolOutcomeState.Pending));
        Assert.That(view.Invocations[prepKey].BusinessSucceeded, Is.Null);
        Assert.That(view.Invocations[authKey].Lifecycle, Is.EqualTo(ToolLifecycleStage.Authorized));
        Assert.That(view.Invocations[authKey].Outcome, Is.EqualTo(ToolOutcomeState.Pending));
        Assert.That(view.Invocations[authKey].BusinessSucceeded, Is.Null);
        Assert.That(view.NeedsInspection, Is.False);
        Assert.That(view.CompleteProtocolBoundary, Is.EqualTo(5));

        // F: 重建与当前投影一致。
        Assert.That(rebuilt.CompleteProtocolBoundary, Is.EqualTo(view.CompleteProtocolBoundary));
        Assert.That(rebuilt.NeedsInspection, Is.EqualTo(view.NeedsInspection));
        Assert.That(rebuilt.UnacknowledgedUnknownInvocations, Is.EqualTo(view.UnacknowledgedUnknownInvocations));
        Assert.That(rebuilt.Runs["run-a"], Is.EqualTo(view.Runs["run-a"]));
        Assert.That(rebuilt.Invocations[prepKey], Is.EqualTo(view.Invocations[prepKey]));
        Assert.That(rebuilt.Invocations[authKey], Is.EqualTo(view.Invocations[authKey]));
    }

    // --- Round 4: 恢复脱离 Run（IsDetachedByRecovery）必须在模拟派发前被拒绝 ---

    [Test]
    public void Round4_DetachedByRecoveryRun_RejectsReadOnlyAndSideEffectDispatchBeforeExecution_WhileActiveRunBWorks()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-runA-dangling", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent("t1", "crashed run A"),
            new RunStartedEvent("t1", "run-a", 1),
            new ProtocolMessageAppendedEvent("run-a", 0, "System"),
            new ProtocolMessageAppendedEvent("run-a", 1, "User"),
            new ProtocolBoundaryAdvancedEvent(2, "run-a"),
            new ToolDeclaredEvent("t1", "run-a", "inv-ro-a", "cRoA", 0, "read_file", "d-ro-a"),
            new ToolPreparedEvent("t1", "run-a", "inv-ro-a", "cRoA", "read_file", "filesystem.read", false, "read A"),
            new ToolDeclaredEvent("t1", "run-a", "inv-se-a", "cSeA", 1, "write_file", "d-se-a"),
            new ToolPreparedEvent("t1", "run-a", "inv-se-a", "cSeA", "write_file", "filesystem.write", true, "write A"),
            new ToolAuthorizedEvent("t1", "run-a", "inv-se-a", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        // B & C: 通过 SessionRecoveredEvent 脱离 Run A，再合法创建活动 Run B。
        sm.Commit(new ContractCommitRequest(SessionId, "c-recover-and-runB", [
            new SessionRecoveredEvent("run-a", 2, "Crash recovery detaching run-a"),
            new TurnCreatedEvent("t2", "active run B"),
            new RunStartedEvent("t2", "run-b", 1),
            new ProtocolMessageAppendedEvent("run-b", 2, "User"),
            new ToolDeclaredEvent("t2", "run-b", "inv-ro-b", "cRoB", 0, "read_file", "d-ro-b"),
            new ToolPreparedEvent("t2", "run-b", "inv-ro-b", "cRoB", "read_file", "filesystem.read", false, "read B"),
            new ToolDeclaredEvent("t2", "run-b", "inv-se-b", "cSeB", 1, "write_file", "d-se-b"),
            new ToolPreparedEvent("t2", "run-b", "inv-se-b", "cSeB", "write_file", "filesystem.write", true, "write B"),
            new ToolAuthorizedEvent("t2", "run-b", "inv-se-b", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        var ledger    = new SimulatedExternalToolLedger();
        var driver    = new ContractToolExecutionDriver(sm, ledger);
        var beforePos = sm.LastCommitPosition;

        // D1: 尝试再次派发已脱离 Run A 的只读 read_file → 必须在派发前拒绝，实际模拟执行次数为 0。
        var exRo = Assert.Throws<ContractViolationException>(() => driver.ExecuteRound(
            SessionId, "t1", "run-a", 2,
            [new ContractToolExecutionDriver.SimulatedCall("inv-ro-a", "cRoA", "read_file", "filesystem.read", false)]));
        Assert.That(exRo!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));
        Assert.That(ledger.GetCountByInvocation("run-a", "inv-ro-a"), Is.Zero);
        Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));

        // D2: 尝试再次派发已脱离 Run A 的副作用 write_file → 同样在派发前拒绝，执行次数为 0 且不写意图。
        var exSe = Assert.Throws<ContractViolationException>(() => driver.ExecuteRound(
            SessionId, "t1", "run-a", 2,
            [new ContractToolExecutionDriver.SimulatedCall("inv-se-a", "cSeA", "write_file", "filesystem.write", true)]));
        Assert.That(exSe!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));
        Assert.That(ledger.GetCountByInvocation("run-a", "inv-se-a"), Is.Zero);
        Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));

        // 核对 Run A 仍保持恢复脱离态（不补造终态），原有调用事实完整未变。
        var afterRejected = sm.GetRecoveryView();
        var roAKey        = new ToolInvocationKey(SessionId, "run-a", "inv-ro-a");
        var seAKey        = new ToolInvocationKey(SessionId, "run-a", "inv-se-a");
        Assert.That(afterRejected.Runs["run-a"].IsDetachedByRecovery, Is.True);
        Assert.That(afterRejected.Runs["run-a"].IsFinished, Is.False);
        Assert.That(afterRejected.Runs["run-a"].Status, Is.Null);
        Assert.That(afterRejected.Invocations[roAKey].Lifecycle, Is.EqualTo(ToolLifecycleStage.Prepared));
        Assert.That(afterRejected.Invocations[roAKey].Outcome, Is.EqualTo(ToolOutcomeState.Pending));
        Assert.That(afterRejected.Invocations[seAKey].Lifecycle, Is.EqualTo(ToolLifecycleStage.Authorized));
        Assert.That(afterRejected.Invocations[seAKey].Outcome, Is.EqualTo(ToolOutcomeState.Pending));
        Assert.That(afterRejected.Invocations[seAKey].HasDurableIntent, Is.False);

        // 活动 Run B 的合法只读与副作用工具仍可正常派发并结算。
        var outcomeB = driver.ExecuteRound(SessionId, "t2", "run-b", 3,
        [
            new ContractToolExecutionDriver.SimulatedCall("inv-ro-b", "cRoB", "read_file", "filesystem.read", false),
            new ContractToolExecutionDriver.SimulatedCall("inv-se-b", "cSeB", "write_file", "filesystem.write", true)
        ]);
        Assert.That(outcomeB.Completed, Is.True);
        Assert.That(ledger.GetCountByInvocation("run-a", "inv-ro-a"), Is.Zero);
        Assert.That(ledger.GetCountByInvocation("run-a", "inv-se-a"), Is.Zero);
        Assert.That(ledger.GetCountByInvocation("run-b", "inv-ro-b"), Is.EqualTo(1));
        Assert.That(ledger.GetCountByInvocation("run-b", "inv-se-b"), Is.EqualTo(1));

        var finalView = sm.RebuildFromCommittedEvents();
        Assert.That(finalView.Invocations[new ToolInvocationKey(SessionId, "run-b", "inv-ro-b")].Outcome,
                    Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(finalView.Invocations[new ToolInvocationKey(SessionId, "run-b", "inv-se-b")].Outcome,
                    Is.EqualTo(ToolOutcomeState.ConfirmedResult));
    }
}
