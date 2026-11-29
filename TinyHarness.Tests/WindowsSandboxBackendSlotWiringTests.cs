using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         后端槽位接线的单元测试：普通执行 spawn 前只校验一次槽位、按 Background 建外层 Job、可写执行把槽位
///         capability SID 追加到 <c>cap_sids</c> 末尾、只读执行（含生产形态的 additional write roots）绝不追加；
///         C2 内层执行走 Strict 与同一校验路径，spawn 之后无论成功、取消还是失败都先确认整树退出再回收；
///         校验失败（含裸 Win32 异常）、池耗尽、池不可用与启动失败都按"命令未启动"失败，并让租约恰好终结一次；
///         普通 Shell 有存活后代时移交后台追踪、无后代时回收。全部离线，不启动真实进程、不改机器 ACL。
///     </para>
///     <para>
///         Unit tests for the backend's slot wiring: an ordinary execution validates the slot once before spawn and
///         builds the outer job in Background mode, writable executions append the slot capability SID to the end of
///         <c>cap_sids</c> while read-only executions (including the production shape with additional write roots) never
///         append; the C2 inner execution uses Strict with the same validation path, and after spawn starts it always
///         confirms whole-tree exit before reclaiming on success, cancellation, and failure alike; a failed validation
///         (including a bare Win32 exception), pool exhaustion, an unusable pool, and a failed launch all fail with the
///         command not started and finalize the lease exactly once; an ordinary shell with live descendants hands off to
///         background tracking and without descendants reclaims. Everything runs offline without starting real
///         processes or touching machine ACLs.
///     </para>
/// </summary>
[TestFixture]
[SupportedOSPlatform("windows")]
public class WindowsSandboxBackendSlotWiringTests
{
    private static readonly WindowsSandboxBackendLimits TestLimits = new()
    {
        RefreshTimeout          = TimeSpan.FromSeconds(5),
        SpawnReadyTimeout       = TimeSpan.FromSeconds(3),
        CommunicationGrace      = TimeSpan.FromMilliseconds(300),
        TerminationDrainTimeout = TimeSpan.FromMilliseconds(500),
        RunnerExitTimeout       = TimeSpan.FromMilliseconds(500),
        TerminationKillGrace    = TimeSpan.FromSeconds(1),
        TerminateWriteTimeout   = TimeSpan.FromSeconds(1)
    };

    private static readonly string AccountSid = new FakeCredentialSource().Account.AccountSid.Value;

    [SupportedOSPlatform("windows")]
    private sealed class SlotHarness : IDisposable
    {
        public required SandboxTestHome            Home        { get; init; }
        public required SandboxIsolationPolicy     Policy      { get; init; }
        public required FakeRuntimeTempSlotPool    Pool        { get; init; }
        public required ProcessTreeFakeRunnerLauncher Launcher { get; init; }
        public required List<(SandboxRuntimeTempSlot Slot, IReadOnlyList<SecurityIdentifier> Foreign)> Validations
        {
            get;
            init;
        }

        public required WindowsSandboxBackend      Backend     { get; init; }
        public required FakeSetupInvoker           Setup       { get; init; }
        public required PreparedProcessExecution   Plan        { get; init; }
        public required string                     Workspace   { get; init; }
        public required string                     TempRoot    { get; init; }

        /// <summary>
        ///     <para>调用方提供的 stdout 捕获器；为空时 ExecuteAsync 使用录制式捕获器。</para>
        ///     <para>The caller-supplied stdout capture; ExecuteAsync falls back to a recording capture.</para>
        /// </summary>
        public IProcessOutputCapture? StdoutCapture { get; init; }

        /// <summary>
        ///     <para>最近一次获取的租约。</para>
        ///     <para>The lease from the latest acquisition.</para>
        /// </summary>
        public FakeRuntimeTempSlotLease Lease =>
            Pool.Lease ?? throw new InvalidOperationException("The slot pool never returned a lease.");

        public SandboxRuntimeTempSlot Slot => Lease.Slot;

        public void Dispose()
        {
            // 创建的临时目录与外层 Job 都由 harness 兜底释放（Job 已 detach/已释放时 Dispose 幂等）。
            Home.Dispose();
            TryDeleteDirectory(Workspace);
            TryDeleteDirectory(TempRoot);
            foreach (var tree in Launcher.CreatedTrees) tree.Dispose();
        }
    }

