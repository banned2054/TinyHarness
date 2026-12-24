using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2B;

/// <summary>
///     <para>R2-B 状态机护栏、反洗白、跨轮同 CallId、MCP 观察单向状态机与输入冻结回归测试（覆盖 B-1～B-6、S-1～S-2）。</para>
///     <para>Regression tests for R2-B dispatch gates, anti-whitewash checks, cross-round CallId disambiguation, MCP observation monotonicity, and snapshot freezing (B-1..B-6, S-1..S-2).</para>
/// </summary>
[TestFixture]
public sealed class R2BInvariantsAndGuardrailsTests
{
    private const string SessionA = "44444444444444444444444444444444";

    private static async Task<(SessionContentDatabase Db, SessionContentIncrementalStore Store)> CreateStoreAsync(string root)
    {
        var db = new SessionContentDatabase(root);
        await db.CreateNewAsync(CancellationToken.None);
        var store = new SessionContentIncrementalStore(db);
        await store.CreateSessionAsync(SessionA, @"C:\workspace\r2b-guard", "gpt-5", 1000, CancellationToken.None);
        return (db, store);
    }

    private static void ExecuteRawSql(string dbPath, string sql)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    ///     <para>B-1：未确认的工具 UnknownResult 与宿主预读 Unknown MCP 观察均在事务 A 内阻断后续副作用工具派发，确认后放行、新风险再阻断。</para>
    ///     <para>B-1: Unacknowledged tool UnknownResult and host MCP Unknown observation block TxA and external dispatch; ack unblocks covered risks while new risks re-block.</para>
    /// </summary>
    [Test]
    public async Task B1_UnacknowledgedUnknownToolAndHostMcp_BlockTxAAndDispatch_UntilAcked_AndReblockOnNewRisk()
    {
        using var ws = new R2BTestWorkspace("r2b-b1-gate");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "work", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-prev", "call-prev", 0, 0, "write_file", "d-t1", null, "e1"),
                    new PrepareToolCallFact("t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write", "w1", false, "e2"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-prev", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e3"),
                    new CommitExecutionIntentFact("t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write", 1, "unknown prev", "e4"),
                    new DeclareToolCallFact("t1", "r1", "inv-next", "call-next", 1, 0, "write_file", "d-t2", null, "e5"),
                    new PrepareToolCallFact("t1", "r1", "inv-next", "call-next", "write_file", "filesystem.write", "w2", false, "e6"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-next", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e7")
                ]),
            CancellationToken.None);

        // 1. 存在未确认 UnknownResult 工具时，inv-next 的 TxA 与外部派发必须被阻断，且 FinalOutcome 为 Pending（未落意图）。
        var externalCount = 0;
        var blocked1 = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, SessionA, "t1", "r1", "inv-next", "call-next", "write_file", "filesystem.write",
            1, "next write", "c-txa-blocked1", "e-b1", "c-txb-blocked1", "e-b2", 1002,
            _ => { externalCount++; return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok")); },
            CancellationToken.None);

        Assert.That(blocked1.Dispatched, Is.False);
        Assert.That(externalCount, Is.EqualTo(0));
        Assert.That(blocked1.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.Pending));
        Assert.That(blocked1.PersistenceError, Is.TypeOf<SessionContentStoreException>());

        // 2. 确认覆盖到 r1 后，再追加仅宿主预读 Unknown MCP 观察 -> 仍须阻断派发。
        var rAck = await store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-ack1", r1.CommitPosition, 1003,
                [new AcknowledgeInspectionFact("ack-1", r1.CommitPosition, 1003, "e8")]),
            CancellationToken.None);

        var rHost = await store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-host-obs", rAck.CommitPosition, 1004,
                [new RecordHostMcpImageObservationFact("r1", new SessionContentMcpImageObservationFact("h-obs-1", "hk1", "Unknown"), "e9")]),
            CancellationToken.None);

        var blocked2 = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, SessionA, "t1", "r1", "inv-next", "call-next", "write_file", "filesystem.write",
            1, "next write", "c-txa-blocked2", "e-b3", "c-txb-blocked2", "e-b4", 1005,
            _ => { externalCount++; return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok")); },
            CancellationToken.None);

        Assert.That(blocked2.Dispatched, Is.False);
        Assert.That(externalCount, Is.EqualTo(0));
        Assert.That(blocked2.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.Pending));

        // 3. 确认覆盖到 rHost 后，inv-next 方可成功提交 TxA 并派发执行。
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-ack2", rHost.CommitPosition, 1006,
                [new AcknowledgeInspectionFact("ack-2", rHost.CommitPosition, 1006, "e10")]),
            CancellationToken.None);

        var allowed = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, SessionA, "t1", "r1", "inv-next", "call-next", "write_file", "filesystem.write",
            1, "next write", "c-txa-ok", "e-ok1", "c-txb-ok", "e-ok2", 1007,
            _ => { externalCount++; return Task.FromResult(new SessionContentToolExecutionResult(false, true, "done", "done")); },
            CancellationToken.None);

        Assert.That(allowed.Dispatched, Is.True);
        Assert.That(externalCount, Is.EqualTo(1));
        Assert.That(allowed.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
    }

    /// <summary>
    ///     <para>B-2：恢复后历史批次幂等重放与槽位核验仍通过；跨 Run 未恢复启动、空 RunId、跳跃 RunOrder 与健康会话幽灵恢复均被拒绝。</para>
    ///     <para>B-2: Pre-recovery batch replay preserves 1:1 event slots after recovery; cross-run unrecovered starts, null RunId, non-contiguous RunOrder, and ghost recovery are rejected.</para>
    /// </summary>
    [Test]
    public async Task B2_RecoveryPreservesBatchSlots_AndRejectsCrossRunBypass_NullRunId_AndGhostRecovery()
    {
        using var ws = new R2BTestWorkspace("r2b-b2-recovery");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var c1Req = new SessionContentBatchRequest(
            SessionA, "c1-unpaired", 0, 1001,
            [
                new StartTurnWithUserMessageFact("t1", 0, "multi", "m0", 0, "d-u0", "e0", "r1", 0),
                new DeclareToolCallFact("t1", "r1", "inv-a", "cA", 0, 0, "read_file", "d-ta", null, "e1"),
                new DeclareToolCallFact("t1", "r1", "inv-b", "cB", 1, 0, "read_file", "d-tb", null, "e2"),
                new AppendProtocolMessageFact("r1", "m1", 1, "Assistant", "calling",
                                              AdvanceCompleteBoundary : false, EventId : "e3",
                                              DeclaredTools : [new("inv-a", "cA"), new("inv-b", "cB")]),
                new AppendProtocolMessageFact("r1", "m2", 2, "Tool", "okA", "cA", "read_file",
                                              AdvanceCompleteBoundary : false, EventId : "e4", ToolInvocationId : "inv-a"),
                new FinishRunFact("t1", "r1", "Cancelled", "user cancelled", null, 1, 1, "e5")
            ]);
        var r1 = await store.CommitBatchAsync(c1Req, CancellationToken.None);

        // 1. r1 留有未闭合 cB：未 RecoverSession 时禁止直接 StartRun(r2)。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-bad-r2", r1.CommitPosition, 1002,
                [new StartRunFact("t1", "r2", 1), new AppendProtocolMessageFact("r2", "m3", 3, "Tool", "okB", "cB", "read_file", EventId : "e-bad")]),
            CancellationToken.None));

        // 2. RunId = null 的 Assistant / Tool 必须被拒绝。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-null-rid", r1.CommitPosition, 1002,
                [new AppendProtocolMessageFact(null, "m-null", 3, "Assistant", "rogue", EventId : "e-null")]),
            CancellationToken.None));

        // 3. 合法 RecoverSession 逻辑回退未配对尾部；随后重放 c1Req 必须返回原收据且槽位 1:1 核验通过！
        var rRec = await store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-rec", r1.CommitPosition, 1003,
                [new RecoverSessionFact("r1", RewoundToProtocolBoundary : 1, "Rewind unpaired cB.", "e6")]),
            CancellationToken.None);

        var replayC1 = await store.CommitBatchAsync(c1Req, CancellationToken.None);
        Assert.That(replayC1.WasIdempotentReplay, Is.True);
        Assert.That(replayC1.CommitPosition, Is.EqualTo(r1.CommitPosition));

        // 4. 健康会话（无活动 Run 且无未配对尾部）传入幽灵 RunId 执行 RecoverSession 必须拒绝。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-ghost-rec", rRec.CommitPosition, 1004,
                [new RecoverSessionFact("NON-EXISTENT-GHOST-RUN", 1, "ghost", "e-ghost")]),
            CancellationToken.None));

        // 5. 跳跃 RunOrder = 99 必须拒绝；连续 RunOrder = 1 正常启动并续写新协议消息（protocol_index 单调递增 = 3）。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-bad-ord", rRec.CommitPosition, 1005,
                [
                    new StartRunFact("t1", "r2", 99),
                    new AppendProtocolMessageFact("r2", "m3", 3, "Assistant", "hi", AdvanceCompleteBoundary : true, EventId : "e-ord")
                ]),
            CancellationToken.None));

        await store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-r2-ok", rRec.CommitPosition, 1006,
                [
                    new StartRunFact("t1", "r2", 1),
                    new AppendProtocolMessageFact("r2", "m3", 3, "Assistant", "clean reply",
                                                  TurnIdForTimeline : "t1", DisplayEntryId : "d-fin", TimelineEntryKind : "final",
                                                  AdvanceCompleteBoundary : true, EventId : "e7"),
                    new FinishRunFact("t1", "r2", "Completed", null, "m3", 1, 0, "e8")
                ]),
            CancellationToken.None);

        var snap = await store.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        Assert.That(snap.ProtocolMessageCount, Is.EqualTo(2));
        Assert.That(snap.CompleteProtocolBoundary, Is.EqualTo(4));
    }

    /// <summary>
    ///     <para>B-3：同一 Run 跨轮次复用相同 CallId 时，通过显式 DeclaredTools 精确绑定各自 InvocationId 与 ToolName，歧义旧入口被拒绝。</para>
    ///     <para>B-3: Same-run cross-round CallId reuse binds exact InvocationId and ToolName via DeclaredTools and rejects ambiguous CallId-only lookup.</para>
    /// </summary>
    [Test]
    public async Task B3_CrossRoundSameCallId_BindsExactInvocationAndToolName()
    {
        using var ws = new R2BTestWorkspace("r2b-b3-samecall");
        var (db, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-round0", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "two rounds", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-r0", "same_call", 0, 0, "read_file", "d-t0", null, "e1"),
                    new PrepareToolCallFact("t1", "r1", "inv-r0", "same_call", "read_file", "filesystem.read", "r0", false, "e2"),
                    new AppendProtocolMessageFact("r1", "m1-r0", 1, "Assistant", null, AdvanceCompleteBoundary : false, EventId : "e3",
                                                  DeclaredTools : [new("inv-r0", "same_call")]),
                    new SettleToolConfirmedResultFact("t1", "r1", "inv-r0", true, "r0-ok", "r0-ok", null, null, 0, false, false, null, "e4"),
                    new AppendProtocolMessageFact("r1", "m2-r0", 2, "Tool", "r0-ok", "same_call", "read_file",
                                                  AdvanceCompleteBoundary : true, EventId : "e5", ToolInvocationId : "inv-r0")
                ]),
            CancellationToken.None);

        var r2 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c-round1-decl", r1.CommitPosition, 1002,
                [
                    new DeclareToolCallFact("t1", "r1", "inv-r1", "same_call", 1, 1, "write_file", "d-t1", null, "e6")
                ]),
            CancellationToken.None);

        // 仅传模糊的 DeclaredToolCallIds=["same_call"] 必须因同 Run 多行歧义被拒绝。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-ambig", r2.CommitPosition, 1003,
                [new AppendProtocolMessageFact("r1", "m3-ambig", 3, "Assistant", null, DeclaredToolCallIds : ["same_call"], EventId : "e-ambig")]),
            CancellationToken.None));

        // 显式 DeclaredTools 走 PK 点查，精确绑定 inv-r1 / write_file。
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-round1-asst", r2.CommitPosition, 1004,
                [new AppendProtocolMessageFact("r1", "m3-r1", 3, "Assistant", null, EventId : "e7",
                                               DeclaredTools : [new("inv-r1", "same_call")])]),
            CancellationToken.None);

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT invocation_id, tool_name FROM protocol_message_part
            WHERE session_id = $sid AND message_id = 'm3-r1' AND part_kind = 'tool_call_declaration';
            """;
        cmd.Parameters.AddWithValue("$sid", SessionA);
        using var reader = cmd.ExecuteReader();
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetString(0), Is.EqualTo("inv-r1"));
        Assert.That(reader.GetString(1), Is.EqualTo("write_file"));
    }

    /// <summary>
    ///     <para>B-4：存在未结算 tool_call 时拒绝提前推进协议边界；上一轮以 AdvanceCompleteBoundary=false 配齐后，下一轮 TxA 可合法推进至已验证切点。</para>
    ///     <para>B-4: Unsettled tool calls block boundary advancement; a fully paired prior round with AdvanceCompleteBoundary=false allows the next TxA to advance to the verified cutpoint.</para>
    /// </summary>
    [Test]
    public async Task B4_ProtocolBoundary_BlocksUnsettledTool_AndAllowsTxAAdvancingToVerifiedCutpoint()
    {
        using var ws = new R2BTestWorkspace("r2b-b4-boundary");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        // 1. 声明了未结算的 inv-open，此时即便配齐另一条工具也不允许 AdvanceCompleteBoundary=true。
        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "work", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-open", "c-open", 0, 0, "read_file", "d-to", null, "e1"),
                    new DeclareToolCallFact("t1", "r1", "inv-done", "c-done", 1, 0, "read_file", "d-td", null, "e2"),
                    new PrepareToolCallFact("t1", "r1", "inv-done", "c-done", "read_file", "filesystem.read", "ok", false, "e3"),
                    new SettleToolConfirmedResultFact("t1", "r1", "inv-done", true, "ok", "ok", null, null, 0, false, false, null, "e4"),
                    new AppendProtocolMessageFact("r1", "m1", 1, "Assistant", null, EventId : "e5", DeclaredTools : [new("inv-done", "c-done")])
                ]),
            CancellationToken.None);

        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-bad-adv", r1.CommitPosition, 1002,
                [new AppendProtocolMessageFact("r1", "m2", 2, "Tool", "ok", "c-done", "read_file", AdvanceCompleteBoundary : true, EventId : "e-bad", ToolInvocationId : "inv-done")]),
            CancellationToken.None));

        // 2. 先以 AdvanceCompleteBoundary=false 追加 Tool(c-done) 并结算 inv-open，此时协议流已到达合法切点 3；
        // 新副作用工具 inv-w 的 TxA 传入 CompleteProtocolBoundary=3 必须成功并将边界推进至 3！
        var r2 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c2-pair-no-adv", r1.CommitPosition, 1003,
                [
                    new AppendProtocolMessageFact("r1", "m2", 2, "Tool", "ok", "c-done", "read_file", AdvanceCompleteBoundary : false, EventId : "e6", ToolInvocationId : "inv-done"),
                    new FailToolPreparationFact("t1", "r1", "inv-open", "skipped", null, "e7"),
                    new DeclareToolCallFact("t1", "r1", "inv-w", "c-w", 2, 1, "write_file", "d-tw", null, "e8"),
                    new PrepareToolCallFact("t1", "r1", "inv-w", "c-w", "write_file", "filesystem.write", "w", false, "e9"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-w", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e10"),
                    new CommitExecutionIntentFact("t1", "r1", "inv-w", "c-w", "write_file", "filesystem.write", CompleteProtocolBoundary : 3, "write", "e11")
                ]),
            CancellationToken.None);

        var snap = await store.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        Assert.That(snap.CompleteProtocolBoundary, Is.EqualTo(3));
        Assert.That(r2.CommitPosition, Is.GreaterThan(r1.CommitPosition));
    }

    /// <summary>
    ///     <para>B-5：篡改可变投影 tool_call.outcome 或 session.acknowledged_through_commit_position 洗白风险时，重开快照升级为 Corrupted/DataCorruption。</para>
    ///     <para>B-5: Tampering mutable tool_call.outcome or session.acknowledged_through_commit_position is detected against authoritative events and blocks strict resume/dispatch.</para>
    /// </summary>
    [Test]
    public async Task B5_AntiWhitewash_TamperedToolOutcomeOrAckWatermark_IsDetectedAsCorrupted()
    {
        using var ws = new R2BTestWorkspace("r2b-b5-antiwhitewash");
        var (db, store) = await CreateStoreAsync(ws.RootPath);
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "work", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-1", "c1", 0, 0, "write_file", "d-t1", null, "e1"),
                    new PrepareToolCallFact("t1", "r1", "inv-1", "c1", "write_file", "filesystem.write", "w", false, "e2"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-1", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e3"),
                    new CommitExecutionIntentFact("t1", "r1", "inv-1", "c1", "write_file", "filesystem.write", 1, "write", "e4")
                ]),
            CancellationToken.None);
        await store.DisposeAsync();

        // 1. 篡改可变投影 tool_call 洗白为 ConfirmedResult -> 重开必须标记 Corrupted 且阻断恢复与派发。
        ExecuteRawSql(db.DatabasePath, "UPDATE tool_call SET lifecycle = 'Settled', outcome = 'ConfirmedResult' WHERE invocation_id = 'inv-1';");
        await using (var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath)))
        {
            var snap = await reopened.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
            Assert.That(snap.ToolCalls[0].Outcome, Is.EqualTo(SessionContentToolOutcome.Corrupted));
            Assert.That(snap.CanStrictResume, Is.False);
            Assert.That(snap.CanDispatchSideEffects, Is.False);
        }

        // 2. 篡改 session.acknowledged_through_commit_position 洗白确认位点 -> 重开必须抛 DataCorruption。
        ExecuteRawSql(db.DatabasePath, "UPDATE session SET acknowledged_through_commit_position = 1;");
        await using (var reopened2 = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath)))
        {
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => reopened2.ReadSessionSnapshotAsync(SessionA, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        }
    }

    /// <summary>
    ///     <para>B-6 与 S-1/S-2：MCP 观察能力限定/单向终态/4096 上限/TxB 闭环、补丁 DiffText 还原与空白参数拒绝。</para>
    ///     <para>B-6 and S-1/S-2: MCP observation capability, monotonic transitions, 4096 budget, TxB closure, patch DiffText round-trip, and whitespace validation.</para>
    /// </summary>
    [Test]
    public async Task B6_S1_S2_McpObservationGuards_PatchDiffRoundTrip_AndInputValidation()
    {
        using var ws = new R2BTestWorkspace("r2b-b6-s1-s2");
        var (_, store) = await CreateStoreAsync(ws.RootPath);
        await using var _ = store;

        var r1 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c1", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "work", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-ro", "c-ro", 0, 0, "read_file", "d-t0", null, "e1"),
                    new DeclareToolCallFact("t1", "r1", "inv-mcp", "c-mcp", 1, 0, "mcp_vision", "d-t1", null, "e2"),
                    new PrepareToolCallFact("t1", "r1", "inv-mcp", "c-mcp", "mcp_vision", "mcp.call", "mcp", RequiresMcpImageObservationIntent : true, "e3"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-mcp", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e4"),
                    new CommitExecutionIntentFact("t1", "r1", "inv-mcp", "c-mcp", "mcp_vision", "mcp.call", 1, "mcp", "e5",
                                                  new SessionContentMcpImageObservationFact("obs-1", "k1", "Unknown"), "e6")
                ]),
            CancellationToken.None);

        // 非 mcp.call 禁止设置 RequiresMcpImageObservationIntent=true。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-ro-mcp", r1.CommitPosition, 1002,
                [new PrepareToolCallFact("t1", "r1", "inv-ro", "c-ro", "read_file", "filesystem.read", "r", RequiresMcpImageObservationIntent : true, "e-bad1")]),
            CancellationToken.None));

        // OutputText > 4096 抛 BudgetExceeded。
        var exBudget = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-obs-big", r1.CommitPosition, 1002,
                [new RecordHostMcpImageObservationFact("r1", new SessionContentMcpImageObservationFact("obs-big", "kb", "Completed", new string('a', 4097)), "e-bad2")]),
            CancellationToken.None));
        Assert.That(exBudget!.Category, Is.EqualTo(SessionContentErrorCategory.BudgetExceeded));

        // TxB 漏传 MCP 终态或传错 ObservationId 均拒绝。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-txb-no-obs", r1.CommitPosition, 1002,
                [new SettleToolConfirmedResultFact("t1", "r1", "inv-mcp", true, "ok", "ok", null, null, 0, false, false, null, "e-bad3")]),
            CancellationToken.None));

        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-txb-wrong-id", r1.CommitPosition, 1002,
                [new SettleToolConfirmedResultFact("t1", "r1", "inv-mcp", true, "ok", "ok", null, null, 0, false, false, null, "e-bad4",
                                                   new SessionContentMcpImageObservationFact("obs-other", "k1", "Completed"), "e-bad5")]),
            CancellationToken.None));

        // 合法 TxB 携带 Completed 终态 + 含 DiffText 的补丁文件。
        const string expectedDiff = "@@ -1 +1 @@\n-old\n+new";
        var r2 = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                SessionA, "c2-settle", r1.CommitPosition, 1003,
                [
                    new SettleToolConfirmedResultFact(
                        "t1", "r1", "inv-mcp", true, "ok", "ok", null, null, 0, false, false,
                        [new SessionContentPatchFileInput("a.cs", SessionContentPatchOperation.Modify, SessionContentPatchFileState.Confirmed, expectedDiff)],
                        "e7", new SessionContentMcpImageObservationFact("obs-1", "k1", "Completed", "seen"), "e8")
                ]),
            CancellationToken.None);

        // 已终态 Completed 的 obs-1 禁止退回 Unknown 或修改 Key。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-obs-revert", r2.CommitPosition, 1004,
                [new RecordHostMcpImageObservationFact("r1", new SessionContentMcpImageObservationFact("obs-1", "k1", "Unknown"), "e-bad6")]),
            CancellationToken.None));

        // 空白 AcknowledgementId 必须拒绝（S-2）。
        await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-blank-ack", r2.CommitPosition, 1004,
                [new AcknowledgeInspectionFact("   ", r2.CommitPosition, 1004, "e-bad7")]),
            CancellationToken.None));

        // S-1：重开快照必须完整还原 DiffText！
        var snap = await store.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        var mcpCall = snap.ToolCalls.Single(t => t.InvocationId == "inv-mcp");
        Assert.That(mcpCall.PatchFiles, Has.Count.EqualTo(1));
        Assert.That(mcpCall.PatchFiles[0].DiffText, Is.EqualTo(expectedDiff));
    }
}
