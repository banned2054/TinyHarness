using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R5;

/// <summary>
///     <para>逐一检查状态、断点和身份交叉约束。</para>
///     <para>Checks states, interruption points and independent identities.</para>
/// </summary>
public class AuthorityTests
{
    [Test]
    public void AllStatesAndCutPoints()
    {
        var current = ParseContent(Completed).LegacyRootSnapshot!;
        var org = Parse(Organization);
        var upgraded = Parse(Upgraded);
        var done = ParseContent(Completed);
        var importing = done with { State = "Importing", LegacyRootSnapshot = null };
        var switching = importing with { State = "Switching" };
        var none = new MigrationDatabase(2, Store, Org, "None", null, null);
        var active = new MigrationDatabase(3, Store, Org, "Importing", Content, current.Fingerprint());
        var complete = active with { Cutover = "Completed" };
        var drift = new SessionLegacyRootSnapshot(current.LegacyFileFingerprints.Add("a.json", new string('0', 64)));

        SessionContentAuthority Evaluate(OrganizationMarker? organization, ContentAuthorityMarker? marker, MigrationDatabase? db) =>
            SessionContentAuthority.Evaluate(organization, marker, db, current);

        Assert.That(Evaluate(null, null, null).State, Is.EqualTo(MigrationState.S1));
        Assert.That(Evaluate(org, null, none).State, Is.EqualTo(MigrationState.S2));
        Assert.That(Evaluate(org, importing, none).State, Is.EqualTo(MigrationState.S3));
        var blocked = new[]
        {
            Evaluate(org, importing, active), Evaluate(org, switching, active), Evaluate(upgraded, switching, complete),
            Evaluate(upgraded, done, null), Evaluate(org, null, active)
        };
        Assert.That(blocked.Select(x => x.State), Is.EqualTo(new[]
        {
            MigrationState.S3, MigrationState.S4, MigrationState.S5, MigrationState.S6, MigrationState.S9
        }));
        foreach (var decision in blocked)
        {
            const MigrationOperation normal = MigrationOperation.ReadContent | MigrationOperation.WriteContent |
                                              MigrationOperation.ReadLegacy | MigrationOperation.WriteLegacy;
            Assert.That(decision.Allowed & normal, Is.EqualTo((MigrationOperation)0));
            Assert.That(decision.Reason, Is.Not.Null);
        }

        Assert.That(Evaluate(org, switching, complete).State, Is.EqualTo(MigrationState.S5));
        Assert.That(Evaluate(upgraded, done, active).State, Is.EqualTo(MigrationState.S6));
        var ready = Evaluate(upgraded, done, complete);
        Assert.That(ready.State, Is.EqualTo(MigrationState.S7));
        Assert.That(ready.Allowed.HasFlag(MigrationOperation.Import), Is.False);
        var alarm = SessionContentAuthority.Evaluate(upgraded, done, complete, drift);
        Assert.That(alarm.State, Is.EqualTo(MigrationState.S8));
        Assert.That(alarm.Allowed.HasFlag(MigrationOperation.WriteContent), Is.False);
        Assert.That(alarm.Allowed.HasFlag(MigrationOperation.ReadContent), Is.True);
        Assert.That(alarm.Reason, Is.EqualTo("LegacySourceModifiedAfterCutover"));

        foreach (var invalid in new[]
                 {
                     Evaluate(org, done, complete), Evaluate(upgraded, null, none),
                     Evaluate(upgraded, done, complete with { StoreIdentity = Org }),
                     Evaluate(upgraded, done, complete with { MigrationId = Content }),
                     Evaluate(upgraded, done, complete with { ContentId = Org }),
                     Evaluate(upgraded, done with { OrganizationMigrationId = Content }, complete),
                     Evaluate(upgraded with { UpgradedForContentMigrationId = Org }, done, complete),
                     Evaluate(org, importing, active with { SourceFingerprint = new string('1', 64) })
                 })
            Assert.That(invalid, Is.EqualTo(SessionContentAuthority.Invalid));
    }
}
