using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         离线验证 v5→v7 同 home 升级：仅带普通组 DACL 的既有容器目录先按 legacy 单组契约校验、再迁移到当前双组
///         契约并重新校验；未知 DACL 明确 fail-closed 且不被静默修复；复用既有 Initializing 槽位时同样迁移并保留
///         128 位目录身份与已持久化 capability SID；Retained 槽位与仍持锁的活动槽位不被迁移。
///     </para>
///     <para>
///         Offline validation of the v5-to-v7 same-home upgrade: existing container directories carrying only the
///         ordinary group DACL are first validated against the legacy single-group contract, then migrated to the
///         current two-group contract and re-validated; an unknown DACL fails closed and is never silently repaired;
///         reusing an existing Initializing slot migrates it while preserving both 128-bit identities and the
///         persisted capability SID; retained slots and actively leased slots are never migrated.
///     </para>
/// </summary>
[TestFixture]
[SupportedOSPlatform("windows")]
public class SandboxRuntimeTempSlotGenerationUpgradeTests
{
    private static readonly TimeSpan AcquireTimeout = TimeSpan.FromSeconds(20);

    private static readonly string[] ContainerChildren =
    [
        SandboxRuntimeTempSlotLayout.SlotsDirectoryName, SandboxRuntimeTempSlotLayout.MetadataDirectoryName
    ];

    [Test]
    public void EnsureContainerDirectories_UpgradesALegacySingleGroupContainerToTheCurrentSpec()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home   = new TestTempDir();
        var       legacy = LegacyContainerSpec();
        var       current = CurrentContainerSpec();

        SandboxRuntimeTempSlotInitializer.EnsureContainerDirectories(home.Root, legacy, ContainerChildren);

        var container = SandboxRuntimeTempSlotLayout.ContainerDirectory(home.Root);
        Assert.That(() => SandboxRuntimeTempSlotContract.ValidateContainerDirectory(container, current),
                    Throws.TypeOf<SandboxRuntimeTempSlotException>(),
                    "the legacy single-group container must not satisfy the current two-group contract");

        SandboxRuntimeTempSlotInitializer.EnsureContainerDirectories(home.Root, current, ContainerChildren, legacy);

