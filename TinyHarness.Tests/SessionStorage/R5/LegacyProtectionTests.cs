using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R5;

/// <summary>
///     <para>模拟旧根重建与 G1 双重阻断，验证权威库版本与迁移标记拒绝旧读写路径。</para>
///     <para>Simulates legacy recreation and G1 dual blocking, verifying authoritative schema version and migration marker reject legacy access.</para>
/// </summary>
public class LegacyProtectionTests
{
    [Test]
    public void UnsupportedPlatformRefusesHandleProtection()
    {
        var error = Assert.Throws<SessionContentStoreException>(() =>
            SessionMigrationReadHandles.RequireSupportedPlatform(false));
        Assert.That(error!.Category, Is.EqualTo(SessionContentErrorCategory.UnsupportedVersion));
    }

    [Test]
    [Platform("Win")]
    public async Task G0RecreationAndRecursiveChanges()
    {
        using var dir = new TestTempDir();
        Task<SessionLegacyRootSnapshot> Capture() => SessionLegacyRootSnapshot.CaptureAsync(dir.Root, CancellationToken.None);
        var baseline = await Capture();
        foreach (var folder in new[] { ".legacy-jsonl-archive", "content-v2", "attachments" })
        {
            var path = Directory.CreateDirectory(Path.Combine(dir.Root, folder));
            File.WriteAllText(Path.Combine(path.FullName, "old.session.jsonl"), "ignored");
        }
        Assert.That(baseline.Compare(await Capture()), Is.Empty);
        var nested = Directory.CreateDirectory(Path.Combine(dir.Root, "a.images", "deep"));
        Assert.That(baseline.Compare(await Capture()), Is.Not.Empty);
        var file = Path.Combine(nested.FullName, "image");
        File.WriteAllText(file, "first");
        var original = await Capture();
        File.WriteAllText(file, "other");
        Assert.That(original.Compare(await Capture()), Does.Contain("a.images/deep/image"));
        File.WriteAllText(Path.Combine(dir.Root, Store + ".session.jsonl"), "recreated");
        Assert.That(original.Compare(await Capture()), Does.Contain(Store + ".session.jsonl"));
    }

    [Test]
    [Platform("Win")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task ReplacedDirectoryCannotRedirectInspection()
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        var link = Path.Combine(dir.Root, "a.images");
        Assert.That(SandboxRuntimeTempSlotTestSupport.TryCreateJunction(link, outside.Root), Is.True);

        try
        {
            var report = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, CancellationToken.None);
            Assert.That(report.Authority.State, Is.EqualTo(MigrationState.S9));
            Assert.That(Directory.GetFileSystemEntries(outside.Root), Is.Empty);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Test]
    public async Task G1RejectsBeforeAppending()
    {
        using var dir = new TestTempDir();
        PreflightTests.CreateDatabase(dir.Root, true, "");
        Assert.That(MigrationImportTests.Sql(dir.Root, "SELECT value FROM store_meta WHERE key='schema_version'"),
                    Is.EqualTo("3"));
        var database = new SessionStoreDatabase(dir.Root);
        var availability = await database.GetAvailabilityAsync(CancellationToken.None);
        Assert.That(availability.Status, Is.EqualTo(SessionStoreDatabaseStatus.Unsupported));
        var markerPath = Path.Combine(dir.Root, SessionStoreMigration.MarkerFileName);
        File.WriteAllText(markerPath, Upgraded);
        var orgMarker = SessionContentMigrationMarkers.ParseOrganization(File.ReadAllBytes(markerPath));
        Assert.That(orgMarker.Schema, Is.EqualTo(SessionContentMigrationMarkers.V2));
        var result = await SessionStoreAuthority.ResolveAsync(dir.Root, CancellationToken.None);
        Assert.That(result.Mode, Is.EqualTo(SessionStoreMode.Blocked));
        var readFailure = await Assert.ThrowsAsync<SessionStoreMigrationException>(() =>
            SessionStoreReader.ReadAsync(dir.Root, Store, CancellationToken.None));
        Assert.That(readFailure!.Kind, Is.EqualTo(SessionStoreFailureKind.Conflict));
        var overlayFailure = await Assert.ThrowsAsync<SessionStoreMigrationException>(() =>
            SessionPlacementOverlay.LoadAsync(dir.Root, CancellationToken.None));
        Assert.That(overlayFailure!.Kind, Is.EqualTo(SessionStoreFailureKind.Conflict));
        Assert.That(File.Exists(Path.Combine(dir.Root, Store + SessionLogFormat.LogFileSuffix)), Is.False);
    }
}
