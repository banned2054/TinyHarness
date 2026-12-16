using TinyHarness.Cli.Exceptions;
using TinyHarness.Cli.Models;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.Permissions;

namespace TinyHarness.Cli.Commands;

/// <summary>
///     <para>
///         <c>tinyharness rules</c> 管理命令：列出、新增、修改、启用、停用、删除、确认或从损坏文件恢复持久宿主命令规则。
///         新增、启用或扩大范围时展示归一化差异与宿主风险事实并要求确认。
///     </para>
///     <para>
///         The <c>tinyharness rules</c> management command: lists, adds, edits, enables, disables, deletes,
///         confirms, or recovers persistent host command rules. Create, enable, confirm, and scope-widening edits
///         show normalized diffs and host risk facts and require confirmation.
///     </para>
/// </summary>
internal static class RulesCommand
{
    public static async Task<int> ExecuteAsync(
        CommandContext context, CliOptions options, CancellationToken cancellationToken)
    {
        var userConfigPath = context.ResolveUserConfigPath();
        var service        = new PersistentCommandRuleService(userConfigPath);

        return options.Subcommand switch
        {
            "list"          => await ListAsync(context, service, cancellationToken).ConfigureAwait(false),
            "add"           => await AddAsync(context, service, options, cancellationToken).ConfigureAwait(false),
            "edit"          => await EditAsync(context, service, options, cancellationToken).ConfigureAwait(false),
            "enable"        => await MutateByIdAsync(context, service, options, PersistentCommandRuleAction.Enable, cancellationToken).ConfigureAwait(false),
            "disable"       => await MutateByIdAsync(context, service, options, PersistentCommandRuleAction.Disable, cancellationToken).ConfigureAwait(false),
            "delete"        => await MutateByIdAsync(context, service, options, PersistentCommandRuleAction.Delete, cancellationToken).ConfigureAwait(false),
            "confirm"       => await MutateByIdAsync(context, service, options, PersistentCommandRuleAction.Confirm, cancellationToken).ConfigureAwait(false),
            "reset-invalid" => await ResetInvalidAsync(context, service, options, cancellationToken).ConfigureAwait(false),
            "reset-revocation-ledger" => await ResetRevocationLedgerAsync(context, service, options,
                                                                         cancellationToken).ConfigureAwait(false),
            _ => throw new CliUsageException($"Unknown rules subcommand '{options.Subcommand}'.", HelpText.Rules)
        };
    }

