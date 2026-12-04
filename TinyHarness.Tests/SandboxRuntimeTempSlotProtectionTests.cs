using System.Diagnostics;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         runtime-tmp-v2 保护路径与写根互斥测试：C1 清单包含槽位容器；写根与 &lt;home&gt;\runtime-tmp-v2
///         无条件双向互斥——覆盖容器（home、home 祖先与 junction 别名）、等于容器、落入容器都拒绝，且
///         不依赖共享清单或容器已创建；组合、执行期 refresh、C2 入口/退出恢复、provisioning 与工作区 ACL
///         准备/提权 helper 共用同一校验；合法的工作区、基础设施（tmp/tools/nuget-cache）、相邻目录与
///         附加写根不被误拒。
///     </para>
///     <para>
///         Runtime-tmp-v2 protected-path and write-root mutual-exclusion tests: the C1 manifest carries
///         the slot container, and write roots are bidirectionally excluded from &lt;home&gt;\runtime-tmp-v2
///         without conditions — covering the container (the home, a home ancestor, or a junction alias),
///         equaling it, and falling inside it are all refused even without the shared manifest or an
///         existing container. Composition, the execution-time refresh, C2 entry/exit restore,
///         provisioning, and workspace ACL preparation/helper validation share the same check, while
///         legitimate workspaces, infrastructure roots (tmp/tools/nuget-cache), adjacent directories, and
///         additional write roots are not falsely refused.
///     </para>
/// </summary>
public sealed class SandboxRuntimeTempSlotProtectionTests
{
    private const string WriteRootLabel = "sandbox write root";

    [Test]
    public void ComposeManifest_IncludesRuntimeTempSlotContainerAlongsideLeaseAndDisableState()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox protection paths are Windows-only.");

        using var home = new SandboxTestHome();
        var container = SandboxRuntimeTempSlotLayout.ContainerDirectory(home.Components.SandboxHome);

        var manifest = SandboxProtectedPathsStore.ComposeManifest(home.Components, null);

