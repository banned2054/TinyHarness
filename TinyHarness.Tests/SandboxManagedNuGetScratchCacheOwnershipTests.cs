using System.Runtime.Versioning;
using System.Security.Principal;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         跨 home 共享同一物理 NuGet 缓存的归属声明：同一 home 重复声明与不同缓存共存必须通过，第二个 home 声明
///         同一规范化缓存必须带原因拒绝，损坏/空白声明 fail-closed。全部测试经接缝指向临时目录，绝不写真实
///         <c>%LOCALAPPDATA%</c>。
///     </para>
///     <para>
///         Ownership declarations for sharing one physical NuGet cache across homes: repeated claims by the same
///         home and coexistence of distinct caches must pass, a second home claiming the same normalized cache must
///         fail with the reason, and corrupt/blank declarations fail closed. Every test points the seam at a
///         temporary directory and never writes the real <c>%LOCALAPPDATA%</c>.
///     </para>
/// </summary>
[TestFixture]
[SupportedOSPlatform("windows")]
[NonParallelizable]
public class SandboxManagedNuGetScratchOwnershipTests
{
    private TestTempDir _declarations = null!;
    private string?     _previousOverride;
    private Action<string>? _previousCommitFault;

    [SetUp]
    public void SetUp()
    {
        _declarations         = new TestTempDir();
        _previousOverride     = SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests;
        _previousCommitFault  = SandboxManagedNuGetScratchOwnership.CommitFaultForTests;
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = _declarations.Root;
        SandboxManagedNuGetScratchOwnership.CommitFaultForTests        = null;
    }

    [TearDown]
    public void TearDown()
    {
        // 恢复外层作用域（而非清空），避免把整轮测试的临时声明目录接缝一起撤掉。
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = _previousOverride;
        SandboxManagedNuGetScratchOwnership.CommitFaultForTests        = _previousCommitFault;
        _declarations.Dispose();
    }

