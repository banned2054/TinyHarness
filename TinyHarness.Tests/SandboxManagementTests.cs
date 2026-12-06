using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Cli.Commands;
using TinyHarness.Cli.Exceptions;
using TinyHarness.Cli.Models;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         sandbox 管理入口：sandbox status（严格只读）与 sandbox provision（显式机器级修改）的 parser、
///         CLI 命令与 Core provisioner 测试。全部离线：不启动真实 setup.exe、不触发 UAC、不修改机器
///         账户/ACL/注册表/防火墙；提权执行用 fake elevator 模拟。
///     </para>
///     <para>
///         Sandbox management-entry tests: the parser, the CLI command, and the Core
///         provisioner for sandbox status (strictly read-only) and sandbox
///         provision (the explicit machine-level mutation). Everything is offline:
///         no real setup.exe, no UAC, no machine account/ACL/registry/firewall
///         changes; elevation is simulated with a fake elevator.
///     </para>
/// </summary>
public sealed class SandboxManagementTests
{
    // ---- Parser ----

    [Test]
    public void Sandbox_BareVerb_IsAUsageError()
    {
        var error = TestAssert.Throws<CliUsageException>(() => CommandLine.Parse(["sandbox"]));

        TestAssert.Contains("status", error.Usage, StringComparison.Ordinal);
        TestAssert.Contains("provision", error.Usage, StringComparison.Ordinal);
    }

    [Test]
    public void Sandbox_UnknownSubcommand_IsAUsageError()
    {
        TestAssert.Throws<CliUsageException>(() => CommandLine.Parse(["sandbox", "deploy"]));
    }

    [Test]
    public void SandboxStatus_ParsesWithoutExtraOptions()
    {
        var options = CommandLine.Parse(["sandbox", "status"]);

        Assert.That(options.Kind, Is.EqualTo(CliCommandKind.Sandbox));
        Assert.That(options.Subcommand, Is.EqualTo("status"));
        Assert.That(options.AssumeYes, Is.False);
    }

    [Test]
    public void SandboxProvisionYes_Parses()
    {
        var options = CommandLine.Parse(["sandbox", "provision", "--yes"]);

        Assert.That(options.Kind, Is.EqualTo(CliCommandKind.Sandbox));
        Assert.That(options.Subcommand, Is.EqualTo("provision"));
        Assert.That(options.AssumeYes, Is.True);
    }

    [Test]
    public void SandboxProvision_WithoutYesStillParses()
    {
        var options = CommandLine.Parse(["sandbox", "provision"]);

        Assert.That(options.Kind, Is.EqualTo(CliCommandKind.Sandbox));
        Assert.That(options.Subcommand, Is.EqualTo("provision"));
        Assert.That(options.AssumeYes, Is.False);
    }

    [Test]
    public void SandboxStatusWithYes_IsAUsageError()
    {
        var error = TestAssert.Throws<CliUsageException>(() => CommandLine.Parse(["sandbox", "status", "--yes"]));

        TestAssert.Contains("sandbox status", error.Message, StringComparison.Ordinal);
    }

    [Test]
    public void SandboxHelpFlag_ReturnsTheSandboxHelpTopic()
    {
        var options = CommandLine.Parse(["sandbox", "--help"]);

        Assert.That(options.Kind, Is.EqualTo(CliCommandKind.Help));
        Assert.That(options.HelpTopic, Is.EqualTo("sandbox"));
    }

    // ---- status：严格只读 ----

