using NUnit.Framework;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Permissions;

namespace TinyHarness.Tests;

[TestFixture]
public sealed class PersistentCommandRuleStorageTests
{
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
    public async Task StoreReadsAndRawHash_DistinguishMissingRulesFromInvalidPaths()
    {
        var path = Path.Combine(_directory.Root, "rules", PersistentCommandRuleStore.RulesFileName);
        Assert.That(await PersistentCommandRuleStore.LoadAsync(path, CancellationToken.None),
                    Is.EqualTo(PersistentCommandRuleSet.Empty));
        Assert.That(PersistentCommandRuleStore.LoadSync(path), Is.EqualTo(PersistentCommandRuleSet.Empty));
        Assert.That(PersistentCommandRuleStore.ReadRawFileHash(path), Is.EqualTo("missing"));

        Directory.CreateDirectory(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => PersistentCommandRuleStore.LoadAsync(path, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => PersistentCommandRuleStore.LoadSync(path));
        Assert.Throws<InvalidDataException>(() => PersistentCommandRuleStore.ReadRawFileHash(path));
    }

    [Test]
    public async Task StoreReadsAndRawHash_PropagateAttributeErrors()
    {
        var path = Path.Combine(_directory.Root, new string('x', 300));
        await Assert.CatchAsync<IOException>(() => PersistentCommandRuleStore.ReadRulesJsonAsync(path, CancellationToken.None));
        Assert.Catch<IOException>(() => PersistentCommandRuleStore.ReadRulesJsonSync(path));
        Assert.Catch<IOException>(() => PersistentCommandRuleStore.ReadRawFileHash(path));
    }

    [Test]
    [Platform("Win")]
    public async Task UnreadableRules_DefersAuthorizationWithoutRevokingConfirmation()
    {
        var (configPath, service, proposal) = await PrepareRuleAsync();
        var committed = await service.CommitProposalAsync(proposal, CancellationToken.None);
        var configSnapshot = await File.ReadAllTextAsync(configPath);

        using (File.Open(service.RulesFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var asyncResult = await service.LoadAsync(CancellationToken.None);
            var syncResult  = service.LoadSync();
            Assert.That(asyncResult.FailureKind, Is.EqualTo(PersistentCommandRuleLoadFailureKind.Other));
            Assert.That(syncResult.FailureKind, Is.EqualTo(asyncResult.FailureKind));
            Assert.That(asyncResult.FileError, Does.Contain(service.RulesFilePath));
            Assert.That(syncResult.FileError, Does.Contain(service.RulesFilePath));
            Assert.Catch<IOException>(() => PersistentCommandRuleStore.ReadRawFileHash(service.RulesFilePath));
        }

        Assert.That(await File.ReadAllTextAsync(configPath), Is.EqualTo(configSnapshot));
        Assert.That(PersistentCommandRuleStore.ReadRevocationLedger(service.RulesFilePath).Ids, Is.Empty);
        Assert.That(service.LoadSync().Entries.Single().Confirmation?.ConfirmationId, Is.EqualTo(committed.ConfirmationId));
    }

    [Test]
    [Platform("Win")]
    public async Task WorkspaceIdentity_IsFrozenAtPreparationAndCheckedBeforeCommit()
    {
        var (configPath, service, proposal) = await PrepareRuleAsync();
        Assert.That(proposal.FrozenWorkspaceIdentity, Is.Not.Null);
        var frozen = proposal.FrozenWorkspaceIdentity!;
        var differentRoot = proposal with
        {
            FrozenWorkspaceIdentity = frozen with { FileIndexLow = frozen.FileIndexLow ^ 1 }
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => service.CommitProposalAsync(differentRoot, CancellationToken.None));
        Assert.That(File.Exists(service.RulesFilePath), Is.False);
        var config = await UserConfigStore.LoadAsync(configPath, CancellationToken.None);
        Assert.That(config.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    [Platform("Win")]
    public async Task MismatchedOrLegacyWorkspaceIdentity_RequiresNewConfirmation(bool legacy)
    {
        var (configPath, service, proposal) = await PrepareRuleAsync();
        var committed = await service.CommitProposalAsync(proposal, CancellationToken.None);
        var valid = await UserConfigStore.LoadAsync(configPath, CancellationToken.None);
        var confirmation = valid.Settings!.Permissions!.CommandRuleConfirmations!.Single();
        Assert.That(confirmation.WorkspaceIdentity, Is.EqualTo(proposal.FrozenWorkspaceIdentity));

        var unbound = legacy
            ? confirmation with { WorkspaceVolumeSerialNumber = null, WorkspaceFileIndexHigh = null, WorkspaceFileIndexLow = null }
            : confirmation with { WorkspaceFileIndexLow = confirmation.WorkspaceFileIndexLow!.Value ^ 1 };
        var edited = valid with
        {
            Settings = valid.Settings with
            {
                Permissions = valid.Settings.Permissions with { CommandRuleConfirmations = [unbound] }
            }
        };
        await UserConfigStore.SaveAsync(configPath, edited, valid, CancellationToken.None);
        var reloaded = await UserConfigStore.LoadAsync(configPath, CancellationToken.None);
        Assert.That(reloaded.Settings!.Permissions!.ReviewerModel, Is.EqualTo("synthetic-model"));
        Assert.That(reloaded.Settings.Permissions.CommandRuleConfirmations!.Single(), Is.EqualTo(unbound));
        await Assert.ThrowsAsync<InvalidDataException>(() => UserConfigStore.SaveAsync(configPath, valid, valid, CancellationToken.None));

        var rule = proposal.After!;
        var workingDirectory = Path.Combine(rule.WorkspaceRoot, rule.WorkingDirectory);
        var execution = new PreparedProcessExecution(rule.Executable, rule.Arguments, workingDirectory, 1, false, null);
        Assert.That(service.TryMatchHostDirect(rule.WorkspaceRoot, execution), Is.Null);
        Assert.That((await service.LoadAsync(CancellationToken.None)).Entries.Single().Status,
                    Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        Assert.That(PersistentCommandRuleStore.ReadRevocationLedger(service.RulesFilePath).Ids,
                    Does.Contain(committed.ConfirmationId));
    }

    [TestCase("success")]
    [TestCase("conflict")]
    [TestCase("cancel")]
    [TestCase("read-failure")]
    [TestCase("cleanup-failure")]
    [Platform("Win")]
    public async Task ResetInvalid_ResolvesTheFinalChecksWithRevocationProtection(string outcome)
    {
        var (configPath, service, proposal) = await PrepareRuleAsync();
        var committed = await service.CommitProposalAsync(proposal, CancellationToken.None);
        var configSnapshot = await File.ReadAllTextAsync(configPath);
        var repaired = await File.ReadAllTextAsync(service.RulesFilePath) + Environment.NewLine;
        const string broken = "{ invalid";
        const string priorRevocation = "previous-confirmation";
        await using (await service.AcquireExecutionLockAsync(CancellationToken.None))
        {
            await PersistentCommandRuleStore.AppendRevocationsLockedAsync(service.RulesFilePath, [priorRevocation],
                                                                          CancellationToken.None);
        }

        var originalGeneration = PersistentCommandRuleStore.ReadRevocationLedgerState(service.RulesFilePath).Ledger!.Generation;
        await File.WriteAllTextAsync(service.RulesFilePath, broken);
        var reset = await service.PrepareResetInvalidProposalAsync("test", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        FileStream? configLock = null;
        service.BeforeAtomicReplaceHookForTests = () =>
        {
            var (stagedLedger, ledgerError) = PersistentCommandRuleStore.ReadRevocationLedgerState(service.RulesFilePath);
            Assert.That(ledgerError, Is.Null);
            Assert.That(stagedLedger!.Generation, Is.Not.Null.And.Not.EqualTo(originalGeneration));
            Assert.That(stagedLedger.Ids, Does.Contain(committed.ConfirmationId));
            Assert.That(File.ReadAllText(configPath), Is.EqualTo(configSnapshot));
            if (outcome == "conflict") File.WriteAllText(service.RulesFilePath, repaired);
            if (outcome == "cancel") cancellation.Cancel();
            if (outcome == "read-failure") throw new IOException("Synthetic I/O uncertainty during final verification.");
            if (outcome == "cleanup-failure")
                configLock = File.Open(configPath, FileMode.Open, FileAccess.Read, FileShare.None);
        };

        try
        {
            switch (outcome)
            {
                case "success":
                    await service.ResetInvalidFileAsync(reset, cancellation.Token);
                    break;
                case "conflict":
                    await Assert.ThrowsAsync<InvalidDataException>(() => service.ResetInvalidFileAsync(reset, cancellation.Token));
                    break;
                case "cancel":
                    await Assert.CatchAsync<OperationCanceledException>(() => service.ResetInvalidFileAsync(reset, cancellation.Token));
                    break;
                default:
                    await Assert.ThrowsAsync<IOException>(() => service.ResetInvalidFileAsync(reset, cancellation.Token));
                    break;
            }
        }
        finally
        {
            configLock?.Dispose();
        }

        if (outcome is "success" or "cleanup-failure")
            Assert.That(PersistentCommandRuleStore.LoadSync(service.RulesFilePath).Rules, Is.Empty);
        else
            Assert.That(await File.ReadAllTextAsync(service.RulesFilePath), Is.EqualTo(outcome == "conflict" ? repaired : broken));

        if (outcome == "success")
        {
            var config = await UserConfigStore.LoadAsync(configPath, CancellationToken.None);
            Assert.That(config.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
        }
        else
            Assert.That(await File.ReadAllTextAsync(configPath), Is.EqualTo(configSnapshot));

        var (ledger, error) = PersistentCommandRuleStore.ReadRevocationLedgerState(service.RulesFilePath);
        Assert.That(error, Is.Null);
        if (outcome == "conflict")
            Assert.That(ledger!.Generation, Is.EqualTo(originalGeneration));
        else
            Assert.That(ledger!.Generation, Is.Not.Null.And.Not.EqualTo(originalGeneration));
        Assert.That(ledger!.Ids, Is.EquivalentTo(outcome == "conflict"
            ? new[] { priorRevocation }
            : new[] { priorRevocation, committed.ConfirmationId }));
    }

    private async Task<(string ConfigPath, PersistentCommandRuleService Service, PersistentCommandRuleProposal Proposal)>
        PrepareRuleAsync()
    {
        var configPath = Path.Combine(_directory.CreateDirectory("config"), UserConfigStore.FileName);
        await UserConfigStore.SaveAsync(configPath, new UserConfig
        {
            Settings = new UserConfigSettings
            {
                Permissions = new PermissionSettings { ReviewerModel = "synthetic-model" }
            }
        }, CancellationToken.None);
        var service = new PersistentCommandRuleService(configPath);
        var workspace = _directory.CreateDirectory("workspace");
        _directory.CreateDirectory(Path.Combine("workspace", "sub"));
        var rule = new PersistentCommandRule
        {
            Id               = "synthetic-rule",
            WorkspaceRoot    = workspace,
            WorkingDirectory = "sub",
            Executable       = _directory.WriteFile("probe.exe", "synthetic executable identity"),
            Arguments        = ["build"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "test", CancellationToken.None);
        return (configPath, service, proposal);
    }
}
