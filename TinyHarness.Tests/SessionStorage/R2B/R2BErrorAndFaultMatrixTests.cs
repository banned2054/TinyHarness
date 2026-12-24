using System.Diagnostics;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2B;

/// <summary>
///     <para>R2-B 17 类错误精确分类、多工具轮次停机、F1～F13 故障矩阵与真实子进程异常退出测试。</para>
///     <para>R2-B 17-category error classification, multi-tool round halt, F1–F13 fault matrix, and real child-process abnormal exit tests.</para>
/// </summary>
[TestFixture]
public sealed class R2BErrorAndFaultMatrixTests
{
    private const string SessionA = "22222222222222222222222222222222";

    private static async Task<(SessionContentDatabase Db, SessionContentIncrementalStore Store, long ParentPos)>
        PrepareAuthorizedSideEffectToolAsync(string root, string invocationId = "inv-1", string callId = "call-1",
                                             bool requiresMcp = false, bool withAssistantMessage = false)
    {
        var db = new SessionContentDatabase(root);
        await db.CreateNewAsync(CancellationToken.None);
        var store = new SessionContentIncrementalStore(db);
        await store.CreateSessionAsync(SessionA, @"C:\workspace\fault", "gpt-5", 1000, CancellationToken.None);

        var facts = new List<SessionContentFact>
        {
            new StartTurnWithUserMessageFact("t1", 0, "do work", "m0", 0, "d-u0", "e0", "r1", 0),
            new DeclareToolCallFact("t1", "r1", invocationId, callId, 0, 0, "write_file", "d-t1", null, "e1"),
            new PrepareToolCallFact("t1", "r1", invocationId, callId, "write_file",
                                    requiresMcp ? "mcp.call" : "filesystem.write", "write", requiresMcp, "e2"),
            new AuthorizeToolCallFact("t1", "r1", invocationId, SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e3")
        };

        if (withAssistantMessage)
            facts.Add(new AppendProtocolMessageFact("r1", "m1", 1, "Assistant", "calling tool",
                                                    AdvanceCompleteBoundary : false, EventId : "e4",
                                                    DeclaredTools : [new(invocationId, callId)]));

        var receipt = await store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-prep", 0, 1001, facts), CancellationToken.None);
        return (db, store, receipt.CommitPosition);
    }

    /// <summary>
    ///     <para>核验全部 17 类错误策略均保留原错且禁止静默回退，以及 B-7 R2-A 真实文案与 CancelledAfterCommit 不毒化语义。</para>
    ///     <para>Verifies all 17 error policies, exact R2-A message classification, and non-poisoning CancelledAfterCommit semantics.</para>
    /// </summary>
    [Test]
    public async Task All17ErrorCategories_RealMessageMapping_AndCancelledAfterCommit_WithoutPoisoning()
    {
        var categories = Enum.GetValues<SessionContentErrorCategory>();
        Assert.That(categories, Has.Length.EqualTo(17));

        foreach (var cat in categories)
        {
            var policy = SessionContentErrorClassifier.GetPolicy(cat);
            Assert.That(policy.Category, Is.EqualTo(cat));
            Assert.That(policy.MustPreserveOriginalError, Is.True);
            Assert.That(policy.AllowsSilentFallbackToLegacy, Is.False);
        }

        // B-7：验证 R2-A 真实异常文案精确映射，不落入 IdentityOrOwnershipConflict 兜底。
        Assert.That(SessionContentErrorClassifier.ClassifyException(
                        new SessionStoreDatabaseException("Isolated business database schema version 99 is newer than supported version 3.")),
                    Is.EqualTo(SessionContentErrorCategory.UnsupportedVersion));
        Assert.That(SessionContentErrorClassifier.ClassifyException(
                        new SessionStoreDatabaseException("Content blob 'abc' failed body integrity verification.")),
                    Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        Assert.That(SessionContentErrorClassifier.ClassifyException(
                        new SessionStoreDatabaseException("Session commit head drift detected.")),
                    Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        Assert.That(SessionContentErrorClassifier.ClassifyException(
                        new SessionStoreDatabaseException("Event slot matched 0 authoritative fact row(s); expected exactly 1.")),
                    Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        Assert.That(SessionContentErrorClassifier.ClassifyException(
                        new SessionStoreDatabaseException("Expected SQLite integer storage class for event_count.")),
                    Is.EqualTo(SessionContentErrorCategory.DataCorruption));

        // B-7：tx.Commit() 成功返回后的取消必须返回 CancelledAfterCommit 且绝不毒化写入器！
        using var ws = new R2BTestWorkspace("r2b-b7-cancel-after");
        var (_, store, parentPos) = await PrepareAuthorizedSideEffectToolAsync(ws.RootPath);
        await using var _ = store;

        using var cts = new CancellationTokenSource();
        var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-after-cancel", parentPos, 1002,
                [new AcknowledgeInspectionFact("ack-post", parentPos, 1002, "e-post")]),
            cts.Token,
            afterCommitUncertainHook : () =>
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }));

        Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.CancelledAfterCommit));
        Assert.That(store.IsWritePoisoned, Is.False);

        // 未毒化：后续新提交正常成功。
        var nextReceipt = await store.CommitBatchAsync(
            new SessionContentBatchRequest(SessionA, "c-after-ok", parentPos + 1, 1003,
                [new RecordHostMcpImageObservationFact("r1", new SessionContentMcpImageObservationFact("obs-ok", "k", "Completed"), "e-ok")]),
            CancellationToken.None);
        Assert.That(nextReceipt.CommitPosition, Is.EqualTo(parentPos + 2));
    }

    /// <summary>
    ///     <para>核验无内层 SqliteException 的真实磁盘版本/切换态/损坏异常精确映射到 UnsupportedVersion/InconsistentMigrationState/DataCorruption。</para>
    ///     <para>Verifies real disk version, cutover state, and corruption failures map to exact error categories without inner SqliteException.</para>
    /// </summary>
    [Test]
    public async Task RealDatabaseFailures_WithoutInnerSqliteException_MapToExactCategories()
    {
        using (var ws = new R2BTestWorkspace("r2b-err-ver"))
        {
            var (db, store, _) = await PrepareAuthorizedSideEffectToolAsync(ws.RootPath);
            await store.DisposeAsync();
            ExecuteRawSql(db.DatabasePath, "UPDATE store_meta SET value = '99' WHERE key = 'schema_version';");
            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => reopened.ReadSessionSnapshotAsync(SessionA, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.UnsupportedVersion));
        }

        using (var ws = new R2BTestWorkspace("r2b-err-cutover"))
        {
            var (db, store, _) = await PrepareAuthorizedSideEffectToolAsync(ws.RootPath);
            await store.DisposeAsync();
            ExecuteRawSql(db.DatabasePath, "UPDATE store_meta SET value = 'Switching' WHERE key = 'content_cutover_state';");
            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => reopened.ReadSessionSnapshotAsync(SessionA, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
        }

        using (var ws = new R2BTestWorkspace("r2b-err-corrupt"))
        {
            var (db, store, _) = await PrepareAuthorizedSideEffectToolAsync(ws.RootPath);
            await store.DisposeAsync();
            ExecuteRawSql(db.DatabasePath, "CREATE TRIGGER trg_rogue AFTER INSERT ON commit_batch BEGIN SELECT 1; END;");
            await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => reopened.ReadSessionSnapshotAsync(SessionA, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        }
    }

    /// <summary>
    ///     <para>F1～F13 进程内故障矩阵与多工具同轮遇阻即停（未派发剩余工具收敛为 KnownNotStarted）。</para>
    ///     <para>In-process F1–F13 fault matrix and multi-tool round stop-on-error settling remaining undispatched calls as KnownNotStarted.</para>
    /// </summary>
    [Test]
    public async Task F1_To_F13_FaultMatrix_AndMultiToolRoundStopOnError()
    {
        // F1/F2/F3：参数准备后取消、授权后 TxA 前取消、TxA 真实 SQL 失败 -> 外部派发均为 0。
        using (var ws = new R2BTestWorkspace("r2b-f1-f3"))
        {
            var (_, store, _) = await PrepareAuthorizedSideEffectToolAsync(ws.RootPath);
            await using var _ = store;
            var dispatchCount = 0;

            using var preCancel = new CancellationTokenSource();
            preCancel.Cancel();
            var f2 = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, SessionA, "t1", "r1", "inv-1", "call-1", "write_file", "filesystem.write",
                1, "write", "c-f2", "e-f2a", "c-f2b", "e-f2b", 2000,
                _ => { dispatchCount++; return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok")); },
                preCancel.Token);
            Assert.That(f2.Dispatched, Is.False);
            Assert.That(f2.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.Pending));

            var f3 = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, SessionA, "t1", "r1", "inv-1", "call-1", "write_file", "filesystem.write",
                1, "write", "c-f3", "e-f3a", "c-f3b", "e-f3b", 2001,
                _ => { dispatchCount++; return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok")); },
                CancellationToken.None,
                txABeforeCommitFault : (conn, tx) =>
                {
                    using var bad = conn.CreateCommand();
                    bad.Transaction = tx;
                    bad.CommandText = "INSERT INTO non_existent_table VALUES (1);";
                    bad.ExecuteNonQuery();
                });
            Assert.That(f3.Dispatched, Is.False);
            Assert.That(dispatchCount, Is.EqualTo(0));
            Assert.That(f3.FinalOutcome, Is.EqualTo(SessionContentToolOutcome.Pending));
        }

        // F4/F5/F6/F7/F8/F9/F10：TxA 响应丢失毒化、派发前取消(KnownNotStarted)、执行中断(TxB独立取消)、多工具轮次停机。
        using (var ws = new R2BTestWorkspace("r2b-multi-round"))
        {
            var db = new SessionContentDatabase(ws.RootPath);
            await db.CreateNewAsync(CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);
            await store.CreateSessionAsync(SessionA, @"C:\workspace\multi", "gpt-5", 1000, CancellationToken.None);

            await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    SessionA, "c-init", 0, 1001,
                    [
                        new StartTurnWithUserMessageFact("t1", 0, "multi", "m0", 0, "d-u0", "e0", "r1", 0),
                        new DeclareToolCallFact("t1", "r1", "inv-1", "c1", 0, 0, "write_file", "d-t1", null, "e1"),
                        new PrepareToolCallFact("t1", "r1", "inv-1", "c1", "write_file", "filesystem.write", "w1", false, "e2"),
                        new AuthorizeToolCallFact("t1", "r1", "inv-1", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e3"),
                        new DeclareToolCallFact("t1", "r1", "inv-2", "c2", 1, 0, "write_file", "d-t2", null, "e4"),
                        new PrepareToolCallFact("t1", "r1", "inv-2", "c2", "write_file", "filesystem.write", "w2", false, "e5"),
                        new AuthorizeToolCallFact("t1", "r1", "inv-2", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e6"),
                        new DeclareToolCallFact("t1", "r1", "inv-3", "c3", 2, 0, "write_file", "d-t3", null, "e7"),
                        new PrepareToolCallFact("t1", "r1", "inv-3", "c3", "write_file", "filesystem.write", "w3", false, "e8"),
                        new AuthorizeToolCallFact("t1", "r1", "inv-3", SessionContentAuthorizationStatus.ExplicitlyAllowed, "ok", null, null, "e9")
                    ]),
                CancellationToken.None);

            var dispatchedIds = new List<string>();
            using var runCts = new CancellationTokenSource();
            var outcomes = await SessionContentToolExecutionDriver.ExecuteMultiToolRoundAsync(
                store, SessionA,
                [
                    new SessionContentRoundCallSpec("t1", "r1", "inv-1", "c1", "write_file", "filesystem.write", 1, "w1",
                        "c-1a", "e-1a", "c-1b", "e-1b", 2000,
                        _ => { dispatchedIds.Add("inv-1"); runCts.Cancel(); throw new OperationCanceledException(runCts.Token); }),
                    new SessionContentRoundCallSpec("t1", "r1", "inv-2", "c2", "write_file", "filesystem.write", 1, "w2",
                        "c-2a", "e-2a", "c-2b", "e-2b", 2002,
                        _ => { dispatchedIds.Add("inv-2"); return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok")); }),
                    new SessionContentRoundCallSpec("t1", "r1", "inv-3", "c3", "write_file", "filesystem.write", 1, "w3",
                        "c-3a", "e-3a", "c-3b", "e-3b", 2004,
                        _ => { dispatchedIds.Add("inv-3"); return Task.FromResult(new SessionContentToolExecutionResult(false, true, "ok", "ok")); })
                ],
                runCts.Token);

            // inv-1 中断落为 UnknownResult，inv-2 与 inv-3 严禁派发并自动收敛为 KnownNotStarted！
            Assert.That(dispatchedIds, Is.EqualTo(new[] { "inv-1" }));
            Assert.That(outcomes[0].FinalOutcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(outcomes[1].Dispatched, Is.False);
            Assert.That(outcomes[1].FinalOutcome, Is.EqualTo(SessionContentToolOutcome.KnownNotStarted));
            Assert.That(outcomes[2].Dispatched, Is.False);
            Assert.That(outcomes[2].FinalOutcome, Is.EqualTo(SessionContentToolOutcome.KnownNotStarted));

            // F12/F13：Run 收尾重复冲突与人工确认提交前失败 + 幂等重试。
            var snap = await store.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
            var finReq = new SessionContentBatchRequest(SessionA, "c-fin", snap.LastCommitPosition, 2010,
                [new FinishRunFact("t1", "r1", "Cancelled", "interrupted", null, 1, 1, "e-fin")]);
            var rFin = await store.CommitBatchAsync(finReq, CancellationToken.None);
            await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(SessionA, "c-fin-dup", rFin.CommitPosition, 2011,
                    [new FinishRunFact("t1", "r1", "Completed", null, null, 1, 1, "e-fin-dup")]),
                CancellationToken.None));

            var ackReq = new SessionContentBatchRequest(SessionA, "c-ack", rFin.CommitPosition, 2012,
                [new AcknowledgeInspectionFact("ack-f13", rFin.CommitPosition, 2012, "e-ack-f13")]);
            await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                ackReq, CancellationToken.None,
                beforeCommitFaultHook : (_, _) => throw new IOException("F13 fault before ack commit")));
            var ackOk = await store.CommitBatchAsync(ackReq, CancellationToken.None);
            var ackReplay = await store.CommitBatchAsync(ackReq, CancellationToken.None);
            Assert.That(ackReplay.WasIdempotentReplay, Is.True);
            Assert.That(ackReplay.CommitPosition, Is.EqualTo(ackOk.CommitPosition));
        }
    }

    /// <summary>
    ///     <para>在 5 个关键切点启动真实独立子进程并异常退出（ExitCode=137），重开磁盘库核验外部派发计数与五维状态不变量。</para>
    ///     <para>Spawns an independent child process exiting abnormally (ExitCode=137) at 5 critical cutpoints and verifies reopened disk invariants.</para>
    /// </summary>
    [TestCase("before-txa-commit", 0, "Authorized", "Pending", false)]
    [TestCase("after-txa-before-dispatch", 0, "IntentCommitted", "UnknownResult", true)]
    [TestCase("after-tool-before-txb", 1, "IntentCommitted", "UnknownResult", true)]
    [TestCase("after-txb-before-response", 1, "Settled", "ConfirmedResult", false)]
    [TestCase("before-protocol-commit", 1, "Settled", "ConfirmedResult", false)]
    public async Task RealChildProcessAbnormalExit_AtAllCriticalCutpoints_PreservesExactDiskInvariants(
        string cutpoint,
        int    expectedDispatchCount,
        string expectedLifecycle,
        string expectedOutcome,
        bool   expectedRequiresInspection)
    {
        using var ws = new R2BTestWorkspace($"r2b-proc-{cutpoint}");
        var (_, prepStore, _) = await PrepareAuthorizedSideEffectToolAsync(
            ws.RootPath, invocationId : "inv-crash", callId : "call-crash",
            withAssistantMessage : cutpoint == "before-protocol-commit");
        await prepStore.DisposeAsync();

        var markerFile = Path.Combine(ws.RootPath, "dispatch-marker.txt");
        var probeDll   = Path.Combine(AppContext.BaseDirectory, "TinyHarness.IndexProbe.dll");
        Assert.That(File.Exists(probeDll), Is.True, $"Missing probe binary at '{probeDll}'.");

        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(probeDll);
        psi.ArgumentList.Add("content-crash-probe");
        psi.ArgumentList.Add(ws.RootPath);
        psi.ArgumentList.Add(SessionA);
        psi.ArgumentList.Add(cutpoint);
        psi.ArgumentList.Add(markerFile);

        using var proc = Process.Start(psi)!;
        var stdErrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync(CancellationToken.None);
        var stdErr = await stdErrTask;

        Assert.That(proc.ExitCode, Is.EqualTo(137), $"Expected abnormal exit 137 at cutpoint '{cutpoint}'. stderr={stdErr}");

        var actualDispatches = File.Exists(markerFile)
            ? File.ReadAllLines(markerFile).Count(l => l == "dispatched")
            : 0;
        Assert.That(actualDispatches, Is.EqualTo(expectedDispatchCount));

        await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath));
        var snap = await reopened.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
        var tc   = snap.ToolCalls.Single(t => t.InvocationId == "inv-crash");
        Assert.That(tc.Lifecycle, Is.EqualTo(Enum.Parse<SessionContentToolLifecycle>(expectedLifecycle)));
        Assert.That(tc.Outcome, Is.EqualTo(Enum.Parse<SessionContentToolOutcome>(expectedOutcome)));
        Assert.That(snap.RequiresInspection, Is.EqualTo(expectedRequiresInspection));

        if (cutpoint == "before-protocol-commit")
        {
            Assert.That(snap.CompleteProtocolBoundary, Is.EqualTo(1));
            Assert.That(snap.ProtocolMessageCount, Is.EqualTo(2));
        }
    }

    /// <summary>
    ///     <para>F11（协议边界）、F12（FinishRun）、F13（检查确认）各自提交前/后中断覆盖及重开磁盘状态与阻断核验。</para>
    ///     <para>Covers F11 (protocol boundary), F12 (FinishRun), and F13 (inspection ack) before/after commit faults with reopen verification.</para>
    /// </summary>
    [Test]
    public async Task F11_To_F13_BeforeAndAfterCommitFaults_ReopenVerifiesExactStateAndBlock()
    {
        // F11 before/after: 协议边界推进提交前失败（保持原边界）、提交后不确定（毒化但磁盘已推进）。
        using (var ws = new R2BTestWorkspace("r2b-f11-before-after"))
        {
            var (db, store, pos) = await PrepareAuthorizedSideEffectToolAsync(ws.RootPath, withAssistantMessage : true);
            await using var _ = store;
            var txa = await store.CommitBatchAsync(
                new SessionContentBatchRequest(SessionA, "f11-txa", pos, 1002,
                    [new CommitExecutionIntentFact("t1", "r1", "inv-1", "call-1", "write_file", "filesystem.write", 1, "w", "e-f11-a")]),
                CancellationToken.None);
            var txb = await store.CommitBatchAsync(
                new SessionContentBatchRequest(SessionA, "f11-txb", txa.CommitPosition, 1003,
                    [new SettleToolConfirmedResultFact("t1", "r1", "inv-1", true, "ok", "ok", null, null, 0, false, false, null, "e-f11-b")]),
                CancellationToken.None);

            var protoReq = new SessionContentBatchRequest(SessionA, "f11-proto", txb.CommitPosition, 1004,
                [new AppendProtocolMessageFact("r1", "m-tool", 2, "Tool", "ok", "call-1", "write_file",
                                               AdvanceCompleteBoundary : true, EventId : "e-f11-p", ToolInvocationId : "inv-1")]);

            await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                protoReq, CancellationToken.None,
                beforeCommitFaultHook : (_, _) => throw new IOException("F11 fault before protocol boundary commit")));

            await using (var reopened1 = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath)))
            {
                var snap1 = await reopened1.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
                Assert.That(snap1.CompleteProtocolBoundary, Is.EqualTo(1));
                Assert.That(snap1.ProtocolMessageCount, Is.EqualTo(2));
            }

            await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                protoReq, CancellationToken.None,
                afterCommitUncertainHook : () => throw new IOException("F11 lost response after protocol boundary commit")));
            Assert.That(store.IsWritePoisoned, Is.True);

            await using (var reopened2 = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath)))
            {
                var snap2 = await reopened2.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
                Assert.That(snap2.CompleteProtocolBoundary, Is.EqualTo(3));
                Assert.That(snap2.ProtocolMessageCount, Is.EqualTo(3));
            }
        }

        // F12 before/after: FinishRun 提交前失败（Run 仍活动）、提交后不确定（毒化但磁盘已结束）。
        using (var ws = new R2BTestWorkspace("r2b-f12-before-after"))
        {
            var (db, store, pos) = await PrepareAuthorizedSideEffectToolAsync(ws.RootPath);
            await using var _ = store;
            var finReq = new SessionContentBatchRequest(SessionA, "f12-fin", pos, 1010,
                [new FinishRunFact("t1", "r1", "Completed", null, null, 1, 0, "e-f12")]);

            await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                finReq, CancellationToken.None,
                beforeCommitFaultHook : (_, _) => throw new IOException("F12 fault before finish run commit")));

            await using (var reopened1 = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath)))
            {
                var snap1 = await reopened1.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
                Assert.That(snap1.ActiveRunId, Is.EqualTo("r1"));
            }

            await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                finReq, CancellationToken.None,
                afterCommitUncertainHook : () => throw new IOException("F12 lost response after finish run commit")));
            Assert.That(store.IsWritePoisoned, Is.True);

            await using (var reopened2 = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath)))
            {
                var snap2 = await reopened2.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
                Assert.That(snap2.ActiveRunId, Is.Null);
                Assert.That(snap2.Runs.Single(r => r.RunId == "r1").Status, Is.EqualTo("Completed"));
            }
        }

        // F13 before/after: 检查确认提交前失败（仍阻断）、提交后不确定（毒化但重开确认生效且旧风险已解除）。
        using (var ws = new R2BTestWorkspace("r2b-f13-before-after"))
        {
            var (db, store, pos) = await PrepareAuthorizedSideEffectToolAsync(ws.RootPath);
            await using var _ = store;
            var txa = await store.CommitBatchAsync(
                new SessionContentBatchRequest(SessionA, "f13-txa", pos, 1020,
                    [new CommitExecutionIntentFact("t1", "r1", "inv-1", "call-1", "write_file", "filesystem.write", 1, "u", "e-f13-a")]),
                CancellationToken.None);
            var ackReq = new SessionContentBatchRequest(SessionA, "f13-ack", txa.CommitPosition, 1021,
                [new AcknowledgeInspectionFact("ack-f13-full", txa.CommitPosition, 1021, "e-f13-ack")]);

            await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                ackReq, CancellationToken.None,
                beforeCommitFaultHook : (_, _) => throw new IOException("F13 fault before ack commit")));

            await using (var reopened1 = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath)))
            {
                var snap1 = await reopened1.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
                Assert.That(snap1.RequiresInspection, Is.True);
                Assert.That(snap1.CanDispatchSideEffects, Is.False);
                Assert.That(snap1.AcknowledgedThroughCommitPosition, Is.EqualTo(0));
            }

            await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                ackReq, CancellationToken.None,
                afterCommitUncertainHook : () => throw new IOException("F13 lost response after ack commit")));
            Assert.That(store.IsWritePoisoned, Is.True);

            await using (var reopened2 = new SessionContentIncrementalStore(new SessionContentDatabase(ws.RootPath)))
            {
                var snap2 = await reopened2.ReadSessionSnapshotAsync(SessionA, CancellationToken.None);
                Assert.That(snap2.AcknowledgedThroughCommitPosition, Is.EqualTo(txa.CommitPosition));
                Assert.That(snap2.RequiresInspection, Is.False);
                Assert.That(snap2.CanDispatchSideEffects, Is.True);
            }
        }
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
}
