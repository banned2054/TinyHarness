using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2B;

/// <summary>
///     <para>R2-B 工具五维状态机（T1～T15）、协议边界与恢复契约测试。</para>
///     <para>R2-B five-dimensional tool state machine (T1–T15), protocol boundary, and recovery contract tests.</para>
/// </summary>
[TestFixture]
public sealed class R2BToolStateMachineTests
{
    private const string SessionA = "11111111111111111111111111111111";

    private static async Task<(SessionContentDatabase Db, SessionContentIncrementalStore Store)> CreateStoreAsync(string root)
    {
        var db = new SessionContentDatabase(root);
        await db.CreateNewAsync(CancellationToken.None);
        var store = new SessionContentIncrementalStore(db);
        await store.CreateSessionAsync(SessionA, @"C:\workspace\r2b", "gpt-5", 1000, CancellationToken.None);
        return (db, store);
    }

    private static SessionContentIncrementalStore ReopenStore(string root) =>
        new(new SessionContentDatabase(root));

    [Test]
    public async Task ReadOnlyTool_AndDualResultBlobSharing_ReopensFromDisk()
    {
        using var ws = new R2BTestWorkspace("r2b-readonly");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "inspect file", "m0", 0, "d-u0", "e0", "r1", 0)
                ]),
            CancellationToken.None);

        var r2 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c2", r1.CommitPosition, 1002,
                [
                    new DeclareToolCallFact("t1", "r1", "inv-1", "call-1", 0, 0, "read_file", "d-t1", "{\"path\":\"a.cs\"}", "e1"),
                    new PrepareToolCallFact("t1", "r1", "inv-1", "call-1", "read_file", "filesystem.read", "read a.cs", false, "e2"),
                    new SettleToolConfirmedResultFact(
                        "t1", "r1", "inv-1", Succeeded : true,
                        ProtocolResultText : "hello-world", UiResultText : "hello-world",
                        StdoutText : null, StderrText : null, ExitCode : 0,
                        TimedOut : false, OutputTruncated : false, PatchFiles : null,
                        EventId : "e3")
                ]),
            CancellationToken.None);

        Assert.That(r2.CommitPosition, Is.EqualTo(2));

        var reopened = ReopenStore(ws.RootPath);
        var snap     = await reopened.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        Assert.That(snap.ToolCalls, Has.Count.EqualTo(1));
        var tc = snap.ToolCalls[0];
        Assert.That(tc.SideEffects, Is.False);
        Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.Settled));
        Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
        Assert.That(tc.BusinessSucceeded, Is.True);
        Assert.That(tc.ProtocolResultContentId, Is.Not.Null);
        Assert.That(tc.UiResultContentId, Is.EqualTo(tc.ProtocolResultContentId));
        Assert.That(snap.RequiresInspection, Is.False);
        Assert.That(snap.CanDispatchSideEffects, Is.True);
    }

    [Test]
    public async Task T6_AuthorizationGate_RejectsPreparedOnly_NotRequired_AndDenied_ForSideEffectsAndUnknownCapability()
    {
        using var ws = new R2BTestWorkspace("r2b-t6-gate");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "write", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-w", "call-w", 0, 0, "write_file", "d-tw", null, "e1"),
                    new PrepareToolCallFact("t1", "r1", "inv-w", "call-w", "write_file", "filesystem.write", "write file", false, "e2"),
                    new DeclareToolCallFact("t1", "r1", "inv-u", "call-u", 1, 0, "custom_tool", "d-tu", null, "e3"),
                    new PrepareToolCallFact("t1", "r1", "inv-u", "call-u", "custom_tool", "custom.unknown.cap", "unknown cap", false, "e4")
                ]),
            CancellationToken.None);

        // 1. 仅 Prepared（未 Authorized）禁止进入 TxA。
        var exPrepared = await Assert.ThrowsAsync<SessionContentStoreException>(async () => await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-txa-prep", r1.CommitPosition, 1002,
                [
                    new CommitExecutionIntentFact("t1", "r1", "inv-w", "call-w", "write_file", "filesystem.write", 1, "write", "e5")
                ]),
            CancellationToken.None));
        Assert.That(exPrepared!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 2. 未知能力同样按副作用处理，禁止 Prepared 直接进入 TxA。
        var exUnknownCap = await Assert.ThrowsAsync<SessionContentStoreException>(async () => await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-txa-unk", r1.CommitPosition, 1002,
                [
                    new CommitExecutionIntentFact("t1", "r1", "inv-u", "call-u", "custom_tool", "custom.unknown.cap", 1, "unknown", "e6")
                ]),
            CancellationToken.None));
        Assert.That(exUnknownCap!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 3. 非只读/未知能力禁止使用 AuthorizationStatus.NotRequired。
        var exNotReq = await Assert.ThrowsAsync<SessionContentStoreException>(async () => await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-auth-notreq", r1.CommitPosition, 1003,
                [
                    new AuthorizeToolCallFact("t1", "r1", "inv-w", SessionContentAuthorizationStatus.NotRequired, "skip", null, null, "e7")
                ]),
            CancellationToken.None));
        Assert.That(exNotReq!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 4. ExplicitlyDenied 结为 KnownNotStarted，后续禁止 TxA。
        var rDeny = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-auth-deny", r1.CommitPosition, 1004,
                [
                    new AuthorizeToolCallFact("t1", "r1", "inv-u", SessionContentAuthorizationStatus.ExplicitlyDenied,
                                              "denied", "User rejected custom tool.", "denied", "e8")
                ]),
            CancellationToken.None);

        var exDeniedTxa = await Assert.ThrowsAsync<SessionContentStoreException>(async () => await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-txa-denied", rDeny.CommitPosition, 1005,
                [
                    new CommitExecutionIntentFact("t1", "r1", "inv-u", "call-u", "custom_tool", "custom.unknown.cap", 1, "unknown", "e9")
                ]),
            CancellationToken.None));
        Assert.That(exDeniedTxa!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 5. ExplicitlyAllowed 后 TxA 成功提交。
        var rAllow = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-auth-allow", rDeny.CommitPosition, 1006,
                [
                    new AuthorizeToolCallFact("t1", "r1", "inv-w", SessionContentAuthorizationStatus.ExplicitlyAllowed,
                                              "allowed", null, null, "e10"),
                    new CommitExecutionIntentFact("t1", "r1", "inv-w", "call-w", "write_file", "filesystem.write", 1, "write", "e11")
                ]),
            CancellationToken.None);

        var snap = await ReopenStore(ws.RootPath).ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        var invW = snap.ToolCalls.Single(t => t.InvocationId == "inv-w");
        var invU = snap.ToolCalls.Single(t => t.InvocationId == "inv-u");
        Assert.That(invW.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.IntentCommitted));
        Assert.That(invW.Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        Assert.That(invU.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.Settled));
        Assert.That(invU.Outcome, Is.EqualTo(SessionContentToolOutcome.KnownNotStarted));
        Assert.That(rAllow.CommitPosition, Is.GreaterThan(rDeny.CommitPosition));
    }

    [Test]
    public async Task VerifiedCompleteProtocolBoundary_SupportsMultiRoundInOneRun_AndRejectsUnpairedCutpoints()
    {
        using var ws = new R2BTestWorkspace("r2b-proto-boundary");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        // Round 0: User(0) -> CompleteProtocolBoundary = 1; Assistant(1) declares call-1 & call-2.
        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "multi-tool", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-1", "call-1", 0, 0, "write_file", "d-t1", null, "e1"),
                    new DeclareToolCallFact("t1", "r1", "inv-2", "call-2", 1, 0, "write_file", "d-t2", null, "e2"),
                    new PrepareToolCallFact("t1", "r1", "inv-1", "call-1", "write_file", "filesystem.write", "w1", false, "e3"),
                    new PrepareToolCallFact("t1", "r1", "inv-2", "call-2", "write_file", "filesystem.write", "w2", false, "e4"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-1", SessionContentAuthorizationStatus.PolicyAutoAllowed, "auto", null, null, "e5"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-2", SessionContentAuthorizationStatus.PolicyAutoAllowed, "auto", null, null, "e6")
                ]),
            CancellationToken.None);

        // Assistant 声明工具调用时禁止提前推进边界。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-bad-asst", r1.CommitPosition, 1002,
                [
                    new AppendProtocolMessageFact("r1", "m1", 1, "Assistant", "calling tools",
                                                  DeclaredToolCallIds : ["call-1", "call-2"],
                                                  AdvanceCompleteBoundary : true, EventId : "e-bad-asst")
                ]),
            CancellationToken.None));

        var rAsst = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-asst", r1.CommitPosition, 1003,
                [
                    new AppendProtocolMessageFact("r1", "m1", 1, "Assistant", "calling tools",
                                                  DeclaredToolCallIds : ["call-1", "call-2"],
                                                  AdvanceCompleteBoundary : false, EventId : "e7")
                ]),
            CancellationToken.None);

        // TxA 试图使用落入未配对工具组的切点 (2) 必须拒绝；使用合法切点 (1) 才允许。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-bad-txa", rAsst.CommitPosition, 1004,
                [
                    new CommitExecutionIntentFact("t1", "r1", "inv-1", "call-1", "write_file", "filesystem.write", 2, "w1", "e-bad-txa")
                ]),
            CancellationToken.None));

        var rTxa1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-txa1", rAsst.CommitPosition, 1005,
                [
                    new CommitExecutionIntentFact("t1", "r1", "inv-1", "call-1", "write_file", "filesystem.write", 1, "w1", "e8"),
                    new SettleToolConfirmedResultFact("t1", "r1", "inv-1", true, "ok1", "ok1", null, null, 0, false, false, null, "e9")
                ]),
            CancellationToken.None);

        // 仅配齐 1/2 个 Tool 消息时禁止 AdvanceCompleteBoundary=true。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-bad-tool1", rTxa1.CommitPosition, 1006,
                [
                    new AppendProtocolMessageFact("r1", "m2", 2, "Tool", "ok1", "call-1", "write_file",
                                                  AdvanceCompleteBoundary : true, EventId : "e-bad-t1")
                ]),
            CancellationToken.None));

        // 正常追加 Tool(call-1) 不推进边界，再完成 inv-2 并追加 Tool(call-2) 时才推进边界至 4。
        var rPair = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-pair", rTxa1.CommitPosition, 1007,
                [
                    new AppendProtocolMessageFact("r1", "m2", 2, "Tool", "ok1", "call-1", "write_file",
                                                  AdvanceCompleteBoundary : false, EventId : "e10"),
                    new CommitExecutionIntentFact("t1", "r1", "inv-2", "call-2", "write_file", "filesystem.write", 1, "w2", "e11"),
                    new SettleToolConfirmedResultFact("t1", "r1", "inv-2", true, "ok2", "ok2", null, null, 0, false, false, null, "e12"),
                    new AppendProtocolMessageFact("r1", "m3", 3, "Tool", "ok2", "call-2", "write_file",
                                                  AdvanceCompleteBoundary : true, EventId : "e13")
                ]),
            CancellationToken.None);

        // Round 2（同一 Run r1 内）：边界已推进至 4，新工具 inv-3 的 TxA 使用切点 4 必须成功！
        var rRound2 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-round2", rPair.CommitPosition, 1008,
                [
                    new DeclareToolCallFact("t1", "r1", "inv-3", "call-3", 2, 1, "write_file", "d-t3", null, "e14"),
                    new PrepareToolCallFact("t1", "r1", "inv-3", "call-3", "write_file", "filesystem.write", "w3", false, "e15"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-3", SessionContentAuthorizationStatus.PolicyAutoAllowed, "auto", null, null, "e16"),
                    new AppendProtocolMessageFact("r1", "m4", 4, "Assistant", "round2",
                                                  DeclaredToolCallIds : ["call-3"], AdvanceCompleteBoundary : false, EventId : "e17"),
                    new CommitExecutionIntentFact("t1", "r1", "inv-3", "call-3", "write_file", "filesystem.write", 4, "w3", "e18")
                ]),
            CancellationToken.None);

        var snap = await ReopenStore(ws.RootPath).ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        Assert.That(snap.CompleteProtocolBoundary, Is.EqualTo(4));
        Assert.That(snap.ProtocolMessageCount, Is.EqualTo(5));
        Assert.That(rRound2.CommitPosition, Is.GreaterThan(rPair.CommitPosition));
    }

    [Test]
    public async Task RecoverSession_RewindsUnpairedTail_PreservesUnknownAndAllowsSubsequentRunWrites()
    {
        using var ws = new R2BTestWorkspace("r2b-recover-rewind");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "deploy", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-1", "call-1", 0, 0, "run_shell", "d-t1", null, "e1"),
                    new PrepareToolCallFact("t1", "r1", "inv-1", "call-1", "run_shell", "process.execute", "run", false, "e2"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-1", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e3"),
                    new AppendProtocolMessageFact("r1", "m1-unpaired", 1, "Assistant", "running shell",
                                                  DeclaredToolCallIds : ["call-1"], AdvanceCompleteBoundary : false, EventId : "e4"),
                    new CommitExecutionIntentFact("t1", "r1", "inv-1", "call-1", "run_shell", "process.execute", 1, "shell crash", "e5")
                ]),
            CancellationToken.None);

        // 显式恢复：脱离 r1（不补造 status），回退未配对尾部 m1-unpaired（index=1），保留 UnknownResult 阻断。
        var rRec = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-recover", r1.CommitPosition, 1002,
                [
                    new RecoverSessionFact("r1", RewoundToProtocolBoundary : 1, "Process crashed mid-tool.", "e6")
                ]),
            CancellationToken.None);

        var snapAfterRec = await ReopenStore(ws.RootPath).ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        Assert.That(snapAfterRec.ActiveRunId, Is.Null);
        Assert.That(snapAfterRec.ProtocolMessageCount, Is.EqualTo(1));
        Assert.That(snapAfterRec.RequiresInspection, Is.True);
        Assert.That(snapAfterRec.CanDispatchSideEffects, Is.False);
        Assert.That(snapAfterRec.Runs.Single(r => r.RunId == "r1").Status, Is.Null);
        Assert.That(snapAfterRec.Runs.Single(r => r.RunId == "r1").IsDetachedByRecovery, Is.True);

        // 确认旧风险后，后续新 Run (r2) 从回退后的 protocol_index=1 继续写入，兼容 SQLite UNIQUE 索引与事件槽！
        var rAck = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-ack", rRec.CommitPosition, 1003,
                [
                    new AcknowledgeInspectionFact("ack-1", r1.CommitPosition, 1003, "e7")
                ]),
            CancellationToken.None);

        var rNext = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-next-run", rAck.CommitPosition, 1004,
                [
                    new StartRunFact("t1", "r2", 1),
                    new AppendProtocolMessageFact("r2", "m1-new", 2, "Assistant", "recovered response",
                                                  TurnIdForTimeline : "t1", DisplayEntryId : "d-a1", TimelineEntryKind : "final",
                                                  AdvanceCompleteBoundary : true, EventId : "e8"),
                    new FinishRunFact("t1", "r2", "Completed", null, "m1-new", Steps : 1, ToolExecutions : 0, CompletionAuditEventId : "e9")
                ]),
            CancellationToken.None);

        var snapFinal = await ReopenStore(ws.RootPath).ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        Assert.That(snapFinal.CompleteProtocolBoundary, Is.EqualTo(3));
        Assert.That(snapFinal.ProtocolMessageCount, Is.EqualTo(2));
        Assert.That(snapFinal.RequiresInspection, Is.False);
        Assert.That(snapFinal.CanDispatchSideEffects, Is.True);
        Assert.That(snapFinal.ToolCalls.Single(t => t.InvocationId == "inv-1").Outcome,
                    Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        Assert.That(snapFinal.Runs.Single(r => r.RunId == "r2").Status, Is.EqualTo("Completed"));
        Assert.That(rNext.CommitPosition, Is.GreaterThan(rAck.CommitPosition));
    }

    [Test]
    public async Task PatchFiles_McpImageObservation_AndAckCoverage_EnforceStrictBoundaries()
    {
        using var ws = new R2BTestWorkspace("r2b-patch-mcp-ack");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "patch & mcp", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-patch", "call-p", 0, 0, "apply_patch", "d-tp", null, "e1"),
                    new PrepareToolCallFact("t1", "r1", "inv-patch", "call-p", "apply_patch", "filesystem.write", "patch", false, "e2"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-patch", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e3"),
                    new DeclareToolCallFact("t1", "r1", "inv-mcp", "call-m", 1, 0, "mcp_vision", "d-tm", null, "e4"),
                    new PrepareToolCallFact("t1", "r1", "inv-mcp", "call-m", "mcp_vision", "mcp.call", "mcp image", RequiresMcpImageObservationIntent : true, "e5"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-mcp", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e6")
                ]),
            CancellationToken.None);

        // MCP 图片调用缺原子 image-observation(Unknown) 意图时 TxA 必须拒绝。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-mcp-no-obs", r1.CommitPosition, 1002,
                [
                    new CommitExecutionIntentFact("t1", "r1", "inv-mcp", "call-m", "mcp_vision", "mcp.call", 1, "mcp", "e-bad-mcp")
                ]),
            CancellationToken.None));

        // 1. 先执行 inv-mcp（TxA 带原子 image-observation(Unknown)，TxB 带 Completed 终态与业务失败 ConfirmedResult）。
        var rMcp = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-txa-mcp", r1.CommitPosition, 1003,
                [
                    new CommitExecutionIntentFact(
                        "t1", "r1", "inv-mcp", "call-m", "mcp_vision", "mcp.call", 1, "mcp", "e8",
                        McpImageObservationIntent : new SessionContentMcpImageObservationFact("obs-1", "k1", "Unknown"),
                        McpObservationEventId : "e9"),
                    new SettleToolConfirmedResultFact(
                        "t1", "r1", "inv-mcp", Succeeded : false,
                        ProtocolResultText : "mcp business error", UiResultText : "mcp business error",
                        StdoutText : null, StderrText : null, ExitCode : 1, TimedOut : false, OutputTruncated : false,
                        PatchFiles : null, EventId : "e11",
                        McpObservationTerminal : new SessionContentMcpImageObservationFact("obs-1", "k1", "Completed", "err"),
                        McpObservationEventId : "e12")
                ]),
            CancellationToken.None);

        // 2. 再执行 inv-patch：含未知状态补丁文件禁止结为 ConfirmedResult；必须结为 UnknownResult。
        var rTxa = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-txa-patch", rMcp.CommitPosition, 1004,
                [
                    new CommitExecutionIntentFact("t1", "r1", "inv-patch", "call-p", "apply_patch", "filesystem.write", 1, "patch", "e7")
                ]),
            CancellationToken.None);

        var mixedPatches = new[]
        {
            new SessionContentPatchFileInput("a.cs", SessionContentPatchOperation.Modify, SessionContentPatchFileState.Confirmed, "+a"),
            new SessionContentPatchFileInput("b.cs", SessionContentPatchOperation.Create, SessionContentPatchFileState.Unknown, "+b")
        };

        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-bad-patch", rTxa.CommitPosition, 1005,
                [
                    new SettleToolConfirmedResultFact("t1", "r1", "inv-patch", true, "ok", "ok", null, null, 0, false, false, mixedPatches, "e-bad-p")
                ]),
            CancellationToken.None));

        var rSettle = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-settle", rTxa.CommitPosition, 1006,
                [
                    new SettleToolUnknownResultFact(
                        "t1", "r1", "inv-patch", null, ExecutionIncomplete : true, OutputIncomplete : false,
                        OutputWarning : "b.cs uncertain", Reason : "Partial patch unknown.",
                        ProtocolResultText : "partial", UiResultText : "partial", StdoutText : null, StderrText : null,
                        PatchFiles : mixedPatches, EventId : "e10")
                ]),
            CancellationToken.None);

        // 确认覆盖到 rSettle，解除 inv-patch 阻断。
        var rAck = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-ack1", rSettle.CommitPosition, 1006,
                [
                    new AcknowledgeInspectionFact("ack-1", rSettle.CommitPosition, 1006, "e13")
                ]),
            CancellationToken.None);

        var snapAfterAck = await ReopenStore(ws.RootPath).ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        Assert.That(snapAfterAck.RequiresInspection, Is.False);
        Assert.That(snapAfterAck.ToolCalls.Single(t => t.InvocationId == "inv-patch").PatchFiles, Has.Count.EqualTo(2));
        Assert.That(snapAfterAck.ToolCalls.Single(t => t.InvocationId == "inv-mcp").BusinessSucceeded, Is.False);

        // 新增宿主 MCP 图片预读 Unknown 观察发生在旧确认之后 -> 重新阻断！
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-host-obs", rAck.CommitPosition, 1007,
                [
                    new RecordHostMcpImageObservationFact("r1", new SessionContentMcpImageObservationFact("host-obs-1", "hk1", "Unknown"), "e14")
                ]),
            CancellationToken.None);

        var snapReblocked = await ReopenStore(ws.RootPath).ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        Assert.That(snapReblocked.RequiresInspection, Is.True);
        Assert.That(snapReblocked.UnacknowledgedHostMcpObservations, Is.EqualTo(new[] { "host-obs-1" }));
    }

    [Test]
    public async Task ReplayConflict_ParentRace_AndT13TerminalConflict_AreRejected()
    {
        using var ws = new R2BTestWorkspace("r2b-conflicts");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var req1 = new SessionContentBatchRequest(
            SessionA, "c1", 0, 1001,
            [
                new StartTurnWithUserMessageFact("t1", 0, "hello", "m0", 0, "d-u0", "e0", "r1", 0)
            ]);
        var r1 = await store.CommitBatchAsync(req1, CancellationToken.None);

        // 完全等价重放返回原收据且 WasIdempotentReplay = true。
        var replay = await store.CommitBatchAsync(req1, CancellationToken.None);
        Assert.That(replay.WasIdempotentReplay, Is.True);
        Assert.That(replay.CommitPosition, Is.EqualTo(r1.CommitPosition));

        // 同 CommitId 修改任意字段（例如 UserText）必须拒绝。
        var reqMutated = new SessionContentBatchRequest(
            SessionA, "c1", 0, 1001,
            [
                new StartTurnWithUserMessageFact("t1", 0, "tampered", "m0", 0, "d-u0", "e0", "r1", 0)
            ]);
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(reqMutated, CancellationToken.None));

        // 过期 ExpectedParentPosition 必须拒绝（并发父位置竞争）。
        var reqStaleParent = new SessionContentBatchRequest(
            SessionA, "c2", ExpectedParentPosition : 0, 1002,
            [
                new DeclareToolCallFact("t1", "r1", "inv-1", "call-1", 0, 0, "read_file", "d-t1", null, "e1")
            ]);
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(reqStaleParent, CancellationToken.None));

        // T13：已结算工具禁止二次结算或降级。
        var r2 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c2-ok", r1.CommitPosition, 1003,
                [
                    new DeclareToolCallFact("t1", "r1", "inv-1", "call-1", 0, 0, "read_file", "d-t1", null, "e1"),
                    new PrepareToolCallFact("t1", "r1", "inv-1", "call-1", "read_file", "filesystem.read", "read", false, "e2"),
                    new SettleToolConfirmedResultFact("t1", "r1", "inv-1", true, "ok", "ok", null, null, 0, false, false, null, "e3")
                ]),
            CancellationToken.None);

        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c3-conflict", r2.CommitPosition, 1004,
                [
                    new SettleToolConfirmedResultFact("t1", "r1", "inv-1", false, "changed", "changed", null, null, 1, false, false, null, "e4")
                ]),
            CancellationToken.None));
    }

    [Test]
    public async Task T3_PreparationFailure_AndReopenMultiReplayIdempotency_EnforceInvariants()
    {
        using var ws = new R2BTestWorkspace("r2b-t3-replay");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "prep fail", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-fail", "call-fail", 0, 0, "write_file", "d-t1", null, "e1")
                ]),
            CancellationToken.None);

        var t3Req = new SessionContentBatchRequest(
            SessionA, "c-t3", r1.CommitPosition, 1002,
            [
                new FailToolPreparationFact("t1", "r1", "inv-fail", "Invalid target path.", "Path rejected.", "e2")
            ]);
        var r2 = await store.CommitBatchAsync(t3Req, CancellationToken.None);

        // 关闭重开后多次重放同一 CommitId 均返回等价原收据且无副作用。
        await using var reopened1 = ReopenStore(ws.RootPath);
        var replay1   = await reopened1.CommitBatchAsync(t3Req, CancellationToken.None);
        await using var reopened2 = ReopenStore(ws.RootPath);
        var replay2   = await reopened2.CommitBatchAsync(t3Req, CancellationToken.None);

        Assert.That(replay1.WasIdempotentReplay, Is.True);
        Assert.That(replay2.WasIdempotentReplay, Is.True);
        Assert.That(replay1.CommitPosition, Is.EqualTo(r2.CommitPosition));
        Assert.That(replay2.CommitPosition, Is.EqualTo(r2.CommitPosition));

        var snap = await reopened2.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-fail");
        Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.Settled));
        Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.KnownNotStarted));
        Assert.That(tc.PreparationError, Is.EqualTo("Invalid target path."));
        Assert.That(snap.RequiresInspection, Is.False);
    }
}
