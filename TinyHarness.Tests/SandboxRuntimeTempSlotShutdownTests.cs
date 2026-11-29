using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.RuntimeTempSlotTestHost;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         验证宿主正常退出前的槽位租约交接：真实测试宿主进程退出或交接后保持存活时，后台后代仍存活、Job 与锁
///         句柄由接续进程持有、宿主本地副本已释放、重定向标准流不被接续进程拖住；后代自然退出后槽位回到
///         <c>Free</c> 并可被另一宿主重新分配。交接失败一律落 <c>Retained</c>（fail-closed），并验证共享排空与
///         握手预算不会按入口重复累加。
///     </para>
///     <para>
///         Validates the slot-lease hand-off before a normal host exit: whether the real test-host subprocess exits or
///         stays alive after the hand-off, its background descendant remains alive, the continuation process holds the
///         job and lock handles while the host's local copies are released, and redirected standard streams are not
///         held open by the continuation process; the slot returns to <c>Free</c> once the descendant exits and
///         another host can re-allocate it. A failed hand-off is always retained (fail-closed), and the shared drain and
///         handshake budgets never restart per entry.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
public class SandboxRuntimeTempSlotShutdownTests
{
    private static readonly TimeSpan AcquireTimeout        = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan HostExitTimeout       = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DescendantSeconds     = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DescendantExitTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan EvidenceTimeout       = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReclaimTimeout        = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StreamEofTimeout      = TimeSpan.FromSeconds(10);

    [Test]
    public async Task ShutdownHandOff_DoesNotHoldTheHostStreamsAndReclaimsAfterTheDescendantExits()
    {
        if (!OperatingSystem.IsWindows()) return;

        var       testHostDll       = LocateTestHostDll();
        using var home              = new TestTempDir();
        using var reports           = new TestTempDir();
        var       hostReportPath    = Path.Combine(reports.Root, "host-report.txt");
        var       acquireReportPath = Path.Combine(reports.Root, "acquire-report.txt");
        var       leftovers         = new List<string>();
        Process?  host              = null;
        Process?  descendant        = null;
        var       descendantPid     = -1;
        var       slotIndex         = -1;
        try
        {
            host = StartTestHost(testHostDll, RuntimeTempSlotTestCommands.HostCommandName, home.Root, hostReportPath,
                                 ((int)DescendantSeconds.TotalSeconds).ToString(CultureInfo.InvariantCulture));
            // 立刻开始读流：父测试重定向的 stdout/stderr 必须在后代仍存活时到达 EOF，而不是等接续进程退出。
            var stdout = host.StandardOutput.ReadToEndAsync();
            var stderr = host.StandardError.ReadToEndAsync();
            Assert.That(host.WaitForExit((int)HostExitTimeout.TotalMilliseconds), Is.True,
                        "the test host did not exit within the timeout");

            var hostReport = File.Exists(hostReportPath)
                ? await File.ReadAllTextAsync(hostReportPath)
                : "(the host wrote no report)";
            Assert.That(host.ExitCode, Is.Zero,
                        $"the test host must exit normally after handing the lease off; report: {hostReport}");
            slotIndex     = ParseReportInt(hostReport, "slot=");
            descendantPid = ParseReportInt(hostReport, "descendant=");
            Assert.That(slotIndex, Is.Zero, hostReport);

            // 普通 Shell 后台语义：宿主退出后后台后代仍然存活，交接不 kill 它。
            descendant = Process.GetProcessById(descendantPid);
            Assert.That(descendant.HasExited, Is.False,
                        "the background descendant must outlive the host exit; the hand-off must never kill it");

            // 关键回归：旧实现继承宿主标准流，重定向端要等接续进程（及后代）退出才 EOF；分离启动必须立即 EOF。
            var streamsDrained = Task.WhenAll(stdout, stderr);
            var completed      = await Task.WhenAny(streamsDrained, Task.Delay(StreamEofTimeout));
            Assert.That(completed, Is.SameAs(streamsDrained),
                        "the redirected host stdout/stderr must reach EOF within the timeout while the descendant " +
                        "is still alive; the continuation process must not inherit the host's standard streams");
            var output = await streamsDrained;
            Assert.That(descendant.HasExited, Is.False,
                        "the background descendant must still be alive when the host streams reach EOF");
            TestContext.Progress.WriteLine($"host stdout: {output[0]}");
            TestContext.Progress.WriteLine($"host stderr: {output[1]}");

            // 退出证据不是"宿主 PID 消失"：必须看到接续进程持有 Job 与锁（BackgroundOccupied + 锁不可得）。
            await WaitUntilAsync(async () =>
            {
                var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, slotIndex);
                return read.State == SandboxRuntimeTempSlotState.BackgroundOccupied && !IsLockFree(home.Root, slotIndex);
            }, EvidenceTimeout,
            "the continuation process must hold the job and lock evidence after the host exits");

            Assert.That(descendant.WaitForExit((int)DescendantExitTimeout.TotalMilliseconds), Is.True,
                        "the waitfor.exe descendant did not exit within the timeout");

            await WaitUntilAsync(async () =>
            {
                var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, slotIndex);
                return read.State == SandboxRuntimeTempSlotState.Free &&
                       !Directory.Exists(SandboxRuntimeTempSlotLayout.SlotDirectory(home.Root, slotIndex)) &&
                       IsLockFree(home.Root, slotIndex);
            }, ReclaimTimeout,
            "the slot must become Free with its directory removed and its lock released after the whole tree exits");