    private static SlotHarness CreateHarness(
        Func<Stream, Stream, CancellationToken, Task>? runnerBody            = null,
        Func<SandboxProcessTreeJob?>?                  processTree           = null,
        SandboxPolicyKind                              kind                  = SandboxPolicyKind.WorkspaceWrite,
        IReadOnlyList<string>?                         additionalWriteRoots  = null,
        Exception?                                     launchError           = null,
        Exception?                                     acquireError          = null,
        Action<SandboxRuntimeTempSlot, IReadOnlyList<SecurityIdentifier>>? validateSlotOverride = null,
        Func<SandboxProcessTreeJob, int>?              readActiveProcessCount = null,
        Func<SandboxProcessTreeJob, CancellationToken, Task>? confirmWholeTreeExit = null,
        IReadOnlyList<string>?                         denyReadPaths         = null,
        IReadOnlyList<string>?                         grantReadRoots        = null,
        IProcessOutputCapture?                         stdoutCapture         = null,
        Action?                                                onHandshakeAccepted = null)
    {
        var home = new SandboxTestHome();
        // 工作区与 TEMP 位于沙箱 home 之外：home 内的 runtime-tmp-v2 容器受保护，覆盖它的写根会被组合期拒绝。
        var workspace = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tinyharness-slot-ws-" + Guid.NewGuid().ToString("N"))).FullName;
        var tempRoot = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tinyharness-slot-tmp-" + Guid.NewGuid().ToString("N"))).FullName;
        var sandboxHome       = home.Components.SandboxHome;
        var targetEnvironment = new Dictionary<string, string> { ["TEMP"] = tempRoot };
        var policy            = SandboxPolicyResolver.Resolve(kind, workspace, targetEnvironment,
                                                               additionalWriteRoots : additionalWriteRoots);
        if (denyReadPaths is not null) policy = policy with { DenyReadPaths = denyReadPaths };

        // 真实槽位按需初始化（首次获取时），使真实 SandboxRuntimeTempSlotContract.ValidateSlot 能通过。
        var pool = new FakeRuntimeTempSlotPool(
            sandboxHome, leaseCapabilitySid : SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid,
            foreignCapabilitySids : [SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid])
        {
            ThrowOnAcquire = acquireError,
            SlotFactory    = slotHome => SandboxRuntimeTempSlotInitializer.Initialize(
                slotHome, 0, SandboxRuntimeTempSlotTestSupport.CreateSpec())
        };
        var launcher = new ProcessTreeFakeRunnerLauncher
        {
            RunnerBody    = runnerBody ?? SpawnAcknowledgingRunner(),
            ProcessTreeFactory = processTree,
            ThrowOnLaunch      = launchError
        };
        var setup       = new FakeSetupInvoker();
        var validations = new List<(SandboxRuntimeTempSlot, IReadOnlyList<SecurityIdentifier>)>();
        var backend = new WindowsSandboxBackend(
            home.Components, policy, targetEnvironment,
            knownSecrets : null, setupInvoker : setup, credentialSource : new FakeCredentialSource(),
            capabilitySidStore : null,
            desktopFactory : new FakeDesktopFactory(), runnerLauncher : launcher,
            limits : TestLimits, allowNullDeviceAccess : _ => { },
            validateWriteAcls : (_, _) => Task.CompletedTask,
            validateReadRootReadiness : (_, _) => Task.CompletedTask,
            standingNetworkAccessEnabled : false,
            proxyEnvironment : null,
            denyReadRefreshGate : new ScriptedDenyReadGate(),
            inspectOnlineAccount : null,
            slotPoolFactory : _ => pool,
            validateSlot : validateSlotOverride ??
                           ((validatedSlot, foreign) =>
                           {
                               validations.Add((validatedSlot, foreign));
                               // 记录实参后仍执行真实契约校验：不注入空操作校验器绕过契约。
                               if (OperatingSystem.IsWindows())
                                   SandboxRuntimeTempSlotContract.ValidateSlot(validatedSlot, foreign);
                           }),
            resolveSlotPrincipals : SandboxSlotTestWiring.ResolveSyntheticPrincipals,
            readActiveProcessCount : readActiveProcessCount,
            confirmWholeTreeExit : confirmWholeTreeExit,
            onHandshakeAccepted : onHandshakeAccepted);

        var plan = new PreparedProcessExecution("cmd.exe", ["/c", "whoami"], workspace, 30, false, null)
        {
            GrantScope = grantReadRoots is null
                ? SandboxGrantScope.Empty
                : new SandboxGrantScope
                {
                    ReadRoots          = grantReadRoots,
                    WriteRoots         = [],
                    MetadataWritePaths = []
                }
        };
        return new SlotHarness
        {
            Home          = home,
            Policy        = policy,
            Pool          = pool,
            Launcher      = launcher,
            Validations   = validations,
            Backend       = backend,
            Setup         = setup,
            Plan          = plan,
            Workspace     = workspace,
            TempRoot      = tempRoot,
            StdoutCapture = stdoutCapture
        };
    }

