using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>离线验证结构化 ACL 问题模型与只读检查入口；不写系统 ACL、不提权、不运行 setup helper。</para>
///     <para>
///         Verifies the structured ACL problem model and the read-only inspection entry offline;
///         never writes real ACLs, elevates, or runs the setup helper.
///     </para>
/// </summary>
public class WorkspaceAclProblemTests
{
    [Test]
    public void MissingAces_ReportRequiredEffectiveAndPropagationMasks()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sid = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var parent = new FileSystemAccessRule(sid, FileSystemRights.Modify,
                                              InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                                              PropagationFlags.None, AccessControlType.Allow);
        var unrelated = new FileSystemAccessRule(new SecurityIdentifier("S-1-5-21-1-2-3-1002"),
                                                 FileSystemRights.FullControl, AccessControlType.Allow);
        var missing = WorkspaceAclInheritance.MissingAces([parent], [unrelated], true);
        Assert.That(missing, Has.Count.EqualTo(1));
        Assert.That(missing[0].Sid, Is.EqualTo(sid.Value));
        Assert.That(missing[0].RequiredMask, Is.EqualTo(0x1301BF));
        Assert.That(missing[0].EffectiveMask, Is.EqualTo(0));
        Assert.That(missing[0].ContainerPropagationMask, Is.EqualTo(0));
        Assert.That(missing[0].ObjectPropagationMask, Is.EqualTo(0));
        // 子项只有对象侧继承时，容器传播缺口必须单独出现在结果中。
        var objectsOnly = new FileSystemAccessRule(sid, FileSystemRights.Modify,
                                                   InheritanceFlags.ObjectInherit, PropagationFlags.None,
                                                   AccessControlType.Allow);
        var partial = WorkspaceAclInheritance.MissingAces([parent], [objectsOnly], true);
        Assert.That(partial, Has.Count.EqualTo(1));
        Assert.That(partial[0].EffectiveMask, Is.EqualTo(0x1301BF));
        Assert.That(partial[0].ContainerPropagationMask, Is.EqualTo(0));
        Assert.That(partial[0].ObjectPropagationMask, Is.EqualTo(0x1301BF));
        // 不可继承的父 ACE 不产生缺口条目。
        Assert.That(WorkspaceAclInheritance.MissingAces([unrelated], [unrelated], true), Is.Empty);
    }

    [Test]
    public void Problem_ExpressesMissingAccessAndManagementDenialTogether()
    {
        var entry = new WorkspaceAclMissingAce("S-1-5-21-1-2-3-1001", 0x1301BF, 0, 0, 0x1301BF);
        var problem = new WorkspaceAclProblem(@"C:\ws", @"C:\ws\src",
                                              WorkspaceAclProblemCategory.MissingInheritedAccess, [entry],
                                              false, null);
        Assert.That(problem.Category, Is.EqualTo(WorkspaceAclProblemCategory.MissingInheritedAccess));
        Assert.That(problem.MissingAces, Has.Count.EqualTo(1));
        Assert.That(problem.CanManageAcl, Is.False);
        Assert.That(problem.Win32Error, Is.Null);
        Assert.That(problem.Detail, Is.Null);
    }

    [Test]
    public void PreparationException_MessageReportsFactsWithoutPrescribingTrustCommand()
    {
        var entry = new WorkspaceAclMissingAce("S-1-5-21-1-2-3-1001", 0x1301BF, 0, 0, 0x1301BF);
        var problem = new WorkspaceAclProblem(@"C:\ws", @"C:\ws\src",
                                              WorkspaceAclProblemCategory.MissingInheritedAccess, [entry],
                                              false, null);
        var exception = new WorkspaceAclPreparationException(problem);
        Assert.That(exception.Problem, Is.SameAs(problem));
        Assert.That(exception.Message, Does.Contain(@"C:\ws\src"));
        Assert.That(exception.Message, Does.Contain(@"C:\ws"));
        Assert.That(exception.Message, Does.Contain("required=0x001301BF"));
        Assert.That(exception.Message, Does.Contain("No command was started"));
        Assert.That(exception.Message, Does.Contain("cannot open an ACL-management handle"));
        Assert.That(exception.Message, Does.Not.Contain("/trust"));

        var failed = new WorkspaceAclPreparationException(new WorkspaceAclProblem(
                                                               @"C:\ws", @"C:\ws",
                                                               WorkspaceAclProblemCategory.InspectionFailed,
                                                               [], null, 5, "DirectoryNotFoundException: gone"));
        Assert.That(failed.Message, Does.Contain("(Win32 error 5)"));
        Assert.That(failed.Message, Does.Contain("DirectoryNotFoundException"));
    }

    [Test]
    public async Task ConsistentTempTree_InspectsReadOnlyWithoutAclChanges()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestTempDir();
        directory.WriteFile("src/obj/cache.txt", "preserve");
        var identity = WorkspaceDirectoryIdentity.Capture(directory.Root);
        var before = new DirectoryInfo(directory.Root).GetAccessControl()
                                                      .GetSecurityDescriptorSddlForm(AccessControlSections.All);
        Assert.That(await WorkspaceAclInheritance.InspectAsync(identity, CancellationToken.None), Is.Null);
        Assert.That(new DirectoryInfo(directory.Root).GetAccessControl()
                                                     .GetSecurityDescriptorSddlForm(AccessControlSections.All),
                    Is.EqualTo(before));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(directory.Root, "src/obj/cache.txt")),
                    Is.EqualTo("preserve"));
    }

    [Test]
    public async Task CancelledInspection_PropagatesCancellationInsteadOfProblem()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestTempDir();
        var       identity  = WorkspaceDirectoryIdentity.Capture(directory.Root);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() =>
                                                                WorkspaceAclInheritance
                                                                   .InspectAsync(identity, cancelled.Token));
    }

    [Test]
    public async Task VanishedWorkspace_ReturnsStructuredInspectionFailure()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestTempDir();
        var       identity  = WorkspaceDirectoryIdentity.Capture(directory.Root);
        Directory.Delete(directory.Root, true);
        var problem = await WorkspaceAclInheritance.InspectAsync(identity, CancellationToken.None);
        Assert.That(problem, Is.Not.Null);
        Assert.That(problem!.Category, Is.EqualTo(WorkspaceAclProblemCategory.InspectionFailed));
        Assert.That(problem.Path, Is.EqualTo(identity.Path));
        Assert.That(problem.WriteRoot, Is.EqualTo(identity.Path));
        Assert.That(problem.Detail, Does.Contain("DirectoryNotFoundException"));
    }

    [Test]
    public async Task DeniedSubdirectory_ReportsFailingSubpathAndProbesSubpathInsteadOfRoot()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var directory = new TestTempDir();
        var       blocked   = directory.CreateDirectory(Path.Combine("nested", "unreadable"));
        var       current   = WindowsIdentity.GetCurrent().User
                              ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
        var denyList = new FileSystemAccessRule(current, FileSystemRights.ListDirectory,
                                                InheritanceFlags.None, PropagationFlags.None,
                                                AccessControlType.Deny);
        var info     = new DirectoryInfo(blocked);
        var security = info.GetAccessControl();
        security.AddAccessRule(denyList);
        info.SetAccessControl(security);
        try
        {
            var identity = WorkspaceDirectoryIdentity.Capture(directory.Root);

            var problem = await WorkspaceAclInheritance.InspectAsync(identity, CancellationToken.None);
            Assert.That(problem, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(problem!.Category, Is.EqualTo(WorkspaceAclProblemCategory.InspectionFailed));
                Assert.That(problem.WriteRoot, Is.EqualTo(identity.Path));
                Assert.That(problem.Path, Is.EqualTo(blocked));
                Assert.That(problem.Win32Error, Is.EqualTo(5));
                Assert.That(problem.Detail, Does.Contain("UnauthorizedAccessException"));
            });

            // 确认管理探测针对真实失败子路径调用，而不是根目录；被拒时如实上报 CanManageAcl=false。
            string? probedPath = null;
            var probed = WorkspaceAclInheritance.InspectProblem(identity, false, CancellationToken.None, path =>
            {
                probedPath = path;
                return (false, 5);
            });
            Assert.That(probed, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(probedPath, Is.EqualTo(blocked));
                Assert.That(probed!.Path, Is.EqualTo(blocked));
                Assert.That(probed.WriteRoot, Is.EqualTo(identity.Path));
                Assert.That(probed.CanManageAcl, Is.False);
                Assert.That(probed.Win32Error, Is.EqualTo(5));
            });
        }
        finally
        {
            var restore = info.GetAccessControl();
            restore.RemoveAccessRule(denyList);
            info.SetAccessControl(restore);
        }
    }

    [Test]
    public async Task ValidateAsync_SkipsMissingRootsAndPassesConsistentTreeWithoutAclChanges()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home      = new TestTempDir();
        using var workspace = new TestTempDir();
        workspace.WriteFile("src/main.cs", "content");
        var payload = new SandboxSetupPayload
        {
            OfflineUsername         = "TinyHarnessOffline",
            OnlineUsername          = "TinyHarnessOnline",
            SandboxHome             = home.Root,
            CommandWorkingDirectory = workspace.Root,
            ReadRoots               = [workspace.Root],
            WriteRoots              = [Path.Combine(workspace.Root, "missing-root"), workspace.Root],
            RealUser                = "tester"
        };
        var before = new DirectoryInfo(workspace.Root).GetAccessControl()
                                                      .GetSecurityDescriptorSddlForm(AccessControlSections.All);
        await Assert.DoesNotThrowAsync(() => WorkspaceAclInheritance.ValidateAsync(payload, CancellationToken.None));
        Assert.That(new DirectoryInfo(workspace.Root).GetAccessControl()
                                                     .GetSecurityDescriptorSddlForm(AccessControlSections.All),
                    Is.EqualTo(before));
    }

    [Test]
    public void RequiredSidsFilter_IgnoresUnrelatedParentSidsWhileCheckingRequiredOnes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var requiredSid  = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var unrelatedSid = new SecurityIdentifier("S-1-5-21-1-2-3-9999");
        var parentRequired = new FileSystemAccessRule(requiredSid, FileSystemRights.Modify,
                                                      InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                                                      PropagationFlags.None, AccessControlType.Allow);
        var parentUnrelated = new FileSystemAccessRule(unrelatedSid, FileSystemRights.Modify,
                                                       InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                                                       PropagationFlags.None, AccessControlType.Allow);
        var childRequired = new FileSystemAccessRule(requiredSid, FileSystemRights.Modify,
                                                     InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                                                     PropagationFlags.None, AccessControlType.Allow);
        var requiredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { requiredSid.Value };

        Assert.That(WorkspaceAclInheritance.HasMissingAllow([parentRequired, parentUnrelated], [childRequired], true,
                                                          requiredSet), Is.False);
        Assert.That(WorkspaceAclInheritance.MissingAces([parentRequired, parentUnrelated], [childRequired], true,
                                                        requiredSet), Is.Empty);

        var missing = WorkspaceAclInheritance.MissingAces([parentRequired, parentUnrelated], [], true, requiredSet);
        Assert.That(missing, Has.Count.EqualTo(1));
        Assert.That(missing[0].Sid, Is.EqualTo(requiredSid.Value));
    }

    [Test]
    public async Task ValidateAdvisoryAsync_SkipsChildTraversalWhenRootIsReadyWhileOnDemandStillDetectsChild()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home      = new TestTempDir();
        using var workspace = new TestTempDir();
        using var staging   = new TestTempDir();
        var       capSid    = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Value;
        var       key       = SandboxCapabilitySidStore.CanonicalRootKey(workspace.Root);
        var sids = new SandboxCapabilitySids
        {
            Workspace          = "S-1-5-21-1-2-3-1001",
            ReadOnly           = "S-1-5-21-1-2-3-1002",
            WorkspaceByCwd     = new Dictionary<string, string>(StringComparer.Ordinal) { [key] = capSid },
            WritableRootByPath = new Dictionary<string, string>(StringComparer.Ordinal)
        };
        await File.WriteAllTextAsync(Path.Combine(home.Root, "cap_sid"),
                                     JsonSerializer.Serialize(sids, WindowsSandboxJsonContext.Default.SandboxCapabilitySids));

        var rootInfo = new DirectoryInfo(workspace.Root);
        var rootSec  = rootInfo.GetAccessControl();
        var grant = new FileSystemAccessRule(new SecurityIdentifier(capSid), FileSystemRights.Modify,
                                             InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                                             PropagationFlags.None, AccessControlType.Allow);
        rootSec.AddAccessRule(grant);
        try
        {
            var groupSid = (SecurityIdentifier)new NTAccount(Environment.MachineName, "TinyHarnessUsers")
               .Translate(typeof(SecurityIdentifier));
            rootSec.AddAccessRule(new FileSystemAccessRule(groupSid, FileSystemRights.Modify,
                                                           InheritanceFlags.ContainerInherit |
                                                           InheritanceFlags.ObjectInherit,
                                                           PropagationFlags.None, AccessControlType.Allow));
        }
        catch (SystemException)
        {
            // 本机未建立 TinyHarnessUsers 组时无需额外授权。
        }
        rootInfo.SetAccessControl(rootSec);

        // 在外部临时目录创建文件再移动到工作区，保留原 DACL 以模拟未继承 capSid 的历史文件。
        var stagedFile = staging.WriteFile("item.txt", "data");
        var destDir    = workspace.CreateDirectory("obj");
        var destFile   = Path.Combine(destDir, "item.txt");
        File.Move(stagedFile, destFile);

        var payload = new SandboxSetupPayload
        {
            OfflineUsername         = "TinyHarnessOffline",
            OnlineUsername          = "TinyHarnessOnline",
            SandboxHome             = home.Root,
            CommandWorkingDirectory = workspace.Root,
            ReadRoots               = [workspace.Root],
            WriteRoots              = [workspace.Root],
            RealUser                = "tester"
        };

        var reported = new List<WorkspaceAclProblem>();
        await Assert.DoesNotThrowAsync(() =>
                                           WorkspaceAclInheritance.ValidateAdvisoryAsync(payload, problem =>
                                           {
                                               reported.Add(problem);
                                               return ValueTask.CompletedTask;
                                           }, CancellationToken.None));

        Assert.That(reported, Is.Empty, "常规启动前只做根目录 O(1) 检查，不扫描子项。");

        // 按需诊断（ValidateAsync / InspectWriteRootsAsync）仍能精确捕获缺失继承的子文件。
        var onDemand = await WorkspaceAclInheritance.InspectWriteRootsAsync(payload, CancellationToken.None);
        Assert.That(onDemand, Has.Count.EqualTo(1));
        Assert.That(onDemand[0].Category, Is.EqualTo(WorkspaceAclProblemCategory.MissingInheritedAccess));
        Assert.That(onDemand[0].Path, Is.EqualTo(destFile));
        Assert.That(onDemand[0].MissingAces.Select(ace => ace.Sid), Does.Contain(capSid));
    }

    [Test]
    public async Task ValidateAdvisoryAsync_ReportsMissingRootSidWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home      = new TestTempDir();
        using var workspace = new TestTempDir();
        var       capSid    = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Value;
        var       key       = SandboxCapabilitySidStore.CanonicalRootKey(workspace.Root);
        var sids = new SandboxCapabilitySids
        {
            Workspace          = "S-1-5-21-1-2-3-1001",
            ReadOnly           = "S-1-5-21-1-2-3-1002",
            WorkspaceByCwd     = new Dictionary<string, string>(StringComparer.Ordinal) { [key] = capSid },
            WritableRootByPath = new Dictionary<string, string>(StringComparer.Ordinal)
        };
        await File.WriteAllTextAsync(Path.Combine(home.Root, "cap_sid"),
                                     JsonSerializer.Serialize(sids, WindowsSandboxJsonContext.Default.SandboxCapabilitySids));

        var payload = new SandboxSetupPayload
        {
            OfflineUsername         = "TinyHarnessOffline",
            OnlineUsername          = "TinyHarnessOnline",
            SandboxHome             = home.Root,
            CommandWorkingDirectory = workspace.Root,
            ReadRoots               = [workspace.Root],
            WriteRoots              = [workspace.Root],
            RealUser                = "tester"
        };

        var reported = new List<WorkspaceAclProblem>();
        await Assert.DoesNotThrowAsync(() =>
                                           WorkspaceAclInheritance.ValidateAdvisoryAsync(payload, problem =>
                                           {
                                               reported.Add(problem);
                                               return ValueTask.CompletedTask;
                                           }, CancellationToken.None));

        Assert.That(reported, Has.Count.EqualTo(1));
        Assert.That(reported[0].Category, Is.EqualTo(WorkspaceAclProblemCategory.MissingInheritedAccess));
        Assert.That(reported[0].Path, Is.EqualTo(workspace.Root));
        Assert.That(reported[0].MissingAces.Select(ace => ace.Sid), Does.Contain(capSid));

        var advisoryText = WorkspaceAclPreparationException.DescribeAdvisory(reported[0]);
        Assert.That(advisoryText, Does.Contain("write root lacks required inheritable allow ACEs"));
        Assert.That(advisoryText, Does.Contain("Command execution continued."));
        Assert.That(advisoryText, Does.Not.Contain("No command was started."));
    }

    [Test]
    public async Task ValidateAdvisoryAsync_ReportsInspectionFailedWhenCapSidIsCorrupt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home      = new TestTempDir();
        using var workspace = new TestTempDir();
        await File.WriteAllTextAsync(Path.Combine(home.Root, "cap_sid"), "{not-valid-json");

        var payload = new SandboxSetupPayload
        {
            OfflineUsername         = "TinyHarnessOffline",
            OnlineUsername          = "TinyHarnessOnline",
            SandboxHome             = home.Root,
            CommandWorkingDirectory = workspace.Root,
            ReadRoots               = [workspace.Root],
            WriteRoots              = [workspace.Root],
            RealUser                = "tester"
        };

        var reported = new List<WorkspaceAclProblem>();
        await Assert.DoesNotThrowAsync(() =>
                                           WorkspaceAclInheritance.ValidateAdvisoryAsync(payload, problem =>
                                           {
                                               reported.Add(problem);
                                               return ValueTask.CompletedTask;
                                           }, CancellationToken.None));

        Assert.That(reported, Has.Count.EqualTo(1));
        Assert.That(reported[0].Category, Is.EqualTo(WorkspaceAclProblemCategory.InspectionFailed));
        Assert.That(reported[0].Path, Is.EqualTo(Path.Combine(home.Root, "cap_sid")));
    }

    [Test]
    public async Task InspectWorkspaceForRequiredSidsAsync_DetectsMissingRootSidBeforeChildTraversal()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home      = new TestTempDir();
        using var workspace = new TestTempDir();
        workspace.WriteFile("src/main.cs", "ok");
        var capSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Value;
        var key    = SandboxCapabilitySidStore.CanonicalRootKey(workspace.Root);
        var sids = new SandboxCapabilitySids
        {
            Workspace          = "S-1-5-21-1-2-3-1001",
            ReadOnly           = "S-1-5-21-1-2-3-1002",
            WorkspaceByCwd     = new Dictionary<string, string>(StringComparer.Ordinal) { [key] = capSid },
            WritableRootByPath = new Dictionary<string, string>(StringComparer.Ordinal)
        };
        await File.WriteAllTextAsync(Path.Combine(home.Root, "cap_sid"),
                                     JsonSerializer.Serialize(sids, WindowsSandboxJsonContext.Default.SandboxCapabilitySids));

        var problem = await WorkspaceAclInheritance.InspectWorkspaceForRequiredSidsAsync(
                          WorkspaceDirectoryIdentity.Capture(workspace.Root), home.Root, CancellationToken.None);

        Assert.That(problem, Is.Not.Null);
        Assert.That(problem!.Category, Is.EqualTo(WorkspaceAclProblemCategory.MissingInheritedAccess));
        Assert.That(problem.Path, Is.EqualTo(workspace.Root));
        Assert.That(problem.MissingAces.Select(ace => ace.Sid), Does.Contain(capSid));
    }
}