            // 另一宿主（独立进程）可以重新分配同一槽位。
            using var acquireHost = StartTestHost(testHostDll, RuntimeTempSlotTestCommands.AcquireCommandName,
                                                  home.Root, acquireReportPath);
            var acquireStdout = acquireHost.StandardOutput.ReadToEndAsync();
            var acquireStderr = acquireHost.StandardError.ReadToEndAsync();
            Assert.That(acquireHost.WaitForExit((int)HostExitTimeout.TotalMilliseconds), Is.True,
                        "the second test host did not exit within the timeout");
            var acquireReport = File.Exists(acquireReportPath)
                ? await File.ReadAllTextAsync(acquireReportPath)
                : $"(the acquire host wrote no report; stdout='{await acquireStdout}' " +
                  $"stderr='{await acquireStderr}')";
            Assert.Multiple(() =>
            {
                Assert.That(acquireHost.ExitCode, Is.Zero, acquireReport);
                Assert.That(ParseReportInt(acquireReport, "slot="), Is.Zero, acquireReport);
            });
        }
        finally
        {
            if (descendant is not null) TryKill(descendant, leftovers);
            descendant?.Dispose();
            if (host is not null) TryKill(host, leftovers);

            // 后代退出或被清理后接续进程随之收尾：先等锁释放，再清理 home，残留如实报告。
            await WaitForReaperExitAsync(home.Root, slotIndex, leftovers);
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
            if (Directory.Exists(home.Root))
                leftovers.Add($"the runtime temp slot home '{home.Root}' still exists after cleanup");

            foreach (var message in leftovers) TestContext.Progress.WriteLine($"cleanup leftover: {message}");
        }
    }

    [Test]
    public async Task ShutdownHandOff_HostStaysAliveUntilSignaledAndReaperFreesTheLock()
    {
        if (!OperatingSystem.IsWindows()) return;

        var           testHostDll       = LocateTestHostDll();
        using var     home              = new TestTempDir();
        using var     reports           = new TestTempDir();
        var           hostReportPath    = Path.Combine(reports.Root, "held-host-report.txt");
        var           acquireReportPath = Path.Combine(reports.Root, "held-acquire-report.txt");
        var           exitSignalPath    = Path.Combine(reports.Root, "held-host.exit.signal");
        var           leftovers         = new List<string>();
        Process?      host              = null;
        Process?      descendant        = null;
        Task<string>? stdout            = null;
        Task<string>? stderr            = null;
        var           descendantPid     = -1;
        var           slotIndex         = -1;
        var           signalWritten     = false;
        try
        {
            host = StartTestHost(testHostDll, RuntimeTempSlotTestCommands.HostWithSignalCommandName, home.Root,
                                 hostReportPath,
                                 ((int)DescendantSeconds.TotalSeconds).ToString(CultureInfo.InvariantCulture),
                                 exitSignalPath);
            stdout = host.StandardOutput.ReadToEndAsync();
            stderr = host.StandardError.ReadToEndAsync();

            // report 由宿主在退出交接写完后追加：看到它才能确认 HandedOff，且宿主此时仍必须存活。
            await WaitUntilAsync(async () =>
                (await TryReadSharedReportAsync(hostReportPath, EvidenceTimeout).ConfigureAwait(false))
                    ?.Contains("handoff=done", StringComparison.Ordinal) == true,
                EvidenceTimeout,
                "the held host must append the hand-off report while staying alive");
            var hostReport = await TryReadSharedReportAsync(hostReportPath, EvidenceTimeout).ConfigureAwait(false)
                          ?? "(the host wrote no readable report)";
            Assert.That(host.HasExited, Is.False,
                        $"the host must stay alive after a committed hand-off until the test signal; report: {hostReport}");
            slotIndex     = ParseReportInt(hostReport, "slot=");
            descendantPid = ParseReportInt(hostReport, "descendant=");
            Assert.Multiple(() =>
            {
                Assert.That(slotIndex, Is.Zero, hostReport);
                Assert.That(ParseReportInt(hostReport, "handoffFailed="), Is.Zero, hostReport);
            });

            descendant = Process.GetProcessById(descendantPid);
            Assert.That(descendant.HasExited, Is.False,
                        "the background descendant must outlive the host's committed hand-off");

            var occupied = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, slotIndex);
            Assert.Multiple(() =>
            {
                Assert.That(occupied.State, Is.EqualTo(SandboxRuntimeTempSlotState.BackgroundOccupied),
                            "the reaper must own the lease after the hand-off");
                Assert.That(IsLockFree(home.Root, slotIndex), Is.False,
                            "the reaper's lock copy must be held while the descendant is alive");
            });

            Assert.That(descendant.WaitForExit((int)DescendantExitTimeout.TotalMilliseconds), Is.True,
                        "the waitfor.exe descendant did not exit within the timeout");

            // 宿主未退出也必须看到接续进程写 Free、删目录并释放自己那份锁：本地副本若未释放，这里会一直冲突。
            await WaitUntilAsync(async () =>
            {
                var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, slotIndex);
                return read.State == SandboxRuntimeTempSlotState.Free &&
                       !Directory.Exists(SandboxRuntimeTempSlotLayout.SlotDirectory(home.Root, slotIndex)) &&
                       IsLockFree(home.Root, slotIndex);
            }, ReclaimTimeout,
            "the reaper must reclaim the slot and release the lock while the original host is still alive");
            Assert.That(host.HasExited, Is.False,
                        "slot reclamation must not depend on the original host exiting");

            using var acquireHost = StartTestHost(testHostDll, RuntimeTempSlotTestCommands.AcquireCommandName,
                                                  home.Root, acquireReportPath);
            var acquireStdout = acquireHost.StandardOutput.ReadToEndAsync();
            var acquireStderr = acquireHost.StandardError.ReadToEndAsync();
            Assert.That(acquireHost.WaitForExit((int)HostExitTimeout.TotalMilliseconds), Is.True,
                        "the second test host did not exit within the timeout");
            var acquireReport = File.Exists(acquireReportPath)
                ? await File.ReadAllTextAsync(acquireReportPath)
                : $"(the acquire host wrote no report; stdout='{await acquireStdout}' " +
                  $"stderr='{await acquireStderr}')";
            Assert.Multiple(() =>
            {
                Assert.That(acquireHost.ExitCode, Is.Zero, acquireReport);
                Assert.That(ParseReportInt(acquireReport, "slot="), Is.Zero, acquireReport);
            });
        }
        finally
        {
            if (!signalWritten)
            {
                try
                {
                    await File.WriteAllTextAsync(exitSignalPath, "exit\n", CancellationToken.None)
                              .ConfigureAwait(false);
                    signalWritten = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    leftovers.Add($"writing the held host exit signal failed: {ex.Message}");
                }
            }

            if (descendant is not null) TryKill(descendant, leftovers);
            descendant?.Dispose();

            if (host is not null)
            {
                if (!host.WaitForExit((int)HostExitTimeout.TotalMilliseconds))
                {
                    TryKill(host, leftovers);
                    leftovers.Add("the held host did not exit after the signal within the cleanup wait");
                }

                host.Dispose();
            }

            if (stdout is not null && stderr is not null)
            {
                var drained = Task.WhenAll(stdout, stderr);
                if (await Task.WhenAny(drained, Task.Delay(StreamEofTimeout)).ConfigureAwait(false) != drained)
                    leftovers.Add("the held host's redirected streams did not reach EOF after the signal");
            }

            // 接续进程随整树退出后释放锁；先等锁，再清理测试拥有的 home 与 report/signal 目录。
            await WaitForReaperExitAsync(home.Root, slotIndex, leftovers);
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
            if (Directory.Exists(home.Root))
                leftovers.Add($"the runtime temp slot home '{home.Root}' still exists after cleanup");

            foreach (var message in leftovers) TestContext.Progress.WriteLine($"cleanup leftover: {message}");
        }
    }

    [Test]
    public async Task ProductionCliRejectsTheMovedTestCommandsWithoutCreatingTheContainer()
    {
        if (!OperatingSystem.IsWindows()) return;

        var       cliDll    = LocateCliDll();
        using var home      = new TestTempDir();
        var       container = SandboxRuntimeTempSlotLayout.ContainerDirectory(home.Root);
        foreach (var command in new[]
                 {
                     RuntimeTempSlotTestCommands.HostCommandName,
                     RuntimeTempSlotTestCommands.HostWithSignalCommandName,
                     RuntimeTempSlotTestCommands.AcquireCommandName
                 })
        {
            var reportPath = Path.Combine(home.Root, "report.txt");
            var arguments = command == RuntimeTempSlotTestCommands.AcquireCommandName
                ? new[] { home.Root, reportPath }
                : command == RuntimeTempSlotTestCommands.HostCommandName
                    ? new[] { home.Root, reportPath, "5" }
                    : new[] { home.Root, reportPath, "5", Path.Combine(home.Root, "signal.txt") };
            using var cli = StartDotnetHost(cliDll, command, arguments);
            var stdout = cli.StandardOutput.ReadToEndAsync();
            var stderr = cli.StandardError.ReadToEndAsync();
            Assert.That(cli.WaitForExit((int)HostExitTimeout.TotalMilliseconds), Is.True,
                        $"the production CLI did not reject '{command}' within the timeout");
            var log = await stderr;
            await stdout;

            Assert.Multiple(() =>
            {
                Assert.That(cli.ExitCode, Is.EqualTo(2),
                            $"'{command}' must be an unknown option in the release CLI; stderr: {log}");
                Assert.That(log, Does.Contain("Unknown option"), log);
            });
            Assert.That(File.Exists(reportPath), Is.False,
                        $"the moved test command '{command}' must not run inside the production CLI");
            Assert.That(Directory.Exists(container), Is.False,
                        "the production CLI must never create a runtime-tmp-v2 container for a moved test command");
        }
    }

    [Test]
    public void ResolveEntryAssemblyPath_ProbesCurrentDirectoryBeforeBaseDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var currentDirectory = new TestTempDir();
        using var baseDirectory    = new TestTempDir();
        const string entryName     = "entry.dll";
        var fromCurrent = Path.Combine(currentDirectory.Root, entryName);
        var fromBase    = Path.Combine(baseDirectory.Root, entryName);

        // 仅 CWD 存在：相对入口解析到当前工作目录。
        File.WriteAllText(fromCurrent, "cwd");
        Assert.That(SandboxRuntimeTempSlotReaperLaunch.ResolveEntryAssemblyPath(
                        entryName, currentDirectory.Root, baseDirectory.Root),
                    Is.EqualTo(fromCurrent));

        // 两者都存在：CWD 优先。
        File.WriteAllText(fromBase, "base");
        Assert.That(SandboxRuntimeTempSlotReaperLaunch.ResolveEntryAssemblyPath(
                        entryName, currentDirectory.Root, baseDirectory.Root),
                    Is.EqualTo(fromCurrent));

        // 仅 Base 存在：回退应用基目录。
        File.Delete(fromCurrent);
        Assert.That(SandboxRuntimeTempSlotReaperLaunch.ResolveEntryAssemblyPath(
                        entryName, currentDirectory.Root, baseDirectory.Root),
                    Is.EqualTo(fromBase));

        // 已是全限定路径：只做规范化，不依赖文件是否存在。
        var qualified = Path.Combine(baseDirectory.Root, "sub", "..", entryName);
        Assert.That(SandboxRuntimeTempSlotReaperLaunch.ResolveEntryAssemblyPath(
                        qualified, currentDirectory.Root, baseDirectory.Root),
                    Is.EqualTo(Path.GetFullPath(qualified)));
    }

    [Test]
    public void PoolBackgroundTrackerResolutionFollowsCurrentHomeAndInjection()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var firstWorkspace  = new TestTempDir();
        using var secondWorkspace = new TestTempDir();
        var firstHome  = Path.Combine(firstWorkspace.Root, "lexical");
        var secondHome = Path.Combine(secondWorkspace.Root, "final");

        var injected     = new SandboxRuntimeTempSlotBackgroundTracker(sandboxHome: secondHome);
        var injectedPool = new SandboxRuntimeTempSlotPool(firstHome, backgroundTracker: injected);
        var defaultPool  = new SandboxRuntimeTempSlotPool(firstHome);

        var firstTracker  = SandboxRuntimeTempSlotPool.ResolveBackgroundTracker(null, firstHome);
        var secondTracker = SandboxRuntimeTempSlotPool.ResolveBackgroundTracker(null, secondHome);

        Assert.Multiple(() =>
        {
            Assert.That(injectedPool.BackgroundTracker, Is.SameAs(injected),
                        "an explicitly injected tracker must be reused unchanged");
            Assert.That(defaultPool.BackgroundTracker, Is.SameAs(firstTracker),
                        "without injection the pool resolves the shared tracker for its current home");
            Assert.That(SandboxRuntimeTempSlotPool.ResolveBackgroundTracker(null, firstHome), Is.SameAs(firstTracker),
                        "the same home resolves to the process singleton");
            Assert.That(secondTracker, Is.Not.SameAs(firstTracker),
                        "a changed home resolves to the tracker keyed by the new home");
            Assert.That(firstTracker.SandboxHome, Is.EqualTo(firstHome));
            Assert.That(secondTracker.SandboxHome, Is.EqualTo(secondHome));
            Assert.That(SandboxRuntimeTempSlotPool.ResolveBackgroundTracker(injected, secondHome), Is.SameAs(injected),
                        "injection wins over home-based resolution");
        });
    }

    [Test]
    public async Task HandOffAllAsync_SharesOneDrainBudgetAcrossAllSlots()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home    = new TestTempDir();
        var       tracker = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(25), home.Root);
        var       pool    = new SandboxRuntimeTempSlotPool(home.Root, capacity: 3, backgroundTracker: tracker);
        var       leases  = new List<ISandboxRuntimeTempSlotLease>();
        var       children = new List<Process>();
        var       ownedJobs = new List<SandboxProcessTreeJob>();
        try
        {
            for (var index = 0; index < 3; index++)
            {
                var lease = await pool.AcquireAsync(SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(),
                                                    AcquireTimeout, CancellationToken.None)
                                      .ConfigureAwait(false);
                leases.Add(lease);
                var job   = SandboxProcessTreeJob.Create();
                var child = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
                    SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("budget"), seconds: 60);
                children.Add(child);
                ownedJobs.Add(job);
                Assert.That(job.TryAssign(child.SafeHandle), Is.True,
                            $"slot {index}: the waitfor.exe descendant must join the outer job");
                await lease.HandOffToBackgroundAsync(job, CancellationToken.None).ConfigureAwait(false);
                ownedJobs.Remove(job); // 所有权已归后台追踪器
            }

            Assert.That(tracker.PendingCount, Is.EqualTo(3));

            // 可执行文件不存在：每个握手都快速失败，只测量共享排空预算是否被重复起算。
            var launch = new SandboxRuntimeTempSlotReaperLaunch(Path.Combine(home.Root, "missing-reaper.exe"), []);
            var budget = new SandboxRuntimeTempSlotShutdownBudget(TimeSpan.FromMilliseconds(700),
                                                                  TimeSpan.FromSeconds(10));
            var startedAt = Stopwatch.GetTimestamp();
            var counts = await tracker.HandOffAllAsync(budget, launch, CancellationToken.None).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(startedAt);

            Assert.Multiple(() =>
            {
                Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(1.5)),
                            "the shared drain budget must not restart per slot; three slots would cost about three " +
                            $"times the drain budget under the old behavior (elapsed: {elapsed.TotalMilliseconds} ms)");
                Assert.That(counts.Failed, Is.EqualTo(3), "every slot must fail its hand-off");
                Assert.That(counts.Retained, Is.EqualTo(3), "every failed slot must be retained");
                Assert.That(counts.HandedOff, Is.Zero);
                Assert.That(counts.Reclaimed, Is.Zero);
                Assert.That(counts.AlreadyCompleted, Is.Zero);
                Assert.That(tracker.PendingCount, Is.Zero, "failed entries must not stay pending");
            });

            for (var index = 0; index < leases.Count; index++)
            {
                var lease = leases[index];
                Assert.Multiple(() =>
                {
                    Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained), $"slot {index}");
                    Assert.That(IsLockFree(home.Root, index), Is.True,
                                $"slot {index} must release its lock after the failed hand-off");
                });
            }
        }
        finally
        {
            CleanupBackgroundLeases(children, ownedJobs);
            await TryDrainAsync(tracker).ConfigureAwait(false);
            foreach (var lease in leases) await TryDisposeLeaseAsync(lease).ConfigureAwait(false);
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
            if (Directory.Exists(home.Root))
                TestContext.Progress.WriteLine(
                    $"cleanup leftover: the runtime temp slot home '{home.Root}' still exists after cleanup");
        }
    }

    [Test]
    public async Task HandOffAllAsync_BoundsAllHandshakesByOneSharedBudget()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home     = new TestTempDir();
        var       tracker  = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(25), home.Root);
        var       pool     = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2, backgroundTracker: tracker);
        var       leases   = new List<ISandboxRuntimeTempSlotLease>();
        var       children = new List<Process>();
        var       ownedJobs = new List<SandboxProcessTreeJob>();
        try
        {
            for (var index = 0; index < 2; index++)
            {
                var lease = await pool.AcquireAsync(SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(),
                                                    AcquireTimeout, CancellationToken.None)
                                      .ConfigureAwait(false);
                leases.Add(lease);
                var job   = SandboxProcessTreeJob.Create();
                var child = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
                    SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("hs"), seconds: 60);
                children.Add(child);
                ownedJobs.Add(job);
                Assert.That(job.TryAssign(child.SafeHandle), Is.True,
                            $"slot {index}: the waitfor.exe descendant must join the outer job");
                await lease.HandOffToBackgroundAsync(job, CancellationToken.None).ConfigureAwait(false);
                ownedJobs.Remove(job);
            }

            Assert.That(tracker.PendingCount, Is.EqualTo(2));

            // 非 ack 进程：cmd 执行 ping 后遇到 rem 注释掉追加的 reaper 参数，因此永远不会写 ack/commit。
            // 启动器以 StartDetached 启动，Windows PowerShell 在该模式下会立即退出，故使用 cmd + rem 达到同一目的。
            var launch = new SandboxRuntimeTempSlotReaperLaunch(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ["/c", "ping -n 4 127.0.0.1 >NUL & rem"]);
            var budget = new SandboxRuntimeTempSlotShutdownBudget(TimeSpan.Zero, TimeSpan.FromMilliseconds(1200));
            var startedAt = Stopwatch.GetTimestamp();
            var counts = await tracker.HandOffAllAsync(budget, launch, CancellationToken.None).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(startedAt);

            Assert.Multiple(() =>
            {
                Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(6)),
                            "two 5-second per-handshake deadlines must not add up; one shared budget bounds them " +
                            $"(elapsed: {elapsed.TotalMilliseconds} ms)");
                Assert.That(elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(1)),
                            "the first handshake must actually consume the shared budget instead of failing instantly");
                Assert.That(counts.Failed, Is.EqualTo(2), "both non-acking hand-offs must fail");
                Assert.That(counts.Retained, Is.EqualTo(2), "both failed slots must be retained");
                Assert.That(counts.HandedOff, Is.Zero);
                Assert.That(counts.Reclaimed, Is.Zero);
                Assert.That(counts.AlreadyCompleted, Is.Zero);
                Assert.That(tracker.PendingCount, Is.Zero);
            });

            // 失败路径必须由生产启动器终止接续进程：重复句柄随进程退出而释放，槽位锁因此可得。
            foreach (var index in new[] { 0, 1 })
            {
                var lease = leases[index];
                await WaitUntilAsync(() => Task.FromResult(IsLockFree(home.Root, index)), TimeSpan.FromSeconds(5),
                                     $"slot {index} must release its lock after the non-acking process is killed");
                Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained), $"slot {index}");
            }
        }
        finally
        {
            CleanupBackgroundLeases(children, ownedJobs);
            await TryDrainAsync(tracker).ConfigureAwait(false);
            foreach (var lease in leases) await TryDisposeLeaseAsync(lease).ConfigureAwait(false);
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
            if (Directory.Exists(home.Root))
                TestContext.Progress.WriteLine(
                    $"cleanup leftover: the runtime temp slot home '{home.Root}' still exists after cleanup");
        }
    }

    [Test]
    public void ShutdownBudget_RejectsNegativeBudgetsAndClampsElapsedTimeToZero()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SandboxRuntimeTempSlotShutdownBudget(TimeSpan.FromMilliseconds(-1), TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SandboxRuntimeTempSlotShutdownBudget(TimeSpan.Zero, TimeSpan.FromMilliseconds(-1)));

        var budget = new SandboxRuntimeTempSlotShutdownBudget(TimeSpan.Zero, TimeSpan.FromMilliseconds(100));
        Assert.Multiple(() =>
        {
            Assert.That(budget.RemainingWait, Is.EqualTo(TimeSpan.Zero));
            Assert.That(budget.RemainingHandshake, Is.GreaterThanOrEqualTo(TimeSpan.Zero));
            Assert.That(budget.RemainingHandshake, Is.LessThanOrEqualTo(TimeSpan.FromMilliseconds(100)));
        });
    }

    [Test]
    public async Task ShutdownHandOff_RetainsTheSlotWhenTheReaperCannotBeLaunched()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home    = new TestTempDir();
        var       tracker = new SandboxRuntimeTempSlotBackgroundTracker(TimeSpan.FromMilliseconds(25), home.Root);
        var       pool    = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1, backgroundTracker: tracker);
        var       lease   = await pool.AcquireAsync(
            SandboxRuntimeTempSlotPoolTestSupport.CreatePrincipals(), AcquireTimeout, CancellationToken.None);
        using var job   = SandboxProcessTreeJob.Create();
        using var child = SandboxRuntimeTempSlotPoolTestSupport.StartWaitFor(
            SandboxRuntimeTempSlotPoolTestSupport.UniqueSignal("sd"), seconds: 30);
        try
        {
            Assert.That(job.TryAssign(child.SafeHandle), Is.True);
            await lease.HandOffToBackgroundAsync(job, CancellationToken.None);
            Assert.That(tracker.PendingCount, Is.EqualTo(1));

            // 无效的可执行文件路径：接续进程无法启动，交接必须失败并落保留态。
            var launch = new SandboxRuntimeTempSlotReaperLaunch(
                Path.Combine(home.Root, "missing-reaper.exe"), []);
            var budget = new SandboxRuntimeTempSlotShutdownBudget(TimeSpan.Zero, TimeSpan.FromSeconds(10));
            var counts = await tracker.HandOffAllAsync(budget, launch, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(counts.Failed, Is.EqualTo(1), "a failed hand-off must be counted as failed");
                Assert.That(counts.Retained, Is.EqualTo(1), "a failed hand-off must retain the slot");
                Assert.That(counts.HandedOff, Is.Zero);
                Assert.That(counts.Reclaimed, Is.Zero);
                Assert.That(counts.AlreadyCompleted, Is.Zero);
                Assert.That(tracker.PendingCount, Is.Zero, "the failed entry must not stay pending");
                Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            });

            var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.Multiple(() =>
            {
                Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
                Assert.That(Directory.Exists(lease.Slot.Directory), Is.True,
                            "a failed hand-off must never remove the slot directory");
            });

            // 交接开始后拒绝新入口，避免宿主退出期间出现无人接管的租约。
            using var secondJob = SandboxProcessTreeJob.Create();
            Assert.Throws<InvalidOperationException>(() => tracker.Track(lease, secondJob));
        }
        finally
        {
            TryKill(child);
            var exited = child.WaitForExit(15_000);
            if (!exited)
                TestContext.Progress.WriteLine(
                    $"cleanup leftover: the waitfor.exe process {child.Id} did not exit within the cleanup wait");
            SandboxRuntimeTempSlotPoolTestSupport.ClearReadOnlyAndDelete(home.Root);
            if (Directory.Exists(home.Root))
                TestContext.Progress.WriteLine(
                    $"cleanup leftover: the runtime temp slot home '{home.Root}' still exists after cleanup");
        }
    }

    private static void CleanupBackgroundLeases(
        List<Process> children, List<SandboxProcessTreeJob> ownedJobs)
    {
        foreach (var job in ownedJobs)
        {
            try
            {
                job.Dispose();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ObjectDisposedException
                                          or InvalidOperationException)
            {
                TestContext.Progress.WriteLine(
                    $"cleanup leftover: disposing a setup-time process-tree job failed: {ex.Message}");
            }
        }

        foreach (var child in children)
        {
            TryKill(child);
            if (!child.WaitForExit(15_000))
                TestContext.Progress.WriteLine(
                    $"cleanup leftover: the waitfor.exe process {child.Id} did not exit within the cleanup wait");
            child.Dispose();
        }
    }

    private static async Task TryDrainAsync(SandboxRuntimeTempSlotBackgroundTracker tracker)
    {
        try
        {
            await tracker.DrainAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // 清理尽力而为：未完成的追踪入口已按保留态落盘，残留由报告说明。
        }
    }

    private static async Task TryDisposeLeaseAsync(ISandboxRuntimeTempSlotLease lease)
    {
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 已交接的租约不再写磁盘状态，Dispose 是幂等无操作；失败原因已由租约自身记录。
        }
    }

    private static bool IsLockFree(string sandboxHome, int slotIndex)
    {
        var lockPath = SandboxRuntimeTempSlotLayout.LockPath(sandboxHome, slotIndex);
        try
        {
            using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
                                             bufferSize: 1, FileOptions.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件缺失说明没有任何持有者；共享冲突说明锁仍被持有。
            return ex is FileNotFoundException or DirectoryNotFoundException;
        }
    }

    /// <summary>
    ///     <para>
    ///         以允许写端并发追加的共享模式读取跨进程报告；文件缺失或短暂共享冲突返回 null，直到轮询期限耗尽。
    ///     </para>
    ///     <para>
    ///         Reads a cross-process report with a share mode that allows the writer to append concurrently; returns
    ///         null while the file is missing or transiently locked, up to the polling deadline.
    ///     </para>
    /// </summary>
    private static async Task<string?> TryReadSharedReportAsync(string path, TimeSpan retryTimeout)
    {
        var startedAt = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                                                        FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 写端用 AppendAllTextAsync 打开：共享冲突属于预期瞬态，不把它当成测试失败。
                if (Stopwatch.GetElapsedTime(startedAt) >= retryTimeout) return null;
                await Task.Delay(25).ConfigureAwait(false);
            }
        }
    }

    private static async Task WaitUntilAsync(
        Func<Task<bool>> condition, TimeSpan timeout, string failureMessage)
    {
        var startedAt = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(startedAt) < timeout)
        {
            if (await condition().ConfigureAwait(false)) return;
            await Task.Delay(100).ConfigureAwait(false);
        }

        Assert.Fail(failureMessage);
    }

    private static async Task WaitForReaperExitAsync(
        string sandboxHome, int slotIndex, List<string> leftovers)
    {
        if (slotIndex < 0) return;

        var startedAt = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(startedAt) < TimeSpan.FromSeconds(10))
        {
            if (IsLockFree(sandboxHome, slotIndex)) return;
            await Task.Delay(100).ConfigureAwait(false);
        }

        leftovers.Add($"the slot-{slotIndex:D2} lock is still held after the cleanup wait");
    }

    private static int ParseReportInt(string report, string key)
    {
        foreach (var line in report.Split(['\r', '\n'],
                                          StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith(key, StringComparison.Ordinal)) continue;
            if (int.TryParse(line[key.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                return value;
        }

        Assert.Fail($"The report does not contain a valid '{key}' entry: {report}");
        return -1;
    }

    private static Process StartTestHost(
        string testHostDll, string command, string home, string reportPath, params string[] arguments) =>
        StartDotnetHost(testHostDll, command, [home, reportPath, ..arguments]);

    private static Process StartDotnetHost(string dllPath, string command, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardInput  = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(dllPath);
        startInfo.ArgumentList.Add(command);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        return Process.Start(startInfo) ??
               throw new InvalidOperationException($"Failed to start the dotnet host for '{command}'.");
    }

    /// <summary>
    ///     <para>
    ///         从测试程序集定位测试宿主产物（项目引用保证构建）；找不到时明确失败，不静默跳过。
    ///     </para>
    ///     <para>
    ///         Locates the test host output from the test assembly (the project reference guarantees it is built); a
    ///         miss fails explicitly instead of skipping silently.
    ///     </para>
    /// </summary>
    private static string LocateTestHostDll() =>
        LocateProjectDll("TinyHarness.RuntimeTempSlotTestHost", "TinyHarness.RuntimeTempSlotTestHost.dll");

    /// <summary>
    ///     <para>从测试程序集定位 CLI 产物；找不到时明确失败，不静默跳过。</para>
    ///     <para>Locates the CLI output from the test assembly; a miss fails explicitly instead of skipping silently.</para>
    /// </summary>
    private static string LocateCliDll() => LocateProjectDll("TinyHarness.Cli", "TinyHarness.dll");

    private static string LocateProjectDll(string projectDirectory, string fileName)
    {
        var testOutputDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration       = testOutputDirectory.Parent?.Name;
        var targetFramework     = testOutputDirectory.Name;
        var repositoryRoot      = testOutputDirectory.Parent?.Parent?.Parent?.Parent?.FullName;
        Assert.That(configuration, Is.Not.Null.And.Not.Empty,
                    $"The test configuration could not be inferred from '{AppContext.BaseDirectory}'.");
        Assert.That(targetFramework, Is.Not.Null.And.Not.Empty,
                    $"The test target framework could not be inferred from '{AppContext.BaseDirectory}'.");
        Assert.That(repositoryRoot, Is.Not.Null.And.Not.Empty,
                    $"The repository root could not be inferred from '{AppContext.BaseDirectory}'.");

        var candidate = Path.Combine(repositoryRoot!, projectDirectory, "bin", configuration!, targetFramework!,
                                     fileName);
        Assert.That(File.Exists(candidate), Is.True,
                    $"The '{fileName}' output for {configuration}/{targetFramework} was not found at '{candidate}'; " +
                    $"build {projectDirectory} with the same configuration and target framework before running this test.");
        return candidate;
    }

    private static void TryKill(Process process, List<string>? leftovers = null)
    {
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                      or NotSupportedException)
        {
            leftovers?.Add($"killing process {process.Id} failed: {ex.Message}");
        }
    }
}