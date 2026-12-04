using System.Runtime.Versioning;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         C2 边界测试：授权协调器的入口恢复（<c>RecoverInsideWindowAsync</c>）、退出恢复与正常授权执行都不触碰槽位
///         池——恢复/恢复刷新只做 ACL 重同步，槽位只由内层命令执行获取；严格收尾无法确认整树退出时把租约保留并让
///         协调器持久化 <see cref="AuthorizedReadDisableKind.ReclamationUncertain" /> 禁用。全部离线，不启动真实进程。
///     </para>
///     <para>
///         C2 boundary tests: the coordinator's entry recovery (<c>RecoverInsideWindowAsync</c>), exit restore, and a
///         normal authorized execution never touch the slot pool — the recovery/restore refreshes only resynchronize
///         ACLs and only the inner command execution acquires a slot; when a strict teardown cannot confirm whole-tree
///         exit the lease is retained and the coordinator persists the
///         <see cref="AuthorizedReadDisableKind.ReclamationUncertain" /> disable state. Everything runs offline without
///         starting real processes.
///     </para>
/// </summary>
[TestFixture]
[SupportedOSPlatform("windows")]
public class AuthorizedReadCoordinatorSlotBoundaryTests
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

    [SupportedOSPlatform("windows")]
    private sealed class CoordinatorHarness : IDisposable
    {
        public required SandboxTestHome               Home        { get; init; }
        public required FakeRuntimeTempSlotPool       Pool        { get; init; }
        public required ProcessTreeFakeRunnerLauncher Launcher    { get; init; }
        public required FakeSetupInvoker              Restore     { get; init; }
        public required AuthorizedReadDisableFile     Store       { get; init; }
        public required AuthorizedReadCoordinator     Coordinator { get; init; }
        public required PreparedProcessExecution      Plan        { get; init; }
        public required string                        Workspace   { get; init; }
        public required string                        TempRoot    { get; init; }

        /// <summary>
        ///     <para>最近一次获取的租约。</para>
        ///     <para>The lease from the latest acquisition.</para>
        /// </summary>
        public FakeRuntimeTempSlotLease Lease =>
            Pool.Lease ?? throw new InvalidOperationException("The slot pool never returned a lease.");

        public void Dispose()
        {
            // 临时目录与外层 Job 都由 harness 兜底释放（Job 已 detach/已释放时 Dispose 幂等）。
            Home.Dispose();
            TryDeleteDirectory(Workspace);
            TryDeleteDirectory(TempRoot);
            foreach (var tree in Launcher.CreatedTrees) tree.Dispose();
        }
    }

    private static CoordinatorHarness CreateHarness(
        Func<SandboxProcessTreeJob?>? processTree                              = null,
        Func<SandboxProcessTreeJob, CancellationToken, Task>? confirmWholeTreeExit = null,
        Func<SandboxProcessTreeJob, int>?                     readActiveProcessCount = null)
    {
        var home = new SandboxTestHome();
        // 工作区与 TEMP 位于沙箱 home 之外：home 内的 runtime-tmp-v2 容器受保护，覆盖它的写根会被组合期拒绝。
        var workspace = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tinyharness-slot-ws-" + Guid.NewGuid().ToString("N"))).FullName;
        var tempRoot = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tinyharness-slot-tmp-" + Guid.NewGuid().ToString("N"))).FullName;
        var sandboxHome       = home.Components.SandboxHome;
        var denyDirectory     = Directory.CreateDirectory(Path.Combine(workspace, "sensitive")).FullName;
        var targetEnvironment = new Dictionary<string, string> { ["TEMP"] = tempRoot };
        var policy = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite, workspace, targetEnvironment)
                                          with { DenyReadPaths = [denyDirectory] };

        // 真实槽位按需初始化（首次获取时）：入口恢复/退出恢复用例从不获取槽位，因此不需要创建真实 ACL。
        var pool = new FakeRuntimeTempSlotPool(sandboxHome)
        {
            SlotFactory = slotHome => SandboxRuntimeTempSlotInitializer.Initialize(
                slotHome, 0, SandboxRuntimeTempSlotTestSupport.CreateSpec())
        };
        var launcher = new ProcessTreeFakeRunnerLauncher
        {
            RunnerBody         = SpawnAcknowledgingRunner(),
            ProcessTreeFactory = processTree
        };
        var backend = new WindowsSandboxBackend(
            home.Components, policy, targetEnvironment,
            // 本用例不涉及槽位环境覆盖：按构造契约显式传空覆盖层。
            slotEnvironmentExtras : new Dictionary<string, string>(),
            knownSecrets : null, setupInvoker : new FakeSetupInvoker(),
            credentialSource : new FakeCredentialSource(), capabilitySidStore : null,
            desktopFactory : new FakeDesktopFactory(), runnerLauncher : launcher,
            limits : TestLimits, allowNullDeviceAccess : _ => { },
            validateWriteAcls : (_, _) => Task.CompletedTask,
            validateReadRootReadiness : (_, _) => Task.CompletedTask,
            standingNetworkAccessEnabled : false,
            proxyEnvironment : null,
            denyReadRefreshGate : new ScriptedDenyReadGate(),
            inspectOnlineAccount : null,
            slotPoolFactory : _ => pool,
            resolveSlotPrincipals : SandboxSlotTestWiring.ResolveSyntheticPrincipals,
            readActiveProcessCount : readActiveProcessCount,
            confirmWholeTreeExit : confirmWholeTreeExit);

        var restore = new FakeSetupInvoker();
        // 禁用状态落到 TEMP 下的独立目录：避免测试写真实 %LocalAppData% 或落在沙箱写根内。
        var store = new AuthorizedReadDisableFile(home.Components, Path.Combine(tempRoot, "authorized-read-state"));
        var coordinator = new AuthorizedReadCoordinator(
            backend, home.Components, policy,
            restoreInvoker : restore,
            windowLock : new ScriptedWindowLock(),
            disableStore : store,
            capabilityProbe : _ => Task.FromResult<uint>(WindowsSandboxComponents.AuthorizedSetupVersion),
            postRefreshValidation : (_, _) => Task.CompletedTask,
            denyReadRefreshGate : new ScriptedDenyReadGate());

        var plan = new PreparedProcessExecution("cmd.exe", ["/c", "whoami"], workspace, 30, false, null)
        {
            GrantScope = new SandboxGrantScope
            {
                ReadRoots          = [denyDirectory],
                WriteRoots         = [],
                MetadataWritePaths = []
            }
        };
        return new CoordinatorHarness
        {
            Home        = home,
            Pool        = pool,
            Launcher    = launcher,
            Restore     = restore,
            Store       = store,
            Coordinator = coordinator,
            Plan        = plan,
            Workspace   = workspace,
            TempRoot    = tempRoot
        };
    }

    private static Func<Stream, Stream, CancellationToken, Task> SpawnAcknowledgingRunner() =>
        async (downstream, upstream, end) =>
        {
            await RunnerFrameCodec.ReadFrameAsync(downstream, end).ConfigureAwait(false);
            await RunnerFrameCodec.WriteFrameAsync(upstream, "spawn_ready", new RunnerSpawnReady { ProcessId = 73 }, end)
                                   .ConfigureAwait(false);
            await RunnerFrameCodec.WriteFrameAsync(upstream, "exit",
                                                   new RunnerExitPayload { ExitCode = 0, TimedOut = false }, end)
                                   .ConfigureAwait(false);
        };

    private static Task<ProcessExecutionResult> ExecuteAuthorizedAsync(CoordinatorHarness harness) =>
        harness.Coordinator.ExecuteAsync(harness.Plan, new RecordingOutputCapture(), new RecordingOutputCapture(),
                                         CancellationToken.None);

    [Test]
    public async Task Execute_EntryRecoveryAndExitRestore_NeverAcquireASlot()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(() => SandboxProcessTreeJob.Create());
        // 未就绪的 home 让内层命令在 preflight 就 fail-closed：整轮只剩入口恢复与退出恢复两次 refresh。
        File.Delete(harness.Home.Components.MarkerPath);
        await harness.Store.DisableAsync("restore failed: earlier window", CancellationToken.None);

        var error = await TestAssert.ThrowsAsync<ProcessExecutionStartException>(
            () => ExecuteAuthorizedAsync(harness));
        var state = await harness.Store.ReadStateAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            TestAssert.Contains("not ready", error!.Message, StringComparison.Ordinal);
            // 入口恢复与退出恢复都不得触碰槽位池。
            Assert.That(harness.Pool.AcquireCalls, Is.Zero,
                        "entry recovery and exit restore must never acquire a slot");
            Assert.That(harness.Launcher.LastRequest, Is.Null, "the inner command never reached the launcher");
            // 入口恢复 refresh + 退出恢复 refresh 都已执行，证明这两条路径确实跑过。
            Assert.That(harness.Restore.RefreshPayloads, Has.Count.GreaterThanOrEqualTo(1));
            Assert.That(state.Disabled, Is.False, "a successful recovery clears the persisted disable state");
        });
    }

    [Test]
    public async Task Execute_NormalAuthorizedExecution_AcquiresExactlyOnceAndExitRestoreAddsNone()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness(() => SandboxProcessTreeJob.Create());
        var result = await ExecuteAuthorizedAsync(harness);
        var state  = await harness.Store.ReadStateAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0));
            // 只有内层命令执行获取槽位；入口恢复与退出恢复不获取。
            Assert.That(harness.Pool.AcquireCalls, Is.EqualTo(1));
            Assert.That(harness.Restore.RefreshPayloads, Has.Count.EqualTo(1), "only the exit restore refresh runs");
            Assert.That(harness.Launcher.LastRequest!.ProcessTreeMode, Is.EqualTo(SandboxProcessTreeMode.Strict));
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.True);
            Assert.That(state.Disabled, Is.False);
        });
    }

    [Test]
    public async Task Execute_StrictReclamationWithoutProcessTree_RetainsTheSlotAndDisablesAuthorizedReads()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var harness = CreateHarness();

        var error = await TestAssert.ThrowsAsync<ToolExecutionUncertainException>(
            () => ExecuteAuthorizedAsync(harness));
        var state = await harness.Store.ReadStateAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            TestAssert.Contains("outer job is unavailable", error!.Message, StringComparison.Ordinal);
            // 没有整树证据：租约保留且只终结一次。
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.False);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            // 协调器负责持久化"回收未知"禁用，阻止后续授权执行。
            Assert.That(state.Disabled, Is.True);
            Assert.That(state.ActiveEntries.Select(entry => entry.Kind),
                        Does.Contain(AuthorizedReadDisableKind.ReclamationUncertain));
        });
    }

    [Test]
    public async Task Execute_StrictUnconfirmedWholeTreeExit_RetainsTheSlotAndDisablesAuthorizedReads()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Strict 成功但整树确认抛不确定性：必须保留槽位，并让协调器落"回收未知"禁用。
        using var harness = CreateHarness(
            () => SandboxProcessTreeJob.Create(),
            confirmWholeTreeExit : (_, _) =>
                throw new ToolExecutionUncertainException("simulated unconfirmed whole-tree exit"));

        var error = await TestAssert.ThrowsAsync<ToolExecutionUncertainException>(
            () => ExecuteAuthorizedAsync(harness));
        var state = await harness.Store.ReadStateAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            TestAssert.Contains("whole process tree exit could not be confirmed", error!.Message,
                                StringComparison.Ordinal);
            Assert.That(harness.Lease.RetireCalls, Is.EqualTo(1));
            Assert.That(harness.Lease.RetireArguments[0].WholeTreeExitConfirmed, Is.False);
            Assert.That(harness.Lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            Assert.That(state.Disabled, Is.True);
            Assert.That(state.ActiveEntries.Select(entry => entry.Kind),
                        Does.Contain(AuthorizedReadDisableKind.ReclamationUncertain));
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
