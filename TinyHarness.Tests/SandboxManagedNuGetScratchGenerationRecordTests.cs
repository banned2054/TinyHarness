using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         受管 scratch 的可信代际记录：记录缺失、不可信、绑定到其他容器身份或观测主体不在历史代时拒绝旧代迁移；
///         记录的旧代主体允许迁移，宿主专用骨架可直接补齐，当前代不被改写；记录损坏与未知 schema 只报问题，绝不
///         修改磁盘 DACL。记录原子写入且内容未变化时不重写。读取侧拒绝会使下一次递增回绕的代际编号；容器已是
///         当前代而仅记录缺失时，刷新补写第 1 代、历史为空的记录，不因此获得迁移旧代的能力。
///     </para>
///     <para>
///         The trusted generation record of the managed scratch: a missing, untrusted, differently bound, or unmatched
///         record refuses old-generation migration; recorded previous principals may migrate, the host-only skeleton is
///         completed, and the current generation is never rewritten; corrupt and unknown-schema records only report
///         problems and never touch the on-disk DACL. Writes are atomic and unchanged content is not rewritten. The read
///         side rejects a generation that would overflow on the next increment, while the advance side refuses to move
///         past the last legal generation; a refresh that finds only the record missing while the container is current
///         re-seeds generation 1 with empty history, which grants no old-generation migration capability.
///     </para>
/// </summary>
[TestFixture]
[SupportedOSPlatform("windows")]
public class SandboxManagedNuGetScratchGenerationRecordTests
{
    private const string GenerationSharedSid  = "S-1-5-21-1-2-3-1007";
    private const string CurrentSharedSid     = SandboxRuntimeTempSlotTestSupport.SandboxSharedSid;
    private const string ForgedSharedSid      = "S-1-5-21-4-5-6-1008";
    private const string AlternateSharedSid   = "S-1-5-21-7-8-9-1009";

