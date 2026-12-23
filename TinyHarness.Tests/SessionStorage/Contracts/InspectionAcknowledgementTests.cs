namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>验证 R1-A 检查确认（Inspection Acknowledgement）范围、历史不可篡改、多轮确认、再次阻断及非法位置拒绝。</para>
///     <para>Verifies R1-A inspection acknowledgement scope, historical immutability, multi-round acknowledgement, re-blocking, and out-of-bounds rejection.</para>
/// </summary>
public sealed class InspectionAcknowledgementTests
{
    private const string SessionId = "44444444444444444444444444444444";
    private const string TurnId    = "turn-1";
    private const string RunId     = "run-1";

    private static ReferenceContractStateMachine CreateSessionWithUnknown(
        out ToolInvocationKey firstUnknownKey, out long firstUnknownCommitPos)
    {
        var sm = new ReferenceContractStateMachine();
        sm.Commit(new ContractCommitRequest(SessionId, "c-init", [
            new SessionCreatedEvent(SessionId, @"C:\ws", "model-a"),
            new TurnCreatedEvent(TurnId, "side effect"),
            new RunStartedEvent(TurnId, RunId, 1),
            new ProtocolMessageAppendedEvent(RunId, 0, "System"),
            new ProtocolMessageAppendedEvent(RunId, 1, "User")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-u1-prep", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000001", "c1", 0, "apply_patch", "d1"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch", "filesystem.write", true, "p1"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        var txA = sm.Commit(new ContractCommitRequest(SessionId, "c-u1-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000001", "c1", "apply_patch",
                                                  "filesystem.write", true, 2, "u1 unknown")
        ]));
        firstUnknownKey       = new ToolInvocationKey(SessionId, RunId, "call-00000001");
        firstUnknownCommitPos = txA.CommitPosition;
        return sm;
    }

    [Test]
    public void SingleUnknown_AckClearsBlockingWithoutRewritingHistoricalOutcome_AndSurvivesReopen()
    {
        var sm = CreateSessionWithUnknown(out var key1, out var pos1);

        sm.Commit(new ContractCommitRequest(SessionId, "c-ack-1", [
            new InspectionAcknowledgedEvent("ack-1", pos1, DateTimeOffset.UtcNow)
        ]));

        var view     = sm.GetRecoveryView();
        var reopened = sm.RebuildFromCommittedEvents();
        Assert.That(view.NeedsInspection, Is.False);
        Assert.That(view.CanDispatchSideEffects, Is.True);
        Assert.That(view.UnacknowledgedUnknownInvocations, Is.Empty);
        Assert.That(view.Invocations[key1].Outcome, Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(view.Invocations[key1].RequiresInspection, Is.False);

        Assert.That(reopened.NeedsInspection, Is.False);
        Assert.That(reopened.Invocations[key1].Outcome, Is.EqualTo(ToolOutcomeState.UnknownResult));
    }

    [Test]
    public void MultipleUnknowns_SingleAckCoversAllUpToPosition_AndNewUnknownReblocks()
    {
        var sm = CreateSessionWithUnknown(out var key1, out _);

        sm.Commit(new ContractCommitRequest(SessionId, "c-u2-prep", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000002", "c2", 1, "run_shell", "d2"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000002", "c2", "run_shell", "process.exec", true, "s2"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000002", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        var u2Pos = sm.Commit(new ContractCommitRequest(SessionId, "c-u2-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000002", "c2", "run_shell",
                                                  "process.exec", true, 2, "u2 unknown")
        ])).CommitPosition;
        var key2 = new ToolInvocationKey(SessionId, RunId, "call-00000002");

        Assert.That(sm.GetRecoveryView().UnacknowledgedUnknownInvocations, Is.EquivalentTo(new[] { key1, key2 }));

        sm.Commit(new ContractCommitRequest(SessionId, "c-ack-both", [
            new InspectionAcknowledgedEvent("ack-both", u2Pos, DateTimeOffset.UtcNow)
        ]));
        Assert.That(sm.GetRecoveryView().NeedsInspection, Is.False);

        sm.Commit(new ContractCommitRequest(SessionId, "c-run2", [
            new SessionRecoveredEvent(RunId, 2, "Recovered after interrupted run-1"),
            new RunStartedEvent(TurnId, "run-2", 1),
            new ToolDeclaredEvent(TurnId, "run-2", "call-00000001", "c3", 0, "apply_patch", "d3"),
            new ToolPreparedEvent(TurnId, "run-2", "call-00000001", "c3", "apply_patch", "filesystem.write", true, "p3"),
            new ToolAuthorizedEvent(TurnId, "run-2", "call-00000001", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        var u3Pos = sm.Commit(new ContractCommitRequest(SessionId, "c-u3-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, "run-2", "call-00000001", "c3", "apply_patch",
                                                  "filesystem.write", true, 2, "u3 unknown")
        ])).CommitPosition;
        var key3 = new ToolInvocationKey(SessionId, "run-2", "call-00000001");

        var reblocked = sm.GetRecoveryView();
        Assert.That(reblocked.NeedsInspection, Is.True);
        Assert.That(reblocked.CanDispatchSideEffects, Is.False);
        Assert.That(reblocked.UnacknowledgedUnknownInvocations, Is.EqualTo(new[] { key3 }));
        Assert.That(reblocked.Invocations[key1].Outcome, Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(reblocked.Invocations[key2].Outcome, Is.EqualTo(ToolOutcomeState.UnknownResult));

        sm.Commit(new ContractCommitRequest(SessionId, "c-ack-2", [
            new InspectionAcknowledgedEvent("ack-2", u3Pos, DateTimeOffset.UtcNow)
        ]));
        Assert.That(sm.GetRecoveryView().NeedsInspection, Is.False);
        Assert.That(sm.GetRecoveryView().AcknowledgedThroughCommitPosition, Is.EqualTo(u3Pos));
    }

    [Test]
    public void PartialAckPosition_LeavesNewerUnknownBlocked_AndOldAckReplayIsIdempotent()
    {
        var sm = CreateSessionWithUnknown(out var key1, out var pos1);

        sm.Commit(new ContractCommitRequest(SessionId, "c-u2-prep", [
            new ToolDeclaredEvent(TurnId, RunId, "call-00000002", "c2", 1, "write_file", "d2"),
            new ToolPreparedEvent(TurnId, RunId, "call-00000002", "c2", "write_file", "filesystem.write", true, "p2"),
            new ToolAuthorizedEvent(TurnId, RunId, "call-00000002", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));
        sm.Commit(new ContractCommitRequest(SessionId, "c-u2-txa", [
            new ToolExecutionIntentCommittedEvent(TurnId, RunId, "call-00000002", "c2", "write_file",
                                                  "filesystem.write", true, 2, "u2 unknown")
        ]));
        var key2 = new ToolInvocationKey(SessionId, RunId, "call-00000002");

        var ackReq = new ContractCommitRequest(SessionId, "c-ack-pos1", [
            new InspectionAcknowledgedEvent("ack-pos1", pos1, DateTimeOffset.UtcNow)
        ]);
        sm.Commit(ackReq);

        var view = sm.GetRecoveryView();
        Assert.That(view.NeedsInspection, Is.True);
        Assert.That(view.UnacknowledgedUnknownInvocations, Is.EqualTo(new[] { key2 }));
        Assert.That(view.Invocations[key1].RequiresInspection, Is.False);
        Assert.That(view.Invocations[key2].RequiresInspection, Is.True);

        var replay = sm.Commit(ackReq);
        Assert.That(replay.WasIdempotentReplay, Is.True);
        Assert.That(sm.GetRecoveryView().UnacknowledgedUnknownInvocations, Is.EqualTo(new[] { key2 }));
    }

    [Test]
    public void OutOfBoundsOrRewoundAckPosition_IsRejected()
    {
        var sm = CreateSessionWithUnknown(out _, out var pos1);

        var zeroEx = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-ack-zero", [
                new InspectionAcknowledgedEvent("ack-zero", 0, DateTimeOffset.UtcNow)
            ])));
        Assert.That(zeroEx!.Kind, Is.EqualTo(ContractErrorKind.InvalidAcknowledgementPosition));

        var futurePos = sm.LastCommitPosition + 1;
        var futureEx = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-ack-future", [
                new InspectionAcknowledgedEvent("ack-future", futurePos, DateTimeOffset.UtcNow)
            ])));
        Assert.That(futureEx!.Kind, Is.EqualTo(ContractErrorKind.InvalidAcknowledgementPosition));

        sm.Commit(new ContractCommitRequest(SessionId, "c-ack-valid", [
            new InspectionAcknowledgedEvent("ack-valid", pos1, DateTimeOffset.UtcNow)
        ]));
        var rewindEx = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(SessionId, "c-ack-rewind", [
                new InspectionAcknowledgedEvent("ack-rewind", pos1 - 1, DateTimeOffset.UtcNow)
            ])));
        Assert.That(rewindEx!.Kind, Is.EqualTo(ContractErrorKind.InvalidAcknowledgementPosition));
    }
}
