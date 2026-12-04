using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         执行期受管 scratch 父容器契约：spawn 前必须确认容器是真实目录（拒绝普通文件与重解析点）、owner 与 DACL
///         未被篡改、共享主体没有越权写或列目录；只有组合期宿主专用骨架允许就地补齐，其余一律 fail-closed。
///     </para>
///     <para>
///         The execution-time managed scratch container contract: before spawn the container must be a real directory
///         (regular files and reparse points are refused), its owner and DACL must be untouched, and shared
///         principals must not gain writes or directory listing; only the composition-time host-only skeleton may be
///         repaired, and every other shape fails closed.
///     </para>
/// </summary>
[TestFixture]
[SupportedOSPlatform("windows")]
public class SandboxManagedNuGetScratchContainerExecutionTests
{
    [Test]
    public void EnsureForExecution_RefusesAContainerReplacedByAFile()
    {
        using var dir  = new TestTempDir();
        var       spec = ScratchSpec(dir.Root);
        var       scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            dir.Root, CacheRoot(dir.Root), spec);

        // 容器被替换为普通文件：spawn 前必须拒绝，绝不把它当成目录继续校验 key。
        var container = Path.GetDirectoryName(scratch.Directory)!;
        Directory.Delete(container, recursive: true);
        File.WriteAllText(container, "replaced");

        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForExecution(scratch.Directory, spec,
                                                                    [spec.CapabilitySid]));
        Assert.Multiple(() =>
        {
            // 必须能唯一定位“容器”校验：失败路径等于容器且问题来自容器检查；key 打开失败只报 key 路径，
            // 因此缺少容器校验时本用例必然失败。
            Assert.That(Path.GetFullPath(error!.Path), Is.EqualTo(Path.GetFullPath(container)),
                        "the refusal must name the container, not the key directory");
            Assert.That(error.Problems, Has.Count.EqualTo(1));
            Assert.That(error.Problems[0], Does.StartWith("container:"),
                        "the problem must come from the container check, not a key-open failure");
            Assert.That(error.Problems[0], Does.Contain("directory"));
        });
    }

    [Test]
    public void EnsureForExecution_RefusesAContainerReplacedByAReparsePoint()
    {
        using var dir    = new TestTempDir();
        using var target = new TestTempDir();
        var       spec = ScratchSpec(dir.Root);
        var       scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            dir.Root, CacheRoot(dir.Root), spec);

        var container = Path.GetDirectoryName(scratch.Directory)!;
        Directory.Delete(container, recursive: true);
        if (!SandboxRuntimeTempSlotTestSupport.TryCreateJunction(container, target.Root))
            Assert.Ignore("Directory junctions are unavailable on this machine.");

        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForExecution(scratch.Directory, spec,
                                                                    [spec.CapabilitySid]));
        Assert.That(string.Join("; ", error!.Problems), Does.Contain("reparse point"));
    }

    [Test]
    public void EnsureForExecution_RefusesTamperedContainerDaclOwnerAndRelaxedSharedPrincipals()
    {
        using var dir = new TestTempDir();
        var       spec = ScratchSpec(dir.Root);
        var       scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            dir.Root, CacheRoot(dir.Root), spec);
        var container = Path.GetDirectoryName(scratch.Directory)!;
        // 快照组合期容器 DACL：每轮篡改后按原样恢复，使各破坏场景互不干扰。
        var baseline = new DirectoryInfo(container).GetAccessControl()
                                                   .GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        // 1) 追加 Everyone 过宽写 ACE：非白名单主体，任何迁移都不得把它当骨架修好。
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        SandboxRuntimeTempSlotTestSupport.Tamper(container, security =>
            security.AddAccessRule(new FileSystemAccessRule(
                                       everyone, FileSystemRights.Modify,
                                       InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow)));
        var broad = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForExecution(scratch.Directory, spec,
                                                                    [spec.CapabilitySid]));
        Assert.That(string.Join("; ", broad!.Problems),
                    Does.Contain(everyone.Value), "the unknown principal must be reported by SID");

        RestoreAccess(container, baseline);

        // 2) 删除共享沙箱主体的显式 deny：容器写阻止契约消失。
        SandboxRuntimeTempSlotTestSupport.RemoveDenyRules(container,
                                                          SandboxRuntimeTempSlotTestSupport.SandboxSharedSid);
        var missingDeny = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForExecution(scratch.Directory, spec,
                                                                    [spec.CapabilitySid]));
        Assert.That(missingDeny!.Message, Does.Contain(container));

        RestoreAccess(container, baseline);

        // 3) 恢复后允许共享主体列目录：越权位必须被拒绝。
        SandboxRuntimeTempSlotTestSupport.Tamper(container, security =>
            security.AddAccessRule(new FileSystemAccessRule(
                                       new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid),
                                       FileSystemRights.ListDirectory, InheritanceFlags.None,
                                       PropagationFlags.None, AccessControlType.Allow)));
        var listError = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForExecution(scratch.Directory, spec,
                                                                    [spec.CapabilitySid]));
        Assert.That(string.Join("; ", listError!.Problems), Does.Contain("list"));

        RestoreAccess(container, baseline);

        // 4) owner/主体模板不符（以另一种宿主身份构造期望模板）：owner 不匹配同样 fail-closed。
        var foreignOwner = new SecurityIdentifier("S-1-5-21-9-9-9-9001");
        var foreignSpec = SandboxManagedNuGetScratchAclSpec.Create(
            foreignOwner,
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)],
            spec.CapabilitySid);
        var ownerError = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForExecution(scratch.Directory, foreignSpec,
                                                                    [foreignSpec.CapabilitySid]));
        Assert.That(string.Join("; ", ownerError!.Problems), Does.Contain("owner"));
    }

    private static void RestoreAccess(string directory, string sddl)
    {
        var security = new DirectoryInfo(directory).GetAccessControl();
        security.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
        new DirectoryInfo(directory).SetAccessControl(security);
    }

    [Test]
    public void EnsureForExecution_RepairsTheHostOnlyCompositionSkeletonInPlace()
    {
        using var dir = new TestTempDir();
        // 组合期无法解析受管组：容器与 key 都是宿主专用骨架。
        var skeleton = ScratchSpec(dir.Root, includeShared: false);
        var created  = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            dir.Root, CacheRoot(dir.Root), skeleton);
        var container = Path.GetDirectoryName(created.Directory)!;

        var full    = ScratchSpec(dir.Root);
        var repaired = SandboxManagedNuGetScratchInitializer.EnsureForExecution(
            created.Directory, full, [full.CapabilitySid]);

        Assert.Multiple(() =>
        {
            Assert.That(repaired.Directory, Is.EqualTo(created.Directory));
            Assert.That(repaired.Identity.Matches(created.Identity), Is.True);
            // 容器骨架被补齐为含共享组的主体感知模板，后续契约校验通过。
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateContainerDirectory(
                                          container, full.ToContainerSpec()));
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(repaired.Directory, full));
        });
    }

    [Test]
    public void EnsureForExecution_StillValidatesTheKeyContractAfterContainerChecks()
    {
        using var dir  = new TestTempDir();
        var       spec = ScratchSpec(dir.Root);
        var       scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            dir.Root, CacheRoot(dir.Root), spec);

        // 容器完好、仅 key 的 capability 写 ACE 被移除：key 契约仍必须在 spawn 前拒绝。
        SandboxRuntimeTempSlotTestSupport.RemoveAllowRules(scratch.Directory, spec.CapabilitySid.Value);
        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForExecution(scratch.Directory, spec,
                                                                    [spec.CapabilitySid]));
        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain(scratch.Directory));
            Assert.That(string.Join("; ", error.Problems), Does.Contain("required write"));
        });
    }

    private static string CacheRoot(string home) => Path.Combine(home, "cache");

    private static SandboxManagedNuGetScratchAclSpec ScratchSpec(string home, bool includeShared = true) =>
        SandboxManagedNuGetScratchAclSpec.Create(
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            includeShared ? [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)] : [],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)],
            SandboxManagedNuGetScratchLayout.CapabilitySid(
                SandboxManagedNuGetScratchLayout.Key(CacheRoot(home))));
}