    [Test]
    public void Refresh_RefusesMigrationWhenTheGenerationRecordIsMissing()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var oldSpec = Spec(cache.Root, GenerationSharedSid);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, oldSpec);
        var current = Spec(cache.Root, CurrentSharedSid);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(ContainerPath(home.Root));
        Assert.That(File.Exists(recordPath), Is.True, "composition must leave a trusted generation record");

        // 记录被移除后，磁盘上的旧代主体没有可证明来源：刷新必须拒绝迁移并保持 DACL 原样。
        File.Delete(recordPath);
        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, current, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Not.Empty, "a missing record must fail the refresh");
            var text = string.Join("; ", result.Problems);
            Assert.That(text, Does.Contain(recordPath));
            Assert.That(text, Does.Contain("does not exist"));
            Assert.That(text, Does.Contain(GenerationSharedSid), "the observed principals must be reported");
            Assert.That(AllowsSid(scratch.Directory, GenerationSharedSid), Is.True,
                        "an unprovable old generation must keep its on-disk DACL");
            Assert.That(File.Exists(recordPath), Is.False, "a refused refresh must not fabricate a record");
        });
    }

    [Test]
    public void TryRead_RejectsAGenerationThatWouldOverflow()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var oldSpec = Spec(cache.Root, GenerationSharedSid);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, oldSpec);
        var container = ContainerPath(home.Root);
        var record    = ReadRecord(container, home.Root);

        // 结构合法但代际已是 int.MaxValue：读取侧必须拒绝，避免下一次递增回绕成负代际。
        SandboxManagedScratchGenerationRecordStore.Write(container, record with { CurrentGeneration = int.MaxValue });
        var read = SandboxManagedScratchGenerationRecordStore.TryRead(
            container, SandboxManagedScratchGenerationRecordStore.NormalizeHome(home.Root), CaptureIdentity(container));

        Assert.Multiple(() =>
        {
            Assert.That(read.Status, Is.EqualTo(SandboxManagedScratchGenerationRecordStatus.Untrusted));
            Assert.That(read.Reason, Does.Contain("overflow"));
        });

        // 上限守卫让记录不可信，旧代因此不可证明：严格刷新必须失败关闭并保持旧代 DACL。
        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForProvisioning(
                home.Root, scratch.Directory, Spec(cache.Root, CurrentSharedSid)));

        Assert.Multiple(() =>
        {
            Assert.That(string.Join("; ", error.Problems), Does.Contain("untrusted"));
            Assert.That(AllowsSid(scratch.Directory, GenerationSharedSid), Is.True,
                        "an overflowing record must never authorize a rebuild");
        });
    }

    [Test]
    public void Refresh_SeedsAnEmptyHistoryRecordWhenOnlyTheRecordIsMissingAndTheContainerIsCurrent()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        // 先制造一次真实的代际切换：旧代写入记录历史，key 迁移到当前代。
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, cache.Root, Spec(cache.Root, GenerationSharedSid));
        var spec     = Spec(cache.Root, CurrentSharedSid);
        var migrated = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, spec, CancellationToken.None);
        Assert.That(migrated.Problems, Is.Empty, string.Join("; ", migrated.Problems));

        var container  = ContainerPath(home.Root);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);

        // 只删除记录、保留当前代容器与 key：刷新补写第 1 代、历史为空的记录，而不是继续报缺失。
        File.Delete(recordPath);
        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, spec, CancellationToken.None);

        var record = ReadRecord(container, home.Root);
        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Empty, string.Join("; ", result.Problems));
            Assert.That(record.CurrentGeneration, Is.EqualTo(1));
            Assert.That(record.CurrentSharedGroupSids, Is.EqualTo(new[] { CurrentSharedSid }));
            Assert.That(record.PreviousGenerations, Is.Empty,
                        "a re-seeded record must not inherit any migration capability");
            Assert.That(AllowsSid(scratch.Directory, GenerationSharedSid), Is.False,
                        "seeding an empty history never restores an old generation");
        });
    }

    [Test]
    public void Refresh_RefusesAForgedPrincipalSetEvenWithATrustedRecord()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var oldSpec = Spec(cache.Root, GenerationSharedSid);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, oldSpec);

        // 伪造一代模板：主体结构完全合法，但既不是当前代也不在任何历史代中。
        ApplyKeyAcl(scratch.Directory, Spec(cache.Root, ForgedSharedSid));
        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, Spec(cache.Root, CurrentSharedSid), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Not.Empty, "a forged principal set must fail the refresh");
            var text = string.Join("; ", result.Problems);
            Assert.That(text, Does.Contain(ForgedSharedSid));
            Assert.That(text, Does.Contain("match no previous"));
            Assert.That(AllowsSid(scratch.Directory, ForgedSharedSid), Is.True,
                        "the forged DACL must never be rewritten");
        });
    }

    [Test]
    public void Refresh_MigratesAKeyWhoseObservedPrincipalsMatchARecordedPreviousGeneration()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var oldSpec = Spec(cache.Root, GenerationSharedSid);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, oldSpec);
        var container = ContainerPath(home.Root);

        // 第一次刷新把当前代推进到 CurrentSharedSid 并把旧代写入历史。
        var migrated = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, Spec(cache.Root, CurrentSharedSid), CancellationToken.None);
        Assert.That(migrated.Problems, Is.Empty, string.Join("; ", migrated.Problems));

        // 再把 key 退回已记录的历史代：记录中的历史代主体允许再次迁移。
        ApplyKeyAcl(scratch.Directory, oldSpec);
        var refreshed = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, Spec(cache.Root, CurrentSharedSid), CancellationToken.None);

        var record = ReadRecord(container, home.Root);
        Assert.Multiple(() =>
        {
            Assert.That(refreshed.Problems, Is.Empty, string.Join("; ", refreshed.Problems));
            Assert.That(AllowsSid(scratch.Directory, GenerationSharedSid), Is.False,
                        "the recorded previous generation must be migrated away");
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(
                                          scratch.Directory, Spec(cache.Root, CurrentSharedSid)));
            Assert.That(record.CurrentGeneration, Is.EqualTo(2));
            Assert.That(record.CurrentSharedGroupSids, Is.EqualTo(new[] { CurrentSharedSid }));
            Assert.That(record.PreviousGenerations, Has.Length.EqualTo(1));
            Assert.That(record.PreviousGenerations[0].SharedGroupSids, Is.EqualTo(new[] { GenerationSharedSid }));
        });
    }

    [Test]
    public void Refresh_MigratesAnUppercaseNamedKeyWithTheCanonicalCapabilitySid()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, cache.Root, Spec(cache.Root, GenerationSharedSid));
        var canonicalKey   = Path.GetFileName(scratch.Directory);
        var uppercaseKey   = canonicalKey.ToUpperInvariant();
        var uppercasePath  = Path.Combine(Path.GetDirectoryName(scratch.Directory)!, uppercaseKey);
        Directory.Move(scratch.Directory, uppercasePath);
        var current = Spec(cache.Root, CurrentSharedSid);

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, current, CancellationToken.None);
        var record = ReadRecord(ContainerPath(home.Root), home.Root);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Empty, string.Join("; ", result.Problems));
            Assert.That(Directory.Exists(uppercasePath), Is.True, "the refresh must keep the on-disk directory name");
            Assert.That(AllowsSid(uppercasePath, GenerationSharedSid), Is.False,
                        "the uppercase-named key must still have its ACL migrated");
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(uppercasePath, current));
            Assert.That(record.CurrentSharedGroupSids, Is.EqualTo(new[] { CurrentSharedSid }));
            Assert.That(record.MigrationCompletedGeneration, Is.EqualTo(1),
                        "completion must describe the migrated canonical key exactly once");
        });
    }

    [Test]
    [NonParallelizable]
    public void Refresh_ReportsCaseAmbiguityWithoutCommittingMigrationCompletion()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Root, cache.Root, Spec(cache.Root, GenerationSharedSid));
        var uppercaseKey = Path.GetFileName(scratch.Directory).ToUpperInvariant();
        SandboxManagedNuGetScratchInitializer.RefreshKeyNamesTransformForTests =
            names => [.. names, uppercaseKey];
        try
        {
            var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
                home.Root, scratch.Directory, Spec(cache.Root, CurrentSharedSid), CancellationToken.None);
            var record = ReadRecord(ContainerPath(home.Root), home.Root);

            Assert.Multiple(() =>
            {
                Assert.That(result.Problems, Is.Not.Empty, "case variants must fail closed");
                Assert.That(string.Join("; ", result.Problems), Does.Contain("case variants"));
                Assert.That(AllowsSid(scratch.Directory, GenerationSharedSid), Is.True,
                            "an ambiguous key must never be rewritten");
                Assert.That(record.MigrationCompletedGeneration, Is.Null,
                            "an ambiguous enumeration must not commit global completion");
                Assert.That(result.CurrentKeyDirectory, Is.Null);
            });
        }
        finally
        {
            SandboxManagedNuGetScratchInitializer.RefreshKeyNamesTransformForTests = null;
        }
    }

    [Test]
    public void Layout_AcceptsUppercaseKeyNamesButDerivesTheCanonicalKeyAndSid()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var canonicalKey  = SandboxManagedNuGetScratchLayout.Key(cache.Root);
        var uppercaseKey  = canonicalKey.ToUpperInvariant();
        var container     = ContainerPath(home.Root);
        var keyDirectory  = Path.Combine(container, uppercaseKey);

        var parsed = SandboxManagedNuGetScratchLayout.RequireKeyDirectory(keyDirectory);

        Assert.Multiple(() =>
        {
            Assert.That(parsed.Key, Is.EqualTo(canonicalKey));
            Assert.That(parsed.CapabilitySid.Value,
                        Is.EqualTo(SandboxManagedNuGetScratchLayout.CapabilitySid(canonicalKey).Value));
            Assert.That(SandboxManagedNuGetScratchLayout.ContainerDirectoryForKeyDirectory(keyDirectory),
                        Is.EqualTo(container));
            Assert.That(SandboxManagedNuGetScratchLayout.IsKey(uppercaseKey), Is.False,
                        "the canonical lowercase spelling remains the only canonical key");
        });
    }

    [Test]
    public void Refresh_RefusesATrustedRecordBoundToADifferentContainerIdentity()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var oldSpec = Spec(cache.Root, GenerationSharedSid);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, oldSpec);
        var container = ContainerPath(home.Root);

        // 记录仍可解析，但容器身份被改成另一个目录：旧代证明必须失败。
        // 正式 writer 会在写入前拒绝错误身份，这里原位截断改写以保留文件 owner 与受保护 DACL。
        var record = ReadRecord(container, home.Root);
        OverwriteRecordInPlace(container, record with { ContainerFileIdHigh = record.ContainerFileIdHigh + 1 });

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, Spec(cache.Root, CurrentSharedSid), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Not.Empty);
            Assert.That(string.Join("; ", result.Problems), Does.Contain("different container identity"));
            Assert.That(AllowsSid(scratch.Directory, GenerationSharedSid), Is.True,
                        "an identity-mismatched record must never authorize a rebuild");
        });
    }

    [Test]
    public void Execution_RejectsDifferentRecordedContainerEvenWithCurrentAcl()
    {
        using var home = new TestTempDir();
        using var cache = new TestTempDir();
        var spec = Spec(cache.Root, CurrentSharedSid);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, spec);
        var container = ContainerPath(home.Root);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);
        var record = ReadRecord(container, home.Root);
        OverwriteRecordInPlace(container, record with { ContainerFileIdHigh = record.ContainerFileIdHigh + 1 });
        var recordBytes = File.ReadAllBytes(recordPath);
        var acl = SandboxRuntimeTempSlotTestSupport.ReadAccess(scratch.Directory)
                                               .GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        var error = Assert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForExecution(scratch.Directory, spec, [spec.CapabilitySid]));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("different container identity"));
            Assert.That(File.ReadAllBytes(recordPath), Is.EqualTo(recordBytes));
            Assert.That(SandboxRuntimeTempSlotTestSupport.ReadAccess(scratch.Directory)
                                                        .GetSecurityDescriptorSddlForm(AccessControlSections.Access),
                        Is.EqualTo(acl));
        });
    }

    [Test]
    public void Refresh_CompletesTheHostOnlySkeleton()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var skeleton = Spec(cache.Root);
        var scratch  = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, skeleton);
        var container = ContainerPath(home.Root);

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, Spec(cache.Root, CurrentSharedSid), CancellationToken.None);

        var record = ReadRecord(container, home.Root);
        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Empty, string.Join("; ", result.Problems));
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(
                                          scratch.Directory, Spec(cache.Root, CurrentSharedSid)));
            Assert.That(record.CurrentGeneration, Is.EqualTo(2));
            Assert.That(record.CurrentSharedGroupSids, Is.EqualTo(new[] { CurrentSharedSid }));
            // 宿主骨架代同样进入历史，供后续诊断区分"从骨架升级"与"组代际切换"。
            Assert.That(record.PreviousGenerations, Has.Length.EqualTo(1));
            Assert.That(record.PreviousGenerations[0].SharedGroupSids, Is.Empty);
        });
    }

    [Test]
    public void Refresh_LeavesTheCurrentGenerationUntouchedAndKeepsTheRecordBytes()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var spec    = Spec(cache.Root, CurrentSharedSid);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, spec);
        var container  = ContainerPath(home.Root);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);
        var before     = File.ReadAllBytes(recordPath);

        var result = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, spec, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Problems, Is.Empty, string.Join("; ", result.Problems));
            Assert.That(Directory.GetFiles(container, "*.tmp"), Is.Empty,
                        "an unchanged record must not be rewritten through a temporary file");
            Assert.That(File.ReadAllBytes(recordPath), Is.EqualTo(before),
                        "the current generation is not a migration and must keep the record bytes");
        });
    }

    [Test]
    public void Refresh_ReportsCorruptAndUnknownSchemaRecordsWithoutTouchingTheDacl()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var oldSpec = Spec(cache.Root, GenerationSharedSid);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, oldSpec);
        var container  = ContainerPath(home.Root);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);

        // 1) 损坏 JSON：记录不可信，旧代不得迁移。
        File.WriteAllText(recordPath, "{ not json");
        var corrupt = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, Spec(cache.Root, CurrentSharedSid), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(corrupt.Problems, Is.Not.Empty);
            Assert.That(string.Join("; ", corrupt.Problems), Does.Contain("not valid JSON"));
            Assert.That(AllowsSid(scratch.Directory, GenerationSharedSid), Is.True);
        });

        // 2) 未知 schema 版本：同样按不可信处理，绝不按未来格式猜测历史。
        var seed = SandboxManagedScratchGenerationRecordStore.BuildNext(
            null, SandboxManagedScratchGenerationRecordStore.NormalizeHome(home.Root),
            CaptureIdentity(container), []);
        File.WriteAllText(recordPath, System.Text.Json.JsonSerializer.Serialize(
                                          seed with { SchemaVersion = 2 },
                                          WindowsSandboxJsonContext.Default.SandboxManagedScratchGenerationRecord));
        var unknownSchema = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
            home.Root, scratch.Directory, Spec(cache.Root, CurrentSharedSid), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(unknownSchema.Problems, Is.Not.Empty);
            Assert.That(string.Join("; ", unknownSchema.Problems), Does.Contain("unknown generation record schema"));
            Assert.That(AllowsSid(scratch.Directory, GenerationSharedSid), Is.True);
        });
    }

    [Test]
    public void Record_IsAtomicallyWrittenUnderTheContainerAndSkippedWhenUnchanged()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var spec    = Spec(cache.Root, CurrentSharedSid);
        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, spec);
        var container  = ContainerPath(home.Root);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);
        var identity   = CaptureIdentity(container);
        using var containerHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
            container,
            SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.FileListDirectory | SandboxRuntimeTempSlotNative.FileTraverse |
            SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, "generation-record persistence test container");
        var recordSecurity = SandboxManagedScratchGenerationRecordStore.BuildRecordSecurity(spec.ToContainerSpec());
        var normalizedHome = SandboxManagedScratchGenerationRecordStore.NormalizeHome(home.Root);
        var record = ReadRecord(container, home.Root);

        // 记录名不是 key 形态，刷新枚举不会把它当 key 目录；写入不留下临时文件。
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(recordPath), Is.True);
            Assert.That(SandboxManagedNuGetScratchLayout.IsKey(SandboxManagedScratchGenerationRecordStore.RecordFileName),
                        Is.False);
            Assert.That(Directory.GetFiles(container, "*.tmp"), Is.Empty);
            Assert.That(record.SchemaVersion, Is.EqualTo(SandboxManagedScratchGenerationRecord.CurrentSchemaVersion));
            Assert.That(record.HomePath,
                        Is.EqualTo(SandboxManagedScratchGenerationRecordStore.NormalizeHome(home.Root)).IgnoreCase,
                        "the record binds the canonical home path");
            Assert.That(record.ContainerVolumeSerialNumber, Is.EqualTo(identity.VolumeSerialNumber));
            Assert.That(record.ContainerFileIdHigh, Is.EqualTo((ulong)(identity.FileId >> 64)));
            Assert.That(record.ContainerFileIdLow, Is.EqualTo((ulong)identity.FileId));
        });

        var before = File.ReadAllBytes(recordPath);
        var unchangedWrite = SandboxManagedScratchGenerationRecordStore.WriteIfChanged(
            containerHandle, container, normalizedHome, identity, record, recordSecurity);
        Assert.That(File.ReadAllBytes(recordPath), Is.EqualTo(before),
                    "unchanged generation state must not rewrite the record");
        Assert.That(unchangedWrite, Is.False,
                    "an unchanged trusted record must report that no persistence was performed");

        var next = SandboxManagedScratchGenerationRecordStore.BuildNext(
            record, record.HomePath, identity, [new SecurityIdentifier(ForgedSharedSid)]);
        var changedWrite = SandboxManagedScratchGenerationRecordStore.WriteIfChanged(
            containerHandle, container, normalizedHome, identity, next, recordSecurity);
        var reread = ReadRecord(container, home.Root);
        Assert.Multiple(() =>
        {
            Assert.That(changedWrite, Is.True,
                        "a changed record must report successful persistence");
            Assert.That(reread.CurrentGeneration, Is.EqualTo(record.CurrentGeneration + 1));
            Assert.That(reread.CurrentSharedGroupSids, Is.EqualTo(new[] { ForgedSharedSid }));
            Assert.That(Directory.GetFiles(container, "*.tmp"), Is.Empty,
                        "atomic replacement must not leave temporary files");
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateContainerDirectory(
                                          container, spec.ToContainerSpec()));
        });
    }

    [Test]
    public void TryRead_AcceptsOnlyTheValidatedInheritedLegacyAclAndUpgradesUnchangedRecord()
    {
        using var home  = new TestTempDir();
        using var cache = new TestTempDir();
        var spec       = Spec(cache.Root, CurrentSharedSid);
        var scratch    = SandboxManagedNuGetScratchInitializer.EnsureForComposition(home.Root, cache.Root, spec);
        var container  = ContainerPath(home.Root);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);
        var record     = ReadRecord(container, home.Root);
        var tempPath   = recordPath + ".legacy.tmp";

        var tempName = Path.GetFileName(tempPath);

        using var containerHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
            container,
            SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, "legacy generation-record container");
        var identity          = SandboxRuntimeTempSlotIdentity.Capture(containerHandle, container);
        var containerSecurity = SandboxRuntimeTempSlotNative.ReadSecurity(containerHandle, container);
        var recordSecurity    = SandboxManagedScratchGenerationRecordStore.BuildRecordSecurity(
            spec.ToContainerSpec(), containerSecurity);

        // 复现旧版 File.WriteAllText + 同目录改名：新文件继承容器 ACL，JSON 与可信记录保持一致。
        System.IO.File.WriteAllText(tempPath, System.Text.Json.JsonSerializer.Serialize(
            record, WindowsSandboxJsonContext.Default.SandboxManagedScratchGenerationRecord));
        using (var tempHandle = SandboxRuntimeTempSlotNative.OpenChildRegularFile(
            containerHandle, tempName,
            SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.WriteOwner |
            SandboxRuntimeTempSlotNative.FileReadAttributes | SandboxRuntimeTempSlotNative.Synchronize,
            out var tempOpenError, SandboxRuntimeTempSlotNative.FileShareReadWrite))
        {
            Assert.That(tempHandle, Is.Not.Null,
                        $"Failed to open legacy temporary record (Win32 error {tempOpenError}).");
            var beforeSecurity = SandboxRuntimeTempSlotNative.ReadSecurity(tempHandle!, tempPath);
            TestContext.Out.WriteLine(
                $"legacy temp original owner={beforeSecurity.Owner.Value}, aceCount={beforeSecurity.Aces.Count}");

            // 高权限进程下新建文件默认归属 Administrators；固定为宿主 owner 并确认继承 DACL 字节保持一致。
            Assert.That(SandboxRuntimeTempSlotNative.SetOwner(tempHandle!, recordSecurity.Owner), Is.Zero);
            var afterSecurity = SandboxRuntimeTempSlotNative.ReadSecurity(tempHandle!, tempPath);
            Assert.Multiple(() =>
            {
                Assert.That(afterSecurity.Owner.Value,
                            Is.EqualTo(recordSecurity.Owner.Value).IgnoreCase);
                Assert.That(afterSecurity.DaclPresent, Is.EqualTo(beforeSecurity.DaclPresent));
                Assert.That(afterSecurity.DaclProtected, Is.EqualTo(beforeSecurity.DaclProtected));
                Assert.That(afterSecurity.Aces, Is.EqualTo(beforeSecurity.Aces));
            });
        }

        File.Move(tempPath, recordPath, overwrite: true);
        var legacy = SandboxManagedScratchGenerationRecordStore.TryRead(
            containerHandle, container,
            SandboxManagedScratchGenerationRecordStore.NormalizeHome(home.Root), identity, recordSecurity);

        Assert.Multiple(() =>
        {
            Assert.That(legacy.Status, Is.EqualTo(SandboxManagedScratchGenerationRecordStatus.Valid), legacy.Reason);
            Assert.That(legacy.Record?.CurrentGeneration, Is.EqualTo(record.CurrentGeneration));
            Assert.That(legacy.Record?.CurrentSharedGroupSids, Is.EqualTo(record.CurrentSharedGroupSids));
            Assert.That(legacy.RequiresUpgrade, Is.True);
        });

        SandboxManagedScratchGenerationRecordStore.WriteIfChanged(
            containerHandle, container,
            SandboxManagedScratchGenerationRecordStore.NormalizeHome(home.Root), identity,
            record, recordSecurity);
        var upgraded = SandboxManagedScratchGenerationRecordStore.TryRead(
            containerHandle, container,
            SandboxManagedScratchGenerationRecordStore.NormalizeHome(home.Root), identity, recordSecurity);

        Assert.Multiple(() =>
        {
            Assert.That(upgraded.Status, Is.EqualTo(SandboxManagedScratchGenerationRecordStatus.Valid), upgraded.Reason);
            Assert.That(upgraded.RequiresUpgrade, Is.False);
            Assert.That(upgraded.Record?.CurrentGeneration, Is.EqualTo(record.CurrentGeneration));
            Assert.That(upgraded.Record?.CurrentSharedGroupSids, Is.EqualTo(record.CurrentSharedGroupSids));
            Assert.That(Directory.GetFiles(container, "*.tmp"), Is.Empty);
        });
    }

    [Test]
    public void ProvePreviousGeneration_AcceptsAnOverlappingHistoricalSetFromASingleToDualGroupUpgrade()
    {
        var home     = SandboxManagedScratchGenerationRecordStore.NormalizeCanonicalHome(@"C:\memory\home");
        var identity = MemoryIdentity();
        var oldSid   = new SecurityIdentifier(GenerationSharedSid);

        var singleGroupGeneration = SandboxManagedScratchGenerationRecordStore.BuildNext(
            null, home, identity, [oldSid]);
        var dualGroupGeneration = SandboxManagedScratchGenerationRecordStore.BuildNext(
            singleGroupGeneration, home, identity, [oldSid, new SecurityIdentifier(CurrentSharedSid)]);

        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            dualGroupGeneration, home, identity).Status,
                        Is.EqualTo(SandboxManagedScratchGenerationRecordStatus.Valid));
            Assert.That(dualGroupGeneration.CurrentGeneration, Is.EqualTo(2));
            Assert.That(dualGroupGeneration.PreviousGenerations[0].SharedGroupSids,
                        Is.EqualTo(new[] { GenerationSharedSid }));
            // v5 单组历史代只含普通组，当前双组仍保留该 SID；全量历史匹配必须先于交集拒绝。
            Assert.That(SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(
                            dualGroupGeneration, [GenerationSharedSid]),
                        Is.EqualTo(SandboxManagedScratchGenerationProof.Proven));
        });
    }

    [Test]
    public void ProvePreviousGeneration_StillRejectsMixedPartialUnknownAndCurrentOnlySets()
    {
        var home     = SandboxManagedScratchGenerationRecordStore.NormalizeCanonicalHome(@"C:\memory\home");
        var identity = MemoryIdentity();
        var recorded = SandboxManagedScratchGenerationRecordStore.BuildNext(
            null, home, identity,
            [new SecurityIdentifier(GenerationSharedSid), new SecurityIdentifier(AlternateSharedSid)]);
        var next = SandboxManagedScratchGenerationRecordStore.BuildNext(
            recorded, home, identity, [new SecurityIdentifier(CurrentSharedSid)]);

        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(
                            next, [GenerationSharedSid]),
                        Is.EqualTo(SandboxManagedScratchGenerationProof.NoRecordedGeneration),
                        "a partial history set is not proof");
            Assert.That(SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(
                            next, [GenerationSharedSid, ForgedSharedSid]),
                        Is.EqualTo(SandboxManagedScratchGenerationProof.NoRecordedGeneration),
                        "a mixed history and unknown set is not proof");
            Assert.That(SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(
                            next, [ForgedSharedSid]),
                        Is.EqualTo(SandboxManagedScratchGenerationProof.NoRecordedGeneration),
                        "an unknown principal is not proof");
            Assert.That(SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(
                            next, [GenerationSharedSid, CurrentSharedSid]),
                        Is.EqualTo(SandboxManagedScratchGenerationProof.OverlapsCurrentGeneration),
                        "a set mixing history with the current generation keeps the overlap verdict");
            Assert.That(SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(
                            recorded, [GenerationSharedSid]),
                        Is.EqualTo(SandboxManagedScratchGenerationProof.OverlapsCurrentGeneration),
                        "a current-generation SID with no history is never proven");
            Assert.That(SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(next, []),
                        Is.EqualTo(SandboxManagedScratchGenerationProof.EmptyObserved));
        });
    }

    [Test]
    public void BuildNext_AllowsTheLastLegalAdvanceThenRefusesAnotherSwitch()
    {
        var home     = SandboxManagedScratchGenerationRecordStore.NormalizeCanonicalHome(@"C:\memory\home");
        var identity = MemoryIdentity();
        var maximum  = SandboxManagedScratchGenerationRecord.MaximumCurrentGeneration;
        var penultimate = SandboxManagedScratchGenerationRecordStore.BuildNext(
                              null, home, identity, [new SecurityIdentifier(GenerationSharedSid)]) with
        {
            CurrentGeneration = maximum - 1
        };

        var last = SandboxManagedScratchGenerationRecordStore.BuildNext(
            penultimate, home, identity, [new SecurityIdentifier(CurrentSharedSid)]);
        Assert.Multiple(() =>
        {
            Assert.That(last.CurrentGeneration, Is.EqualTo(maximum));
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            last, home, identity).Status,
                        Is.EqualTo(SandboxManagedScratchGenerationRecordStatus.Valid),
                        "the last legal generation stays readable");
        });

        var sameSet = SandboxManagedScratchGenerationRecordStore.BuildNext(
            last, home, identity, [new SecurityIdentifier(CurrentSharedSid)]);
        Assert.That(sameSet.CurrentGeneration, Is.EqualTo(maximum), "an unchanged set never increments");

        Assert.Throws<InvalidOperationException>(() =>
            SandboxManagedScratchGenerationRecordStore.BuildNext(
                last, home, identity, [new SecurityIdentifier(GenerationSharedSid)]));
        var accepted = SandboxManagedScratchGenerationRecordStore.TryBuildNext(
            last, home, identity, [new SecurityIdentifier(GenerationSharedSid)], out var rejected, out var reason);
        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.False);
            Assert.That(rejected, Is.Null);
            Assert.That(reason, Does.Contain("maximum legal generation"));
        });
    }

    [Test]
    public void BuildNext_RecordsIntentAndMarkMigrationCompletedSeparately()
    {
        var home     = SandboxManagedScratchGenerationRecordStore.NormalizeCanonicalHome(@"C:\memory\home");
        var identity = MemoryIdentity();
        var first = SandboxManagedScratchGenerationRecordStore.BuildNext(
            null, home, identity, [new SecurityIdentifier(GenerationSharedSid)]);
        var second = SandboxManagedScratchGenerationRecordStore.BuildNext(
            first, home, identity, [new SecurityIdentifier(CurrentSharedSid)]);

        Assert.Multiple(() =>
        {
            Assert.That(second.SchemaVersion,
                        Is.EqualTo(SandboxManagedScratchGenerationRecord.CurrentSchemaVersion));
            Assert.That(second.MigrationIntentGeneration, Is.EqualTo(1));
            Assert.That(second.MigrationIntentSharedGroupSids, Is.EqualTo(new[] { GenerationSharedSid }));
            Assert.That(second.MigrationCompletedGeneration, Is.Null);
            Assert.That(second.MigrationCompletedSharedGroupSids, Is.Null);
        });

        var completed = SandboxManagedScratchGenerationRecordStore.MarkMigrationCompleted(
            second, 1, [GenerationSharedSid]);
        Assert.Multiple(() =>
        {
            Assert.That(completed.MigrationIntentGeneration, Is.EqualTo(1), "intent stays for forensics");
            Assert.That(completed.MigrationCompletedGeneration, Is.EqualTo(1));
            Assert.That(completed.MigrationCompletedSharedGroupSids, Is.EqualTo(new[] { GenerationSharedSid }));
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            completed, home, identity).Status,
                        Is.EqualTo(SandboxManagedScratchGenerationRecordStatus.Valid));
        });
        Assert.Throws<ArgumentException>(() =>
            SandboxManagedScratchGenerationRecordStore.MarkMigrationCompleted(
                second, 99, [ForgedSharedSid]));
    }

    [Test]
    public void ValidateTrustedRecord_RejectsCorruptIdentityGenerationSidAndMarkerEvidence()
    {
        var home     = SandboxManagedScratchGenerationRecordStore.NormalizeCanonicalHome(@"C:\memory\home");
        var identity = MemoryIdentity();
        var record = SandboxManagedScratchGenerationRecordStore.BuildNext(
            null, home, identity, [new SecurityIdentifier(GenerationSharedSid)]);

        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            record, home, identity).Status,
                        Is.EqualTo(SandboxManagedScratchGenerationRecordStatus.Valid));
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            record with { SchemaVersion = 2 }, home, identity).Reason,
                        Does.Contain("unknown generation record schema"));
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            record with { CurrentGeneration = int.MaxValue }, home, identity).Reason,
                        Does.Contain("overflow"));
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            record with { CurrentGeneration = 0 }, home, identity).Reason,
                        Does.Contain("invalid current generation"));
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            record with { HomePath = @"C:\memory\other" }, home, identity).Reason,
                        Does.Contain("bound to home"));
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            record, home, identity with { VolumeSerialNumber = identity.VolumeSerialNumber + 1 }).Reason,
                        Does.Contain("different container identity"));
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            record with { CurrentSharedGroupSids = ["S-1-1-0"] }, home, identity).Reason,
                        Does.Contain("broad or special principal"));
            Assert.That(SandboxManagedScratchGenerationRecordStore.ValidateTrustedRecord(
                            record with
                            {
                                MigrationIntentGeneration      = 99,
                                MigrationIntentSharedGroupSids = [GenerationSharedSid]
                            }, home, identity).Reason,
                        Does.Contain("not a previous generation"));
        });
    }

    // ---- 工具 ----

    private static SandboxManagedNuGetScratchAclSpec Spec(string cacheRoot, params string[] sharedSids) =>
        SandboxManagedNuGetScratchAclSpec.Create(
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            sharedSids.Select(sid => new SecurityIdentifier(sid)).ToArray(),
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)],
            SandboxManagedNuGetScratchLayout.CapabilitySid(SandboxManagedNuGetScratchLayout.Key(cacheRoot)));

    private static string ContainerPath(string sandboxHome) =>
        SandboxManagedNuGetScratchLayout.ContainerDirectory(sandboxHome);

    private static SandboxRuntimeTempSlotIdentity MemoryIdentity() =>
        new(@"C:\memory\container", 0x1234UL, new UInt128(0x5678UL, 0x9ABCUL));

    private static void ApplyKeyAcl(string keyDirectory, SandboxManagedNuGetScratchAclSpec spec)
    {
        using var handle = SandboxRuntimeTempSlotNative.OpenDirectory(
            keyDirectory,
            SandboxRuntimeTempSlotNative.ReadControl        | SandboxRuntimeTempSlotNative.WriteDac           |
            SandboxRuntimeTempSlotNative.WriteOwner         | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.FileTraverse       | SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, "test managed NuGet scratch key directory");
        SandboxManagedNuGetScratchAcl.ApplyKeyHandle(handle, keyDirectory, spec);
    }

    private static SandboxRuntimeTempSlotIdentity CaptureIdentity(string containerPath)
    {
        using var handle = SandboxRuntimeTempSlotNative.OpenDirectory(
            containerPath,
            SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, "test managed NuGet scratch container",
            openReparsePoint: false);
        return SandboxRuntimeTempSlotIdentity.Capture(handle, containerPath);
    }

    private static SandboxManagedScratchGenerationRecord ReadRecord(string containerPath, string sandboxHome)
    {
        var result = SandboxManagedScratchGenerationRecordStore.TryRead(
            containerPath, SandboxManagedScratchGenerationRecordStore.NormalizeHome(sandboxHome),
            CaptureIdentity(containerPath));
        Assert.That(result.Status, Is.EqualTo(SandboxManagedScratchGenerationRecordStatus.Valid), result.Reason);
        return result.Record!;
    }

    private static void OverwriteRecordInPlace(
        string container, SandboxManagedScratchGenerationRecord record)
    {
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            System.Text.Json.JsonSerializer.Serialize(
                record, WindowsSandboxJsonContext.Default.SandboxManagedScratchGenerationRecord));
        using var stream = new FileStream(recordPath, FileMode.Truncate, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
    }

    private static bool AllowsSid(string directory, string sid) =>
        SandboxRuntimeTempSlotTestSupport.ReadAccess(directory)
                                           .GetAccessRules(true, false, typeof(SecurityIdentifier))
                                           .Cast<FileSystemAccessRule>()
                                           .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                                                        rule.IdentityReference.Value == sid);
}
