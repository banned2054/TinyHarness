using System.Text.Json;
using NUnit.Framework;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

[TestFixture]
public sealed class PersistentCommandRuleDispatchRegressionTests
{
    [TestCase(true, "latest revision")]
    [TestCase(false, "already exists in the current workspace")]
    public async Task RuleProposalReportsConflictBeforeApproval(bool stale, string expected)
    {
        using var root = new TestTempDir();
        var (workspace, _, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "approved target");
        var tool = CreateWritableAccess(workspace).Guard(() => new ManageCommandRulesTool(rules, workspace.Root));
        var args = await RuleChangeArgumentsAsync(rules, executable);
        var prompts = 0;
        var approver = new Approver(_ =>
        {
            prompts++;
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        });
        var first = CreateLoop(ScriptTool(tool.Definition.Name, args), tool, CreateEngine(workspace, rules), approver);
        await first.RunTurnAsync("system", "create", CancellationToken.None);
        if (!stale) args = await RuleChangeArgumentsAsync(rules, executable);
        var model = ScriptTool(tool.Definition.Name, args);
        var second = CreateLoop(model, tool, CreateEngine(workspace, rules), approver);
        await second.RunTurnAsync("system", "repeat", CancellationToken.None);
        Assert.That(prompts, Is.EqualTo(1));
        Assert.That(LastToolMessage(model), Does.Contain(expected));
    }

    [TestCase("unchanged", true)]
    [TestCase("workspace revision", false)]
    [TestCase("target content", false)]
    public async Task GuardedModelRuleChange_CommitsOnlyTheApprovedDiff(string change, bool shouldCommit)
    {
        using var root = new TestTempDir();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "approved target");
        var access = CreateWritableAccess(workspace);
        var tool = access.Guard(() => new ManageCommandRulesTool(rules, workspace.Root));
        var args = await RuleChangeArgumentsAsync(rules, executable);
        var model = ScriptTool(tool.Definition.Name, args);
        var prompts = 0;
        var approver = new Approver(request =>
        {
            prompts++;
            Assert.That(request.RequireHumanApproval, Is.True);
            Assert.That(request.DisplayNotes, Has.Some.Contains("+ 新程序"));
            Assert.That(File.Exists(rules.RulesFilePath), Is.False);
            if (change == "workspace revision") access.SetReadOnly(false);
            if (change == "target content") File.WriteAllText(executable, "changed target");
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        });

