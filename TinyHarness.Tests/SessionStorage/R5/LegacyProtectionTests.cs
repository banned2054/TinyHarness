using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R5;

/// <summary>
///     <para>模拟旧根重建，使用当前生产写者验证拒绝路径。</para>
///     <para>Simulates legacy recreation and verifies rejection through the current production writer.</para>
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
        var database = new SessionStoreDatabase(dir.Root);
        var availability = await database.GetAvailabilityAsync(CancellationToken.None);
        Assert.That(availability.Status, Is.EqualTo(SessionStoreDatabaseStatus.Unsupported));
        File.WriteAllText(Path.Combine(dir.Root, SessionStoreMigration.MarkerFileName), Upgraded);
        var result = await SessionStoreAuthority.ResolveAsync(dir.Root, CancellationToken.None);
        Assert.That(result.Mode, Is.EqualTo(SessionStoreMode.Blocked));
        var model = new SessionModelIdentity("test", "https://example.invalid", ChatApiKind.ChatCompletions);
        var session = new ChatSession(Store, dir.Root, model, null);
        using var writer = new SessionStoreWriter(dir.Root, Store);
        Assert.That(new FileInfo(writer.SnapshotPath).Length, Is.Zero);
        var failure = await Assert.ThrowsAsync<SessionStoreMigrationException>(() =>
            writer.CommitAsync(session, new ConversationContext(), CancellationToken.None));
        Assert.That(failure!.Kind, Is.EqualTo(SessionStoreFailureKind.Conflict));
        Assert.That(new FileInfo(writer.SnapshotPath).Length, Is.Zero);
        Assert.That(writer.CommitSequence, Is.Zero);
    }
}
