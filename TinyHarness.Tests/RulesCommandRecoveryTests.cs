using TinyHarness.Cli.Commands;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Tests;

public sealed class RulesCommandRecoveryTests
{
    [TestCase(PersistentCommandRuleStore.RevocationLedgerFileName, false, "Revocation ledger", "reset-revocation-ledger")]
    [TestCase(PersistentCommandRuleStore.RevocationLedgerFileName, true, "Revocation ledger", "reset-revocation-ledger")]
    [TestCase(PersistentCommandRuleStore.RulesFileName, false, "Rules file is invalid", "reset-invalid")]
    [TestCase(PersistentCommandRuleStore.RulesFileName, true, "Could not load persistent command rules", null)]
    [TestCase(PersistentCommandRuleStore.RulesFileName + PersistentCommandRuleStore.LockSuffix, true,
              "Could not load persistent command rules", null)]
    [TestCase(UserConfigStore.FileName, false, "Could not load trusted rule confirmations", null)]
    public async Task List_GuidesRecoveryForTheFailedComponent(
        string fileName, bool replaceWithDirectory, string diagnostic, string? repairSubcommand)
    {
        var root = Directory.CreateTempSubdirectory("tinyharness-cli-rules-recovery-");
        try
        {
            var configPath = Path.Combine(root.FullName, UserConfigStore.FileName);
            var rulesDir   = Directory.CreateDirectory(PersistentCommandRuleStore.GetRulesDirectory(configPath));
            var failedPath = fileName == UserConfigStore.FileName ? configPath : Path.Combine(rulesDir.FullName, fileName);
            if (replaceWithDirectory) Directory.CreateDirectory(failedPath);
            else await File.WriteAllTextAsync(failedPath, "{ incomplete");

            using var output = new StringWriter();
            var context = new CommandContext
            {
                Io             = new ChatCatalogConsole(TextReader.Null, output),
                Credentials    = new UnusedCredentialStore(),
                UserConfigPath = configPath
            };
            var exitCode = await RulesCommand.ExecuteAsync(context, CommandLine.Parse(["rules", "list"]),
                                                           CancellationToken.None);
            var text = output.ToString();

            Assert.That(exitCode, Is.EqualTo(1), text);
            Assert.That(text, Does.Contain(diagnostic).IgnoreCase);
            Assert.That(text, Does.Contain("all persistent rules are inactive").IgnoreCase);
            Assert.That(text, repairSubcommand == "reset-invalid"
                            ? Does.Contain("tinyharness rules reset-invalid")
                            : Does.Not.Contain("tinyharness rules reset-invalid"));
            Assert.That(text, repairSubcommand == "reset-revocation-ledger"
                            ? Does.Contain("tinyharness rules reset-revocation-ledger")
                            : Does.Not.Contain("tinyharness rules reset-revocation-ledger"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class UnusedCredentialStore : ICredentialStore
    {
        public bool IsSupported => false;
        public void Save(string targetName, string secret) => throw new NotSupportedException();
        public string? Read(string targetName) => throw new NotSupportedException();
        public bool Delete(string targetName) => throw new NotSupportedException();
    }
}
