using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2B;

/// <summary>
///     <para>
///         R2-B 复审回归测试：覆盖不读快照的直接派发门禁、已持有连接时的跨连接投影篡改检测、
///         TxA 重放按磁盘真实终态返回、多工具轮次重放不追加 skipped、取消派发前 TxB 失败及 Succeeded=null 不补造失败。
///     </para>
///     <para>
///         R2-B review regressions: direct dispatch gate without reading snapshots, cross-connection projection
///         tampering with an active connection, disk-backed outcome on TxA replay, no duplicate skipped settlements
///         on multi-tool replay, pre-dispatch cancel TxB failure handling, and Succeeded=null treated as UnknownResult.
///     </para>
/// </summary>
[TestFixture]
public sealed class R2BGateAndDriverRegressionTests
{
    private const string Sid = "44444444444444444444444444444444";

    [Test]
    public async Task DirectDispatchGate_WithoutReadingSnapshot_BlocksTamperedProjection()
    {
        using var ws = new R2BTestWorkspace("gate-direct");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);

        await SetupTwoAuthorizedSideEffectCallsAsync(db);

        // 在独立连接篡改 inv-prev 投影为 ConfirmedResult（伪造洗白）。
        await using (var tamperConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = tamperConn.CreateCommand();
            cmd.CommandText = "UPDATE tool_call SET lifecycle='Settled', outcome='ConfirmedResult' WHERE session_id=$sid AND invocation_id='inv-prev';";
            cmd.Parameters.AddWithValue("$sid", Sid);
            Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
        }