        Assert.Multiple(() =>
        {
            Assert.That(manifest.Any(path => SamePath(path, container)), Is.True,
                        $"The manifest must contain the runtime temp slot container '{container}'.");
            // 与持久化提权租约目录、共享 C2 禁用状态目录同级保护。
            Assert.That(manifest.Any(path => SamePath(path, SandboxProvisionLeaseStore.ResolveDefaultLeaseDirectory())),
                        Is.True, "provisioning lease directory");
            Assert.That(manifest.Any(path => SamePath(path, AuthorizedReadDisableFile.DefaultSharedStateDirectory)),
                        Is.True, "shared authorized-read disable state directory");
        });
    }

    [Test]
    public void ValidateWriteRoots_RejectsContainerAndAncestorDirections_WithoutSharedManifest()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox protection paths are Windows-only.");

        using var homeParent = new TestTempDir();
        using var home       = new SandboxTestHome(homeParent.Root);
        using var linkHolder = new TestTempDir();
        var       homePath   = home.Components.SandboxHome;
        var       container  = Directory.CreateDirectory(SandboxRuntimeTempSlotLayout.ContainerDirectory(homePath)).FullName;

        // 共享 C1 清单缺席时 always-on 分支也必须生效。
        Assert.That(File.Exists(SandboxProtectedPathsStore.ResolvePath(home.Components)), Is.False,
                    "precondition: no shared protected-path manifest");

        var links = new List<string>();
        try
        {
            links.Add(CreateJunction(linkHolder.Root, "container-link", container));
            links.Add(CreateJunction(linkHolder.Root, "home-link", homePath));

            // 双向：等于容器、落入容器、home 本身、home 祖先、junction 到 home 与 junction 到容器都拒绝。
            var roots = new[]
            {
                container,
                Path.Combine(container, SandboxRuntimeTempSlotLayout.MetadataDirectoryName),
                Path.Combine(container, SandboxRuntimeTempSlotLayout.SlotsDirectoryName,
                             SandboxRuntimeTempSlotLayout.SlotName(0)),
                links[0],
                homePath,
                homeParent.Root,
                links[1],
                Path.Combine(links[1], SandboxRuntimeTempSlotLayout.ContainerDirectoryName)
            };

            foreach (var root in roots)
            {
                var error = TestAssert.Throws<InvalidOperationException>(() =>
                    WindowsSandboxComposer.ValidateWriteRootsAgainstRegisteredProtectedPaths(
                        [root], homePath, WriteRootLabel));

                Assert.Multiple(() =>
                {
                    Assert.That(error.Message, Does.Contain("runtime temp slot container"), root);
                    Assert.That(error.Message, Does.Contain("bidirectionally"), root);
                    Assert.That(error.Message, Does.Contain("slot leases and metadata"), root);
                    Assert.That(error.Message, Does.Contain("refusing the operation"), root);
                });
            }
        }
        finally
        {
            DeleteJunctions(links);
        }
    }

    [Test]
    public void ValidateWriteRoots_RejectsHomeJunctionAlias_WhenContainerNotCreated()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox protection paths are Windows-only.");

        using var home       = new SandboxTestHome();
        using var linkHolder = new TestTempDir();
        var       homePath   = home.Components.SandboxHome;
        var       container  = SandboxRuntimeTempSlotLayout.ContainerDirectory(homePath);

        // 容器尚未创建、home 也未通过别名物化该子目录：junction 别名仍须按最终落点 + 缺失尾部段判定。
        Assert.That(Directory.Exists(container), Is.False, "precondition: the container is not created yet");

        var link = CreateJunction(linkHolder.Root, "home-link", homePath);
        try
        {
            var roots = new[]
            {
                link,
                Path.Combine(link, SandboxRuntimeTempSlotLayout.ContainerDirectoryName),
                Path.Combine(link, SandboxRuntimeTempSlotLayout.ContainerDirectoryName,
                             SandboxRuntimeTempSlotLayout.MetadataDirectoryName)
            };

            foreach (var root in roots)
            {
                var error = TestAssert.Throws<InvalidOperationException>(() =>
                    WindowsSandboxComposer.ValidateWriteRootsAgainstRegisteredProtectedPaths(
                        [root], homePath, WriteRootLabel));

                Assert.Multiple(() =>
                {
                    Assert.That(error.Message, Does.Contain("runtime temp slot container"), root);
                    Assert.That(error.Message, Does.Contain("refusing the operation"), root);
                });
            }

            // 校验本身绝不创建容器或 home 内的任何新目录。
            Assert.That(Directory.Exists(container), Is.False);
        }
        finally
        {
            DeleteJunctions([link]);
        }
    }

    [Test]
    public void ValidateWriteRoots_RejectsContainerAncestor_WhenSharedManifestRegistersHome()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox protection paths are Windows-only.");

        using var home     = new SandboxTestHome();
        var       homePath = home.Components.SandboxHome;

        // 登记 home 后同样由无条件的容器双向校验拒绝覆盖方向（共享清单规则不再是唯一防线）。
        SandboxProtectedPathsStore.WriteIfChanged(home.Components,
                                                  SandboxProtectedPathsStore.ComposeManifest(home.Components, null));

        var error = TestAssert.Throws<InvalidOperationException>(() =>
            WindowsSandboxComposer.ValidateWriteRootsAgainstRegisteredProtectedPaths(
                [homePath], homePath, WriteRootLabel));

        Assert.Multiple(() =>
        {
            Assert.That(error.Message, Does.Contain("runtime temp slot container"));
            Assert.That(error.Message, Does.Contain("covers it, equals it, or falls inside it"));
        });
    }

    [Test]
    public void ValidateWriteRoots_AcceptsWorkspaceInfrastructureAndAdditionalRoots()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox protection paths are Windows-only.");

        using var home       = new SandboxTestHome();
        using var workspace  = new TestTempDir();
        using var additional = new TestTempDir();
        var       homePath   = home.Components.SandboxHome;

        var roots = new[]
        {
            workspace.Root,
            home.WorkspaceRoot,
            additional.Root,
            Path.Combine(homePath, "tmp"),
            Path.Combine(homePath, "tools"),
            Path.Combine(homePath, "nuget-cache"),
            // 与容器相邻但互不覆盖的目录也是合法写根。
            Path.Combine(homePath, SandboxRuntimeTempSlotLayout.ContainerDirectoryName + "-adjacent")
        };

        Assert.DoesNotThrow(() =>
            WindowsSandboxComposer.ValidateWriteRootsAgainstRegisteredProtectedPaths(roots, homePath, WriteRootLabel));
    }

    [Test]
    public void Compose_AcceptsDefaultInfrastructureAndAdditionalWriteRoots()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox composer is Windows-only.");

        using var home       = new SandboxTestHome();
        using var workspace  = new TestTempDir();
        using var additional = new TestTempDir();
        var settings = new WindowsSandboxSettings
        {
            Enabled              = true,
            SandboxHome          = home.Components.SandboxHome,
            SetupExecutablePath  = home.Components.SetupExecutablePath,
            RunnerExecutablePath = home.Components.RunnerExecutablePath,
            AdditionalWriteRoots = [additional.Root]
        };

        var composed  = WindowsSandboxComposer.Compose(settings, workspace.Root);
        var container = SandboxRuntimeTempSlotLayout.ContainerDirectory(settings.SandboxHome);
        var manifest  = SandboxProtectedPathsStore.ReadRegisteredPathsForHome(settings.SandboxHome);

        Assert.Multiple(() =>
        {
            Assert.That(composed.Components.SandboxHome, Is.EqualTo(settings.SandboxHome));
            Assert.That(manifest.Any(path => SamePath(path, container)), Is.True,
                        $"The composed manifest must contain '{container}'.");
            // 容器缺席不阻止组合：组合只校验与登记路径，不预创建 runtime-tmp-v2。
            Assert.That(Directory.Exists(container), Is.False,
                        "Composition must not create the runtime temp slot container.");
        });

        // 清单已含 home 与容器后再次组合：默认 tmp/tools/nuget-cache 与附加写根仍不被新规则拒绝。
        Assert.DoesNotThrow(() => WindowsSandboxComposer.Compose(settings, workspace.Root));
    }

    [Test]
    public void Compose_ConfiguredTempRootPointingAtRuntimeTempSlotContainer_IsRefused()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox composer is Windows-only.");

        using var home       = new SandboxTestHome();
        using var workspace  = new TestTempDir();
        using var linkHolder = new TestTempDir();
        var       homePath   = home.Components.SandboxHome;
        var container = Directory.CreateDirectory(SandboxRuntimeTempSlotLayout.ContainerDirectory(homePath)).FullName;

        var settings = new WindowsSandboxSettings
        {
            Enabled              = true,
            SandboxHome          = homePath,
            SetupExecutablePath  = home.Components.SetupExecutablePath,
            RunnerExecutablePath = home.Components.RunnerExecutablePath
        };

        var directError = TestAssert.Throws<InvalidOperationException>(() =>
            WindowsSandboxComposer.Compose(settings with { SandboxTempRoot = container }, workspace.Root));

        Assert.Multiple(() =>
        {
            Assert.That(directError.Message, Does.Contain("sandbox integrity path"));
            Assert.That(directError.Message, Does.Contain(SandboxRuntimeTempSlotLayout.ContainerDirectoryName));
        });

        var link = CreateJunction(linkHolder.Root, "temp-root-link", container);
        try
        {
            // junction 别名按最终落点识别：配置的 temp 根同样在组合期被拒绝。
            var aliasError = TestAssert.Throws<InvalidOperationException>(() =>
                WindowsSandboxComposer.Compose(settings with { SandboxTempRoot = link }, workspace.Root));

            Assert.Multiple(() =>
            {
                Assert.That(aliasError.Message, Does.Contain("sandbox integrity path"));
                Assert.That(aliasError.Message, Does.Contain(SandboxRuntimeTempSlotLayout.ContainerDirectoryName));
            });
        }
        finally
        {
            DeleteJunctions([link]);
        }
    }

    [Test]
    public void ResolveGrantScope_RejectsGrantRootsAliasedToRuntimeTempSlotContainer()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox composer is Windows-only.");

        using var home       = new SandboxTestHome();
        using var linkHolder = new TestTempDir();
        var       homePath   = home.Components.SandboxHome;
        var container = Directory.CreateDirectory(SandboxRuntimeTempSlotLayout.ContainerDirectory(homePath)).FullName;
        var policy = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite, home.WorkspaceRoot,
                                                   new Dictionary<string, string> { ["TEMP"] = home.WorkspaceRoot });

        var link = CreateJunction(linkHolder.Root, "grant-link", container);
        try
        {
            var writeError = TestAssert.Throws<InvalidOperationException>(() =>
                WindowsSandboxComposer.ResolveGrantScope(policy, home.Components, null, [link], null));

            Assert.Multiple(() =>
            {
                Assert.That(writeError.Message, Does.Contain("grant write root"));
                Assert.That(writeError.Message, Does.Contain("runtime temp slot container"));
                Assert.That(writeError.Message, Does.Contain("slot leases and metadata"));
                Assert.That(writeError.Message, Does.Contain("refusing the grant scope"));
            });

            // 元数据写路径校验同样覆盖该容器（先于"仅允许内置元数据子目录"白名单命中）。
            var metadataError = TestAssert.Throws<InvalidOperationException>(() =>
                WindowsSandboxComposer.ResolveGrantScope(policy, home.Components, null, null, [link]));

            Assert.Multiple(() =>
            {
                Assert.That(metadataError.Message, Does.Contain("grant metadata write path"));
                Assert.That(metadataError.Message, Does.Contain("runtime temp slot container"));
                Assert.That(metadataError.Message, Does.Contain("refusing the grant scope"));
            });

            // 覆盖方向（grant 写根/元数据写路径是 home 或更上层祖先）同样被拒：home 覆盖凭据目录，
// 凭据保护先于容器双向校验命中，绝不因容器校验而放行。
            var coveringWriteError = TestAssert.Throws<InvalidOperationException>(() =>
                WindowsSandboxComposer.ResolveGrantScope(policy, home.Components, null, [homePath], null));
            Assert.Multiple(() =>
            {
                Assert.That(coveringWriteError.Message, Does.Contain("grant write root"));
                Assert.That(coveringWriteError.Message, Does.Contain("credentials directory"));
            });

            var coveringMetadataError = TestAssert.Throws<InvalidOperationException>(() =>
                WindowsSandboxComposer.ResolveGrantScope(policy, home.Components, null, null, [homePath]));
            Assert.Multiple(() =>
            {
                Assert.That(coveringMetadataError.Message, Does.Contain("grant metadata write path"));
                Assert.That(coveringMetadataError.Message, Does.Contain("credentials directory"));
            });
        }
        finally
        {
            DeleteJunctions([link]);
        }
    }

    [Test]
    public async Task RefreshPreflight_RejectsWriteRootsCoveringContainerBeforeRefresh()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox backend is Windows-only.");

        using var home     = new SandboxTestHome();
        var       homePath = home.Components.SandboxHome;
        // 故意让策略工作区与 TEMP 落在 home 上：payload 写根覆盖容器，refresh 之前必须拒绝。
        var targetEnvironment = new Dictionary<string, string> { ["TEMP"] = homePath };
        var policy = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite, homePath, targetEnvironment);
        var setup = new FakeSetupInvoker();
        var launcher = new FakeSandboxRunnerLauncher
        {
            RunnerBody = (_, _, _) => Task.CompletedTask
        };
        var backend = new WindowsSandboxBackend(home.Components, policy, targetEnvironment,
                                                slotEnvironmentExtras : new Dictionary<string, string>(),
                                                setupInvoker : setup,
                                                credentialSource : new FakeCredentialSource(),
                                                desktopFactory : new FakeDesktopFactory(),
                                                runnerLauncher : launcher,
                                                allowNullDeviceAccess : _ => { });
        var plan = new PreparedProcessExecution("cmd.exe", ["/c", "whoami"], homePath, 10, false, null);

        var error = await TestAssert.ThrowsAsync<ProcessExecutionStartException>(() =>
            backend.ExecuteAsync(plan, new RecordingOutputCapture(), new RecordingOutputCapture(),
                                 CancellationToken.None));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("runtime temp slot container", error!.Message, StringComparison.Ordinal);
            TestAssert.Contains("refusing the operation", error.Message, StringComparison.Ordinal);
            // refresh 与启动绝不发生：命令保持未启动。
            Assert.That(setup.RefreshPayloads, Is.Empty);
            Assert.That(launcher.LastRequest, Is.Null);
            // 校验不依赖共享清单，也不要求容器已创建。
            Assert.That(File.Exists(SandboxProtectedPathsStore.ResolvePath(home.Components)), Is.False);
            Assert.That(Directory.Exists(SandboxRuntimeTempSlotLayout.ContainerDirectory(homePath)), Is.False);
        });
    }

    [Test]
    public async Task CoordinatorRestoreAndEntryRecovery_RejectWriteRootsCoveringContainer()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox coordinator is Windows-only.");

        using var home     = new SandboxTestHome();
        var       homePath = home.Components.SandboxHome;
        var       denyPath = Directory.CreateDirectory(Path.Combine(homePath, "sensitive")).FullName;
        // 故意让策略工作区与 TEMP 落在 home 上：恢复 payload 的写根覆盖容器，恢复 refresh 前必须拒绝。
        var policy = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite, homePath,
                                                   new Dictionary<string, string> { ["TEMP"] = homePath })
                                          with { DenyReadPaths = [denyPath] };
        var plan = new PreparedProcessExecution("cmd.exe", ["/c", "echo", "hi"], homePath, 10, false, null)
        {
            GrantScope = new SandboxGrantScope
            {
                ReadRoots          = [denyPath],
                WriteRoots         = [],
                MetadataWritePaths = []
            }
        };
        var exitStore = new AuthorizedReadDisableFile(home.Components, Path.Combine(home.WorkspaceRoot, "c2-exit-state"));

        AuthorizedReadCoordinator CreateCoordinator(AuthorizedReadDisableFile store, FakeSetupInvoker restore) =>
            new(new FakeProcessExecutionBackend { ExitCode = 0 }, home.Components, policy,
                restoreInvoker : restore,
                windowLock : new ScriptedWindowLock(),
                disableStore : store,
                capabilityProbe : _ => Task.FromResult<uint>(WindowsSandboxComponents.AuthorizedSetupVersion),
                postRefreshValidation : (_, _) => Task.CompletedTask);

        static Task<ProcessExecutionResult> ExecuteAsync(AuthorizedReadCoordinator coordinator,
                                                         PreparedProcessExecution plan) =>
            coordinator.ExecuteAsync(plan, new RecordingOutputCapture(), new RecordingOutputCapture(),
                                     CancellationToken.None);

        // 1) 退出恢复：命令结果照常返回，但恢复 refresh 被容器校验拒绝且不向 helper 下发，持久化禁用。
        var exitRestore = new FakeSetupInvoker();
        var result      = await ExecuteAsync(CreateCoordinator(exitStore, exitRestore), plan);
        var disabledState = await exitStore.ReadStateAsync(CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(0));
            Assert.That(exitRestore.RefreshPayloads, Is.Empty,
                        "the exit restore refresh must never be dispatched for a covering write root");
            Assert.That(disabledState.Disabled, Is.True);
            Assert.That(disabledState.Kind, Is.EqualTo(AuthorizedReadDisableKind.RestoreFailed));
            TestAssert.Contains("runtime temp slot container", disabledState.Reason!, StringComparison.Ordinal);
        });

        // 2) 入口恢复：独立状态目录里只放可刷新恢复的 RestoreFailed 禁用（不含 WindowOpen 守卫），
        //    新实例尝试恢复时恢复 payload 构造即被拒绝并保持禁用。
        var entryStore = new AuthorizedReadDisableFile(home.Components, Path.Combine(home.WorkspaceRoot, "c2-entry-state"));
        await entryStore.DisableAsync("restore failed: earlier window", AuthorizedReadDisableKind.RestoreFailed, null,
                                      CancellationToken.None);
        var entryRestore = new FakeSetupInvoker();
        var blocked = await TestAssert.ThrowsAsync<ProcessExecutionStartException>(() =>
            ExecuteAsync(CreateCoordinator(entryStore, entryRestore), plan));
        var stillDisabled = await entryStore.ReadStateAsync(CancellationToken.None);
        Assert.Multiple(() =>
        {
            TestAssert.Contains("Authorized execution is disabled", blocked!.Message, StringComparison.Ordinal);
            TestAssert.Contains("runtime temp slot container", blocked.Message, StringComparison.Ordinal);
            Assert.That(entryRestore.RefreshPayloads, Is.Empty,
                        "the entry recovery refresh must never be dispatched for a covering write root");
            Assert.That(stillDisabled.Disabled, Is.True);
        });
    }

    [Test]
    public void AclPreparationScope_RejectsTargetAndWriteRootsInsideOrCoveringContainer()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows workspace ACL grant is Windows-only.");

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var       homePath  = home.Components.SandboxHome;
        var settings = new WindowsSandboxSettings
        {
            Enabled              = true,
            SandboxHome          = homePath,
            SetupExecutablePath  = home.Components.SetupExecutablePath,
            RunnerExecutablePath = home.Components.RunnerExecutablePath
        };
        var target = WorkspaceDirectoryIdentity.Capture(workspace.Root);

        // 合法目标与写根不被误拒。
        var legalGrant = new ProcessWorkspaceAclGrant([], [workspace.Root], settings);
        Assert.DoesNotThrow(() => legalGrant.ValidatePreparationScope(target));

        // 写根覆盖 home（因此覆盖容器）即拒绝。
        var coveringError = TestAssert.Throws<InvalidOperationException>(() =>
            new ProcessWorkspaceAclGrant([], [homePath], settings).ValidatePreparationScope(target));
        Assert.Multiple(() =>
        {
            Assert.That(coveringError.Message, Does.Contain("runtime temp slot container"));
            Assert.That(coveringError.Message, Does.Contain("workspace ACL preparation write root"));
        });

        // 待授权目标等于容器或落入容器（元数据/槽位目录）同样拒绝。
        var container = Directory.CreateDirectory(SandboxRuntimeTempSlotLayout.ContainerDirectory(homePath)).FullName;
        var metadata  = Directory.CreateDirectory(Path.Combine(container,
                                                               SandboxRuntimeTempSlotLayout.MetadataDirectoryName))
                                 .FullName;
        foreach (var insideTarget in new[] { container, metadata })
        {
            var identity = WorkspaceDirectoryIdentity.Capture(insideTarget);
            var error = TestAssert.Throws<InvalidOperationException>(() =>
                new ProcessWorkspaceAclGrant([], [], settings).ValidatePreparationScope(identity));
            Assert.Multiple(() =>
            {
                Assert.That(error.Message, Does.Contain("runtime temp slot container"), insideTarget);
                Assert.That(error.Message, Does.Contain(insideTarget), insideTarget);
            });
        }
    }

    [Test]
    public void HelperGrantScopeRecheck_RejectsTargetInsideContainerAndInvalidHome()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows workspace ACL helper is Windows-only.");

        using var home       = new SandboxTestHome();
        using var workspace  = new TestTempDir();
        using var linkHolder = new TestTempDir();
        var       homePath   = home.Components.SandboxHome;
        var context = new WorkspaceSandboxAclContext(homePath, "S-1-5-21-1-2-3-1001", "S-1-5-21-1-2-3-1002");
        var target  = WorkspaceDirectoryIdentity.Capture(workspace.Root);

        // 合法目标通过：helper 随后才进入保护路径与 ACL 修复。
        Assert.DoesNotThrow(() => ProcessWorkspaceAclGrant.ValidateSandboxHomeAndGrantTarget(target, context));

        // 目标落入容器（元数据目录）即拒绝。
        var container = Directory.CreateDirectory(SandboxRuntimeTempSlotLayout.ContainerDirectory(homePath)).FullName;
        var metadata  = Directory.CreateDirectory(Path.Combine(container,
                                                               SandboxRuntimeTempSlotLayout.MetadataDirectoryName))
                                 .FullName;
        var insideError = TestAssert.Throws<InvalidOperationException>(() =>
            ProcessWorkspaceAclGrant.ValidateSandboxHomeAndGrantTarget(
                WorkspaceDirectoryIdentity.Capture(metadata), context));
        Assert.Multiple(() =>
        {
            Assert.That(insideError.Message, Does.Contain("runtime temp slot container"));
            Assert.That(insideError.Message, Does.Contain("workspace authorization target"));
        });

        // 目标是 home 本身（覆盖容器）同样拒绝。
        Assert.Throws<InvalidOperationException>(() =>
            ProcessWorkspaceAclGrant.ValidateSandboxHomeAndGrantTarget(
                WorkspaceDirectoryIdentity.Capture(homePath), context));

        // sandbox home 缺失：helper 独立复核直接拒绝，绝不下发 ACL 变更。
        using var freshParent = new TestTempDir();
        var missingContext = context with { SandboxHome = Path.Combine(freshParent.Root, "missing-home") };
        var missingError = TestAssert.Throws<InvalidDataException>(() =>
            ProcessWorkspaceAclGrant.ValidateSandboxHomeAndGrantTarget(target, missingContext));
        TestAssert.Contains("does not exist", missingError.Message, StringComparison.Ordinal);

        // sandbox home 是链接：同样拒绝。
        var link = CreateJunction(linkHolder.Root, "helper-home-link", homePath);
        try
        {
            var linkError = TestAssert.Throws<InvalidDataException>(() =>
                ProcessWorkspaceAclGrant.ValidateSandboxHomeAndGrantTarget(target, context with { SandboxHome = link }));
            TestAssert.Contains("may not be a link", linkError.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteJunctions([link]);
        }
    }

    [Test]
    public void ManagedScratchOwnershipDirectory_IsProtectedInManifestAndRejectsWriteRootsIncludingAliases()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The Windows sandbox protection paths are Windows-only.");

        using var home       = new SandboxTestHome();
        using var temp       = new TestTempDir();
        var       previous   = SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests;
        var       ownership  = Path.Combine(temp.Root, "coordination");
        Directory.CreateDirectory(ownership);
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = ownership;
        try
        {
            var manifest = SandboxProtectedPathsStore.ComposeManifest(home.Components, null);
            Assert.That(manifest.Any(path => SamePath(path, ownership)), Is.True,
                        "the ownership declaration directory must be in the shared protection manifest");

            using var linkHolder = new TestTempDir();
            var link = CreateJunction(linkHolder.Root, "ownership-link", ownership);
            try
            {
                // 双向：父目录、目录本身、子目录与 junction 别名都拒绝；相邻目录不受影响。
                var rejected = new[]
                {
                    temp.Root,
                    ownership,
                    Path.Combine(ownership, "child"),
                    link,
                    Path.Combine(link, "child")
                };
                foreach (var root in rejected)
                {
                    Assert.Throws<InvalidOperationException>(() =>
                        WindowsSandboxComposer.ValidateWriteRootsAgainstManagedScratchOwnershipDirectory([root],
                            WriteRootLabel), $"write root '{root}' must be rejected");
                    Assert.Throws<InvalidOperationException>(() =>
                        WindowsSandboxComposer.ValidateWriteRootsAgainstRegisteredProtectedPaths([root],
                            home.Components.SandboxHome, WriteRootLabel),
                        $"the manifest-independent branch in ValidateWriteRootsAgainstRegisteredProtectedPaths must reject '{root}'");
                }

                var adjacent = Path.Combine(temp.Root, "adjacent");
                Assert.DoesNotThrow(() =>
                    WindowsSandboxComposer.ValidateWriteRootsAgainstManagedScratchOwnershipDirectory([adjacent],
                        WriteRootLabel));
            }
            finally
            {
                DeleteJunctions([link]);
            }
        }
        finally
        {
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = previous;
        }
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     <para>以 cmd 的 mklink /J 建立目录 junction，返回链接路径；失败即断言失败。</para>
    ///     <para>
    ///         Creates a directory junction with cmd's mklink /J and returns the link path; failures fail
    ///         the assertion.
    ///     </para>
    /// </summary>
    private static string CreateJunction(string parentDirectory, string name, string target)
    {
        var link = Path.Combine(parentDirectory, name);
        // 不重定向子进程 stdio：当前验证环境的沙箱禁止命名管道，重定向会让 cmd 启动即失败。
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            Arguments       = $"/d /c mklink /J \"{link}\" \"{target}\"",
            UseShellExecute = false,
            CreateNoWindow  = true
        };

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Failed to start cmd.exe to create a junction.");
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.EqualTo(0),
                    $"Failed to create the junction '{link}' -> '{target}' (exit code {process.ExitCode}).");
        return link;
    }

    private static void DeleteJunctions(IEnumerable<string> links)
    {
        foreach (var link in links)
            if (Directory.Exists(link))
                Directory.Delete(link, false);
    }
}