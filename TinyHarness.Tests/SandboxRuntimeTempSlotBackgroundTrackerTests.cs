using System.Diagnostics;
using System.Runtime.Versioning;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         离线验证后台槽位追踪器：整树退出后自动回收（<c>Free</c>）、Job 查询失败时保留（<c>Retained</c>）、
///         <c>Track</c> 不阻塞调用线程且拒绝重复移交、<c>DrainAsync</c> 的超时与取消语义，以及
///         <c>ForHome</c> 对等价 home 形态复用同一实例。
///     </para>
///     <para>
///         Offline validation of the background slot tracker: automatic reclamation after the whole tree drains
///         (<c>Free</c>), retention when the job query fails (<c>Retained</c>), non-blocking <c>Track</c> that refuses
///         a second hand-off of the same lease, the <c>DrainAsync</c> timeout and cancellation semantics, and
///         <c>ForHome</c> reusing one instance for equivalent home forms.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
public class SandboxRuntimeTempSlotBackgroundTrackerTests
{
    private static readonly TimeSpan AcquireTimeout = TimeSpan.FromSeconds(20);

    [Test]
    public async Task Track_ReclaimsTheSlotOnceTheBackgroundDescendantExits()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home       = new TestTempDir();
        var       tracker    = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(50));
        var       pool       = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
        var       lease      = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        using var job   = SandboxProcessTreeJob.Create();
        using var child = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
            SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("trk"), seconds: 30);
        try
        {
            Assert.That(job.TryAssign(child.SafeHandle), Is.True);
            await lease.HandOffToBackgroundAsync(job, CancellationToken.None);
            Assert.That(tracker.PendingCount, Is.EqualTo(1));
            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.BackgroundOccupied));

            child.Kill();
            Assert.That(child.WaitForExit(15_000), Is.True);
            await tracker.DrainAsync(TimeSpan.FromSeconds(20), CancellationToken.None);

            Assert.That(tracker.PendingCount, Is.Zero);
            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
            var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
            Assert.That(Directory.Exists(lease.Slot.Directory), Is.False);
        }
        finally
        {
            TryKill(child);
            await TryDrainAsync(tracker);
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
        }
    }

    [Test]
    public async Task Track_RetainsTheSlotWhenTheJobQueryFails()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home    = new TestTempDir();
        var       tracker = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(25));
        var       pool    = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
        var       lease   = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        var job = SandboxProcessTreeJob.Create();
        job.Dispose(); // 已释放的 Job：ActiveProcesses 查询必然抛 ObjectDisposedException。
        try
        {
            await lease.HandOffToBackgroundAsync(job, CancellationToken.None);
            await tracker.DrainAsync(TimeSpan.FromSeconds(20), CancellationToken.None);

            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            Assert.That(Directory.Exists(lease.Slot.Directory), Is.True,
                        "a query failure must never reclaim the slot");
        }
        finally
        {
            await TryDrainAsync(tracker);
            await lease.DisposeAsync();
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
        }
    }

    [Test]
    public async Task HandOffAllAsync_QueryFailureAfterPauseCountsFailedAndRetained()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home    = new TestTempDir();
        var       tracker = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(25), home.Root);
        var       pool    = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
        var       lease   = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        var job   = SandboxProcessTreeJob.Create();
        using var child = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
            SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("hq"), seconds: 60);
        try
        {
            Assert.That(job.TryAssign(child.SafeHandle), Is.True);
            await lease.HandOffToBackgroundAsync(job, CancellationToken.None);

            // 后代仍在运行使入口停在暂停态；交接循环查询期间关闭 Job，触发 FinishPausedEntryAsync 的查询异常分支。
            var launch  = new SandboxRuntimeTempSlotReaperLaunch(Path.Combine(home.Root, "missing-reaper.exe"), []);
            var budget  = new SandboxRuntimeTempSlotShutdownBudget(TimeSpan.FromSeconds(2), TimeSpan.Zero);
            var handOff = tracker.HandOffAllAsync(budget, launch, CancellationToken.None);
            await Task.Delay(200, CancellationToken.None);
            job.Dispose();
            var counts = await handOff;

            Assert.Multiple(() =>
            {
                Assert.That(counts.Failed, Is.EqualTo(1), "a paused-entry query failure must be counted as failed");
                Assert.That(counts.Retained, Is.EqualTo(1), "missing whole-tree evidence must retain the slot");
                Assert.That(counts.HandedOff, Is.Zero);
                Assert.That(counts.Reclaimed, Is.Zero);
                Assert.That(counts.AlreadyCompleted, Is.Zero);
                Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            });
        }
        finally
        {
            TryKill(child);
            try { job.Dispose(); }
            catch (System.ComponentModel.Win32Exception) { }
            await TryDrainAsync(tracker);
            await lease.DisposeAsync();
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
        }
    }

    [Test]
    public async Task HandOffAllAsync_ActiveDrainedButReclaimIncompleteCountsFailedAndRetained()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home    = new TestTempDir();
        var       tracker = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(25), home.Root);
        var       pool    = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
        var       lease   = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        var leftover = Path.Combine(lease.Slot.WritableDirectory, "read-only.txt");
        var job      = SandboxProcessTreeJob.Create();
        using var child = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
            SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("hr"), seconds: 60);
        try
        {
            // 只读残留使整树退出后的回收必然失败，租约只能保留。
            File.WriteAllText(leftover, "kept");
            File.SetAttributes(leftover, FileAttributes.ReadOnly);
            Assert.That(job.TryAssign(child.SafeHandle), Is.True);
            await lease.HandOffToBackgroundAsync(job, CancellationToken.None);

            var launch  = new SandboxRuntimeTempSlotReaperLaunch(Path.Combine(home.Root, "missing-reaper.exe"), []);
            var budget  = new SandboxRuntimeTempSlotShutdownBudget(TimeSpan.FromSeconds(2), TimeSpan.Zero);
            var handOff = tracker.HandOffAllAsync(budget, launch, CancellationToken.None);
            await Task.Delay(200, CancellationToken.None);
            TryKill(child);
            Assert.That(child.WaitForExit(15_000), Is.True);
            var counts = await handOff;

            Assert.Multiple(() =>
            {
                Assert.That(counts.Failed, Is.EqualTo(1), "an incomplete reclamation must be counted as failed");
                Assert.That(counts.Retained, Is.EqualTo(1), "a slot that could not be reclaimed must be retained");
                Assert.That(counts.HandedOff, Is.Zero);
                Assert.That(counts.Reclaimed, Is.Zero);
                Assert.That(counts.AlreadyCompleted, Is.Zero);
                Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            });
        }
        finally
        {
            TryKill(child);
            try { job.Dispose(); }
            catch (System.ComponentModel.Win32Exception) { }
            await TryDrainAsync(tracker);
            await lease.DisposeAsync();
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
        }
    }

    [Test]
    public async Task Track_DoesNotBlockTheCallerAndRefusesASecondHandOff()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home    = new TestTempDir();
        var       tracker = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(50));
        var       pool    = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
        var       lease   = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        using var job    = SandboxProcessTreeJob.Create();
        using var child  = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
            SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("nb"), seconds: 30);
        var       second = SandboxProcessTreeJob.Create();
        try
        {
            Assert.That(job.TryAssign(child.SafeHandle), Is.True);
            var startedAt = Stopwatch.GetTimestamp();
            await lease.HandOffToBackgroundAsync(job, CancellationToken.None);
            var elapsed = Stopwatch.GetElapsedTime(startedAt);

            Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(10)),
                        "Track must return without waiting for the background loop");
            Assert.That(tracker.PendingCount, Is.EqualTo(1));

            await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                {
                    tracker.Track(lease, second);
                    return Task.CompletedTask;
                });
        }
        finally
        {
            second.Dispose();
            TryKill(child);
            await TryDrainAsync(tracker);
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
        }
    }

    [Test]
    public async Task Drain_ThrowsTimeoutAndCancellationWhileAnEntryIsStillTracked()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home    = new TestTempDir();
        var       tracker = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(50));
        var       pool    = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
        var       lease   = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        using var job   = SandboxProcessTreeJob.Create();
        using var child = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
            SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("drain"), seconds: 30);
        try
        {
            Assert.That(job.TryAssign(child.SafeHandle), Is.True);
            await lease.HandOffToBackgroundAsync(job, CancellationToken.None);

            var timeout = await Assert.ThrowsAsync<TimeoutException>(
                () => tracker.DrainAsync(TimeSpan.FromMilliseconds(150), CancellationToken.None));
            Assert.That(timeout, Is.Not.Null);
            TestAssert.Contains("pending", timeout!.Message, StringComparison.OrdinalIgnoreCase);

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            // 追踪器原样传播取消（可能是 TaskCanceledException 子类），因此只要求是 OperationCanceledException。
            await Assert.CatchAsync<OperationCanceledException>(
                () => tracker.DrainAsync(TimeSpan.FromSeconds(10), cancellation.Token));

            child.Kill();
            Assert.That(child.WaitForExit(15_000), Is.True);
            await tracker.DrainAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
        }
        finally
        {
            TryKill(child);
            await TryDrainAsync(tracker);
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
        }
    }

    [Test]
    public void ForHome_ReusesOneInstanceForEquivalentHomeForms()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();

        var first  = SandboxRuntimeTempSlotBackgroundTracker.ForHome(home.Root);
        var second = SandboxRuntimeTempSlotBackgroundTracker.ForHome(
            home.Root + Path.DirectorySeparatorChar);
        Assert.That(second, Is.SameAs(first), "trailing separators and case must converge on one tracker");

        using var other = new TestTempDir();
        Assert.That(SandboxRuntimeTempSlotBackgroundTracker.ForHome(other.Root), Is.Not.SameAs(first));
        Assert.Throws<ArgumentException>(() => SandboxRuntimeTempSlotBackgroundTracker.ForHome("  "));
    }

    private static async Task TryDrainAsync(SandboxRuntimeTempSlotBackgroundTracker tracker)
    {
        try
        {
            await tracker.DrainAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // 清理尽力而为：未完成的追踪入口已按保留态落盘，残留由报告说明。
        }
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
