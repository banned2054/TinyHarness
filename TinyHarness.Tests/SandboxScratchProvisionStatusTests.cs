using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using TinyHarness.Cli.Commands;
using TinyHarness.Cli.Models;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         受管 scratch 的只读状态诊断、ACL/代际分类与提权前冲突拦截：首次、合法覆盖和可迁移旧代输出 info，
///         归属冲突与损坏让 status 输出 fail；真实归属冲突让 provisioning 零调用 fake 提权器。全部测试使用可释放
///         临时目录与进程内接缝。
///     </para>
///     <para>
///         Read-only scratch status diagnostics, ACL/generation classification, and pre-elevation conflict refusal:
///         first-time creation, legal overrides, and migratable old generations are informational, while ownership
///         conflicts and damage make status fail and a real ownership conflict calls the fake elevator zero times.
///         All tests use disposable temporary directories and in-process seams.
///     </para>
/// </summary>
[TestFixture]
[SupportedOSPlatform("windows")]
[NonParallelizable]
public sealed class SandboxScratchProvisionStatusTests
{
    [Test]
    public async Task Status_FirstTimeScratchWithoutDeclarationsReportsInfoAndExitsZero()
    {
        using var scope   = new ScratchStatusScope();
        using var fixture = new CliFixture();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, Config(scope.Home, null), CancellationToken.None);