    private static Func<Stream, Stream, CancellationToken, Task> SpawnAcknowledgingRunner(
        TaskCompletionSource<RunnerSpawnRequest>? spawnSeen = null) =>
        async (downstream, upstream, end) =>
        {
            var frame = await RunnerFrameCodec.ReadFrameAsync(downstream, end).ConfigureAwait(false);
            if (spawnSeen is not null && frame is not null)
                spawnSeen.TrySetResult(RunnerFrameCodec.ParsePayload<RunnerSpawnRequest>(frame));
            await RunnerFrameCodec.WriteFrameAsync(upstream, "spawn_ready", new RunnerSpawnReady { ProcessId = 41 }, end)
                                   .ConfigureAwait(false);
            await RunnerFrameCodec.WriteFrameAsync(upstream, "exit",
                                                   new RunnerExitPayload { ExitCode = 0, TimedOut = false }, end)
                                   .ConfigureAwait(false);
        };

    /// <summary>
    ///     <para>
    ///         已投递 spawn_request 后回写 spawn_ready、随后不再自行退出的 runner：握手成功后主机不再收到任何帧，
    ///         取消时机由后端握手成功钩子确定性驱动，用于覆盖 spawn 之后取消的收尾语义。
    ///     </para>
    ///     <para>
    ///         A runner that acknowledges spawn_request with spawn_ready and then never exits on its own: the host
    ///         receives no further frames after the handshake, and cancellation is driven deterministically by the
    ///         backend's handshake-accepted hook, covering teardown after cancellation once spawn has started.
    ///     </para>
    /// </summary>
    private static Func<Stream, Stream, CancellationToken, Task> SpawnThenHangRunner() =>
        async (downstream, upstream, end) =>
        {
            await RunnerFrameCodec.ReadFrameAsync(downstream, end).ConfigureAwait(false);
            await RunnerFrameCodec.WriteFrameAsync(upstream, "spawn_ready", new RunnerSpawnReady { ProcessId = 61 }, end)
                                   .ConfigureAwait(false);
            await Task.Delay(Timeout.InfiniteTimeSpan, end).ConfigureAwait(false);
        };

    private static Task<ProcessExecutionResult> ExecuteAsync(
        SlotHarness harness, CancellationToken cancellationToken = default) =>
        harness.Backend.ExecuteAsync(harness.Plan, harness.StdoutCapture ?? new RecordingOutputCapture(),
                                     new RecordingOutputCapture(), cancellationToken);

    private static AuthorizedReadWindowHome CaptureWindowHome(SlotHarness harness)
    {
        var captured = AuthorizedReadDisableFile.TryCaptureCanonicalHomeIdentity(harness.Home.Components.SandboxHome);
        Assert.That(captured, Is.Not.Null, "the temporary sandbox home identity must be capturable");
        return new AuthorizedReadWindowHome(captured!.Value.FinalPath, captured.Value.VolumeSerialNumber,
                                            captured.Value.FileIdHex);
    }

