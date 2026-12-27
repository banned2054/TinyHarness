using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionLegacyPreservation;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;

namespace TinyHarness.Tests.SessionStorage.R5;

public class LegacyPreservationTests
{
    private static void Seed(string root, bool organization = false)
    {
        if (organization) PreflightTests.CreateDatabase(root, false, "");
        else File.WriteAllText(Path.Combine(root, SessionStoreMigration.LeaseFileName), "");
        File.WriteAllText(Path.Combine(root, Store + ".lock"), "");
        File.WriteAllBytes(Path.Combine(root, Store + SessionStoreWriter.LogFileSuffix), [13, 10, 0, 255]);
        File.WriteAllText(Path.Combine(root, "projects.json"), "组织");
        var images = Directory.CreateDirectory(Path.Combine(root, Store + ".images"));
        images.CreateSubdirectory("empty");
        File.WriteAllBytes(Path.Combine(images.FullName, "a.png"), [0, 1]);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RestoreAllBytes(bool organization)
    {
        using var source = new TestTempDir();
        using var backup = new TestTempDir();
        using var target = new TestTempDir();
        Seed(source.Root, organization);
        var saved = await CreateAsync(source.Root, backup.Root, default);
        await RestoreIsolatedAsync(backup.Root, target.Root, default);
        foreach (var file in saved.Files.Where(x => x.Type != "directory"))
            Assert.That(File.ReadAllBytes(Path.Combine(target.Root, file.Path)),
                        Is.EqualTo(File.ReadAllBytes(Path.Combine(source.Root, file.Path))));
        Assert.That(Directory.Exists(Path.Combine(target.Root, Store + ".images", "empty")), Is.True);
        var restored = await SessionLegacyRootSnapshot.CaptureAsync(target.Root, default);
        Assert.That(restored.Fingerprint(), Is.EqualTo(saved.SourceFingerprint));
    }

    [TestCase("../x.json")]
    [TestCase("C:/x.json")]
    [TestCase("projects.json:ads")]
    [TestCase("Projects.json")]
    [TestCase("duplicate")]
    [TestCase("drift")]
    [TestCase("missing")]
    [TestCase("tampered")]
    [TestCase("hardlink")]
    public async Task RejectAlteredEvidence(string change)
    {
        using var source = new TestTempDir();
        using var backup = new TestTempDir();
        Seed(source.Root);
        var saved = await CreateAsync(source.Root, backup.Root, default);
        var path = Path.Combine(backup.Root, BackupJson.LegacyName);
        var file = Path.Combine(backup.Root, "projects.json");
        var json = File.ReadAllText(path);
        switch (change)
        {
            case "missing": File.Delete(file); break;
            case "tampered": File.AppendAllText(file, "x"); break;
            case "hardlink": File.CreateHardLink(Path.Combine(source.Root, "alias"), file); break;
            case "drift": File.WriteAllText(path, json.Replace(saved.SourceFingerprint, new string('0', 64))); break;
            case "duplicate":
                var files = saved.Files.Append(saved.Files[0]).ToArray();
                File.WriteAllBytes(path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    saved with { Files = files }, BackupJson.Default.LegacyManifest));
                break;
            default: File.WriteAllText(path, json.Replace("projects.json", change)); break;
        }
        await Assert.ThrowsAsync<MigrationFailure>(() => VerifyAsync(backup.Root, default));
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task RejectJunction()
    {
        using var source = new TestTempDir();
        using var outside = new TestTempDir();
        using var backup = new TestTempDir();
        Seed(source.Root);
        var link = Path.Combine(source.Root, Store + ".images", "junction");
        Assert.That(SandboxRuntimeTempSlotTestSupport.TryCreateJunction(link, outside.Root), Is.True);
        try
        {
            await Assert.ThrowsAsync<MigrationFailure>(() => CreateAsync(source.Root, backup.Root, default));
        }
        finally
        {
            Directory.Delete(link);
        }
    }
}