        var loop = CreateLoop(model, tool, CreateEngine(workspace, rules), approver);
        var result = await loop.RunTurnAsync("system", "change the rule", CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(prompts, Is.EqualTo(1));
        Assert.That(File.Exists(rules.RulesFilePath), Is.EqualTo(shouldCommit));
        Assert.That(File.Exists(configPath), Is.EqualTo(shouldCommit));
        if (shouldCommit)
        {
            var entry = (await rules.LoadAsync(CancellationToken.None)).Entries.Single();
            Assert.That(entry.Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
            Assert.That(entry.Rule.Id, Is.EqualTo("probe-rule"));
            Assert.That(entry.Rule.Arguments, Is.EqualTo(new[] { "--version" }));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RuleMutation_DefaultExecutionRequiresConfirmationEvenWithCurrentRevision(bool guarded)
    {
        using var root = new TestTempDir();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "approved target");
        ITool ruleTool = new ManageCommandRulesTool(rules, workspace.Root);
        var tool = guarded ? CreateWritableAccess(workspace).Guard(() => ruleTool) : ruleTool;
        var prep = await tool.PrepareAsync(new ChatToolCall("rule-call", tool.Definition.Name,
                                                           await RuleChangeArgumentsAsync(rules, executable)),
                                           CancellationToken.None);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => tool.ExecuteAsync(prep, CancellationToken.None));

        Assert.That(error!.Message, Does.Contain("human-confirmed"));
        Assert.That(File.Exists(configPath), Is.False);
        Assert.That(File.Exists(rules.RulesFilePath), Is.False);
    }

    [Test]
    public async Task HostDirect_MissingIdentityDoesNotPromptOrDispatch()
    {
        using var root = new TestTempDir();
        var (workspace, _, _) = CreateRuleWorkspace(root);
        var backend = new RecordingBackend();
        var tool = CreateGuardedShell(workspace, backend);
        var model = ScriptTool("shell", HostDirectArguments(Path.Combine(workspace.Root, "missing.exe")));
        var prompts = 0;
        var loop = CreateLoop(model, tool, CreateEngine(workspace), new Approver(_ =>
        {
            prompts++;
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        }));

        var result = await loop.RunTurnAsync("system", "run the command", CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(prompts, Is.Zero);
        Assert.That(backend.Execution, Is.Null);
        Assert.That(LastToolMessage(model), Does.Contain("target could not be verified"));
    }

    [TestCase("powershell")]
    [TestCase("cmd")]
    public async Task HostShell_KeepsOrdinaryApprovalWithoutOfferingRuleSave(string flavor)
    {
        if (flavor == "cmd" && !OperatingSystem.IsWindows()) Assert.Ignore("cmd requires Windows.");

        using var root = new TestTempDir();
        var (workspace, _, rules) = CreateRuleWorkspace(root);
        var backend = new RecordingBackend();
        var tool = CreateGuardedShell(workspace, backend);
        var model = ScriptTool("shell", JsonSerializer.Serialize(new
        {
            mode = "shell",
            executionScope = "host",
            shell = flavor,
            command = "echo probe"
        }));
        var prompts = 0;
        var loop = CreateLoop(model, tool, CreateEngine(workspace, rules), new Approver(request =>
        {
            prompts++;
            Assert.That(request.AllowedScopes, Is.EqualTo(new[] { GrantScope.SingleOperation }));
            Assert.That(request.CanSavePersistentRule, Is.False);
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        }));

        var result = await loop.RunTurnAsync("system", "run the shell command", CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(prompts, Is.EqualTo(1));
        Assert.That(backend.Execution?.IsDirectInvocation, Is.False);
        Assert.That(backend.Binding, Is.Null);
        Assert.That(File.Exists(rules.RulesFilePath), Is.False);
    }

    [Test]
    public async Task HostDirect_AiSingleApprovalDispatchesWithVerifiedIdentity()
    {
        using var root = new TestTempDir();
        var (workspace, _, _) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        var backend = new RecordingBackend();
        var tool = CreateGuardedShell(workspace, backend);
        var model = ScriptTool("shell", HostDirectArguments(executable));
        var reviewer = new AllowingReviewer();
        var humanPrompts = 0;
        var approval = new AiRoutedApprovalProvider(new Approver(_ =>
        {
            humanPrompts++;
            return ApprovalResolution.Denied("unexpected human fallback");
        }), reviewer, () => SessionApprovalMode.AIAutoReview, () => new ApprovalContext([]));
        var loop = CreateLoop(model, tool, CreateEngine(workspace), approval);

        var result = await loop.RunTurnAsync("system", "run the command", CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(reviewer.Calls, Is.EqualTo(1));
        Assert.That(humanPrompts, Is.Zero);
        Assert.That(backend.Execution?.IsDirectInvocation, Is.True);
        Assert.That(backend.Binding?.ResolvedExecutable, Is.EqualTo(executable));
        Assert.That(backend.Binding?.ExecutableSha256, Does.StartWith("sha256:"));
    }

    [TestCase("unchanged", AgentStatus.Completed)]
    [TestCase("instructions", AgentStatus.Failed)]
    [TestCase("amendment", AgentStatus.Completed)]
    public async Task MatchedRule_RechecksBeforeLaunchingUnderRuleLock(string change, AgentStatus expectedStatus)
    {
        using var root = new TestTempDir();
        var (workspace, _, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        await SaveProbeRuleAsync(rules, workspace, executable);
        var lockPath = PersistentCommandRuleStore.GetLockFilePath(rules.RulesFilePath);
        var lockHeldAtLaunch = false;
        var backend = new RecordingBackend(() => lockHeldAtLaunch = IsLocked(lockPath));
        var tool = CreateGuardedShell(workspace, backend);
        var model = ScriptTool("shell", HostDirectArguments(executable));
        var run = new SessionRun("run", "session", "turn");
        var applied = 0;
        using var control = new SessionRunControl(run, (_, _) =>
        {
            applied++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        control.Ready();
        var lockedCheckObserved = false;
        var boundary = new DispatchInstructionBoundary(async token =>
        {
            if (!IsLocked(lockPath)) return Unchanged;
            lockedCheckObserved = true;
            if (change == "instructions")
                return new InstructionBoundaryCheck(InstructionBoundaryStatus.Updated, null, "updated", null);
            if (change == "amendment")
                await EnqueueAmendmentAsync(control, run, token);
            return Unchanged;
        });
        var prompts = 0;
        var loop = CreateLoop(model, tool, CreateEngine(workspace, rules), new Approver(_ =>
        {
            prompts++;
            return ApprovalResolution.Denied("the rule was expected to match");
        }), boundary, control);

        var result = await loop.RunTurnAsync("system", "run the command", CancellationToken.None);

        var shouldLaunch = change == "unchanged";
        Assert.That(result.Status, Is.EqualTo(expectedStatus), result.Error);
        Assert.That(prompts, Is.Zero);
        Assert.That(lockedCheckObserved, Is.True);
        Assert.That(backend.Execution is not null, Is.EqualTo(shouldLaunch));
        Assert.That(lockHeldAtLaunch, Is.EqualTo(shouldLaunch));
        Assert.That(IsLocked(lockPath), Is.False);
        Assert.That(result.ToolExecutions, Is.EqualTo(shouldLaunch ? 1 : 0));
        Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(shouldLaunch
            ? ToolCallExecutionState.ConfirmedResult
            : ToolCallExecutionState.KnownNotStarted));
        Assert.That(applied, Is.EqualTo(change == "amendment" ? 1 : 0));
        if (change == "amendment")
            Assert.That(LastToolMessage(model), Does.Contain("user amendment"));
        if (change == "instructions")
            Assert.That(result.Error, Does.Contain("project instructions changed"));
    }

    [TestCase("create", "unchanged", true)]
    [TestCase("create", "instructions", false)]
    [TestCase("create", "amendment", false)]
    [TestCase("create", "authorization", true)]
    [TestCase("create", "denial", true)]
    [TestCase("create", "workspace", true)]
    [TestCase("create", "cancel", true)]
    [TestCase("disable", "instructions", true)]
    [TestCase("delete", "amendment", true)]
    [TestCase("delete", "cancel", true)]
    [TestCase("delete", "unchanged", true)]
    public async Task ModelRuleChange_RechecksAtLockedCommitBoundary(string action, string change, bool afterTempWrite)
    {
        using var root = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        var lockPath = PersistentCommandRuleStore.GetLockFilePath(rules.RulesFilePath);
        const string previousRevocation = "previously-revoked";
        var revoking = action is "disable" or "delete";
        string? confirmationId = null;
        if (revoking)
        {
            confirmationId = (await SaveProbeRuleAsync(rules, workspace, executable)).ConfirmationId;
            Assert.That(confirmationId, Is.Not.Null);
            await using (await rules.AcquireExecutionLockAsync(CancellationToken.None))
                await PersistentCommandRuleStore.AppendRevocationsLockedAsync(
                    rules.RulesFilePath, [previousRevocation], CancellationToken.None);
        }

        var before = await rules.LoadAsync(CancellationToken.None);
        var configBefore = revoking ? await File.ReadAllTextAsync(configPath) : null;
        var rulesBefore = revoking ? await File.ReadAllTextAsync(rules.RulesFilePath) : null;
        var access = CreateWritableAccess(workspace);
        var tool = access.Guard(() => new ManageCommandRulesTool(rules, workspace.Root));
        var args = revoking
            ? JsonSerializer.Serialize(new { action, ruleId = "probe-rule", expectedRevision = before.FileRevision })
            : await RuleChangeArgumentsAsync(rules, executable);
        var model = ScriptTool(tool.Definition.Name, args);
        var engine = CreateEngine(workspace, rules);
        var run = new SessionRun("run", "session", "turn");
        var applied = 0;
        using var control = new SessionRunControl(run, (_, _) =>
        {
            applied++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        control.Ready();
        var stagePattern = Path.GetFileName(rules.RulesFilePath) + ".tmp-*";
        var lockedCheckObserved = false;
        var stagedCheckObserved = false;
        ToolPreparation? approvedPreparation = null;
        var boundary = new DispatchInstructionBoundary(async token =>
        {
            if (!IsLocked(lockPath)) return Unchanged;
            lockedCheckObserved = true;
            var staged = Directory.EnumerateFiles(rules.RulesDirectory, stagePattern).Any();
            if (staged != afterTempWrite) return Unchanged;
            stagedCheckObserved = staged;
            if (staged && revoking)
            {
                var (ids, error) = PersistentCommandRuleStore.ReadRevocationLedger(rules.RulesFilePath);
                Assert.That(error, Is.Null);
                Assert.That(ids, Is.EquivalentTo(new[] { previousRevocation, confirmationId }));
            }

            switch (change)
            {
                case "instructions":
                    return new InstructionBoundaryCheck(InstructionBoundaryStatus.Updated, null, "updated", null);
                case "amendment":
                    await EnqueueAmendmentAsync(control, run, token);
                    break;
                case "authorization":
                    engine.RevokeGrants();
                    break;
                case "denial":
                    engine.RecordDenial(approvedPreparation!);
                    break;
                case "workspace":
                    access.SetReadOnly(false);
                    break;
                case "cancel":
                    cancellation.Cancel();
                    break;
            }
            return Unchanged;
        });
        var prompts = 0;
        var loop = CreateLoop(model, tool, engine, new Approver(request =>
        {
            prompts++;
            Assert.That(request.RequireHumanApproval, Is.True);
            approvedPreparation = request.Preparation;
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        }), boundary, control);

        var result = await loop.RunTurnAsync("system", "change the command rule", cancellation.Token);

        Assert.That(prompts, Is.EqualTo(1));
        Assert.That(lockedCheckObserved, Is.True);
        Assert.That(stagedCheckObserved, Is.EqualTo(afterTempWrite));
        Assert.That(IsLocked(lockPath), Is.False);
        Assert.That(Directory.EnumerateFiles(rules.RulesDirectory, stagePattern), Is.Empty);
        var shouldCommit = change == "unchanged";
        if (revoking)
        {
            var (ids, error) = PersistentCommandRuleStore.ReadRevocationLedger(rules.RulesFilePath);
            Assert.That(error, Is.Null);
            Assert.That(ids, Is.EquivalentTo(shouldCommit
                ? new[] { previousRevocation, confirmationId }
                : new[] { previousRevocation }));
            if (!shouldCommit)
            {
                Assert.That(await File.ReadAllTextAsync(rules.RulesFilePath), Is.EqualTo(rulesBefore));
                Assert.That(await File.ReadAllTextAsync(configPath), Is.EqualTo(configBefore));
            }
        }
        else
        {
            Assert.That(File.Exists(rules.RulesFilePath), Is.EqualTo(shouldCommit));
            Assert.That(File.Exists(configPath), Is.EqualTo(shouldCommit));
        }

        var after = await rules.LoadAsync(CancellationToken.None);
        if (shouldCommit)
        {
            Assert.That(after.FileRevision, Is.Not.EqualTo(before.FileRevision));
            if (revoking)
                Assert.That(after.Entries, Is.Empty);
            else
                Assert.That(after.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
        }
        else
        {
            Assert.That(after.FileRevision, Is.EqualTo(before.FileRevision));
            if (revoking)
                Assert.That(after.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
        }

        var expectedStatus = change switch
        {
            "instructions" => AgentStatus.Failed,
            "cancel" => AgentStatus.Cancelled,
            _ => AgentStatus.Completed
        };
        Assert.That(result.Status, Is.EqualTo(expectedStatus), result.Error);
        Assert.That(applied, Is.EqualTo(change == "amendment" ? 1 : 0));
        if (change is "instructions" or "amendment" or "cancel")
        {
            Assert.That(result.ToolExecutions, Is.Zero);
            Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        }

        if (change == "amendment")
            Assert.That(LastToolMessage(model), Does.Contain("user amendment"));
        if (change == "instructions")
            Assert.That(result.Error, Does.Contain("project instructions changed"));
        if (change == "authorization")
            Assert.That(LastToolMessage(model), Does.Contain("Authorization invalidated"));
        if (change == "denial")
            Assert.That(LastToolMessage(model), Does.Contain("Previously denied"));
        if (change == "workspace")
            Assert.That(LastToolMessage(model), Does.Contain("Workspace access changed"));
    }

    [TestCase("instructions", false)]
    [TestCase("composition", false)]
    [TestCase("amendment", false)]
    [TestCase("instructions", true)]
    [TestCase("composition", true)]
    [TestCase("amendment", true)]
    public async Task ApproveAndSave_RechecksWhileHoldingRuleLockBeforeWriting(string change, bool afterTempWrite)
    {
        using var root = new TestTempDir();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        var backend = new RecordingBackend();
        var tool = CreateGuardedShell(workspace, backend);
        var model = ScriptTool("shell", HostDirectArguments(executable));
        var run = new SessionRun("run", "session", "turn");
        var applied = 0;
        using var control = new SessionRunControl(run, (_, _) =>
        {
            applied++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        control.Ready();
        var lockedCheckObserved = false;
        var stagedCheckObserved = false;
        var dispatchBecameStale = false;
        var lockPath = PersistentCommandRuleStore.GetLockFilePath(rules.RulesFilePath);
        var stagingPattern = Path.GetFileName(rules.RulesFilePath) + ".tmp-*";
        var boundary = new DispatchInstructionBoundary(async token =>
        {
            if (!IsLocked(lockPath)) return Unchanged;
            Assert.That(File.Exists(rules.RulesFilePath), Is.False);
            Assert.That(File.Exists(configPath), Is.False);

            var stagedPath = Directory.EnumerateFiles(rules.RulesDirectory, stagingPattern).SingleOrDefault();
            if (stagedPath is null) lockedCheckObserved = true;
            if ((stagedPath is not null) != afterTempWrite) return Unchanged;
            if (stagedPath is not null)
            {
                var content = await File.ReadAllTextAsync(stagedPath, token);
                Assert.That(content, Does.Contain("--version"));
                stagedCheckObserved = true;
            }

            dispatchBecameStale = true;
            if (change == "instructions")
                return new InstructionBoundaryCheck(InstructionBoundaryStatus.Updated, null, "updated", null);
            if (change == "amendment")
                await EnqueueAmendmentAsync(control, run, token);
            return Unchanged;
        });
        var loop = CreateLoop(model, tool, CreateEngine(workspace, rules), new Approver(request =>
        {
            Assert.That(request.CanSavePersistentRule, Is.True);
            return ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact);
        }), boundary, control, () => dispatchBecameStale && change == "composition"
            ? "Permission composition changed."
            : null);

        var result = await loop.RunTurnAsync("system", "approve and save", CancellationToken.None);

        Assert.That(lockedCheckObserved, Is.True);
        Assert.That(stagedCheckObserved, Is.EqualTo(afterTempWrite));
        Assert.That(backend.Execution, Is.Null);
        Assert.That(File.Exists(rules.RulesFilePath), Is.False);
        Assert.That(File.Exists(configPath), Is.False);
        Assert.That(Directory.EnumerateFiles(rules.RulesDirectory, stagingPattern), Is.Empty);
        Assert.That(IsLocked(lockPath), Is.False);
        Assert.That(result.ToolExecutions, Is.Zero);
        if (change == "amendment")
        {
            Assert.That(applied, Is.EqualTo(1));
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
            Assert.That(LastToolMessage(model), Does.Contain("user amendment"));
        }
        else
        {
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(result.Error, Does.Contain(change));
        }
    }

    [TestCase("approve and save", "amendment")]
    [TestCase("approve and save", "cancel")]
    [TestCase("approve and save", "denial")]
    [TestCase("approve and save", "inspection")]
    [TestCase("approve and save", "rules edit")]
    [TestCase("approve and save", "config edit")]
    [TestCase("approve and save", "unchanged")]
    [TestCase("model update", "instructions")]
    [TestCase("model update", "amendment")]
    public async Task ActivationGuard_RechecksWithBothDefinitionAndStagedConfigOnDisk(string entry, string change)
    {
        using var root = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "approved target");
        var backend = new RecordingBackend();
        var update = entry == "model update";
        PersistentCommandRuleCommitResult? prior = null;
        if (update)
        {
            prior = await SaveProbeRuleAsync(rules, workspace, executable);
            var original = await File.ReadAllTextAsync(rules.RulesFilePath);
            await File.WriteAllTextAsync(rules.RulesFilePath, "  " + original);
        }

        var originalRules = update ? await File.ReadAllBytesAsync(rules.RulesFilePath) : null;
        var originalConfig = update ? await File.ReadAllBytesAsync(configPath) : null;
        var access = CreateWritableAccess(workspace);
        var tool = update
            ? access.Guard(() => new ManageCommandRulesTool(rules, workspace.Root))
            : CreateGuardedShell(workspace, backend);
        var args = update
            ? JsonSerializer.Serialize(new
            {
                action = "update", ruleId = prior!.RuleId, expectedRevision = prior.FileRevision, executable,
                arguments = new[] { "--info" }
            })
            : HostDirectArguments(executable);
        var model = ScriptTool(tool.Definition.Name, args);
        var run = new SessionRun("run", "session", "turn");
        var amendments = 0;
        using var control = new SessionRunControl(run, (_, _) =>
        {
            amendments++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        control.Ready();
        var configDirectory = Path.GetDirectoryName(configPath)!;
        var configTempPattern = Path.GetFileName(configPath) + ".tmp-*";
        var configStageSeen = false;
        var engine = CreateEngine(workspace, rules);
        ToolPreparation? approvedPreparation = null;
        long approvedRevision = 0;
        const string externalConfig = "{ \"outsideEdit\": true }";
        string? externalRules = null;
        var boundary = new DispatchInstructionBoundary(async token =>
        {
            var stagedPath = Directory.EnumerateFiles(configDirectory, configTempPattern).SingleOrDefault();
            if (stagedPath is null) return Unchanged;

            configStageSeen = true;
            Assert.That(IsLocked(configPath + UserConfigStore.SaveLockSuffix), Is.True);
            Assert.That(IsLocked(PersistentCommandRuleStore.GetLockFilePath(rules.RulesFilePath)), Is.True);
            var definition = await File.ReadAllTextAsync(rules.RulesFilePath, token);
            Assert.That(definition, Does.Contain(update ? "--info" : "--version"));
            Assert.That(await File.ReadAllTextAsync(stagedPath, token), Does.Contain("commandRuleConfirmations"));
            if (update)
                Assert.That(await File.ReadAllBytesAsync(configPath, token), Is.EqualTo(originalConfig));
            else
                Assert.That(File.Exists(configPath), Is.False);

            switch (change)
            {
                case "amendment":
                    await EnqueueAmendmentAsync(control, run, token);
                    break;
                case "cancel":
                    cancellation.Cancel();
                    break;
                case "denial":
                    engine.RecordDenial(approvedPreparation!);
                    Assert.That(engine.AuthorizationRevision, Is.EqualTo(approvedRevision));
                    break;
                case "inspection":
                    engine.SetNonReadOnlyBlock("new inspection requirement");
                    Assert.That(engine.AuthorizationRevision, Is.EqualTo(approvedRevision));
                    break;
                case "rules edit":
                    externalRules = definition + Environment.NewLine;
                    await File.WriteAllTextAsync(rules.RulesFilePath, externalRules, token);
                    break;
                case "config edit":
                    await File.WriteAllTextAsync(configPath, externalConfig, token);
                    break;
                case "instructions":
                    return new InstructionBoundaryCheck(InstructionBoundaryStatus.Updated, null, "updated", null);
            }
            return Unchanged;
        });
        var fingerprint = PermissionCompositionFingerprint.CreateEvaluator(configPath, workspace.Root, false, [], false);
        var originalFingerprint = fingerprint();
        var loop = CreateLoop(model, tool, engine, new Approver(request =>
        {
            Assert.That(update ? request.RequireHumanApproval : request.CanSavePersistentRule, Is.True);
            approvedPreparation = request.Preparation;
            approvedRevision = engine.AuthorizationRevision;
            return update
                ? ApprovalResolution.Granted(GrantScope.SingleOperation)
                : ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact);
        }), boundary, control, () => fingerprint() == originalFingerprint ? null : "Permission composition changed.");

        var result = await loop.RunTurnAsync("system", entry, cancellation.Token);

        Assert.That(configStageSeen, Is.True);
        Assert.That(Directory.EnumerateFiles(configDirectory, configTempPattern), Is.Empty);
        Assert.That(Directory.EnumerateFiles(rules.RulesDirectory, "*.tmp-*"), Is.Empty);
        Assert.That(IsLocked(configPath + UserConfigStore.SaveLockSuffix), Is.False);
        Assert.That(amendments, Is.EqualTo(change == "amendment" ? 1 : 0));
        Assert.That(backend.Execution is not null, Is.EqualTo(change == "unchanged"));
        var restarted = new PersistentCommandRuleService(configPath);
        var loaded = await restarted.LoadAsync(CancellationToken.None);
        switch (change)
        {
            case "unchanged":
                Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
                Assert.That(loaded.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
                break;
            case "instructions":
            case "amendment" when update:
                Assert.That(result.Status,
                            Is.EqualTo(change == "instructions" ? AgentStatus.Failed : AgentStatus.Completed),
                            result.Error);
                var interruption = change == "instructions" ? result.Error : LastToolMessage(model);
                Assert.That(interruption, Does.Contain("prior rule definition was restored"));
                Assert.That(result.ToolExecutions, Is.Zero);
                Assert.That(await File.ReadAllBytesAsync(rules.RulesFilePath), Is.EqualTo(originalRules));
                Assert.That(await File.ReadAllBytesAsync(configPath), Is.EqualTo(originalConfig));
                var active = loaded.Entries.Single();
                Assert.That(active.Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
                Assert.That(active.Confirmation?.ConfirmationId, Is.EqualTo(prior!.ConfirmationId));
                break;
            case "rules edit":
            case "config edit":
                Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
                Assert.That(LastToolMessage(model), Does.Contain("No new confirmation was published"));
                Assert.That(loaded.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
                if (externalRules is not null)
                    Assert.That(await File.ReadAllTextAsync(rules.RulesFilePath), Is.EqualTo(externalRules));
                if (change == "config edit")
                    Assert.That(await File.ReadAllTextAsync(configPath), Is.EqualTo(externalConfig));
                else
                    Assert.That(File.Exists(configPath), Is.False);
                break;
            case "denial":
            case "inspection":
                Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
                Assert.That(LastToolMessage(model), Does.Contain(change == "denial"
                    ? "Previously denied"
                    : "Blocked pending inspection"));
                Assert.That(loaded.Entries, Is.Empty);
                Assert.That(File.Exists(rules.RulesFilePath), Is.False);
                Assert.That(File.Exists(configPath), Is.False);
                break;
            default:
                Assert.That(result.Status, Is.EqualTo(change == "cancel" ? AgentStatus.Cancelled : AgentStatus.Completed), result.Error);
                Assert.That(result.ToolExecutions, Is.Zero);
                Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
                Assert.That(File.Exists(rules.RulesFilePath), Is.False);
                Assert.That(File.Exists(configPath), Is.False);
                Assert.That(loaded.Entries, Is.Empty);
                break;
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TrustedConfigReplacement_SerializesWithAmendmentAcceptance(bool submissionFirst)
    {
        using var root = new TestTempDir();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (_, configPath, _) = CreateRuleWorkspace(root);
        var run = new SessionRun("run", "session", "turn");
        using var control = new SessionRunControl(run, (_, _) => Task.CompletedTask, timeout.Token);
        control.Ready();
        var baseline = await UserConfigStore.LoadSnapshotAsync(configPath, timeout.Token, strictFileAccess: true);
        var persistCanComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attemptReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? submission = null;
        Task? save = null;
        var validationCompleted = false;
        try
        {
            if (submissionFirst)
                submission = EnqueueAmendmentAsync(control, run, timeout.Token,
                                                   () => persistCanComplete.Task.WaitAsync(timeout.Token));

            save = UserConfigStore.SaveWithActivationCheckAsync(configPath, baseline.Config, baseline,
                _ =>
                {
                    Assert.That(control.HasAmendments, Is.False);
                    validationCompleted = true;
                    return Task.CompletedTask;
                },
                () =>
                {
                    Assert.That(submissionFirst, Is.False);
                    submission = EnqueueAmendmentAsync(control, run, timeout.Token, () =>
                    {
                        Assert.That(File.Exists(configPath), Is.True);
                        return Task.CompletedTask;
                    });
                    Assert.That(submission.IsCompleted, Is.False);
                },
                timeout.Token,
                async (replace, token) =>
                {
                    Assert.That(validationCompleted, Is.True);
                    var commit = control.TryCommitBeforeAmendmentAsync(replace, token);
                    attemptReached.SetResult();
                    if (!await commit)
                        throw new InvalidDataException("A user amendment invalidated the dispatch plan.");
                });

            await attemptReached.Task.WaitAsync(timeout.Token);
            if (submissionFirst)
            {
                Assert.That(save.IsCompleted, Is.False);
                Assert.That(File.Exists(configPath), Is.False);
                persistCanComplete.SetResult();
                var failure = await TestAssert.ThrowsAsync<InvalidDataException>(() => save);
                Assert.That(failure.Message, Does.Contain("amendment invalidated"));
            }
            else
            {
                await save;
            }

            await submission!.WaitAsync(timeout.Token);
            Assert.That(control.HasAmendments, Is.True);
            Assert.That(File.Exists(configPath), Is.EqualTo(!submissionFirst));
            Assert.That(Directory.EnumerateFiles(Path.GetDirectoryName(configPath)!, "*.tmp-*"), Is.Empty);
        }
        finally
        {
            persistCanComplete.TrySetResult();
            if (save is not null) await save.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (submission is not null) await submission.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [TestCase("ledger")]
    [TestCase("instructions")]
    [TestCase("audit cancellation")]
    public async Task ApproveAndSave_StopsFirstLaunchButReportsAlreadyCommittedRule(string interruption)
    {
        using var root = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        var backend = new RecordingBackend();
        var tool = CreateGuardedShell(workspace, backend);
        var model = ScriptTool("shell", HostDirectArguments(executable));
        var sawPostCommitGuard = false;
        var boundary = new DispatchInstructionBoundary(async token =>
        {
            if (!File.Exists(configPath)) return Unchanged;

            sawPostCommitGuard = true;
            var config = await UserConfigStore.LoadAsync(configPath, token);
            var confirmation = config.Settings!.Permissions!.CommandRuleConfirmations!.Single();
            if (interruption == "instructions")
                return new InstructionBoundaryCheck(InstructionBoundaryStatus.Updated, null, "updated", null);
            if (interruption == "ledger")
                await PersistentCommandRuleStore.AppendRevocationsLockedAsync(rules.RulesFilePath,
                                                                               [confirmation.ConfirmationId], token);
            return Unchanged;
        });
        var approvalAudit = new RuleSaveRecorder((outcome, token) =>
        {
            if (interruption != "audit cancellation" || !outcome.Contains("saved persistent-rule", StringComparison.Ordinal))
                return;
            Assert.That(token.CanBeCanceled, Is.True);
            Assert.That(File.Exists(configPath), Is.True);
            cancellation.Cancel();
            Assert.That(token.IsCancellationRequested, Is.True);
            token.ThrowIfCancellationRequested();
        });
        var loop = CreateLoop(model, tool, CreateEngine(workspace, rules), new Approver(_ =>
            ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact)), boundary,
            recorder: approvalAudit);

        var result = await loop.RunTurnAsync("system", "approve and save", cancellation.Token);

        Assert.That(sawPostCommitGuard, Is.EqualTo(interruption != "audit cancellation"));
        Assert.That(backend.Execution, Is.Null);
        Assert.That(result.ToolExecutions, Is.EqualTo(1));
        Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        Assert.That(approvalAudit.Result?.Content, Does.Contain("was saved").And.Contain("command was not started"));
        Assert.That(IsLocked(PersistentCommandRuleStore.GetLockFilePath(rules.RulesFilePath)), Is.False);
        Assert.That(result.Status, Is.EqualTo(interruption switch
        {
            "instructions" => AgentStatus.Failed,
            "audit cancellation" => AgentStatus.Cancelled,
            _ => AgentStatus.Completed
        }), result.Error);
        var loaded = await rules.LoadAsync(CancellationToken.None);
        Assert.That(loaded.Entries.Single().Status, Is.EqualTo(interruption == "ledger"
            ? PersistentCommandRuleStatus.PendingConfirmation
            : PersistentCommandRuleStatus.Active));
    }

    [TestCase("launch failure")]
    [TestCase("nonzero exit")]
    [TestCase("cancellation")]
    public async Task ApproveAndSave_DistinguishesBackendLaunchFailureFromExecutionOutcome(string outcome)
    {
        using var root = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "approved target");
        const string launchError = "Executable identity changed before process launch.";
        var backend = new RecordingBackend(() =>
        {
            if (outcome == "launch failure")
            {
                Assert.That(File.Exists(configPath), Is.True);
                throw new ProcessExecutionStartException(launchError, new InvalidDataException(launchError));
            }

            if (outcome != "cancellation") return;
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        }, exitCode: 23);
        var tool = CreateGuardedShell(workspace, backend);
        var model = ScriptTool("shell", HostDirectArguments(executable));
        var recorder = new RuleSaveRecorder((_, _) => { });
        var loop = CreateLoop(model, tool, CreateEngine(workspace, rules), new Approver(_ =>
            ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact)), recorder: recorder);

        var result = await loop.RunTurnAsync("system", "approve and save", cancellation.Token);

        var restarted = new PersistentCommandRuleService(configPath);
        var loaded = await restarted.LoadAsync(CancellationToken.None);
        Assert.That(loaded.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
        Assert.That(IsLocked(PersistentCommandRuleStore.GetLockFilePath(rules.RulesFilePath)), Is.False);
        Assert.That(backend.Execution, Is.Not.Null);
        Assert.That(backend.Binding, Is.Not.Null);
        Assert.That(result.Status, Is.EqualTo(outcome == "cancellation" ? AgentStatus.Cancelled : AgentStatus.Completed),
                    result.Error);
        if (outcome == "cancellation")
        {
            Assert.That(recorder.Result, Is.Null);
            return;
        }

        Assert.That(result.ToolExecutions, Is.EqualTo(1));
        Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        Assert.That(recorder.Result?.Succeeded, Is.False);
        var toolResult = recorder.Result!;
        Assert.That(LastToolMessage(model), Is.EqualTo(toolResult.Content));
        Assert.That(toolResult.ProcessLaunchFailed, Is.EqualTo(outcome == "launch failure"));
        if (outcome == "launch failure")
        {
            Assert.That(toolResult.Content, Does.Contain("was saved").And.Contain("command was not started")
                                                .And.Contain("Failed to start executable").And.Contain(launchError));
            Assert.That(toolResult.ExitCode, Is.Null);
        }
        else
        {
            Assert.That(toolResult.Content, Does.Not.Contain("command was not started"));
            Assert.That(toolResult.ExitCode, Is.EqualTo(23));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DuplicateConfirmationJsonKeys_FallBackToOrdinaryApproval(bool duplicateEntryKey)
    {
        using var root = new TestTempDir();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        await SaveProbeRuleAsync(rules, workspace, executable);
        var tool = CreateGuardedShell(workspace, new RecordingBackend());
        var preparation = tool.Prepare(new ChatToolCall("shell-call", tool.Definition.Name, HostDirectArguments(executable)));
        var engine = CreateEngine(workspace, rules);
        Assert.That(engine.Evaluate(preparation).MatchedRuleId, Is.Not.Null);
        var json = await File.ReadAllTextAsync(configPath);
        var duplicate = duplicateEntryKey
            ? json.Replace("\"ruleId\":", "\"ruleId\": \"duplicate\", \"ruleId\":", StringComparison.Ordinal)
            : json.Replace("\"commandRuleConfirmations\":", "\"commandRuleConfirmations\": [], \"commandRuleConfirmations\":",
                           StringComparison.Ordinal);
        using var document = JsonDocument.Parse(duplicate);
        Assert.That(duplicate, Is.Not.EqualTo(json));
        await File.WriteAllTextAsync(configPath, duplicate);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => UserConfigStore.LoadAsync(configPath, CancellationToken.None));

        Assert.That(error!.Message, Does.Contain(configPath).And.Contain("duplicate JSON key"));
        Assert.That(error.Message, Does.Contain(duplicateEntryKey
            ? "settings.permissions.commandRuleConfirmations[0]"
            : "settings.permissions"));
        Assert.That(engine.Evaluate(preparation).Decision, Is.EqualTo(PermissionDecision.Ask));
        var loaded = await rules.LoadAsync(CancellationToken.None);
        Assert.That(loaded.FileError, Does.Contain("duplicate JSON key"));
    }

    [Test]
    public async Task CancelWhileWaitingForCommandRuleLock_LeavesCallKnownNotStartedWithoutCountingDispatch()
    {
        using var root         = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var (workspace, _, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        await SaveProbeRuleAsync(rules, workspace, executable);
        var backend = new RecordingBackend();
        var tool    = CreateGuardedShell(workspace, backend);
        var model   = ScriptTool("shell", HostDirectArguments(executable));

        FileStream? heldLock = null;
        try
        {
            var loop = new AgentLoop(model, new ToolRegistry([tool]),
                                     new AgentOptions { Model = "scripted", MaxAgentSteps = 3, DefaultToolTimeoutSeconds = 15 },
                                     CreateEngine(workspace, rules),
                                     new Approver(_ => ApprovalResolution.Denied("rule should match")),
                                     recorder: null, events: null, context: null,
                                     executionCheckpoint: async (_, _) =>
                                     {
                                         // 在规则已命中并通过授权、即将进入 AcquireExecutionLockAsync 前占住跨进程规则锁。
                                         heldLock = await PersistentCommandRuleStore.OpenLockAsync(
                                             rules.RulesFilePath, CancellationToken.None);
                                         _ = Task.Run(async () =>
                                         {
                                             await Task.Delay(50);
                                             cancellation.Cancel();
                                         });
                                     });

            var result = await loop.RunTurnAsync("system", "run matched rule", cancellation.Token);

            Assert.That(heldLock, Is.Not.Null);
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Cancelled), result.Error);
            Assert.That(result.ToolExecutions, Is.Zero);
            Assert.That(backend.Execution, Is.Null);
            var record = TestAssert.Single(result.ToolCalls!);
            Assert.That(record.State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(ChatHistoryInvariants.LastCompleteBoundary(loop.History), Is.EqualTo(loop.History.Count));
            Assert.That(loop.History.Single(m => m.Role == ChatRole.Tool).Content,
                        Does.Contain("cancelled before this call started"));
        }
        finally
        {
            if (heldLock is not null) await heldLock.DisposeAsync();
        }
    }

    [TestCase("cancel")]
    [TestCase("amendment")]
    public async Task ApproveAndSave_FinalLaunchWindowBlock_StillReportsAlreadyCommittedRule(string interruption)
    {
        using var root         = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        var backend    = new RecordingBackend();
        var tool       = CreateGuardedShell(workspace, backend);
        var model      = ScriptTool("shell", HostDirectArguments(executable));
        var run        = new SessionRun("run", "session", "turn");
        var applied    = 0;
        using var control = new SessionRunControl(run, (_, _) =>
        {
            applied++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        control.Ready();

        var gateAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? pendingAmendment = null;
        var   sawPostCommit    = false;
        var boundary = new DispatchInstructionBoundary(async token =>
        {
            if (!File.Exists(configPath) || sawPostCommit) return Unchanged;

            sawPostCommit = true;
            // 规则已落盘：占住补充受理锁且暂不入队，让主循环通过前序复核并停在 StartToolAsync 的最终启动窗口。
            pendingAmendment = EnqueueAmendmentAsync(control, run, CancellationToken.None, async () =>
            {
                gateAcquired.TrySetResult();
                // 等派发令牌观察到取消再释放锁，避免外层令牌先释放锁而工具已进入执行。
                await releaseGate.Task.WaitAsync(token).ConfigureAwait(false);
            });
            await gateAcquired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = Task.Run(async () =>
            {
                await Task.Delay(50);
                if (interruption == "cancel") cancellation.Cancel();
                else releaseGate.TrySetResult();
            });
            return Unchanged;
        });
        var recorder = new RuleSaveRecorder((_, _) => { });
        var loop = CreateLoop(model, tool, CreateEngine(workspace, rules),
                              new Approver(_ => ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact)),
                              boundary, control, recorder: recorder);

        AgentResult result;
        try
        {
            result = await loop.RunTurnAsync("system", "approve and save", cancellation.Token);
        }
        finally
        {
            releaseGate.TrySetResult();
            if (pendingAmendment is not null)
                await pendingAmendment.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        Assert.That(sawPostCommit, Is.True);
        Assert.That(backend.Execution, Is.Null);
        Assert.That(IsLocked(PersistentCommandRuleStore.GetLockFilePath(rules.RulesFilePath)), Is.False);
        Assert.That(result.ToolExecutions, Is.EqualTo(1));
        Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        Assert.That(recorder.Result?.Content, Does.Contain("was saved").And.Contain("command was not started"));
        var loaded = await rules.LoadAsync(CancellationToken.None);
        Assert.That(loaded.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
        if (interruption == "cancel")
        {
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Cancelled), result.Error);
            Assert.That(ChatHistoryInvariants.LastCompleteBoundary(loop.History), Is.EqualTo(loop.History.Count));
            Assert.That(loop.History.Single(m => m.Role == ChatRole.Tool).Content,
                        Does.Contain("was saved").And.Contain("command was not started"));
        }
        else
        {
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
            Assert.That(applied, Is.EqualTo(1));
            Assert.That(LastToolMessage(model), Does.Contain("was saved").And.Contain("command was not started"));
        }
    }

    [TestCase("amendment")]
    [TestCase("cancel")]
    public async Task ApproveAndSave_FinalLaunchWindowBlock_ResultPersistenceFailure_StopsRunWithoutDroppingWarning(
        string interruption)
    {
        using var root         = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        var backend    = new RecordingBackend();
        var shellTool  = CreateGuardedShell(workspace, backend);
        var laterTool  = new FakeTool("later");
        var model      = new FakeChatClient();
        model.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "shell_1",
                ToolCallFunctionName = "shell", ToolCallArgumentsDelta                  = HostDirectArguments(executable)
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "later_2",
                ToolCallFunctionName = "later", ToolCallArgumentsDelta                  = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        model.Enqueue(FakeChatClient.Text("unexpected follow-up"));

        var run     = new SessionRun("run", "session", "turn");
        var applied = 0;
        using var control = new SessionRunControl(run, (_, _) =>
        {
            applied++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        control.Ready();

        var gateAcquired     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate      = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? pendingAmendment = null;
        var   sawPostCommit    = false;
        var boundary = new DispatchInstructionBoundary(async token =>
        {
            if (!File.Exists(configPath) || sawPostCommit) return Unchanged;

            sawPostCommit = true;
            pendingAmendment = EnqueueAmendmentAsync(control, run, CancellationToken.None, async () =>
            {
                gateAcquired.TrySetResult();
                await releaseGate.Task.WaitAsync(token).ConfigureAwait(false);
            });
            await gateAcquired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = Task.Run(async () =>
            {
                await Task.Delay(50);
                if (interruption == "cancel") cancellation.Cancel();
                else releaseGate.TrySetResult();
            });
            return Unchanged;
        });
        var recorder = new RuleSaveRecorder((_, _) => { }, _ => throw new IOException("injected rule result fault"));
        var loop = new AgentLoop(model, new ToolRegistry([shellTool, laterTool]),
                                 new AgentOptions { Model = "scripted", MaxAgentSteps = 3, DefaultToolTimeoutSeconds = 15 },
                                 CreateEngine(workspace, rules),
                                 new Approver(request => request.Preparation.ToolName == "shell"
                                     ? ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact)
                                     : ApprovalResolution.Granted(GrantScope.SingleOperation)),
                                 recorder: recorder, events: null, context: null, executionCheckpoint: null,
                                 instructionBoundary: boundary, control: control);

        AgentResult result;
        try
        {
            result = await loop.RunTurnAsync("system", "approve and save then later", cancellation.Token);
        }
        finally
        {
            releaseGate.TrySetResult();
            if (pendingAmendment is not null)
                await pendingAmendment.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        Assert.That(sawPostCommit, Is.True);
        Assert.That(backend.Execution, Is.Null);
        Assert.That(laterTool.ExecuteCount, Is.Zero);
        Assert.That(applied, Is.Zero);
        Assert.That(model.Requests, Is.EqualTo(1));
        Assert.That(result.Status, Is.EqualTo(interruption == "cancel" ? AgentStatus.Cancelled : AgentStatus.Failed));
        Assert.That(result.PersistenceWarning, Does.Contain("injected rule result fault"));
        Assert.That(result.Error, Does.Contain("was saved")
                                      .And.Contain("command was not started")
                                      .And.Contain("not reliably recorded"));
        Assert.That(result.ToolExecutions, Is.EqualTo(1));
        var shellRecord = result.ToolCalls!.Single(call => call.CallId == "shell_1");
        var laterRecord = result.ToolCalls!.Single(call => call.CallId == "later_2");
        Assert.That(shellRecord.State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
        Assert.That(shellRecord.SideEffects, Is.True);
        Assert.That(laterRecord.State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        Assert.That(ChatHistoryInvariants.LastCompleteBoundary(loop.History), Is.EqualTo(loop.History.Count));
        Assert.That(loop.History.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "shell_1" }).Content,
                    Does.Contain("was saved").And.Contain("command was not started"));
        Assert.That(loop.History.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "later_2" }).Content,
                    Does.Contain(interruption == "cancel"
                        ? "cancelled before this call started"
                        : "could not be reliably recorded"));
        var loaded = await rules.LoadAsync(CancellationToken.None);
        Assert.That(loaded.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ApproveAndSave_OnlyVerifiedPreStartCancellationReportsCommandNotStarted(bool beforeStart)
    {
        using var root = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var (workspace, _, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        var reachedBackend = false;
        var backend = new RecordingBackend(beforeExecution: token =>
        {
            reachedBackend = true;
            cancellation.Cancel();
            if (beforeStart) HostProcessDispatchLock.ThrowIfCancelledBeforeStart(token);
            token.ThrowIfCancellationRequested();
        });
        var recorder = new RuleSaveRecorder((_, _) => { }, _ => throw new IOException("injected rule result fault"));
        var loop = CreateLoop(ScriptTool("shell", HostDirectArguments(executable)), CreateGuardedShell(workspace, backend),
                              CreateEngine(workspace, rules),
                              new Approver(_ => ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact)),
                              recorder: recorder);

        var result = await loop.RunTurnAsync("system", "approve and save", cancellation.Token);

        Assert.That(reachedBackend, Is.True);
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Cancelled));
        Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
        Assert.That((await rules.LoadAsync(CancellationToken.None)).Entries.Single().Status,
                    Is.EqualTo(PersistentCommandRuleStatus.Active));
        if (beforeStart)
        {
            Assert.That(recorder.Result?.Content, Does.Contain("was saved").And.Contain("command was not started"));
            Assert.That(result.PersistenceWarning, Does.Contain("injected rule result fault"));
        }
        else
        {
            Assert.That(recorder.Result, Is.Null);
            Assert.That(result.Error, Does.Not.Contain("command was not started"));
        }
    }

    [TestCase("audit cancellation")]
    [TestCase("post-commit recheck cancellation")]
    public async Task ApproveAndSave_PostCommitCancelAndResultPersistenceFailure_LeavesUnknownResult(string cancelPoint)
    {
        using var root         = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var (workspace, configPath, rules) = CreateRuleWorkspace(root);
        var executable = root.WriteFile(Path.Combine("workspace", "probe.exe"), "target");
        var backend    = new RecordingBackend();
        var tool       = CreateGuardedShell(workspace, backend);
        var model      = ScriptTool("shell", HostDirectArguments(executable));
        var boundary = new DispatchInstructionBoundary(token =>
        {
            if (cancelPoint == "post-commit recheck cancellation" && File.Exists(configPath))
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }

            return Task.FromResult(Unchanged);
        });
        var recorder = new RuleSaveRecorder(
            (outcome, token) =>
            {
                if (cancelPoint != "audit cancellation" ||
                    !outcome.Contains("saved persistent-rule", StringComparison.Ordinal))
                    return;
                Assert.That(File.Exists(configPath), Is.True);
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            },
            _ => throw new IOException("injected post-commit result fault"));
        var loop = CreateLoop(model, tool, CreateEngine(workspace, rules), new Approver(_ =>
            ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact)), boundary,
            recorder: recorder);

        var result = await loop.RunTurnAsync("system", "approve and save", cancellation.Token);

        Assert.That(backend.Execution, Is.Null);
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Cancelled));
        Assert.That(result.ToolExecutions, Is.EqualTo(1));
        var record = TestAssert.Single(result.ToolCalls!);
        // 即使 CheckFinalDispatchAsync 的取消捕获曾把记录标为 KnownNotStarted，
        // 已提交规则的结果落盘失败后仍须保持 UnknownResult，避免绕过检查阻断。
        Assert.That(record.State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
        Assert.That(record.SideEffects, Is.True);
        Assert.That(result.PersistenceWarning, Does.Contain("injected post-commit result fault"));
        Assert.That(result.Error, Does.Contain("was saved")
                                      .And.Contain("command was not started")
                                      .And.Contain("not reliably recorded"));
        Assert.That(ChatHistoryInvariants.LastCompleteBoundary(loop.History), Is.EqualTo(loop.History.Count));
        Assert.That(loop.History.Single(m => m.Role == ChatRole.Tool).Content,
                    Does.Contain("was saved").And.Contain("command was not started"));
        var loaded = await rules.LoadAsync(CancellationToken.None);
        Assert.That(loaded.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
    }

    private static InstructionBoundaryCheck Unchanged => new(InstructionBoundaryStatus.Unchanged, null, null, null);

    private static async Task EnqueueAmendmentAsync(
        SessionRunControl control, SessionRun run, CancellationToken cancellationToken, Func<Task>? persist = null) =>
        await control.EnqueueAsync(new RunAmendment
        {
            Id          = Guid.NewGuid().ToString("N"),
            RunId       = run.Id,
            TurnId      = run.TurnId,
            Text        = "Stop the pending action",
            DisplayText = "Stop the pending action"
        }, persist ?? (() => Task.CompletedTask), cancellationToken);

    private static async Task<PersistentCommandRuleCommitResult> SaveProbeRuleAsync(
        PersistentCommandRuleService rules, Workspace workspace, string executable)
    {
        var rule = new PersistentCommandRule
        {
            Id            = "probe-rule",
            WorkspaceRoot = workspace.Root,
            Executable    = executable,
            Arguments     = ["--version"]
        };
        var proposal = await rules.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule,
                                                        null, "test", CancellationToken.None);
        return await rules.CommitProposalAsync(proposal, CancellationToken.None);
    }

    private static (Workspace Workspace, string ConfigPath, PersistentCommandRuleService Rules) CreateRuleWorkspace(
        TestTempDir root)
    {
        var workspace = new Workspace(root.CreateDirectory("workspace"), true);
        var configPath = Path.Combine(root.CreateDirectory("config"), UserConfigStore.FileName);
        return (workspace, configPath, new PersistentCommandRuleService(configPath));
    }

    private static WorkspaceAccessState CreateWritableAccess(Workspace workspace)
    {
        var access = new WorkspaceAccessState(WorkspaceDirectoryIdentity.Capture(workspace.Root));
        access.SetReadOnly(false);
        return access;
    }

    private static ITool CreateGuardedShell(Workspace workspace, IProcessExecutionBackend backend)
    {
        var host = new ShellTool(workspace, processBackend: backend, executionPolicy: ProcessExecutionPolicy.Host());
        var shell = new PermissionShellTool(host, host);
        return CreateWritableAccess(workspace).Guard(() => shell);
    }

    private static PermissionEngine CreateEngine(Workspace workspace, PersistentCommandRuleService? rules = null) =>
        new(workspace.Root, resourcePolicy: new ResourceAccessPolicy(workspace.Root), commandRules: rules);

    private static AgentLoop CreateLoop(
        FakeChatClient model, ITool tool, PermissionEngine engine, IApprovalProvider approver,
        IAgentInstructionBoundary? boundary = null, SessionRunControl? control = null,
        Func<string?>? compositionCheck = null, IRunRecorder? recorder = null) =>
        new(model, new ToolRegistry([tool]),
            new AgentOptions { Model = "scripted", MaxAgentSteps = 3, DefaultToolTimeoutSeconds = 15 },
            engine, approver, recorder: recorder, events: null, context: null, executionCheckpoint: null,
            instructionBoundary: boundary, control: control, compositionGuardCheck: compositionCheck);

    private static FakeChatClient ScriptTool(string name, string args)
    {
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall(name, args));
        model.Enqueue(FakeChatClient.Text("done"));
        return model;
    }

    private static string? LastToolMessage(FakeChatClient model) =>
        model.RequestLog.Last().Messages.Last(message => message.Role == ChatRole.Tool).Content;

    private static async Task<string> RuleChangeArgumentsAsync(PersistentCommandRuleService rules, string executable)
    {
        var initial = await rules.LoadAsync(CancellationToken.None);
        return JsonSerializer.Serialize(new
        {
            action           = "create",
            ruleId           = "probe-rule",
            expectedRevision = initial.FileRevision,
            executable,
            arguments        = new[] { "--version" }
        });
    }

    private static string HostDirectArguments(string executable) => JsonSerializer.Serialize(new
    {
        mode           = "direct",
        executionScope = "host",
        executable,
        arguments      = new[] { "--version" }
    });

    private static bool IsLocked(string lockPath)
    {
        if (!File.Exists(lockPath)) return false;
        try
        {
            using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private sealed class Approver(Func<ApprovalRequest, ApprovalResolution> approve) : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(approve(request));
    }

    private sealed class AllowingReviewer : IAiReviewer
    {
        public int Calls { get; private set; }

        public Task<AiReviewOutcome> ReviewAsync(
            ApprovalRequest request, ApprovalContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new AiReviewOutcome(
                                       new AiReviewResult(AiReviewDecision.Allow, RiskLevel.Low, default, "allow"),
                                       null));
        }
    }

    private sealed class RecordingBackend(Action? onExecute = null, int exitCode = 0,
                                          Action<CancellationToken>? beforeExecution = null) : IProcessExecutionBackend
    {
        public PreparedProcessExecution? Execution { get; private set; }
        public HostProcessLaunchBinding? Binding { get; private set; }

        public Task<ProcessExecutionResult> ExecuteAsync(
            PreparedProcessExecution execution, IProcessOutputCapture stdoutCapture,
            IProcessOutputCapture stderrCapture, CancellationToken cancellationToken)
        {
            beforeExecution?.Invoke(cancellationToken);
            Execution = execution;
            Binding   = HostProcessDispatchLock.CurrentBinding;
            onExecute?.Invoke();
            return Task.FromResult(new ProcessExecutionResult(exitCode, false, null));
        }
    }

    private sealed class RuleSaveRecorder(
        Action<string, CancellationToken> onPermission, Action<ToolResult>? onResult = null) : IRunRecorder
    {
        public ToolResult? Result { get; private set; }

        public Task StartAsync(string systemPrompt, string userInput, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPermissionAsync(
            ToolPreparation preparation, PermissionDecision decision, string outcome, CancellationToken cancellationToken)
        {
            onPermission(outcome, cancellationToken);
            return Task.CompletedTask;
        }

        public Task RecordResultAsync(ToolPreparation preparation, ToolResult result, CancellationToken cancellationToken)
        {
            Result = result;
            onResult?.Invoke(result);
            return Task.CompletedTask;
        }

        public Task RecordCompactionAsync(ContextChange change, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RecordModelUsageAsync(
            int? inputTokens, int? outputTokens, string? finishReason, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task CompleteAsync(
            AgentResult result, IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class DispatchInstructionBoundary(
        Func<CancellationToken, Task<InstructionBoundaryCheck>> recheck) : IAgentInstructionBoundary
    {
        public Task PrepareUserContextAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ProjectInstructionsChanged?> ConfirmInitialCommitAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<ProjectInstructionsChanged?> RefreshBeforeModelRequestAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<InstructionBoundaryCheck> CheckToolRoundAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            Task.FromResult(Unchanged);

        public Task<InstructionBoundaryCheck> RecheckBeforeDispatchAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            recheck(cancellationToken);

        public Task<ProjectInstructionsChanged?> ApplyToolRoundUpdateAsync(
            IReadOnlyList<ToolCallRecord> records, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The final dispatch guard must stop the stale plan.");
    }
}
