namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         验证 R1-A 提交幂等、CommitId 冲突拒绝、原子批隔离、协议完整边界、多工具轮次，
///         以及经由确定性测试驱动 <see cref="ContractToolExecutionDriver" /> 的 7 类事务 A/B 故障切点与真实模拟执行计数。
///     </para>
///     <para>
///         Verifies R1-A commit idempotency, CommitId conflict rejection, atomic batch isolation, complete protocol
///         boundaries, multi-tool rounds, and 7 Transaction A/B fault scenarios with real simulated execution counts
///         via <see cref="ContractToolExecutionDriver" />.
///     </para>
/// </summary>
public sealed class CommitIdempotencyAndConflictTests
{
    private const string SessionId = "22222222222222222222222222222222";
    private const string TurnId    = "turn-1";
    private const string RunId     = "run-1";

    private static ReferenceContractStateMachine CreateSession()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "commit-001", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent(TurnId, "multi tool"),
            new RunStartedEvent(TurnId, RunId, 1),
            new ProtocolMessageAppendedEvent(RunId, 0, "System"),
            new ProtocolMessageAppendedEvent(RunId, 1, "User")
        ]));
        return sm;
    }

    private static (ReferenceContractStateMachine Store, ContractToolExecutionDriver Driver,
        ContractToolExecutionDriver.SimulatedCall[] Calls)
        CreatePreparedTwoToolDriver(string firstTool = "apply_patch", string secondTool = "write_file")
    {
        var sm = CreateSession();
        var c1 = new ContractToolExecutionDriver.SimulatedCall("call-00000001", "c1", firstTool, "filesystem.write", true);
        var c2 = new ContractToolExecutionDriver.SimulatedCall("call-00000002", "c2", secondTool, "filesystem.write", true);

        sm.Commit(new ContractCommitRequest(SessionId, "commit-round-prep", [
            new ToolDeclaredEvent(TurnId, RunId, c1.InvocationId, c1.CallId, 0, c1.ToolName, "disp-1"),
            new ToolPreparedEvent(TurnId, RunId, c1.InvocationId, c1.CallId, c1.ToolName, c1.Capability, true, "p1"),
            new ToolAuthorizedEvent(TurnId, RunId, c1.InvocationId, ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once"),
            new ToolDeclaredEvent(TurnId, RunId, c2.InvocationId, c2.CallId, 1, c2.ToolName, "disp-2"),
            new ToolPreparedEvent(TurnId, RunId, c2.InvocationId, c2.CallId, c2.ToolName, c2.Capability, true, "p2"),
            new ToolAuthorizedEvent(TurnId, RunId, c2.InvocationId, ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        return (sm, new ContractToolExecutionDriver(sm), [c1, c2]);
    }

    [Test]
    public void IdenticalCommitIdReplay_IsIdempotent_AndDoesNotDuplicateFactsOrAdvancePosition()
    {
        var sm = CreateSession();
        var request = new ContractCommitRequest(SessionId, "commit-decl", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "read_file", "disp-1")
        ]);

        var first  = sm.Commit(request);
        var second = sm.Commit(request);

        Assert.That(first.WasIdempotentReplay, Is.False);
        Assert.That(second.WasIdempotentReplay, Is.True);
        Assert.That(second.CommitPosition, Is.EqualTo(first.CommitPosition));
        Assert.That(sm.LastCommitPosition, Is.EqualTo(2));
        Assert.That(sm.CommittedBatches.Count, Is.EqualTo(2));
    }

    [Test]
    public void SameCommitIdWithDifferentPayloadOrSession_IsRejectedWithoutMutation()
    {
        var sm = CreateSession();
        sm.Commit(new ContractCommitRequest(SessionId, "commit-shared", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "read_file", "disp-1")
        ]));
        var beforePosition = sm.LastCommitPosition;

        var payloadConflict = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "commit-shared", [
                new ToolDeclaredEvent(TurnId, RunId, "call-00000002", "c2", 1, "read_file", "disp-2")
            ])));
        Assert.That(payloadConflict!.Kind, Is.EqualTo(ContractErrorKind.DuplicateCommitConflict));

        var sessionConflict = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest("33333333333333333333333333333333", "commit-shared", [
                new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "read_file", "disp-1")
            ])));
        Assert.That(sessionConflict!.Kind, Is.EqualTo(ContractErrorKind.DuplicateCommitConflict));

        Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePosition));
        Assert.That(sm.GetRecoveryView().Invocations.Count, Is.EqualTo(1));
    }

    [Test]
    public void FailedBatchMidway_IsFullyRolledBack_AndLeavesZeroPartialState()
    {
        var sm        = CreateSession();
        var beforePos = sm.LastCommitPosition;

        var ex = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "commit-partial-fail", [
                new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "write_file", "disp-1"),
                new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "write_file", "filesystem.write",
                                      false, "invalid side-effect flag")
            ])));

        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.ConflictingToolIdentity));
        Assert.That(sm.LastCommitPosition, Is.EqualTo(beforePos));
        Assert.That(sm.GetRecoveryView().Invocations, Is.Empty);
        Assert.That(sm.TryFindCommit("commit-partial-fail"), Is.Null);
    }

    // P1-5 场景 1（正向）：正常 TxA -> 真实模拟派发 -> TxB，两个工具的执行计数均真实递增为 1。
    [Test]
    public void Driver_NormalTxAExecuteTxB_IncrementsSimulatedExecutionCountsToOneEach()
    {
        var (sm, driver, calls) = CreatePreparedTwoToolDriver();

        var outcome = driver.ExecuteRound(SessionId, TurnId, RunId, 2, calls);

        Assert.That(outcome.Completed, Is.True);
        Assert.That(driver.IsWriterPoisoned, Is.False);
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.EqualTo(1));
        Assert.That(driver.GetExecutionCount("write_file"), Is.EqualTo(1));

        var view = sm.RebuildFromCommittedEvents();
        Assert.That(view.NeedsInspection, Is.False);
        Assert.That(view.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000001")].Outcome,
                    Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(view.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000002")].Outcome,
                    Is.EqualTo(ToolOutcomeState.ConfirmedResult));
    }

    // P1-5 场景 2：事务 A 提交失败 → 执行次数为 0，后续工具执行次数亦为 0。
    [Test]
    public void Driver_TxAFailsBeforeCommit_ExecutesZeroToolsAndPoisonsWriter()
    {
        var (sm, driver, calls) = CreatePreparedTwoToolDriver();

        var outcome = driver.ExecuteRound(SessionId, TurnId, RunId, 2, calls,
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.TxAFailBeforeCommit, "call-00000001"));

        Assert.That(outcome.Completed, Is.False);
        Assert.That(outcome.StoppedDueToFault, Is.True);
        Assert.That(driver.IsWriterPoisoned, Is.True);
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.Zero);
        Assert.That(driver.GetExecutionCount("write_file"), Is.Zero);

        var (receipt, recovered) = driver.ReopenAndReconcile(outcome.LastCommitId!);
        Assert.That(receipt, Is.Null);
        Assert.That(recovered.NeedsInspection, Is.False);
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.Zero);
    }

    // P1-5 场景 3：事务 A 已提交但响应丢失 → 不在未确认状态下派发（0 次），重开核对为保守 UnknownResult 且不自动重放。
    [Test]
    public void Driver_TxALostResponseAfterCommit_DoesNotDispatchOrReplayOnReopen()
    {
        var (_, driver, calls) = CreatePreparedTwoToolDriver();

        var outcome = driver.ExecuteRound(SessionId, TurnId, RunId, 2, calls,
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.TxALostResponseAfterCommit, "call-00000001"));

        Assert.That(outcome.StoppedDueToFault, Is.True);
        Assert.That(driver.IsWriterPoisoned, Is.True);
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.Zero);
        Assert.That(driver.GetExecutionCount("write_file"), Is.Zero);

        var (receipt, recovered) = driver.ReopenAndReconcile(outcome.LastCommitId!);
        Assert.That(receipt, Is.Not.Null);
        Assert.That(recovered.NeedsInspection, Is.True);
        Assert.That(recovered.CanDispatchSideEffects, Is.False);
        Assert.That(recovered.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000001")].Outcome,
                    Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.Zero);
        Assert.That(driver.GetExecutionCount("write_file"), Is.Zero);
    }

    // P1-5 场景 4（D2）：事务 A 成功后、派发前取消 → 执行次数为 0，本调用与后续调用均结算为 KnownNotStarted。
    [Test]
    public void Driver_CancelAfterTxABeforeDispatch_RecordsKnownNotStartedWithZeroExecutions()
    {
        var (sm, driver, calls) = CreatePreparedTwoToolDriver();

        var outcome = driver.ExecuteRound(SessionId, TurnId, RunId, 2, calls,
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.CancelAfterTxABeforeDispatch, "call-00000001"));

        Assert.That(outcome.Completed, Is.False);
        Assert.That(driver.IsWriterPoisoned, Is.False);
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.Zero);
        Assert.That(driver.GetExecutionCount("write_file"), Is.Zero);

        var recovered = sm.RebuildFromCommittedEvents();
        Assert.That(recovered.NeedsInspection, Is.False);
        Assert.That(recovered.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000001")].Outcome,
                    Is.EqualTo(ToolOutcomeState.KnownNotStarted));
        Assert.That(recovered.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000002")].Outcome,
                    Is.EqualTo(ToolOutcomeState.KnownNotStarted));
    }

    // P1-5 场景 5 & 7：工具 1 执行后事务 B 提交失败 → 工具 1 执行次数保持 1、恢复为保守 UnknownResult，工具 2 被阻止（0 次）。
    [Test]
    public void Driver_TxBFailsBeforeCommit_PreservesCountOneBlocksSecondToolAndRecoversUnknown()
    {
        var (_, driver, calls) = CreatePreparedTwoToolDriver();

        var outcome = driver.ExecuteRound(SessionId, TurnId, RunId, 2, calls,
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.TxBFailBeforeCommit, "call-00000001"));

        Assert.That(outcome.StoppedDueToFault, Is.True);
        Assert.That(driver.IsWriterPoisoned, Is.True);
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.EqualTo(1));
        Assert.That(driver.GetExecutionCount("write_file"), Is.Zero);

        var (receipt, recovered) = driver.ReopenAndReconcile(outcome.LastCommitId!);
        Assert.That(receipt, Is.Null);
        Assert.That(recovered.NeedsInspection, Is.True);
        Assert.That(recovered.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000001")].Outcome,
                    Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.EqualTo(1));
        Assert.That(driver.GetExecutionCount("write_file"), Is.Zero);
    }

    // P1-5 场景 6 & 7：工具 1 事务 B 已持久化但响应丢失 → 重开核对确认 ConfirmedResult，工具 1 保持 1 次且工具 2 保持 0 次。
    [Test]
    public void Driver_TxBLostResponseAfterCommit_ReopenConfirmsResultWithoutReplayAndBlocksSecondTool()
    {
        var (_, driver, calls) = CreatePreparedTwoToolDriver();

        var outcome = driver.ExecuteRound(SessionId, TurnId, RunId, 2, calls,
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.TxBLostResponseAfterCommit, "call-00000001"));

        Assert.That(outcome.StoppedDueToFault, Is.True);
        Assert.That(driver.IsWriterPoisoned, Is.True);
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.EqualTo(1));
        Assert.That(driver.GetExecutionCount("write_file"), Is.Zero);

        var (receipt, recovered) = driver.ReopenAndReconcile(outcome.LastCommitId!);
        Assert.That(receipt, Is.Not.Null);
        Assert.That(recovered.NeedsInspection, Is.False);
        Assert.That(recovered.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000001")].Outcome,
                    Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(driver.GetExecutionCount("apply_patch"), Is.EqualTo(1));
        Assert.That(driver.GetExecutionCount("write_file"), Is.Zero);
    }

    [Test]
    public void ProtocolBoundary_CannotAdvanceAcrossIncompleteToolRound()
    {
        var sm = CreateSession();
        sm.Commit(new ContractCommitRequest(SessionId, "commit-round-decl", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "read_file", "disp-1"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "read_file", "filesystem.read", false, "r1"),
            new ToolDeclaredEvent(TurnId, RunId, "call-00000002", "c2", 1, "read_file", "disp-2"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000002", "c2", "read_file", "filesystem.read", false, "r2")
        ]));

        sm.Commit(new ContractCommitRequest(SessionId, "commit-settle-1", [
            new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "ok1")
        ]));

        var ex = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "commit-premature-boundary", [
                new ProtocolBoundaryAdvancedEvent(5, RunId)
            ])));
        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.InvalidProtocolBoundary));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.Zero);

        sm.Commit(new ContractCommitRequest(SessionId, "commit-settle-2", [
            new ToolConfirmedResultEvent(TurnId, RunId, "call-00000002", true, "ok2"),
            new ProtocolMessageAppendedEvent(RunId, 2, "Assistant", DeclaredCallIds : ["c1", "c2"]),
            new ProtocolMessageAppendedEvent(RunId, 3, "Tool", ToolCallId : "c1"),
            new ProtocolMessageAppendedEvent(RunId, 4, "Tool", ToolCallId : "c2"),
            new ProtocolBoundaryAdvancedEvent(5, RunId)
        ]));
        Assert.That(sm.GetRecoveryView().CompleteProtocolBoundary, Is.EqualTo(5));
    }

    [Test]
    public void MultiToolMixedRound_OutOfOrderCompletionAndPartialUnknown_PreservesDeclarationOrderAndBlocksLater()
    {
        var sm = CreateSession();

        sm.Commit(new ContractCommitRequest(SessionId, "c-round", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "ro_1", 0, "read_file", "d1"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "ro_1", "read_file", "filesystem.read", false, "read"),
            new ToolDeclaredEvent(TurnId, RunId, "call-00000002", "se_2", 1, "edit_file", "d2"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000002", "se_2", "edit_file", "filesystem.write", true, "edit"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000002", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once"),
            new ToolDeclaredEvent(TurnId, RunId, "call-00000003", "se_3", 2, "write_file", "d3"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000003", "se_3", "write_file", "filesystem.write", true, "write"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000003", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        sm.Commit(new ContractCommitRequest(SessionId, "c-se2-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000002", "se_2", "edit_file",
                                                  "filesystem.write", true, 2, "se2 inflight")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-ro1-done", [
            new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "file text")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-se2-unk", [
            new ToolUnknownResultEvent(TurnId, RunId, "call-00000002", false, true, "replace failed")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-se3-ns", [
            new ToolKnownNotStartedEvent(TurnId, RunId, "call-00000003", "earlier tool left outcomes unknown"),
            new ProtocolMessageAppendedEvent(RunId, 2, "Assistant", DeclaredCallIds : ["ro_1", "se_2", "se_3"]),
            new ProtocolMessageAppendedEvent(RunId, 3, "Tool", ToolCallId : "ro_1"),
            new ProtocolMessageAppendedEvent(RunId, 4, "Tool", ToolCallId : "se_2"),
            new ProtocolMessageAppendedEvent(RunId, 5, "Tool", ToolCallId : "se_3"),
            new ProtocolBoundaryAdvancedEvent(6, RunId)
        ]));

        var view     = sm.GetRecoveryView();
        var replayed = sm.RebuildFromCommittedEvents();

        var k1 = new ToolInvocationKey(SessionId, RunId, "call-00000001");
        var k2 = new ToolInvocationKey(SessionId, RunId, "call-00000002");
        var k3 = new ToolInvocationKey(SessionId, RunId, "call-00000003");

        Assert.That(view.Invocations[k1].RoundIndex, Is.EqualTo(0));
        Assert.That(view.Invocations[k1].Outcome, Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(view.Invocations[k2].RoundIndex, Is.EqualTo(1));
        Assert.That(view.Invocations[k2].Outcome, Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(view.Invocations[k3].RoundIndex, Is.EqualTo(2));
        Assert.That(view.Invocations[k3].Outcome, Is.EqualTo(ToolOutcomeState.KnownNotStarted));
        Assert.That(view.NeedsInspection, Is.True);
        Assert.That(view.UnacknowledgedUnknownInvocations, Is.EqualTo(new[] { k2 }));
        Assert.That(view.CompleteProtocolBoundary, Is.EqualTo(6));

        Assert.That(replayed.LastCommitPosition, Is.EqualTo(view.LastCommitPosition));
        Assert.That(replayed.NeedsInspection, Is.EqualTo(view.NeedsInspection));
        Assert.That(replayed.UnacknowledgedUnknownInvocations, Is.EqualTo(view.UnacknowledgedUnknownInvocations));
        Assert.That(replayed.CompleteProtocolBoundary, Is.EqualTo(view.CompleteProtocolBoundary));
    }

    [Test]
    public void RunFinished_DuplicateWithDifferentCommitId_IsRejected()
    {
        var sm = CreateSession();
        sm.Commit(new ContractCommitRequest(SessionId, "c-finish-1", [
            new RunFinishedEvent(TurnId, RunId, "Completed")
        ]));

        var replay = sm.Commit(new ContractCommitRequest(SessionId, "c-finish-1", [
            new RunFinishedEvent(TurnId, RunId, "Completed")
        ]));
        Assert.That(replay.WasIdempotentReplay, Is.True);

        var ex = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-finish-2", [
                new RunFinishedEvent(TurnId, RunId, "Failed", "overwrite")
            ])));
        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));
        Assert.That(sm.GetRecoveryView().Runs[RunId].Status, Is.EqualTo("Completed"));
    }
}