        var exitCode = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                         CommandLine.Parse(["sandbox", "status"]),
                                                         CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(0));
            Assert.That(fixture.Io.Output, Does.Contain("[info]").And.Contain("首次 provisioning"));
            Assert.That(fixture.Io.Output, Does.Not.Contain("[fail]"));
        });
    }

    [TestCase(false, false, 0)]
    [TestCase(true, false, 1)]
    [TestCase(true, true, 0)]
    public async Task Status_AndOrdinaryExecutionRequireTheSameGroups(bool modern, bool authorizedGroup, int expectedExit)
    {
        using var scope   = new ScratchStatusScope();
        using var fixture = new CliFixture();
        var components = scope.Home.Components;
        if (modern)
        {
            foreach (var path in new[] { components.MarkerPath, components.UsersFilePath })
            {
                var json = await File.ReadAllTextAsync(path);
                await File.WriteAllTextAsync(path, json.Replace("\"version\":5", "\"version\":7", StringComparison.Ordinal));
            }
        }

        SecurityIdentifier? Lookup(string name) =>
            name == SandboxRuntimeTempSlotPrincipalsResolver.SandboxAuthorizedUsersGroupName && authorizedGroup
                ? new SecurityIdentifier("S-1-5-21-7-7-7-1102")
                : OrdinaryGroup(name);
        WindowsSandboxStateInspector.SharedGroupLookupForTests = Lookup;
        var account = new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid);
        if (expectedExit == 0)
        {
            var principals = SandboxRuntimeTempSlotPrincipalsResolver.Resolve(account, components, false, Lookup);
            Assert.That(principals.SandboxSharedSids, Has.Count.EqualTo(authorizedGroup ? 2 : 1));
        }
        else
        {
            Assert.That(() => SandboxRuntimeTempSlotPrincipalsResolver.Resolve(account, components, false, Lookup),
                        Throws.InvalidOperationException.With.Message.Contains("TinyHarnessAuthUsers"));
        }

        await UserConfigStore.SaveAsync(fixture.UserConfigPath, Config(scope.Home, scope.Cache.Root), default);
        var exitCode = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                         CommandLine.Parse(["sandbox", "status"]), default);
        Assert.That(exitCode, Is.EqualTo(expectedExit));
        if (expectedExit == 1) Assert.That(fixture.Io.Output, Does.Contain("[fail]").And.Contain("TinyHarnessAuthUsers"));
        Assert.That(Directory.Exists(SandboxManagedNuGetScratchLayout.ContainerDirectory(components.SandboxHome)),
                    Is.False);
    }

    [Test]
    public async Task Status_KnownScratchOwnerConflictReportsFailAndExitsOne()
    {
        using var firstHome  = new TestTempDir();
        using var cache      = new TestTempDir();
        using var secondHome = new SandboxTestHome();
        using var fixture    = new CliFixture();

        var key = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        SandboxManagedNuGetScratchOwnership.Claim(key, firstHome.Root);
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, Config(secondHome, cache.Root), CancellationToken.None);

        var exitCode = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                         CommandLine.Parse(["sandbox", "status"]),
                                                         CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(fixture.Io.Output, Does.Contain("[fail]"));
            Assert.That(fixture.Io.Output, Does.Contain("already owned by another sandbox home"));
        });
    }

    [Test]
    public async Task Provisioner_KnownScratchOwnerConflictSkipsElevator()
    {
        using var packageDir   = new TestTempDir();
        using var workspace    = new TestTempDir();
        using var firstHome    = new TestTempDir();
        using var cache        = new TestTempDir();
        using var freshParent  = new TestTempDir();

        WriteBundledComponents(packageDir.Root);
        var key = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        SandboxManagedNuGetScratchOwnership.Claim(key, firstHome.Root);

        var elevator    = new RecordingElevator();
        var provisioner = new WindowsSandboxProvisioner(elevator);
        var freshHome   = Path.Combine(freshParent.Root, "fresh-home");
        var settings    = new WindowsSandboxSettings
        {
            SandboxHome     = freshHome,
            ExtraEnvironment = new Dictionary<string, string> { ["NUGET_PACKAGES"] = cache.Root }
        };

        var plan  = provisioner.BuildPlan(settings, workspace.Root, "TestUser", packageDir.Root);
        var error = await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => provisioner.ProvisionAsync(plan, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("already owned by another sandbox home"));
            Assert.That(error.Message, Does.Contain("no elevation was attempted"));
            Assert.That(elevator.Requests, Is.Zero);
            Assert.That(Directory.Exists(freshHome), Is.False);
        });
    }

    [TestCase(SandboxProvisionOutcome.Declined)]
    [TestCase(SandboxProvisionOutcome.Failed)]
    [TestCase(SandboxProvisionOutcome.NotFinished)]
    [TestCase(SandboxProvisionOutcome.Completed)]
    public async Task Provisioner_ReservesOnePhysicalCacheUntilTheElevatorOutcomeIsKnown(SandboxProvisionOutcome outcome)
    {
        using var scope = new ProvisionScope();
        using var peer  = new TestTempDir();
        using var http  = new TestTempDir();
        var firstPlan = scope.BuildPlan(null, http.Root);
        var peerPlan = scope.BuildPlan(null, http.Root, Path.Combine(peer.Root, "peer-home"));
        var exitConfirmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResult = outcome switch
        {
            SandboxProvisionOutcome.Declined => SandboxSetupElevationResult.Declined,
            SandboxProvisionOutcome.Failed => SandboxSetupElevationResult.Completed(4),
            SandboxProvisionOutcome.NotFinished => SandboxSetupElevationResult.DidNotFinish(exitConfirmed.Task),
            _ => SandboxSetupElevationResult.Completed0
        };
        var first = new PausedElevator(firstResult);
        var timeout = TimeSpan.FromMilliseconds(350);
        var firstProvisioner = new WindowsSandboxProvisioner(first, new GlobalDenyReadRefreshGate(scope.Leases.Root), timeout);
        var secondProvisioner = new WindowsSandboxProvisioner(scope.Elevator, new GlobalDenyReadRefreshGate(scope.Leases.Root),
                                                               timeout);
        var firstRun = firstProvisioner.ProvisionAsync(firstPlan, default);

        try
        {
            await first.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var contention = await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                secondProvisioner.ProvisionAsync(peerPlan, default));
            Assert.That(contention.Message, Does.Contain("cache reservation"));
            Assert.That(scope.Elevator.Requests, Is.Zero);
            Assert.That(File.Exists(scope.OwnerPath(firstPlan)), Is.False);

            first.Release.TrySetResult();
            Assert.That((await firstRun).Outcome, Is.EqualTo(outcome));
            if (outcome == SandboxProvisionOutcome.Completed)
            {
                var owner = File.ReadAllText(scope.OwnerPath(firstPlan));
                Assert.That(owner, Does.Contain(firstPlan.Components.SandboxHome).IgnoreCase);
                var conflict = await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                    secondProvisioner.ProvisionAsync(peerPlan, default));
                Assert.That(conflict.Message, Does.Contain("already owned by another sandbox home"));
                Assert.That(scope.Elevator.Requests, Is.Zero);
                return;
            }

            if (outcome == SandboxProvisionOutcome.NotFinished)
            {
                var stillHeld = await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                    secondProvisioner.ProvisionAsync(peerPlan, default));
                Assert.That(stillHeld.Message, Does.Contain("cache reservation"));
                Assert.That(scope.Elevator.Requests, Is.Zero);
                exitConfirmed.TrySetResult(true);
            }

            Assert.That(File.Exists(scope.OwnerPath(firstPlan)), Is.False);
            var retry = await secondProvisioner.ProvisionAsync(peerPlan, default);
            Assert.That(retry.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(scope.Elevator.Requests, Is.EqualTo(1));
            Assert.That(File.ReadAllText(scope.OwnerPath(peerPlan)), Does.Contain(peerPlan.Components.SandboxHome).IgnoreCase);
        }
        finally
        {
            first.Release.TrySetResult();
            exitConfirmed.TrySetResult(true);
            await firstRun;
        }
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("relative-scratch")]
    public void Provisioner_InvalidEffectiveScratchOverrideFailsDuringPlanning(string scratch)
    {
        using var packageDir = new TestTempDir();
        using var workspace = new TestTempDir();
        using var home = new SandboxTestHome();
        WriteBundledComponents(packageDir.Root);
        var provisioner = new WindowsSandboxProvisioner(new RecordingElevator());
        var settings = new WindowsSandboxSettings
        {
            SandboxHome = home.Components.SandboxHome,
            ExtraEnvironment = new Dictionary<string, string>
            {
                ["NUGET_SCRATCH"] = scratch
            }
        };

        var error = TestAssert.Throws<InvalidOperationException>(() =>
            provisioner.BuildPlan(settings, workspace.Root, "TestUser", packageDir.Root));

        Assert.That(error!.Message, Does.Contain("NUGET_SCRATCH").And.Contain("absolute"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Provisioning_RejectsNonFileOwnershipBeforeElevation(bool appearsDuringGateAcquisition)
    {
        using var scope = new ProvisionScope();
        var plan = scope.BuildPlan(null);
        var ownerPath = scope.OwnerPath(plan);
        var gate = new CallbackProvisionGate(() => Directory.CreateDirectory(ownerPath));
        var provisioner = new WindowsSandboxProvisioner(scope.Elevator, gate);
        if (!appearsDuringGateAcquisition) Directory.CreateDirectory(ownerPath);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provisioner.ProvisionAsync(plan, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain(ownerPath).And.Contain("is not a regular file"));
            Assert.That(gate.AcquireCalls, Is.EqualTo(appearsDuringGateAcquisition ? 1 : 0));
            Assert.That(scope.Elevator.Requests, Is.Zero);
            Assert.That(Directory.Exists(scope.Home), Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Status_OnlyAnUnclaimedManagedKeyConflictsWithAnExternalScratch(bool hasManagedKey)
    {
        using var scope = new ScratchStatusScope();
        using var externalScratch = new TestTempDir();
        var home = scope.Home.Components.SandboxHome;
        var key  = SandboxManagedNuGetScratchLayout.Key(scope.Cache.Root);
        if (hasManagedKey)
            Directory.CreateDirectory(SandboxManagedNuGetScratchLayout.KeyDirectory(home, scope.Cache.Root));

        var diagnostics = await WindowsSandboxStateInspector.InspectScratchBindingsAsync(
            home, scope.Cache.Root, externalScratch.Root, null, key,
            CancellationToken.None);

        if (hasManagedKey)
            Assert.That(diagnostics.ConflictProblems, Has.Some.Contains("exists without an ownership declaration"));
        else
            Assert.That(diagnostics.ConflictProblems, Is.Empty, string.Join("; ", diagnostics.ConflictProblems));
    }

    [Test]
    public async Task Provisioning_FirstRunWithCustomScratchClaimsFullBindings()
    {
        using var scope = new ProvisionScope();
        var scratch = Path.Combine(scope.HomeParent.Root, "custom-scratch");
        var plan    = scope.BuildPlan(scratch);

        Assert.That(plan.NuGetScratchRoot, Is.Not.EqualTo(scratch), "the ACL key directory stays derived");

        var result = await scope.Provisioner.ProvisionAsync(plan, CancellationToken.None);

        var declaration = File.ReadAllText(scope.OwnerPath(plan));
        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(scope.Elevator.Requests, Is.EqualTo(1));
            Assert.That(declaration, Does.StartWith("THSCRATCHOWNER1"));
            Assert.That(declaration, Does.Contain("scratch=" + scratch));
            Assert.That(declaration, Does.Contain("packages=" + scope.Cache.Root));
        });
    }

    [Test]
    public async Task Provisioning_RepeatRunKeepsStructuredBindings()
    {
        using var scope = new ProvisionScope();
        var scratch = Path.Combine(scope.HomeParent.Root, "custom-scratch");
        var first   = scope.BuildPlan(scratch);
        await scope.Provisioner.ProvisionAsync(first, CancellationToken.None);
        var before = File.ReadAllText(scope.OwnerPath(first));

        var again = scope.BuildPlan(scratch);
        var result = await scope.Provisioner.ProvisionAsync(again, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(scope.Elevator.Requests, Is.EqualTo(2));
            Assert.That(File.ReadAllText(scope.OwnerPath(again)), Is.EqualTo(before),
                        "refresh must not downgrade a structured declaration to home-only");
        });
    }

    [Test]
    public async Task Provisioning_RealScratchConflictSkipsElevator()
    {
        using var scope = new ProvisionScope();
        var scratch    = Path.Combine(scope.HomeParent.Root, "custom-scratch");
        var plan       = scope.BuildPlan(scratch);
        var otherHome  = Path.Combine(scope.HomeParent.Root, "other-home");
        var otherScratch = Path.Combine(scope.HomeParent.Root, "other-scratch");
        SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            plan.EffectiveBindingCacheKey, otherHome, scope.Cache.Root, otherScratch, null);

        var error = await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => scope.Provisioner.ProvisionAsync(plan, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("no elevation was attempted"));
            Assert.That(scope.Elevator.Requests, Is.Zero);
        });
    }

    [Test]
    public async Task Provisioning_LegacyHomeOnlyDeclarationUpgradesForDeterministicScratch()
    {
        using var scope = new ProvisionScope();
        var plan   = scope.BuildPlan(null);
        var legacy = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope.Home)) + "\n";
        Directory.CreateDirectory(Path.GetDirectoryName(scope.OwnerPath(plan))!);
        File.WriteAllText(scope.OwnerPath(plan), legacy);

        var result = await scope.Provisioner.ProvisionAsync(plan, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(File.ReadAllText(scope.OwnerPath(plan)), Does.StartWith("THSCRATCHOWNER1"));
        });
    }

    [Test]
    public async Task Provisioning_LegacyHomeOnlyDeclarationRefusesForeignScratch()
    {
        using var scope = new ProvisionScope();
        var scratch = Path.Combine(scope.HomeParent.Root, "custom-scratch");
        var plan    = scope.BuildPlan(scratch);
        var legacy  = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope.Home)) + "\n";
        Directory.CreateDirectory(Path.GetDirectoryName(scope.OwnerPath(plan))!);
        File.WriteAllText(scope.OwnerPath(plan), legacy);

        var error = await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => scope.Provisioner.ProvisionAsync(plan, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("no elevation was attempted"));
            Assert.That(scope.Elevator.Requests, Is.Zero);
            Assert.That(File.ReadAllText(scope.OwnerPath(plan)), Is.EqualTo(legacy),
                        "a rejected legacy upgrade keeps the original declaration");
        });
    }

    [Test]
    public async Task Status_CustomScratchBindingClassifiesAsLegalOverrideAndExitsZero()
    {
        using var scope   = new ScratchStatusScope();
        using var fixture = new CliFixture();
        var custom   = Path.Combine(scope.Home.Components.SandboxHome, "custom-scratch");
        var settings = Config(scope.Home, scope.Cache.Root, custom).Settings!.WindowsSandbox!;
        SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            SandboxManagedNuGetScratchLayout.Key(scope.Cache.Root), scope.Home.Components.SandboxHome,
            scope.Cache.Root, custom, null);
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, Config(scope.Home, scope.Cache.Root, custom),
                                        CancellationToken.None);

        var diagnostics = await WindowsSandboxStateInspector.InspectScratchForSettingsAsync(
            settings, fixture.WorkingDirectory, null, CancellationToken.None);
        var exitCode = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                         CommandLine.Parse(["sandbox", "status"]),
                                                         CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.State, Is.EqualTo(SandboxManagedScratchInspectionState.CustomBinding));
            Assert.That(diagnostics.Problems, Is.Empty, string.Join("; ", diagnostics.Problems));
            Assert.That(exitCode, Is.EqualTo(0));
            Assert.That(fixture.Io.Output, Does.Contain("合法自定义覆盖"));
            Assert.That(fixture.Io.Output, Does.Not.Contain("[fail]"));
        });
    }

    [Test]
    public async Task InspectScratchBindings_ClassifiesOldGenerationAsMigratable()
    {
        using var scope = new ScratchStatusScope();
        var oldSid = "S-1-5-21-1-2-3-3001";
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            scope.Home.Components.SandboxHome, scope.Cache.Root, ScratchSpec(scope.Cache.Root, oldSid));
        var settings = Config(scope.Home, scope.Cache.Root).Settings!.WindowsSandbox!;

        var diagnostics = await WindowsSandboxStateInspector.InspectScratchForSettingsAsync(
            settings, Path.GetDirectoryName(scope.Home.Components.SandboxHome)!, null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.State, Is.EqualTo(SandboxManagedScratchInspectionState.MigratableGeneration));
            Assert.That(diagnostics.Problems, Has.Some.Contains("requires provisioning"));
            Assert.That(diagnostics.ConflictProblems, Is.Empty);
            Assert.That(scratch.Directory, Does.Exist);
        });
    }

    [Test]
    public async Task Status_OldScratchGenerationRequiresProvisioningAndExitsOne()
    {
        using var scope = new ScratchStatusScope();
        using var fixture = new CliFixture();
        var oldSid = "S-1-5-21-1-2-3-3003";
        SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            scope.Home.Components.SandboxHome, scope.Cache.Root, ScratchSpec(scope.Cache.Root, oldSid));
        var settings = Config(scope.Home, scope.Cache.Root).Settings!.WindowsSandbox!;
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, Config(scope.Home, scope.Cache.Root),
                                        CancellationToken.None);

        var diagnostics = await WindowsSandboxStateInspector.InspectScratchForSettingsAsync(
            settings, fixture.WorkingDirectory, null, CancellationToken.None);
        var exitCode = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                         CommandLine.Parse(["sandbox", "status"]),
                                                         CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.State, Is.EqualTo(SandboxManagedScratchInspectionState.MigratableGeneration));
            Assert.That(diagnostics.Problems, Has.Some.Contains("requires provisioning"));
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(fixture.Io.Output, Does.Contain("可迁移旧代").And.Contain("[fail]"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Status_ReportsOnlyThePreparedCommitForItsOwnCache(bool relevant)
    {
        using var scope      = new ScratchStatusScope();
        using var fixture    = new CliFixture();
        using var otherCache = new TestTempDir();
        var home = scope.Home.Components.SandboxHome;
        var cache = relevant ? scope.Cache.Root : otherCache.Root;
        var key = SandboxManagedNuGetScratchLayout.Key(cache);
        var scratch = SandboxManagedNuGetScratchLayout.KeyDirectory(home, cache);
        var owner = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        WritePreparedOwnerJournal(scope.Declarations.Root, owner,
            $"THSCRATCHOWNER1\nhome={Normalize(home)}\npackages={Normalize(cache)}\nscratch={Normalize(scratch)}\n");
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, Config(scope.Home, scope.Cache.Root),
                                        CancellationToken.None);

        var exitCode = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                         CommandLine.Parse(["sandbox", "status"]),
                                                         CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(relevant ? 1 : 0));
            Assert.That(fixture.Io.Output.Contains("pending ownership commit", StringComparison.Ordinal),
                        Is.EqualTo(relevant));
            Assert.That(File.Exists(owner), Is.False);
        });
    }

    [Test]
    public async Task Provisioning_ValidPendingPackageProjectionIsReadOnlyAndDoesNotBlockElevation()
    {
        using var scope = new ProvisionScope();
        var plan = scope.BuildPlan(null);
        var packagePath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(plan.EffectiveBindingCacheKey);
        WritePreparedOwnerJournal(scope.Declarations.Root, packagePath,
            $"THSCRATCHOWNER1\nhome={Normalize(scope.Home)}\npackages={Normalize(scope.Cache.Root)}\nscratch={Normalize(plan.EffectiveNuGetScratchRoot)}\n");
        var journalPath = SandboxManagedNuGetScratchOwnership.ResolveCommitJournalPath();
        var journalBeforeInspection = File.ReadAllBytes(journalPath);

        var diagnostics = await WindowsSandboxStateInspector.InspectScratchBindingsAsync(
            plan.Components.SandboxHome, plan.EffectiveNuGetPackagesRoot, plan.EffectiveNuGetScratchRoot,
            plan.EffectiveHttpCacheRoot, plan.EffectiveBindingCacheKey, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(journalPath), Is.EqualTo(journalBeforeInspection));
            Assert.That(File.Exists(packagePath), Is.False, "inspection must not materialize the projected owner");
        });
        var result = await scope.Provisioner.ProvisionAsync(plan, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Problems, Has.Some.Contains("pending ownership commit"));
            Assert.That(diagnostics.ConflictProblems, Is.Empty, string.Join("; ", diagnostics.ConflictProblems));
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(scope.Elevator.Requests, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Provisioning_PendingProjectedHttpScratchConflictSkipsElevator()
    {
        using var scope = new ProvisionScope();
        using var http  = new TestTempDir();
        var plan = scope.BuildPlan(null, http.Root);
        var httpPath = Path.Combine(scope.Declarations.Root,
            "http-" + SandboxManagedNuGetScratchLayout.Key(plan.EffectiveHttpCacheRoot!) + ".owner");
        WritePreparedOwnerJournal(scope.Declarations.Root, httpPath,
            $"THHTTPCACHEOWNER1\nhttp={Normalize(plan.EffectiveHttpCacheRoot!)}\nscratch={Normalize(Path.Combine(scope.Home, "other-scratch"))}\n");

        var error = await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => scope.Provisioner.ProvisionAsync(plan, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("different effective NUGET_SCRATCH"));
            Assert.That(error.Message, Does.Contain("no elevation was attempted"));
            Assert.That(scope.Elevator.Requests, Is.Zero);
            Assert.That(File.Exists(SandboxManagedNuGetScratchOwnership.ResolveCommitJournalPath()), Is.True,
                        "read-only preflight leaves the pending journal untouched");
        });
    }

    [Test]
    public async Task Status_DamagedScratchAclReportsFailAndExitsOne()
    {
        using var scope   = new ScratchStatusScope();
        using var fixture = new CliFixture();
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            scope.Home.Components.SandboxHome, scope.Cache.Root, ScratchSpec(scope.Cache.Root));
        SandboxRuntimeTempSlotTestSupport.Tamper(scratch.Directory, security =>
            security.AddAccessRule(SandboxRuntimeTempSlotTestSupport.AllowRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null).Value, FileSystemRights.Modify)));

        var settings = Config(scope.Home, scope.Cache.Root).Settings!.WindowsSandbox!;
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, Config(scope.Home, scope.Cache.Root),
                                        CancellationToken.None);
        var diagnostics = await WindowsSandboxStateInspector.InspectScratchForSettingsAsync(
            settings, fixture.WorkingDirectory, null, CancellationToken.None);
        var exitCode = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                         CommandLine.Parse(["sandbox", "status"]),
                                                         CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.State, Is.EqualTo(SandboxManagedScratchInspectionState.Damaged));
            Assert.That(diagnostics.Problems, Is.Not.Empty);
            Assert.That(string.Join("; ", diagnostics.Problems), Does.Contain(scratch.Directory));
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(fixture.Io.Output, Does.Contain("[fail]").And.Contain(scratch.Directory));
        });
    }

    [Test]
    public async Task Status_DamagedGenerationRecordReportsFailAndExitsOne()
    {
        using var scope   = new ScratchStatusScope();
        using var fixture = new CliFixture();
        SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            scope.Home.Components.SandboxHome, scope.Cache.Root, ScratchSpec(scope.Cache.Root));
        var normalizedHome = SandboxManagedScratchGenerationRecordStore.NormalizeHome(
            scope.Home.Components.SandboxHome);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(
            SandboxManagedNuGetScratchLayout.ContainerDirectory(normalizedHome));
        File.WriteAllText(recordPath, "{");

        var settings = Config(scope.Home, scope.Cache.Root).Settings!.WindowsSandbox!;
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, Config(scope.Home, scope.Cache.Root),
                                        CancellationToken.None);
        var diagnostics = await WindowsSandboxStateInspector.InspectScratchForSettingsAsync(
            settings, fixture.WorkingDirectory, null, CancellationToken.None);
        var exitCode = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
                                                         CommandLine.Parse(["sandbox", "status"]),
                                                         CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.State, Is.EqualTo(SandboxManagedScratchInspectionState.Damaged));
            Assert.That(string.Join("; ", diagnostics.Problems), Does.Contain("generation record"));
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(fixture.Io.Output, Does.Contain("[fail]").And.Contain("generation record"));
        });
    }

    [Test]
    public async Task Provisioning_MigratableOldAclWithCustomBindingDoesNotBlockElevation()
    {
        using var scope = new ProvisionScope();
        Directory.CreateDirectory(scope.Home);
        var customScratch = Path.Combine(scope.HomeParent.Root, "custom-scratch");
        var oldSid = "S-1-5-21-1-2-3-3002";
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            scope.Home, scope.Cache.Root, ScratchSpec(scope.Cache.Root, oldSid),
            effectiveScratchRoot : customScratch);
        var plan = scope.BuildPlan(customScratch);
        var previousGroups = WindowsSandboxStateInspector.SharedGroupLookupForTests;
        WindowsSandboxStateInspector.SharedGroupLookupForTests = OrdinaryGroup;

        WindowsSandboxProvisionResult result;
        try
        {
            result = await scope.Provisioner.ProvisionAsync(plan, CancellationToken.None);
        }
        finally
        {
            WindowsSandboxStateInspector.SharedGroupLookupForTests = previousGroups;
        }

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(SandboxProvisionOutcome.Completed));
            Assert.That(scope.Elevator.Requests, Is.EqualTo(1));
            AssertNoAllowRule(scratch.Directory, oldSid);
            Assert.That(result.PostInspection, Is.Not.Null);
        });
    }

    [Test]
    public async Task ProvisionCommand_ReportsCompletedWhenScratchRefreshIsCancelled()
    {
        using var scope = new ScratchStatusScope();
        using var leases = new TestTempDir();
        using var fixture = new CliFixture();
        using var cancellation = new CancellationTokenSource();
        await UserConfigStore.SaveAsync(fixture.UserConfigPath, Config(scope.Home, scope.Cache.Root),
                                        CancellationToken.None);
        var elevator = new RecordingElevator();
        var provisioner = new WindowsSandboxProvisioner(elevator, new GlobalDenyReadRefreshGate(leases.Root), null,
            resolveScratchSharedGroups: _ =>
            {
                cancellation.Cancel();
                return [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)];
            });

        var exitCode = await SandboxCommand.ExecuteAsync(fixture.CreateContext(),
            CommandLine.Parse(["sandbox", "provision", "--yes"]), cancellation.Token, provisioner);
        var audit = await File.ReadAllTextAsync(Path.Combine(scope.Home.Components.SandboxDirectory,
                                                             "tinyharness-provision.jsonl"));

        Assert.Multiple(() =>
        {
            Assert.That(cancellation.IsCancellationRequested, Is.True);
            Assert.That(elevator.Requests, Is.EqualTo(1));
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(fixture.Io.Output, Does.Contain("refresh was cancelled").And.Contain("provisioning 已完成"));
            Assert.That(audit, Does.Contain("\"completed\""));
        });
    }

    private static void AssertNoAllowRule(string directory, string sid)
    {
        var allow = SandboxRuntimeTempSlotTestSupport.ReadAccess(directory)
                                                     .GetAccessRules(true, false, typeof(SecurityIdentifier))
                                                     .Cast<FileSystemAccessRule>()
                                                     .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                                                                  rule.IdentityReference.Value == sid);
        Assert.That(allow, Is.False, $"'{sid}' must no longer be granted on '{directory}'");
    }

    private static string Normalize(string path) => SandboxManagedNuGetScratchLayout.NormalizePath(
        path, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam);

    private static void WritePreparedOwnerJournal(string directory, string ownerPath, string expected)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ".ownership.lock"), string.Empty);
        var journal = new SandboxManagedNuGetScratchCommitJournal(SandboxManagedNuGetScratchCommitState.Prepared,
        [new SandboxManagedNuGetScratchCommitItem(ownerPath, Encoding.UTF8.GetBytes(expected), [], false)]);
        File.WriteAllText(SandboxManagedNuGetScratchOwnership.ResolveCommitJournalPath(), journal.Serialize());
    }

    private static SandboxManagedNuGetScratchAclSpec ScratchSpec(
        string cache, string sharedSid = SandboxRuntimeTempSlotTestSupport.SandboxSharedSid) =>
        SandboxManagedNuGetScratchAclSpec.Create(
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            ],
            [new SecurityIdentifier(sharedSid)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)],
            SandboxManagedNuGetScratchLayout.CapabilitySid(SandboxManagedNuGetScratchLayout.Key(cache)));

    private static SecurityIdentifier? OrdinaryGroup(string name) =>
        name == SandboxRuntimeTempSlotPrincipalsResolver.SandboxUsersGroupName
            ? new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)
            : null;

    private sealed class ScratchStatusScope : IDisposable
    {
        private readonly string?                            _previousDirectory;
        private readonly Func<string, SecurityIdentifier?>? _previousGroups;

        public ScratchStatusScope()
        {
            _previousDirectory = SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests;
            _previousGroups    = WindowsSandboxStateInspector.SharedGroupLookupForTests;
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = Declarations.Root;
            WindowsSandboxStateInspector.SharedGroupLookupForTests = OrdinaryGroup;
            Home = new SandboxTestHome();
        }

        public TestTempDir Declarations { get; } = new();

        public TestTempDir Cache { get; } = new();

        public SandboxTestHome Home { get; }

        public void Dispose()
        {
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests      = _previousDirectory;
            WindowsSandboxStateInspector.SharedGroupLookupForTests = _previousGroups;
            Home.Dispose();
            Cache.Dispose();
            Declarations.Dispose();
        }
    }

    private sealed class ProvisionScope : IDisposable
    {
        private readonly string? _previousOverride;

        public ProvisionScope()
        {
            _previousOverride = SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests;
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = Declarations.Root;
            WriteBundledComponents(PackageDir.Root);
            Home = Path.Combine(HomeParent.Root, "sandbox-home");
            Provisioner = new WindowsSandboxProvisioner(Elevator, new GlobalDenyReadRefreshGate(Leases.Root), null,
                              resolveScratchSharedGroups : _ =>
                                  [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)]);
        }

        public TestTempDir Declarations { get; } = new();

        public TestTempDir Leases { get; } = new();

        public TestTempDir PackageDir { get; } = new();

        public TestTempDir Workspace { get; } = new();

        public TestTempDir HomeParent { get; } = new();

        public TestTempDir Cache { get; } = new();

        public HomeCreatingElevator Elevator { get; } = new();

        public WindowsSandboxProvisioner Provisioner { get; }

        public string Home { get; }

        public WindowsSandboxProvisionPlan BuildPlan(string? scratch, string? httpCache = null, string? home = null)
        {
            var extras = new Dictionary<string, string> { ["NUGET_PACKAGES"] = Cache.Root };
            if (scratch is not null) extras["NUGET_SCRATCH"] = scratch;
            if (httpCache is not null) extras["NUGET_HTTP_CACHE_PATH"] = httpCache;
            return Provisioner.BuildPlan(new WindowsSandboxSettings
            {
                SandboxHome      = home ?? Home,
                ExtraEnvironment = extras
            }, Workspace.Root, "TestUser", PackageDir.Root);
        }

        public string OwnerPath(WindowsSandboxProvisionPlan plan) =>
            SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(plan.EffectiveBindingCacheKey);

        public void Dispose()
        {
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = _previousOverride;
            Declarations.Dispose();
            Leases.Dispose();
            PackageDir.Dispose();
            Workspace.Dispose();
            HomeParent.Dispose();
            Cache.Dispose();
        }
    }

    private sealed class PausedElevator(SandboxSetupElevationResult result) : ISandboxSetupElevator
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SandboxSetupElevationResult> ElevateAsync(
            WindowsSandboxComponents components, string base64Payload, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (result is { Outcome: SandboxSetupElevationOutcome.Completed, ExitCode: 0 })
                Directory.CreateDirectory(components.SandboxHome);
            return result;
        }
    }

    private sealed class HomeCreatingElevator : ISandboxSetupElevator
    {
        public int Requests { get; private set; }

        public Task<SandboxSetupElevationResult> ElevateAsync(
            WindowsSandboxComponents components, string base64Payload, CancellationToken cancellationToken)
        {
            Requests++;
            Directory.CreateDirectory(components.SandboxHome);
            return Task.FromResult(SandboxSetupElevationResult.Completed0);
        }
    }

    private static void WriteBundledComponents(string appRoot)
    {
        var sandboxDir = Path.Combine(appRoot, "sandbox");
        Directory.CreateDirectory(sandboxDir);
        File.WriteAllText(Path.Combine(sandboxDir, WindowsSandboxComponentResolver.SetupExecutableFileName),
                          "stub-setup");
        File.WriteAllText(Path.Combine(sandboxDir, WindowsSandboxComponentResolver.RunnerExecutableFileName),
                          "stub-runner");
    }

    private static UserConfig Config(SandboxTestHome home, string? cacheRoot, string? scratchRoot = null)
    {
        Dictionary<string, string>? extras = null;
        if (cacheRoot is not null)
        {
            extras = new Dictionary<string, string> { ["NUGET_PACKAGES"] = cacheRoot };
            if (scratchRoot is not null) extras["NUGET_SCRATCH"] = scratchRoot;
        }

        return new UserConfig
        {
            Settings = new UserConfigSettings
            {
                WindowsSandbox = new WindowsSandboxSettings
                {
                    Enabled              = true,
                    SetupExecutablePath  = home.Components.SetupExecutablePath,
                    RunnerExecutablePath = home.Components.RunnerExecutablePath,
                    SandboxHome          = home.Components.SandboxHome,
                    ExtraEnvironment     = extras
                }
            }
        };
    }

    private sealed class RecordingElevator : ISandboxSetupElevator
    {
        public int Requests { get; private set; }

        public Task<SandboxSetupElevationResult> ElevateAsync(
            WindowsSandboxComponents components, string base64Payload, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(SandboxSetupElevationResult.Completed0);
        }
    }

    private sealed class CallbackProvisionGate(Action onAcquire) : ISandboxDenyReadRefreshGate
    {
        public int AcquireCalls { get; private set; }

        public Task<ISandboxDenyReadRefreshGateHandle?> TryAcquireAsync(
            string sandboxHome, TimeSpan timeout, CancellationToken cancellationToken)
        {
            AcquireCalls++;
            onAcquire();
            return Task.FromResult<ISandboxDenyReadRefreshGateHandle?>(new GateHandle());
        }

        private sealed class GateHandle : ISandboxDenyReadRefreshGateHandle
        {
            public void ReleaseWhenConfirmed(Task<bool> helperExitConfirmation) { }

            public void Dispose() { }
        }
    }

    private sealed class CliFixture : IDisposable
    {
        private readonly TestTempDir _configDirectory = new();

        public FakeCliConsole Io { get; } = new();

        public string UserConfigPath => Path.Combine(_configDirectory.Root, "user-config.json");

        public string WorkingDirectory => _configDirectory.Root;

        public CommandContext CreateContext() => new()
        {
            Io               = Io,
            Credentials      = new FakeCredentialStore(),
            UserConfigPath   = UserConfigPath,
            WorkingDirectory = _configDirectory.Root
        };

        public void Dispose() => _configDirectory.Dispose();
    }

    private sealed class FakeCliConsole : ICliConsole
    {
        private readonly StringBuilder _output = new();

        public string Output => _output.ToString();

        public bool IsInteractive => false;

        public Task WriteAsync(string text, CancellationToken cancellationToken)
        {
            _output.Append(text);
            return Task.CompletedTask;
        }

        public Task WriteLineAsync(string text, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _output.AppendLine(text);
            return Task.CompletedTask;
        }

        public Task WriteErrorLineAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<string?> ReadLineAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ReadHiddenLineAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private sealed class FakeCredentialStore : ICredentialStore
    {
        public bool IsSupported => false;

        public void Save(string targetName, string secret) { }

        public string? Read(string targetName) => null;

        public bool Delete(string targetName) => false;
    }
}
