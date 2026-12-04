using Microsoft.Win32.SafeHandles;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         provisioning 后受管 scratch 的代际刷新：同一 home 下的容器与全部合法 key 目录都要复核，只有“本模板套在
///         另一代受管组”时才迁移；当前配置 key 缺失不得提前返回；异常 DACL、不明主体与枚举/迁移失败一律不修改并
///         聚合为就绪问题。
///     </para>
///     <para>
///         The post-provisioning generation refresh of the managed scratch: the container and every valid key
///         directory under one home are re-checked and only "this template applied to another managed-group
///         generation" migrates; a missing configured key never short-circuits; abnormal DACLs, unknown principals,
///         and enumeration/migration failures are left untouched and aggregated as readiness problems.
///     </para>
/// </summary>
[TestFixture]
[SupportedOSPlatform("windows")]
public class SandboxManagedNuGetScratchGenerationRefreshTests
{
    private const string OldGenerationSharedSid = "S-1-5-21-1-2-3-1005";
    [TestCase(false)]
    [TestCase(true)]
    public void Refresh_MigratesProvenLegacyRootAttributesWithoutRemovingChildWrite(bool previousGroup)
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var current = ScratchSpec(cache.Root);
        var installed = previousGroup ? ScratchSpec(cache.Root, OldGenerationSharedSid) : current;
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, installed);

        const uint writeAttributes = SandboxRuntimeTempSlotNative.FileWriteAttributes;
        var formerDacl = SandboxManagedNuGetScratchAcl.BuildKeyDacl(installed).Select(entry => entry.Mask switch
        {
            SandboxManagedNuGetScratchAcl.RootDeniedRights => entry with { Mask = 0x000D_0000 },
            SandboxManagedNuGetScratchAcl.RootWriteRights  => entry with { Mask = 0x0012_01BF },
            _                                              => entry
        }).ToArray();
        ApplyDirectoryHandle(scratch.Directory, "test legacy scratch key", handle =>
            Assert.That(SandboxRuntimeTempSlotNative.ApplyProtectedDacl(handle, formerDacl), Is.Zero));
        Assert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForExecution(scratch.Directory, installed,
                                                                       [installed.CapabilitySid]));

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(home.Root, scratch.Directory,
                                                                                  current, CancellationToken.None);
        Assert.That(result.Problems, Is.Empty, string.Join("; ", result.Problems));
        Assert.That(result.CurrentKeyDirectory?.Identity.Matches(scratch.Identity), Is.True);

        using var handle = OpenContainerHandle(scratch.Directory);
        var acl = SandboxRuntimeTempSlotNative.ReadSecurity(handle, scratch.Directory);
        foreach (var principal in current.SandboxSharedSids.Append(current.CapabilitySid))
        {
            var root = SandboxRuntimeTempSlotContract.EffectiveMask(acl.Aces, [principal]);
            var file = SandboxRuntimeTempSlotContract.InheritedMask(acl.Aces, [principal], directory: false);
            var dir  = SandboxRuntimeTempSlotContract.InheritedMask(acl.Aces, [principal], directory: true);
            Assert.Multiple(() =>
            {
                Assert.That(root & writeAttributes, Is.Zero, principal.Value);
                Assert.That(root & SandboxRuntimeTempSlotNative.FileWriteData, Is.Not.Zero, principal.Value);
                Assert.That(file & writeAttributes, Is.EqualTo(writeAttributes), principal.Value);
                Assert.That(dir & writeAttributes, Is.EqualTo(writeAttributes), principal.Value);
            });
        }
        var management = SandboxRuntimeTempSlotContract.EffectiveMask(acl.Aces, [current.HostOwner]);
        Assert.That(management & writeAttributes, Is.EqualTo(writeAttributes));
    }

    [Test]
    public void Refresh_MigratesTheConfiguredKeyAndEveryOtherManagedKeyUnderTheSameHome()
    {
        using var home       = new TestTempDir();
        using var firstCache = new TestTempDir();
        using var secondCache = new TestTempDir();
        var oldSpec = ScratchSpec(firstCache.Root, OldGenerationSharedSid);
        var first = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, firstCache.Root, oldSpec);
        var second = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, secondCache.Root, ScratchSpec(secondCache.Root, OldGenerationSharedSid));
        var current = ScratchSpec(firstCache.Root);

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, first.Directory, current, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Empty, string.Join("; ", result.Problems));
            Assert.That(result.CurrentKeyDirectory, Is.Not.Null);
            Assert.That(result.CurrentKeyDirectory!.Directory, Is.EqualTo(first.Directory));
            Assert.That(result.CurrentKeyDirectory.Identity.Matches(first.Identity), Is.True);
            // 两个 key 都被迁移到当前受管组：各自的 DACL 不再包含旧代主体。
            AssertNoAllowRule(first.Directory, OldGenerationSharedSid);
            AssertNoAllowRule(second.Directory, OldGenerationSharedSid);
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(
                                          second.Directory, ScratchSpec(secondCache.Root)));
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateContainerDirectory(
                                          SandboxManagedNuGetScratchLayout.ContainerDirectory(home.Root),
                                          current.ToContainerSpec()));
        });
    }

    [Test]
    public void Refresh_ProcessesOtherKeysWhenTheConfiguredKeyIsMissingAndNeverCreatesIt()
    {
        using var home       = new TestTempDir();
        using var existingCache = new TestTempDir();
        using var missingCache  = new TestTempDir();
        var existing = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, existingCache.Root, ScratchSpec(existingCache.Root, OldGenerationSharedSid));
        var missingKey = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Root, missingCache.Root);
        var current    = ScratchSpec(missingCache.Root);

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, missingKey, current, CancellationToken.None);

        Assert.Multiple(() =>
        {
            // 当前 key 不存在：不建目录、不报错，但其他现存 key 仍被迁移。
            Assert.That(Directory.Exists(missingKey), Is.False, "the refresh must never create the missing caller key");
            Assert.That(result.CurrentKeyDirectory, Is.Null);
            Assert.That(result.Problems, Is.Empty, string.Join("; ", result.Problems));
            AssertNoAllowRule(existing.Directory, OldGenerationSharedSid);
        });
    }

    [Test]
    public void Refresh_LeavesAbnormalKeysUntouchedAndReportsThem()
    {
        using var home       = new TestTempDir();
        using var goodCache  = new TestTempDir();
        using var broadCache = new TestTempDir();
        var good = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, goodCache.Root, ScratchSpec(goodCache.Root, OldGenerationSharedSid));
        var broad = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, broadCache.Root, ScratchSpec(broadCache.Root, OldGenerationSharedSid));

        // 同一 home 内一个 key 被不明主体放宽：刷新不得修改它，必须按路径与原因上报。
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        SandboxRuntimeTempSlotTestSupport.Tamper(broad.Directory, security =>
            security.AddAccessRule(new FileSystemAccessRule(
                                       everyone, FileSystemRights.Modify,
                                       InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                                       PropagationFlags.None, AccessControlType.Allow)));

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, good.Directory, ScratchSpec(goodCache.Root), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Not.Empty, "an abnormal key must fail the refresh");
            Assert.That(string.Join("; ", result.Problems), Does.Contain(broad.Directory));
            Assert.That(result.CurrentKeyDirectory, Is.Not.Null,
                        "the healthy configured key is still processed");
            AssertNoAllowRule(good.Directory, OldGenerationSharedSid);
            // 被篡改的 DACL 保持原样：宽泛主体仍在磁盘上，任何后续校验仍拒绝。
            var stillBroad = SandboxRuntimeTempSlotTestSupport.ReadAccess(broad.Directory)
                                                                 .GetAccessRules(true, false,
                                                                                 typeof(SecurityIdentifier))
                                                                 .Cast<FileSystemAccessRule>()
                                                                 .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                                                                              rule.IdentityReference.Value ==
                                                                              everyone.Value);
            Assert.That(stillBroad, Is.True, "a failed refresh must never rewrite an abnormal DACL");
        });
    }

    [Test]
    public void Refresh_FoldsNonDirectoryKeyEntriesAndMissingHomeIntoReadinessProblems()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, cache.Root, ScratchSpec(cache.Root));

        // 容器内出现一个合法 key 名称但普通文件：枚举/迁移失败必须并入就绪问题，且该条目不得被删除或改写。
        var impostor = Path.Combine(Path.GetDirectoryName(scratch.Directory)!,
                                    SandboxManagedNuGetScratchLayout.Key(Path.Combine(home.Root, "impostor")));
        File.WriteAllText(impostor, "not-a-directory");

        var withImpostor = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, ScratchSpec(cache.Root), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(withImpostor.Problems, Is.Not.Empty);
            Assert.That(string.Join("; ", withImpostor.Problems), Does.Contain(impostor));
            Assert.That(File.Exists(impostor), Is.True, "unknown or malformed entries are never deleted");
        });
        File.Delete(impostor);

        // home 缺失：刷新以具体问题收尾，绝不静默当作成功。
        using var missingParent = new TestTempDir();
        var missingHome = Path.Combine(missingParent.Root, "missing-home");
        var missingKey  = SandboxManagedNuGetScratchLayout.KeyDirectory(missingHome, cache.Root);
        var missing = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            missingHome, missingKey, ScratchSpec(cache.Root), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(missing.Problems, Is.Not.Empty);
            Assert.That(string.Join("; ", missing.Problems), Does.Contain("does not exist"));
        });
    }

    [Test]
    public void Refresh_RetriesAnInterruptedMigrationFromThePersistedIntent()
    {
        using var homeDirectory = new TestTempDir();
        using var cacheDirectory = new TestTempDir();
        var home  = homeDirectory.Root;
        var cache = cacheDirectory.Root;
        var oldSid  = "S-1-5-21-1-2-3-1101";
        var nextSid = "S-1-5-21-1-2-3-1102";
        var oldSpec = ScratchSpecFor(cache, [oldSid]);
        var current = ScratchSpecFor(cache, [nextSid]);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home, cache, oldSpec);
        var container = ContainerPath(home);

        // 模拟 A→B 在 intent 落盘后、ACL 改写前中断：记录已把 A 压入历史，磁盘仍是 A。
        PersistNextRecord(home, container, ReadRecord(home, container, oldSpec), oldSpec,
                          [new SecurityIdentifier(nextSid)]);

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home, scratch.Directory, current, CancellationToken.None);
        var record = ReadRecord(home, container, current);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Empty, string.Join("; ", result.Problems));
            Assert.That(AllowsSid(scratch.Directory, oldSid), Is.False);
            Assert.That(record.CurrentGeneration, Is.EqualTo(2));
            Assert.That(record.MigrationIntentGeneration, Is.EqualTo(1));
            Assert.That(record.MigrationCompletedGeneration, Is.EqualTo(1));
            Assert.That(record.MigrationCompletedSharedGroupSids, Is.EqualTo(new[] { oldSid }));
        });
    }

    [Test]
    public void Refresh_RecognizesAnAppliedGenerationAfterAThirdProvisioning()
    {
        using var homeDirectory = new TestTempDir();
        using var cacheDirectory = new TestTempDir();
        var home  = homeDirectory.Root;
        var cache = cacheDirectory.Root;
        var sidA    = "S-1-5-21-1-2-3-1103";
        var sidB    = "S-1-5-21-1-2-3-1104";
        var sidC    = "S-1-5-21-1-2-3-1105";
        var specA   = ScratchSpecFor(cache, [sidA]);
        var specB   = ScratchSpecFor(cache, [sidB]);
        var specC   = ScratchSpecFor(cache, [sidC]);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home, cache, specA);
        var container = ContainerPath(home);

        var toB = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home, scratch.Directory, specB, CancellationToken.None);
        var toC = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home, scratch.Directory, specC, CancellationToken.None);
        Assert.That(toB.Problems.Concat(toC.Problems), Is.Empty);

        // 已应用的 B 进入历史后，再把 key 退回 B：第三次 provisioning 仍按历史 B 证明并迁移。
        ApplyKeyAcl(scratch.Directory, specB);
        var retry = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home, scratch.Directory, specC, CancellationToken.None);
        var record = ReadRecord(home, container, specC);

        Assert.Multiple(() =>
        {
            Assert.That(retry.Problems, Is.Empty, string.Join("; ", retry.Problems));
            Assert.That(AllowsSid(scratch.Directory, sidB), Is.False);
            Assert.That(record.CurrentGeneration, Is.EqualTo(3));
            Assert.That(record.PreviousGenerations.Any(entry => entry.SharedGroupSids.Contains(sidB)), Is.True);
        });
    }

    [Test]
    public void Refresh_MigratesKeysLeftBehindAfterAPartialRestart()
    {
        using var homeDirectory = new TestTempDir();
        using var firstCacheDirectory = new TestTempDir();
        using var secondCacheDirectory = new TestTempDir();
        var home = homeDirectory.Root;
        var firstCache = firstCacheDirectory.Root;
        var secondCache = secondCacheDirectory.Root;
        var sidA       = "S-1-5-21-1-2-3-1106";
        var sidB       = "S-1-5-21-1-2-3-1107";
        var specAFirst = ScratchSpecFor(firstCache, [sidA]);
        var specASecond = ScratchSpecFor(secondCache, [sidA]);
        var first = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home, firstCache, specAFirst);
        var second = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home, secondCache, specASecond);
        var container = ContainerPath(home);

        // 容器与第一个 key 已应用 B，第二个 key 仍是 A；intent 已落盘，重启后必须迁移剩余 key。
        PersistNextRecord(home, container, ReadRecord(home, container, specAFirst), specAFirst,
                          [new SecurityIdentifier(sidB)]);
        var containerSpecB = specAFirst.ToContainerSpec() with
        {
            SandboxSharedSids = [new SecurityIdentifier(sidB)]
        };
        ApplyContainerAcl(container, containerSpecB);
        ApplyKeyAcl(first.Directory, ScratchSpecFor(firstCache, [sidB]));

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home, first.Directory, ScratchSpecFor(firstCache, [sidB]), CancellationToken.None);
        var record = ReadRecord(home, container, ScratchSpecFor(firstCache, [sidB]));

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Empty, string.Join("; ", result.Problems));
            Assert.That(AllowsSid(first.Directory, sidA), Is.False);
            Assert.That(AllowsSid(second.Directory, sidA), Is.False);
            Assert.That(record.MigrationCompletedGeneration, Is.EqualTo(1));
        });
    }

    [Test]
    public void Composition_RecordsIntentBeforeTheHostOnlySkeletonKeyRepair()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var nextSid = "S-1-5-21-1-2-3-1108";
        var skeleton = ScratchSpecFor(cache.Root, [], includeAccount: false);
        var full     = ScratchSpecFor(cache.Root, [nextSid]);
        var created  = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, skeleton);
        var container = ContainerPath(home.Root);

        // 容器已是完整代，key 仍是宿主骨架：组合期的 key 补齐必须先留下骨架代的迁移 intent。
        ApplyContainerAcl(container, full.ToContainerSpec());
        var repaired = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, full);
        var record   = ReadRecord(home.Root, container, full);

        Assert.Multiple(() =>
        {
            Assert.That(repaired.Directory, Is.EqualTo(created.Directory));
            Assert.That(record.MigrationIntentGeneration, Is.EqualTo(1));
            Assert.That(record.MigrationIntentSharedGroupSids, Is.Empty);
            Assert.That(record.MigrationCompletedGeneration, Is.Null,
                        "composition validates one key and must not claim the home-wide migration is complete");
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(repaired.Directory, full));
        });
    }

    [Test]
    public void Composition_LeavesHomeMigrationIncompleteWhenAnotherKeyIsStillSkeleton()
    {
        using var home = new TestTempDir();
        using var firstCache = new TestTempDir();
        using var secondCache = new TestTempDir();
        var sharedSid = "S-1-5-21-1-2-3-1111";
        var firstSkeleton = ScratchSpecFor(firstCache.Root, [], includeAccount: false);
        var secondSkeleton = ScratchSpecFor(secondCache.Root, [], includeAccount: false);
        var first = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, firstCache.Root, firstSkeleton);
        var second = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, secondCache.Root, secondSkeleton);
        var current = ScratchSpecFor(firstCache.Root, [sharedSid]);
        var secondCurrent = ScratchSpecFor(secondCache.Root, [sharedSid]);
        var container = ContainerPath(home.Root);
        ApplyContainerAcl(container, current.ToContainerSpec());

        SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, firstCache.Root, current);
        var record = ReadRecord(home.Root, container, current);

        Assert.Multiple(() =>
        {
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(first.Directory, current));
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(second.Directory, secondSkeleton));
            Assert.Throws<SandboxManagedNuGetScratchException>(() =>
                SandboxManagedNuGetScratchContract.ValidateRoot(second.Directory, secondCurrent));
            Assert.That(record.MigrationCompletedGeneration, Is.Null);
            Assert.That(record.MigrationIntentGeneration, Is.EqualTo(1));
        });
    }

    [Test]
    public void ExecutionSkeletonRepairPersistsAppliedGenerationForTheNextRefresh()
    {
        using var home = new TestTempDir();
        using var cache = new TestTempDir();
        var sidB = "S-1-5-21-1-2-3-1113";
        var sidC = "S-1-5-21-1-2-3-1114";
        var key = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        using var identity = WindowsIdentity.GetCurrent();
        var skeleton = SandboxManagedNuGetScratchAclSpec.Create(
            identity.User!,
            [new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
             new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            [], [], SandboxManagedNuGetScratchLayout.CapabilitySid(key));
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, cache.Root, spec: null);
        var container = ContainerPath(home.Root);

        // 从组合期的合规宿主骨架直接执行 B；此时历史记录不含 B。
        var beforeExecution = ReadRecord(home.Root, container, skeleton);
        Assert.That(beforeExecution.PreviousGenerations.Any(entry => entry.SharedGroupSids.Contains(sidB)), Is.False);
        var principalsB = new SandboxRuntimeTempSlotPrincipals(
            [new SecurityIdentifier(sidB)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)]);
        var principalsC = new SandboxRuntimeTempSlotPrincipals(
            [new SecurityIdentifier(sidC)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)]);
        var specB = SandboxManagedNuGetScratchExecution.CreateExecutionSpec(scratch.Directory, principalsB);
        var specC = SandboxManagedNuGetScratchExecution.CreateExecutionSpec(scratch.Directory, principalsC);
        SandboxManagedNuGetScratchExecution.Ensure(
            scratch.Directory, principalsB, [specB.CapabilitySid.Value], writableToken: true);
        Assert.That(AllowsSid(scratch.Directory, sidB), Is.True,
                    "execution-time repair must apply generation B before the next refresh");
        var afterExecution = ReadRecord(home.Root, container, specB);
        Assert.Multiple(() =>
        {
            Assert.That(afterExecution.CurrentSharedGroupSids, Does.Contain(sidB),
                        "execution must persist B before rewriting the skeleton ACL");
            Assert.That(afterExecution.MigrationIntentSharedGroupSids, Is.Empty,
                        "the migration intent records the source skeleton generation");
            Assert.That(afterExecution.MigrationCompletedGeneration, Is.Null,
                        "execution repairs one key and must not claim a home-wide migration is complete");
        });

        var toC = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, specC, CancellationToken.None);
        var record = ReadRecord(home.Root, container, specC);

        Assert.Multiple(() =>
        {
            Assert.That(toC.Problems, Is.Empty, string.Join("; ", toC.Problems));
            AssertNoAllowRule(scratch.Directory, sidB);
            Assert.That(record.CurrentGeneration, Is.EqualTo(3));
            Assert.That(record.PreviousGenerations.Any(entry => entry.SharedGroupSids.Contains(sidB)), Is.True);
            Assert.That(record.MigrationCompletedGeneration, Is.EqualTo(2));
        });
    }

    [Test]
    public void Refresh_StopsBeforeAclWhenTheNextGenerationWouldOverflow()
    {
        using var homeDirectory = new TestTempDir();
        using var cacheDirectory = new TestTempDir();
        var home  = homeDirectory.Root;
        var cache = cacheDirectory.Root;
        var sidA    = "S-1-5-21-1-2-3-1109";
        var sidB    = "S-1-5-21-1-2-3-1110";
        var specA   = ScratchSpecFor(cache, [sidA]);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home, cache, specA);
        var container = ContainerPath(home);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);
        var record = ReadRecord(home, container, specA);
        WriteRecord(home, container, record with
        {
            CurrentGeneration = SandboxManagedScratchGenerationRecord.MaximumCurrentGeneration
        }, specA);
        var before = File.ReadAllBytes(recordPath);

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home, scratch.Directory, ScratchSpecFor(cache, [sidB]), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Not.Empty);
            Assert.That(string.Join("; ", result.Problems), Does.Contain("maximum legal generation"));
            Assert.That(AllowsSid(scratch.Directory, sidA), Is.True, "an overflow guard must precede the ACL rewrite");
            Assert.That(File.ReadAllBytes(recordPath), Is.EqualTo(before), "the overflow guard must not write a record");
        });
    }

    [Test]
    public void Refresh_LeavesAclUntouchedWhenTheRecordSourceIsUnknown()
    {
        using var homeDirectory = new TestTempDir();
        using var cacheDirectory = new TestTempDir();
        var home  = homeDirectory.Root;
        var cache = cacheDirectory.Root;
        var sidA    = "S-1-5-21-1-2-3-1111";
        var sidB    = "S-1-5-21-1-2-3-1112";
        var specA   = ScratchSpecFor(cache, [sidA]);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home, cache, specA);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(ContainerPath(home));

        // 记录文件 DACL 被放宽：句柄版读取会判定来源不可信，刷新不得据此迁移旧代。
        var file     = new FileInfo(recordPath);
        var security = file.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                                                       FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(security);

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home, scratch.Directory, ScratchSpecFor(cache, [sidB]), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Not.Empty);
            Assert.That(string.Join("; ", result.Problems), Does.Contain("untrusted"));
            Assert.That(AllowsSid(scratch.Directory, sidA), Is.True, "an unknown source must preserve the ACL");
        });
    }

    [Test]
    public void Refresh_SeedsEmptyHistoryOnlyWhenTheCurrentGenerationIsFullyProven()
    {
        using var homeDirectory = new TestTempDir();
        using var cacheDirectory = new TestTempDir();
        var home  = homeDirectory.Root;
        var cache = cacheDirectory.Root;
        var spec    = ScratchSpecFor(cache);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home, cache, spec);
        var container  = ContainerPath(home);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);

        // 容器与 key 均已是当前代，仅记录缺失：补写第 1 代空历史，不报问题、不授予迁移能力。
        File.Delete(recordPath);
        var seeded = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home, scratch.Directory, spec, CancellationToken.None);
        var record = ReadRecord(home, container, spec);
        Assert.Multiple(() =>
        {
            Assert.That(seeded.Problems, Is.Empty, string.Join("; ", seeded.Problems));
            Assert.That(record.CurrentGeneration, Is.EqualTo(1));
            Assert.That(record.PreviousGenerations, Is.Empty);
            Assert.That(record.MigrationIntentGeneration, Is.Null);
            Assert.That(record.MigrationCompletedGeneration, Is.Null);
        });

        // 同一缺失记录下把 key 退回未证明旧代：不得补写记录，也不得迁移或改写该 DACL。
        File.Delete(recordPath);
        var oldSid = "S-1-5-21-1-2-3-1113";
        ApplyKeyAcl(scratch.Directory, ScratchSpecFor(cache, [oldSid]));
        var refused = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home, scratch.Directory, spec, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(refused.Problems, Is.Not.Empty);
            Assert.That(File.Exists(recordPath), Is.False, "an unproven old DACL must never seed a record");
            Assert.That(AllowsSid(scratch.Directory, oldSid), Is.True, "an unproven old DACL must stay untouched");
        });
    }

    [Test]
    public void Refresh_DoesNotOverwriteARecordThatBecomesValidDuringVerification()
    {
        using var homeDirectory = new TestTempDir();
        using var cacheDirectory = new TestTempDir();
        var home  = homeDirectory.Root;
        var cache = cacheDirectory.Root;
        var spec    = ScratchSpecFor(cache);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home, cache, spec);
        var container  = ContainerPath(home);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);
        var original   = ReadRecord(home, container, spec);
        var originalBytes = File.ReadAllBytes(recordPath);

        // 校验期间另一端补回同一可信记录：二次确认必须看到 Valid 并停止，不得用新 gen1 覆盖它。
        File.Delete(recordPath);
        SandboxManagedNuGetScratchRefreshResult result;
        try
        {
            SandboxManagedNuGetScratchInitializer.MissingRecordReseedProbeForTests =
                () => WriteRecord(home, container, original, spec);
            result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
                home, scratch.Directory, spec, CancellationToken.None);
        }
        finally
        {
            SandboxManagedNuGetScratchInitializer.MissingRecordReseedProbeForTests = null;
        }

        var after = ReadRecord(home, container, spec);
        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Not.Empty);
            Assert.That(string.Join("; ", result.Problems), Does.Contain("changed to Valid"));
            Assert.That(File.ReadAllBytes(recordPath), Is.EqualTo(originalBytes));
            Assert.That(after.CurrentGeneration, Is.EqualTo(original.CurrentGeneration));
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

    private static SandboxManagedNuGetScratchAclSpec ScratchSpec(
        string cache, string sharedSid = SandboxRuntimeTempSlotTestSupport.SandboxSharedSid) =>
        SandboxManagedNuGetScratchAclSpec.Create(
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            [new SecurityIdentifier(sharedSid)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)],
            SandboxManagedNuGetScratchLayout.CapabilitySid(SandboxManagedNuGetScratchLayout.Key(cache)));

    private static SandboxManagedNuGetScratchAclSpec ScratchSpecFor(
        string cache, IReadOnlyList<string>? sharedSids = null, bool includeAccount = true)
    {
        var shared = sharedSids ?? new[] { SandboxRuntimeTempSlotTestSupport.SandboxSharedSid };
        return SandboxManagedNuGetScratchAclSpec.Create(
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            shared.Select(sid => new SecurityIdentifier(sid)).ToArray(),
            includeAccount
                ? new[] { new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid) }
                : Array.Empty<SecurityIdentifier>(),
            SandboxManagedNuGetScratchLayout.CapabilitySid(SandboxManagedNuGetScratchLayout.Key(cache)));
    }

    private static string ContainerPath(string home) =>
        SandboxManagedNuGetScratchLayout.ContainerDirectory(home);

    private static SafeFileHandle OpenContainerHandle(string containerPath) =>
        SandboxRuntimeTempSlotNative.OpenDirectory(
            containerPath,
            SandboxRuntimeTempSlotNative.ReadControl        | SandboxRuntimeTempSlotNative.WriteDac           |
            SandboxRuntimeTempSlotNative.WriteOwner         | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.FileReadData       | SandboxRuntimeTempSlotNative.FileWriteData      |
            SandboxRuntimeTempSlotNative.FileListDirectory  | SandboxRuntimeTempSlotNative.FileTraverse       |
            SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite,
            "test managed NuGet scratch container",
            openReparsePoint: false);

    private static SandboxRuntimeTempSlotIdentity CaptureIdentity(string containerPath)
    {
        using var handle = OpenContainerHandle(containerPath);
        return SandboxRuntimeTempSlotIdentity.Capture(handle, containerPath);
    }

    private static SandboxManagedScratchGenerationRecord ReadRecord(
        string home, string containerPath, SandboxManagedNuGetScratchAclSpec spec)
    {
        var normalizedHome = SandboxManagedScratchGenerationRecordStore.NormalizeHome(home);
        var identity       = CaptureIdentity(containerPath);
        var security = SandboxManagedScratchGenerationRecordStore.BuildRecordSecurity(spec.ToContainerSpec());
        using var handle = OpenContainerHandle(containerPath);
        var result = SandboxManagedScratchGenerationRecordStore.TryRead(
            handle, containerPath, normalizedHome, identity, security);
        Assert.That(result.Status, Is.EqualTo(SandboxManagedScratchGenerationRecordStatus.Valid), result.Reason);
        return result.Record!;
    }

    private static void WriteRecord(
        string home, string containerPath, SandboxManagedScratchGenerationRecord record,
        SandboxManagedNuGetScratchAclSpec spec)
    {
        var normalizedHome = SandboxManagedScratchGenerationRecordStore.NormalizeHome(home);
        var identity       = CaptureIdentity(containerPath);
        var security = SandboxManagedScratchGenerationRecordStore.BuildRecordSecurity(spec.ToContainerSpec());
        using var handle = OpenContainerHandle(containerPath);
        SandboxManagedScratchGenerationRecordStore.Write(
            handle, containerPath, normalizedHome, identity, record, security);
    }

    private static void PersistNextRecord(
        string home, string containerPath, SandboxManagedScratchGenerationRecord current,
        SandboxManagedNuGetScratchAclSpec spec, IReadOnlyList<SecurityIdentifier> nextSharedSids)
    {
        var normalizedHome = SandboxManagedScratchGenerationRecordStore.NormalizeHome(home);
        var identity       = CaptureIdentity(containerPath);
        var security = SandboxManagedScratchGenerationRecordStore.BuildRecordSecurity(spec.ToContainerSpec());
        var next = SandboxManagedScratchGenerationRecordStore.BuildNext(
            current, normalizedHome, identity, nextSharedSids);
        using var handle = OpenContainerHandle(containerPath);
        SandboxManagedScratchGenerationRecordStore.WriteIfChanged(
            handle, containerPath, normalizedHome, identity, next, security);
    }

    private static void ApplyContainerAcl(
        string containerPath, SandboxManagedNuGetScratchContainerAclSpec spec) =>
        ApplyDirectoryHandle(containerPath, "test managed NuGet scratch container",
                             handle => SandboxManagedNuGetScratchAcl.ApplyContainerHandle(handle, containerPath, spec));

    private static void ApplyKeyAcl(string keyDirectory, SandboxManagedNuGetScratchAclSpec spec) =>
        ApplyDirectoryHandle(keyDirectory, "test managed NuGet scratch key",
                             handle => SandboxManagedNuGetScratchAcl.ApplyKeyHandle(handle, keyDirectory, spec));

    private static void ApplyDirectoryHandle(string path, string context, Action<SafeFileHandle> apply)
    {
        using var handle = SandboxRuntimeTempSlotNative.OpenDirectory(
            path,
            SandboxRuntimeTempSlotNative.ReadControl        | SandboxRuntimeTempSlotNative.WriteDac           |
            SandboxRuntimeTempSlotNative.WriteOwner         | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.FileTraverse       | SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, context, openReparsePoint: false);
        apply(handle);
    }

    private static bool AllowsSid(string directory, string sid) =>
        SandboxRuntimeTempSlotTestSupport.ReadAccess(directory)
                                          .GetAccessRules(true, false, typeof(SecurityIdentifier))
                                          .Cast<FileSystemAccessRule>()
                                          .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                                                       rule.IdentityReference.Value == sid);
}