    [Test]
    public async Task Status_UnconfiguredPrintsGuidanceAndExitsZero()
    {
        using var fixture = new CliFixture();

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "status"]),
                                                       CancellationToken.None);

        Assert.That(result, Is.EqualTo(0));
        Assert.That(fixture.Io.Output, Does.Contain("未启用 windowsSandbox"));
        Assert.That(fixture.Io.Output, Does.Contain("settings.windowsSandbox"));
        Assert.That(fixture.Io.Output, Does.Contain("sandbox provision"));
    }

    [Test]
    public async Task Status_BlankSettingsAlsoCountAsUnconfigured()
    {
        using var fixture = new CliFixture();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, new UserConfig
        {
            Settings = new UserConfigSettings { WindowsSandbox = new WindowsSandboxSettings() }
        }, CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "status"]),
                                                       CancellationToken.None);

        Assert.That(result, Is.EqualTo(0));
        Assert.That(fixture.Io.Output, Does.Contain("未启用 windowsSandbox"));
    }

    [Test]
    [NonParallelizable]
    public async Task Status_ReadyHomeExitsZeroWithOkSummary()
    {
        using var home    = new SandboxTestHome();
        using var fixture = new CliFixture();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home, true), CancellationToken.None);

        var previousLookup = WindowsSandboxStateInspector.SharedGroupLookupForTests;
        WindowsSandboxStateInspector.SharedGroupLookupForTests = name =>
            name == SandboxRuntimeTempSlotPrincipalsResolver.SandboxUsersGroupName && OperatingSystem.IsWindows()
                ? new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)
                : null;
        int result;
        try
        {
            result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "status"]),
                                                       CancellationToken.None);
        }
        finally
        {
            WindowsSandboxStateInspector.SharedGroupLookupForTests = previousLookup;
        }

        Assert.That(result, Is.EqualTo(0));
        Assert.That(fixture.Io.Output, Does.Contain("[ok]"));
        Assert.That(fixture.Io.Output,
                    Does.Contain($"setup v{WindowsSandboxComponents.SetupVersion} / ipc v{WindowsSandboxComponents.IpcVersion}"));
        Assert.That(fixture.Io.Output, Does.Contain(home.Components.SetupExecutablePath));
    }

    [Test]
    public async Task Status_BrokenMarkerExitsOneWithFailLines()
    {
        using var home = new SandboxTestHome();
        await File.WriteAllTextAsync(home.Components.MarkerPath, "{\"version\":4}");
        using var fixture = new CliFixture();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "status"]),
                                                       CancellationToken.None);

        Assert.That(result, Is.EqualTo(1));
        Assert.That(fixture.Io.Output, Does.Contain("[fail]"));
        Assert.That(fixture.Io.Output, Does.Contain("4"));
    }

    [Test]
    public async Task Status_MissingMarkerAndComponentsReportEachProblem()
    {
        using var home = new SandboxTestHome();
        File.Delete(home.Components.MarkerPath);
        File.Delete(home.Components.RunnerExecutablePath);
        using var fixture = new CliFixture();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "status"]),
                                                       CancellationToken.None);

        Assert.That(result, Is.EqualTo(1));
        Assert.That(fixture.Io.Output, Does.Contain("runner executable was not found"));
        Assert.That(fixture.Io.Output, Does.Contain("not provisioned"));
    }

    [Test]
    public async Task Status_RelativePathsAreFailLinesNotCrashes()
    {
        using var fixture = new CliFixture();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, new UserConfig
        {
            Settings = new UserConfigSettings
            {
                WindowsSandbox = new WindowsSandboxSettings
                {
                    Enabled              = true,
                    SetupExecutablePath  = "relative\\setup.exe",
                    RunnerExecutablePath = "C:\\sb\\runner.exe",
                    SandboxHome          = "relative\\home"
                }
            }
        }, CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "status"]),
                                                       CancellationToken.None);

        Assert.That(result, Is.EqualTo(1));
        Assert.That(fixture.Io.Output, Does.Contain("setupExecutablePath"));
        Assert.That(fixture.Io.Output, Does.Contain("sandboxHome"));
    }

    [Test]
    [NonParallelizable]
    public async Task Status_ChangesNoFileOrDirectory()
    {
        using var home    = new SandboxTestHome();
        using var fixture = new CliFixture();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home, true), CancellationToken.None);
        var beforeHome    = Snapshot(home.Components.SandboxHome);
        var beforeHomeDir = Snapshot(Path.GetDirectoryName(fixture.UserConfigPath)!);

        var previousLookup = WindowsSandboxStateInspector.SharedGroupLookupForTests;
        WindowsSandboxStateInspector.SharedGroupLookupForTests = name =>
            name == SandboxRuntimeTempSlotPrincipalsResolver.SandboxUsersGroupName && OperatingSystem.IsWindows()
                ? new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)
                : null;
        int result;
        try
        {
            result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "status"]),
                                                       CancellationToken.None);
        }
        finally
        {
            WindowsSandboxStateInspector.SharedGroupLookupForTests = previousLookup;
        }

        Assert.That(result, Is.EqualTo(0));
        Assert.That(Snapshot(home.Components.SandboxHome), Is.EqualTo(beforeHome));
        Assert.That(Snapshot(Path.GetDirectoryName(fixture.UserConfigPath)!), Is.EqualTo(beforeHomeDir));
    }

    [Test]
    public async Task Status_NonWindowsNotesThePlatformLimitation()
    {
        if (OperatingSystem.IsWindows()) return;

        using var home    = new SandboxTestHome();
        using var fixture = new CliFixture();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home, true), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "status"]),
                                                       CancellationToken.None);

        Assert.That(fixture.Io.Output, Does.Contain("不是 Windows"));
    }

    // ---- provision：确认门与校验都在提权之前 ----

    [Test]
    public async Task Provision_NonInteractiveWithoutYes_RefusesWithoutElevation()
    {
        using var home     = new SandboxTestHome();
        using var fixture  = new CliFixture();
        var       elevator = new FakeSetupElevator();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "provision"]),
                                                       CancellationToken.None,
                                                       new WindowsSandboxProvisioner(elevator));

        Assert.That(result, Is.EqualTo(1));
        Assert.That(elevator.Requests, Is.Empty);
        Assert.That(fixture.Io.Output, Does.Contain("--yes"));
        Assert.That(File.Exists(Path.Combine(home.Components.SandboxDirectory, "tinyharness-provision.jsonl")),
                    Is.False);
    }

    [Test]
    public async Task Provision_MissingSetupExecutable_FailsWithoutElevation()
    {
        using var home = new SandboxTestHome();
        File.Delete(home.Components.SetupExecutablePath);
        using var fixture  = new CliFixture();
        var       elevator = new FakeSetupElevator();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "provision", "--yes"]),
                                                       CancellationToken.None,
                                                       new WindowsSandboxProvisioner(elevator));

        Assert.That(result, Is.EqualTo(1));
        Assert.That(elevator.Requests, Is.Empty);
        Assert.That(fixture.Io.Output, Does.Contain("setup executable was not found"));
    }

    [Test]
    public async Task Provision_MissingRequiredSettings_FailsWithClearError()
    {
        using var fixture  = new CliFixture();
        var       elevator = new FakeSetupElevator();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, new UserConfig
        {
            Settings = new UserConfigSettings { WindowsSandbox = new WindowsSandboxSettings { Enabled = true } }
        }, CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "provision", "--yes"]),
                                                       CancellationToken.None,
                                                       new WindowsSandboxProvisioner(elevator));

        Assert.That(result, Is.EqualTo(1));
        Assert.That(elevator.Requests, Is.Empty);
        Assert.That(fixture.Io.Output, Does.Contain("setupExecutablePath"));
    }

    [Test]
    public async Task Provision_OversizedPayloadIsRejectedWithoutElevation()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home     = new SandboxTestHome();
        using var fixture  = new CliFixture();
        var       elevator = new FakeSetupElevator();
        // 足够多的不同绝对写根，把 base64 载荷推过 UAC 位置参数上限（该通道无环境变量分段）。
        var roots = Enumerable.Range(0, 1500)
                              .Select(i => $"C:\\tinyharness-test-roots\\package-cache-{i:D5}\\long-segment")
                              .ToArray();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath,
                                        new UserConfig
                                        {
                                            Settings = new UserConfigSettings
                                            {
                                                WindowsSandbox = SandboxSettings(home) with
                                                {
                                                    AdditionalWriteRoots = roots
                                                }
                                            }
                                        },
                                        CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "provision", "--yes"]),
                                                       CancellationToken.None,
                                                       new WindowsSandboxProvisioner(elevator));

        Assert.That(result, Is.EqualTo(1));
        Assert.That(elevator.Requests, Is.Empty);
        Assert.That(fixture.Io.Output, Does.Contain("additionalWriteRoots"));
    }

    [Test]
    public async Task Provision_SuccessfulElevationReportsReadyAndAppendsAudit()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home     = new SandboxTestHome();
        using var fixture  = new CliFixture();
        var       elevator = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed(0) };
        var sharedGroup = new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid);
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home, true), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "provision", "--yes"]),
                                                       CancellationToken.None,
                                                       new WindowsSandboxProvisioner(elevator, null, null, _ => [sharedGroup]));

        Assert.That(result, Is.EqualTo(0));
        var request = TestAssert.Single(elevator.Requests);
        Assert.That(request.Components.SetupExecutablePath, Is.EqualTo(home.Components.SetupExecutablePath));
        Assert.That(request.Components.SandboxHome, Is.EqualTo(request.Components.SandboxHome));
        Assert.That(fixture.Io.Output, Does.Contain("机器级状态"));
        Assert.That(fixture.Io.Output, Does.Contain("TinyHarnessUsers"));
        Assert.That(fixture.Io.Output, Does.Contain("没有卸载或回滚"));
        Assert.That(fixture.Io.Output, Does.Contain("[ok]"));

        var auditPath = Path.Combine(home.Components.SandboxDirectory, "tinyharness-provision.jsonl");
        Assert.That(File.Exists(auditPath), Is.True);
        var record = await ParseSingleAuditRecordAsync(auditPath);
        Assert.That(record["outcome"]!.GetValue<string>(), Is.EqualTo("completed"));
        Assert.That(record["exitCode"]!.GetValue<int>(), Is.EqualTo(0));
        Assert.That(record["mode"]!.GetValue<string>(), Is.EqualTo("full"));
        Assert.That(record["refreshOnly"]!.GetValue<bool>(), Is.False);
        Assert.That(record["payloadSha256"]!.GetValue<string>(), Does.Match("^[0-9A-F]{64}$"));
    }

    [Test]
    public async Task Provision_HelperFailureReportsSetupErrorAndAuditsFailure()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        await File.WriteAllTextAsync(home.Components.SetupErrorPath,
                                     """{"code":"create_accounts_failed","message":"net user error 5"}""");
        using var fixture  = new CliFixture();
        var       elevator = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed(1) };
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "provision", "--yes"]),
                                                       CancellationToken.None,
                                                       new WindowsSandboxProvisioner(elevator));

        Assert.That(result, Is.EqualTo(1));
        Assert.That(fixture.Io.Output, Does.Contain("退出码 1"));
        Assert.That(fixture.Io.Output, Does.Contain("create_accounts_failed"));
        Assert.That(fixture.Io.Output, Does.Contain("net user error 5"));

        var auditPath = Path.Combine(home.Components.SandboxDirectory, "tinyharness-provision.jsonl");
        Assert.That(File.Exists(auditPath), Is.True);
        var record = await ParseSingleAuditRecordAsync(auditPath);
        Assert.That(record["outcome"]!.GetValue<string>(), Is.EqualTo("failed"));
        Assert.That(record["exitCode"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(record["error"]!.GetValue<string>(), Does.Contain("create_accounts_failed"));
    }

    [Test]
    public async Task Provision_UacDeclineReportsUserRefusalAndAudits()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home     = new SandboxTestHome();
        using var fixture  = new CliFixture();
        var       elevator = new FakeSetupElevator { Result = SandboxSetupElevationResult.Declined };
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "provision", "--yes"]),
                                                       CancellationToken.None,
                                                       new WindowsSandboxProvisioner(elevator));

        Assert.That(result, Is.EqualTo(1));
        Assert.That(fixture.Io.Output, Does.Contain("拒绝了提权"));
        var record = await ParseSingleAuditRecordAsync(Path.Combine(home.Components.SandboxDirectory,
                                                                    "tinyharness-provision.jsonl"));
        Assert.That(record["outcome"]!.GetValue<string>(), Is.EqualTo("declined"));
    }

    [Test]
    public async Task Provision_ElevationTimeoutReportsUnknownStateAndAudits()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home     = new SandboxTestHome();
        using var fixture  = new CliFixture();
        var       elevator = new FakeSetupElevator { Result = SandboxSetupElevationResult.TimedOut };
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "provision", "--yes"]),
                                                       CancellationToken.None,
                                                       new WindowsSandboxProvisioner(elevator));

        Assert.That(result, Is.EqualTo(1));
        Assert.That(fixture.Io.Output, Does.Contain("状态未知"));
        Assert.That(fixture.Io.Output, Does.Contain("sandbox status"));
        var record = await ParseSingleAuditRecordAsync(Path.Combine(home.Components.SandboxDirectory,
                                                                    "tinyharness-provision.jsonl"));
        Assert.That(record["outcome"]!.GetValue<string>(), Is.EqualTo("not-finished"));
    }

    [Test]
    public async Task Provision_InteractiveConfirmationCancelsCleanly()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home     = new SandboxTestHome();
        using var fixture  = new CliFixture(["n"], true);
        var       elevator = new FakeSetupElevator();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, SandboxConfig(home), CancellationToken.None);

        var result = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                       CommandLine.Parse(["sandbox", "provision"]),
                                                       CancellationToken.None,
                                                       new WindowsSandboxProvisioner(elevator));

        Assert.That(result, Is.EqualTo(0));
        Assert.That(elevator.Requests, Is.Empty);
        Assert.That(fixture.Io.Output, Does.Contain("已取消"));
    }

    // ---- Core：provisioner payload 与审计 ----

    [Test]
    public void Provisioner_BuildPlanDerivesPayloadFromSharedPolicySemantics()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home        = new SandboxTestHome();
        using var workspace   = new TestTempDir();
        var       settings    = SandboxSettings(home);
        var       provisioner = new WindowsSandboxProvisioner(new FakeSetupElevator());

        var plan = provisioner.BuildPlan(settings, workspace.Root, "TestUser");

        Assert.That(plan.Payload.Version, Is.EqualTo(5u));
        Assert.That(plan.Payload.RefreshOnly, Is.False);
        Assert.That(plan.Payload.Mode, Is.EqualTo("full"));
        Assert.That(plan.Payload.ProxyPorts, Is.Empty);
        Assert.That(plan.Payload.RealUser, Is.EqualTo("TestUser"));
        Assert.That(plan.Payload.SandboxHome, Is.EqualTo(home.Components.SandboxHome));
        Assert.That(plan.Payload.CommandWorkingDirectory, Is.EqualTo(workspace.Root));
        Assert.That(plan.Payload.OfflineUsername, Is.EqualTo(WindowsSandboxComponents.DefaultOfflineUsername));
        Assert.That(plan.Payload.OnlineUsername, Is.EqualTo(WindowsSandboxComponents.DefaultOnlineUsername));

        // 与 composer/policy 相同的推导：workspace-write 授予工作区与派生的 NuGet 缓存/工具根；
        // 默认临时根已退出静态写根（每次执行使用独占槽位目录），旧 <home>\tmp 不创建、不进入 payload。
        var legacyTemp = Path.Combine(home.Components.SandboxHome, "tmp");
        Assert.That(plan.Payload.ReadRoots, Is.EqualTo([workspace.Root]));
        Assert.That(plan.Payload.WriteRoots,
                    Is.EqualTo([workspace.Root,
                                Path.Combine(home.Components.SandboxHome, "nuget-cache"),
                                Path.Combine(home.Components.SandboxHome, "tools")]));
        Assert.That(plan.Payload.DenyWritePaths, Is.Empty,
                    "Missing metadata paths must not be materialized by the setup helper.");

        // 未显式配置 SandboxTempRoot 时 payload 不含静态临时根，plan 也如实报告 null。
        Assert.That(plan.TempRoot, Is.Null);
        Assert.That(Directory.Exists(legacyTemp), Is.False, "BuildPlan must not create the legacy temp root");
        Assert.That(plan.Payload.WriteRoots, Does.Not.Contain(legacyTemp));
        // 受管 scratch 只作为宿主侧路径暴露，绝不进入 helper write_roots。
        Assert.That(plan.NuGetScratchRoot,
                    Is.EqualTo(SandboxManagedNuGetScratchLayout.KeyDirectory(
                                   home.Components.SandboxHome,
                                   Path.Combine(home.Components.SandboxHome, "nuget-cache"))));
        Assert.That(plan.Payload.WriteRoots, Does.Not.Contain(plan.NuGetScratchRoot));
        Assert.That(plan.Base64Payload.Length <= ProcessSandboxSetupInvoker.PayloadArgumentCharacterLimit, Is.True);
        Assert.That(plan.PayloadSha256, Is.EqualTo(Convert.ToHexString(SHA256.HashData(plan.PayloadJson))));
        Assert.That(plan.AuditPath,
                    Is.EqualTo(Path.Combine(home.Components.SandboxDirectory, "tinyharness-provision.jsonl")));
    }

    [Test]
    public void Provisioner_RejectsComponentsPlacedInsideTheManagedScratchContainer()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        // setup 与 runner 都放在受管 scratch 容器内：组合期与 provisioning 都必须在提权前拒绝，
        // 且该容器不因组件校验进入 helper write_roots。
        var scratchContainer = Directory.CreateDirectory(
            SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Components.SandboxHome)).FullName;
        var setupInScratch  = Path.Combine(scratchContainer, "setup.exe");
        var runnerInScratch = Path.Combine(scratchContainer, "runner.exe");
        File.WriteAllText(setupInScratch, "stub-setup");
        File.WriteAllText(runnerInScratch, "stub-runner");
        var settings = SandboxSettings(home) with
        {
            SetupExecutablePath = setupInScratch, RunnerExecutablePath = runnerInScratch
        };

        var planError = TestAssert.Throws<InvalidOperationException>(() =>
            new WindowsSandboxProvisioner(new FakeSetupElevator()).BuildPlan(settings, workspace.Root, "TestUser"));
        Assert.Multiple(() =>
        {
            Assert.That(planError!.Message, Does.Contain(scratchContainer));
            Assert.That(planError.Message, Does.Contain("writable root"));
        });

        // 正常位置的组件仍通过，且 helper write_roots 与受管 scratch 容器保持互斥。
        var normalPlan = new WindowsSandboxProvisioner(new FakeSetupElevator())
                        .BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");
        Assert.Multiple(() =>
        {
            Assert.That(normalPlan.Payload.WriteRoots, Does.Not.Contain(scratchContainer));
            Assert.That(normalPlan.Payload.WriteRoots, Does.Not.Contain(normalPlan.NuGetScratchRoot));
            Assert.That(normalPlan.Payload.WriteRoots, Does.Not.Contain(Path.GetDirectoryName(normalPlan.NuGetScratchRoot)));
        });
    }

    [Test]
    public void WorkspaceAclGrant_RejectsComponentsInsideWritableRootsOrTheScratchContainer()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new TestTempDir();
        using var workspace = new TestTempDir();
        // 组件位于授权目标（将成为沙箱可写根）与受管 scratch 容器内两种情况都必须按词法落点拒绝。
        var inTarget = workspace.WriteFile("setup.exe", "stub");
        var inScratch = Directory.CreateDirectory(
            SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Root)).FullName;
        var inContainer = Path.Combine(inScratch, "runner.exe");
        File.WriteAllText(inContainer, "stub");

        var targetError = TestAssert.Throws<InvalidDataException>(() =>
            Core.Services.Runtime.ProcessWorkspaceAclGrant.RequireComponentOutsideRoots(
                inTarget, "Windows sandbox setup executable", [workspace.Root]));
        Assert.Multiple(() =>
        {
            Assert.That(targetError!.Message, Does.Contain(inTarget));
            Assert.That(targetError.Message, Does.Contain(workspace.Root));
        });

        var placeholder = home.WriteFile("placeholder.txt", "x");
        var containerError = TestAssert.Throws<InvalidDataException>(() =>
            Core.Services.Runtime.ProcessWorkspaceAclGrant.RequireComponentOutsideRoots(
                inContainer, "Windows sandbox runner executable", [placeholder, inScratch]));
        Assert.That(containerError!.Message, Does.Contain(inScratch));

        // 正常位置（组件不在任何授权/写根/scratch 容器内）必须通过。
        var outside = home.WriteFile("outside/runner.exe", "stub");
        Assert.DoesNotThrow(() => Core.Services.Runtime.ProcessWorkspaceAclGrant.RequireComponentOutsideRoots(
                                      outside, "Windows sandbox runner executable",
                                      [workspace.Root, inScratch]));
    }

    [Test]
    public void WorkspaceAclGrant_ValidatePreparationScopeRejectsComponentsInsideTheScratchContainer()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var       homePath  = home.Components.SandboxHome;
        // 容器内放置一个真实存在的组件候选文件：准备范围的组件校验必须按最终落点拒绝，而不是只做纯函数判断。
        var container = Directory.CreateDirectory(
            SandboxManagedNuGetScratchLayout.ContainerDirectory(homePath)).FullName;
        var inContainer = Path.Combine(container, "runner.exe");
        File.WriteAllText(inContainer, "stub");
        var settings = new WindowsSandboxSettings
        {
            Enabled              = true,
            SandboxHome          = homePath,
            SetupExecutablePath  = home.Components.SetupExecutablePath,
            RunnerExecutablePath = inContainer
        };

        // 合法位置作为对照：同一调用路径在组件位于容器外时通过（不依赖容器已 provisioning）。
        var target   = WorkspaceDirectoryIdentity.Capture(workspace.Root);
        var legalSettings = settings with { RunnerExecutablePath = home.Components.RunnerExecutablePath };
        var legalGrant = new Core.Services.Runtime.ProcessWorkspaceAclGrant(
            [], [workspace.Root], legalSettings);
        Assert.DoesNotThrow(() => legalGrant.ValidatePreparationScope(target));

        // 组件落在受管 scratch 容器内：准备阶段在修改任何 ACL 之前按容器边界拒绝。
        var grant = new Core.Services.Runtime.ProcessWorkspaceAclGrant(
            [], [workspace.Root], settings);
        var error = TestAssert.Throws<InvalidDataException>(() => grant.ValidatePreparationScope(target));
        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain(inContainer));
            Assert.That(error.Message, Does.Contain(container));
            Assert.That(error.Message, Does.Contain("host-managed root"));
        });
    }

    [Test]
    public void HelperGrantScopeRecheck_RejectsComponentsInsideTheScratchContainer()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var       homePath  = home.Components.SandboxHome;
        var container = Directory.CreateDirectory(
            SandboxManagedNuGetScratchLayout.ContainerDirectory(homePath)).FullName;
        var inContainer = Path.Combine(container, "setup.exe");
        File.WriteAllText(inContainer, "stub");
        var context = new Core.Services.Runtime.WorkspaceSandboxAclContext(
            homePath, "S-1-5-21-1-2-3-1001", "S-1-5-21-1-2-3-1002");
        var target = WorkspaceDirectoryIdentity.Capture(workspace.Root);

        // helper 侧独立复核使用请求携带的组件路径：容器内组件必须在任何 ACL 变更之前失败。
        var error = TestAssert.Throws<InvalidDataException>(() =>
            Core.Services.Runtime.ProcessWorkspaceAclGrant.ValidateSandboxHomeAndGrantTarget(
                target, context, [inContainer], [workspace.Root]));
        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain(inContainer));
            Assert.That(error.Message, Does.Contain(container));
        });

        // 同一请求把组件放在容器外即通过，证明拒绝来自组件位置而不是其他前置条件。
        Assert.DoesNotThrow(() => Core.Services.Runtime.ProcessWorkspaceAclGrant.ValidateSandboxHomeAndGrantTarget(
                                      target, context, [home.Components.SetupExecutablePath], [workspace.Root]));
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Provisioner_ScratchRefreshFailureFailsReadinessButStillCompletes()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var cache = Path.Combine(home.Components.SandboxHome, "nuget-cache");
        var spec  = ScratchSpecFor(cache);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Components.SandboxHome, cache, spec);
        // key 被不明主体放宽：刷新必须计入问题并使就绪检查失败，但 provisioning 终态仍是 Completed。
        SandboxRuntimeTempSlotTestSupport.Tamper(scratch.Directory, security =>
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                                       new System.Security.Principal.SecurityIdentifier(
                                           System.Security.Principal.WellKnownSidType.WorldSid, null),
                                       System.Security.AccessControl.FileSystemRights.Modify,
                                       System.Security.AccessControl.InheritanceFlags.ContainerInherit |
                                       System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                                       System.Security.AccessControl.PropagationFlags.None,
                                       System.Security.AccessControl.AccessControlType.Allow)));

        var elevator    = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed0 };
        var sharedGroup = new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid);
        var provisioner = new WindowsSandboxProvisioner(elevator, null, null, _ => [sharedGroup]);
        var plan        = provisioner.BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");

        var result = await provisioner.ProvisionAsync(plan, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(plan.NuGetScratchRoot, Is.EqualTo(scratch.Directory));
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(result.PostInspection, Is.Not.Null);
            Assert.That(result.PostInspection!.Ready, Is.False,
                        "an abnormal scratch DACL must fail the post-provisioning readiness check");
            Assert.That(string.Join("; ", result.PostInspection.Problems),
                        Does.Contain("managed NuGet scratch"));
        });
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Provisioner_MissingAuthUsersOnModernHome_FailsReadinessWithoutTouchingScratch()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        // 明确写入授权代 marker/凭据，使“仅普通组”不再有 legacy 单组兼容依据。
        WriteAuthorizedGeneration(home);
        var cache = Path.Combine(home.Components.SandboxHome, "nuget-cache");
        var currentGroups = new[]
        {
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid),
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.AuthorizedSharedSid)
        };
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Components.SandboxHome, cache, SharedGroupSpecFor(cache, currentGroups));
        var container   = SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Components.SandboxHome);
        var recordPath  = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);
        var recordBefore = await File.ReadAllBytesAsync(recordPath, CancellationToken.None);
        var aclBefore    = SnapshotAcl(scratch.Directory);

        var elevator = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed0 };
        var provisioner = new WindowsSandboxProvisioner(
            elevator, null, null,
            // 只翻译普通组：现代部署缺 AuthUsers 必须走部署感知失败，而不是退回单组。
            resolveScratchSharedGroups : components =>
                SandboxRuntimeTempSlotPrincipalsResolver.ResolveSharedGroups(
                    components, authorizedReadRequired : false,
                    name => name == SandboxRuntimeTempSlotPrincipalsResolver.SandboxUsersGroupName
                        ? currentGroups[0]
                        : null));
        var plan   = provisioner.BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");
        var result = await provisioner.ProvisionAsync(plan, CancellationToken.None);

        var recordAfter = await File.ReadAllBytesAsync(recordPath, CancellationToken.None);
        var aclAfter    = SnapshotAcl(scratch.Directory);
        var problems    = string.Join("; ", result.PostInspection?.Problems ?? []);
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(result.PostInspection, Is.Not.Null);
            Assert.That(result.PostInspection!.Ready, Is.False);
            TestAssert.Contains("managed NuGet scratch", problems, StringComparison.Ordinal);
            TestAssert.Contains(SandboxRuntimeTempSlotPrincipalsResolver.SandboxAuthorizedUsersGroupName,
                                problems, StringComparison.Ordinal);
            Assert.That(recordAfter, Is.EqualTo(recordBefore), "a failed group resolution must not rewrite the generation record");
            Assert.That(aclAfter, Is.EqualTo(aclBefore), "a failed group resolution must not rewrite the scratch ACL");
        });
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Provisioner_LegacyHomeWithoutAuthUsers_RefreshesWithSingleGroup()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var cache        = Path.Combine(home.Components.SandboxHome, "nuget-cache");
        var legacyGroup  = new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid);
        var scratch      = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Components.SandboxHome, cache, SharedGroupSpecFor(cache, [legacyGroup]));
        var resolveCalls = 0;
        var elevator     = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed0 };
        var provisioner  = new WindowsSandboxProvisioner(
            elevator, null, null,
            resolveScratchSharedGroups : components =>
            {
                resolveCalls++;
                return SandboxRuntimeTempSlotPrincipalsResolver.ResolveSharedGroups(
                    components, authorizedReadRequired : false,
                    name => name == SandboxRuntimeTempSlotPrincipalsResolver.SandboxUsersGroupName
                        ? legacyGroup
                        : null);
            });
        var plan   = provisioner.BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");
        var result = await provisioner.ProvisionAsync(plan, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(result.PostInspection, Is.Not.Null);
            Assert.That(result.PostInspection!.Ready, Is.True,
                        "a confirmed legacy home may keep the single shared group");
            Assert.That(string.Join("; ", result.PostInspection!.Problems), Does.Not.Contain("managed NuGet scratch"));
            Assert.That(resolveCalls, Is.EqualTo(1));
            Assert.That(Directory.Exists(scratch.Directory), Is.True);
        });
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Provisioner_ScratchRefreshProcessesOtherKeysWhenThePlanKeyIsMissing()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 注入合成受管组作为当前代：刷新迁移是否有证据不依赖主机是否已部署受管组。
        var currentGroups = new[]
        {
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid),
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.AuthorizedSharedSid)
        };

        using var home       = new SandboxTestHome();
        using var workspace  = new TestTempDir();
        using var otherCache = new TestTempDir();
        var currentCache = Path.Combine(home.Components.SandboxHome, "nuget-cache");
        // 其他 key 属于旧一代受管组：只有刷新真正枚举并迁移它，旧主体才会从 DACL 中消失；
        // 去掉刷新调用时该断言必然失败。
        var oldGenerationSid = "S-1-5-21-9-8-7-1005";
        var otherKey = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Components.SandboxHome, otherCache.Root,
            SharedGroupSpecFor(otherCache.Root, [new System.Security.Principal.SecurityIdentifier(oldGenerationSid)]));
        // 计划 key 未被创建：刷新不得新建它，仍须处理其他现存 key 且就绪状态只由真实问题决定。
        var planKey = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Components.SandboxHome, currentCache);
        Assert.That(Directory.Exists(planKey), Is.False, "precondition: the plan key directory does not exist");

        var elevator    = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed0 };
        var provisioner = new WindowsSandboxProvisioner(elevator, null, null,
                              resolveScratchSharedGroups : _ => currentGroups);
        var plan        = provisioner.BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");
        var result      = await provisioner.ProvisionAsync(plan, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(Directory.Exists(plan.NuGetScratchRoot), Is.False,
                        "the refresh must never create the missing plan key");
            Assert.That(Directory.Exists(otherKey.Directory), Is.True);
            // 其他现存 key 确实被刷新处理：旧代共享组已从该 key 的 DACL 迁移到本机当前受管组。
            var allowRules = SandboxRuntimeTempSlotTestSupport.ReadAccess(otherKey.Directory)
                                                             .GetAccessRules(true, false, typeof(SecurityIdentifier))
                                                             .Cast<FileSystemAccessRule>();
            Assert.That(allowRules.Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                                               rule.IdentityReference.Value == oldGenerationSid),
                        Is.False,
                        "the refresh must migrate the other key away from the old managed-group generation");
            Assert.That(result.PostInspection, Is.Not.Null);
            var problems = string.Join("; ", result.PostInspection!.Problems);
            Assert.That(problems, Does.Not.Contain("managed NuGet scratch"),
                        "the existing key matches the current managed groups, so the refresh must succeed");
        });
    }

    [Test]
    [NonParallelizable]
    public void Provisioner_BlankHomeUsesFixedDefaultAndForkAccountNames()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var defaultBase = new TestTempDir();
        using var home        = new SandboxTestHome();
        using var workspace   = new TestTempDir();
        var       previous    = WindowsSandboxComponents.DefaultSandboxHomeBaseDirectoryOverrideForTests;
        WindowsSandboxComponents.DefaultSandboxHomeBaseDirectoryOverrideForTests = defaultBase.Root;
        try
        {
            var settings = SandboxSettings(home) with { SandboxHome = "" };

            var plan =
                new WindowsSandboxProvisioner(new FakeSetupElevator()).BuildPlan(settings, workspace.Root, "TestUser");

            Assert.That(plan.Payload.SandboxHome, Is.EqualTo(WindowsSandboxComponents.DefaultSandboxHome));
            Assert.That(plan.Components.SandboxHome, Is.EqualTo(WindowsSandboxComponents.DefaultSandboxHome));
            Assert.That(plan.Components.SandboxHome,
                        Does.EndWith(Path.Combine("tinyharness", "windows-sandbox-home")));
            Assert.That(plan.Payload.OfflineUsername, Is.EqualTo("TinyHarnessOffline"));
            Assert.That(plan.Payload.OnlineUsername, Is.EqualTo("TinyHarnessOnline"));
            // 固定默认 home 必须位于所有工作区写根之外，否则组合会因其可被篡改而拒绝。
            Assert.That(Workspace.IsInside(workspace.Root, plan.Components.SandboxHome), Is.False);
        }
        finally
        {
            WindowsSandboxComponents.DefaultSandboxHomeBaseDirectoryOverrideForTests = previous;
        }
    }

    [Test]
    public void Provisioner_RefusesHomeCarryingLegacyCodexMarkerOrCredentials()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        File.WriteAllText(home.Components.MarkerPath,
                          """{"version":5,"offline_username":"CodexSandboxOffline","online_username":"CodexSandboxOnline","created_at":"2026-10-01T00:00:00Z"}""");

        var markerError = TestAssert.Throws<InvalidOperationException>(() =>
                                                                           new
                                                                                   WindowsSandboxProvisioner(new
                                                                                                FakeSetupElevator())
                                                                              .BuildPlan(SandboxSettings(home),
                                                                                        workspace.Root, "TestUser"));
        TestAssert.Contains("legacy Codex account 'CodexSandboxOffline'", markerError.Message,
                            StringComparison.Ordinal);
        TestAssert.Contains("setup marker", markerError.Message, StringComparison.Ordinal);

        File.WriteAllText(home.Components.MarkerPath,
                          """{"version":5,"offline_username":"TinyHarnessOffline","online_username":"TinyHarnessOnline","created_at":"2026-10-01T00:00:00Z"}""");
        File.WriteAllText(home.Components.UsersFilePath,
                          """{"version":5,"offline":{"username":"TinyHarnessOffline","password":"QUJDRA=="},"online":{"username":"CodexSandboxOnline","password":"QUJDRA=="}}""");

        var credentialsError = TestAssert.Throws<InvalidOperationException>(() =>
                                                                                new
                                                                                        WindowsSandboxProvisioner(new
                                                                                                     FakeSetupElevator())
                                                                                   .BuildPlan(SandboxSettings(home),
                                                                                             workspace.Root,
                                                                                             "TestUser"));
        TestAssert.Contains("account credentials", credentialsError.Message, StringComparison.Ordinal);
    }

    [Test]
    public void Provisioner_PayloadTooLargeThrowsBeforeAnyElevation()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var roots = Enumerable.Range(0, 1500)
                              .Select(i => $"C:\\tinyharness-test-roots\\package-cache-{i:D5}\\long-segment")
                              .ToArray();
        var settings = SandboxSettings(home) with { AdditionalWriteRoots = roots };

        var error = TestAssert.Throws<InvalidOperationException>(() =>
                                                                     new
                                                                             WindowsSandboxProvisioner(new
                                                                                          FakeSetupElevator())
                                                                        .BuildPlan(settings, workspace.Root,
                                                                                  "TestUser"));

        TestAssert.Contains("additionalWriteRoots", error.Message, StringComparison.Ordinal);
    }

    [Test]
    public void Provisioner_RejectsRelativeAdditionalWriteRoots()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var       settings  = SandboxSettings(home) with { AdditionalWriteRoots = ["relative-root"] };

        TestAssert.Throws<ArgumentException>(() =>
                                                 new WindowsSandboxProvisioner(new FakeSetupElevator())
                                                    .BuildPlan(settings, workspace.Root, "TestUser"));
    }

    [Test]
    public async Task Provisioner_ElevatesAndAuditsTheSamePayloadSnapshot()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home        = new SandboxTestHome();
        using var workspace   = new TestTempDir();
        var       elevator    = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed0 };
        var       provisioner = new WindowsSandboxProvisioner(elevator);
        var       plan        = provisioner.BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");

        var result = await provisioner.ProvisionAsync(plan, CancellationToken.None);

        // 提权器收到的 base64、审计行的 payloadSha256 与计划载荷字节必须是同一份快照。
        var request      = TestAssert.Single(elevator.Requests);
        var snapshotHash = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(request.Base64Payload)));
        var audit        = await ParseSingleAuditRecordAsync(plan.AuditPath);
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(snapshotHash, Is.EqualTo(Convert.ToHexString(SHA256.HashData(plan.PayloadJson))));
            Assert.That(audit["payloadSha256"]!.GetValue<string>(), Is.EqualTo(snapshotHash));
            Assert.That(audit["mode"]!.GetValue<string>(), Is.EqualTo("full"));
            Assert.That(audit["refreshOnly"]!.GetValue<bool>(), Is.False);
        });
    }

    [Test]
    public async Task Provisioner_RejectsBase64PayloadNotMatchingSnapshotWithoutElevationOrAudit()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home        = new SandboxTestHome();
        using var workspace   = new TestTempDir();
        var       elevator    = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed0 };
        var       provisioner = new WindowsSandboxProvisioner(elevator);
        var       plan        = provisioner.BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");

        // 只篡改计划侧 base64（载荷对象与快照字节不变）：必须在任何 UAC 调用之前拒绝。
        var tampered = plan with { Base64Payload = plan.Base64Payload + "AA==" };
        var error    = await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
            provisioner.ProvisionAsync(tampered, CancellationToken.None));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("base64 payload", error!.Message, StringComparison.Ordinal);
            TestAssert.Contains("snapshot", error.Message, StringComparison.Ordinal);
            Assert.That(elevator.Requests, Is.Empty);
            Assert.That(File.Exists(plan.AuditPath), Is.False);
        });
    }

    [Test]
    public async Task Provisioner_RejectsPayloadHashNotMatchingSnapshotWithoutElevationOrAudit()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home        = new SandboxTestHome();
        using var workspace   = new TestTempDir();
        var       elevator    = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed0 };
        var       provisioner = new WindowsSandboxProvisioner(elevator);
        var       plan        = provisioner.BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");

        var tampered = plan with { PayloadSha256 = new string('0', 64) };
        var error    = await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
            provisioner.ProvisionAsync(tampered, CancellationToken.None));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("payload hash", error!.Message, StringComparison.Ordinal);
            TestAssert.Contains("snapshot", error.Message, StringComparison.Ordinal);
            Assert.That(elevator.Requests, Is.Empty);
            Assert.That(File.Exists(plan.AuditPath), Is.False);
        });
    }

    [Test]
    public async Task Provisioner_RejectsPayloadObjectNotMatchingSnapshotWithoutElevationOrAudit()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home        = new SandboxTestHome();
        using var workspace   = new TestTempDir();
        var       elevator    = new FakeSetupElevator { Result = SandboxSetupElevationResult.Completed0 };
        var       provisioner = new WindowsSandboxProvisioner(elevator);
        var       plan        = provisioner.BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");

        // 只篡改对象侧（base64/哈希/快照字节不变）：重新序列化必然与快照不一致，同样在提权前拒绝。
        var tampered = plan with
        {
            Payload = plan.Payload with { WriteRoots = [Path.Combine(home.Components.SandboxHome, "tampered")] }
        };
        var error = await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
            provisioner.ProvisionAsync(tampered, CancellationToken.None));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("payload object", error!.Message, StringComparison.Ordinal);
            TestAssert.Contains("snapshot", error.Message, StringComparison.Ordinal);
            Assert.That(elevator.Requests, Is.Empty);
            Assert.That(File.Exists(plan.AuditPath), Is.False);
        });
    }

    [Test]
    public async Task Provisioner_CancelledWaitStillWritesNotFinishedAudit()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var cts       = new CancellationTokenSource();
        var provisioner = new WindowsSandboxProvisioner(new FakeSetupElevator
        {
            Result    = SandboxSetupElevationResult.Cancelled,
            OnElevate = cts.Cancel
        });
        var plan = provisioner.BuildPlan(SandboxSettings(home), workspace.Root, "TestUser");

        var result = await provisioner.ProvisionAsync(plan, cts.Token);

        Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.NotFinished));
        var record = await ParseSingleAuditRecordAsync(plan.AuditPath);
        Assert.That(record["outcome"]!.GetValue<string>(), Is.EqualTo("not-finished"));
    }

    [Test]
    public void SandboxProvisionAuditRecord_RoundTripsThroughSourceGeneration()
    {
        var record = new SandboxProvisionAuditRecord
        {
            TimestampUtc  = "2026-10-10T00:00:00Z",
            Outcome       = "failed",
            ExitCode      = 1,
            Mode          = "full",
            RefreshOnly   = false,
            PayloadSha256 = "ABCDEF",
            Error         = "create_accounts_failed: net user error 5"
        };

        var json = JsonSerializer.Serialize(record, WindowsSandboxJsonContext.Default.SandboxProvisionAuditRecord);
        var back = JsonSerializer.Deserialize(json, WindowsSandboxJsonContext.Default.SandboxProvisionAuditRecord);

        Assert.That(back, Is.EqualTo(record));
        TestAssert.Contains("\"outcome\":\"failed\"", json, StringComparison.Ordinal);
        TestAssert.Contains("\"payloadSha256\":\"ABCDEF\"", json, StringComparison.Ordinal);
        // 完整载荷绝不进入审计行。
        TestAssert.DoesNotContain("read_roots", json, StringComparison.Ordinal);
    }

    // ---- Core：执行路径未 provision 时 fail closed 且不调 setup ----

    [Test]
    public async Task Backend_FailsClosedWhenNotProvisionedWithoutCallingSetup()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        File.Delete(home.Components.MarkerPath);
        var invoker = new FakeSetupInvoker();
        var launcher = new FakeSandboxRunnerLauncher
        {
            RunnerBody = (_, _, _) => Task.CompletedTask
        };
        var targetEnvironment = new Dictionary<string, string> { ["TEMP"] = home.WorkspaceRoot };
        var policy = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite, home.WorkspaceRoot,
                                                   targetEnvironment);
        var backend = new WindowsSandboxBackend(home.Components, policy, targetEnvironment,
                                                slotEnvironmentExtras : new Dictionary<string, string>(),
                                                setupInvoker : invoker, credentialSource : new FakeCredentialSource(),
                                                desktopFactory : new FakeDesktopFactory(),
                                                runnerLauncher : launcher,
                                                allowNullDeviceAccess : _ => { });

        var exception = await TestAssert.ThrowsAsync<ProcessExecutionStartException>(() => backend.ExecuteAsync(
                      new PreparedProcessExecution(
                                                   "cmd.exe", ["/c", "whoami"],
                                                   home.WorkspaceRoot, 30,
                                                   false, null),
                      new RecordingOutputCapture(),
                      new RecordingOutputCapture(),
                      CancellationToken.None));

        TestAssert.Contains("not ready", exception.Message, StringComparison.Ordinal);
        Assert.That(invoker.RefreshPayloads, Is.Empty);
        Assert.That(launcher.LastRequest, Is.Null);
    }

    // ---- fixture 与 fake ----

    private static WindowsSandboxSettings SandboxSettings(SandboxTestHome home, bool enabled = false) => new()
    {
        Enabled              = enabled,
        SetupExecutablePath  = home.Components.SetupExecutablePath,
        RunnerExecutablePath = home.Components.RunnerExecutablePath,
        SandboxHome          = home.Components.SandboxHome
    };

    private static UserConfig SandboxConfig(SandboxTestHome home, bool enabled = false) => new()
        { Settings = new UserConfigSettings { WindowsSandbox = SandboxSettings(home, enabled) } };

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static SandboxManagedNuGetScratchAclSpec ScratchSpecFor(string cache) =>
        SandboxManagedNuGetScratchAclSpec.Create(
            new System.Security.Principal.SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [new System.Security.Principal.SecurityIdentifier(
                 System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null)],
            [new System.Security.Principal.SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)],
            [new System.Security.Principal.SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)],
            SandboxManagedNuGetScratchLayout.CapabilitySid(SandboxManagedNuGetScratchLayout.Key(cache)));

    private static void WriteAuthorizedGeneration(SandboxTestHome home)
    {
        File.WriteAllText(home.Components.MarkerPath,
                          JsonSerializer.Serialize(new SandboxSetupMarker
                          {
                              Version         = WindowsSandboxComponents.AuthorizedSetupVersion,
                              OfflineUsername = WindowsSandboxComponents.DefaultOfflineUsername,
                              OnlineUsername  = WindowsSandboxComponents.DefaultOnlineUsername
                          }, WindowsSandboxJsonContext.Default.SandboxSetupMarker));
        File.WriteAllText(home.Components.UsersFilePath,
                          JsonSerializer.Serialize(new SandboxUsersFile
                          {
                              Version = WindowsSandboxComponents.AuthorizedSetupVersion,
                              Offline = new SandboxUserCredential
                              {
                                  Username          = WindowsSandboxComponents.DefaultOfflineUsername,
                                  ProtectedPassword = "QUJDRA=="
                              },
                              Online = new SandboxUserCredential
                              {
                                  Username          = WindowsSandboxComponents.DefaultOnlineUsername,
                                  ProtectedPassword = "QUJDRA=="
                              }
                          }, WindowsSandboxJsonContext.Default.SandboxUsersFile));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string SnapshotAcl(string directory) =>
        SandboxRuntimeTempSlotTestSupport.ReadAccess(directory)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static SandboxManagedNuGetScratchAclSpec SharedGroupSpecFor(
        string cache, IReadOnlyList<System.Security.Principal.SecurityIdentifier> sharedGroups) =>
        SandboxManagedNuGetScratchAclSpec.Create(
            new System.Security.Principal.SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            // 生产刷新固定使用 SYSTEM + Administrators：测试必须给出同一管理主体，否则契约按真实差异拒绝。
            [new System.Security.Principal.SecurityIdentifier(
                 System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
             new System.Security.Principal.SecurityIdentifier(
                 System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null)],
            sharedGroups, [],
            SandboxManagedNuGetScratchLayout.CapabilitySid(SandboxManagedNuGetScratchLayout.Key(cache)));

    private static async Task<JsonObject> ParseSingleAuditRecordAsync(string auditPath)
    {
        var lines  = await File.ReadAllLinesAsync(auditPath);
        var record = TestAssert.Single(lines, line => !string.IsNullOrWhiteSpace(line));
        return JsonNode.Parse(record)!.AsObject();
    }

    /// <summary>
    ///     <para>递归快照目录树（相对路径 + 类型 + 长度），用于只读性断言。</para>
    ///     <para>A recursive directory snapshot (relative paths + kind + length) for read-only assertions.</para>
    /// </summary>
    private static Dictionary<string, string> Snapshot(string root)
    {
        var snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            snapshot[Path.GetRelativePath(root, directory)] = "dir";

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            snapshot[Path.GetRelativePath(root, file)] = $"file:{new FileInfo(file).Length}";

        return snapshot;
    }

    /// <summary>
    ///     <para>录制式 fake 提权器：记录每次请求并返回脚本化结果，绝不启动进程或触发 UAC。</para>
    ///     <para>
    ///         A recording fake elevator: it records requests and returns the
    ///         scripted result without ever starting a process or raising UAC.
    ///     </para>
    /// </summary>
    private sealed class FakeSetupElevator : ISandboxSetupElevator
    {
        public List<(WindowsSandboxComponents Components, string Base64Payload)> Requests { get; } = [];

        public SandboxSetupElevationResult Result { get; set; } = SandboxSetupElevationResult.Completed0;

        public Action? OnElevate { get; set; }

        public Task<SandboxSetupElevationResult> ElevateAsync(WindowsSandboxComponents components,
                                                              string                   base64Payload,
                                                              CancellationToken        cancellationToken)
        {
            Requests.Add((components, base64Payload));
            OnElevate?.Invoke();
            return Task.FromResult(Result);
        }
    }

    private sealed class CliFixture(IReadOnlyList<string>? input = null) : IDisposable
    {
        public CliFixture(IReadOnlyList<string> input, bool interactive) : this(input) => Io.Interactive = interactive;

        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"tinyharness-sandbox-{Guid.NewGuid():N}");

        public string UserConfigPath { get; } = Path.Combine(Path.GetTempPath(),
                                                             $"tinyharness-sandbox-config-{Guid.NewGuid():N}",
                                                             "user-config.json");

        public FakeCliConsole Io { get; } = new(input);

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, true);

            var configDirectory = Path.GetDirectoryName(UserConfigPath);
            if (Directory.Exists(configDirectory)) Directory.Delete(configDirectory, true);
        }

        public CommandContext CreateContext() => new()
        {
            Io               = Io,
            Credentials      = new FakeCredentialStore(),
            UserConfigPath   = UserConfigPath,
            WorkingDirectory = Root
        };
    }

    private sealed class FakeCliConsole(IReadOnlyList<string>? input) : ICliConsole
    {
        private readonly StringBuilder  _error  = new();
        private readonly Queue<string?> _input  = new(input ?? []);
        private readonly StringBuilder  _output = new();

        public bool Interactive { get; set; }

        public string Output => _output.ToString();

        public string Error => _error.ToString();

        public bool IsInteractive => Interactive;

        public Task WriteAsync(string text, CancellationToken cancellationToken)
        {
            _output.Append(text);
            return Task.CompletedTask;
        }

        public Task WriteLineAsync(string text, CancellationToken cancellationToken)
        {
            _output.AppendLine(text);
            return Task.CompletedTask;
        }

        public Task WriteErrorLineAsync(string text, CancellationToken cancellationToken)
        {
            _error.AppendLine(text);
            return Task.CompletedTask;
        }

        public Task<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_input.Count > 0 ? _input.Dequeue() : null);

        public Task<string?> ReadHiddenLineAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_input.Count > 0 ? _input.Dequeue() : null);
    }

    private sealed class FakeCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);

        public bool IsSupported => false;

        public void Save(string targetName, string secret)
        {
            _entries[targetName] = secret;
        }

        public string? Read(string targetName) => _entries.GetValueOrDefault(targetName);

        public bool Delete(string targetName) => _entries.Remove(targetName);
    }
}