    [Test]
    public void Composition_RefusesASecondHomeOnTheSameNormalizedCache()
    {
        using var firstHome  = new TestTempDir();
        using var secondHome = new TestTempDir();
        using var cache      = new TestTempDir();
        // 规范化等价：大小写与尾分隔符差异必须收敛到同一缓存键。
        var alias = cache.Root.ToUpperInvariant() + Path.DirectorySeparatorChar;

        var first = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            firstHome.Root, cache.Root, ScratchSpec(firstHome.Root, cache.Root));

        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForComposition(
                secondHome.Root, alias, ScratchSpec(secondHome.Root, cache.Root)));

        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(first.Directory), Is.True);
            Assert.That(error!.Message, Does.Contain("already owned by another sandbox home"));
            Assert.That(error.Message, Does.Contain("NUGET_SCRATCH"));
            // 第二个 home 的 scratch 目录不得被创建：拒绝发生在任何目录创建之前。
            Assert.That(Directory.Exists(SandboxManagedNuGetScratchLayout.ContainerDirectory(secondHome.Root)),
                        Is.False);
        });
    }

    [TestCase("marker")]
    [TestCase("container")]
    [TestCase("generation")]
    public void Compose_ValidationFailureKeepsTheCacheAvailableToAReadyHome(string damagedState)
    {
        using var failedHome = new SandboxTestHome();
        using var readyHome  = new SandboxTestHome();
        using var cache      = new TestTempDir();
        using var http       = new TestTempDir();
        using var oldCache   = new TestTempDir();
        var components = failedHome.Components;
        var oldKey = SandboxManagedNuGetScratchLayout.Key(oldCache.Root);
        var container = SandboxManagedNuGetScratchLayout.ContainerDirectory(components.SandboxHome);
        if (damagedState == "marker")
            File.Delete(components.MarkerPath);
        else if (damagedState == "container")
            File.WriteAllText(container, "fixture");
        else
        {
            SandboxManagedNuGetScratchInitializer.EnsureForComposition(components.SandboxHome, oldCache.Root, spec : null);
            File.WriteAllText(SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container), "{");
        }

        SandboxManagedNuGetScratchOwnership.Claim(oldKey, components.SandboxHome);
        var legacyPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(oldKey);
        var legacy = File.ReadAllBytes(legacyPath);

        WindowsSandboxSettings SettingsFor(SandboxTestHome home) => new()
        {
            Enabled              = true,
            SandboxHome          = home.Components.SandboxHome,
            SetupExecutablePath  = home.Components.SetupExecutablePath,
            RunnerExecutablePath = home.Components.RunnerExecutablePath,
            ExtraEnvironment = new Dictionary<string, string>
            {
                ["NUGET_PACKAGES"] = cache.Root,
                ["NUGET_HTTP_CACHE_PATH"] = http.Root
            }
        };

        var error = Assert.Catch(() => WindowsSandboxComposer.Compose(SettingsFor(failedHome), failedHome.WorkspaceRoot));
        if (damagedState == "container")
        {
            Assert.That(error!.Message, Does.Contain(container).IgnoreCase);
            Assert.That(error.Message,
                        Does.Contain("must be a directory").IgnoreCase
                            .Or.Contain("Cannot open the managed NuGet scratch container").IgnoreCase);
        }
        else
        {
            Assert.That(error!.Message, Does.Contain(damagedState).IgnoreCase);
        }
        Assert.That(Directory.GetFiles(_declarations.Root, "*.owner"), Is.EqualTo(new[] { legacyPath }));
        Assert.That(File.ReadAllBytes(legacyPath), Is.EqualTo(legacy));

        var execution = WindowsSandboxComposer.Compose(SettingsFor(readyHome), readyHome.WorkspaceRoot);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(SandboxManagedNuGetScratchLayout.Key(cache.Root));
        Assert.That(File.ReadAllText(ownerPath), Does.Contain(readyHome.Components.SandboxHome).IgnoreCase);
        Assert.That(execution.TargetEnvironment["NUGET_HTTP_CACHE_PATH"], Is.EqualTo(http.Root).IgnoreCase);
        Assert.That(Directory.GetFiles(_declarations.Root, "*.owner"), Has.Length.EqualTo(3));
    }

    [Test]
    public void Composition_AllowsRepeatedClaimsByTheSameHomeAndDistinctCaches()
    {
        using var home      = new TestTempDir();
        using var firstCache = new TestTempDir();
        using var secondCache = new TestTempDir();

        var first = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, firstCache.Root, ScratchSpec(home.Root, firstCache.Root));
        // 同一 home 重复声明（含尾分隔符与大小写）必须幂等通过。
        var again = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, firstCache.Root.ToUpperInvariant() + Path.DirectorySeparatorChar,
            ScratchSpec(home.Root, firstCache.Root));
        // 不同缓存可以共存，各自映射到不同 key。
        var other = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, secondCache.Root, ScratchSpec(home.Root, secondCache.Root));

        Assert.Multiple(() =>
        {
            Assert.That(again.Directory, Is.EqualTo(first.Directory));
            Assert.That(other.Directory, Is.Not.EqualTo(first.Directory));
            Assert.That(Directory.Exists(first.Directory), Is.True);
            Assert.That(Directory.Exists(other.Directory), Is.True);
        });
    }

    [Test]
    public void ExplicitHttpCache_IsBoundToOneEffectiveScratchAcrossPackageCaches()
    {
        using var httpCache = new TestTempDir();
        using var firstScratch = new TestTempDir();
        using var secondScratch = new TestTempDir();
        using var otherHttpCache = new TestTempDir();

        SandboxManagedNuGetScratchOwnership.ClaimHttpCache(httpCache.Root, firstScratch.Root);
        Assert.DoesNotThrow(() =>
            SandboxManagedNuGetScratchOwnership.ClaimHttpCache(httpCache.Root, firstScratch.Root));
        var conflict = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimHttpCache(httpCache.Root, secondScratch.Root));
        SandboxManagedNuGetScratchOwnership.ClaimHttpCache(otherHttpCache.Root, secondScratch.Root);

        Assert.That(conflict!.Message, Does.Contain("already bound to a different effective NUGET_SCRATCH"));
    }

    [Test]
    public void ExplicitHttpCache_RequiresAnAbsoluteEffectiveScratchPath()
    {
        using var httpCache = new TestTempDir();

        var error = Assert.Throws<InvalidOperationException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimHttpCache(httpCache.Root, "relative-scratch"));

        Assert.That(error!.Message, Does.Contain("refusing to fall back to a slot TEMP"));
    }

    [Test]
    public void Composition_FailsClosedOnCorruptOrBlankDeclarations()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var key      = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);

        // 空白声明：不得把它当作“无主”而静默接管。
        Directory.CreateDirectory(Path.GetDirectoryName(ownerPath)!);
        File.WriteAllText(ownerPath, "   ");
        var blank = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForComposition(
                home.Root, cache.Root, ScratchSpec(home.Root, cache.Root)));
        Assert.That(blank!.Message, Does.Contain("blank"));

        // 非法字节：不得按猜测解码成某个 home。
        File.WriteAllBytes(ownerPath, [0xFF, 0xFE, 0xFD]);
        var corrupt = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForComposition(
                home.Root, cache.Root, ScratchSpec(home.Root, cache.Root)));
        Assert.That(corrupt!.Message, Does.Contain("not valid UTF-8"));

        // 全部失败路径都不得创建 scratch 目录。
        Assert.That(Directory.Exists(SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Root)), Is.False);
    }

    [Test]
    public void Provisioning_RefusesASecondHomeOnTheSameNormalizedCache()
    {
        using var firstHome  = new TestTempDir();
        using var secondHome = new TestTempDir();
        using var cache      = new TestTempDir();

        var first = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            firstHome.Root, cache.Root, ScratchSpec(firstHome.Root, cache.Root));

        // provisioning 刷新同样必须先声明归属：第二个 home 不得借刷新路径绕过组合期声明。
        var secondKey = SandboxManagedNuGetScratchLayout.KeyDirectory(secondHome.Root, cache.Root);
        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForProvisioning(
                secondHome.Root, secondKey, ScratchSpec(secondHome.Root, cache.Root)));

        Assert.That(error!.Message, Does.Contain("already owned by another sandbox home"));
    }

    [Test]
    public void Composition_FailsClosedWhenTheDeclarationIsHeldWithFileShareNone()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var key       = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(ownerPath)!);

        // 同进程先以 FileShare.None 持有声明文件：并发的声明只能等到有界重试耗尽后 fail-closed。
        using (var holder = new FileStream(ownerPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var content = System.Text.Encoding.UTF8.GetBytes(home.Root);
            holder.SetLength(0);
            holder.Write(content);
            holder.Flush(flushToDisk : true);

            var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
                SandboxManagedNuGetScratchInitializer.EnsureForComposition(
                    home.Root, cache.Root, ScratchSpec(home.Root, cache.Root)));

            Assert.Multiple(() =>
            {
                Assert.That(error!.Message, Does.Contain("bounded retries exhausted"));
                Assert.That(error.Message, Does.Contain(ownerPath));
                // 争用期间不得创建 scratch 容器或 key 目录：声明是任何目录创建之前的前置条件。
                Assert.That(Directory.Exists(SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Root)),
                            Is.False);
            });
        }

        // 句柄释放后同一 home 的声明可正常完成，证明失败来自争用而不是声明内容或永久损坏。
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchInitializer.EnsureForComposition(
                                      home.Root, cache.Root, ScratchSpec(home.Root, cache.Root)));
    }

    [Test]
    public void Resolution_IgnoresTheLegacyEnvironmentOverride()
    {
        using var localAppData   = new TestTempDir();
        using var environmentDir = new TestTempDir();
        const string variable    = "TINYHARNESS_MANAGED_SCRATCH_COORDINATION_DIR";
        var previousValue        = Environment.GetEnvironmentVariable(variable);
        var previousOverride     = SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests;
        var previousLocalAppData = SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests;
        try
        {
            // 环境变量不再参与解析：即使设置成绝对路径，注入可确定的 LocalApplicationData 后结果仍是其下固定目录。
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests            = null;
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = () => localAppData.Root;
            Environment.SetEnvironmentVariable(variable, environmentDir.Root);

            var resolved = SandboxManagedNuGetScratchOwnership.ResolveDirectory();

            Assert.Multiple(() =>
            {
                Assert.That(resolved,
                            Is.EqualTo(Path.Combine(localAppData.Root, "tinyharness", "managed-nuget-scratch",
                                                    "coordination")));
                Assert.That(resolved,
                            Is.Not.EqualTo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(environmentDir.Root))));
                // 解析本身只返回路径，不得创建协调目录，也不得写环境变量指向的目录。
                Assert.That(Directory.GetFileSystemEntries(localAppData.Root), Is.Empty);
                Assert.That(Directory.GetFileSystemEntries(environmentDir.Root), Is.Empty);
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previousValue);
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests            = previousOverride;
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = previousLocalAppData;
        }
    }

    [Test]
    public void Resolution_FailsClosedWhenLocalApplicationDataIsNotDeterminable()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var previousOverride     = SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests;
        var previousLocalAppData = SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests;
        try
        {
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = null;
            // 空值与相对路径都不允许回退 TEMP 或按当前目录猜测。
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = () => "";
            var blank = TestAssert.Throws<InvalidOperationException>(() =>
                SandboxManagedNuGetScratchOwnership.ResolveDirectory());
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = () => "relative-local-app-data";
            var relative = TestAssert.Throws<InvalidOperationException>(() =>
                SandboxManagedNuGetScratchOwnership.ResolveDirectory());
            // 声明入口在解析失败时同样 fail-closed，且不创建 scratch 容器。
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = () => "";
            var claim = TestAssert.Throws<InvalidOperationException>(() =>
                SandboxManagedNuGetScratchOwnership.Claim(SandboxManagedNuGetScratchLayout.Key(cache.Root), home.Root));

            Assert.Multiple(() =>
            {
                Assert.That(blank!.Message, Does.Contain("LocalApplicationData"));
                Assert.That(blank.Message, Does.Contain("refusing to guess"));
                Assert.That(blank.Message, Does.Contain("CLI"));
                Assert.That(blank.Message, Does.Contain("Desktop"));
                Assert.That(relative!.Message, Does.Contain("LocalApplicationData"));
                Assert.That(claim!.Message, Does.Contain("LocalApplicationData"));
                Assert.That(Directory.Exists(SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Root)), Is.False);
            });
        }
        finally
        {
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests            = previousOverride;
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = previousLocalAppData;
        }
    }

    [Test]
    public void Composition_FailsClosedWhenTheCoordinationDirectoryIsNotDeterminable()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var previousOverride     = SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests;
        var previousLocalAppData = SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests;
        try
        {
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests            = null;
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = () => "";

            // 组合期不吞解析失败：异常原样上抛，且任何 scratch 目录都不会被创建。
            var error = TestAssert.Throws<InvalidOperationException>(() =>
                SandboxManagedNuGetScratchInitializer.EnsureForComposition(
                    home.Root, cache.Root, ScratchSpec(home.Root, cache.Root)));

            Assert.Multiple(() =>
            {
                Assert.That(error!.Message, Does.Contain("LocalApplicationData"));
                Assert.That(Directory.Exists(SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Root)), Is.False);
            });
        }
        finally
        {
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests            = previousOverride;
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = previousLocalAppData;
        }
    }

    [Test]
    public void Provisioning_ReportsAnUnresolvableCoordinationDirectoryAsAProblem()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var previousOverride     = SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests;
        var previousLocalAppData = SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests;
        try
        {
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests            = null;
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = () => "";
            var keyDirectory = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Root, cache.Root);

            // provisioning 刷新把解析失败并入问题项并保持 fail-closed，不创建容器或 key 目录。
            var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
                SandboxManagedNuGetScratchInitializer.EnsureForProvisioning(
                    home.Root, keyDirectory, ScratchSpec(home.Root, cache.Root)));

            Assert.Multiple(() =>
            {
                Assert.That(error!.Message, Does.Contain("could not be claimed"));
                Assert.That(error.Message, Does.Contain("LocalApplicationData"));
                Assert.That(Directory.Exists(SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Root)), Is.False);
                Assert.That(Directory.Exists(keyDirectory), Is.False);
            });
        }
        finally
        {
            SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests            = previousOverride;
            SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = previousLocalAppData;
        }
    }

    [Test]
    public void CompositionBindings_BindOneCacheHomeAndScratchAtomically()
    {
        using var home         = new TestTempDir();
        using var cache        = new TestTempDir();
        using var otherScratch = new TestTempDir();
        var key     = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var scratch = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Root, cache.Root);

        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            key, home.Root, cache.Root, scratch, null));
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            key, home.Root, cache.Root, scratch, null));
        var conflict = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, home.Root, cache.Root, otherScratch.Root, null));

        Assert.That(conflict!.Message, Does.Contain("binding for 'scratch' differs"));
    }

    [Test]
    public void CompositionBindings_KeepLegacyHomeOnlyDeclarationOnlyForDeterministicScratch()
    {
        using var home          = new TestTempDir();
        using var cache         = new TestTempDir();
        using var foreignScratch = new TestTempDir();
        var key       = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var deterministic = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Root, cache.Root);

        // 历史 home-only 文件格式：单行绝对路径，无 magic 与字段。
        Directory.CreateDirectory(Path.GetDirectoryName(ownerPath)!);
        var legacy = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home.Root)) + "\n";
        File.WriteAllText(ownerPath, legacy);

        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            key, home.Root, cache.Root, deterministic, null));
        TestAssert.Contains("THSCRATCHOWNER1", File.ReadAllText(ownerPath), StringComparison.Ordinal);

        File.WriteAllText(ownerPath, legacy);
        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, home.Root, cache.Root, foreignScratch.Root, null));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("cannot prove"));
            Assert.That(File.ReadAllText(ownerPath), Is.EqualTo(legacy), "a rejected upgrade keeps the old declaration");
        });
    }

    [Test]
    public void HttpConflict_CommitsNoSecondPackageDeclarationAndPreservesExistingBindings()
    {
        using var firstHome    = new TestTempDir();
        using var secondHome   = new TestTempDir();
        using var firstCache   = new TestTempDir();
        using var secondCache  = new TestTempDir();
        using var firstScratch = new TestTempDir();
        using var secondScratch = new TestTempDir();
        using var httpCache    = new TestTempDir();
        var firstKey  = SandboxManagedNuGetScratchLayout.Key(firstCache.Root);
        var secondKey = SandboxManagedNuGetScratchLayout.Key(secondCache.Root);
        var firstOwner = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(firstKey);
        var secondOwner = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(secondKey);
        var httpOwner = HttpOwnerPath(httpCache.Root);

        SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            firstKey, firstHome.Root, firstCache.Root, firstScratch.Root, httpCache.Root);
        var originalFirst = File.ReadAllText(firstOwner);
        var originalHttp  = File.ReadAllText(httpOwner);

        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                secondKey, secondHome.Root, secondCache.Root, secondScratch.Root, httpCache.Root));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("already bound to a different effective NUGET_SCRATCH"));
            Assert.That(File.Exists(secondOwner), Is.False, "the conflicting package declaration must not be committed");
            Assert.That(File.ReadAllText(firstOwner), Is.EqualTo(originalFirst));
            Assert.That(File.ReadAllText(httpOwner), Is.EqualTo(originalHttp));
        });

        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            firstKey, firstHome.Root, firstCache.Root, firstScratch.Root, httpCache.Root));
        Assert.That(File.ReadAllText(firstOwner), Is.EqualTo(originalFirst));
    }

    [Test]
    public void WriteFailure_RollsBackNewDeclarationsAndLegalRetrySucceeds()
    {
        using var home    = new TestTempDir();
        using var cache   = new TestTempDir();
        using var scratch = new TestTempDir();
        using var http    = new TestTempDir();
        var key       = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var httpPath  = HttpOwnerPath(http.Root);

        // 旧 HTTP 声明为单 scratch 格式且内容匹配：校验通过但写入需要升级，持锁时提交失败。
        SandboxManagedNuGetScratchOwnership.ClaimHttpCache(http.Root, scratch.Root);
        var originalHttp = File.ReadAllText(httpPath);

        using (var holder = new FileStream(httpPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
                SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                    key, home.Root, cache.Root, scratch.Root, http.Root));
            Assert.That(error!.Message, Does.Contain("cannot claim"));
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(ownerPath), Is.False, "the package declaration added before the failure was rolled back");
            Assert.That(File.ReadAllText(httpPath), Is.EqualTo(originalHttp), "the old HTTP declaration stays unchanged");
        });

        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            key, home.Root, cache.Root, scratch.Root, http.Root));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(ownerPath), Is.True);
            TestAssert.Contains("THHTTPCACHEOWNER1", File.ReadAllText(httpPath), StringComparison.Ordinal);
        });
    }

    [Test]
    public void ConcurrentCompositionBindings_CommitOnlyOneScratch()
    {
        using var home     = new TestTempDir();
        using var cache    = new TestTempDir();
        using var scratchA = new TestTempDir();
        using var scratchB = new TestTempDir();
        var key       = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var succeeded = 0;
        var failed    = 0;

        Parallel.For(0, 2, index =>
        {
            var scratch = index == 0 ? scratchA.Root : scratchB.Root;
            try
            {
                SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                    key, home.Root, cache.Root, scratch, null);
                Interlocked.Increment(ref succeeded);
            }
            catch (SandboxManagedNuGetScratchException)
            {
                Interlocked.Increment(ref failed);
            }
        });

        var recorded = File.ReadAllText(ownerPath);
        Assert.Multiple(() =>
        {
            Assert.That(succeeded, Is.EqualTo(1));
            Assert.That(failed, Is.EqualTo(1));
            Assert.That(recorded.Contains(scratchA.Root, StringComparison.OrdinalIgnoreCase) ||
                        recorded.Contains(scratchB.Root, StringComparison.OrdinalIgnoreCase), Is.True);
        });
    }

    [Test]
    public async Task CoordinationLock_DistinctClaimsAndStatusWaitForSlowPreparation()
    {
        using var firstHome = new TestTempDir();
        using var firstCache = new TestTempDir();
        using var secondHome = new TestTempDir();
        using var secondCache = new TestTempDir();
        using var release = new ManualResetEventSlim();
        var limit = TimeSpan.FromSeconds(5);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstKey = SandboxManagedNuGetScratchLayout.Key(firstCache.Root);
        var secondKey = SandboxManagedNuGetScratchLayout.Key(secondCache.Root);
        var first = Task.Run(() => SandboxManagedNuGetScratchOwnership.Claim(firstKey, firstHome.Root, persistIntent =>
        {
            persistIntent();
            holding.SetResult();
            if (!release.Wait(limit)) throw new TimeoutException("The test did not release the preparation gate.");
        }));
        Task? second = null;
        Task<(IReadOnlyDictionary<string, byte[]> Declarations, string? Problem)>? inspection = null;

        try
        {
            await holding.Task.WaitAsync(limit);
            inspection = SandboxManagedNuGetScratchOwnership.InspectPendingOwnershipCommitAsync(CancellationToken.None);
            second = Task.Run(() =>
            {
                secondStarted.SetResult();
                SandboxManagedNuGetScratchOwnership.Claim(secondKey, secondHome.Root);
            });

            await secondStarted.Task.WaitAsync(limit);
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            Assert.That(inspection.IsCompleted, Is.False);
            Assert.That(second.IsCompleted, Is.False);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(first, second ?? Task.CompletedTask, (Task?)inspection ?? Task.CompletedTask).WaitAsync(limit);
        }

        Assert.That((await inspection!).Problem, Is.Null);
        Assert.That(File.Exists(SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(firstKey)), Is.True);
        Assert.That(File.Exists(SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(secondKey)), Is.True);
    }

    [Test]
    public async Task CoordinationLock_InspectionWaitHasTimeoutAndHonorsCancellation()
    {
        var lockPath = Path.Combine(_declarations.Root, ".ownership.lock");
        using var holder = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var cancellation = new CancellationTokenSource();
        var pending = SandboxManagedNuGetScratchOwnership.InspectPendingOwnershipCommitAsync(cancellation.Token);
        Assert.That(pending.IsCompleted, Is.False);
        await cancellation.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(async () => { await pending; });

        var timedOut = await SandboxManagedNuGetScratchOwnership.InspectPendingOwnershipCommitAsync(
            CancellationToken.None, TimeSpan.FromMilliseconds(120));
        Assert.That(timedOut.Declarations, Is.Empty);
        Assert.That(timedOut.Problem, Does.Contain("bounded retries exhausted"));
        Assert.That(File.Exists(SandboxManagedNuGetScratchOwnership.ResolveCommitJournalPath()), Is.False);
    }

    [Test]
    public void CompositionBindings_FirstJournalWriteFailureLeavesTheHomeUnprepared()
    {
        using var home       = new TestTempDir();
        using var cache      = new TestTempDir();
        using var otherCache = new TestTempDir();
        var key = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var owner = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var journal = SandboxManagedNuGetScratchOwnership.ResolveCommitJournalPath();
        var container = SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Root);

        SandboxManagedNuGetScratchOwnership.Claim(SandboxManagedNuGetScratchLayout.Key(otherCache.Root), home.Root);
        var previousJournal = File.ReadAllBytes(journal);
        var attributes = File.GetAttributes(journal);
        File.SetAttributes(journal, attributes | FileAttributes.ReadOnly);
        try
        {
            var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
                SandboxManagedNuGetScratchInitializer.EnsureForComposition(
                    home.Root, cache.Root, ScratchSpec(home.Root, cache.Root)));
            Assert.Multiple(() =>
            {
                Assert.That(error.Message, Does.Contain("cannot persist the ownership commit journal"));
                Assert.That(Directory.Exists(container), Is.False);
                Assert.That(File.Exists(owner), Is.False);
                Assert.That(File.ReadAllBytes(journal), Is.EqualTo(previousJournal));
            });
        }
        finally
        {
            File.SetAttributes(journal, attributes);
        }

        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, cache.Root, ScratchSpec(home.Root, cache.Root));
        Assert.That(Directory.Exists(scratch.Directory), Is.True);
        Assert.That(File.Exists(owner), Is.True);
    }

    [Test]
    public async Task PreparationFailure_ProjectsTheDurableBindingAndKeepsTheSameHomeRecoverable()
    {
        using var home = new TestTempDir();
        using var otherHome = new TestTempDir();
        using var cache = new TestTempDir();
        var key = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var scratch = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Root, cache.Root);
        var owner = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);

        Assert.Throws<IOException>(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            key, home.Root, cache.Root, scratch, null, persistIntent =>
            {
                persistIntent();
                Assert.That(SandboxManagedNuGetScratchOwnership.ReadCommitStateForTests(),
                            Is.EqualTo(SandboxManagedNuGetScratchCommitState.Prepared));
                Directory.CreateDirectory(scratch);
                throw new IOException("simulated directory preparation interruption");
            }));
        Assert.That(Directory.Exists(scratch), Is.True);
        Assert.That(File.Exists(owner), Is.False);

        var diagnostics = await WindowsSandboxStateInspector.InspectScratchBindingsAsync(
            home.Root, cache.Root, scratch, null, currentSharedSids: []);
        Assert.That(diagnostics.ConflictProblems, Is.Empty);
        Assert.That(diagnostics.Problems, Has.Some.Contains("pending ownership commit"));

        var unrelatedScratch = SandboxManagedNuGetScratchLayout.KeyDirectory(otherHome.Root, cache.Root);
        var conflict = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, otherHome.Root, cache.Root, unrelatedScratch, null));
        Assert.That(conflict.Message, Does.Contain("overlaps a different binding"));
        Assert.That(File.Exists(owner), Is.False);

        var retried = false;
        SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(key, home.Root, cache.Root, scratch, null,
            persistIntent =>
            {
                persistIntent();
                Assert.That(Directory.Exists(scratch), Is.True);
                retried = true;
            });
        Assert.That(retried, Is.True);
        Assert.That(File.Exists(owner), Is.True);
        Assert.That(SandboxManagedNuGetScratchOwnership.ReadCommitStateForTests(),
                    Is.EqualTo(SandboxManagedNuGetScratchCommitState.Completed));
    }

    [Test]
    public void CompositionBindings_InterruptedCommitLeavesPreparedJournalAndResumes()
    {
        using var home    = new TestTempDir();
        using var cache   = new TestTempDir();
        using var scratch = new TestTempDir();
        using var conflictingScratch = new TestTempDir();
        using var http    = new TestTempDir();
        var key       = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var httpPath  = HttpOwnerPath(http.Root);
        var journal   = SandboxManagedNuGetScratchOwnership.ResolveCommitJournalPath();
        Assert.That(File.Exists(httpPath), Is.False, "the second item starts absent and must still be written on recovery");

        SandboxManagedNuGetScratchOwnership.CommitFaultForTests = path =>
        {
            if (string.Equals(path, ownerPath, StringComparison.Ordinal))
                throw new InvalidOperationException("simulated interruption after the first declaration");
        };

        var interrupted = Assert.Throws<InvalidOperationException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, home.Root, cache.Root, scratch.Root, http.Root));

        Assert.Multiple(() =>
        {
            Assert.That(interrupted!.Message, Does.Contain("simulated interruption"));
            Assert.That(File.Exists(journal), Is.True);
            Assert.That(SandboxManagedNuGetScratchOwnership.ReadCommitStateForTests(),
                        Is.EqualTo(SandboxManagedNuGetScratchCommitState.Prepared));
            TestAssert.Contains("THSCRATCHOWNER1", File.ReadAllText(ownerPath), StringComparison.Ordinal);
            var pending = SandboxManagedNuGetScratchCommitJournal.TryParse(File.ReadAllText(journal));
            Assert.That(pending?.Items.Single(item => item.Path == ownerPath).Committed, Is.False,
                        "The owner may be durable before the completed-item flag is written.");
            Assert.That(File.Exists(httpPath), Is.False, "the second owner declaration is still absent");
        });

        var firstBytes   = File.ReadAllBytes(ownerPath);
        var journalBytes = File.ReadAllBytes(journal);
        var rejected = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimHttpCache(http.Root, conflictingScratch.Root));
        Assert.Multiple(() =>
        {
            Assert.That(rejected!.Message, Does.Contain("overlaps a different binding"));
            Assert.That(File.ReadAllBytes(ownerPath), Is.EqualTo(firstBytes));
            Assert.That(File.Exists(httpPath), Is.False);
            Assert.That(File.ReadAllBytes(journal), Is.EqualTo(journalBytes));
        });

        // 清除故障后合法重试补齐两项。
        SandboxManagedNuGetScratchOwnership.CommitFaultForTests = null;
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                                      key, home.Root, cache.Root, scratch.Root, http.Root));

        var committedOwner = File.ReadAllText(ownerPath);
        var committedHttp  = File.ReadAllText(httpPath);
        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedNuGetScratchOwnership.ReadCommitStateForTests(),
                        Is.EqualTo(SandboxManagedNuGetScratchCommitState.Completed));
            TestAssert.Contains("THHTTPCACHEOWNER1", committedHttp, StringComparison.Ordinal);
        });

        // 再次重试保持幂等，不改写任何声明内容。
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                                      key, home.Root, cache.Root, scratch.Root, http.Root));
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(ownerPath), Is.EqualTo(committedOwner));
            Assert.That(File.ReadAllText(httpPath), Is.EqualTo(committedHttp));
            Assert.That(SandboxManagedNuGetScratchOwnership.ReadCommitStateForTests(),
                        Is.EqualTo(SandboxManagedNuGetScratchCommitState.Completed));
        });
    }

    [Test]
    public void CompositionBindings_InterruptedOverwriteOfExistingDeclarationsRecovers()
    {
        using var home    = new TestTempDir();
        using var cache   = new TestTempDir();
        using var scratch = new TestTempDir();
        using var http    = new TestTempDir();
        var key           = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath     = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var httpPath      = HttpOwnerPath(http.Root);
        var deterministic = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Root, cache.Root);

        // 两项均为旧格式声明：第一项升级后中断，第二项仍需从旧字节重写。
        SandboxManagedNuGetScratchOwnership.Claim(key, home.Root);
        var originalHttp = deterministic + "\n";
        File.WriteAllText(httpPath, originalHttp);

        SandboxManagedNuGetScratchOwnership.CommitFaultForTests = path =>
        {
            if (string.Equals(path, ownerPath, StringComparison.Ordinal))
                throw new InvalidOperationException("simulated interruption during upgrade");
        };

        Assert.Throws<InvalidOperationException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, home.Root, cache.Root, deterministic, http.Root));

        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedNuGetScratchOwnership.ReadCommitStateForTests(),
                        Is.EqualTo(SandboxManagedNuGetScratchCommitState.Prepared));
            TestAssert.Contains("THSCRATCHOWNER1", File.ReadAllText(ownerPath), StringComparison.Ordinal);
            Assert.That(File.ReadAllText(httpPath), Is.EqualTo(originalHttp));
        });

        SandboxManagedNuGetScratchOwnership.CommitFaultForTests = null;
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                                      key, home.Root, cache.Root, deterministic, http.Root));

        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedNuGetScratchOwnership.ReadCommitStateForTests(),
                        Is.EqualTo(SandboxManagedNuGetScratchCommitState.Completed));
            TestAssert.Contains("THSCRATCHOWNER1", File.ReadAllText(ownerPath), StringComparison.Ordinal);
            TestAssert.Contains(deterministic, File.ReadAllText(ownerPath), StringComparison.OrdinalIgnoreCase);
            TestAssert.Contains("THHTTPCACHEOWNER1", File.ReadAllText(httpPath), StringComparison.Ordinal);
            TestAssert.Contains(deterministic, File.ReadAllText(httpPath), StringComparison.OrdinalIgnoreCase);
        });
    }

    [Test]
    public void PreparedJournal_RecoversForAnUnrelatedClaimWithoutTheOriginalRetry()
    {
        using var home       = new TestTempDir();
        using var cache      = new TestTempDir();
        using var scratch    = new TestTempDir();
        using var http       = new TestTempDir();
        using var otherHome  = new TestTempDir();
        using var otherCache = new TestTempDir();
        var key       = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var httpPath  = HttpOwnerPath(http.Root);
        var otherKey  = SandboxManagedNuGetScratchLayout.Key(otherCache.Root);
        var otherPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(otherKey);

        SandboxManagedNuGetScratchOwnership.CommitFaultForTests = path =>
        {
            if (string.Equals(path, ownerPath, StringComparison.Ordinal))
                throw new InvalidOperationException("simulated interruption after the first declaration");
        };
        Assert.Throws<InvalidOperationException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, home.Root, cache.Root, scratch.Root, http.Root));

        var firstBytes = File.ReadAllBytes(ownerPath);
        Assert.That(File.Exists(httpPath), Is.False);
        SandboxManagedNuGetScratchOwnership.CommitFaultForTests = null;

        // 不同缓存的请求先完成旧事务，再提交自己的声明；旧 pair 随后仍可幂等确认。
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            otherKey, otherHome.Root, otherCache.Root,
            SandboxManagedNuGetScratchLayout.KeyDirectory(otherHome.Root, otherCache.Root), null));
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
            key, home.Root, cache.Root, scratch.Root, http.Root));

        using var conflictingHome = new TestTempDir();
        using var conflictingScratch = new TestTempDir();
        var overlap = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, conflictingHome.Root, cache.Root, conflictingScratch.Root, http.Root));

        Assert.Multiple(() =>
        {
            Assert.That(overlap!.Message, Does.Contain("already bound to a different"));
            Assert.That(File.ReadAllBytes(ownerPath), Is.EqualTo(firstBytes));
            TestAssert.Contains("THHTTPCACHEOWNER1", File.ReadAllText(httpPath), StringComparison.Ordinal);
            Assert.That(File.Exists(otherPath), Is.True);
            Assert.That(SandboxManagedNuGetScratchOwnership.ReadCommitStateForTests(),
                        Is.EqualTo(SandboxManagedNuGetScratchCommitState.Completed));
        });
    }

    [Test]
    public async Task PendingCommitInspection_IsReadOnlyAndProjectsPendingDeclarations()
    {
        using var home    = new TestTempDir();
        using var cache   = new TestTempDir();
        using var scratch = new TestTempDir();
        using var http    = new TestTempDir();
        var key       = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var httpPath  = HttpOwnerPath(http.Root);
        var journal   = SandboxManagedNuGetScratchOwnership.ResolveCommitJournalPath();

        SandboxManagedNuGetScratchOwnership.CommitFaultForTests = path =>
        {
            if (string.Equals(path, ownerPath, StringComparison.Ordinal))
                throw new InvalidOperationException("simulated interruption after the first declaration");
        };
        Assert.Throws<InvalidOperationException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, home.Root, cache.Root, scratch.Root, http.Root));
        SandboxManagedNuGetScratchOwnership.CommitFaultForTests = null;

        var entriesBefore = Directory.GetFileSystemEntries(_declarations.Root).Order(StringComparer.Ordinal).ToArray();
        var ownerBytes    = File.ReadAllBytes(ownerPath);
        var journalBytes  = File.ReadAllBytes(journal);
        var pending = await SandboxManagedNuGetScratchOwnership.InspectPendingOwnershipCommitAsync(
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(pending.Problem, Is.Null);
            Assert.That(pending.Declarations[ownerPath], Is.EqualTo(ownerBytes));
            Assert.That(System.Text.Encoding.UTF8.GetString(pending.Declarations[httpPath]),
                        Does.StartWith("THHTTPCACHEOWNER1").And.Contain(scratch.Root));
            Assert.That(File.Exists(httpPath), Is.False);
            Assert.That(File.ReadAllBytes(ownerPath), Is.EqualTo(ownerBytes));
            Assert.That(File.ReadAllBytes(journal), Is.EqualTo(journalBytes));
            Assert.That(Directory.GetFileSystemEntries(_declarations.Root).Order(StringComparer.Ordinal).ToArray(),
                        Is.EqualTo(entriesBefore));
        });

        var absentDirectory = Path.Combine(_declarations.Root, "not-created-by-inspection");
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = absentDirectory;
        var missing = await SandboxManagedNuGetScratchOwnership.InspectPendingOwnershipCommitAsync(
            CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(missing.Problem, Is.Null);
            Assert.That(missing.Declarations, Is.Empty);
            Assert.That(Directory.Exists(absentDirectory), Is.False);
        });
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = _declarations.Root;
    }

    [Test]
    public void CompletedJournal_RejectsItemsStillMarkedPending()
    {
        var key = SandboxManagedNuGetScratchLayout.Key("C:\\cache");
        var item = new SandboxManagedNuGetScratchCommitItem(
            Path.Combine(_declarations.Root, key + ".owner"),
            System.Text.Encoding.UTF8.GetBytes("C:\\home\n"), [], committed: false);
        var journal = new SandboxManagedNuGetScratchCommitJournal(
            SandboxManagedNuGetScratchCommitState.Completed, [item]);

        Assert.That(SandboxManagedNuGetScratchCommitJournal.TryParse(journal.Serialize()), Is.Null);
    }

    [Test]
    public async Task PreparedJournal_RejectsChangedSecondOwnerBeforeWritingAnyItem()
    {
        using var home    = new TestTempDir();
        using var cache   = new TestTempDir();
        using var scratch = new TestTempDir();
        using var http    = new TestTempDir();
        var key       = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var httpPath  = HttpOwnerPath(http.Root);
        var journalPath = SandboxManagedNuGetScratchOwnership.ResolveCommitJournalPath();
        var encoding = System.Text.Encoding.UTF8;
        var journal = new SandboxManagedNuGetScratchCommitJournal(SandboxManagedNuGetScratchCommitState.Prepared,
        [
            new SandboxManagedNuGetScratchCommitItem(ownerPath,
                encoding.GetBytes($"THSCRATCHOWNER1\nhome={home.Root}\npackages={cache.Root}\nscratch={scratch.Root}\n"),
                [], committed: false),
            new SandboxManagedNuGetScratchCommitItem(httpPath,
                encoding.GetBytes($"THHTTPCACHEOWNER1\nhttp={http.Root}\nscratch={scratch.Root}\n"),
                [], committed: false)
        ]);
        var journalContents = journal.Serialize();
        const string changedOwner = "unexpected owner contents";
        File.WriteAllText(Path.Combine(_declarations.Root, ".ownership.lock"), string.Empty);
        File.WriteAllText(journalPath, journalContents);
        File.WriteAllText(httpPath, changedOwner);

        var pending = await SandboxManagedNuGetScratchOwnership.InspectPendingOwnershipCommitAsync(
            CancellationToken.None);
        var error = Assert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(key, home.Root, cache.Root, scratch.Root,
                                                                        http.Root));

        Assert.Multiple(() =>
        {
            Assert.That(pending.Problem, Does.Contain("original or expected content"));
            Assert.That(pending.Declarations, Is.Empty);
            Assert.That(error!.Message, Does.Contain("original or expected content"));
            Assert.That(File.Exists(ownerPath), Is.False);
            Assert.That(File.ReadAllText(httpPath), Is.EqualTo(changedOwner));
            Assert.That(File.ReadAllText(journalPath), Is.EqualTo(journalContents));
        });
    }

    [Test]
    public void CompositionBindings_FailsClosedOnDamagedCommitJournal()
    {
        using var home    = new TestTempDir();
        using var cache   = new TestTempDir();
        using var scratch = new TestTempDir();
        var key       = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var ownerPath = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(key);
        var journal   = SandboxManagedNuGetScratchOwnership.ResolveCommitJournalPath();

        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        File.WriteAllText(journal, "damaged journal content");

        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, home.Root, cache.Root, scratch.Root, null));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("malformed or damaged"));
            Assert.That(File.Exists(ownerPath), Is.False);
            Assert.That(SandboxManagedNuGetScratchOwnership.ReadCommitStateForTests(), Is.Null);
        });
    }

    private string HttpOwnerPath(string httpCacheRoot) =>
        Path.Combine(_declarations.Root, "http-" + SandboxManagedNuGetScratchLayout.Key(httpCacheRoot) + ".owner");

    private static SandboxManagedNuGetScratchAclSpec ScratchSpec(string home, string cache) =>
        SandboxManagedNuGetScratchAclSpec.Create(
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)],
            SandboxManagedNuGetScratchLayout.CapabilitySid(SandboxManagedNuGetScratchLayout.Key(cache)));
}
