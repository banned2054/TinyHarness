using NUnit.Framework;
using System.Text.Json;
using TinyHarness.Core.Services.Permissions;

namespace TinyHarness.Tests;

[TestFixture]
public sealed class PersistentCommandRuleLedgerTests
{
    private const string CorruptLedger = "{ invalid";

    private TestTempDir _directory = null!;

    [SetUp]
    public void SetUp() => _directory = new TestTempDir();

    [TearDown]
    public void TearDown()
    {
        _directory.Dispose();
        Assert.That(Directory.Exists(_directory.Root), Is.False, $"Test data remains at '{_directory.Root}'.");
    }

    [Test]
    public async Task Repair_WhenConfirmationCleanupFails_PreservesCorruptLedgerBytes()
    {
        var rulesPath = PersistentCommandRuleStore.GetDefaultRulesFilePath(Path.Combine(_directory.Root, "config.json"));
        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(rulesPath);
        await using var fileLock = await PersistentCommandRuleStore.OpenLockAsync(rulesPath, CancellationToken.None);
        await File.WriteAllTextAsync(ledgerPath, CorruptLedger);

        var writeError = new IOException("Synthetic trusted confirmation cleanup failure.");
        var error = await Assert.ThrowsAsync<IOException>(() =>
            PersistentCommandRuleStore.RepairRevocationLedgerLockedAsync(rulesPath, _ => Task.FromException<int>(writeError),
                                                                          CancellationToken.None));
        Assert.That(error, Is.SameAs(writeError));
        Assert.That(await File.ReadAllTextAsync(ledgerPath), Is.EqualTo(CorruptLedger));
        Assert.That(PersistentCommandRuleStore.ReadRevocationLedgerState(rulesPath).Ledger, Is.Null);
    }

    [Test]
    public async Task AppendAndRollback_PreserveGeneration_AndAnotherRepairInvalidatesIt()
    {
        var rulesPath = PersistentCommandRuleStore.GetDefaultRulesFilePath(Path.Combine(_directory.Root, "config.json"));
        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(rulesPath);
        await using var fileLock = await PersistentCommandRuleStore.OpenLockAsync(rulesPath, CancellationToken.None);
        var legacy = ReadLedger(rulesPath);

        await File.WriteAllTextAsync(ledgerPath, CorruptLedger);
        await PersistentCommandRuleStore.RepairRevocationLedgerLockedAsync(rulesPath, _ => Task.FromResult(0),
                                                                          CancellationToken.None);
        var repaired = ReadLedger(rulesPath);
        Assert.That(PersistentCommandRuleStore.ReadRevocationLedger(rulesPath).Error, Is.Not.Null);
        using (var document = JsonDocument.Parse(await File.ReadAllTextAsync(ledgerPath)))
            Assert.That(document.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Object));

        var permanentId = repaired.CreateConfirmationId();
        var stagedId = repaired.CreateConfirmationId();
        Assert.That(legacy.IsConfirmationCurrent(stagedId), Is.False);
        await PersistentCommandRuleStore.AppendRevocationsLockedAsync(rulesPath, [permanentId], CancellationToken.None);
        var added = await PersistentCommandRuleStore.RecordCommitRevocationsLockedAsync(
            rulesPath, [permanentId, stagedId], CancellationToken.None);

        var staged = ReadLedger(rulesPath);
        Assert.That(staged.Generation, Is.EqualTo(repaired.Generation));
        Assert.That(added, Is.EqualTo(new[] { stagedId }));
        Assert.That(staged.IsConfirmationCurrent(permanentId), Is.False);
        Assert.That(staged.IsConfirmationCurrent(stagedId), Is.False);

        await PersistentCommandRuleStore.RollbackRevocationsLockedAsync(rulesPath, added);
        var rolledBack = ReadLedger(rulesPath);
        Assert.That(rolledBack.Generation, Is.EqualTo(repaired.Generation));
        Assert.That(rolledBack.IsConfirmationCurrent(permanentId), Is.False);
        Assert.That(rolledBack.IsConfirmationCurrent(stagedId), Is.True);

