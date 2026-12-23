using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>针对首轮 Review 发现的 5 个 P1 与 3 个 P2 缺陷建立的正反向回归测试集。</para>
///     <para>Positive and negative regression test suite covering all 5 P1 and 3 P2 defects from the first review.</para>
/// </summary>
public sealed class R1AReviewRegressionTests
{
    private const string SessionId = "55555555555555555555555555555555";
    private const string TurnId    = "turn-1";
    private const string RunId     = "run-1";

    private static PersistedToolCallRecord MakeCall(
        string? invocationId, string callId, string toolName, string? capability, bool sideEffects, string state,
        string? notStartedReason = null, string? approval = null, string? preparationError = null) => new()
    {
        InvocationId     = invocationId,
        CallId           = callId,
        ToolName         = toolName,
        Capability       = capability,
        SideEffects      = sideEffects,
        Summary          = $"{toolName}({callId})",
        State            = state,
        NotStartedReason = notStartedReason,
        Approval         = approval,
        PreparationError = preparationError
    };

    private static PersistedRun MakeRun(string runId, IReadOnlyList<PersistedToolCallRecord> calls, string? status = null) =>
        new()
        {
            Id                     = runId,
            ModelSelectionRevision = 1,
            StartedUtc             = DateTimeOffset.UtcNow,
            Status                 = status,
            ToolCalls              = calls
        };

    // --- P1-1: 意图证据正反测试 ---