    private static SandboxCapabilitySids ReadCapabilitySidTable(string sandboxHome) =>
        JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(sandboxHome, "cap_sid")),
                                   WindowsSandboxJsonContext.Default.SandboxCapabilitySids) ??
        throw new InvalidOperationException("The capability SID table could not be read.");

    private static string DenyReadPath() =>
        Path.Combine(Path.GetTempPath(), "tinyharness-slot-wiring-deny-" + Guid.NewGuid().ToString("N"));

    [Test]
    public async Task Execute_OrdinaryExecution_ValidatesSlotOnceAndUsesBackgroundProcessTree()
    {
        if (!OperatingSystem.IsWindows()) return;

        var spawnSeen = new TaskCompletionSource<RunnerSpawnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = CreateHarness(SpawnAcknowledgingRunner(spawnSeen), () => SandboxProcessTreeJob.Create());
        var result = await ExecuteAsync(harness);

        var spawn = await spawnSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0));
            // spawn 前恰好校验一次，实参就是本次租约的槽位与其它槽位 capability SID。
            Assert.That(harness.Validations, Has.Count.EqualTo(1));
            Assert.That(harness.Validations[0].Slot, Is.SameAs(harness.Slot));
            Assert.That(harness.Validations[0].Foreign.Select(sid => sid.Value),
                        Is.EqualTo(harness.Lease.ForeignCapabilitySids.Select(sid => sid.Value)));
            // 普通 Shell 走 Background 外层 Job。
            Assert.That(harness.Launcher.LastRequest!.ProcessTreeMode, Is.EqualTo(SandboxProcessTreeMode.Background));
            // 可写执行的 cap_sids 末尾是本槽位 capability SID。
            Assert.That(spawn.CapabilitySids[^1], Is.EqualTo(SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid));
            // 池按默认有界期限获取，主体含沙箱账户与两个共享组。
            Assert.That(harness.Pool.AcquireCalls, Is.EqualTo(1));
            Assert.That(harness.Pool.LastWaitTimeout,
                        Is.EqualTo(SandboxRuntimeTempSlotPool.DefaultAcquireWaitTimeout));
            Assert.That(harness.Pool.LastPrincipals!.SandboxAccountSids.Select(sid => sid.Value),
                        Is.EqualTo(new[] { AccountSid }));
            Assert.That(harness.Pool.LastPrincipals.SandboxSharedSids.Select(sid => sid.Value),
                        Is.EqualTo(SandboxSlotTestWiring.SharedSids.Select(sid => sid.Value)));
            // 空外层 Job 已被回收，租约按"证据充分"恰好终结一次。
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
            Assert.That(harness.Lease.Concluded, Is.True);
            Assert.That(harness.Lease.DisposeCalls, Is.Zero, "a finalized lease must not need the safety net");
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
        });
    }

    [Test]
    public async Task Execute_ReadOnlyExecutionWithConfiguredWriteRoots_NeverAppendsTheSlotCapabilitySid()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 生产形态：只读策略由 planner 带入 nuget/tools 等 additional write roots，UsesWriteCapabilities 因此为 true；
        // 该形态下仍绝不允许追加槽位写 SID，否则只读令牌会拿到槽位可写目录的写权限。
        var nugetRoot = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tinyharness-slot-nuget-" + Guid.NewGuid().ToString("N"))).FullName;
        var toolsRoot = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tinyharness-slot-tools-" + Guid.NewGuid().ToString("N"))).FullName;
        var spawnSeen = new TaskCompletionSource<RunnerSpawnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = CreateHarness(SpawnAcknowledgingRunner(spawnSeen), () => SandboxProcessTreeJob.Create(),
                                          kind : SandboxPolicyKind.ReadOnly,
                                          additionalWriteRoots : [nugetRoot, toolsRoot]);
        try
        {
            var result = await ExecuteAsync(harness);
            var spawn  = await spawnSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var table  = ReadCapabilitySidTable(harness.Home.Components.SandboxHome);
            var expected = harness.Policy.EffectiveWriteRoots
                                  .Select(root => table.WritableRootByPath[
                                              SandboxCapabilitySidStore.CanonicalRootKey(root)])
                                  .ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(result.ExitCode, Is.EqualTo(0));
                // 前提锁定：该形态确实是"有写根"的只读策略（防止未来退化成空写根而让本用例必然通过）。
                Assert.That(harness.Policy.UsesWriteCapabilities, Is.True,
                            "the production read-only policy carries additional write roots");
                Assert.That(harness.Policy.EffectiveWriteRoots, Has.Count.EqualTo(2));
                // (a) cap_sids 恰为这些既有写根解析出的 SID 集合（顺序一致，无增无减）。
                Assert.That(spawn.CapabilitySids, Is.EqualTo(expected));
                // (b) 绝不含本槽位 capability SID。
                Assert.That(spawn.CapabilitySids, Does.Not.Contain(harness.Lease.CapabilitySid.Value));
                Assert.That(spawn.CapabilitySids, Does.Not.Contain(SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid));
                // 槽位仍按有证据的路径正常回收。
                Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
            });
        }
        finally
        {
            TryDeleteDirectory(nugetRoot);
            TryDeleteDirectory(toolsRoot);
        }
    }

    [Test]
    public async Task Execute_ReadOnlyExecutionWithoutWriteRoots_UsesTheSingleReadOnlySid()
    {
        if (!OperatingSystem.IsWindows()) return;

        var spawnSeen = new TaskCompletionSource<RunnerSpawnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = CreateHarness(SpawnAcknowledgingRunner(spawnSeen), () => SandboxProcessTreeJob.Create(),
                                          kind : SandboxPolicyKind.ReadOnly);
        var result = await ExecuteAsync(harness);
        var spawn  = await spawnSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var table  = ReadCapabilitySidTable(harness.Home.Components.SandboxHome);

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0));
            // 对照：没有 additional write roots 的只读策略只有 readonly SID，且绝不追加槽位 SID。
            Assert.That(harness.Policy.UsesWriteCapabilities, Is.False);
            Assert.That(spawn.CapabilitySids, Has.Count.EqualTo(1));
            Assert.That(spawn.CapabilitySids[0], Is.EqualTo(table.ReadOnly));
            Assert.That(spawn.CapabilitySids, Does.Not.Contain(harness.Lease.CapabilitySid.Value));
            Assert.That(harness.Validations, Has.Count.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
        });
    }

    [Test]
    public async Task Execute_AuthorizedWindowExecution_UsesStrictProcessTreeAndTheSameValidationPath()
    {
        if (!OperatingSystem.IsWindows()) return;

        var spawnSeen = new TaskCompletionSource<RunnerSpawnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var denyPath  = DenyReadPath();
        using var harness = CreateHarness(SpawnAcknowledgingRunner(spawnSeen), () => SandboxProcessTreeJob.Create(),
                                          denyReadPaths : [denyPath], grantReadRoots : [denyPath]);
        var windowHome = CaptureWindowHome(harness);
        ProcessExecutionResult result;
        using (AuthorizedReadWindowContext.Enter(windowHome))
            result = await ExecuteAsync(harness);

        var spawn = await spawnSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0));
            Assert.That(harness.Launcher.LastRequest!.ProcessTreeMode, Is.EqualTo(SandboxProcessTreeMode.Strict));
            Assert.That(harness.Validations, Has.Count.EqualTo(1));
            Assert.That(harness.Validations[0].Slot, Is.SameAs(harness.Slot));
            Assert.That(spawn.CapabilitySids[^1], Is.EqualTo(SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid));
            // 空外层 Job 的整树退出已确认，租约回收。
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
        });
    }

    [Test]
    public async Task Execute_AuthorizedWindowWithoutProcessTree_ThrowsUncertainAndRetainsTheSlot()
    {
        if (!OperatingSystem.IsWindows()) return;

        var denyPath = DenyReadPath();
        using var harness = CreateHarness(SpawnAcknowledgingRunner(), processTree : null,
                                          denyReadPaths : [denyPath], grantReadRoots : [denyPath]);
        var windowHome = CaptureWindowHome(harness);

        using (AuthorizedReadWindowContext.Enter(windowHome))
        {
            var error = await TestAssert.ThrowsAsync<ToolExecutionUncertainException>(() => ExecuteAsync(harness));

            Assert.Multiple(() =>
            {
                TestAssert.Contains("outer job is unavailable", error!.Message, StringComparison.Ordinal);
                // 没有整树证据：租约按"证据不足"恰好终结一次并保留。
                Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
                Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.False);
                Assert.That(harness.Lease.Concluded, Is.True);
                Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
                Assert.That(harness.Launcher.LastRequest!.ProcessTreeMode, Is.EqualTo(SandboxProcessTreeMode.Strict));
            });
        }
    }

    [Test]
    public async Task Execute_StrictSpawnThenCancellation_ConfirmsWholeTreeAndReclaimsBeforeRethrowingCancellation()
    {
        if (!OperatingSystem.IsWindows()) return;

        var denyPath          = DenyReadPath();
        var handshakeAccepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmCalls      = 0;
        using var harness = CreateHarness(SpawnThenHangRunner(), () => SandboxProcessTreeJob.Create(),
                                          denyReadPaths : [denyPath], grantReadRoots : [denyPath],
                                          confirmWholeTreeExit : (_, _) =>
                                          {
                                              Interlocked.Increment(ref confirmCalls);
                                              return Task.CompletedTask;
                                          },
                                          onHandshakeAccepted : () => handshakeAccepted.TrySetResult(true));
        var windowHome = CaptureWindowHome(harness);
        using var cts  = new CancellationTokenSource();
        using (AuthorizedReadWindowContext.Enter(windowHome))
        {
            var execution = ExecuteAsync(harness, cts.Token);
            // 后端在握手成功后、进入会话主体读循环前触发 onHandshakeAccepted：WaitAsync 已返回，取消不会再落回握手期。
            await handshakeAccepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // spawn 之后取消：C2 必须先确认整树退出再回收，且取消语义原样保留。
            cts.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(() => execution);
        }

        Assert.Multiple(() =>
        {
            Assert.That(confirmCalls, Is.EqualTo(1), "a strict execution must confirm whole-tree exit after spawn");
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
        });
    }

    [Test]
    public async Task Execute_StrictSpawnThenCancellationWithUnconfirmedWholeTreeExit_RetainsTheSlot()
    {
        if (!OperatingSystem.IsWindows()) return;

        var denyPath          = DenyReadPath();
        var handshakeAccepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = CreateHarness(SpawnThenHangRunner(), () => SandboxProcessTreeJob.Create(),
                                          denyReadPaths : [denyPath], grantReadRoots : [denyPath],
                                          confirmWholeTreeExit : (_, _) =>
                                              throw new ToolExecutionUncertainException(
                                                  "simulated unconfirmed whole-tree exit"),
                                          onHandshakeAccepted : () => handshakeAccepted.TrySetResult(true));
        var windowHome = CaptureWindowHome(harness);
        using var cts  = new CancellationTokenSource();
        ToolExecutionUncertainException? error = null;
        using (AuthorizedReadWindowContext.Enter(windowHome))
        {
            var execution = ExecuteAsync(harness, cts.Token);
            // 同样先等到 onHandshakeAccepted 确定性信号（WaitAsync 已彻底返回），再取消。
            await handshakeAccepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            error = await TestAssert.ThrowsAsync<ToolExecutionUncertainException>(() => execution);
        }

        Assert.Multiple(() =>
        {
            // 确认失败：原始取消作为 inner 保留，租约保留（协调器据此落回收未知禁用）。
            TestAssert.Contains("whole process tree exit could not be confirmed", error!.Message, StringComparison.Ordinal);
            Assert.That(error.InnerException, Is.InstanceOf<OperationCanceledException>());
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.False);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        });
    }

    [Test]
    public async Task Execute_BackgroundExecutionWithLiveDescendants_HandsOffToBackgroundTracking()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(SpawnAcknowledgingRunner(), () => SandboxProcessTreeJob.Create(),
                                          readActiveProcessCount : _ => 2);
        var result = await ExecuteAsync(harness);

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0));
            // 有存活后代：必须移交后台追踪，backend 之后不得再 Retire/Dispose 该租约。
            Assert.That(harness.Lease.HandOffCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.HandedOffTree, Is.Not.Null);
            Assert.That(harness.Lease.RetireCalls, Is.Zero);
            Assert.That(harness.Lease.DisposeCalls, Is.Zero);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.BackgroundOccupied));
            Assert.That(harness.Lease.Concluded, Is.True);
        });
    }

    [Test]
    public async Task Execute_BackgroundExecutionWithNoDescendants_ReclaimsTheSlot()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(SpawnAcknowledgingRunner(), () => SandboxProcessTreeJob.Create(),
                                          readActiveProcessCount : _ => 0);
        var result = await ExecuteAsync(harness);

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0));
            Assert.That(harness.Lease.HandOffCalls, Is.Zero);
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
        });
    }

    [Test]
    public async Task Execute_SlotContractValidationFailure_ThrowsStartExceptionWithoutLaunchAndReclaimsTheSlot()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(
            SpawnAcknowledgingRunner(), () => SandboxProcessTreeJob.Create(),
            validateSlotOverride : (slot, _) =>
                throw new SandboxRuntimeTempSlotException(slot.Directory, ["simulated tampered DACL"]));

        var error = await TestAssert.ThrowsAsync<ProcessExecutionStartException>(() => ExecuteAsync(harness));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("pre-spawn contract validation", error!.Message, StringComparison.Ordinal);
            TestAssert.Contains(harness.Slot.Directory, error.Message, StringComparison.Ordinal);
            Assert.That(harness.Launcher.LastRequest, Is.Null, "the command must never start after a failed validation");
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
            Assert.That(harness.Lease.Concluded, Is.True);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
        });
    }

    [Test]
    public async Task Execute_SlotValidationThrowingBareWin32Exception_IsWrappedAsStartFailure()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 真实校验器在槽位目录被删/ACL 拒绝时会抛裸 Win32 异常：必须按启动期失败包装而不是泄漏成未处理异常。
        using var harness = CreateHarness(
            SpawnAcknowledgingRunner(), () => SandboxProcessTreeJob.Create(),
            validateSlotOverride : (_, _) => throw new Win32Exception(5, "simulated access denied"));

        var error = await TestAssert.ThrowsAsync<ProcessExecutionStartException>(() => ExecuteAsync(harness));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("could not be validated before spawn", error!.Message, StringComparison.Ordinal);
            Assert.That(error.InnerException, Is.InstanceOf<Win32Exception>());
            Assert.That(harness.Launcher.LastRequest, Is.Null);
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
        });
    }

    [Test]
    public async Task Execute_PoolExhausted_ThrowsStartExceptionPreservingCapacityInUseAndRetainedCounts()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(SpawnAcknowledgingRunner(), () => SandboxProcessTreeJob.Create());
        harness.Pool.ThrowOnAcquire = new SandboxRuntimeTempSlotPoolExhaustedException(
            harness.Home.Components.SandboxHome, capacity : 4, inUseCount : 3, retainedCount : 2,
            TimeSpan.FromSeconds(60));

        var error = await TestAssert.ThrowsAsync<ProcessExecutionStartException>(() => ExecuteAsync(harness));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("capacity 4", error!.Message, StringComparison.Ordinal);
            TestAssert.Contains("in use 3", error.Message, StringComparison.Ordinal);
            TestAssert.Contains("retained 2", error.Message, StringComparison.Ordinal);
            Assert.That(harness.Pool.AcquireCalls, Is.EqualTo(1));
            Assert.That(harness.Launcher.LastRequest, Is.Null, "pool exhaustion must not reach the launcher");
            Assert.That(harness.Validations, Is.Empty);
        });
    }

    [Test]
    public async Task Execute_LaunchFailure_ThrowsStartExceptionAndFinalizesTheLeaseExactlyOnce()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(
            SpawnAcknowledgingRunner(), () => SandboxProcessTreeJob.Create(),
            launchError : new IOException("simulated runner launch failure"));

        var error = await TestAssert.ThrowsAsync<ProcessExecutionStartException>(() => ExecuteAsync(harness));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("simulated runner launch failure", error!.Message, StringComparison.Ordinal);
            // 启动失败且已确认外层树退出：租约回收，不多不少一次。
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
            Assert.That(harness.Lease.DisposeCalls, Is.Zero);
            Assert.That(harness.Lease.Concluded, Is.True);
        });
    }

    [Test]
    public async Task Execute_CancelledLaunch_PropagatesCancellationAndFinalizesTheLeaseExactlyOnce()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(
            SpawnAcknowledgingRunner(), () => SandboxProcessTreeJob.Create(),
            launchError : new OperationCanceledException("simulated cancellation during launch"));

        await Assert.CatchAsync<OperationCanceledException>(() => ExecuteAsync(harness));

        Assert.Multiple(() =>
        {
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1), "exactly one finalization on the cancellation path");
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
            Assert.That(harness.Lease.DisposeCalls, Is.Zero);
            Assert.That(harness.Lease.Concluded, Is.True);
        });
    }

    [Test]
    public async Task Execute_RetireFailure_KeepsTheCommandResultAndRunsTheSafetyNetOnce()
    {
        if (!OperatingSystem.IsWindows()) return;

        var spawnSeen = new TaskCompletionSource<RunnerSpawnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = CreateHarness(SpawnAcknowledgingRunner(spawnSeen), () => SandboxProcessTreeJob.Create());
        // 回收失败：租约终结抛错（真实租约内部已落 Retained），后端必须保留命令结果而不上抛终结异常。
        harness.Pool.LeaseThrowOnRetire = new IOException("simulated reclamation failure");

        var result = await ExecuteAsync(harness);

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0), "a finalization failure must not replace the command result");
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.DisposeCalls, Is.EqualTo(1), "the safety net runs once after a failed retirement");
            Assert.That(harness.Lease.Concluded, Is.True);
        });
    }

    /// <summary>
    ///     <para>握手成功后立刻断管道且不发 exit 帧的 runner：会话以"缺失 exit"的不确定性终态结束（spawn 之后）。</para>
    ///     <para>
    ///         A runner that drops the pipe right after spawn_ready without an exit frame, ending the session with the
    ///         uncertainty of a missing exit verdict after spawn.
    ///     </para>
    /// </summary>
    private static Func<Stream, Stream, CancellationToken, Task> SpawnThenCloseWithoutExitFrameRunner() =>
        async (downstream, upstream, end) =>
        {
            await RunnerFrameCodec.ReadFrameAsync(downstream, end).ConfigureAwait(false);
            await RunnerFrameCodec.WriteFrameAsync(upstream, "spawn_ready", new RunnerSpawnReady { ProcessId = 71 }, end)
                                   .ConfigureAwait(false);
            upstream.Dispose();
        };

    [Test]
    public async Task Execute_LaunchThrowsUncertain_RetainsTheSlotWithoutReclaiming()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(
            SpawnAcknowledgingRunner(),
            launchError : new ToolExecutionUncertainException("launcher tree exit unconfirmed"));

        var error = await TestAssert.ThrowsAsync<ToolExecutionUncertainException>(() => ExecuteAsync(harness));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("launcher tree exit unconfirmed", error!.Message, StringComparison.Ordinal);
            // launcher 已挂载/恢复 runner 但无法确认整树退出：本分支虽未投递 spawn_request，仍必须 Retain(false)，
            // 绝不能因为"没有沙箱进程进入"就宣称整树已退出。
            Assert.That(harness.Launcher.LastRequest, Is.Null);
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.False);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        });
    }

    [Test]
    public async Task Execute_BackgroundActiveProcessQueryFailure_RetainsTheSlot()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(SpawnAcknowledgingRunner(), () => SandboxProcessTreeJob.Create(),
                                          readActiveProcessCount : _ => -1);
        var result = await ExecuteAsync(harness);

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0));
            // 查询失败即证据不足：绝不把"查不到"当成 0，也绝不移交后台追踪。
            Assert.That(harness.Lease.HandOffCalls, Is.Zero);
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.False);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        });
    }

    [Test]
    public async Task Execute_StrictUncertainFailureWithConfirmedTreeExit_RethrowsUncertainAndReclaims()
    {
        if (!OperatingSystem.IsWindows()) return;

        var denyPath = DenyReadPath();
        var confirmCalls = 0;
        using var harness = CreateHarness(
            SpawnThenCloseWithoutExitFrameRunner(), () => SandboxProcessTreeJob.Create(),
            denyReadPaths : [denyPath], grantReadRoots : [denyPath],
            confirmWholeTreeExit : (_, _) =>
            {
                Interlocked.Increment(ref confirmCalls);
                return Task.CompletedTask;
            });
        var windowHome = CaptureWindowHome(harness);
        ToolExecutionUncertainException? error;
        using (AuthorizedReadWindowContext.Enter(windowHome))
            error = await TestAssert.ThrowsAsync<ToolExecutionUncertainException>(() => ExecuteAsync(harness));

        Assert.Multiple(() =>
        {
            // 有确认证据时以确认结果为准（回收）；但原始不确定性仍必须上抛，绝不降级为成功。
            Assert.That(confirmCalls, Is.EqualTo(1), "a strict execution must confirm whole-tree exit after spawn");
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Free));
            TestAssert.Contains("exit frame", error!.Message, StringComparison.Ordinal);
        });
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