        // 不先调用 ReadSessionSnapshotAsync，直接对 inv-next 发起 TxA 派发。
        var dispatched = 0;
        await using var store = new SessionContentIncrementalStore(db);
        var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, Sid, "t1", "r1", "inv-next", "call-next", "write_file", "filesystem.write",
            completeProtocolBoundary : 1,
            pendingInspectionReason : "next write",
            txACommitId : "txa-next", txAEventId : "ev-txa-next",
            txBCommitId : "txb-next", txBEventId : "ev-txb-next",
            utcMs : 2000,
            executeToolOutOfTransaction : _ =>
            {
                dispatched++;
                return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
            },
            runCancellationToken : CancellationToken.None);

        Assert.That(dispatched, Is.EqualTo(0));
        Assert.That(outcome.Dispatched, Is.False);
        Assert.That(outcome.ShouldStopSubsequentCalls, Is.True);
        Assert.That(outcome.PersistenceError, Is.InstanceOf<SessionContentStoreException>());
        Assert.That(((SessionContentStoreException)outcome.PersistenceError!).Category,
                    Is.EqualTo(SessionContentErrorCategory.DataCorruption));
    }

    [Test]
    public async Task ActiveConnection_DetectsCrossConnectionTamperingViaDataVersion()
    {
        using var ws = new R2BTestWorkspace("gate-cross-conn");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);

        await using var store = new SessionContentIncrementalStore(db);
        await store.CreateSessionAsync(Sid, @"C:\workspace\cross", "model", 1000, CancellationToken.None);
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                Sid, "c-init", 0, 1001,
                [
                    new StartTurnWithUserMessageFact("t1", 0, "go", "m0", 0, "d-u0", "e0", "r1", 0),
                    new DeclareToolCallFact("t1", "r1", "inv-1", "call-1", 0, 0, "write_file", "d-1", null, "ed-1"),
                    new PrepareToolCallFact("t1", "r1", "inv-1", "call-1", "write_file", "filesystem.write", "w1", false, "ep-1"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-1", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-1"),
                    new DeclareToolCallFact("t1", "r1", "inv-2", "call-2", 1, 0, "write_file", "d-2", null, "ed-2"),
                    new PrepareToolCallFact("t1", "r1", "inv-2", "call-2", "write_file", "filesystem.write", "w2", false, "ep-2"),
                    new AuthorizeToolCallFact("t1", "r1", "inv-2", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-2")
                ]),
            CancellationToken.None);

        // 先通过同一个 store 实例完成 inv-1 的 TxA + 外部执行 + TxB，使活跃连接建立并缓存验证态。
        var first = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, Sid, "t1", "r1", "inv-1", "call-1", "write_file", "filesystem.write",
            1, "first", "txa-1", "ev-txa-1", "txb-1", "ev-txb-1", 1002,
            _ => Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok1", "ok1")),
            CancellationToken.None);
        Assert.That(first.Dispatched, Is.True);
        Assert.That(first.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));

        // 保持 store 连接打开，由另一连接直接篡改 tool_call.outcome。
        await using (var otherConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = otherConn.CreateCommand();
            cmd.CommandText = "UPDATE tool_call SET outcome='KnownNotStarted' WHERE session_id=$sid AND invocation_id='inv-1';";
            cmd.Parameters.AddWithValue("$sid", Sid);
            Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
        }

        // 同一活跃连接再次发起 inv-2 的 TxA 时，PRAGMA data_version 变化必须触发复核并阻断派发。
        var secondDispatched = 0;
        var second = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, Sid, "t1", "r1", "inv-2", "call-2", "write_file", "filesystem.write",
            1, "second", "txa-2", "ev-txa-2", "txb-2", "ev-txb-2", 1004,
            _ =>
            {
                secondDispatched++;
                return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok2", "ok2"));
            },
            CancellationToken.None);

        Assert.That(secondDispatched, Is.EqualTo(0));
        Assert.That(second.Dispatched, Is.False);
        Assert.That(second.PersistenceError, Is.InstanceOf<SessionContentStoreException>());
        Assert.That(((SessionContentStoreException)second.PersistenceError!).Category,
                    Is.EqualTo(SessionContentErrorCategory.DataCorruption));
    }

    [Test]
    public async Task ReplayedTxA_OnSettledCall_ReturnsActualDiskOutcome_AndMultiToolDoesNotSkip()
    {
        using var ws = new R2BTestWorkspace("driver-replay");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);

        await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

        await using var store = new SessionContentIncrementalStore(db);
        var execCount1 = 0;
        var execCount2 = 0;
        SessionContentRoundCallSpec[] round =
        [
            new("t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write", 1, "r1",
                "txa-prev", "ev-txa-prev", "txb-prev", "ev-txb-prev", 1010,
                _ =>
                {
                    execCount1++;
                    return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
                }),
            new("t1", "r1", "inv-next", "call-next", "write_file", "filesystem.write", 1, "r2",
                "txa-next", "ev-txa-next", "txb-next", "ev-txb-next", 1020,
                _ =>
                {
                    execCount2++;
                    return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
                })
        ];

        // 首轮仅执行第一项并成功结算。
        var first = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, Sid, "t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write",
            1, "r1", "txa-prev", "ev-txa-prev", "txb-prev", "ev-txb-prev", 1010,
            _ =>
            {
                execCount1++;
                return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
            },
            CancellationToken.None);
        Assert.That(first.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));

        // 重放整个多工具轮次：首项命中 TxA 幂等重放，应返回磁盘真实终态 ConfirmedResult，且不得执行或为第二项写入 skipped。
        var replay = await SessionContentToolExecutionDriver.ExecuteMultiToolRoundAsync(
            store, Sid, round, CancellationToken.None);
        Assert.That(execCount1, Is.EqualTo(1));
        Assert.That(execCount2, Is.EqualTo(0));
        Assert.That(replay[0].Dispatched, Is.False);
        Assert.That(replay[0].FinalOutcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
        Assert.That(replay[1].Dispatched, Is.False);
        Assert.That(replay[1].TxBReceipt, Is.Null);

        var nextOutcome = await store.ReadToolCallOutcomeAsync(Sid, "r1", "inv-next", CancellationToken.None);
        Assert.That(nextOutcome, Is.EqualTo(SessionContentToolOutcome.Pending));
    }

    [Test]
    public async Task SucceededNull_IsTreatedAsUnknownResult_NotCoercedToConfirmedFailure()
    {
        using var ws = new R2BTestWorkspace("driver-null-succeeded");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);

        await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

        await using var store = new SessionContentIncrementalStore(db);
        var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, Sid, "t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write",
            1, "null-succeeded", "txa-null", "ev-txa-null", "txb-null", "ev-txb-null", 1010,
            _ => Task.FromResult(new SessionContentToolExecutionResult(
                IsUnknownOutcome : false,
                Succeeded : null,
                ProtocolResultText : "ambiguous",
                UiResultText : "ambiguous")),
            CancellationToken.None);

        Assert.That(outcome.Dispatched, Is.True);
        Assert.That(outcome.ShouldStopSubsequentCalls, Is.True);
        Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));

        var snap = await store.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
        Assert.That(snap.RequiresInspection, Is.True);
        Assert.That(snap.CanDispatchSideEffects, Is.False);
    }

    [Test]
    public async Task DirectDispatchGate_BlocksTamperedSideEffectsZero()
    {
        using var ws = new R2BTestWorkspace("gate-tamper-se");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);
        await SetupTwoAuthorizedSideEffectCallsAsync(db);

        await using (var tamperConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = tamperConn.CreateCommand();
            cmd.CommandText = "UPDATE tool_call SET side_effects=0 WHERE session_id=$sid AND invocation_id='inv-prev';";
            cmd.Parameters.AddWithValue("$sid", Sid);
            Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
        }

        var dispatched = 0;
        await using var store = new SessionContentIncrementalStore(db);
        var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, Sid, "t1", "r1", "inv-next", "call-next", "write_file", "filesystem.write",
            1, "next", "txa-next", "ev-txa-next", "txb-next", "ev-txb-next", 2000,
            _ =>
            {
                dispatched++;
                return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
            },
            CancellationToken.None);

        Assert.That(dispatched, Is.EqualTo(0));
        Assert.That(outcome.Dispatched, Is.False);
        Assert.That(outcome.PersistenceError, Is.InstanceOf<SessionContentStoreException>());
        Assert.That(((SessionContentStoreException)outcome.PersistenceError!).Category,
                    Is.EqualTo(SessionContentErrorCategory.DataCorruption));
    }

    [Test]
    public async Task DirectDispatchGate_BlocksTamperedRiskPosition()
    {
        using var ws = new R2BTestWorkspace("gate-tamper-pos");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);
        await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

        await using (var store0 = new SessionContentIncrementalStore(db))
        {
            await store0.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c2-intent", 1, 1002,
                    [new CommitExecutionIntentFact("t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write", 1, "pending-prev", "ei-p")]),
                CancellationToken.None);
        }

        await using (var tamperConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = tamperConn.CreateCommand();
            cmd.CommandText = "UPDATE tool_call SET last_outcome_commit_position=1 WHERE session_id=$sid AND invocation_id='inv-prev';";
            cmd.Parameters.AddWithValue("$sid", Sid);
            Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
        }

        var dispatched = 0;
        await using var store = new SessionContentIncrementalStore(db);
        var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, Sid, "t1", "r1", "inv-next", "call-next", "write_file", "filesystem.write",
            1, "next", "txa-next", "ev-txa-next", "txb-next", "ev-txb-next", 2000,
            _ =>
            {
                dispatched++;
                return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
            },
            CancellationToken.None);

        Assert.That(dispatched, Is.EqualTo(0));
        Assert.That(outcome.Dispatched, Is.False);
        Assert.That(outcome.PersistenceError, Is.InstanceOf<SessionContentStoreException>());
        Assert.That(((SessionContentStoreException)outcome.PersistenceError!).Category,
                    Is.EqualTo(SessionContentErrorCategory.DataCorruption));
    }

    [Test]
    public async Task PreDispatchCancel_PropagatesTxBBeforeCommitFault_AndAfterCommitUncertain()
    {
        // Case 1: before-commit fault -> DB stays IntentCommitted/UnknownResult (blocked), dispatched == 0.
        using (var ws = new R2BTestWorkspace("cancel-txb-before"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

            var dispatched = 0;
            await using var store = new SessionContentIncrementalStore(db);
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, Sid, "t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write",
                1, "cancel-before", "txa-c1", "ev-txa-c1", "txb-c1", "ev-txb-c1", 1010,
                _ =>
                {
                    dispatched++;
                    return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
                },
                CancellationToken.None,
                txBBeforeCommitFault : (_, _) => throw new IOException("simulated disk error before cancel TxB commit"),
                cancelAfterTxABeforeDispatch : () => true);

            Assert.That(dispatched, Is.EqualTo(0));
            Assert.That(outcome.Dispatched, Is.False);
            Assert.That(outcome.ShouldStopSubsequentCalls, Is.True);
            Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(outcome.PersistenceError, Is.Not.Null);

            var snap = await store.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
            Assert.That(snap.RequiresInspection, Is.True);
        }

        // Case 2: after-commit uncertain hook -> writer poisoned, DB actually settled as KnownNotStarted, dispatched == 0.
        using (var ws = new R2BTestWorkspace("cancel-txb-after"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

            var dispatched = 0;
            await using var store = new SessionContentIncrementalStore(db);
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, Sid, "t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write",
                1, "cancel-after", "txa-c2", "ev-txa-c2", "txb-c2", "ev-txb-c2", 1010,
                _ =>
                {
                    dispatched++;
                    return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
                },
                CancellationToken.None,
                txBAfterCommitUncertain : () => throw new IOException("simulated lost response after cancel TxB commit"),
                cancelAfterTxABeforeDispatch : () => true);

            Assert.That(dispatched, Is.EqualTo(0));
            Assert.That(outcome.Dispatched, Is.False);
            Assert.That(outcome.ShouldStopSubsequentCalls, Is.True);
            Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(store.IsWritePoisoned, Is.True);

            var reopenedOutcome = await store.ReadToolCallOutcomeAsync(Sid, "r1", "inv-prev", CancellationToken.None);
            Assert.That(reopenedOutcome, Is.EqualTo(SessionContentToolOutcome.KnownNotStarted));
        }
    }

    [Test]
    public async Task TxA_CancelledAfterCommit_SettlesKnownNotStarted_PreservesMcpFailureAndUncertainSemantics()
    {
        // Case 1: txAAfterCommitUncertain 取消 runCancellationToken（触发 CancelledAfterCommit）-> 零派发、按 F6 独立 TxB 结为 KnownNotStarted，保留 MCP NotDispatched。
        using (var ws = new R2BTestWorkspace("txa-cancel-after-f6-mcp"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await using (var initStore = new SessionContentIncrementalStore(db))
            {
                await initStore.CreateSessionAsync(Sid, @"C:\workspace\f6", "model", 1000, CancellationToken.None);
                await initStore.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        Sid, "c-init", 0, 1001,
                        [
                            new StartTurnWithUserMessageFact("t1", 0, "go", "m0", 0, "d-u0", "e0", "r1", 0),
                            new DeclareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", 0, 0, "mcp_vision", "d-m", null, "ed-m"),
                            new PrepareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call", "mcp", true, "ep-m"),
                            new AuthorizeToolCallFact("t1", "r1", "inv-mcp", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-m")
                        ]),
                    CancellationToken.None);
            }

            var dispatched = 0;
            using var runCts = new CancellationTokenSource();
            await using var store = new SessionContentIncrementalStore(db);
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, Sid, "t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call",
                1, "mcp-intent", "txa-mcp-c1", "ev-txa-m1", "txb-mcp-c1", "ev-txb-m1", 1010,
                _ =>
                {
                    dispatched++;
                    return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
                },
                runCts.Token,
                mcpIntent : new SessionContentMcpImageObservationFact("obs-f6", "k-f6", "Unknown"),
                mcpIntentEventId : "ev-mcp-int-1",
                mcpTerminalEventId : "ev-mcp-term-1",
                txAAfterCommitUncertain : () => runCts.Cancel());

            Assert.That(dispatched, Is.EqualTo(0));
            Assert.That(outcome.Dispatched, Is.False);
            Assert.That(outcome.ShouldStopSubsequentCalls, Is.True);
            Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.KnownNotStarted));
            Assert.That(outcome.PersistenceError, Is.Null);
            Assert.That(outcome.TxAReceipt, Is.Not.Null);
            Assert.That(outcome.TxAReceipt!.WasIdempotentReplay, Is.False);
            Assert.That(outcome.TxBReceipt, Is.Not.Null);
            Assert.That(outcome.TxBReceipt!.CommitPosition, Is.EqualTo(outcome.TxAReceipt.CommitPosition + 1));
            Assert.That(store.IsWritePoisoned, Is.False);

            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var snap = await reopened.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
            var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-mcp");
            Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.Settled));
            Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.KnownNotStarted));
            Assert.That(tc.BusinessSucceeded, Is.Null);
            Assert.That(snap.RequiresInspection, Is.False);
            Assert.That(snap.CanDispatchSideEffects, Is.True);
        }

        // Case 2: TxA CancelledAfterCommit 后进入 F6，但独立 TxB 提交前失败 -> 保留失败语义与 UnknownResult 阻断，零派发。
        using (var ws = new R2BTestWorkspace("txa-cancel-after-txb-fail"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

            var dispatched = 0;
            using var runCts = new CancellationTokenSource();
            await using var store = new SessionContentIncrementalStore(db);
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, Sid, "t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write",
                1, "cancel-txb-fail", "txa-cf2", "ev-txa-cf2", "txb-cf2", "ev-txb-cf2", 1010,
                _ =>
                {
                    dispatched++;
                    return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
                },
                runCts.Token,
                txAAfterCommitUncertain : () => runCts.Cancel(),
                txBBeforeCommitFault : (_, _) => throw new IOException("simulated disk fault before F6 TxB commit"));

            Assert.That(dispatched, Is.EqualTo(0));
            Assert.That(outcome.Dispatched, Is.False);
            Assert.That(outcome.ShouldStopSubsequentCalls, Is.True);
            Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(outcome.TxAReceipt, Is.Not.Null);
            Assert.That(outcome.TxBReceipt, Is.Null);
            Assert.That(outcome.PersistenceError, Is.Not.Null);

            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var snap = await reopened.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
            var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-prev");
            Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.IntentCommitted));
            Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(snap.RequiresInspection, Is.True);
        }

        // Case 3: TxA 不确定提交（非取消异常导致毒化）绝不误走 F6 结为 KnownNotStarted。
        using (var ws = new R2BTestWorkspace("txa-uncertain-not-f6"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

            var dispatched = 0;
            await using var store = new SessionContentIncrementalStore(db);
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, Sid, "t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write",
                1, "txa-uncertain", "txa-u3", "ev-txa-u3", "txb-u3", "ev-txb-u3", 1010,
                _ =>
                {
                    dispatched++;
                    return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok"));
                },
                CancellationToken.None,
                txAAfterCommitUncertain : () => throw new IOException("simulated response lost after TxA"));

            Assert.That(dispatched, Is.EqualTo(0));
            Assert.That(store.IsWritePoisoned, Is.True);
            Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(outcome.TxAReceipt, Is.Null);
            Assert.That(outcome.TxBReceipt, Is.Null);

            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var snap = await reopened.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
            var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-prev");
            Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.IntentCommitted));
            Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(snap.RequiresInspection, Is.True);
        }
    }

    [Test]
    public async Task UnknownResult_NormalizesTrueToNull_PreservesFalse_AndRejectsDirectT11True()
    {
        // Case 1: 驱动收到 OutputIncomplete=true 且 Succeeded=true -> 规范为 business_succeeded=null 并落盘 UnknownResult。
        using (var ws = new R2BTestWorkspace("unknown-output-incomplete-true"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

            await using var store = new SessionContentIncrementalStore(db);
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, Sid, "t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write",
                1, "output-incomplete", "txa-oi1", "ev-txa-oi1", "txb-oi1", "ev-txb-oi1", 1010,
                _ => Task.FromResult(new SessionContentToolExecutionResult(
                    IsUnknownOutcome : false,
                    Succeeded : true,
                    ProtocolResultText : "partial-out",
                    UiResultText : "partial-out",
                    OutputIncomplete : true,
                    OutputWarning : "stdout truncated")),
                CancellationToken.None);

            Assert.That(outcome.Dispatched, Is.True);
            Assert.That(outcome.ShouldStopSubsequentCalls, Is.True);
            Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(outcome.PersistenceError, Is.Null);
            Assert.That(outcome.TxBReceipt, Is.Not.Null);

            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var snap = await reopened.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
            var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-prev");
            Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.Settled));
            Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(tc.BusinessSucceeded, Is.Null);
            Assert.That(snap.RequiresInspection, Is.True);
            Assert.That(snap.CanDispatchSideEffects, Is.False);
        }

        // Case 2: 驱动收到 OutputIncomplete=true 且 Succeeded=false -> 保留 business_succeeded=false。
        using (var ws = new R2BTestWorkspace("unknown-output-incomplete-false"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

            await using var store = new SessionContentIncrementalStore(db);
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, Sid, "t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write",
                1, "output-incomplete-false", "txa-oi2", "ev-txa-oi2", "txb-oi2", "ev-txb-oi2", 1010,
                _ => Task.FromResult(new SessionContentToolExecutionResult(
                    IsUnknownOutcome : false,
                    Succeeded : false,
                    ProtocolResultText : "partial-err",
                    UiResultText : "partial-err",
                    OutputIncomplete : true,
                    OutputWarning : "stderr truncated")),
                CancellationToken.None);

            Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(outcome.PersistenceError, Is.Null);

            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var snap = await reopened.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
            var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-prev");
            Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.Settled));
            Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(tc.BusinessSucceeded, Is.False);
        }

        // Case 3: 存储层直接提交 T11 SettleToolUnknownResultFact(Succeeded=true) 必须拒绝，状态保持 IntentCommitted/UnknownResult。
        using (var ws = new R2BTestWorkspace("unknown-direct-t11-true-reject"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : true);

            await using var store = new SessionContentIncrementalStore(db);
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-t11-true", ExpectedParentPosition : 1, 1020,
                    [
                        new SettleToolUnknownResultFact(
                            "t1", "r1", "inv-prev",
                            Succeeded : true,
                            ExecutionIncomplete : false,
                            OutputIncomplete : true,
                            OutputWarning : "incomplete",
                            Reason : "Output incomplete.",
                            ProtocolResultText : "partial",
                            UiResultText : "partial",
                            StdoutText : null,
                            StderrText : null,
                            PatchFiles : null,
                            EventId : "ev-t11-true")
                    ]),
                CancellationToken.None));

            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var snap = await reopened.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
            var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-prev");
            Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.IntentCommitted));
            Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(tc.BusinessSucceeded, Is.Null);
            Assert.That(snap.RequiresInspection, Is.True);
        }
    }

    [Test]
    public async Task McpToolException_SettlesT11_WithoutDuplicateUnknownObservation_AndPreservesBlock()
    {
        using var ws = new R2BTestWorkspace("mcp-tool-exception-t11");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);

        await using (var initStore = new SessionContentIncrementalStore(db))
        {
            await initStore.CreateSessionAsync(Sid, @"C:\workspace\mcp-t11", "model", 1000, CancellationToken.None);
            await initStore.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-init", 0, 1001,
                    [
                        new StartTurnWithUserMessageFact("t1", 0, "go", "m0", 0, "d-u0", "e0", "r1", 0),
                        new DeclareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", 0, 0, "mcp_vision", "d-m", null, "ed-m"),
                        new PrepareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call", "mcp", true, "ep-m"),
                        new AuthorizeToolCallFact("t1", "r1", "inv-mcp", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-m")
                    ]),
                CancellationToken.None);
        }

        await using var store = new SessionContentIncrementalStore(db);
        var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store, Sid, "t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call",
            1, "mcp-intent", "txa-mcp-ex", "ev-txa-mcp-ex", "txb-mcp-ex", "ev-txb-mcp-ex", 1010,
            _ => throw new InvalidOperationException("simulated MCP transport failure"),
            CancellationToken.None,
            mcpIntent : new SessionContentMcpImageObservationFact("obs-ex", "k-ex", "Unknown"),
            mcpIntentEventId : "ev-mcp-int-ex",
            mcpTerminalEventId : "ev-mcp-term-ex");

        Assert.That(outcome.Dispatched, Is.True);
        Assert.That(outcome.ShouldStopSubsequentCalls, Is.True);
        Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        Assert.That(outcome.PersistenceError, Is.Null);
        Assert.That(outcome.TxBReceipt, Is.Not.Null);
        Assert.That(outcome.TxBReceipt!.CommitPosition, Is.EqualTo(outcome.TxAReceipt!.CommitPosition + 1));

        await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
        var snap = await reopened.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
        var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-mcp");
        Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.Settled));
        Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        Assert.That(tc.BusinessSucceeded, Is.Null);
        Assert.That(snap.RequiresInspection, Is.True);
        Assert.That(snap.CanDispatchSideEffects, Is.False);
    }

    [Test]
    public async Task McpToolDirectReturnSameUnknown_SettlesT11_WhileSwappedObservationIdIsRejected()
    {
        // Case 1: 工具直接返回与 TxA 同身份的 Unknown 观察 -> 保留原 Unknown 阻断并可靠结算 T11。
        using (var ws = new R2BTestWorkspace("mcp-direct-same-unknown"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await using (var initStore = new SessionContentIncrementalStore(db))
            {
                await initStore.CreateSessionAsync(Sid, @"C:\workspace\mcp-direct", "model", 1000, CancellationToken.None);
                await initStore.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        Sid, "c-init", 0, 1001,
                        [
                            new StartTurnWithUserMessageFact("t1", 0, "go", "m0", 0, "d-u0", "e0", "r1", 0),
                            new DeclareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", 0, 0, "mcp_vision", "d-m", null, "ed-m"),
                            new PrepareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call", "mcp", true, "ep-m"),
                            new AuthorizeToolCallFact("t1", "r1", "inv-mcp", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-m")
                        ]),
                    CancellationToken.None);
            }

            await using var store = new SessionContentIncrementalStore(db);
            var intent = new SessionContentMcpImageObservationFact("obs-dir", "k-dir", "Unknown");
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, Sid, "t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call",
                1, "mcp-intent", "txa-dir", "ev-txa-dir", "txb-dir", "ev-txb-dir", 1010,
                _ => Task.FromResult(new SessionContentToolExecutionResult(
                    IsUnknownOutcome : true,
                    Succeeded : null,
                    ProtocolResultText : null,
                    UiResultText : null,
                    ExecutionIncomplete : true,
                    UnknownReason : "partial MCP result",
                    McpObservation : intent)),
                CancellationToken.None,
                mcpIntent : intent,
                mcpIntentEventId : "ev-mcp-int-dir",
                mcpTerminalEventId : "ev-mcp-term-dir");

            Assert.That(outcome.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(outcome.PersistenceError, Is.Null);
            Assert.That(outcome.TxBReceipt, Is.Not.Null);

            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var snap = await reopened.ReadSessionSnapshotAsync(Sid, CancellationToken.None);
            var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-mcp");
            Assert.That(tc.Lifecycle, Is.EqualTo(SessionContentToolLifecycle.Settled));
            Assert.That(tc.Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(snap.RequiresInspection, Is.True);
        }

        // Case 2: 工具直接返回串号 ObservationId 的 Unknown 观察 -> 不得吞掉，必须被拒绝。
        using (var ws = new R2BTestWorkspace("mcp-direct-swapped-unknown"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await using (var initStore = new SessionContentIncrementalStore(db))
            {
                await initStore.CreateSessionAsync(Sid, @"C:\workspace\mcp-swap", "model", 1000, CancellationToken.None);
                await initStore.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        Sid, "c-init", 0, 1001,
                        [
                            new StartTurnWithUserMessageFact("t1", 0, "go", "m0", 0, "d-u0", "e0", "r1", 0),
                            new DeclareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", 0, 0, "mcp_vision", "d-m", null, "ed-m"),
                            new PrepareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call", "mcp", true, "ep-m"),
                            new AuthorizeToolCallFact("t1", "r1", "inv-mcp", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-m")
                        ]),
                    CancellationToken.None);
            }

            await using var store = new SessionContentIncrementalStore(db);
            var intent = new SessionContentMcpImageObservationFact("obs-dir", "k-dir", "Unknown");
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, Sid, "t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call",
                1, "mcp-intent", "txa-swap", "ev-txa-swap", "txb-swap", "ev-txb-swap", 1010,
                _ => Task.FromResult(new SessionContentToolExecutionResult(
                    IsUnknownOutcome : true,
                    Succeeded : null,
                    ProtocolResultText : null,
                    UiResultText : null,
                    ExecutionIncomplete : true,
                    UnknownReason : "swapped obs",
                    McpObservation : new SessionContentMcpImageObservationFact("obs-wrong", "k-dir", "Unknown"))),
                CancellationToken.None,
                mcpIntent : intent,
                mcpIntentEventId : "ev-mcp-int-swap",
                mcpTerminalEventId : "ev-mcp-term-swap");

            Assert.That(outcome.PersistenceError, Is.InstanceOf<SessionContentStoreException>());
            Assert.That(((SessionContentStoreException)outcome.PersistenceError!).Category,
                        Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        }
    }

    [Test]
    public async Task McpTerminalGuards_RejectSwappedObservationId_AndIllegalStatesWithoutIntent()
    {
        // Case 1: T11 偷换 observationId 必须被拒绝。
        using (var ws = new R2BTestWorkspace("mcp-terminal-swap"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);
            await store.CreateSessionAsync(Sid, @"C:\workspace\mcp-guards", "model", 1000, CancellationToken.None);
            await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-init", 0, 1001,
                    [
                        new StartTurnWithUserMessageFact("t1", 0, "go", "m0", 0, "d-u0", "e0", "r1", 0),
                        new DeclareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", 0, 0, "mcp_vision", "d-m", null, "ed-m"),
                        new PrepareToolCallFact("t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call", "mcp", true, "ep-m"),
                        new AuthorizeToolCallFact("t1", "r1", "inv-mcp", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-m"),
                        new CommitExecutionIntentFact(
                            "t1", "r1", "inv-mcp", "call-mcp", "mcp_vision", "mcp.call", 1, "mcp-intent", "ei-m",
                            new SessionContentMcpImageObservationFact("obs-real", "k-real", "Unknown"), "ev-obs-real")
                    ]),
                CancellationToken.None);

            var swapEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-t11-swap", 1, 1002,
                    [
                        new SettleToolUnknownResultFact(
                            "t1", "r1", "inv-mcp", null, true, false, null, "interrupted",
                            null, null, null, null, null, "ev-t11-swap",
                            new SessionContentMcpImageObservationFact("obs-other", "k-real", "Completed"),
                            "ev-obs-swap")
                    ]),
                CancellationToken.None));
            Assert.That(swapEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        }

        // Case 2-4: 无意图时 T11 随附观察、ConfirmedResult 随附非 Completed、KnownNotStarted 随附非 NotDispatched 均须拒绝。
        using (var ws = new R2BTestWorkspace("mcp-terminal-nointent"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);
            await store.CreateSessionAsync(Sid, @"C:\workspace\mcp-nointent", "model", 1000, CancellationToken.None);
            await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-init", 0, 1001,
                    [
                        new StartTurnWithUserMessageFact("t1", 0, "go", "m0", 0, "d-u0", "e0", "r1", 0),
                        new DeclareToolCallFact("t1", "r1", "inv-nointent", "call-nointent", 0, 0, "write_file", "d-n", null, "ed-n"),
                        new PrepareToolCallFact("t1", "r1", "inv-nointent", "call-nointent", "write_file", "filesystem.write", "w", false, "ep-n"),
                        new AuthorizeToolCallFact("t1", "r1", "inv-nointent", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-n"),
                        new CommitExecutionIntentFact(
                            "t1", "r1", "inv-nointent", "call-nointent", "write_file", "filesystem.write", 1, "w-intent", "ei-n")
                    ]),
                CancellationToken.None);

            var noIntentUnknownEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-t11-nointent-obs", 1, 1003,
                    [
                        new SettleToolUnknownResultFact(
                            "t1", "r1", "inv-nointent", null, true, false, null, "interrupted",
                            null, null, null, null, null, "ev-t11-ni",
                            new SessionContentMcpImageObservationFact("obs-ni", "k-ni", "Unknown"),
                            "ev-obs-ni")
                    ]),
                CancellationToken.None));
            Assert.That(noIntentUnknownEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

            var badConfirmedEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-conf-bad-obs", 1, 1004,
                    [
                        new SettleToolConfirmedResultFact(
                            "t1", "r1", "inv-nointent", true, "ok", "ok", null, null, 0, false, false, null,
                            "ev-conf-bad",
                            new SessionContentMcpImageObservationFact("obs-conf-bad", "k-cb", "Unknown"),
                            "ev-obs-cb")
                    ]),
                CancellationToken.None));
            Assert.That(badConfirmedEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

            var badNotStartedEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-ns-bad-obs", 1, 1005,
                    [
                        new SettleToolKnownNotStartedFact(
                            "t1", "r1", "inv-nointent", "cancelled", "cancelled",
                            "ev-ns-bad",
                            new SessionContentMcpImageObservationFact("obs-ns-bad", "k-nb", "Completed"),
                            "ev-obs-nb")
                    ]),
                CancellationToken.None));
            Assert.That(badNotStartedEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        }
    }

    [Test]
    public async Task Round2_RejectsCapabilitySwap_InvalidPatchStateEnum_AndSameBatchTailBeforeRecover()
    {
        // ① TxA 显式将已授权 filesystem.write 替换为 mcp.call 必须被拒绝。
        using (var ws = new R2BTestWorkspace("r2-cap-swap"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

            await using var store = new SessionContentIncrementalStore(db);
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-cap-swap", 1, 1002,
                    [
                        new CommitExecutionIntentFact(
                            "t1", "r1", "inv-prev", "call-prev", "write_file", "mcp.call", 1, "swap", "ei-swap")
                    ]),
                CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        }

        // ② ConfirmedResult 携带未定义 SessionContentPatchFileState 枚举必须被拒绝。
        using (var ws = new R2BTestWorkspace("r2-patch-enum"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : true);

            await using var store = new SessionContentIncrementalStore(db);
            var invalidState = (SessionContentPatchFileState)99;
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-bad-patch-state", 1, 1002,
                    [
                        new SettleToolConfirmedResultFact(
                            "t1", "r1", "inv-prev", true, "ok", "ok", null, null, 0, false, false,
                            [new SessionContentPatchFileInput("a.cs", SessionContentPatchOperation.Modify, invalidState, "diff")],
                            "ev-bad-patch")
                    ]),
                CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        }

        // ③ RecoverSessionFact 与本批同位置新写协议尾同批时必须被拒绝。
        using (var ws = new R2BTestWorkspace("r2-recover-same-batch-tail"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await SetupTwoAuthorizedSideEffectCallsAsync(db, commitPrevIntent : false);

            await using var store = new SessionContentIncrementalStore(db);
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    Sid, "c-rec-same-batch", 1, 1002,
                    [
                        new AppendProtocolMessageFact(
                            "r1", "m-tail", 1, "Assistant", null,
                            DeclaredTools : [new SessionContentDeclaredToolPart("inv-prev", "call-prev")],
                            EventId : "ev-tail"),
                        new RecoverSessionFact("r1", RewoundToProtocolBoundary : 1, "crash", "ev-rec")
                    ]),
                CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        }
    }

    private static async Task SetupTwoAuthorizedSideEffectCallsAsync(
        SessionContentDatabase db, bool commitPrevIntent = true)
    {
        await using var store = new SessionContentIncrementalStore(db);
        await store.CreateSessionAsync(Sid, @"C:\workspace\gate", "model", 1000, CancellationToken.None);
        var facts = new List<SessionContentFact>
        {
            new StartTurnWithUserMessageFact("t1", 0, "go", "m0", 0, "d-u0", "e0", "r1", 0),
            new DeclareToolCallFact("t1", "r1", "inv-prev", "call-prev", 0, 0, "write_file", "d-p", null, "ed-p"),
            new PrepareToolCallFact("t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write", "prev", false, "ep-p"),
            new AuthorizeToolCallFact("t1", "r1", "inv-prev", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-p"),
            new DeclareToolCallFact("t1", "r1", "inv-next", "call-next", 1, 0, "write_file", "d-n", null, "ed-n"),
            new PrepareToolCallFact("t1", "r1", "inv-next", "call-next", "write_file", "filesystem.write", "next", false, "ep-n"),
            new AuthorizeToolCallFact("t1", "r1", "inv-next", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-n")
        };
        if (commitPrevIntent)
        {
            facts.Add(new CommitExecutionIntentFact(
                "t1", "r1", "inv-prev", "call-prev", "write_file", "filesystem.write", 1, "pending-prev", "ei-p"));
        }

        await store.CommitBatchAsync(
            new SessionContentBatchRequest(Sid, "c1", 0, 1001, facts),
            CancellationToken.None);
    }
}
