using NUnit.Framework;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

public sealed class CommandRulesSettingsRecoveryTests
{
    [Test]
    public async Task SameIdActionsTargetTheSelectedWorkspace()
    {
        var root = Directory.CreateTempSubdirectory("tinyharness-desktop-rules-scope-");
        try
        {
            var config = Path.Combine(root.FullName, UserConfigStore.FileName);
            var service = new PersistentCommandRuleService(config);
            var executable = Path.Combine(root.FullName, "probe.exe");
            await File.WriteAllTextAsync(executable, "test");
            foreach (var name in new[] { "first", "second" })
            {
                var rule = new PersistentCommandRule
                {
                    Id = "build", Enabled = false, Executable = executable,
                    WorkspaceRoot = root.CreateSubdirectory(name).FullName
                };
                var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule,
                                                                  null, "desktop-rules", CancellationToken.None);
                await service.CommitProposalAsync(proposal, CancellationToken.None);
            }

            var settings = new CommandRulesSettingsViewModel(config);
            await settings.LoadAsync();
            var selected = settings.Rules.Single(item => Path.GetFileName(item.Rule.WorkspaceRoot) == "second").Rule;
            await settings.PreviewActionAsync(PersistentCommandRuleAction.Enable, selected);
            Assert.That(settings.PendingProposal?.After?.WorkspaceRoot, Is.EqualTo(selected.WorkspaceRoot));
            await settings.CommitImmediateAsync(PersistentCommandRuleAction.Delete, selected);
            Assert.That(settings.Rules.Single().Rule.WorkspaceRoot, Is.EqualTo(Path.Combine(root.FullName, "first")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestCase(PersistentCommandRuleStore.RevocationLedgerFileName, false, false, true)]
    [TestCase(PersistentCommandRuleStore.RevocationLedgerFileName, true, false, true)]
    [TestCase(PersistentCommandRuleStore.RulesFileName, false, true, false)]
    [TestCase(PersistentCommandRuleStore.RulesFileName, true, false, false)]
    [TestCase(PersistentCommandRuleStore.RulesFileName + PersistentCommandRuleStore.LockSuffix, true, false, false)]
    [TestCase(UserConfigStore.FileName, false, false, false)]
    public async Task Load_ShowsTheRecoveryForTheFailedComponent(
        string fileName, bool replaceWithDirectory, bool canResetRules, bool guidesLedgerRepair)
    {
        var root = Directory.CreateTempSubdirectory("tinyharness-desktop-rules-recovery-");
        try
        {
            var configPath = Path.Combine(root.FullName, UserConfigStore.FileName);
            var rulesDir   = Directory.CreateDirectory(PersistentCommandRuleStore.GetRulesDirectory(configPath));
            var failedPath = fileName == UserConfigStore.FileName ? configPath : Path.Combine(rulesDir.FullName, fileName);
            if (replaceWithDirectory) Directory.CreateDirectory(failedPath);
            else await File.WriteAllTextAsync(failedPath, "{ incomplete");

            var rules = new CommandRulesSettingsViewModel(configPath);
            await rules.LoadAsync();

            Assert.That(rules.HasFileError, Is.True);
            Assert.That(rules.CanResetInvalidFile, Is.EqualTo(canResetRules));
            Assert.That(rules.FileError, guidesLedgerRepair
                            ? Does.Contain("tinyharness rules reset-revocation-ledger")
                            : Does.Not.Contain("tinyharness rules reset-revocation-ledger"));
            if (guidesLedgerRepair && replaceWithDirectory)
                Assert.That(rules.FileError, Does.Contain(failedPath)
                                                 .And.Contain("Close all TinyHarness CLI and Desktop instances before changing this path.")
                                                 .And.Contain("zero-byte regular file at the original path")
                                                 .And.Contain("Keep all other instances closed until"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Reload_WithLedgerFailure_ClearsAnOpenRulesFileResetPreview()
    {
        var root = Directory.CreateTempSubdirectory("tinyharness-desktop-rules-recovery-");
        try
        {
            var configPath = Path.Combine(root.FullName, UserConfigStore.FileName);
            Directory.CreateDirectory(PersistentCommandRuleStore.GetRulesDirectory(configPath));
            var rules = new CommandRulesSettingsViewModel(configPath);
            await File.WriteAllTextAsync(rules.RulesFilePath, "{ incomplete");
            await rules.LoadAsync();
            await rules.ResetInvalidCommand.ExecuteAsync();
            Assert.That(rules.PendingResetProposal, Is.Not.Null);

            await File.WriteAllTextAsync(rules.RulesFilePath, """{"schemaVersion":1,"rules":[]}""");
            var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(rules.RulesFilePath);
            await File.WriteAllTextAsync(ledgerPath, "{ incomplete");
            await rules.ReloadCommand.ExecuteAsync();

            Assert.That(rules.CanResetInvalidFile, Is.False);
            Assert.That(rules.HasPendingProposal, Is.False);
            Assert.That(rules.FileError, Does.Contain("tinyharness rules reset-revocation-ledger"));

            await File.WriteAllTextAsync(ledgerPath, "[]");
            await rules.ReloadCommand.ExecuteAsync();

            Assert.That(rules.HasFileError, Is.False);
            Assert.That(rules.CanResetInvalidFile, Is.False);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
