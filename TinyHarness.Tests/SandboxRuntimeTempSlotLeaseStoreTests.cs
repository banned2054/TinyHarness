using System.Globalization;
using System.Runtime.Versioning;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         离线验证槽位租约存储：元数据/租约/锁路径形状与相对 home 拒绝、跨句柄独占锁与释放后可重取、租约记录
///         原子替换读写往返（PascalCase 键、128 位文件标识拆 high/low、无临时文件残留）、缺失/损坏/未知 schema/
///         大小写不符状态/槽位索引不符的 fail-closed 判定，以及保留态记录允许缺少 capability SID。
///     </para>
///     <para>
///         Offline validation of the slot lease store: metadata/lease/lock path shapes with relative-home refusal,
///         cross-handle exclusive locking and reacquisition after release, atomic lease-record write/read round trips
///         (PascalCase keys, 128-bit file identifier split into high/low, no leftover temporary files), fail-closed
///         decisions for missing/corrupt/unknown-schema/wrong-case-state/mismatched-index records, and retained records
///         that may legitimately omit the capability SID.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
public class SandboxRuntimeTempSlotLeaseStoreTests
{
    [Test]
    public void Layout_BuildsMetadataLeaseAndLockPathsAndRejectsRelativeHomes()
    {
        var home = Path.Combine(Path.GetTempPath(), "tinyharness-slot-pool-home");

        Assert.That(SandboxRuntimeTempSlotLayout.MetadataDirectory(home),
                    Is.EqualTo(Path.Combine(home, "runtime-tmp-v2", "metadata")));
        Assert.That(SandboxRuntimeTempSlotLayout.LeasePath(home, 3),
                    Is.EqualTo(Path.Combine(home, "runtime-tmp-v2", "metadata", "slot-03.lease.json")));
        Assert.That(SandboxRuntimeTempSlotLayout.LockPath(home, 12),
                    Is.EqualTo(Path.Combine(home, "runtime-tmp-v2", "metadata", "slot-12.lock")));
        Assert.Throws<ArgumentException>(() => SandboxRuntimeTempSlotLayout.MetadataDirectory("relative-home"));
        Assert.Throws<ArgumentOutOfRangeException>(() => SandboxRuntimeTempSlotLayout.LeasePath(home, 100));
    }