        await File.WriteAllTextAsync(ledgerPath, CorruptLedger);
        await PersistentCommandRuleStore.RepairRevocationLedgerLockedAsync(rulesPath, _ => Task.FromResult(0),
                                                                          CancellationToken.None);
        var next = ReadLedger(rulesPath);
        Assert.That(next.Generation, Is.Not.Null.And.Not.EqualTo(repaired.Generation));
        Assert.That(next.IsConfirmationCurrent(stagedId), Is.False);
        Assert.That(next.IsConfirmationCurrent(next.CreateConfirmationId()), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RuleGeneration_RevokesOnlyItsRule_AndRollbackPreservesPriorGenerations(bool globalGeneration)
    {
        var token = CancellationToken.None;
        var rulesPath = PersistentCommandRuleStore.GetDefaultRulesFilePath(Path.Combine(_directory.Root, "config.json"));
        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(rulesPath);
        const string target = "changed";
        const string other = "unchanged";
        const string previousRevocation = "previous-revocation";
        var revision = "sha256:" + new string('a', 64);
        await using var fileLock = await PersistentCommandRuleStore.OpenLockAsync(rulesPath, token);
        await File.WriteAllTextAsync(ledgerPath, globalGeneration
            ? """{"generation":"0123456789abcdef0123456789abcdef","revokedConfirmationIds":["previous-revocation"]}"""
            : """["previous-revocation"]""", token);
        var original = ReadLedger(rulesPath);
        var oldTarget = original.CreateConfirmationId();
        var oldOther = original.CreateConfirmationId();
        var firstChange = original.PlanRuleChange(target, revision, revoke: true);
        await PersistentCommandRuleStore.RecordRuleRevocationsLockedAsync(rulesPath, [firstChange], [], token);

        var advanced = ReadLedger(rulesPath);
        var current = advanced.CreateConfirmationId(firstChange.After.Generation);
        Assert.That(advanced.Generation, Is.EqualTo(original.Generation));
        Assert.That(advanced.Ids, Does.Contain(previousRevocation));
        Assert.That(advanced.IsConfirmationCurrent(oldTarget, target), Is.False);
        Assert.That(advanced.IsConfirmationCurrent(oldOther, other), Is.True);
        Assert.That(advanced.IsConfirmationCurrent(current, target), Is.True);
        Assert.That(advanced.IsConfirmationCurrent(current, other), Is.False);

        var secondChange = advanced.PlanRuleChange(target, null, revoke: true);
        var added = await PersistentCommandRuleStore.RecordRuleRevocationsLockedAsync(
            rulesPath, [secondChange], [current, previousRevocation], token);
        var staged = ReadLedger(rulesPath);
        Assert.That(staged.IsConfirmationCurrent(current, target), Is.False);
        var stagedId = staged.CreateConfirmationId(secondChange.After.Generation);

        await PersistentCommandRuleStore.RollbackRuleRevocationsLockedAsync(rulesPath, [secondChange], added);
        var rolledBack = ReadLedger(rulesPath);
        Assert.That(rolledBack.Generation, Is.EqualTo(original.Generation));
        Assert.That(rolledBack.Ids, Is.EquivalentTo(new[] { previousRevocation }));
        Assert.That(rolledBack.IsConfirmationCurrent(oldTarget, target), Is.False);
        Assert.That(rolledBack.IsConfirmationCurrent(current, target), Is.True);
        Assert.That(rolledBack.IsConfirmationCurrent(stagedId, target), Is.False);
        Assert.That(rolledBack.IsConfirmationCurrent(oldOther, other), Is.True);
    }

    [Test]
    public async Task Repair_RechecksCorruptionAfterConfigCleanup()
    {
        var rulesPath = PersistentCommandRuleStore.GetDefaultRulesFilePath(Path.Combine(_directory.Root, "config.json"));
        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(rulesPath);
        await using var fileLock = await PersistentCommandRuleStore.OpenLockAsync(rulesPath, CancellationToken.None);
        await File.WriteAllTextAsync(ledgerPath, CorruptLedger);
        const string externallyReplacedLedger = """["already-revoked"]""";

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PersistentCommandRuleStore.RepairRevocationLedgerLockedAsync(rulesPath, ReplaceLedgerDuringCleanupAsync,
                                                                          CancellationToken.None));
        Assert.That(await File.ReadAllTextAsync(ledgerPath), Is.EqualTo(externallyReplacedLedger));
        Assert.That(Directory.EnumerateFiles(Path.GetDirectoryName(ledgerPath)!, "*.tmp-*"), Is.Empty);

        async Task<int> ReplaceLedgerDuringCleanupAsync(CancellationToken token)
        {
            await File.WriteAllTextAsync(ledgerPath, externallyReplacedLedger, token);
            return 0;
        }
    }

    [TestCase("""{"revokedConfirmationIds":[]}""")]
    [TestCase("""{"generation":"invalid","revokedConfirmationIds":[]}""")]
    [TestCase("""{"generation":"00000000000000000000000000000000","revokedConfirmationIds":[]}""")]
    [TestCase("""{"generation":"0123456789abcdef0123456789abcdef","revokedConfirmationIds":null}""")]
    [TestCase("""{"generation":"0123456789abcdef0123456789abcdef","revokedConfirmationIds":[null]}""")]
    [TestCase("""{"generation":"0123456789abcdef0123456789abcdef","revokedConfirmationIds":["\uD800"]}""")]
    [TestCase("""{"generation":"0123456789abcdef0123456789abcdef","revokedConfirmationIds":[],"revokedConfirmationIds":[]}""")]
    [TestCase("""{"generation":null,"revokedConfirmationIds":[],"ruleStates":{"r":{"generation":null,"activeRevision":null}}}""")]
    [TestCase("""{"generation":null,"revokedConfirmationIds":[],"ruleStates":{"r":{"generation":"invalid","activeRevision":null}}}""")]
    [TestCase("""{"generation":null,"revokedConfirmationIds":[],"ruleStates":{"r":{"generation":null,"activeRevision":"invalid"}}}""")]
    public async Task DamagedGenerationLedger_RejectsReadsAndAppend(string corrupt)
    {
        var rulesPath = PersistentCommandRuleStore.GetDefaultRulesFilePath(Path.Combine(_directory.Root, "config.json"));
        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(rulesPath);
        await using var fileLock = await PersistentCommandRuleStore.OpenLockAsync(rulesPath, CancellationToken.None);
        await File.WriteAllTextAsync(ledgerPath, corrupt);

        var result = PersistentCommandRuleStore.ReadRevocationLedgerState(rulesPath);
        Assert.That(result.Ledger, Is.Null);
        Assert.That(result.Error, Does.Contain(ledgerPath));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PersistentCommandRuleStore.AppendRevocationsLockedAsync(rulesPath, ["confirmation"], CancellationToken.None));
        Assert.That(await File.ReadAllTextAsync(ledgerPath), Is.EqualTo(corrupt));
    }

    private static PersistentCommandRuleStore.RevocationLedger ReadLedger(string rulesPath)
    {
        var (ledger, error) = PersistentCommandRuleStore.ReadRevocationLedgerState(rulesPath);
        Assert.That(error, Is.Null);
        Assert.That(ledger, Is.Not.Null);
        return ledger!;
    }
}