    private static async Task<int> ListAsync(
        CommandContext context, PersistentCommandRuleService service, CancellationToken cancellationToken)
    {
        var loaded = await service.LoadAsync(cancellationToken).ConfigureAwait(false);
        await context.Io.WriteLineAsync($"Rules file: {loaded.FilePath}", cancellationToken).ConfigureAwait(false);
        if (!loaded.IsValid)
        {
            var (summary, recovery) = loaded.FailureKind switch
            {
                PersistentCommandRuleLoadFailureKind.InvalidRulesFile =>
                    ("Rules file is invalid.", "Fix the JSON file or run 'tinyharness rules reset-invalid' to recover."),
                PersistentCommandRuleLoadFailureKind.RevocationLedgerUnreadable =>
                    ("The revocation ledger could not be loaded.",
                     "Run 'tinyharness rules reset-revocation-ledger' to repair it. " +
                     "The repair preserves rule definitions and requires reconfirmation in every configuration sharing this ledger."),
                _ => ("Could not load persistent command rules.", (string?)null)
            };

            await context.Io.WriteErrorLineAsync(
                $"{summary} All persistent rules are inactive. {loaded.FileError}",
                cancellationToken).ConfigureAwait(false);
            if (recovery is not null)
                await context.Io.WriteLineAsync(recovery, cancellationToken).ConfigureAwait(false);
            return 1;
        }

        await context.Io.WriteLineAsync($"File revision: {loaded.FileRevision}", cancellationToken).ConfigureAwait(false);
        if (loaded.Entries.Count == 0)
        {
            await context.Io.WriteLineAsync("(no persistent command rules saved)", cancellationToken).ConfigureAwait(false);
            return 0;
        }

        foreach (var entry in loaded.Entries)
        {
            var r = entry.Rule;
            await context.Io.WriteLineAsync(
                $"- {r.Id} [{entry.Status}] enabled={r.Enabled} match={PersistentCommandRuleStore.MatchToString(r.Match)}",
                cancellationToken).ConfigureAwait(false);
            await context.Io.WriteLineAsync($"    workspace : {r.WorkspaceRoot} (cwd: {r.WorkingDirectory})",
                                            cancellationToken).ConfigureAwait(false);
            await context.Io.WriteLineAsync($"    executable: {r.Executable}", cancellationToken).ConfigureAwait(false);
            await context.Io.WriteLineAsync($"    arguments : {PersistentCommandRuleStore.FormatArgumentsJson(r.Arguments)}",
                                            cancellationToken).ConfigureAwait(false);
            await context.Io.WriteLineAsync($"    revision  : {entry.Revision}", cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(entry.Diagnostic))
                await context.Io.WriteLineAsync($"    note      : {entry.Diagnostic}", cancellationToken)
                             .ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> AddAsync(
        CommandContext context, PersistentCommandRuleService service, CliOptions options,
        CancellationToken cancellationToken)
    {
        var id            = options.Primary ?? throw new CliUsageException("rules add requires <id>.", HelpText.Rules);
        var rawWorkspace     = options.RuleWorkspace ?? context.ResolveWorkingDirectory();
        var workingDirectory = options.RuleWorkingDirectory ?? ".";
        var rawExecutable    = options.RuleExecutable
                            ?? throw new CliUsageException("rules add requires --executable <path-or-name>.", HelpText.Rules);

        var resolvedWorkingDir = Path.GetFullPath(Path.Combine(rawWorkspace, workingDirectory));
        if (!PersistentCommandExecutableResolver.TryResolve(rawExecutable, resolvedWorkingDir, out var resolvedExec, out var error) ||
            resolvedExec is null)
            throw new InvalidDataException(error ?? $"Executable '{rawExecutable}' could not be resolved.");

        var match = PersistentCommandRuleStore.ParseMatch(options.RuleMatch ?? "exact", "--match");
        var candidate = new PersistentCommandRule
        {
            Id               = id,
            Enabled          = options.RuleEnabled ?? true,
            Decision         = PersistentCommandRule.AllowDecision,
            ExecutionScope   = PersistentCommandRule.HostScope,
            WorkspaceRoot    = rawWorkspace,
            WorkingDirectory = options.RuleWorkingDirectory ?? ".",
            Executable       = resolvedExec.Path,
            Match            = match,
            Arguments        = options.RuleArguments ?? []
        };

        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, id, candidate, null,
                                                          "cli-rules", cancellationToken).ConfigureAwait(false);
        return await ConfirmAndCommitAsync(context, service, proposal, options.AssumeYes, cancellationToken)
           .ConfigureAwait(false);
    }

    private static async Task<int> EditAsync(
        CommandContext context, PersistentCommandRuleService service, CliOptions options,
        CancellationToken cancellationToken)
    {
        var id     = options.Primary ?? throw new CliUsageException("rules edit requires <id>.", HelpText.Rules);
        var loaded = await service.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!loaded.IsValid)
            throw new InvalidDataException($"Cannot edit rules while file is invalid: {loaded.FileError}");

        var workspace = options.RuleWorkspace ?? context.ResolveWorkingDirectory();
        var existing = loaded.Entries.FirstOrDefault(e => e.Rule.Id == id && e.Rule.InWorkspace(workspace))?.Rule
                    ?? throw new InvalidDataException($"Command rule '{id}' does not exist.");

        var workspaceRoot    = options.RuleWorkspace ?? existing.WorkspaceRoot;
        var workingDirectory = options.RuleWorkingDirectory ?? existing.WorkingDirectory;
        var executable       = existing.Executable;
        if (!string.IsNullOrWhiteSpace(options.RuleExecutable))
        {
            var resolvedWorkingDir = Path.GetFullPath(Path.Combine(workspaceRoot, workingDirectory));
            if (!PersistentCommandExecutableResolver.TryResolve(options.RuleExecutable, resolvedWorkingDir,
                                                                out var resolvedExec, out var error) ||
                resolvedExec is null)
                throw new InvalidDataException(error ?? $"Executable '{options.RuleExecutable}' could not be resolved.");
            executable = resolvedExec.Path;
        }

        var match = options.RuleMatch is null
            ? existing.Match
            : PersistentCommandRuleStore.ParseMatch(options.RuleMatch, "--match");

        var candidate = existing with
        {
            Enabled          = options.RuleEnabled ?? existing.Enabled,
            WorkspaceRoot    = workspaceRoot,
            WorkingDirectory = options.RuleWorkingDirectory ?? existing.WorkingDirectory,
            Executable       = executable,
            Match            = match,
            Arguments        = options.RuleArguments ?? existing.Arguments
        };

        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Update, id, candidate,
                                                          loaded.FileRevision, "cli-rules", cancellationToken)
                                    .ConfigureAwait(false);
        return await ConfirmAndCommitAsync(context, service, proposal, options.AssumeYes, cancellationToken)
           .ConfigureAwait(false);
    }

    private static async Task<int> MutateByIdAsync(
        CommandContext context, PersistentCommandRuleService service, CliOptions options,
        PersistentCommandRuleAction action, CancellationToken cancellationToken)
    {
        var id = options.Primary ?? throw new CliUsageException($"rules {options.Subcommand} requires <id>.", HelpText.Rules);
        var proposal = await service.PrepareInWorkspaceAsync(options.RuleWorkspace ?? context.ResolveWorkingDirectory(),
                                                                action, id, null, null, "cli-rules", cancellationToken)
                                    .ConfigureAwait(false);
        return await ConfirmAndCommitAsync(context, service, proposal, options.AssumeYes, cancellationToken)
           .ConfigureAwait(false);
    }

    private static async Task<int> ResetInvalidAsync(
        CommandContext context, PersistentCommandRuleService service, CliOptions options,
        CancellationToken cancellationToken)
    {
        var proposal = await service.PrepareResetInvalidProposalAsync("cli-rules", cancellationToken)
                                    .ConfigureAwait(false);
        await context.Io.WriteLineAsync(
            $"This will reset '{proposal.FilePath}' to an empty rule set and revoke all rule confirmations.",
            cancellationToken).ConfigureAwait(false);
        await context.Io.WriteLineAsync($"  observed error: {proposal.ObservedFileError}", cancellationToken)
                     .ConfigureAwait(false);
        await context.Io.WriteLineAsync($"  snapshot hash : {proposal.ObservedContentHash}", cancellationToken)
                     .ConfigureAwait(false);
        if (!options.AssumeYes)
        {
            if (!context.Io.IsInteractive)
            {
                await context.Io.WriteErrorLineAsync(
                    "Confirmation required; re-run interactively or pass --yes.",
                    cancellationToken).ConfigureAwait(false);
                return 1;
            }

            await context.Io.WriteAsync("Confirm reset? [y/N]: ", cancellationToken).ConfigureAwait(false);
            var answer = await context.Io.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (answer?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            {
                await context.Io.WriteLineAsync("Cancelled; rules file was not modified.", cancellationToken)
                             .ConfigureAwait(false);
                return 1;
            }
        }

        var result = await service.ResetInvalidFileAsync(proposal, cancellationToken).ConfigureAwait(false);
        await context.Io.WriteLineAsync($"Reset complete. File revision: {result.FileRevision}", cancellationToken)
                     .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.AuditWarning))
            await context.Io.WriteErrorLineAsync($"Audit warning: {result.AuditWarning}", cancellationToken)
                         .ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    ///     <para>
    ///         说明修复会撤销共用该账本的所有配置中的旧确认，并在用户确认后调用可信服务。
    ///     </para>
    ///     <para>
    ///         Explains that repair invalidates old confirmations across configurations sharing the ledger and
    ///         invokes the trusted service after user confirmation.
    ///     </para>
    /// </summary>
    private static async Task<int> ResetRevocationLedgerAsync(
        CommandContext context, PersistentCommandRuleService service, CliOptions options,
        CancellationToken cancellationToken)
    {
        var (ledger, ledgerError) = PersistentCommandRuleStore.ReadRevocationLedgerState(service.RulesFilePath);
        if (ledger is not null)
        {
            await context.Io.WriteLineAsync("Revocation ledger is readable; nothing to repair.", cancellationToken)
                         .ConfigureAwait(false);
            return 0;
        }

        await context.Io.WriteLineAsync(
            $"This repairs the shared revocation ledger '{PersistentCommandRuleStore.GetRevocationLedgerPath(service.RulesFilePath)}'.",
            cancellationToken).ConfigureAwait(false);
        await context.Io.WriteLineAsync($"  observed error: {ledgerError}", cancellationToken).ConfigureAwait(false);
        await context.Io.WriteLineAsync(
            "  After clearing confirmations in the selected configuration, repair replaces the ledger atomically. " +
            "Every configuration sharing this ledger must confirm its rules again. Rule definitions are preserved.",
            cancellationToken).ConfigureAwait(false);
        if (!options.AssumeYes)
        {
            if (!context.Io.IsInteractive)
            {
                await context.Io.WriteErrorLineAsync(
                    "Confirmation required; re-run interactively or pass --yes.",
                    cancellationToken).ConfigureAwait(false);
                return 1;
            }

            await context.Io.WriteAsync("Confirm ledger repair? [y/N]: ", cancellationToken).ConfigureAwait(false);
            var answer = await context.Io.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (answer?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            {
                await context.Io.WriteLineAsync("Cancelled; ledger was not modified.", cancellationToken)
                             .ConfigureAwait(false);
                return 1;
            }
        }

        var result = await service.ResetRevocationLedgerAsync("cli-rules", cancellationToken).ConfigureAwait(false);
        await context.Io.WriteLineAsync("Revocation ledger repaired.", cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.AuditWarning))
            await context.Io.WriteErrorLineAsync($"Audit warning: {result.AuditWarning}", cancellationToken)
                         .ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ConfirmAndCommitAsync(
        CommandContext context, PersistentCommandRuleService service, PersistentCommandRuleProposal proposal,
        bool assumeYes, CancellationToken cancellationToken)
    {
        foreach (var line in proposal.DiffLines)
            await context.Io.WriteLineAsync(line, cancellationToken).ConfigureAwait(false);
        foreach (var fact in proposal.RiskFacts)
            await context.Io.WriteLineAsync("  " + fact, cancellationToken).ConfigureAwait(false);

        if (proposal.RequiresConfirmation && !assumeYes)
        {
            if (!context.Io.IsInteractive)
            {
                await context.Io.WriteErrorLineAsync(
                    "Interactive confirmation is required to activate or widen a persistent host rule; pass --yes to confirm non-interactively.",
                    cancellationToken).ConfigureAwait(false);
                return 1;
            }

            await context.Io.WriteAsync("Confirm and save this rule? [y/N]: ", cancellationToken).ConfigureAwait(false);
            var answer = await context.Io.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (answer?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            {
                await context.Io.WriteLineAsync("Cancelled; rules were not modified.", cancellationToken)
                             .ConfigureAwait(false);
                return 1;
            }
        }

        var committed = await service.CommitProposalAsync(proposal, cancellationToken).ConfigureAwait(false);
        await context.Io.WriteLineAsync(
            $"Committed: rule='{committed.RuleId}' action={committed.Action} status={committed.Status?.ToString() ?? "Deleted"} " +
            $"ruleRevision={committed.RuleRevision ?? "none"} fileRevision={committed.FileRevision}",
            cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(committed.AuditWarning))
            await context.Io.WriteErrorLineAsync($"Audit warning: {committed.AuditWarning}", cancellationToken)
                         .ConfigureAwait(false);
        return 0;
    }
}
