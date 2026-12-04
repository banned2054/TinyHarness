using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         整轮测试的归属声明目录作用域：把受管 scratch 的宿主级归属声明接缝指向唯一临时目录，使任何组合期或
///         provisioning 测试都不会写真实 <c>%LOCALAPPDATA%</c>；结束后清除接缝并删除该目录。
///     </para>
///     <para>
///         Assembly-wide ownership-declaration scope: points the managed scratch host-level ownership seam at one
///         temporary directory so no composition or provisioning test writes the real <c>%LOCALAPPDATA%</c>; the
///         seam is cleared and the directory removed at the end.
///     </para>
/// </summary>
[SetUpFixture]
public sealed class SandboxManagedNuGetScratchOwnershipTestScope
{
    private string? _root;
    private string? _previousLeaseDirectory;

    [OneTimeSetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "tinyharness-scratch-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = _root;
        _previousLeaseDirectory = SandboxProvisionLeaseStore.DefaultLeaseDirectoryOverrideForTests;
        SandboxProvisionLeaseStore.DefaultLeaseDirectoryOverrideForTests =
            Directory.CreateDirectory(Path.Combine(_root, "provision-leases")).FullName;
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        SandboxManagedNuGetScratchOwnership.ResetForTests();
        SandboxProvisionLeaseStore.DefaultLeaseDirectoryOverrideForTests = _previousLeaseDirectory;
        if (_root is null) return;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时目录尽力清理；清理失败不掩盖测试结果。
        }
    }
}