using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         离线验证有界槽位池与租约终结语义：跨池独占、等待与耗尽异常、等待期间不获取拒读刷新门、取消不泄漏锁、
///         旧宿主崩溃残留的证据规则表（Running/Free/Retiring/无记录）、回收失败与身份不符的保留态、后台后代
///         移交后自动回收、<c>DisposeAsync</c> 安全网、Running 落盘后的交付前取消（优先于期限到期），以及 capability
///         SID 跨租约稳定与 Free 后保留。
///     </para>
///     <para>
///         Offline validation of the bounded slot pool and lease finalization: cross-pool exclusivity, bounded waiting
///         and pool exhaustion, never acquiring the deny-read refresh gate while waiting, cancellation without leaking
///         locks, the evidence table for crashed-host leftovers (Running/Free/Retiring/no record), retained slots for
///         failed reclamation and identity mismatch, automatic reclamation after a background hand-off, the
///         <c>DisposeAsync</c> safety net, caller cancellation after the Running write but before lease delivery (which
///         wins over deadline expiry), and capability SID stability across leases including after <c>Free</c>.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
public class SandboxRuntimeTempSlotPoolTests
{
    private static readonly TimeSpan AcquireTimeout = TimeSpan.FromSeconds(20);

    [Test]
    public async Task Acquire_TwoPoolsShareTheSlotsAndNeverHandOutTheSameIndexTwice()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       first      = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        var       second     = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);

        await using var firstLease = await first.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        await using var secondLease = await second.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);

        Assert.That(firstLease.SlotIndex, Is.Not.EqualTo(secondLease.SlotIndex),
                    "two pools must never hand out the same slot index at the same time");
        Assert.That(firstLease.SlotIndex, Is.EqualTo(0), "the ascending scan must allocate the lowest free index");
        Assert.That(secondLease.SlotIndex, Is.EqualTo(1));
        Assert.That(firstLease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        Assert.That(Directory.Exists(firstLease.Slot.Directory), Is.True);
        Assert.That(Directory.Exists(firstLease.Slot.WritableDirectory), Is.True);

        var exhausted = await Assert.ThrowsAsync<SandboxRuntimeTempSlotPoolExhaustedException>(
            () => first.AcquireAsync(principals, TimeSpan.FromMilliseconds(250), CancellationToken.None));
        Assert.That(exhausted, Is.Not.Null);
        Assert.That(exhausted!.Capacity, Is.EqualTo(2));
        Assert.That(exhausted.InUseCount, Is.EqualTo(2));
        Assert.That(exhausted.RetainedCount, Is.Zero);
    }

    [Test]
    public async Task Acquire_WaitsThenThrowsExhaustedWithCapacityInUseAndRetainedCounts()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 3);

        var leases = new List<ISandboxRuntimeTempSlotLease>();
        try
        {
            for (var index = 0; index < 3; index++)
                leases.Add(await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None));
            Assert.That(leases.Select(lease => lease.SlotIndex), Is.EquivalentTo(new[] { 0, 1, 2 }));

            var startedAt = Stopwatch.GetTimestamp();
            var error = await Assert.ThrowsAsync<SandboxRuntimeTempSlotPoolExhaustedException>(
                () => pool.AcquireAsync(principals, TimeSpan.FromMilliseconds(400), CancellationToken.None));
            var waited = Stopwatch.GetElapsedTime(startedAt);

            Assert.That(error, Is.Not.Null);
            Assert.That(error!.Capacity, Is.EqualTo(3));
            Assert.That(error.InUseCount, Is.EqualTo(3), "every slot lock is held by a live lease");
            Assert.That(error.RetainedCount, Is.Zero);
            Assert.That(waited, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(350)),
                        "the pool must wait for the whole deadline instead of failing on the first scan");
            TestAssert.Contains("capacity 3", error.Message, StringComparison.Ordinal);
            TestAssert.Contains("in use 3", error.Message, StringComparison.Ordinal);
            TestAssert.Contains("retained 0", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var lease in leases) await lease.DisposeAsync();
        }
    }

    [Test]
    public void SlotPoolSources_AreStructurallyIndependentOfTheDenyReadRefreshGate()
    {
        // 结构性保证：槽位等待路径不依赖拒读刷新门。这里读取生产源码文本本身，而不是注入一个门替身——池从不
        // 接收该门，替身计数恒为 0，那种写法是恒真断言，证明不了任何事。
        var sourceRoot = FindProductionSourceDirectory();
        string[] fileNames =
        [
            "SandboxRuntimeTempSlotPool.cs",
            "SandboxRuntimeTempSlotLeaseStore.cs",
            "SandboxRuntimeTempSlotBackgroundTracker.cs",
            "SandboxRuntimeTempSlotInitializer.cs",
            "SandboxRuntimeTempSlot.cs"
        ];

        foreach (var fileName in fileNames)
        {
            var path = Path.Combine(sourceRoot, fileName);
            Assert.That(File.Exists(path), Is.True,
                        $"the production source must be present for the structural check: {path}");

            // 只扫描代码行：XML 文档注释里允许出现该类型名（说明"不依赖"），注释不是依赖证据。
            var code = string.Join('\n', File.ReadAllLines(path)
                                            .Where(line => !line.TrimStart().StartsWith("///", StringComparison.Ordinal)));
            Assert.That(code.Contains("DenyReadRefreshGate", StringComparison.Ordinal), Is.False,
                        $"{fileName} code must not reference the deny-read refresh gate type (slot waiting is ungated)");
        }
    }

    [Test]
    public async Task Acquire_CancellationDuringWaitDoesNotLeakTheSlotLock()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);

        var held = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
        {
            // 生产端原样传播取消（可能是 TaskCanceledException 子类），因此只要求是 OperationCanceledException。
            var error = await Assert.CatchAsync<OperationCanceledException>(
                () => pool.AcquireAsync(principals, TimeSpan.FromSeconds(10), cancellation.Token));
            Assert.That(error, Is.Not.Null);
            Assert.That(error, Is.Not.InstanceOf<SandboxRuntimeTempSlotPoolExhaustedException>(),
                        "caller cancellation must never be reported as pool exhaustion");
        }

        // 等待方取消不得连带释放持有者的锁：同一索引仍然只能由持有者的租约占用。
        using (var holderProbe = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 0, out var holderLockError))
            Assert.That(holderProbe, Is.Null,
                        $"cancelling the waiter must not release the holder's lock (Win32 error {holderLockError})");

        await held.DisposeAsync();
        Assert.That(held.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained),
                    "disposing without whole-tree exit evidence must retain the slot");
        var retainedRecord = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(retainedRecord.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained),
                    "the cancelled wait must not corrupt the holder's persisted lease state");

        // 取消没有泄漏锁：上一租约释放后，同一槽位锁必须立刻可以重新取得。
        using (var lockProbe = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 0, out var lockError))
            Assert.That(lockProbe, Is.Not.Null,
                        $"the cancelled wait must not leave the slot lock behind (Win32 error {lockError})");

        // 取消之后必须仍能再次成功 acquire：上一租约已保留，因此容量 2 的池给出索引 1 并进入 Running。
        var             afterCancellation = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        await using var retry = await afterCancellation.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        Assert.That(retry.SlotIndex, Is.EqualTo(1));
        Assert.That(retry.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
    }

    /// <summary>
    ///     <para>
    ///         回归：等待方的期限在槽位腾出之前到期时必须抛池耗尽且绝不返回租约；即使扫描恰好取得刚释放的槽位，
    ///         也要先安全回收再报告耗尽，使随后使用真实时钟的池仍能取得同一索引。
    ///     </para>
    ///     <para>
    ///         Regression: when the waiter's deadline expires before a slot is released it must throw pool exhaustion
    ///         and never return a lease; even when the scan happens to obtain the freshly released slot, that lease is
    ///         safely reclaimed before exhaustion is reported, so a later pool on the real clock can still acquire the
    ///         same index.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Acquire_ExhaustsTheWaitWhenTheDeadlineExpiresBeforeTheSlotIsReleased()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       holderPool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
        var       held       = await holderPool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        try
        {
            var clock      = new ManualTimeProvider();
            var waiterPool = new SandboxRuntimeTempSlotPool(
                home.Root, capacity: 1, pollInterval: TimeSpan.FromMilliseconds(10), timeProvider: clock);
            var waiter = waiterPool.AcquireAsync(principals, TimeSpan.FromSeconds(1), CancellationToken.None);

            // 同步点：等待方至少完成一轮扫描（每轮至少读取两次单调时间戳）；若真实预算先到期，等待方直接结束也满足前置条件。
            await WaitUntilAsync(() => clock.TimestampReads >= 3 || waiter.IsCompleted, TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(2));
            await held.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None);

            var exhausted = await Assert.ThrowsAsync<SandboxRuntimeTempSlotPoolExhaustedException>(
                async () => await waiter);
            Assert.That(exhausted, Is.Not.Null);
            Assert.That(exhausted!.Capacity, Is.EqualTo(1));

            // 等待方若短暂取得过期租约，必须已自行回收：真实时钟的新池用零超时仍能取得槽位 0。
            var             realClockPool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
            await using var reacquired = await realClockPool.AcquireAsync(
                principals, TimeSpan.Zero, CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(reacquired.SlotIndex, Is.Zero,
                            "an expired lease must be reclaimed instead of being returned or left retained");
                Assert.That(reacquired.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
            });
        }
        finally
        {
            await held.DisposeAsync();
        }
    }

    /// <summary>
    ///     <para>
    ///         零超时只允许一轮扫描：槽位被占用时必须立即抛池耗尽（计数为 in use 1），绝不等待轮询间隔；负值同样
    ///         按零处理。释放后同一池仍能用零超时再次取得槽位，证明锁与租约状态一致。
    ///     </para>
    ///     <para>
    ///         A zero timeout allows exactly one scan: with the slot occupied it must throw pool exhaustion immediately
    ///         (in use 1) and never wait for the poll interval; negatives are treated the same way. After release the
    ///         same pool can acquire the slot again with a zero timeout, proving the lock and lease state stayed
    ///         consistent.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Acquire_ZeroTimeoutScansExactlyOnceAndNeverWaitsForThePollInterval()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(
            home.Root, capacity: 1, pollInterval: TimeSpan.FromSeconds(5));
        var held = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        try
        {
            var startedAt   = Stopwatch.GetTimestamp();
            var zeroTimeout = await Assert.ThrowsAsync<SandboxRuntimeTempSlotPoolExhaustedException>(
                () => pool.AcquireAsync(principals, TimeSpan.Zero, CancellationToken.None));
            var elapsed = Stopwatch.GetElapsedTime(startedAt);

            Assert.Multiple(() =>
            {
                Assert.That(zeroTimeout, Is.Not.Null);
                Assert.That(zeroTimeout!.InUseCount, Is.EqualTo(1));
                Assert.That(zeroTimeout.RetainedCount, Is.Zero);
                Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(2)),
                            "a zero timeout must fail after one scan instead of waiting for the 5s poll interval");
            });

            var negativeTimeout = await Assert.ThrowsAsync<SandboxRuntimeTempSlotPoolExhaustedException>(
                () => pool.AcquireAsync(principals, TimeSpan.FromSeconds(-1), CancellationToken.None));
            Assert.That(negativeTimeout!.InUseCount, Is.EqualTo(1),
                        "a negative timeout must be normalized to a single zero-timeout scan");
        }
        finally
        {
            await held.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None);
        }

        await using var reacquired = await pool.AcquireAsync(principals, TimeSpan.Zero, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reacquired.SlotIndex, Is.Zero);
            Assert.That(reacquired.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        });
    }

    /// <summary>
    ///     <para>
    ///         回归：期限在扫描取得租约之后、返回调用方之前到期时，必须先按整树退出回收该租约并释放锁，再抛池
    ///         耗尽；调用方绝不能拿到过期租约，后续真实时钟的零超时获取仍必须成功取得同一槽位。
    ///     </para>
    ///     <para>
    ///         Regression: when the deadline expires after the scan obtained a lease but before it is handed to the
    ///         caller, the lease must first be reclaimed as a confirmed whole-tree exit and its lock released before
    ///         pool exhaustion is thrown; the caller must never receive the expired lease, and a later zero-timeout
    ///         acquire on the real clock must still obtain the same slot.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Acquire_ReclaimsALeaseObtainedAfterTheDeadlineExpired()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       clock      = new ScriptedElapsedTimeProvider();
        var       pool       = new SandboxRuntimeTempSlotPool(
            home.Root, capacity: 1, timeProvider: clock);

        var exhausted = await Assert.ThrowsAsync<SandboxRuntimeTempSlotPoolExhaustedException>(
            () => pool.AcquireAsync(principals, TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.That(exhausted, Is.Not.Null);
        Assert.That(exhausted!.Capacity, Is.EqualTo(1));
        Assert.That(clock.TimestampReads, Is.EqualTo(3),
                    "the scripted clock must be read once for the start, once before the scan, and once before hand-off");

        // 过期租约必须已按整树退出回收为 Free 并删除目录，而不是留成 Retained 或继续持锁。
        var reclaimed = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.Multiple(() =>
        {
            Assert.That(reclaimed.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free),
                        "an expired lease must be reclaimed instead of being returned or left retained");
            Assert.That(Directory.Exists(SandboxRuntimeTempSlotLayout.SlotDirectory(home.Root, 0)), Is.False,
                        "reclaiming the expired lease must remove the freshly initialized slot directory");
        });

        // 零超时获取不再等待；失败即说明过期租约仍被持有、处于 Retained 或记录不一致。
        var             realClockPool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
        await using var reacquired = await realClockPool.AcquireAsync(
            principals, TimeSpan.Zero, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reacquired.SlotIndex, Is.Zero);
            Assert.That(reacquired.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        });
    }

    /// <summary>
    ///     <para>
    ///         回归（问题 4）：Running 记录落盘之后、租约交付之前调用方取消时，池必须先按整树已退出回收尚未使用的
    ///         租约（释放锁并回到 Free），再抛取消异常；调用方绝不能拿到租约，也不能看到池耗尽。零超时路径只允许
    ///         一轮扫描，因此取消复查不得触发第二轮扫描或轮询。
    ///     </para>
    ///     <para>
    ///         Regression (issue 4): when the caller cancels after the Running record is persisted but before the lease
    ///         is delivered, the pool must first retire the unused lease as a confirmed whole-tree exit (releasing the
    ///         lock and returning the slot to Free) and then throw the cancellation; the caller must never receive the
    ///         lease or see pool exhaustion. A zero timeout allows one scan only, so the cancellation re-check must not
    ///         start a second scan or poll.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Acquire_CallerCancellationAfterRunningPersistenceRetiresTheUndeliveredLease()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       clock      = new ManualTimeProvider();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, timeProvider: clock);

        using var cancellation = new CancellationTokenSource();
        var       hookSlotIndex = -1;
        pool.AfterRunningPersistedForTest = slotIndex =>
        {
            hookSlotIndex = slotIndex;
            cancellation.Cancel();
        };

        ISandboxRuntimeTempSlotLease? delivered = null;
        Exception?                   error     = null;
        try
        {
            delivered = await pool.AcquireAsync(principals, TimeSpan.Zero, cancellation.Token);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        Assert.Multiple(() =>
        {
            Assert.That(hookSlotIndex, Is.Zero, "the test seam must fire for the slot being acquired");
            Assert.That(delivered, Is.Null, "a caller-cancelled acquire must never deliver a lease");
            Assert.That(error, Is.InstanceOf<OperationCanceledException>(),
                        "caller cancellation must propagate as OperationCanceledException");
            Assert.That(error, Is.Not.InstanceOf<SandboxRuntimeTempSlotPoolExhaustedException>(),
                        "caller cancellation must never be reported as pool exhaustion");
            Assert.That(clock.TimestampReads, Is.EqualTo(1),
                        "the zero-timeout cancellation path must not start a second scan");
        });

        // 尚未使用的租约必须已按整树退出回收：记录回到 Free、目录删除、锁空闲。
        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.Multiple(() =>
        {
            Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free),
                        "the undelivered lease must be reclaimed before the cancellation propagates");
            Assert.That(Directory.Exists(SandboxRuntimeTempSlotLayout.SlotDirectory(home.Root, 0)), Is.False,
                        "reclaiming the undelivered lease must remove the freshly initialized slot directory");
        });
        using (var lockProbe = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 0, out var lockError))
            Assert.That(lockProbe, Is.Not.Null,
                        $"the cancelled acquire must release the slot lock (Win32 error {lockError})");

        // 槽位可重新分配：同一索引在全新池上以零超时重新进入 Running。
        var             freshPool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
        await using var reacquired = await freshPool.AcquireAsync(
            principals, TimeSpan.Zero, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reacquired.SlotIndex, Is.Zero);
            Assert.That(reacquired.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        });
    }

    /// <summary>
    ///     <para>
    ///         回归（问题 4）：调用方取消与期限到期“同时”发生时取消必须优先。脚本时钟让扫描后的期限检查必定报告已
    ///         超期；交付前复查先看到调用方取消，因此必须抛取消异常，绝不折算成池耗尽，也不执行期限检查。
    ///     </para>
    ///     <para>
    ///         Regression (issue 4): caller cancellation must win when it coincides with deadline expiry. The scripted
    ///         clock makes the post-scan deadline check report the timeout as elapsed; the pre-delivery re-check sees
    ///         the caller cancellation first, so the acquire must throw the cancellation — never pool exhaustion — and
    ///         must not run the deadline check.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Acquire_CallerCancellationWinsWhenTheDeadlineExpiresAtTheSameTime()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        // 脚本时钟：起点与轮前检查为 0，之后报告 1 天，远超 10 秒期限；真实 CancelAfter 仍有 10 秒余量，测试不靠墙钟竞速。
        var clock = new ScriptedElapsedTimeProvider(TimeSpan.FromDays(1));
        var pool  = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, timeProvider: clock);

        using var cancellation = new CancellationTokenSource();
        pool.AfterRunningPersistedForTest = _ => cancellation.Cancel();

        ISandboxRuntimeTempSlotLease? delivered = null;
        Exception?                   error     = null;
        try
        {
            delivered = await pool.AcquireAsync(principals, TimeSpan.FromSeconds(10), cancellation.Token);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        Assert.Multiple(() =>
        {
            Assert.That(delivered, Is.Null, "a caller-cancelled acquire must never deliver a lease");
            Assert.That(error, Is.InstanceOf<OperationCanceledException>(),
                        "caller cancellation must win over the expired deadline");
            Assert.That(error, Is.Not.InstanceOf<SandboxRuntimeTempSlotPoolExhaustedException>(),
                        "a coincident caller cancellation must never be converted into pool exhaustion");
            Assert.That(clock.TimestampReads, Is.EqualTo(2),
                        "the cancellation re-check must precede the post-scan deadline check");
        });

        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free),
                    "the undelivered lease must be reclaimed before the cancellation propagates");
    }

    /// <summary>
    ///     <para>
    ///         容量 1 且槽位空闲时，零超时的单轮扫描必须立即返回租约，而不是把"已用时间大于零"误判为超期。
    ///     </para>
    ///     <para>
    ///         With capacity 1 and a free slot, the single zero-timeout scan must return a lease immediately instead
    ///         of misreading "elapsed time greater than zero" as an expired deadline.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Acquire_ZeroTimeoutReturnsALeaseWhenASlotIsFree()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(
            home.Root, capacity: 1, pollInterval: TimeSpan.FromSeconds(5));

        var             startedAt = Stopwatch.GetTimestamp();
        await using var lease     = await pool.AcquireAsync(principals, TimeSpan.Zero, CancellationToken.None);
        var             elapsed   = Stopwatch.GetElapsedTime(startedAt);

        Assert.Multiple(() =>
        {
            Assert.That(lease.SlotIndex, Is.Zero);
            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
            Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(2)),
                        "a free slot must be returned by the single zero-timeout scan instead of waiting");
        });
    }

    [Test]
    public async Task Acquire_RetainsTheSlotOfACrashedOwnerAndKeepsOtherSlotsUsable()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 3);

        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(
                slotIndex: 0, SandboxRuntimeTempSlotState.Running,
                owner: SandboxRuntimeTempSlotPoolTestSupport.ExitedOwnerIdentity()));

        await using var lease = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        Assert.That(lease.SlotIndex, Is.EqualTo(1), "the crashed slot must be skipped, not reused");

        var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(retained.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Valid));
        Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        TestAssert.Contains("previous owner exited without process-tree exit evidence",
                            retained.Record!.RetainedReason, StringComparison.Ordinal);
    }

    [Test]
    public async Task Acquire_RetainsTheSlotWhenTheLeaseClaimsUseButTheLockIsFree()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);

        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        // 未确认退出（无 PID 的 owner）但槽位锁空闲：租约声称在用，按证据规则必须保留。
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0, SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.BackgroundOccupied));

        await using var lease = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        Assert.That(lease.SlotIndex, Is.EqualTo(1));

        var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        TestAssert.Contains("lease says in use but the slot lock is free", retained.Record!.RetainedReason,
                            StringComparison.Ordinal);
    }

    [Test]
    public async Task Retire_RetainsTheSlotWhenReclamationReportsLeftovers()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        var       pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
        var       lease = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        var readOnly = Path.Combine(lease.Slot.WritableDirectory, "read-only.txt");
        try
        {
            File.WriteAllText(readOnly, "kept");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);

            await lease.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None);

            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained),
                        "a slot whose directory could not be reclaimed must never be reported as free");
            Assert.That(Directory.Exists(lease.Slot.Directory), Is.True);
            var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            TestAssert.Contains("not fully reclaimed", retained.Record!.RetainedReason, StringComparison.Ordinal);
        }
        finally
        {
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
            await lease.DisposeAsync();
        }
    }

    [Test]
    public async Task Retire_RetainsAndRethrowsWhenTheSlotDirectoryIdentityWasReplaced()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home  = new TestTempDir();
        var       pool  = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
        var       lease = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        await using (lease)
        {
            // 篡改：用同名的全新目录替换槽位根，回收器必须在身份比对处 fail-closed。
            Directory.Delete(lease.Slot.Directory, recursive: true);
            Directory.CreateDirectory(lease.Slot.Directory);

            await Assert.ThrowsAsync<SandboxRuntimeTempSlotException>(
                () => lease.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None));

            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            TestAssert.Contains("reclamation failed", retained.Record!.RetainedReason, StringComparison.Ordinal);
        }
    }

    [Test]
    public async Task Acquire_AppliesTheEvidenceTableToRetiringFreeAndRecordlessLeftovers()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Retiring + 目录缺失 → 可用（把剩余遗留视为已回收并重捕获身份）。
        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
                home, 0, SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Retiring));
            var       pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
            await using var lease = await pool.AcquireAsync(
                SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
            Assert.That(lease.SlotIndex, Is.Zero);
            var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        }

        // Retiring + 目录存在 → 保留。
        using (var home = new TestTempDir())
        {
            var slot = SandboxRuntimeTempSlotTestSupport.Initialize(home, 0);
            // 预置租约记录前必须先按池相同的容器准备路径建好 metadata（生产端 WriteAsync 保持 fail-closed）。
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
                home, 0, SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Retiring));
            await AssertRetainedAsync(home, "retirement never completed");
            Assert.That(Directory.Exists(slot.Directory), Is.True, "a retained slot directory must stay untouched");
        }

        // Free + 目录存在 → 保留。
        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotTestSupport.Initialize(home, 0);
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
                home, 0, SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Free));
            await AssertRetainedAsync(home, "free lease but the slot directory still exists");
        }

        // 无记录 + 目录存在 → 保留。
        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotTestSupport.Initialize(home, 0);
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await AssertRetainedAsync(home, "slot directory exists without a lease record");
        }
    }

    [Test]
    public async Task Acquire_ReusesThePersistedCapabilitySidForAnInitializingSlotWithoutDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);

        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(
                0, SandboxRuntimeTempSlotState.Initializing,
                SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid));

        await using var lease = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);

        Assert.That(lease.SlotIndex, Is.Zero);
        Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        Assert.That(lease.CapabilitySid.Value, Is.EqualTo(SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid),
                    "an Initializing record's persisted capability SID must be reused instead of regenerated");
        Assert.That(Directory.Exists(lease.Slot.WritableDirectory), Is.True);
        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        Assert.That(record.Record!.CapabilitySid, Is.EqualTo(SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid));
    }

    [Test]
    public async Task Acquire_RevalidatesAndReusesAnInitializingSlotThatAlreadyExists()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       capability = SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid;
        var       existing   = SandboxRuntimeTempSlotTestSupport.Initialize(home, 0, capability);
        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Initializing, capability));

        var pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
        await using var lease = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);

        Assert.That(lease.SlotIndex, Is.Zero,
                    "an Initializing slot with an existing directory must be re-validated and reused, never skipped");
        Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        Assert.That(lease.CapabilitySid.Value, Is.EqualTo(capability));
        Assert.That(lease.Slot.Directory.TrimEnd(Path.DirectorySeparatorChar),
                    Is.EqualTo(existing.Directory.TrimEnd(Path.DirectorySeparatorChar)),
                    "the reused slot must be the directory that already exists on disk");
        Assert.That(Directory.Exists(lease.Slot.Directory), Is.True);
        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
    }

    [Test]
    public async Task Acquire_RetainsAnInitializingSlotWhoseRecordedIdentityNoLongerMatches()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       capability = SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid;
        var       existing   = SandboxRuntimeTempSlotTestSupport.Initialize(home, 0, capability);
        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);

        // 记录里的目录身份与磁盘上的真实身份不一致：复用必须被拒绝，绝不能把被替换的目录当成同一槽位。
        var wrongRoot = new SandboxRuntimeTempSlotIdentity(existing.Directory, 1UL, new UInt128(2, 3));
        var wrongWritable = new SandboxRuntimeTempSlotIdentity(existing.WritableDirectory, 1UL, new UInt128(4, 5));
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(
                0, SandboxRuntimeTempSlotState.Initializing, capability, wrongRoot, wrongWritable));

        var pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        await using var lease = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);

        Assert.That(lease.SlotIndex, Is.EqualTo(1), "a slot whose recorded identity no longer matches must be skipped");
        var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        TestAssert.Contains("identity no longer matches the lease record", retained.Record!.RetainedReason,
                            StringComparison.Ordinal);
        Assert.That(Directory.Exists(existing.Directory), Is.True, "a retained slot directory must stay untouched");
    }

    [Test]
    public async Task Acquire_RetainsAnInitializingSlotThatFailsContractReValidation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       capability = SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid;
        var       existing   = SandboxRuntimeTempSlotTestSupport.Initialize(home, 0, capability);
        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Initializing, capability));

        // 篡改：移除可写目录上共享沙箱组的 allow ACE，契约重校验必须拒绝复用。
        SandboxRuntimeTempSlotTestSupport.RemoveAllowRules(
            existing.WritableDirectory, SandboxRuntimeTempSlotTestSupport.SandboxSharedSid);

        var pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        await using var lease = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);

        Assert.That(lease.SlotIndex, Is.EqualTo(1), "a slot that fails re-validation must be skipped, not reused");
        var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        TestAssert.Contains("failed contract re-validation", retained.Record!.RetainedReason, StringComparison.Ordinal);
        Assert.That(Directory.Exists(existing.Directory), Is.True);
    }

    [Test]
    public async Task HandOff_AfterRetirementCompleted_IsRejectedWithoutRewritingTheFreedSlot()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
        var       lease      = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        using var job        = SandboxProcessTreeJob.Create();

        await lease.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None);
        Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));

        // 覆盖"终结者已先赢"这一分支。真正的互斥/并发收敛由租约的 _transitionGate 结构保证（见下一个用例），
        // 本用例只锁定当终结已完成时移交必须被拒绝，且磁盘记录绝不能被写回 BackgroundOccupied。
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => lease.HandOffToBackgroundAsync(job, CancellationToken.None));

        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free),
                    "a rejected hand-off must never roll the reclaimed slot back to background-occupied");
        Assert.That(Directory.Exists(lease.Slot.Directory), Is.False);
    }

    [Test]
    public async Task HandOff_AndRetirementReleasedTogetherConvergeWithoutRewritingTheFreedSlot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();

        // 真并发：两条路径同时放行（20 轮），任何一轮都不允许把已回收的槽位写回 BackgroundOccupied，并且锁最终
        // 必须可被重新取得。互斥本身由 _transitionGate 提供，这里验证的是"无论谁先赢都收敛"。
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var home    = new TestTempDir();
            var       tracker = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(5));
            var       pool    = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
            var       lease   = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
            var       job     = SandboxProcessTreeJob.Create();

            using var start = new ManualResetEventSlim(false);
            var handOff = Task.Run(async () =>
            {
                start.Wait();
                try
                {
                    await lease.HandOffToBackgroundAsync(job, CancellationToken.None);
                    return (Exception?)null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            });
            var retire = Task.Run(async () =>
            {
                start.Wait();
                try
                {
                    await lease.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None);
                    return (Exception?)null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            });

            start.Set();
            var handOffError = await handOff;
            var retireError  = await retire;
            try
            {
                await tracker.DrainAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            catch (TimeoutException)
            {
                // 清理尽力而为：入口若已按保留态收尾，下面的一致性断言仍会给出结论。
            }

            Assert.That(handOffError is null or InvalidOperationException,
                        $"attempt {attempt}: a hand-off may only fail as already-finalized, got {handOffError}");
            Assert.That(retireError, Is.Null, $"attempt {attempt}: retirement must not fail here: {retireError}");

            var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(record.State == SandboxRuntimeTempSlotState.Free ||
                        record.State == SandboxRuntimeTempSlotState.Retained, Is.True,
                        $"attempt {attempt}: the final state must be Free or Retained, was '{record.Record?.State}'");
            Assert.That(record.State, Is.Not.EqualTo(SandboxRuntimeTempSlotState.BackgroundOccupied),
                        $"attempt {attempt}: a reclaimed slot must never be rewritten as background-occupied");

            using var lockProbe = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 0, out var lockError);
            Assert.That(lockProbe, Is.Not.Null,
                        $"attempt {attempt}: the slot lock must be released in the end (Win32 error {lockError})");

            job.Dispose();
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
        }
    }

    [Test]
    public async Task HandOff_KeepsTheSlotOccupiedUntilTheBackgroundDescendantExits()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       tracker    = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(50));
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
        var       lease      = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        using var job        = SandboxProcessTreeJob.Create();
        using var child      = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
            SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("bg"), seconds: 30);
        var handedOff = false;
        try
        {
            Assert.That(job.TryAssign(child.SafeHandle), Is.True);
            await lease.HandOffToBackgroundAsync(job, CancellationToken.None);
            handedOff = true;

            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.BackgroundOccupied));
            var background = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(background.State, Is.EqualTo(SandboxRuntimeTempSlotState.BackgroundOccupied));

            // 后台后代仍在运行：整树未退出，槽位继续被占用（另一池在此期限内拿不到任何槽位）。
            var exhausted = await Assert.ThrowsAsync<SandboxRuntimeTempSlotPoolExhaustedException>(
                () => new SandboxRuntimeTempSlotPool(home.Root, capacity: 1)
                          .AcquireAsync(principals, TimeSpan.FromMilliseconds(250), CancellationToken.None));
            Assert.That(exhausted, Is.Not.Null);
            Assert.That(exhausted!.InUseCount, Is.EqualTo(1));

            child.Kill();
            Assert.That(child.WaitForExit(15_000), Is.True);
            await tracker.DrainAsync(TimeSpan.FromSeconds(20), CancellationToken.None);

            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
            Assert.That(Directory.Exists(lease.Slot.Directory), Is.False, "the reclaimed slot directory must be gone");
            var freed = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(freed.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
            Assert.That(freed.Record!.CapabilitySid, Is.EqualTo(lease.CapabilitySid.Value),
                        "the capability SID must survive reclamation");

            await using var again = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
            Assert.That(again.SlotIndex, Is.Zero);
        }
        finally
        {
            TryKill(child);
            if (handedOff)
                try
                {
                    await tracker.DrainAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
                {
                    // 清理尽力而为：残留由报告说明。
                }
            else await lease.DisposeAsync();
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
        }
    }

    [Test]
    public async Task Dispose_WithoutRetirementRetainsTheSlotAsASafetyNet()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        var       lease      = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);

        await lease.DisposeAsync();
        await lease.DisposeAsync(); // 幂等

        Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        TestAssert.Contains("without whole-tree exit evidence", retained.Record!.RetainedReason,
                            StringComparison.Ordinal);

        await using var next = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        Assert.That(next.SlotIndex, Is.EqualTo(1), "a retained slot must never be silently reused");
    }

    [Test]
    public async Task ReleaseLocalHandlesAfterHandoff_IsIdempotentAndDoesNotWriteTheLeaseState()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home    = new TestTempDir();
        var       tracker = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(25));
        var       pool    = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
        var       lease   = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        var job   = SandboxProcessTreeJob.Create();
        using var child = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
            SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("rl"), seconds: 60);
        try
        {
            Assert.That(job.TryAssign(child.SafeHandle), Is.True);
            await lease.HandOffToBackgroundAsync(job, CancellationToken.None);
            var before = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);

            await lease.ReleaseLocalHandlesAfterHandoffAsync();
            await lease.ReleaseLocalHandlesAfterHandoffAsync();
            await lease.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None);
            await lease.DisposeAsync();

            var after = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.Multiple(() =>
            {
                Assert.That(after.State, Is.EqualTo(SandboxRuntimeTempSlotState.BackgroundOccupied),
                            "releasing local handles must never rewrite the persisted lease state");
                Assert.That(after.Record?.RetainedReason, Is.EqualTo(before.Record?.RetainedReason));
                Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.BackgroundOccupied));
                Assert.That(Directory.Exists(lease.Slot.Directory), Is.True,
                            "the continuation process owns directory reclamation after a committed hand-off");
            });

            using (var lockProbe = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 0, out var lockError))
                Assert.That(lockProbe, Is.Not.Null,
                            $"the host's local lock copy must be released (Win32 error {lockError})");

            // 录制式租约同样收敛为一次有效调用，供交接计数类测试断言。
            var fake = new FakeRuntimeTempSlotLease(lease.SlotIndex, lease.Slot, lease.CapabilitySid);
            await fake.ReleaseLocalHandlesAfterHandoffAsync();
            await fake.ReleaseLocalHandlesAfterHandoffAsync();
            Assert.That(fake.LocalHandleReleaseCalls, Is.EqualTo(1));
            Assert.That(fake.RetireCalls, Is.Zero);
        }
        finally
        {
            TryKill(child);
            try { job.Dispose(); }
            catch (System.ComponentModel.Win32Exception) { }
            try
            {
                await tracker.DrainAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // 清理尽力而为：本用例已断言磁盘状态不被改写。
            }

            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
        }
    }

    [Test]
    public async Task Acquire_RetainsTheSlotForCorruptAndUnknownSchemaLeaseRecords()
    {
        if (!OperatingSystem.IsWindows()) return;
        var principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();

        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await File.WriteAllTextAsync(SandboxRuntimeTempSlotLayout.LeasePath(home.Root, 0), "{not json");
            var       pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
            await using var lease = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
            Assert.That(lease.SlotIndex, Is.EqualTo(1));
            var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            TestAssert.Contains("unusable", retained.Record!.RetainedReason, StringComparison.Ordinal);
        }

        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
                home, 0,
                SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Free) with
                {
                    SchemaVersion = 99
                });
            var       pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
            await using var lease = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
            Assert.That(lease.SlotIndex, Is.EqualTo(1));
            var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            TestAssert.Contains("unknown lease record schema version 99", retained.Record!.RetainedReason,
                                StringComparison.Ordinal);
        }
    }

    [Test]
    public async Task Acquire_KeepsTheCapabilitySidStableAcrossLeasesAndSlots()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);

        var first = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        var firstSid = first.CapabilitySid.Value;
        await first.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None);
        Assert.That(first.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
        var freed = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(freed.Record!.CapabilitySid, Is.EqualTo(firstSid), "Free must preserve the capability SID");

        await using var second = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        Assert.That(second.SlotIndex, Is.Zero);
        Assert.That(second.CapabilitySid.Value, Is.EqualTo(firstSid),
                    "the same slot must reuse its persisted capability SID");

        await using var other = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);
        Assert.That(other.SlotIndex, Is.EqualTo(1));
        Assert.That(other.CapabilitySid.Value, Is.Not.EqualTo(firstSid),
                    "different slots must use different capability SIDs");
    }

    /// <summary>
    ///     <para>
    ///         回归：某个槽位的保留态写回失败只影响它自己。把槽位 0 的租约路径占成目录，使读取判定为损坏、原子替换
    ///         必然失败；扫描必须继续并在槽位 1 上成功分配，槽位 0 仍不可用且以“保留”而不是“在用”计数，失败的
    ///         写入绝不表现为成功持久化。
    ///     </para>
    ///     <para>
    ///         Regression: one slot's retained writeback failure stays confined to that slot. Occupying slot 0's lease
    ///         path with a directory forces a corrupt read and a failing atomic replace; the scan must continue and
    ///         allocate slot 1, while slot 0 stays unusable and counts as retained rather than in use, and the failed
    ///         write never looks like a successful persistence.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Acquire_ConfinesARetainedWritebackFailureToTheAffectedSlotAndKeepsScanning()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       principals = SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals();
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);

        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        var blockedLeasePath = SandboxRuntimeTempSlotLayout.LeasePath(home.Root, 0);
        Directory.CreateDirectory(blockedLeasePath);

        await using var lease = await pool.AcquireAsync(principals, AcquireTimeout, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lease.SlotIndex, Is.EqualTo(1),
                        "a per-slot retained writeback failure must not abort the scan");
            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
            Assert.That(Directory.Exists(blockedLeasePath), Is.True,
                        "the blocked lease path must still be the directory the test created");
            Assert.That(File.Exists(blockedLeasePath), Is.False,
                        "a failed retained write must never be reported as a successful persistence");
        });

        // 槽位 0 仍不可用且以“保留”计数：槽位 1 的锁被持有时，另一池只能报 in use 1 / retained 1。
        // 用脚本时钟把“完整扫描后的 waited”直接推到 11s，期限耗尽发生在扫描完成之后，不依赖墙钟负载；
        // 10s 期限与 30s 轮询只为避免真实等待，实际不会走到轮询等待。
        var clock = new ScriptedElapsedTimeProvider(TimeSpan.FromSeconds(11));
        var exhausted = await Assert.ThrowsAsync<SandboxRuntimeTempSlotPoolExhaustedException>(
            () => new SandboxRuntimeTempSlotPool(
                      home.Root, capacity: 2, pollInterval: TimeSpan.FromSeconds(30), timeProvider: clock)
                      .AcquireAsync(principals, TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(exhausted, Is.Not.Null);
            Assert.That(exhausted!.InUseCount, Is.EqualTo(1));
            Assert.That(exhausted.RetainedCount, Is.EqualTo(1),
                        "the slot whose retained record could not be written still counts as retained");
            Assert.That(clock.TimestampReads, Is.EqualTo(3),
                        "the scripted clock must be read once for the start, once before the scan, and once after the scan");
        });
    }

    /// <summary>
    ///     <para>
    ///         与单槽位写回失败相反：元数据目录缺失这类共享根故障绝不能被当成“本槽位保留”吞掉，必须原样上抛。
    ///         直接驱动私有的单槽位保留写入助手（端到端造出“容器已准备好但元数据目录随即消失”需要竞态窗口）。
    ///     </para>
    ///     <para>
    ///         The opposite of a per-slot writeback failure: a shared-root failure such as a missing metadata directory
    ///         must never be swallowed as "this slot is retained" and has to propagate. This drives the private
    ///         per-slot retained write helper directly (an end-to-end "the container was prepared and the metadata
    ///         directory then vanished" setup needs a race window).
    ///     </para>
    /// </summary>
    [Test]
    public async Task TryPersistRetained_PropagatesASharedRootFailureInsteadOfConfiningIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        var       pool = new SandboxRuntimeTempSlotPool(home.Root);

        // 不创建 runtime-tmp-v2\metadata：保留态写入遇到的是共享根缺失，必须上抛而不是按单槽位保留处理。
        var method = typeof(SandboxRuntimeTempSlotPool).GetMethod(
            "TryPersistRetainedAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null, "the per-slot retained-write helper must exist");
        var invocation = method!.Invoke(
            pool, [0, SandboxRuntimeTempSlotLeaseReadResult.Missing, "synthetic retention", CancellationToken.None])
            as Task<bool>;
        Assert.That(invocation, Is.Not.Null);

        var error = await Assert.ThrowsAsync<DirectoryNotFoundException>(async () => await invocation!);
        Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(error!), Is.True,
                    "a missing metadata directory must classify as a shared-root failure instead of a per-slot one");
    }

    /// <summary>
    ///     <para>
    ///         回归（问题 3）：卷级 Win32 错误被藏在通用 <see cref="IOException" />（自身 HResult 为 <c>COR_E_IO</c>）里时，
    ///         分类器仍必须识别为共享存储根故障，而不是让池把整卷不可用当成单槽位保留后误报池耗尽。
    ///     </para>
    ///     <para>
    ///         Regression (issue 3): a volume-level Win32 error hidden inside a generic <see cref="IOException" /> whose
    ///         own HResult is <c>COR_E_IO</c> must still classify as a shared-storage-root failure, instead of the pool
    ///         confining a whole-volume failure to one slot and eventually misreporting pool exhaustion.
    ///     </para>
    /// </summary>
    [TestCase(19)]
    [TestCase(21)]
    [TestCase(39)]
    [TestCase(112)]
    [TestCase(1167)]
    public void IsSharedStorageRootFailure_DetectsVolumeErrorsHiddenBehindAGenericIOWrapper(int win32Error)
    {
        var wrapped = new IOException("synthetic atomic replace failure", new Win32Exception(win32Error));

        Assert.That(wrapped.HResult, Is.EqualTo(unchecked((int)0x80131620)),
                    "the regression scenario must be the generic COR_E_IO wrapper that used to hide the volume error");
        Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(wrapped), Is.True);
    }

    /// <summary>
    ///     <para>
    ///         反例：纯 <see cref="IOException" />、access denied、共享冲突与锁冲突都不是卷级故障，必须继续按单槽位
    ///         保留处理，否则既有的"写回失败只影响本槽位"契约会被破坏。
    ///     </para>
    ///     <para>
    ///         Counterexamples: a plain <see cref="IOException" />, access denied, and sharing or lock conflicts are not
    ///         volume-level failures and must stay per-slot, or the existing "a writeback failure only affects this slot"
    ///         contract breaks.
    ///     </para>
    /// </summary>
    [Test]
    public void IsSharedStorageRootFailure_IgnoresPlainIoFailuresAndPerSlotConflicts()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(new IOException("plain")), Is.False,
                        "a plain IOException carries no volume-level evidence");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new IOException("access denied", new Win32Exception(5))), Is.False,
                        "ERROR_ACCESS_DENIED stays a per-slot denial");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new IOException("sharing violation", new Win32Exception(32))), Is.False,
                        "ERROR_SHARING_VIOLATION stays a per-slot transient conflict");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new IOException("lock violation", new Win32Exception(33))), Is.False,
                        "ERROR_LOCK_VIOLATION stays a per-slot transient conflict");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(new UnauthorizedAccessException()),
                        Is.False, "the access-denied HResult is not a volume failure");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new SandboxRuntimeTempSlotStorageIOException("storage denial", 5)), Is.False,
                        "a storage wrapper without a volume-level code is still per slot");
        });
    }

    /// <summary>
    ///     <para>
    ///         多层包装：分类器沿 inner 链找到 <see cref="SandboxRuntimeTempSlotStorageIOException" />，且新异常类型已把
    ///         Win32 facility 写回 <see cref="Exception.HResult" /> 并保留 <c>Win32Error</c>。
    ///     </para>
    ///     <para>
    ///         Multi-level wrapping: the classifier finds the
    ///         <see cref="SandboxRuntimeTempSlotStorageIOException" /> along the inner chain, and the new exception type
    ///         keeps the Win32 facility on <see cref="Exception.HResult" /> plus the <c>Win32Error</c> value.
    ///     </para>
    /// </summary>
    [Test]
    public void IsSharedStorageRootFailure_WalksNestedWrappersAndPreservesTheWin32FacilityHResult()
    {
        var storage = new SandboxRuntimeTempSlotStorageIOException(
            "synthetic full disk", 112, new IOException("the volume is full"));
        var outer = new IOException("synthetic outer wrapper", storage);

        Assert.Multiple(() =>
        {
            Assert.That(storage.Win32Error, Is.EqualTo(112));
            Assert.That(storage.HResult, Is.EqualTo(unchecked((int)0x80070070)),
                        "the wrapper must encode the Win32 error in the standard facility form");
            Assert.That(storage.HResult & unchecked((int)0xFFFF_0000), Is.EqualTo(unchecked((int)0x8007_0000)));
            Assert.That(SandboxRuntimeTempSlotStorageIOException.DeriveWin32Error(storage), Is.EqualTo(112));
            Assert.That(SandboxRuntimeTempSlotStorageIOException.DeriveWin32Error(outer), Is.EqualTo(112),
                        "the Win32 code must be derivable through the wrapper chain");
            Assert.That(SandboxRuntimeTempSlotStorageIOException.DeriveWin32Error(
                            new IOException("wrapped", new Win32Exception(19))), Is.EqualTo(19));
            Assert.That(SandboxRuntimeTempSlotStorageIOException.DeriveWin32Error(new IOException("plain")), Is.Null,
                        "COR_E_IO must never be mistaken for a Win32 code");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(outer), Is.True,
                        "the classifier must traverse nested wrappers instead of looking only at the outer HResult");
        });
    }

    /// <summary>
    ///     <para>
    ///         直接以 Win32 facility 形态的 HResult 构造异常（不借助新包装类型），验证分类器只读取 <c>0x8007</c>
    ///         高 16 位下的低 16 位错误码。
    ///     </para>
    ///     <para>
    ///         Builds exceptions whose HResult alone carries the Win32 facility (without the new wrapper type), proving
    ///         the classifier only reads the low 16 bits when the high 16 bits are <c>0x8007</c>.
    ///     </para>
    /// </summary>
    [Test]
    public void IsSharedStorageRootFailure_ReadsOnlyTheWin32FacilityHResult()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new SyntheticHResultException(unchecked((int)0x80070070))), Is.True);
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new SyntheticHResultException(unchecked((int)0x80070005))), Is.False,
                        "access denied in the Win32 facility is still a per-slot conflict");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new SyntheticHResultException(unchecked((int)0x80131620))), Is.False,
                        "COR_E_IO must never be read as a Win32 error code");
        });
    }

    /// <summary>
    ///     <para>被包装的目录缺失同样属于共享根故障，分类器不得只看外层异常类型。</para>
    ///     <para>
    ///         A wrapped missing directory is a shared-root failure too; the classifier must not look only at the outer
    ///         exception type.
    ///     </para>
    /// </summary>
    [Test]
    public void IsSharedStorageRootFailure_DetectsAWrappedMissingDirectory()
    {
        Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                        new IOException("synthetic lock open failure", new DirectoryNotFoundException("missing"))),
                    Is.True);
    }

    /// <summary>
    ///     <para>
    ///         生产包装形态：<see cref="SandboxRuntimeTempSlotStorageIOException" /> 携带
    ///         <c>ERROR_PATH_NOT_FOUND (3)</c>（HResult 形如 <c>0x80070003</c>）时属于共享根故障，即使再被
    ///         <see cref="IOException" /> 包一层；仅 HResult 承载错误码 3 的形态同样识别。错误码 2 仍表示单个租约
    ///         文件缺失，5/32/33 仍是单槽位拒绝或瞬态冲突。
    ///     </para>
    ///     <para>
    ///         Production wrapping: a <see cref="SandboxRuntimeTempSlotStorageIOException" /> carrying
    ///         <c>ERROR_PATH_NOT_FOUND (3)</c> (HResult shaped like <c>0x80070003</c>) is a shared-root failure even
    ///         when wrapped in another <see cref="IOException" />, and an exception whose HResult alone carries code 3
    ///         is recognized as well. Code 2 still means one missing lease file, while 5/32/33 remain per-slot denials
    ///         or transient conflicts.
    ///     </para>
    /// </summary>
    [Test]
    public void IsSharedStorageRootFailure_TreatsPathNotFoundAsASharedRootFailure()
    {
        var storage = new SandboxRuntimeTempSlotStorageIOException(
            "synthetic metadata parent path vanished", 3, new Win32Exception(3));
        var outer = new IOException("synthetic outer wrapper", storage);

        Assert.Multiple(() =>
        {
            Assert.That(storage.Win32Error, Is.EqualTo(3));
            Assert.That(storage.HResult, Is.EqualTo(unchecked((int)0x80070003)));
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(new Win32Exception(3)), Is.True,
                        "a native ERROR_PATH_NOT_FOUND is a shared-root failure");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new IOException("synthetic generic wrapper", new Win32Exception(3))), Is.True,
                        "a generic IOException must not hide the native path-not-found code");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(storage), Is.True,
                        "the production storage wrapper must be recognized by its Win32Error");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(outer), Is.True,
                        "another IOException layer must not hide the path-not-found code");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new SyntheticHResultException(unchecked((int)0x80070003))), Is.True,
                        "an HResult-only path-not-found shape must be recognized");
        });

        Assert.Multiple(() =>
        {
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new SandboxRuntimeTempSlotStorageIOException("missing lease file", 2)), Is.False,
                        "ERROR_FILE_NOT_FOUND remains per-slot/no-record semantics");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(new Win32Exception(2)), Is.False,
                        "a native file-not-found is not a vanished parent path");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(
                            new SyntheticHResultException(unchecked((int)0x80070002))), Is.False,
                        "a file-not-found HResult must not be widened into a shared-root failure");
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(new Win32Exception(5)), Is.False);
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(new Win32Exception(32)), Is.False);
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(new Win32Exception(33)), Is.False);
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(new IOException("plain")), Is.False);
            Assert.That(SandboxRuntimeTempSlotPool.IsSharedStorageRootFailure(new UnauthorizedAccessException()),
                        Is.False);
        });
    }

    /// <summary>
    ///     <para>只承载指定 HResult 的测试异常，用于单独验证分类器的 facility 判定。</para>
    ///     <para>
    ///         A test exception that only carries the given HResult, used to exercise the classifier's facility rule in
    ///         isolation.
    ///     </para>
    /// </summary>
    private sealed class SyntheticHResultException : Exception
    {
        internal SyntheticHResultException(int hresult) : base("synthetic HResult carrier") => HResult = hresult;
    }

    /// <summary>
    ///     <para>
    ///         手动单调时钟：只推进 <see cref="TimeProvider.GetTimestamp" /> 的读数，池的轮询等待仍走真实
    ///         <c>Task.Delay</c>，因此测试无需真实等待 60 秒即可确定性地越过期限。
    ///     </para>
    ///     <para>
    ///         A manual monotonic clock: it only advances what <see cref="TimeProvider.GetTimestamp" /> returns, while
    ///         the pool's poll wait still uses a real <c>Task.Delay</c>, so a test can cross the deadline
    ///         deterministically without waiting 60 real seconds.
    ///     </para>
    /// </summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;
        private long _timestampReads;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        /// <summary>
        ///     <para>已读取时间戳的次数，供测试轮询等待方至少完成一轮扫描。</para>
        ///     <para>
        ///         The number of timestamp reads, letting the test poll until the waiter has completed at least one
        ///         scan round.
        ///     </para>
        /// </summary>
        internal long TimestampReads => Interlocked.Read(ref _timestampReads);

        public override long GetTimestamp()
        {
            Interlocked.Increment(ref _timestampReads);
            return Interlocked.Read(ref _timestamp);
        }

        /// <summary>
        ///     <para>按虚拟时间推进单调时钟，供测试在真实轮询等待期间越过期限。</para>
        ///     <para>
        ///         Advances the monotonic clock by the given virtual time so the test can cross the deadline during a
        ///         real poll wait.
        ///     </para>
        /// </summary>
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref _timestamp, elapsed.Ticks);
    }

    /// <summary>
    ///     <para>
    ///         脚本化单调时钟：第一次 <see cref="TimeProvider.GetTimestamp" /> 读取作为 Acquire 的起点；随后第一次
    ///         <see cref="TimeProvider.GetElapsedTime(long)" />（轮前预算检查）仍为 0，第二次及以后返回构造时指定的
    ///         已用时间（默认 2 秒），用于确定性地驱动“取得租约后过期”或“完整扫描后期限耗尽”的分支。
    ///     </para>
    ///     <para>
    ///         A scripted monotonic clock: the first <see cref="TimeProvider.GetTimestamp" /> read is the acquire
    ///         start; the first <see cref="TimeProvider.GetElapsedTime(long)" /> (pre-scan budget check) still reports
    ///         zero, while the second and later reads report the configured elapsed time (two seconds by default),
    ///         deterministically driving either the "lease expired after acquisition" or the "deadline exhausted after
    ///         a complete scan" branch.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="TimeProvider.GetElapsedTime(long)" /> 不是虚方法，因此通过底层
    ///         <see cref="TimeProvider.GetTimestamp" /> 的读取次数脚本化：第 2 次读取返回起点（elapsed 0），第 3 次
    ///         及以后返回起点 + 指定已用时间；两个用例在期限内都只做一次轮前检查。
    ///     </para>
    ///     <para>
    ///         <see cref="TimeProvider.GetElapsedTime(long)" /> is not virtual, so its value is scripted through the
    ///         underlying <see cref="TimeProvider.GetTimestamp" /> read count: the second read returns the start
    ///         (elapsed zero) and the third and later reads return start plus the configured elapsed time; both tests
    ///         perform exactly one pre-scan check within the deadline.
    ///     </para>
    /// </remarks>
    private sealed class ScriptedElapsedTimeProvider : TimeProvider
    {
        private const long StartedAtTicks = 1_000_000_000L;

        private readonly long _laterElapsedTicks;
        private          long _timestampReads;

        /// <summary>
        ///     <para>创建脚本时钟；<paramref name="laterElapsed" /> 为第 3 次及以后读取的已用时间，默认 2 秒。</para>
        ///     <para>
        ///         Creates the scripted clock; <paramref name="laterElapsed" /> is the elapsed time of the third and
        ///         later reads and defaults to two seconds.
        ///     </para>
        /// </summary>
        internal ScriptedElapsedTimeProvider(TimeSpan? laterElapsed = null)
        {
            _laterElapsedTicks = (laterElapsed ?? TimeSpan.FromSeconds(2)).Ticks;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        /// <summary>
        ///     <para>
        ///         已读取时间戳的次数；两个用例的正常路径均为起点 1 次、轮前检查 1 次、扫描完成后的检查 1 次，共 3 次。
        ///     </para>
        ///     <para>
        ///         The number of timestamp reads; both tests' expected paths read it once for the start, once for the
        ///         pre-scan check, and once after the scan, three times in total.
        ///     </para>
        /// </summary>
        internal long TimestampReads => Interlocked.Read(ref _timestampReads);

        public override long GetTimestamp()
        {
            var read = Interlocked.Increment(ref _timestampReads);
            return read <= 2 ? StartedAtTicks : StartedAtTicks + _laterElapsedTicks;
        }
    }

    /// <summary>
    ///     <para>在超时内轮询条件；超时即断言失败，不使用长时间的固定等待。</para>
    ///     <para>
    ///         Polls a condition within the timeout and fails the assertion on timeout instead of using a long fixed
    ///         wait.
    ///     </para>
    /// </summary>
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var startedAt = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.That(Stopwatch.GetElapsedTime(startedAt), Is.LessThan(timeout),
                        "the expected condition was not met within the test timeout");
            await Task.Delay(10);
        }
    }

    private static async Task AssertRetainedAsync(TestTempDir home, string expectedReason)
    {
        var       pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        await using var lease = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        Assert.That(lease.SlotIndex, Is.EqualTo(1), "the retained slot 0 must be skipped");
        var retained = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(retained.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        TestAssert.Contains(expectedReason, retained.Record!.RetainedReason, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <para>
    ///         覆盖 H1："回收未完成"分支的保留态写失败必须抛出 <see cref="IOException" />，而不是被
    ///         <c>[Conditional("DEBUG")]</c> 日志吞成成功。这里直接驱动租约内部的
    ///         <c>WriteRetainedOrThrowAsync</c>（端到端构造"回收失败且元数据目录同时消失"需要竞态窗口，不稳定），
    ///         断言消息含槽位路径、未回收原因与写失败原因，且 inner 是原始的目录缺失异常。
    ///     </para>
    ///     <para>
    ///         Covers H1: the "reclamation incomplete" retained write must throw <see cref="IOException" /> instead of
    ///         being swallowed into success by a <c>[Conditional("DEBUG")]</c> log. This drives the lease's internal
    ///         <c>WriteRetainedOrThrowAsync</c> directly (an end-to-end "reclamation failed and the metadata directory
    ///         vanished at the same time" setup needs a race window and would be flaky), asserting that the message
    ///         carries the slot path, the reclamation reason, and the write failure, with the original missing-directory
    ///         exception as the inner exception.
    ///     </para>
    /// </summary>
    [Test]
    public async Task WriteRetainedOrThrow_FailsClosedWhenTheMetadataDirectoryIsMissing()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();

        // 只造槽位定义（不创建 runtime-tmp-v2\metadata），因此任何租约写入都会因元数据目录缺失而失败。
        var directory = SandboxRuntimeTempSlotLayout.SlotDirectory(home.Root, 0);
        var writable  = SandboxRuntimeTempSlotLayout.WritableDirectory(home.Root, 0);
        var slot = new SandboxRuntimeTempSlot(
            directory, new SandboxRuntimeTempSlotIdentity(directory, 1UL, new UInt128(2, 3)),
            writable, new SandboxRuntimeTempSlotIdentity(writable, 1UL, new UInt128(4, 5)),
            SandboxRuntimeTempSlotTestSupport.CreateSpec());
        var lockPath   = Path.Combine(home.Root, "standalone.lock");
        var lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var lease = new SandboxRuntimeTempSlotLease(
            home.Root, 0, slot, slot.AclSpec.SlotCapabilitySid, [], lockStream,
            new SandboxRuntimeTempSlotBackgroundTracker(), reclaimOptions: null);
        try
        {
            var method = typeof(SandboxRuntimeTempSlotLease).GetMethod(
                "WriteRetainedOrThrowAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, "the retained-write fail-closed helper must exist");

            const string reason = "the slot directory was not fully reclaimed: synthetic leftover";
            var invocation = method!.Invoke(lease, [reason]) as Task;
            Assert.That(invocation, Is.Not.Null);

            var error = await Assert.CatchAsync<IOException>(async () => await invocation!);
            Assert.That(error, Is.Not.Null);
            TestAssert.Contains(directory, error!.Message, StringComparison.Ordinal);
            TestAssert.Contains("synthetic leftover", error.Message, StringComparison.Ordinal);
            TestAssert.Contains("could not be persisted", error.Message, StringComparison.Ordinal);
            Assert.That(error.InnerException, Is.InstanceOf<DirectoryNotFoundException>(),
                        "the inner exception must be the original retained-write failure");
        }
        finally
        {
            try
            {
                await lease.DisposeAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 该租约的 home 没有元数据目录，安全网同样会写失败；清理阶段不再放大这个预期失败。
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         从测试程序集目录向上定位生产源码目录（<c>TinyHarness.Core\Services\Runtime\WindowsSandbox</c>）；
    ///         找不到即失败——结构性断言不能因为路径变化而静默降级为跳过。
    ///     </para>
    ///     <para>
    ///         Locates the production source directory (<c>TinyHarness.Core\Services\Runtime\WindowsSandbox</c>) by
    ///         walking up from the test assembly directory; failing to find it fails the test, because a structural
    ///         assertion must never silently degrade into a skip.
    ///     </para>
    /// </summary>
    private static string FindProductionSourceDirectory()
    {
        var relative  = Path.Combine("TinyHarness.Core", "Services", "Runtime", "WindowsSandbox");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory is not null; depth++)
        {
            var candidate = Path.Combine(directory.FullName, relative);
            if (File.Exists(Path.Combine(candidate, "SandboxRuntimeTempSlotPool.cs"))) return candidate;
            directory = directory.Parent;
        }

        Assert.Fail($"Cannot locate the production source directory '{relative}' above '{AppContext.BaseDirectory}'.");
        return string.Empty;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}
