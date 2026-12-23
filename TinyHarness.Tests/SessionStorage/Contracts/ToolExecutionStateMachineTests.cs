using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>验证 R1-A 工具执行状态机：五维正交语义、正常/取消/D2/失败/未知路径、能力契约、MCP 图片意图与终态冲突拒绝。</para>
///     <para>Verifies the R1-A tool execution state machine: orthogonal dimensions, normal/cancel/D2/failure/unknown paths, capability rules, MCP image intent, and terminal conflict rejection.</para>
/// </summary>
public sealed class ToolExecutionStateMachineTests
{
    private const string SessionId = "11111111111111111111111111111111";
    private const string TurnId    = "turn-1";
    private const string RunId     = "run-1";

    private static ReferenceContractStateMachine CreateInitializedMachine()
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-init", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent(TurnId, "edit file"),
            new RunStartedEvent(TurnId, RunId, 1),
            new ProtocolMessageAppendedEvent(RunId, 0, "System"),
            new ProtocolMessageAppendedEvent(RunId, 1, "User")
        ]));
        return sm;
    }

    [Test]
    public void SideEffectTool_NormalLifecycle_ProgressesThroughTxAAndTxBWithStableIdentity()
    {
        var sm  = CreateInitializedMachine();
        var key = new ToolInvocationKey(SessionId, RunId, "call-00000001");

        sm.Commit(new ContractCommitRequest(SessionId, "c-decl", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "raw_call_1", 0, "apply_patch", "disp-1")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-prep", [
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "raw_call_1", "apply_patch", "filesystem.write",
                                  true, "patch a.txt")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-auth", [
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        // 准备与授权后尚未提交事务 A：不推断已执行，不触发检查阻断。
        var beforeTxA = sm.GetRecoveryView();
        Assert.That(beforeTxA.Invocations[key].Lifecycle, Is.EqualTo(ToolLifecycleStage.Authorized));
        Assert.That(beforeTxA.Invocations[key].Outcome, Is.EqualTo(ToolOutcomeState.Pending));
        Assert.That(beforeTxA.Invocations[key].BusinessSucceeded, Is.Null);
        Assert.That(beforeTxA.NeedsInspection, Is.False);

        // 事务 A：合法携带已核实的轮前完整协议边界 2，初始即为 UnknownResult 且阻断非只读。
        sm.Commit(new ContractCommitRequest(SessionId, "c-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000001", "raw_call_1", "apply_patch",
                                                  "filesystem.write", true, 2, "inflight side effect")
        ]));

        var afterTxA = sm.GetRecoveryView();
        Assert.That(afterTxA.Invocations[key].Lifecycle, Is.EqualTo(ToolLifecycleStage.IntentCommitted));
        Assert.That(afterTxA.Invocations[key].Outcome, Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(afterTxA.Invocations[key].HasDurableIntent, Is.True);
        Assert.That(afterTxA.Invocations[key].RequiresInspection, Is.True);
        Assert.That(afterTxA.NeedsInspection, Is.True);
        Assert.That(afterTxA.CanDispatchSideEffects, Is.False);
        Assert.That(afterTxA.UnacknowledgedUnknownInvocations, Is.EqualTo(new[] { key }));

        // 事务 B：结算 ConfirmedResult（Succeeded=true）并补齐协议配对消息，解除阻断，展示项身份保持 disp-1。
        sm.Commit(new ContractCommitRequest(SessionId, "c-txb", [
            new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "Applied 1 file",
                                         [new ContractPatchFileState("a.txt", PatchChange.ConfirmedState)]),
            new ProtocolMessageAppendedEvent(RunId, 2, "Assistant", DeclaredCallIds : ["raw_call_1"]),
            new ProtocolMessageAppendedEvent(RunId, 3, "Tool", ToolCallId : "raw_call_1"),
            new ProtocolBoundaryAdvancedEvent(4, RunId)
        ]));

        var afterTxB = sm.GetRecoveryView();
        var inv      = afterTxB.Invocations[key];
        Assert.That(inv.Lifecycle, Is.EqualTo(ToolLifecycleStage.Settled));
        Assert.That(inv.Outcome, Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(inv.BusinessSucceeded, Is.True);
        Assert.That(inv.DisplayEntryId, Is.EqualTo("disp-1"));
        Assert.That(inv.RequiresInspection, Is.False);
        Assert.That(afterTxB.NeedsInspection, Is.False);
        Assert.That(afterTxB.CanDispatchSideEffects, Is.True);
        Assert.That(afterTxB.CompleteProtocolBoundary, Is.EqualTo(4));
        Assert.That(sm.RebuildFromCommittedEvents().Invocations[key], Is.EqualTo(inv));
    }

    [Test]
    public void ReadOnlyTool_SettlesConfirmedFailureWithoutTxA_AndDoesNotBlockInspection()
    {
        var sm  = CreateInitializedMachine();
        var key = new ToolInvocationKey(SessionId, RunId, "call-00000001");

        sm.Commit(new ContractCommitRequest(SessionId, "c-decl-prep", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "raw_ro", 0, "read_file", "disp-ro"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "raw_ro", "read_file", "filesystem.read",
                                  false, "read missing.txt")
        ]));

        // 只读工具无需人工审批和事务 A；业务失败（Succeeded=false）仍属于 ConfirmedResult，不触发检查阻断。
        sm.Commit(new ContractCommitRequest(SessionId, "c-settle", [
            new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", false, "file not found")
        ]));

        var view = sm.GetRecoveryView();
        var inv  = view.Invocations[key];
        Assert.That(inv.Outcome, Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(inv.BusinessSucceeded, Is.False);
        Assert.That(inv.HasDurableIntent, Is.False);
        Assert.That(inv.RequiresInspection, Is.False);
        Assert.That(view.NeedsInspection, Is.False);
        Assert.That(view.CanDispatchSideEffects, Is.True);
    }

    [Test]
    public void D2_CancelAfterIntentBeforeDispatch_SettlesKnownNotStartedAndClearsInspection()
    {
        var sm  = CreateInitializedMachine();
        var key = new ToolInvocationKey(SessionId, RunId, "call-00000001");

        sm.Commit(new ContractCommitRequest(SessionId, "c-decl", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "call_d2", 0, "apply_patch", "disp-d2"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "call_d2", "apply_patch", "filesystem.write",
                                  true, "patch file"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.PolicyAutoAllowed, "Auto-allowed")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000001", "call_d2", "apply_patch",
                                                  "filesystem.write", true, 2, "inflight")
        ]));
        Assert.That(sm.GetRecoveryView().NeedsInspection, Is.True);

        sm.Commit(new ContractCommitRequest(SessionId, "c-d2-cancel", [
            new ToolKnownNotStartedEvent(TurnId, RunId, "call-00000001", "The run was cancelled before this call started.")
        ]));

        var view = sm.GetRecoveryView();
        var inv  = view.Invocations[key];
        Assert.That(inv.Lifecycle, Is.EqualTo(ToolLifecycleStage.Settled));
        Assert.That(inv.Outcome, Is.EqualTo(ToolOutcomeState.KnownNotStarted));
        Assert.That(inv.BusinessSucceeded, Is.Null);
        Assert.That(inv.NotStartedReason, Is.EqualTo("The run was cancelled before this call started."));
        Assert.That(view.NeedsInspection, Is.False);
        Assert.That(view.UnacknowledgedUnknownInvocations, Is.Empty);
    }

    [Test]
    public void KnownNotStarted_WithoutReasonOrEvidence_IsRejectedAndDoesNotMutateProjection()
    {
        var sm = CreateInitializedMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-decl", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "apply_patch", "disp-1"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch", "filesystem.write",
                                  true, "patch"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch",
                                                  "filesystem.write", true, 2, "inflight")
        ]));
        var before = sm.GetRecoveryView();

        var ex = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-bad-ns", [
                new ToolKnownNotStartedEvent(TurnId, RunId, "call-00000001", "   ", Approval : "Allow once")
            ])));

        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));
        Assert.That(sm.GetRecoveryView().LastCommitPosition, Is.EqualTo(before.LastCommitPosition));
        Assert.That(sm.GetRecoveryView().NeedsInspection, Is.True);
    }

    [Test]
    public void PartialPatchUnknownState_CannotBeDowngradedToConfirmedResult_AndStaysUnknown()
    {
        var sm  = CreateInitializedMachine();
        var key = new ToolInvocationKey(SessionId, RunId, "call-00000001");
        sm.Commit(new ContractCommitRequest(SessionId, "c-decl", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "patch_1", 0, "apply_patch", "disp-p"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "patch_1", "apply_patch", "filesystem.write",
                                  true, "patch 2 files"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000001", "patch_1", "apply_patch",
                                                  "filesystem.write", true, 2, "inflight")
        ]));

        var ex = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-bad-confirmed", [
                new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", false, "partial",
                [
                    new ContractPatchFileState("a.txt", PatchChange.ConfirmedState),
                    new ContractPatchFileState("b.txt", PatchChange.UnknownState)
                ])
            ])));
        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

        sm.Commit(new ContractCommitRequest(SessionId, "c-unknown", [
            new ToolUnknownResultEvent(TurnId, RunId, "call-00000001", false, true, "temp cleanup failed",
            [
                new ContractPatchFileState("a.txt", PatchChange.ConfirmedState),
                new ContractPatchFileState("b.txt", PatchChange.UnknownState)
            ])
        ]));

        var view = sm.GetRecoveryView();
        Assert.That(view.Invocations[key].Lifecycle, Is.EqualTo(ToolLifecycleStage.Settled));
        Assert.That(view.Invocations[key].Outcome, Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(view.Invocations[key].BusinessSucceeded, Is.False);
        Assert.That(view.NeedsInspection, Is.True);
        Assert.That(view.CanDispatchSideEffects, Is.False);
    }

    [TestCase("filesystem.write", true)]
    [TestCase("mcp.call", true)]
    [TestCase("custom.unknown.cap", true)]
    public void NonReadOnlyOrUnknownCapability_WithoutTxA_IsRejectedOnSettlement(string capability, bool sideEffects)
    {
        var sm = CreateInitializedMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-decl", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "tool_x", "disp-x"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "tool_x", capability, sideEffects, "op"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        var ex = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-skip-txa", [
                new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "ran without intent")
            ])));

        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.MissingExecutionIntent));
        Assert.That(sm.GetRecoveryView().Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000001")].Outcome,
                    Is.EqualTo(ToolOutcomeState.Pending));
    }

    [Test]
    public void CapabilityAndSideEffectsMismatch_CannotGuessFromToolName()
    {
        var sm = CreateInitializedMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-decl", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "read_file", "disp-1")
        ]));

        var ex = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-bad-cap", [
                new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "read_file", ToolCapabilities.McpCall,
                                      false, "disguised mcp")
            ])));
        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.ConflictingToolIdentity));
    }

    [Test]
    public void TerminalConflicts_DuplicateOrContradictorySettlements_AreRejectedWithoutMutation()
    {
        var sm  = CreateInitializedMachine();
        var key = new ToolInvocationKey(SessionId, RunId, "call-00000001");
        sm.Commit(new ContractCommitRequest(SessionId, "c-decl", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "write_file", "disp-1"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "write_file", "filesystem.write", true, "w"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000001", "c1", "write_file",
                                                  "filesystem.write", true, 2, "inflight")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-txb", [
            new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "ok")
        ]));
        var settledPosition = sm.LastCommitPosition;

        var dupEx = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-txb-dup-id", [
                new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "ok")
            ])));
        Assert.That(dupEx!.Kind, Is.EqualTo(ContractErrorKind.DuplicateTerminalEvent));

        var conflictNotStarted = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-conflict-ns", [
                new ToolKnownNotStartedEvent(TurnId, RunId, "call-00000001", "cancelled")
            ])));
        Assert.That(conflictNotStarted!.Kind, Is.EqualTo(ContractErrorKind.TerminalStateConflict));

        var conflictUnknown = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-conflict-unk", [
                new ToolUnknownResultEvent(TurnId, RunId, "call-00000001", null, true, "downgrade")
            ])));
        Assert.That(conflictUnknown!.Kind, Is.EqualTo(ContractErrorKind.TerminalStateConflict));

        Assert.That(sm.LastCommitPosition, Is.EqualTo(settledPosition));
        Assert.That(sm.GetRecoveryView().Invocations[key].Outcome, Is.EqualTo(ToolOutcomeState.ConfirmedResult));
    }

    [Test]
    public void ProtocolCallIdReuseAcrossRoundsAndRuns_KeepsDistinctStableInvocations()
    {
        var sm = CreateInitializedMachine();

        sm.Commit(new ContractCommitRequest(SessionId, "c-r1", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "same_call", 0, "read_file", "d1"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "same_call", "read_file", "filesystem.read", false, "r1"),
            new ToolConfirmedResultEvent(TurnId, RunId, "call-00000001", true, "content1")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-r2", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000002", "same_call", 0, "read_file", "d2"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000002", "same_call", "read_file", "filesystem.read", false, "r2"),
            new ToolConfirmedResultEvent(TurnId, RunId, "call-00000002", false, "missing")
        ]));

        sm.Commit(new ContractCommitRequest(SessionId, "c-run2", [
            new RunFinishedEvent(TurnId, RunId, "Completed"),
            new RunStartedEvent(TurnId, "run-2", 1),
            new ToolDeclaredEvent(TurnId, "run-2", "call-00000001", "same_call", 0, "read_file", "d3"),
            new ToolPreparedEvent(TurnId, "run-2", "call-00000001", "same_call", "read_file", "filesystem.read", false, "r3"),
            new ToolConfirmedResultEvent(TurnId, "run-2", "call-00000001", true, "content3")
        ]));

        var view = sm.GetRecoveryView();
        Assert.That(view.Invocations.Count, Is.EqualTo(3));
        Assert.That(view.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000001")].BusinessSucceeded, Is.True);
        Assert.That(view.Invocations[new ToolInvocationKey(SessionId, RunId, "call-00000002")].BusinessSucceeded, Is.False);
        Assert.That(view.Invocations[new ToolInvocationKey(SessionId, "run-2", "call-00000001")].BusinessSucceeded, Is.True);
    }

    [Test]
    public void McpImagePreRead_EnforcesAtomicImageObservationIntentInTxA()
    {
        var sm  = CreateInitializedMachine();
        var key = new ToolInvocationKey(SessionId, RunId, "host-image-001");

        sm.Commit(new ContractCommitRequest(SessionId, "c-mcp-prep", [
            new ToolDeclaredEvent(TurnId, RunId, "host-image-001", "host-image-001", 0, "inspect_media", "disp-img"),
            new ToolPreparedEvent(TurnId, RunId, "host-image-001", "host-image-001", "inspect_media",
                                  ToolCapabilities.McpCall, true, "pre-read image",
                                  RequiresMcpImageObservationIntent : true),
            new ToolAuthorizedEvent(TurnId, RunId, "host-image-001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        // 缺少原子图片观察意图的事务 A → 明确拒绝。
        var missingObsEx = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-mcp-txa-missing-obs", [
                new ToolExecutionIntentCommittedEvent(TurnId, RunId, "host-image-001", "host-image-001", "inspect_media",
                                                      ToolCapabilities.McpCall, true, 2, "mcp image pre-read inflight",
                                                      IncludesMcpImageObservationIntent : false)
            ])));
        Assert.That(missingObsEx!.Kind, Is.EqualTo(ContractErrorKind.MissingExecutionIntent));

        // 携带原子图片观察意图的事务 A → 合法通过。
        sm.Commit(new ContractCommitRequest(SessionId, "c-mcp-txa-ok", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "host-image-001", "host-image-001", "inspect_media",
                                                  ToolCapabilities.McpCall, true, 2, "mcp image pre-read inflight",
                                                  IncludesMcpImageObservationIntent : true)
        ]));

        var view = sm.GetRecoveryView();
        Assert.That(view.Invocations[key].HasDurableIntent, Is.True);
        Assert.That(view.Invocations[key].HasMcpImageObservationIntent, Is.True);
        Assert.That(view.Invocations[key].Outcome, Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(view.NeedsInspection, Is.True);
    }
}