        string[] directories =
        [
            container,
            SandboxRuntimeTempSlotLayout.SlotsDirectory(home.Root),
            SandboxRuntimeTempSlotLayout.MetadataDirectory(home.Root)
        ];
        foreach (var directory in directories)
        {
            Assert.That(() => SandboxRuntimeTempSlotContract.ValidateContainerDirectory(directory, current),
                        Throws.Nothing,
                        $"'{directory}' must satisfy the current two-group contract after the upgrade");
            Assert.That(() => SandboxRuntimeTempSlotContract.ValidateContainerDirectory(directory, legacy),
                        Throws.TypeOf<SandboxRuntimeTempSlotException>(),
                        $"'{directory}' must no longer satisfy the legacy single-group contract after the upgrade");
        }
    }

    [Test]
    public void EnsureContainerDirectories_FailsClosedOnAnUnknownDaclWithoutRepairingIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home   = new TestTempDir();
        var       legacy = LegacyContainerSpec();
        var       current = CurrentContainerSpec();
        SandboxRuntimeTempSlotInitializer.EnsureContainerDirectories(home.Root, legacy, ContainerChildren);

        // 篡改：加入一条 legacy 与当前契约都不允许的 Everyone allow ACE，构成未知 DACL。
        var container = SandboxRuntimeTempSlotLayout.ContainerDirectory(home.Root);
        var everyone  = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        SandboxRuntimeTempSlotTestSupport.Tamper(container, security =>
            security.AddAccessRule(SandboxRuntimeTempSlotTestSupport.AllowRule(everyone.Value, FileSystemRights.Read)));

        Assert.Throws<SandboxRuntimeTempSlotException>(
            () => SandboxRuntimeTempSlotInitializer.EnsureContainerDirectories(
                home.Root, current, ContainerChildren, legacy));

        var rules = SandboxRuntimeTempSlotTestSupport.ReadAccess(container)
                                                     .GetAccessRules(true, true, typeof(SecurityIdentifier))
                                                     .Cast<FileSystemAccessRule>();
        Assert.That(rules.Any(rule => rule.IdentityReference.Value == everyone.Value), Is.True,
                    "an unknown DACL must never be silently repaired");
    }

    [Test]
    public async Task Acquire_UpgradesAndReusesAnInitializingLegacySlotKeepingItsCapabilitySid()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home        = new TestTempDir();
        var       capability  = SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid;
        var       legacySpec  = LegacySlotSpec(capability);
        var       currentSpec = CurrentSlotSpec(capability);

        var existing = SandboxRuntimeTempSlotInitializer.Initialize(home.Root, 0, legacySpec);
        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(
                0, SandboxRuntimeTempSlotState.Initializing, capability, existing.Identity,
                existing.WritableIdentity));

        // 前提锁定：该 legacy 槽位确实不满足当前双组契约，因此复用时必须迁移。
        Assert.That(() => SandboxRuntimeTempSlotContract.ValidateSlot(existing with { AclSpec = currentSpec }, []),
                    Throws.TypeOf<SandboxRuntimeTempSlotException>());

        var pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 1);
        await using var lease = await pool.AcquireAsync(CurrentPrincipals(), AcquireTimeout, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lease.SlotIndex, Is.Zero, "an Initializing legacy slot must be reused after the upgrade");
            Assert.That(lease.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
            Assert.That(lease.CapabilitySid.Value, Is.EqualTo(capability),
                        "the persisted capability SID must survive the upgrade");
            Assert.That(lease.Slot.Identity.Matches(existing.Identity), Is.True,
                        "the 128-bit slot root identity must survive the upgrade");
            Assert.That(lease.Slot.WritableIdentity.Matches(existing.WritableIdentity), Is.True,
                        "the 128-bit writable directory identity must survive the upgrade");
            Assert.That(() => SandboxRuntimeTempSlotContract.ValidateSlot(lease.Slot, []), Throws.Nothing,
                        "the upgraded slot must satisfy the current two-group contract");
            Assert.That(
                () => SandboxRuntimeTempSlotContract.ValidateSlot(lease.Slot with { AclSpec = legacySpec }, []),
                Throws.TypeOf<SandboxRuntimeTempSlotException>(),
                "the upgraded slot must no longer satisfy the legacy single-group contract");
        });

        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        Assert.That(record.Record!.CapabilitySid, Is.EqualTo(capability));
    }

    [Test]
    public async Task Upgrade_LeavesRetainedSlotsUntouchedAndIsolated()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home        = new TestTempDir();
        var       capability  = SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid;
        var       legacySpec  = LegacySlotSpec(capability);
        var       currentSpec = CurrentSlotSpec(capability);

        var retainedSlot = SandboxRuntimeTempSlotInitializer.Initialize(home.Root, 0, legacySpec);
        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(
                0, SandboxRuntimeTempSlotState.Retained, capability, retainedSlot.Identity,
                retainedSlot.WritableIdentity, retainedReason : "synthetic missing exit evidence"));

        var pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        await using var lease = await pool.AcquireAsync(CurrentPrincipals(), AcquireTimeout, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lease.SlotIndex, Is.EqualTo(1), "a retained slot is never reused or migrated");
            Assert.That(Directory.Exists(retainedSlot.Directory), Is.True,
                        "a retained slot directory stays untouched");
            Assert.That(
                () => SandboxRuntimeTempSlotContract.ValidateSlot(retainedSlot with { AclSpec = legacySpec }, []),
                Throws.Nothing, "the retained slot keeps its legacy single-group isolation");
            Assert.That(
                () => SandboxRuntimeTempSlotContract.ValidateSlot(retainedSlot with { AclSpec = currentSpec }, []),
                Throws.TypeOf<SandboxRuntimeTempSlotException>(), "the retained slot must not be upgraded");
        });

        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
    }

    [Test]
    public async Task Upgrade_DoesNotMigrateAnActivelyLeasedSlot()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home        = new TestTempDir();
        var       capability  = SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid;
        var       legacySpec  = LegacySlotSpec(capability);
        var       currentSpec = CurrentSlotSpec(capability);

        var leasedSlot = SandboxRuntimeTempSlotInitializer.Initialize(home.Root, 0, legacySpec);
        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);

        // 另一个进程仍持有该槽位锁并落 Running 记录：其 DACL 不得被迁移，状态保持 Running。
        using var heldLock = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 0, out var lockError);
        Assert.That(heldLock, Is.Not.Null, $"the test must hold the active slot lock (Win32 error {lockError})");
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(
                0, SandboxRuntimeTempSlotState.Running, capability, leasedSlot.Identity,
                leasedSlot.WritableIdentity));

        var pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        await using var lease = await pool.AcquireAsync(CurrentPrincipals(), AcquireTimeout, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lease.SlotIndex, Is.EqualTo(1), "an actively leased slot stays in use, never migrated");
            Assert.That(
                () => SandboxRuntimeTempSlotContract.ValidateSlot(leasedSlot with { AclSpec = currentSpec }, []),
                Throws.TypeOf<SandboxRuntimeTempSlotException>(), "the active slot must not be migrated");
        });

        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running), "an active lease keeps Running");
    }

    [Test]
    public async Task Acquire_RetainsALegacySlotWithATamperedWritableDirectoryWithoutRewritingAnyDacl()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home        = new TestTempDir();
        var       capability  = SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid;
        var       legacySpec  = LegacySlotSpec(capability);
        var       currentSpec = CurrentSlotSpec(capability);

        var existing = SandboxRuntimeTempSlotInitializer.Initialize(home.Root, 0, legacySpec);
        AddEveryoneReadAce(existing.WritableDirectory);
        var rootBeforeAcquire = SnapshotDacl(existing.Directory);
        var workBeforeAcquire = SnapshotDacl(existing.WritableDirectory);

        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(
                0, SandboxRuntimeTempSlotState.Initializing, capability, existing.Identity,
                existing.WritableIdentity));

        var pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        await using var lease = await pool.AcquireAsync(CurrentPrincipals(), AcquireTimeout, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lease.SlotIndex, Is.EqualTo(1),
                        "a legacy slot with a tampered writable directory must be retained, not migrated");
            Assert.That(SnapshotDacl(existing.Directory), Is.EqualTo(rootBeforeAcquire),
                        "the slot root DACL must stay byte-for-byte identical when the writable directory is not proven legacy");
            Assert.That(SnapshotDacl(existing.WritableDirectory), Is.EqualTo(workBeforeAcquire),
                        "the tampered writable directory DACL must never be rewritten");
            Assert.That(() => SandboxRuntimeTempSlotContract.ValidateContainerDirectory(
                                  existing.Directory, legacySpec.ToContainerSpec()),
                        Throws.Nothing, "the untouched slot root must still satisfy the legacy container contract");
            Assert.That(() => SandboxRuntimeTempSlotContract.ValidateWritableDirectory(
                                  existing.WritableDirectory, existing.WritableIdentity, currentSpec, []),
                        Throws.TypeOf<SandboxRuntimeTempSlotException>(),
                        "the tampered writable directory must still fail the current contract");
            Assert.That(() => SandboxRuntimeTempSlotContract.ValidateSlot(
                                  existing with { AclSpec = legacySpec }, []),
                        Throws.TypeOf<SandboxRuntimeTempSlotException>(),
                        "the tampered writable directory must also fail the legacy contract, blocking the migration");
        });

        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
    }

    [Test]
    public async Task Acquire_RetainsALegacySlotWithATamperedRootWithoutRewritingAnyDacl()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home        = new TestTempDir();
        var       capability  = SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid;
        var       legacySpec  = LegacySlotSpec(capability);
        var       currentSpec = CurrentSlotSpec(capability);

        var existing = SandboxRuntimeTempSlotInitializer.Initialize(home.Root, 0, legacySpec);
        AddEveryoneReadAce(existing.Directory);
        var rootBeforeAcquire = SnapshotDacl(existing.Directory);
        var workBeforeAcquire = SnapshotDacl(existing.WritableDirectory);

        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
            home, 0,
            SandboxRuntimeTempSlotPoolTestSupport.NewRecord(
                0, SandboxRuntimeTempSlotState.Initializing, capability, existing.Identity,
                existing.WritableIdentity));

        var pool = new SandboxRuntimeTempSlotPool(home.Root, capacity: 2);
        await using var lease = await pool.AcquireAsync(CurrentPrincipals(), AcquireTimeout, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lease.SlotIndex, Is.EqualTo(1),
                        "a legacy slot with a tampered root must be retained, not migrated");
            Assert.That(SnapshotDacl(existing.Directory), Is.EqualTo(rootBeforeAcquire),
                        "the tampered slot root DACL must never be rewritten");
            Assert.That(SnapshotDacl(existing.WritableDirectory), Is.EqualTo(workBeforeAcquire),
                        "the writable directory DACL must stay byte-for-byte identical when the root is not proven legacy");
            Assert.That(() => SandboxRuntimeTempSlotContract.ValidateContainerDirectory(
                                  existing.Directory, currentSpec.ToContainerSpec()),
                        Throws.TypeOf<SandboxRuntimeTempSlotException>(),
                        "the tampered slot root must still fail the current container contract");
            Assert.That(() => SandboxRuntimeTempSlotContract.ValidateWritableDirectory(
                                  existing.WritableDirectory, existing.WritableIdentity, legacySpec, []),
                        Throws.Nothing, "the untouched writable directory must still satisfy the legacy writable contract");
            Assert.That(() => SandboxRuntimeTempSlotContract.ValidateSlot(
                                  existing with { AclSpec = legacySpec }, []),
                        Throws.TypeOf<SandboxRuntimeTempSlotException>(),
                        "the tampered slot root must also fail the legacy contract, blocking the migration");
        });

        var record = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
        Assert.That(record.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
    }

    private static (string Sid, AccessControlType Type, FileSystemRights Rights, InheritanceFlags Inheritance,
                    PropagationFlags Propagation)[] SnapshotDacl(string directoryPath)
    {
        var security = SandboxRuntimeTempSlotTestSupport.ReadAccess(directoryPath);
        return security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                       .Cast<FileSystemAccessRule>()
                       .Select(rule => (Sid: rule.IdentityReference.Value, Type: rule.AccessControlType,
                                        Rights: rule.FileSystemRights, Inheritance: rule.InheritanceFlags,
                                        Propagation: rule.PropagationFlags))
                       .ToArray();
    }

    private static void AddEveryoneReadAce(string directoryPath)
    {
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        SandboxRuntimeTempSlotTestSupport.Tamper(
            directoryPath,
            security => security.AddAccessRule(
                SandboxRuntimeTempSlotTestSupport.AllowRule(everyone.Value, FileSystemRights.Read)));
    }

    private static SandboxRuntimeTempSlotPrincipals CurrentPrincipals() =>
        new([UsersSid(), AuthorizedSid()], [AccountSid()]);

    private static SandboxRuntimeTempSlotAclSpec LegacySlotSpec(string capabilitySid) =>
        SandboxRuntimeTempSlotInitializer.CreateHostTemplate(
            [UsersSid()], [AccountSid()], new SecurityIdentifier(capabilitySid));

    private static SandboxRuntimeTempSlotAclSpec CurrentSlotSpec(string capabilitySid) =>
        SandboxRuntimeTempSlotInitializer.CreateHostTemplate(
            [UsersSid(), AuthorizedSid()], [AccountSid()], new SecurityIdentifier(capabilitySid));

    private static SandboxRuntimeTempContainerAclSpec LegacyContainerSpec() =>
        SandboxRuntimeTempSlotInitializer.CreateContainerTemplate([UsersSid()]);

    private static SandboxRuntimeTempContainerAclSpec CurrentContainerSpec() =>
        SandboxRuntimeTempSlotInitializer.CreateContainerTemplate([UsersSid(), AuthorizedSid()]);

    private static SecurityIdentifier UsersSid() =>
        new(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid);

    private static SecurityIdentifier AuthorizedSid() =>
        new(SandboxRuntimeTempSlotTestSupport.AuthorizedSharedSid);

    private static SecurityIdentifier AccountSid() =>
        new(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid);
}
