using System.Text;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R5;

/// <summary>
///     <para>独立构造协议字节并验证严格解析。</para>
///     <para>Builds independent wire samples to exercise strict parsing.</para>
/// </summary>
public class MarkerTests
{
    internal const string Store = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    internal const string Org = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    internal const string Content = "cccccccccccccccccccccccccccccccc";

    internal const string Organization = $$$$"""
        {"schema":"tinyharness.session-store-migration/1","migrationId":"{{{{Org}}}}","storeIdentity":"{{{{Store}}}}",
         "startedUtcMs":1,"updatedUtcMs":2,"lastError":null,"batches":{
          "organizationState":{"state":"switched","sourceFingerprint":"a"},
          "projectCatalog":{"state":"switched","sourceFingerprint":"b"},
          "sessionPlacement":{"state":"switched","sourceFingerprint":"c"}}}
        """;

    internal static readonly string Upgraded = Organization[..^1].Replace("/1", "/2") +
        $$$$"""
        ,"upgradedForContentMigrationId":"{{{{Content}}}}","upgradedUtcMs":3}
        """;

    internal const string Completed = $$$$"""
        {"schema":"tinyharness.session-content-authority/1","contentMigrationId":"{{{{Content}}}}",
         "organizationMigrationId":"{{{{Org}}}}","storeIdentity":"{{{{Store}}}}","state":"Completed",
         "sqliteSchemaVersion":3,"contentFormatVersion":1,"startedUtcMs":3,"updatedUtcMs":4,
         "legacyRootSnapshot":{"legacyFileFingerprints":{}}}
        """;

    internal static OrganizationMarker Parse(string json) =>
        SessionContentMigrationMarkers.ParseOrganization(Encoding.UTF8.GetBytes(json));

    internal static ContentAuthorityMarker ParseContent(string json) =>
        SessionContentMigrationMarkers.ParseContent(Encoding.UTF8.GetBytes(json));

    [Test]
    public async Task ProductionV1BytesRemainReadable()
    {
        using var dir = new TestTempDir();
        var now = DateTimeOffset.UtcNow;
        var marker = SessionStoreMigrationMarker.Start(Org, now).WithStoreIdentity(Store, now);
        foreach (var batch in SessionStoreMigrationMarker.BatchOrder)
            marker = marker.WithBatchSwitched(batch, batch.ToString(), now);
        await SessionStoreMigration.WriteMarkerAsync(dir.Root, marker, CancellationToken.None);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(dir.Root, SessionStoreMigration.MarkerFileName));
        var parsed = SessionContentMigrationMarkers.ParseOrganization(bytes);
        Assert.That(parsed.Batches.Values.Select(x => x.SourceFingerprint), Is.EquivalentTo(marker.SourceFingerprints.Values));
        Assert.That(parsed.StoreIdentity, Is.EqualTo(Store));
    }

    [Test]
    public void AllBatchFactsSurviveUpgrade()
    {
        var marker = Parse(Upgraded);
        Assert.That(marker.Batches, Is.EquivalentTo(Parse(Organization).Batches));
        Assert.That(marker.UpgradedForContentMigrationId, Is.EqualTo(Content));
        Assert.That(ParseContent(Completed).LegacyRootSnapshot, Is.Not.Null);
    }

    [Test]
    public void RejectCorruptEvidence()
    {
        foreach (var json in new[]
                 {
                     Organization[..^2], Organization.Replace("/1", "/9"), Upgraded.Replace("/2", "/1"),
                     Organization.Replace("switched", "pending"), Upgraded.Replace("Ms\":3", "Ms\":1"),
                     Organization.Replace("projectCatalog", "other"), Organization.Replace("state\"", "bad\""),
                     Organization.Replace("\"state\":", "\"state\":\"switched\",\"state\":"),
                     Upgraded.Replace(Content, "invalid"), Organization.Replace("Ms\":2", "Ms\":0")
                 })
            Assert.Throws<SessionContentStoreException>(() => Parse(json));

        foreach (var json in new[]
                 {
                     Completed.Replace("/1", "/2"), Completed.Replace("Version\":3", "Version\":2"),
                     Completed.Replace(Org, "bad"), Completed.Replace("Version\":1", "Version\":\"1\""),
                     Completed[..Completed.LastIndexOf(',')] + "}", Completed.Replace("{}", "{\"../bad\":\"x\"}"),
                     Completed.Insert(1, "\"state\":\"Completed\","), Completed.Insert(1, "\"extra\":0,")
                 })
            Assert.Throws<SessionContentStoreException>(() => ParseContent(json));

        Assert.Throws<SessionContentStoreException>(() => SessionContentMigrationMarkers.ParseContent([0xff]));
        Assert.Throws<SessionContentStoreException>(() => SessionContentMigrationMarkers.ParseOrganization([0xff]));
    }

    [Test]
    public void MarkerAndSnapshotBudgetsAreIndependent()
    {
        var bytes = new byte[SessionContentMigrationMarkers.MaxMarkerBytes + 1];
        var tooLarge = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentMigrationMarkers.ParseOrganization(bytes));
        Assert.That(tooLarge!.Category, Is.EqualTo(SessionContentErrorCategory.BudgetExceeded));

        var paths = Enumerable.Range(0, SessionContentMigrationMarkers.MaxSnapshotEntries + 1)
                              .Select(i => $"\"{i}.json\":\"{new string('0', 64)}\"");
        var many = Completed.Replace("{}", "{" + string.Join(",", paths) + "}");
        Assert.That(Encoding.UTF8.GetByteCount(many), Is.LessThan(SessionContentMigrationMarkers.MaxMarkerBytes));
        var overflow = Assert.Throws<SessionContentStoreException>(() => ParseContent(many));
        Assert.That(overflow!.Category, Is.EqualTo(SessionContentErrorCategory.BudgetExceeded));
        Assert.Throws<SessionContentStoreException>(() => ParseContent(Completed.Replace("{}", "{\"a\":\"x\",\"a\":\"y\"}")));
    }
}
