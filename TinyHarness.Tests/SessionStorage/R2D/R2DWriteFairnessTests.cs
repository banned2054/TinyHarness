using System.Diagnostics;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2D;

/// <summary>
///     <para>
///         Track 2 跨进程写锁公平门禁与事务内缓存失效回归测试：覆盖持锁方异常终止后的
///         <see cref="AbandonedMutexException" /> 自愈、等待门禁期间取消返回
///         <see cref="SessionContentErrorCategory.CancelledBeforeExecution" /> 且不毒化、
///         门禁与非协作原生 SQLite 写锁混合竞争下的统一 5s 单调预算、以及同批多事件跨状态缓存失效。
///     </para>
///     <para>
///         Track 2 cross-process write-fairness gate and in-transaction cache invalidation regressions: verifies
///         <see cref="AbandonedMutexException" /> recovery, cancellation while waiting without poisoning,
///         unified 5s monotonic budget under mixed gate + non-cooperating raw SQLite contention, and
///         multi-fact cross-state invalidation inside a single commit batch.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class R2DWriteFairnessTests
{
    [Test]
    public async Task WriteFairnessGate_HolderAbandonsMutex_NextCommitRecoversWithoutDeadlockOrPoisoning()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "abandoned-mutex-store");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        var sid = R2DDatasets.NewHex32();
        await R2DConcurrencyAndWalTests.SeedContendSessionAsync(storeDir, sid, "t1", "r1");

        var mutexName = SessionContentWriteFairnessGate.ComputeMutexName(db.DatabasePath);

        // 模拟持锁线程未释放即终止，使内核 Mutex 进入 Abandoned 状态。
        var acquiredSignal = new ManualResetEventSlim(false);
        var holderThread = new Thread(() =>
        {
            using var holderMutex = new Mutex(initiallyOwned : false, mutexName);
            Assert.That(holderMutex.WaitOne(5000), Is.True);
            acquiredSignal.Set();
            // 故意不调用 ReleaseMutex 即退出线程，触发 Windows 内核标记 Abandoned。
        });
        holderThread.Start();
        Assert.That(acquiredSignal.Wait(5000), Is.True);
        holderThread.Join(5000);

        await using var store = new SessionContentIncrementalStore(db);
        var sw = Stopwatch.StartNew();
        var receipt = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                sid, "after-abandon-1", ExpectedParentPosition : 1, WrittenUtcMs : 1_700_000_000_100,
                [
                    new DeclareToolCallFact("t1", "r1", "inv-ab-1", "call-ab-1", 0, 0, "read_file", "d-ab-1", null, "ev-d-ab-1"),
                    new PrepareToolCallFact("t1", "r1", "inv-ab-1", "call-ab-1", "read_file", "filesystem.read", "ok", false, "ev-p-ab-1"),
                    new SettleToolConfirmedResultFact("t1", "r1", "inv-ab-1", true, "ok", "ok", null, null, 0, false, false, null, "ev-s-ab-1")
                ]),
            CancellationToken.None);
        sw.Stop();

        Assert.That(receipt.CommitPosition, Is.EqualTo(2));
        Assert.That(receipt.WasIdempotentReplay, Is.False);
        Assert.That(store.IsWritePoisoned, Is.False);
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(2000), "Abandoned mutex recovery must not stall.");

        // 幂等重放与后续提交均正常。
        var replay = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                sid, "after-abandon-1", ExpectedParentPosition : 1, WrittenUtcMs : 1_700_000_000_100,
                [
                    new DeclareToolCallFact("t1", "r1", "inv-ab-1", "call-ab-1", 0, 0, "read_file", "d-ab-1", null, "ev-d-ab-1"),
                    new PrepareToolCallFact("t1", "r1", "inv-ab-1", "call-ab-1", "read_file", "filesystem.read", "ok", false, "ev-p-ab-1"),
                    new SettleToolConfirmedResultFact("t1", "r1", "inv-ab-1", true, "ok", "ok", null, null, 0, false, false, null, "ev-s-ab-1")
                ]),
            CancellationToken.None);
        Assert.That(replay.WasIdempotentReplay, Is.True);
        Assert.That(replay.CommitPosition, Is.EqualTo(2));
        await R2DDbAssertions.AssertHealthyFullAsync(storeDir);
    }

    [Test]
    public async Task WriteFairnessGate_CancelledWhileWaiting_ThrowsCancelledBeforeExecutionWithoutPoisoning()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "cancel-gate-store");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        var sid = R2DDatasets.NewHex32();
        await R2DConcurrencyAndWalTests.SeedContendSessionAsync(storeDir, sid, "t1", "r1");

        var mutexName = SessionContentWriteFairnessGate.ComputeMutexName(db.DatabasePath);
        using var acquired = new ManualResetEventSlim(false);
        using var release  = new ManualResetEventSlim(false);
        var holderThread = new Thread(() =>
        {
            using var m = new Mutex(initiallyOwned : false, mutexName);
            if (!m.WaitOne(5000)) return;
            try
            {
                acquired.Set();
                release.Wait(10_000);
            }
            finally
            {
                m.ReleaseMutex();
            }
        });
        holderThread.Start();
        Assert.That(acquired.Wait(5000), Is.True);

        await using var store = new SessionContentIncrementalStore(db);
        var req = new SessionContentBatchRequest(
            sid, "cancel-wait-1", ExpectedParentPosition : 1, WrittenUtcMs : 1_700_000_000_200,
            [
                new DeclareToolCallFact("t1", "r1", "inv-cw-1", "call-cw-1", 0, 0, "read_file", "d-cw-1", null, "ev-d-cw-1"),
                new PrepareToolCallFact("t1", "r1", "inv-cw-1", "call-cw-1", "read_file", "filesystem.read", "ok", false, "ev-p-cw-1"),
                new SettleToolConfirmedResultFact("t1", "r1", "inv-cw-1", true, "ok", "ok", null, null, 0, false, false, null, "ev-s-cw-1")
            ]);

        try
        {
            using var cts = new CancellationTokenSource(120);
            var sw = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                async () => await store.CommitBatchAsync(req, cts.Token));
            sw.Stop();

            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.CancelledBeforeExecution));
            Assert.That(store.IsWritePoisoned, Is.False);
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(2000), "Cancellation while waiting must return promptly.");
            Assert.That(await store.FindCommitByIdAsync(sid, "cancel-wait-1", CancellationToken.None), Is.Null);
        }
        finally
        {
            release.Set();
            holderThread.Join(5000);
        }

        // 持锁释放后，同一 store 实例未被毒化且可使用同一 CommitId 正常落盘。
        var receipt = await store.CommitBatchAsync(req, CancellationToken.None);
        Assert.That(receipt.CommitPosition, Is.EqualTo(2));
        Assert.That(receipt.WasIdempotentReplay, Is.False);
        Assert.That(store.IsWritePoisoned, Is.False);
        await R2DDbAssertions.AssertHealthyFullAsync(storeDir);
    }

    [Test]
    public async Task WriteFairnessGate_MixedContention_GateThenRawSqliteLock_RespectsUnifiedBudgetWithoutPoisoning()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "mixed-contention-store");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        var sid = R2DDatasets.NewHex32();
        await R2DConcurrencyAndWalTests.SeedContendSessionAsync(storeDir, sid, "t1", "r1");

        var mutexName = SessionContentWriteFairnessGate.ComputeMutexName(db.DatabasePath);
        using var gateHeld    = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        var gateThread = new Thread(() =>
        {
            using var m = new Mutex(initiallyOwned : false, mutexName);
            if (!m.WaitOne(5000)) return;
            try
            {
                gateHeld.Set();
                releaseGate.Wait(10_000);
            }
            finally
            {
                m.ReleaseMutex();
            }
        });
        gateThread.Start();
        Assert.That(gateHeld.Wait(5000), Is.True);

        // 非协作原生 SQLite 连接独立持 BEGIN IMMEDIATE 锁，不经过公平门禁。
        var rawCsb = new SqliteConnectionStringBuilder
        {
            DataSource     = db.DatabasePath,
            Mode           = SqliteOpenMode.ReadWrite,
            Pooling        = false,
            DefaultTimeout = 5
        };
        await using var rawConn = new SqliteConnection(rawCsb.ToString());
        await rawConn.OpenAsync(CancellationToken.None);
        using var rawTx = rawConn.BeginTransaction(deferred : false);

        await using var store = new SessionContentIncrementalStore(db);
        var req = new SessionContentBatchRequest(
            sid, "mixed-budget-1", ExpectedParentPosition : 1, WrittenUtcMs : 1_700_000_000_300,
            [
                new DeclareToolCallFact("t1", "r1", "inv-mb-1", "call-mb-1", 0, 0, "read_file", "d-mb-1", null, "ev-d-mb-1"),
                new PrepareToolCallFact("t1", "r1", "inv-mb-1", "call-mb-1", "read_file", "filesystem.read", "ok", false, "ev-p-mb-1"),
                new SettleToolConfirmedResultFact("t1", "r1", "inv-mb-1", true, "ok", "ok", null, null, 0, false, false, null, "ev-s-mb-1")
            ]);

        // 2 秒后释放公平门禁，让调用方转入原生 SQLite BEGIN IMMEDIATE 竞争；
        // 统一 5s 预算下剩余约 3s，总耗时应落在 ~5s（含调度容差），绝不叠加到 ~7s-10s。
        var releaseGateTask = Task.Run(async () =>
        {
            await Task.Delay(2000).ConfigureAwait(false);
            releaseGate.Set();
        });

        try
        {
            var sw = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                async () => await store.CommitBatchAsync(req, CancellationToken.None));
            sw.Stop();

            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.LockConflictOrBusy));
            Assert.That(sw.ElapsedMilliseconds, Is.GreaterThanOrEqualTo(4600),
                $"Should respect unified 5000ms budget (elapsed={sw.ElapsedMilliseconds}ms).");
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(5900),
                $"Must not stack gate wait + busy_timeout or retry past budget (elapsed={sw.ElapsedMilliseconds}ms).");
            Assert.That(store.IsWritePoisoned, Is.False);
            Assert.That(await store.FindCommitByIdAsync(sid, "mixed-budget-1", CancellationToken.None), Is.Null);
        }
        finally
        {
            releaseGate.Set();
            await releaseGateTask;
            gateThread.Join(5000);
            rawTx.Rollback();
            await rawConn.CloseAsync();
        }

        // 原生 SQLite 锁释放后，同一 store 实例未被毒化、PRAGMA busy_timeout 已恢复，且同一 CommitId 可正常落盘。
        var receipt = await store.CommitBatchAsync(req, CancellationToken.None);
        Assert.That(receipt.CommitPosition, Is.EqualTo(2));
        Assert.That(receipt.WasIdempotentReplay, Is.False);
        Assert.That(store.IsWritePoisoned, Is.False);
        await R2DDbAssertions.AssertHealthyFullAsync(storeDir);
    }

    [Test]
    public async Task WriteFairnessGate_SubOneSecondRemainingBudget_ConservativelyReturnsBusyWithoutOvershoot()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "sub-1s-budget-store");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        var sid = R2DDatasets.NewHex32();
        await R2DConcurrencyAndWalTests.SeedContendSessionAsync(storeDir, sid, "t1", "r1");

        var mutexName = SessionContentWriteFairnessGate.ComputeMutexName(db.DatabasePath);
        using var gateHeld    = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        var gateThread = new Thread(() =>
        {
            using var m = new Mutex(initiallyOwned : false, mutexName);
            if (!m.WaitOne(5000)) return;
            try
            {
                gateHeld.Set();
                releaseGate.Wait(10_000);
            }
            finally
            {
                m.ReleaseMutex();
            }
        });
        gateThread.Start();
        Assert.That(gateHeld.Wait(5000), Is.True);

        // 非协作原生连接持写锁，且门禁在 4.5s 后才释放（剩余 ~500ms < 1000ms provider 最小粒度）；
        // 必须保守返回 LockConflictOrBusy，严禁因 DefaultTimeout=1s 重试越界至 ~5.5s 或在超时后成功。
        var rawCsb = new SqliteConnectionStringBuilder
        {
            DataSource     = db.DatabasePath,
            Mode           = SqliteOpenMode.ReadWrite,
            Pooling        = false,
            DefaultTimeout = 5
        };
        await using var rawConn = new SqliteConnection(rawCsb.ToString());
        await rawConn.OpenAsync(CancellationToken.None);
        using var rawTx = rawConn.BeginTransaction(deferred : false);

        await using var store = new SessionContentIncrementalStore(db);
        var req = new SessionContentBatchRequest(
            sid, "sub-1s-1", ExpectedParentPosition : 1, WrittenUtcMs : 1_700_000_000_350,
            [
                new DeclareToolCallFact("t1", "r1", "inv-s1", "call-s1", 0, 0, "read_file", "d-s1", null, "ev-d-s1"),
                new PrepareToolCallFact("t1", "r1", "inv-s1", "call-s1", "read_file", "filesystem.read", "ok", false, "ev-p-s1"),
                new SettleToolConfirmedResultFact("t1", "r1", "inv-s1", true, "ok", "ok", null, null, 0, false, false, null, "ev-s-s1")
            ]);

        var releaseGateTask = Task.Run(async () =>
        {
            await Task.Delay(4500).ConfigureAwait(false);
            releaseGate.Set();
        });

        try
        {
            var sw = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                async () => await store.CommitBatchAsync(req, CancellationToken.None));
            sw.Stop();

            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.LockConflictOrBusy));
            Assert.That(sw.ElapsedMilliseconds, Is.GreaterThanOrEqualTo(4200));
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(5200),
                $"Sub-1s remaining budget must conservatively return Busy without 1s provider overshoot (elapsed={sw.ElapsedMilliseconds}ms).");
            Assert.That(store.IsWritePoisoned, Is.False);
            Assert.That(await store.FindCommitByIdAsync(sid, "sub-1s-1", CancellationToken.None), Is.Null);
        }
        finally
        {
            releaseGate.Set();
            await releaseGateTask;
            gateThread.Join(5000);
            rawTx.Rollback();
            await rawConn.CloseAsync();
        }

        // 释放后同一 store 可正常续写，且连接配置保持冻结值。
        var receipt = await store.CommitBatchAsync(req, CancellationToken.None);
        Assert.That(receipt.CommitPosition, Is.EqualTo(2));
        Assert.That(store.IsWritePoisoned, Is.False);
        await R2DDbAssertions.AssertHealthyFullAsync(storeDir);
    }

    [Test]
    public async Task BeginVerifiedV3WriteTransaction_GateWaitThenBeginSucceeds_RestoresPragmaBoundToActiveTx()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "gate-wait-then-ok");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);

        var mutexName = SessionContentWriteFairnessGate.ComputeMutexName(db.DatabasePath);
        using var gateHeld    = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        var gateThread = new Thread(() =>
        {
            using var m = new Mutex(initiallyOwned : false, mutexName);
            if (!m.WaitOne(5000)) return;
            try
            {
                gateHeld.Set();
                releaseGate.Wait(5000);
            }
            finally
            {
                m.ReleaseMutex();
            }
        });
        gateThread.Start();
        Assert.That(gateHeld.Wait(5000), Is.True);

        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            releaseGate.Set();
        });

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        try
        {
            using var tx = db.BeginVerifiedV3WriteTransaction(conn);
            // 活跃事务内 PRAGMA busy_timeout 与 DefaultTimeout 均已恢复为冻结值 5000 / 5。
            Assert.That(conn.DefaultTimeout, Is.EqualTo(5));
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "PRAGMA busy_timeout;";
                var busyTimeout = Convert.ToInt32(cmd.ExecuteScalar());
                Assert.That(busyTimeout, Is.EqualTo(SessionContentDatabase.ExpectedBusyTimeoutMs));
            }
            tx.Commit();
        }
        finally
        {
            releaseGate.Set();
            await releaseTask;
            gateThread.Join(5000);
        }

        Assert.That(conn.State, Is.EqualTo(System.Data.ConnectionState.Open));
        Assert.That(conn.DefaultTimeout, Is.EqualTo(5));
    }

    [Test]
    public async Task BeginVerifiedV3WriteTransaction_RestorePragmaFails_AfterBeginSucceeds_DisposesTxReleasesGateAndClosesConnection()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "restore-fail-after-begin-ok");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);

        var mutexName = SessionContentWriteFairnessGate.ComputeMutexName(db.DatabasePath);
        using var gateHeld    = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        var gateThread = new Thread(() =>
        {
            using var m = new Mutex(initiallyOwned : false, mutexName);
            if (!m.WaitOne(5000)) return;
            try
            {
                gateHeld.Set();
                releaseGate.Wait(5000);
            }
            finally
            {
                m.ReleaseMutex();
            }
        });
        gateThread.Start();
        Assert.That(gateHeld.Wait(5000), Is.True);

        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            releaseGate.Set();
        });

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        SqliteTransaction? observedTxInHook = null;
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                db.BeginVerifiedV3WriteTransaction(
                    conn,
                    restoreBusyTimeoutFaultHook : (_, activeTx) =>
                    {
                        observedTxInHook = activeTx;
                        throw new InvalidOperationException("injected-restore-after-begin-ok");
                    }));

            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Message, Does.Contain("injected-restore-after-begin-ok"));
            Assert.That(observedTxInHook, Is.Not.Null, "Restore hook must observe the active transaction.");
            // 配置状态未知的连接必须被关闭，阻止复用。
            Assert.That(conn.State, Is.EqualTo(System.Data.ConnectionState.Closed));
        }
        finally
        {
            releaseGate.Set();
            await releaseTask;
            gateThread.Join(5000);
        }

        // 验证活跃事务已释放且跨进程门禁已释放：新连接可立即开启写事务无阻塞。
        await using var freshConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        var sw = Stopwatch.StartNew();
        using var freshTx = db.BeginVerifiedV3WriteTransaction(freshConn);
        sw.Stop();
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(1000));
        freshTx.Commit();
    }

    [Test]
    public async Task BeginVerifiedV3WriteTransaction_RestorePragmaFails_AfterBeginFails_PreservesPrimaryAndRestoreErrorsAndClosesConnection()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "restore-fail-after-begin-fail");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);

        var mutexName = SessionContentWriteFairnessGate.ComputeMutexName(db.DatabasePath);
        using var gateHeld    = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        var gateThread = new Thread(() =>
        {
            using var m = new Mutex(initiallyOwned : false, mutexName);
            if (!m.WaitOne(5000)) return;
            try
            {
                gateHeld.Set();
                releaseGate.Wait(10_000);
            }
            finally
            {
                m.ReleaseMutex();
            }
        });
        gateThread.Start();
        Assert.That(gateHeld.Wait(5000), Is.True);

        var rawCsb = new SqliteConnectionStringBuilder
        {
            DataSource     = db.DatabasePath,
            Mode           = SqliteOpenMode.ReadWrite,
            Pooling        = false,
            DefaultTimeout = 5
        };
        await using var rawConn = new SqliteConnection(rawCsb.ToString());
        await rawConn.OpenAsync(CancellationToken.None);
        using var rawTx = rawConn.BeginTransaction(deferred : false);

        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(3500).ConfigureAwait(false);
            releaseGate.Set();
        });

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        try
        {
            var agg = Assert.Throws<AggregateException>(() =>
                db.BeginVerifiedV3WriteTransaction(
                    conn,
                    restoreBusyTimeoutFaultHook : (_, activeTx) =>
                    {
                        Assert.That(activeTx, Is.Null);
                        throw new InvalidOperationException("injected-restore-after-begin-fail");
                    }));

            Assert.That(agg, Is.Not.Null);
            Assert.That(agg!.InnerExceptions.Count, Is.EqualTo(2));
            Assert.That(agg.InnerExceptions[0], Is.TypeOf<SqliteException>(), "Primary BeginTransaction error must be first.");
            Assert.That(agg.InnerExceptions[1], Is.TypeOf<InvalidOperationException>());
            Assert.That(agg.InnerExceptions[1].Message, Does.Contain("injected-restore-after-begin-fail"));
            Assert.That(conn.State, Is.EqualTo(System.Data.ConnectionState.Closed));
        }
        finally
        {
            releaseGate.Set();
            await releaseTask;
            gateThread.Join(5000);
            rawTx.Rollback();
            await rawConn.CloseAsync();
        }

        // 释放后门禁未泄漏，新连接可立即恢复写入且配置正常。
        await using var freshConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using var freshTx = db.BeginVerifiedV3WriteTransaction(freshConn);
        Assert.That(freshConn.DefaultTimeout, Is.EqualTo(5));
        freshTx.Commit();
    }

    [Test]
    public async Task InTransactionWriteState_MultiFactCrossStateInvalidation_EnforcesAllInvariants()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "in-tx-cache-invalidation");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        var sid = R2DDatasets.NewHex32();
        await R2DConcurrencyAndWalTests.SeedContendSessionAsync(storeDir, sid, "t1", "r1");
        await using var store = new SessionContentIncrementalStore(db);

        // 场景 1：同批 FinishRun 后继续对同一 Run 声明工具 -> 缓存必须已失效并拒绝。
        await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
            await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "bad-after-finish", ExpectedParentPosition : 1, WrittenUtcMs : 1_700_000_001_000,
                    [
                        new FinishRunFact("t1", "r1", "Completed", null, null, 1, 0, "ev-fin-1"),
                        new DeclareToolCallFact("t1", "r1", "inv-after-fin", "call-af", 0, 0, "read_file", "d-af", null, "ev-d-af")
                    ]),
                CancellationToken.None));

        // 场景 2：同批 Authorize(ExplicitlyDenied) 已结算为 KnownNotStarted 后再尝试 SettleConfirmed -> 必须拒绝。
        await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
            await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "bad-after-deny", ExpectedParentPosition : 1, WrittenUtcMs : 1_700_000_001_100,
                    [
                        new DeclareToolCallFact("t1", "r1", "inv-deny", "call-deny", 0, 0, "write_file", "d-deny", null, "ev-d-deny"),
                        new PrepareToolCallFact("t1", "r1", "inv-deny", "call-deny", "write_file", "filesystem.write", "write", false, "ev-p-deny"),
                        new AuthorizeToolCallFact("t1", "r1", "inv-deny", SessionContentAuthorizationStatus.ExplicitlyDenied, "Denied", "policy", "denied", "ev-a-deny"),
                        new SettleToolConfirmedResultFact("t1", "r1", "inv-deny", true, "ok", "ok", null, null, 0, false, false, null, "ev-s-deny")
                    ]),
                CancellationToken.None));

        // 场景 3：同批 Assistant 声明工具后追加两条重复 Tool 协议消息 -> 开放尾部缓存必须更新并拒绝第二条。
        await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
            await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "bad-dup-tool-msg", ExpectedParentPosition : 1, WrittenUtcMs : 1_700_000_001_200,
                    [
                        new DeclareToolCallFact("t1", "r1", "inv-dup", "call-dup", 0, 0, "read_file", "d-dup", null, "ev-d-dup"),
                        new PrepareToolCallFact("t1", "r1", "inv-dup", "call-dup", "read_file", "filesystem.read", "read", false, "ev-p-dup"),
                        new SettleToolConfirmedResultFact("t1", "r1", "inv-dup", true, "ok", "ok", null, null, 0, false, false, null, "ev-s-dup"),
                        new AppendProtocolMessageFact("r1", "m-asst-dup", 1, "Assistant", null,
                            DeclaredTools : [new SessionContentDeclaredToolPart("inv-dup", "call-dup")],
                            EventId : "ev-m-asst-dup"),
                        new AppendProtocolMessageFact("r1", "m-tool-dup-1", 2, "Tool", "ok",
                            ToolCallId : "call-dup", ToolName : "read_file", ToolInvocationId : "inv-dup",
                            AdvanceCompleteBoundary : true, EventId : "ev-m-tool-dup-1"),
                        new AppendProtocolMessageFact("r1", "m-tool-dup-2", 3, "Tool", "ok",
                            ToolCallId : "call-dup", ToolName : "read_file", ToolInvocationId : "inv-dup",
                            AdvanceCompleteBoundary : true, EventId : "ev-m-tool-dup-2")
                    ]),
                CancellationToken.None));

        // 场景 4：同批跨 Run 切换（FinishRun r1 -> StartRun r2 -> 工具生命周期 -> 配对协议消息 -> FinishRun r2）必须正常通过。
        var validReceipt = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                sid, "valid-multi-state", ExpectedParentPosition : 1, WrittenUtcMs : 1_700_000_001_300,
                [
                    new FinishRunFact("t1", "r1", "Completed", null, null, 1, 0, "ev-fin-r1"),
                    new StartRunFact("t1", "r2", 1),
                    new DeclareToolCallFact("t1", "r2", "inv-r2", "call-r2", 0, 0, "read_file", "d-r2", null, "ev-d-r2"),
                    new PrepareToolCallFact("t1", "r2", "inv-r2", "call-r2", "read_file", "filesystem.read", "read", false, "ev-p-r2"),
                    new SettleToolConfirmedResultFact("t1", "r2", "inv-r2", true, "ok", "ok", null, null, 0, false, false, null, "ev-s-r2"),
                    new AppendProtocolMessageFact("r2", "m-asst-r2", 1, "Assistant", null,
                        DeclaredTools : [new SessionContentDeclaredToolPart("inv-r2", "call-r2")],
                        EventId : "ev-m-asst-r2"),
                    new AppendProtocolMessageFact("r2", "m-tool-r2", 2, "Tool", "ok",
                        ToolCallId : "call-r2", ToolName : "read_file", ToolInvocationId : "inv-r2",
                        AdvanceCompleteBoundary : true, EventId : "ev-m-tool-r2"),
                    new AppendProtocolMessageFact("r2", "m-final-r2", 3, "Assistant", "done",
                        TurnIdForTimeline : "t1", DisplayEntryId : "d-final-r2", TimelineEntryKind : "final",
                        AdvanceCompleteBoundary : true, EventId : "ev-m-final-r2"),
                    new FinishRunFact("t1", "r2", "Completed", null, "m-final-r2", 2, 1, "ev-fin-r2")
                ]),
            CancellationToken.None);
        Assert.That(validReceipt.CommitPosition, Is.EqualTo(2));

        // 场景 5：先落一个带未配对 Assistant 尾部的活动 Run r3，再在同批 RecoverSession 后继续对已脱离的 r3 声明工具 -> 必须拒绝。
        var openTailReceipt = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                sid, "open-r3", ExpectedParentPosition : 2, WrittenUtcMs : 1_700_000_001_400,
                [
                    new StartRunFact("t1", "r3", 2),
                    new DeclareToolCallFact("t1", "r3", "inv-r3", "call-r3", 0, 0, "read_file", "d-r3", null, "ev-d-r3"),
                    new AppendProtocolMessageFact("r3", "m-asst-r3", 4, "Assistant", null,
                        DeclaredTools : [new SessionContentDeclaredToolPart("inv-r3", "call-r3")],
                        EventId : "ev-m-asst-r3")
                ]),
            CancellationToken.None);
        Assert.That(openTailReceipt.CommitPosition, Is.EqualTo(3));

        var recEx = await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
            await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "bad-after-recover", ExpectedParentPosition : 3, WrittenUtcMs : 1_700_000_001_500,
                    [
                        new RecoverSessionFact("r3", RewoundToProtocolBoundary : 4, "crash-recovery", "ev-rec-1"),
                        new DeclareToolCallFact("t1", "r3", "inv-r3-b", "call-r3-b", 1, 0, "read_file", "d-r3-b", null, "ev-d-r3-b")
                    ]),
                CancellationToken.None));
        Assert.That(recEx!.Message, Does.Contain("not the active run"));

        // 确认失败批次未污染状态后，正常恢复并开启 r4 仍能成功落盘。
        var recReceipt = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                sid, "valid-recover-and-r4", ExpectedParentPosition : 3, WrittenUtcMs : 1_700_000_001_600,
                [
                    new RecoverSessionFact("r3", RewoundToProtocolBoundary : 4, "crash-recovery", "ev-rec-ok"),
                    new StartRunFact("t1", "r4", 3),
                    new DeclareToolCallFact("t1", "r4", "inv-r4", "call-r4", 0, 0, "read_file", "d-r4", null, "ev-d-r4")
                ]),
            CancellationToken.None);
        Assert.That(recReceipt.CommitPosition, Is.EqualTo(4));
        await R2DDbAssertions.AssertHealthyFullAsync(storeDir);
    }
}