    [Test]
    public void TryAcquireLock_IsExclusiveAcrossHandlesAndReusableAfterRelease()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);

        using var first = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 0, out var firstError);
        Assert.That(first, Is.Not.Null);
        Assert.That(firstError, Is.Zero);

        var second = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 0, out var secondError);
        Assert.That(second, Is.Null, "a second handle must never obtain the same slot lock");
        Assert.That(secondError, Is.AnyOf(32, 33), "a sharing or lock violation reports the conflicting holder");

        var otherSlot = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 1, out var otherError);
        Assert.That(otherSlot, Is.Not.Null, "slot locks are independent per index");
        Assert.That(otherError, Is.Zero);
        otherSlot!.Dispose();

        first!.Dispose();
        using var third = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(home.Root, 0, out var thirdError);
        Assert.That(third, Is.Not.Null, "releasing the lease must make the lock available again");
        Assert.That(thirdError, Is.Zero);
    }

    [Test]
    public async Task WriteAndRead_RoundTripsEveryFieldAndSplitsTheFileId()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);

        var rootIdentity = new SandboxRuntimeTempSlotIdentity(
            @"C:\slot-root", 0x1122_3344_5566_7788, new UInt128(0xDEAD_BEEF_CAFE_BABE, 0x0123_4567_89AB_CDEF));
        var writableIdentity = new SandboxRuntimeTempSlotIdentity(
            @"C:\slot-root\work", 7, new UInt128(1, 2));
        var record = SandboxRuntimeTempSlotPoolTestSupport.NewRecord(
            2, SandboxRuntimeTempSlotState.Running, SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid,
            rootIdentity, writableIdentity, new SandboxElevatedProcessIdentity(4242, 99L));

        await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(home, 2, record);
        var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 2);

        Assert.That(read.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Valid));
        Assert.That(read.State, Is.EqualTo(SandboxRuntimeTempSlotState.Running));
        Assert.That(read.Record!.SlotIndex, Is.EqualTo(2));
        Assert.That(read.Record.CapabilitySid, Is.EqualTo(SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid));
        Assert.That(read.Record.OwnerProcessId, Is.EqualTo(4242));
        Assert.That(read.Record.OwnerCreationTimeUtcFileTime, Is.EqualTo(99L));
        Assert.That(read.Record.RecordedTickCount64, Is.Not.Null);
        Assert.That(read.Record.RecordedAtUtc, Does.EndWith("Z"));
        Assert.That(read.Record.SlotRoot!.VolumeSerialNumber, Is.EqualTo(0x1122_3344_5566_7788UL));
        Assert.That(read.Record.SlotRoot.FileIdHigh, Is.EqualTo(0xDEAD_BEEF_CAFE_BABEUL));
        Assert.That(read.Record.SlotRoot.FileIdLow, Is.EqualTo(0x0123_4567_89AB_CDEFUL));
        Assert.That(read.Record.WritableDirectory!.FileIdHigh, Is.EqualTo(1UL));
        Assert.That(read.Record.WritableDirectory.FileIdLow, Is.EqualTo(2UL));

        // JSON 键名必须与设计冻结稿一致（PascalCase），且写入后不得残留临时文件。
        var json = await File.ReadAllTextAsync(SandboxRuntimeTempSlotLayout.LeasePath(home.Root, 2));
        TestAssert.Contains("\"SchemaVersion\":1", json, StringComparison.Ordinal);
        TestAssert.Contains("\"State\":\"Running\"", json, StringComparison.Ordinal);
        TestAssert.Contains("\"CapabilitySid\":", json, StringComparison.Ordinal);
        TestAssert.Contains("\"FileIdHigh\":", json, StringComparison.Ordinal);
        Assert.That(Directory.GetFiles(SandboxRuntimeTempSlotLayout.MetadataDirectory(home.Root), "*.tmp"),
                    Is.Empty, "the atomic replace must clean up its temporary file");
    }

    [Test]
    public async Task Read_ReportsMissingForAnAbsentLeaseOrMetadataDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);

        var missing = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 5);
        Assert.That(missing.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Missing));

        using var bareHome = new TestTempDir();
        var missingDirectory = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(bareHome, 0);
        Assert.That(missingDirectory.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Missing));
    }

    [Test]
    public async Task Write_RefusesAMissingMetadataDirectoryInsteadOfCreatingAnUnprotectedOne()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        var record = SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Running);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(home, 0, record));
        Assert.That(Directory.Exists(SandboxRuntimeTempSlotLayout.MetadataDirectory(home.Root)), Is.False);
    }

    [Test]
    public async Task Read_FailsClosedForCorruptUnknownSchemaAndWrongCaseRecords()
    {
        if (!OperatingSystem.IsWindows()) return;

        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await File.WriteAllTextAsync(SandboxRuntimeTempSlotLayout.LeasePath(home.Root, 0), "not json at all");
            var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(read.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Corrupt));
            Assert.That(read.Record, Is.Null);
            Assert.That(read.CorruptionReason, Is.Not.Null.And.Not.Empty);
        }

        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
                home, 0,
                SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Free) with
                {
                    SchemaVersion = 2
                });
            var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(read.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Corrupt));
            TestAssert.Contains("schema version 2", read.CorruptionReason, StringComparison.Ordinal);
        }

        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
                home, 0,
                SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Free) with
                {
                    State = "free" // 状态字符串必须大小写敏感匹配
                });
            var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(read.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Corrupt));
            TestAssert.Contains("not a known slot state", read.CorruptionReason, StringComparison.Ordinal);
        }

        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
                home, 0,
                SandboxRuntimeTempSlotPoolTestSupport.NewRecord(1, SandboxRuntimeTempSlotState.Free));
            var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(read.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Corrupt));
            TestAssert.Contains("belongs to slot 1", read.CorruptionReason, StringComparison.Ordinal);
        }
    }

    [Test]
    public async Task Read_RejectsUnparsableStatesAndCapabilitySidsButAllowsRetainedWithoutSid()
    {
        if (!OperatingSystem.IsWindows()) return;

        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(
                home, 0,
                SandboxRuntimeTempSlotPoolTestSupport.NewRecord(0, SandboxRuntimeTempSlotState.Running) with
                {
                    CapabilitySid = "not-a-sid"
                });
            var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(read.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Corrupt));
            TestAssert.Contains("capability SID", read.CorruptionReason, StringComparison.Ordinal);
        }

        using (var home = new TestTempDir())
        {
            SandboxRuntimeTempSlotPoolTestSupport.EnsureMetadataDirectories(home);
            var retained = SandboxRuntimeTempSlotLeaseStore.CreateRetainedRecord(
                0, "recovered from a corrupt record", existing: null, capabilitySid: null);
            await SandboxRuntimeTempSlotPoolTestSupport.WriteLeaseAsync(home, 0, retained);
            var read = await SandboxRuntimeTempSlotPoolTestSupport.ReadLeaseAsync(home, 0);
            Assert.That(read.Status, Is.EqualTo(SandboxRuntimeTempSlotLeaseRecordStatus.Valid));
            Assert.That(read.State, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
            Assert.That(read.Record!.CapabilitySid, Is.Empty);
            Assert.That(read.Record.RetainedReason, Is.EqualTo("recovered from a corrupt record"));
        }
    }

    [Test]
    public void StateParsing_IsCaseSensitiveAndRejectsNumericForms()
    {
        Assert.That(SandboxRuntimeTempSlotLeaseStore.TryParseState("Retained", out var retained), Is.True);
        Assert.That(retained, Is.EqualTo(SandboxRuntimeTempSlotState.Retained));
        Assert.That(SandboxRuntimeTempSlotLeaseStore.TryParseState("retained", out _), Is.False);
        Assert.That(SandboxRuntimeTempSlotLeaseStore.TryParseState("5", out _), Is.False);
        Assert.That(SandboxRuntimeTempSlotLeaseStore.TryParseState("", out _), Is.False);
        Assert.That(SandboxRuntimeTempSlotLeaseStore.TryParseState(null, out _), Is.False);
    }

    [Test]
    public void CapabilitySidParsing_RejectsBlankMalformedAndOverlyBroadSids()
    {
        Assert.That(SandboxRuntimeTempSlotLeaseStore.TryParseCapabilitySid(
                        SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid, out var parsed), Is.True);
        Assert.That(parsed!.Value, Is.EqualTo(SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid));
        Assert.That(SandboxRuntimeTempSlotLeaseStore.TryParseCapabilitySid("", out _), Is.False);
        Assert.That(SandboxRuntimeTempSlotLeaseStore.TryParseCapabilitySid("S-1-5-21-not-a-sid", out _), Is.False);
        Assert.That(SandboxRuntimeTempSlotLeaseStore.TryParseCapabilitySid("S-1-1-0", out _), Is.False,
                    "Everyone must never be accepted as a slot capability SID");
    }

    /// <summary>
    ///     <para>
    ///         覆盖记录时间戳格式：UTC、秒精度、以 <c>Z</c> 结尾，便于跨进程与跨重启对照。
    ///     </para>
    ///     <para>Pins the record timestamp format: UTC, second precision, trailing <c>Z</c>.</para>
    /// </summary>
    [Test]
    public void RecordTimestamps_UseTheSharedUtcFormat()
    {
        var text = SandboxRuntimeTempSlotLeaseStore.FormatUtcNow();
        Assert.That(text.Length, Is.EqualTo(20));
        Assert.That(text, Does.EndWith("Z"));
        Assert.That(DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                                           DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                                           out _), Is.True);
    }
}