    [Test]
    public void P1_1_UnknownResultSnapshotWithoutExecutionIntent_RejectsSideEffectHistorySettlement()
    {
        var converter = new LegacyRunSnapshotConverter();
        converter.ConvertRunSnapshot(TurnId, MakeRun(RunId, [
            MakeCall("call-00000001", "c1", "apply_patch", "filesystem.write", true,
                     nameof(ToolCallExecutionState.UnknownResult))
        ]), 2, LegacyIntentSignal.None);

        var ex = Assert.Throws<ContractViolationException>(() =>
            converter.ConvertToolHistoryItem(new SessionHistoryItem
            {
                Id = "h1", SessionId = SessionId, TurnId = TurnId, RunId = RunId,
                Kind = SessionHistoryKind.Tool, CallId = "c1", InvocationId = "call-00000001",
                ToolName = "apply_patch", Capability = "filesystem.write",
                State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
            }, 3));

        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.MissingExecutionIntent));
    }

    [Test]
    public void P1_1_ExplicitAndSameRunDeduplicatedIntent_AllowLegalSettlement_WhileUnprimedDeduplicatedRejects()
    {
        // 正向：首个调用 ExplicitBatchIntent，第二个同未结束 Run 调用 SameRunDeduplicatedIntent → 均合法结算。
        var conv = new LegacyRunSnapshotConverter();
        var c1U  = MakeCall("call-00000001", "c1", "apply_patch", "filesystem.write", true, nameof(ToolCallExecutionState.UnknownResult));
        var c1C  = c1U with { State = nameof(ToolCallExecutionState.ConfirmedResult) };
        var c2U  = MakeCall("call-00000002", "c2", "write_file", "filesystem.write", true, nameof(ToolCallExecutionState.UnknownResult));

        conv.ConvertRunSnapshot(TurnId, MakeRun(RunId, [c1U]), 2, LegacyIntentSignal.ExplicitBatchIntent);
        var h1 = conv.ConvertToolHistoryItem(new SessionHistoryItem
        {
            Id = "h1", SessionId = SessionId, TurnId = TurnId, RunId = RunId, Kind = SessionHistoryKind.Tool,
            CallId = "c1", InvocationId = "call-00000001", ToolName = "apply_patch", Capability = "filesystem.write",
            State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
        }, 3);
        Assert.That(h1.EmittedFact.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));

        // 同未结束 Run 第二次 CommitExecutionIntentAsync 因 _lastSessionState 去重未重发 session-state。
        conv.ConvertRunSnapshot(TurnId, MakeRun(RunId, [c1C, c2U]), 4, LegacyIntentSignal.SameRunDeduplicatedIntent);
        var h2 = conv.ConvertToolHistoryItem(new SessionHistoryItem
        {
            Id = "h2", SessionId = SessionId, TurnId = TurnId, RunId = RunId, Kind = SessionHistoryKind.Tool,
            CallId = "c2", InvocationId = "call-00000002", ToolName = "write_file", Capability = "filesystem.write",
            State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
        }, 5);
        Assert.That(h2.EmittedFact.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));

        // 反向：此前没有 ExplicitBatchIntent 时，SameRunDeduplicatedIntent 不得凭空授予意图。
        var unprimed = new LegacyRunSnapshotConverter();
        unprimed.ConvertRunSnapshot(TurnId, MakeRun(RunId, [c1U]), 2, LegacyIntentSignal.SameRunDeduplicatedIntent);
        var ex = Assert.Throws<ContractViolationException>(() =>
            unprimed.ConvertToolHistoryItem(new SessionHistoryItem
            {
                Id = "h-unprimed", SessionId = SessionId, TurnId = TurnId, RunId = RunId, Kind = SessionHistoryKind.Tool,
                CallId = "c1", InvocationId = "call-00000001", ToolName = "apply_patch", Capability = "filesystem.write",
                State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
            }, 3));
        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.MissingExecutionIntent));
    }

    // --- P1-2: 协议完整边界统一验证 ---

    [Test]
    public void P1_2_SecondTxAInUnsettledRound_CannotAdvanceProtocolBoundaryArbitrarily()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-init", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent(TurnId, "two tools"),
            new RunStartedEvent(TurnId, RunId, 1),
            new ProtocolMessageAppendedEvent(RunId, 0, "System"),
            new ProtocolMessageAppendedEvent(RunId, 1, "User"),
            new ProtocolBoundaryAdvancedEvent(2, RunId)
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-round", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "apply_patch", "d1"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch", "filesystem.write", true, "p1"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once"),
            new ToolDeclaredEvent(TurnId, RunId, "call-00000002", "c2", 1, "apply_patch", "d2"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000002", "c2", "apply_patch", "filesystem.write", true, "p2"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000002", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-txa-1", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch",
                                                  "filesystem.write", true, 2, "inflight 1")
        ]));

        var beforePos = sm.LastCommitPosition;
        var ex = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-txa-2-bad-boundary", [
                new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000002", "c2", "apply_patch",
                                                      "filesystem.write", true, 5, "inflight 2")
            ])));

        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.InvalidProtocolBoundary));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(2));
        Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));
    }

    [Test]
    public void P1_2_DanglingPreparedInOlderRun_DoesNotBlockSubsequentIndependentRunProtocolBoundary()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-old-run", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent("turn-old", "crashed after prepare"),
            new RunStartedEvent("turn-old", "run-old", 1),
            new ProtocolMessageAppendedEvent("run-old", 0, "System"),
            new ProtocolMessageAppendedEvent("run-old", 1, "User"),
            new ProtocolMessageAppendedEvent("run-old", 2, "Assistant", DeclaredCallIds : ["c_old"]),
            new ToolDeclaredEvent("turn-old", "run-old", "call-00000001", "c_old", 0, "apply_patch", "d_old"),
            new ToolPreparedEvent("turn-old", "run-old", "call-00000001", "c_old", "apply_patch", "filesystem.write", true, "p_old"),
            new ToolAuthorizedEvent("turn-old", "run-old", "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        // 显式崩溃恢复脱离旧 Run 并回退未配对尾部至 2，随后新独立 Run 完成只读调用并推进协议边界，同时保留旧 Run 悬空过程事实。
        sm.Commit(new ContractCommitRequest(SessionId, "c-new-run", [
            new SessionRecoveredEvent("run-old", 2, "Crash recovery after prepare"),
            new TurnCreatedEvent("turn-new", "fresh turn"),
            new RunStartedEvent("turn-new", "run-new", 1),
            new ProtocolMessageAppendedEvent("run-new", 2, "User"),
            new ProtocolMessageAppendedEvent("run-new", 3, "Assistant", DeclaredCallIds : ["c_new"]),
            new ProtocolMessageAppendedEvent("run-new", 4, "Tool", ToolCallId : "c_new"),
            new ToolDeclaredEvent("turn-new", "run-new", "call-00000001", "c_new", 0, "read_file", "d_new"),
            new ToolPreparedEvent("turn-new", "run-new", "call-00000001", "c_new", "read_file", "filesystem.read", false, "p_new"),
            new ToolConfirmedResultEvent("turn-new", "run-new", "call-00000001", true, "ok"),
            new ProtocolBoundaryAdvancedEvent(5, "run-new")
        ]));

        var view   = sm.GetRecoveryView();
        var oldKey = new ToolInvocationKey(SessionId, "run-old", "call-00000001");
        Assert.That(view.CompleteProtocolBoundary, Is.EqualTo(5));
        Assert.That(view.Invocations[oldKey].Lifecycle, Is.EqualTo(ToolLifecycleStage.Authorized));
        Assert.That(view.Invocations[oldKey].Outcome, Is.EqualTo(ToolOutcomeState.Pending));
        Assert.That(view.NeedsInspection, Is.False);
    }

    // --- P1-3: 准备、审批及意图转换约束 ---

    [Test]
    public void P1_3_DeclaredOrDeniedOrReadOnlyInvocation_CannotCommitExecutionIntent()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-init", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent(TurnId, "check transitions"),
            new RunStartedEvent(TurnId, RunId, 1)
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-decls", [
            new ToolDeclaredEvent(TurnId, RunId, "inv-decl", "c1", 0, "apply_patch", "d1"),
            new ToolDeclaredEvent(TurnId, RunId, "inv-prep-only", "c4", 1, "apply_patch", "d4"),
            new ToolPreparedEvent(TurnId, RunId, "inv-prep-only", "c4", "apply_patch", "filesystem.write", true, "p4"),
            new ToolDeclaredEvent(TurnId, RunId, "inv-deny", "c2", 2, "apply_patch", "d2"),
            new ToolPreparedEvent(TurnId, RunId, "inv-deny", "c2", "apply_patch", "filesystem.write", true, "p2"),
            new ToolAuthorizedEvent(TurnId, RunId, "inv-deny", ToolAuthorizationStatus.ExplicitlyDenied, "Permission denied by the approver"),
            new ToolDeclaredEvent(TurnId, RunId, "inv-ro", "c3", 3, "read_file", "d3"),
            new ToolPreparedEvent(TurnId, RunId, "inv-ro", "c3", "read_file", "filesystem.read", false, "p3"),
            new ToolAuthorizedEvent(TurnId, RunId, "inv-ro", ToolAuthorizationStatus.NotRequired, "Read-only")
        ]));

        var beforePos = sm.LastCommitPosition;

        // 1. Declared 未经准备直接提交 TxA → 拒绝。
        var exDecl = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-txa-decl", [
                new ToolExecutionIntentCommittedEvent(TurnId, RunId, "inv-decl", "c1", "apply_patch",
                                                      "filesystem.write", true, 0, "skip prep")
            ])));
        Assert.That(exDecl!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

        // 2. 仅 Prepared 缺少授权直接提交 TxA → 拒绝。
        var exNoAuth = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-txa-noauth", [
                new ToolExecutionIntentCommittedEvent(TurnId, RunId, "inv-prep-only", "c4", "apply_patch",
                                                      "filesystem.write", true, 0, "skip auth")
            ])));
        Assert.That(exNoAuth!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

        // 3. 显式拒绝后提交 TxA → 拒绝。
        var exDeny = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-txa-deny", [
                new ToolExecutionIntentCommittedEvent(TurnId, RunId, "inv-deny", "c2", "apply_patch",
                                                      "filesystem.write", true, 0, "after deny")
            ])));
        Assert.That(exDeny!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

        // 4. 已准备只读 Capability 通过 null Capability 被覆盖为副作用 → 拒绝。
        var exRo = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-txa-ro", [
                new ToolExecutionIntentCommittedEvent(TurnId, RunId, "inv-ro", "c3", "read_file",
                                                      null, true, 0, "overwrite ro")
            ])));
        Assert.That(exRo!.Kind, Is.EqualTo(ContractErrorKind.ConflictingToolIdentity));

        Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));

        // 5. 显式拒绝可合法结算为 KnownNotStarted（即使不重复填写 NotStartedReason）。
        sm.Commit(new ContractCommitRequest(SessionId, "c-deny-ns", [
            new ToolKnownNotStartedEvent(TurnId, RunId, "inv-deny", null)
        ]));
        Assert.That(sm.GetRecoveryView().Invocations[new ToolInvocationKey(SessionId, RunId, "inv-deny")].Outcome,
                    Is.EqualTo(ToolOutcomeState.KnownNotStarted));
    }

    // --- P1-4: 旧快照与 history 转换失败原子性 ---

    [Test]
    public void P1_4_FailedRunSnapshotMidway_LeavesZeroResidualStateInConverter()
    {
        var converter = new LegacyRunSnapshotConverter();
        var clean     = new LegacyRunSnapshotConverter();

        var c1 = MakeCall("call-00000001", "r1", "read_file", "filesystem.read", false,
                          nameof(ToolCallExecutionState.ConfirmedResult));
        converter.ConvertRunSnapshot(TurnId, MakeRun(RunId, [c1]), 2);
        clean.ConvertRunSnapshot(TurnId, MakeRun(RunId, [c1]), 2);

        // 非法快照 1：前半段合法新增 c2，后半段把 c1 回退为 UnknownResult。
        var c2 = MakeCall("call-00000002", "r2", "read_file", "filesystem.read", false,
                          nameof(ToolCallExecutionState.ConfirmedResult));
        Assert.Throws<ContractViolationException>(() =>
            converter.ConvertRunSnapshot(TurnId, MakeRun(RunId, [
                c2,
                c1 with { State = nameof(ToolCallExecutionState.UnknownResult) }
            ]), 3));

        // 非法快照 2：合法新增 c3 但重排 c1/c2。
        var c3 = MakeCall("call-00000003", "r3", "read_file", "filesystem.read", false,
                          nameof(ToolCallExecutionState.ConfirmedResult));
        Assert.Throws<ContractViolationException>(() =>
            converter.ConvertRunSnapshot(TurnId, MakeRun(RunId, [c3, c1]), 4));

        // 非法快照 3：首个全新 Run 快照非法 → 不得残留该 Run。
        Assert.Throws<ContractViolationException>(() =>
            converter.ConvertRunSnapshot(TurnId, MakeRun("run-invalid", [
                MakeCall("call-1", "x1", "apply_patch", "filesystem.write", true, "InvalidState")
            ]), 5));

        // 非法 history 关联失败 → 不得残留已完成标记。
        Assert.Throws<ContractViolationException>(() =>
            converter.ConvertToolHistoryItem(new SessionHistoryItem
            {
                Id = "h-bad", SessionId = SessionId, TurnId = TurnId, RunId = RunId, Kind = SessionHistoryKind.Tool,
                CallId = "r1", InvocationId = "call-00000001", ToolName = "wrong_tool", Capability = "filesystem.read",
                State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
            }, 6));

        // 在同一转换器实例上继续提交正确快照与正确 history，必须与干净实例完全一致。
        var recoveredFacts = converter.ConvertRunSnapshot(TurnId, MakeRun(RunId, [c1, c2]), 7);
        var cleanFacts     = clean.ConvertRunSnapshot(TurnId, MakeRun(RunId, [c1, c2]), 7);
        Assert.That(recoveredFacts, Is.EqualTo(cleanFacts));
        Assert.That(recoveredFacts.Count(f => f.InvocationId == "call-00000002"), Is.EqualTo(1));

        var recoveredHist = converter.ConvertToolHistoryItem(new SessionHistoryItem
        {
            Id = "h-ok", SessionId = SessionId, TurnId = TurnId, RunId = RunId, Kind = SessionHistoryKind.Tool,
            CallId = "r1", InvocationId = "call-00000001", ToolName = "read_file", Capability = "filesystem.read",
            State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
        }, 8);
        var cleanHist = clean.ConvertToolHistoryItem(new SessionHistoryItem
        {
            Id = "h-ok", SessionId = SessionId, TurnId = TurnId, RunId = RunId, Kind = SessionHistoryKind.Tool,
            CallId = "r1", InvocationId = "call-00000001", ToolName = "read_file", Capability = "filesystem.read",
            State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
        }, 8);
        Assert.That(recoveredHist, Is.EqualTo(cleanHist));
    }

    // --- P2-1: 已提交事件深不可变性 ---

    [Test]
    public void P2_1_MutatingCallerPatchFilesAfterCommit_DoesNotAlterCommittedFacts()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-init", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent(TurnId, "patch"),
            new RunStartedEvent(TurnId, RunId, 1),
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "apply_patch", "d1"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch", "filesystem.write", true, "p1"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once"),
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch",
                                                  "filesystem.write", true, 0, "inflight")
        ]));

        var patchFiles = new List<ContractPatchFileState>
        {
            new("a.txt", PatchChange.ConfirmedState)
        };
        var eventsList = new List<ContractEvent>
        {
            new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "ok", patchFiles)
        };
        sm.Commit(new ContractCommitRequest(SessionId, "c-txb", eventsList));

        // 提交后篡改外层与嵌套集合。
        patchFiles[0] = new ContractPatchFileState("a.txt", PatchChange.UnknownState);
        eventsList.Clear();

        var rebuilt = sm.RebuildFromCommittedEvents();
        Assert.That(rebuilt.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000001")].Outcome,
                    Is.EqualTo(ToolOutcomeState.ConfirmedResult));

        var conflict = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-txb", [
                new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "ok", patchFiles)
            ])));
        Assert.That(conflict!.Kind, Is.EqualTo(ContractErrorKind.DuplicateCommitConflict));
    }

    // --- P2-2: 已结束 Run 约束 ---

    [Test]
    public void P2_2_FinishedRun_RejectsNewToolDeclarations_WhileAllowingSessionAckAndIdempotentReplay()
    {
        var sm = new ReferenceContractStateMachine();
        var finishReq = new ContractCommitRequest(SessionId, "c-finish", [
            new RunFinishedEvent(TurnId, RunId, "Cancelled", "interrupted")
        ]);
        sm.Commit(new ContractCommitRequest(SessionId, "c-init", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent(TurnId, "done"),
            new RunStartedEvent(TurnId, RunId, 1),
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "apply_patch", "d1"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch", "filesystem.write", true, "p1"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        var txAPos = sm.Commit(new ContractCommitRequest(SessionId, "c-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch",
                                                  "filesystem.write", true, 0, "inflight")
        ])).CommitPosition;
        sm.Commit(finishReq);

        // 已结束 Run 禁止新声明、新结算。
        var exDecl = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-late-tool", [
                new ToolDeclaredEvent(TurnId, RunId, "call-00000002", "c2", 1, "read_file", "d2")
            ])));
        Assert.That(exDecl!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));

        var exLateSettle = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-late-settle", [
                new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "too late")
            ])));
        Assert.That(exLateSettle!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));

        // 保留合法的同 CommitId 幂等重放与 Session 级检查确认。
        var replay = sm.Commit(finishReq);
        Assert.That(replay.WasIdempotentReplay, Is.True);

        sm.Commit(new ContractCommitRequest(SessionId, "c-ack", [
            new InspectionAcknowledgedEvent("ack-1", txAPos, DateTimeOffset.UtcNow)
        ]));
        Assert.That(sm.GetRecoveryView().NeedsInspection, Is.False);
    }

    // --- P2-3: 旧快照严格状态转换白名单 ---

    [Test]
    public void P2_3_LegacySnapshot_RejectsUnknownStateStringUnprovenKnownNotStartedAndSubsidiaryConflict()
    {
        var conv1 = new LegacyRunSnapshotConverter();
        var exUnknown = Assert.Throws<ContractViolationException>(() =>
            conv1.ConvertRunSnapshot(TurnId, MakeRun(RunId, [
                MakeCall("call-00000001", "c1", "read_file", "filesystem.read", false, "BogusState")
            ]), 2));
        Assert.That(exUnknown!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

        var conv2 = new LegacyRunSnapshotConverter();
        var exNoReason = Assert.Throws<ContractViolationException>(() =>
            conv2.ConvertRunSnapshot(TurnId, MakeRun(RunId, [
                MakeCall("call-00000001", "c1", "apply_patch", "filesystem.write", true,
                         nameof(ToolCallExecutionState.KnownNotStarted), notStartedReason : null, approval : "Allow once")
            ], status : "Cancelled"), 2));
        Assert.That(exNoReason!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

        // 同状态但附属原因冲突 → 拒绝。
        var conv3 = new LegacyRunSnapshotConverter();
        var ns1 = MakeCall("call-00000001", "c1", "apply_patch", "filesystem.write", true,
                           nameof(ToolCallExecutionState.KnownNotStarted), notStartedReason : "cancelled");
        conv3.ConvertRunSnapshot(TurnId, MakeRun(RunId, [ns1]), 2);
        var exSubConflict = Assert.Throws<ContractViolationException>(() =>
            conv3.ConvertRunSnapshot(TurnId, MakeRun(RunId, [ns1 with { NotStartedReason = "different reason" }]), 3));
        Assert.That(exSubConflict!.Kind, Is.EqualTo(ContractErrorKind.TerminalStateConflict));
    }
}
