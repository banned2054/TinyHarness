using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using TinyHarness.Cli.Commands;
using TinyHarness.Cli.Exceptions;
using TinyHarness.Cli.Models;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Tools;
using TinyHarness.RuntimeTempSlotTestHost;
using static TinyHarness.RuntimeTempSlotTestHost.PersistentCommandRuleTestCommand;

namespace TinyHarness.Tests;

[TestFixture]
public sealed class PersistentCommandRulesTests
{
    private string _root           = string.Empty;
    private string _userConfigDir  = string.Empty;
    private string _userConfigPath = string.Empty;
    private string _workspaceA     = string.Empty;
    private string _workspaceB     = string.Empty;
    private string _subDirA        = string.Empty;
    private string _probeExe       = string.Empty;

    [SetUp]
    public void SetUp()
    {
        var repoTmp     = Path.Combine(AppContext.BaseDirectory, ".tmp", "persistent-command-rules-tests");
        _root           = Path.Combine(repoTmp, Guid.NewGuid().ToString("N"));
        _userConfigDir  = Path.Combine(_root, "user-config");
        _userConfigPath = Path.Combine(_userConfigDir, UserConfigStore.FileName);
        _workspaceA     = Path.Combine(_root, "workspace-a");
        _workspaceB     = Path.Combine(_root, "workspace-b");
        _subDirA        = Path.Combine(_workspaceA, "sub");
        Directory.CreateDirectory(_userConfigDir);
        Directory.CreateDirectory(_workspaceA);
        Directory.CreateDirectory(_workspaceB);
        Directory.CreateDirectory(_subDirA);

        _probeExe = Environment.ProcessPath
                 ?? throw new InvalidOperationException("Current process path unavailable.");
    }

    [TearDown]
    public void TearDown()
    {
        if (!Directory.Exists(_root)) return;
        try
        {
            Directory.Delete(_root, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TestContext.Error.WriteLine($"Failed to clean test workspace '{_root}': {ex.Message}");
        }
    }

    [Test]
    public async Task SingleOpApproval_DoesNotSaveRule_WhileSaveAndRestartMatchesHostDirect()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var call    = CreateHostDirectCall(_probeExe, ["--version"]);

        // 1. 单次批准不写入规则文件。
        var (shell1, engine1) = CreateShellAndEngine(_workspaceA, service);
        var prep1 = shell1.Prepare(call);
        var eval1 = engine1.Evaluate(prep1);
        Assert.That(eval1.Decision, Is.EqualTo(PermissionDecision.Ask));
        Assert.That(eval1.Level, Is.EqualTo(PermissionLevel.Level3));
        Assert.That(File.Exists(service.RulesFilePath), Is.False);

        // 2. 通过提案显式保存并确认规则。
        var plan1    = FrozenCapabilityScopeReader.TryGetProcessPlan(prep1)!;
        var proposal = await service.PrepareProposalFromHostDirectCallAsync(
            _workspaceA, plan1, PersistentCommandRuleMatchKind.Exact, "approval-prompt", CancellationToken.None);
        var commit = await service.CommitProposalAsync(proposal, CancellationToken.None);
        Assert.That(commit.Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
        Assert.That(File.Exists(service.RulesFilePath), Is.True);

        // 3. 模拟重启 / 新会话：新建服务与引擎实例后直接命中同一规则。
        var restartedService  = new PersistentCommandRuleService(_userConfigPath);
        var (shell2, engine2) = CreateShellAndEngine(_workspaceA, restartedService);
        var prep2             = shell2.Prepare(call);
        var eval2             = engine2.Evaluate(prep2);
        Assert.That(eval2.Decision, Is.EqualTo(PermissionDecision.Allow));
        Assert.That(eval2.Level, Is.EqualTo(PermissionLevel.Level3));
        Assert.That(eval2.MatchedRuleId, Is.EqualTo(commit.RuleId));
        Assert.That(eval2.MatchedRuleRevision, Is.EqualTo(commit.RuleRevision));
        Assert.That(eval2.AuthorizationSource, Is.EqualTo("persistent-rule"));
    }

    [Test]
    public async Task MatchingBoundaries_ExactPrefixCwdWorkspaceIdentityShellAndWorkspaceScope()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);

        var tempBin = Path.Combine(_root, "temp-tool.exe");
        File.Copy(_probeExe, tempBin, overwrite: true);

        var exactRule = new PersistentCommandRule
        {
            Id               = "exact-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = tempBin,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["build", "App.sln"]
        };
        var p1 = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, exactRule.Id, exactRule, null,
                                                    "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(p1, CancellationToken.None);

        var prefixRule = new PersistentCommandRule
        {
            Id               = "prefix-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = "sub",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Prefix,
            Arguments        = ["test"]
        };
        var p2 = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, prefixRule.Id, prefixRule, null,
                                                    "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(p2, CancellationToken.None);

        var (shellA, engineA) = CreateShellAndEngine(_workspaceA, service);
        var (shellB, engineB) = CreateShellAndEngine(_workspaceB, service);

        // exact 精确命中，但多参数不命中。
        Assert.That(engineA.Evaluate(shellA.Prepare(CreateHostDirectCall(tempBin, ["build", "App.sln"]))).Decision,
                    Is.EqualTo(PermissionDecision.Allow));
        Assert.That(engineA.Evaluate(shellA.Prepare(CreateHostDirectCall(tempBin, ["build", "App.sln", "--no-restore"]))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));

        // prefix 在绑定子目录命中并允许追加参数，在根目录不命中。
        Assert.That(engineA.Evaluate(shellA.Prepare(CreateHostDirectCall(_probeExe, ["test", "--filter", "Unit"], "sub"))).Decision,
                    Is.EqualTo(PermissionDecision.Allow));
        Assert.That(engineA.Evaluate(shellA.Prepare(CreateHostDirectCall(_probeExe, ["test", "--filter", "Unit"], "."))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));

        // 其他工作区不命中。
        Assert.That(engineB.Evaluate(shellB.Prepare(CreateHostDirectCall(tempBin, ["build", "App.sln"]))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));

        // 普通 workspace 调用走沙箱（Level1），不走宿主规则。
        var workspaceCall = new ChatToolCall("c-ws", "shell",
            JsonSerializer.Serialize(new { mode = "direct", executionScope = "workspace", executable = tempBin, arguments = new[] { "build", "App.sln" } }));
        var wsEval = engineA.Evaluate(shellA.Prepare(workspaceCall));
        Assert.That(wsEval.Level, Is.EqualTo(PermissionLevel.Level1));
        Assert.That(wsEval.MatchedRuleId, Is.Null);

        // mode=shell 不命中任何持久规则。
        var shellModeCall = new ChatToolCall("c-sh", "shell",
            JsonSerializer.Serialize(new { mode = "shell", executionScope = "host", command = "dotnet build" }));
        Assert.That(engineA.Evaluate(shellA.Prepare(shellModeCall)).Decision, Is.EqualTo(PermissionDecision.Ask));

        // 脚本与解释器无法创建持久规则。
        var fakeScript = Path.Combine(_root, "run.cmd");
        await File.WriteAllTextAsync(fakeScript, "@echo hi");
        _ = Assert.ThrowsAsync<InvalidDataException>(async () =>
            await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, "bad-script",
                                               exactRule with { Id = "bad-script", Executable = fakeScript },
                                               null, "cli-rules", CancellationToken.None));

        // 替换可执行文件（更换文件身份）后，规则进入 ExecutableIdentityChanged 并失效。
        var swappedBin = Path.Combine(_root, "temp-tool-new.exe");
        File.Copy(_probeExe, swappedBin, overwrite: true);
        File.Delete(tempBin);
        File.Move(swappedBin, tempBin);

        // 引擎求值先观察到漂移：规则不再命中（回落逐次审批），并把该确认记入待撤集合。
        Assert.That(engineA.Evaluate(shellA.Prepare(CreateHostDirectCall(tempBin, ["build", "App.sln"]))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));

        // 已观察到的身份漂移会被记住：加载时该确认被持久撤销，规则回到待确认态。
        var reloaded = await service.LoadAsync(CancellationToken.None);
        var entry    = reloaded.Entries.Single(e => e.Rule.Id == "exact-rule");
        Assert.That(entry.Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        Assert.That(entry.Confirmation, Is.Null);
    }

    [Test]
    public async Task ModelToolProposal_BypassesAiAutoReview_AndRequiresHumanConfirmation()
    {
        var service  = new PersistentCommandRuleService(_userConfigPath);
        var listTool = new ListCommandRulesTool(service, _workspaceA);
        var editTool = new ManageCommandRulesTool(service, _workspaceA);

        var initialList = await listTool.ExecuteAsync(listTool.Prepare(new ChatToolCall("c1", "list_command_rules", "{}")),
                                                      CancellationToken.None);
        var listJson = JsonNode.Parse(initialList.Content)!.AsObject();
        var fileRev  = listJson["fileRevision"]!.GetValue<string>();

        var createArgs = new JsonObject
        {
            ["action"]           = "create",
            ["ruleId"]           = "model-dotnet-version",
            ["expectedRevision"] = fileRev,
            ["executable"]       = _probeExe,
            ["match"]            = "exact",
            ["arguments"]        = new JsonArray((JsonNode?)JsonValue.Create("--version"))
        };
        // Prepare 阶段不构建提案：校验只发生在参数层，完整差异由 Agent Loop 在审批点构建。
        // 这里先验证工具自身不会在 Prepare 读取规则文件（规则文件尚不存在也不报错）。
        var createPrep = await editTool.PrepareAsync(new ChatToolCall("c2", "manage_command_rules", createArgs.ToJsonString()),
                                                     CancellationToken.None);
        Assert.That(createPrep.ExecutionPlan, Is.InstanceOf<ManageCommandRulesTool.PreparedRuleChange>());
        Assert.That(File.Exists(service.RulesFilePath), Is.False);

        // 审批卡在授权阶段构建的提案（全部硬限制通过后）必须携带同一份冻结差异。
        var engine = new PermissionEngine(_workspaceA, commandRules: service);
        var eval   = engine.Evaluate(createPrep);
        Assert.That(eval.Decision, Is.EqualTo(PermissionDecision.Ask));
        Assert.That(eval.Level, Is.EqualTo(PermissionLevel.Level3));

        var frozenProposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create,
                                                                "model-dotnet-version",
                                                                ((ManageCommandRulesTool.PreparedRuleChange)createPrep
                                                                    .ExecutionPlan!).Candidate,
                                                                fileRev, "model-proposal", CancellationToken.None);
        var displayLines = ApprovalDisplay.DescribeLines(createPrep, eval.Level, [GrantScope.SingleOperation], [],
                                                         ruleWriteProposal : frozenProposal);
        Assert.That(displayLines, Has.Some.Contains("+ 新程序"));

        // 在 AIAutoReview（帮我批准）模式下，manage_command_rules 仍绕过 AI 审核员、直达人工通道。
        var aiCalled    = false;
        var humanCalled = false;
        var aiReviewer  = new StubAiReviewer(() =>
        {
            aiCalled = true;
            return new AiReviewOutcome(new AiReviewResult(AiReviewDecision.Allow, RiskLevel.Low,
                                                          default, "auto"), null);
        });
        var humanProvider = new StubApprovalProvider(req =>
        {
            humanCalled = true;
            Assert.That(req.RequireHumanApproval, Is.True);
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        });
        var routed = new AiRoutedApprovalProvider(humanProvider, aiReviewer,
                                                  () => SessionApprovalMode.AIAutoReview,
                                                  () => new ApprovalContext([]));

        var request = new ApprovalRequest(createPrep, eval.Level, [GrantScope.SingleOperation], null, null,
                                          ApprovalDisplay.DescribeLines(createPrep, eval.Level, [GrantScope.SingleOperation], [],
                                                                        ruleWriteProposal : frozenProposal),
                                          RequireHumanApproval: true);
        var resolution = await routed.PromptAsync(request, CancellationToken.None);
        Assert.That(resolution.Kind, Is.EqualTo(ApprovalResolutionKind.Granted));
        Assert.That(aiCalled, Is.False);
        Assert.That(humanCalled, Is.True);

        // 通过已确认的冻结提案提交（与 Agent Loop 的派发入口一致），提交成功后生效。
        var result = await editTool.ExecuteConfirmedProposalAsync(createPrep, frozenProposal,
                                                                 _ => Task.CompletedTask, CancellationToken.None);
        Assert.That(result.Succeeded, Is.True);
        var loaded = await service.LoadAsync(CancellationToken.None);
        Assert.That(loaded.Entries, Has.Count.EqualTo(1));
        Assert.That(loaded.Entries[0].Status, Is.EqualTo(PersistentCommandRuleStatus.Active));

        // 过期 expectedRevision 在执行阶段构建提案时被拒绝且不修改文件。
        var stalePrep = await editTool.PrepareAsync(
            new ChatToolCall("c3", "manage_command_rules", createArgs.ToJsonString()), CancellationToken.None);
        _ = Assert.ThrowsAsync<InvalidDataException>(
            () => editTool.ExecuteAsync(stalePrep, CancellationToken.None));
        Assert.That((await service.LoadAsync(CancellationToken.None)).Entries, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ManualJsonEdit_ShowsPendingConfirmation_UntilConfirmed_AndDisableRevokesConfirmation()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        Directory.CreateDirectory(service.RulesDirectory);

        var manualJson = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["rules"] = new JsonArray((JsonNode?)new JsonObject
            {
                ["id"]               = "manual-rule",
                ["enabled"]          = true,
                ["decision"]         = "allow",
                ["executionScope"]   = "host",
                ["workspaceRoot"]    = _workspaceA,
                ["workingDirectory"] = ".",
                ["executable"]       = _probeExe,
                ["match"]            = "exact",
                ["arguments"]        = new JsonArray((JsonNode?)JsonValue.Create("--info"))
            })
        };
        await File.WriteAllTextAsync(service.RulesFilePath, manualJson.ToJsonString());

        var loaded = await service.LoadAsync(CancellationToken.None);
        Assert.That(loaded.Entries, Has.Count.EqualTo(1));
        Assert.That(loaded.Entries[0].Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--info"]))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));

        var confirmProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Confirm, "manual-rule", null,
                                                             loaded.FileRevision, "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(confirmProp, CancellationToken.None);
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--info"]))).Decision,
                    Is.EqualTo(PermissionDecision.Allow));

        var disableProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Disable, "manual-rule", null,
                                                             null, "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(disableProp, CancellationToken.None);
        var cfgAfterDisable = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(cfgAfterDisable.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--info"]))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));
    }

    [Test]
    public async Task RevocationConcurrencyAndCorruptFile_FailClosed_AndRecover()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "race-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var pCreate = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                         "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(pCreate, CancellationToken.None);

        // 并发基线冲突：两端持有同一旧修订，后者提交失败。
        var loaded = await service.LoadAsync(CancellationToken.None);
        var propA  = await service.PrepareProposalAsync(PersistentCommandRuleAction.Update, rule.Id,
                                                        rule with { Arguments = ["--info"] }, loaded.FileRevision,
                                                        "cli-rules", CancellationToken.None);
        var propB  = await service.PrepareProposalAsync(PersistentCommandRuleAction.Disable, rule.Id, null,
                                                        loaded.FileRevision, "desktop-rules", CancellationToken.None);
        await service.CommitProposalAsync(propA, CancellationToken.None);
        _ = Assert.ThrowsAsync<InvalidDataException>(() => service.CommitProposalAsync(propB, CancellationToken.None));

        // 审批后、派发前撤销授权，旧凭据在 RevalidateForDispatch 时被拒绝。
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var prep            = shell.Prepare(CreateHostDirectCall(_probeExe, ["--info"]));
        var eval            = engine.Evaluate(prep);
        Assert.That(eval.Decision, Is.EqualTo(PermissionDecision.Allow));
        var dispatch = engine.CreateDispatchAuthorization(prep, engine.AuthorizationRevision,
                                                          matchedRuleId: eval.MatchedRuleId,
                                                          matchedRuleRevision: eval.MatchedRuleRevision,
                                                          matchedConfirmationId: eval.MatchedConfirmationId);

        var revokeProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Delete, rule.Id, null, null,
                                                            "desktop-rules", CancellationToken.None);
        await service.CommitProposalAsync(revokeProp, CancellationToken.None);

        var reval = engine.RevalidateForDispatch(prep, null, dispatch);
        Assert.That(reval.Decision, Is.EqualTo(PermissionDecision.Deny));

        // 损坏 JSON 与未知 schemaVersion 均 fail-closed，可通过 PrepareResetInvalidProposalAsync + ResetInvalidFileAsync 恢复。
        await File.WriteAllTextAsync(service.RulesFilePath, "{ \"schemaVersion\": 99, \"rules\": [] }");
        var badVersion = await service.LoadAsync(CancellationToken.None);
        Assert.That(badVersion.IsValid, Is.False);
        Assert.That(badVersion.Entries, Is.Empty);

        await File.WriteAllTextAsync(service.RulesFilePath, "{ not-valid-json");
        var corrupt = await service.LoadAsync(CancellationToken.None);
        Assert.That(corrupt.IsValid, Is.False);
        Assert.That(corrupt.Entries, Is.Empty);

        var resetProposal = await service.PrepareResetInvalidProposalAsync("cli-rules", CancellationToken.None);
        await service.ResetInvalidFileAsync(resetProposal, CancellationToken.None);
        var recovered = await service.LoadAsync(CancellationToken.None);
        Assert.That(recovered.IsValid, Is.True);
        Assert.That(recovered.Entries, Is.Empty);
        Assert.That(File.Exists(service.AuditFilePath), Is.True);
        var auditText = await File.ReadAllTextAsync(service.AuditFilePath);
        Assert.That(auditText, Does.Contain("\"action\":\"reset-invalid\""));
    }

    [Test]
    public async Task ExistingBoundaries_OverrideRules_AndLegacyCommandRulesGrantNothing()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "boundary-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var createProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                            "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(createProp, CancellationToken.None);

        var call           = CreateHostDirectCall(_probeExe, ["--version"]);
        var (shell, _)     = CreateShellAndEngine(_workspaceA, service);
        var prep           = shell.Prepare(call);

        var untrustedEngine = new PermissionEngine(_workspaceA, workspaceReadOnly: () => true, commandRules: service);
        Assert.That(untrustedEngine.Evaluate(prep).Decision, Is.EqualTo(PermissionDecision.Deny));

        var workerEngine = new PermissionEngine(_workspaceA, denyNonReadOnlyCapabilities: true, commandRules: service);
        Assert.That(workerEngine.Evaluate(prep).Decision, Is.EqualTo(PermissionDecision.Deny));

        var inspectEngine = new PermissionEngine(_workspaceA, commandRules: service);
        inspectEngine.SetNonReadOnlyBlock("interrupted");
        Assert.That(inspectEngine.Evaluate(prep).Decision, Is.EqualTo(PermissionDecision.Deny));

        var deniedEngine = new PermissionEngine(_workspaceA, commandRules: service);
        deniedEngine.RecordDenial(prep);
        Assert.That(deniedEngine.Evaluate(prep).Decision, Is.EqualTo(PermissionDecision.Deny));

        var noSandboxEngine = new PermissionEngine(_workspaceA, sandboxExecutionAvailable: false, commandRules: service);
        Assert.That(noSandboxEngine.Evaluate(prep).Decision, Is.EqualTo(PermissionDecision.Deny));

        IResourceAccessPolicy policy = new ResourceAccessPolicy(_workspaceA, permissionSystemRoots: [service.RulesDirectory]);
        Assert.That(policy.Classify("filesystem.read", service.RulesFilePath)!.Class,
                    Is.EqualTo(ResourceClass.PermissionSystemProtected));
        Assert.That(policy.Classify("filesystem.write", service.RulesFilePath)!.Class,
                    Is.EqualTo(ResourceClass.PermissionSystemProtected));
        Assert.That(policy.OverlapsPermissionSystemRoots(service.RulesDirectory), Is.True);

        var legacyUserConfig = Path.Combine(_root, "legacy-config", UserConfigStore.FileName);
        await UserConfigStore.SaveAsync(legacyUserConfig, new UserConfig
        {
            Settings = new UserConfigSettings
            {
                CommandRules = [new CommandRule { Executable = _probeExe, Arguments = ["--version"] }]
            }
        }, CancellationToken.None);
        var legacyService = new PersistentCommandRuleService(legacyUserConfig);
        var legacyEngine  = new PermissionEngine(_workspaceA, commandRules: legacyService);
        Assert.That(legacyEngine.Evaluate(prep).Decision, Is.EqualTo(PermissionDecision.Ask));
    }

    [TestCase("build")]
    [TestCase(" build ")]
    public async Task SameIdInTwoProjectsKeepsLegacyConfirmationAndRevokesIndependently(string secondId)
    {
        var token = CancellationToken.None;
        var context = new CommandContext
        {
            Io = new FakeCliConsole(interactive: false), Credentials = new FakeCredentialStore(),
            UserConfigPath = _userConfigPath, WorkingDirectory = _workspaceA
        };

        async Task Run(params string[] args) =>
            Assert.That(await RulesCommand.ExecuteAsync(context, CommandLine.Parse(args), token), Is.Zero);

        async Task<PersistentCommandRuleEntry> Reload(string workspace)
        {
            var loaded = await new PersistentCommandRuleService(_userConfigPath).LoadAsync(token);
            Assert.That(loaded.IsValid, Is.True, loaded.FileError);
            return loaded.Entries.Single(e => e.Rule.WorkspaceRoot == workspace);
        }

        await Run("rules", "add", "build", "--workspace", _workspaceA, "--executable", _probeExe, "--yes", "--", "build");
        var legacy = (await Reload(_workspaceA)).Confirmation!;
        Assert.That(legacy.RuleId, Is.EqualTo("build"));
        await Run("rules", "add", secondId, "--workspace", _workspaceB, "--executable", _probeExe, "--yes", "--", "test");
        Assert.That((await Reload(_workspaceA)).Confirmation, Is.EqualTo(legacy));
        Assert.That((await Reload(_workspaceB)).Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
        var service = new PersistentCommandRuleService(_userConfigPath);
        var existing = (await Reload(_workspaceA)).Rule;
        var duplicate = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareProposalAsync(
            PersistentCommandRuleAction.Create, " build ", existing, null, "cli-rules", token));
        Assert.That(duplicate!.Message, Does.Contain("already exists"));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareProposalAsync(
            PersistentCommandRuleAction.Delete, "build", null, null, "cli-rules", token));
        var (shell, engine) = CreateShellAndEngine(_workspaceB, service);
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["build"]))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["test"]))).Decision,
                    Is.EqualTo(PermissionDecision.Allow));
        await Run("rules", "edit", secondId, "--workspace", _workspaceB, "--yes", "--", "other");
        await Run("rules", "disable", secondId, "--workspace", _workspaceB);
        Assert.That((await Reload(_workspaceB)).Status, Is.EqualTo(PersistentCommandRuleStatus.Disabled));
        Assert.That((await Reload(_workspaceA)).Confirmation, Is.EqualTo(legacy));
        await Run("rules", "enable", secondId, "--workspace", _workspaceB, "--yes");
        var second = (await Reload(_workspaceB)).Confirmation!;
        Assert.That(second, Is.Not.Null);
        await Run("rules", "delete", "build");
        Assert.That((await Reload(_workspaceB)).Confirmation, Is.EqualTo(second));
        await Run("rules", "delete", secondId, "--workspace", _workspaceB);
        Assert.That((await service.LoadAsync(token)).Entries, Is.Empty);
    }

    [Test]
    public async Task CliRulesCommand_AddListDisableEnableDelete_WorksEndToEnd()
    {
        var io = new FakeCliConsole(interactive: false);
        var context = new CommandContext
        {
            Io               = io,
            Credentials      = new FakeCredentialStore(),
            UserConfigPath   = _userConfigPath,
            WorkingDirectory = _workspaceA
        };

        // 非交互且未传 --yes 时拒绝新增，不写文件。
        var addNoYes = CommandLine.Parse(["rules", "add", "cli-rule", "--workspace", _workspaceA, "--executable", _probeExe, "--", "--version"]);
        var rcDeny   = await RulesCommand.ExecuteAsync(context, addNoYes, CancellationToken.None);
        Assert.That(rcDeny, Is.EqualTo(1));

        // 传入 --yes 后成功保存并生效。
        var addYes = CommandLine.Parse(["rules", "add", "cli-rule", "--workspace", _workspaceA, "--executable", _probeExe, "--yes", "--", "--version"]);
        var rcAdd  = await RulesCommand.ExecuteAsync(context, addYes, CancellationToken.None);
        Assert.That(rcAdd, Is.EqualTo(0));

        var listOpts = CommandLine.Parse(["rules", "list"]);
        Assert.That(await RulesCommand.ExecuteAsync(context, listOpts, CancellationToken.None), Is.EqualTo(0));
        Assert.That(io.Output, Does.Contain("cli-rule [Active]"));

        var disableOpts = CommandLine.Parse(["rules", "disable", "cli-rule"]);
        Assert.That(await RulesCommand.ExecuteAsync(context, disableOpts, CancellationToken.None), Is.EqualTo(0));

        var deleteOpts = CommandLine.Parse(["rules", "delete", "cli-rule"]);
        Assert.That(await RulesCommand.ExecuteAsync(context, deleteOpts, CancellationToken.None), Is.EqualTo(0));
    }

    [TestCase("{ not an array")]
    [TestCase("""["\uD800"]""")]
    [TestCase("""{"generation":"invalid","revokedConfirmationIds":[]}""")]
    public async Task CliRulesResetRevocationLedger_ParsesAndReachesTheHandlerEndToEnd(string corruptLedger)
    {
        var io = new FakeCliConsole(interactive: false);
        var context = new CommandContext
        {
            Io               = io,
            Credentials      = new FakeCredentialStore(),
            UserConfigPath   = _userConfigPath,
            WorkingDirectory = _workspaceA
        };

        // 从真实参数解析进入：解析器必须识别该子命令，不能落到「Unknown rules subcommand」。
        var parsed = CommandLine.Parse(["rules", "reset-revocation-ledger"]);
        Assert.That(parsed.Kind, Is.EqualTo(CliCommandKind.Rules));
        Assert.That(parsed.Subcommand, Is.EqualTo("reset-revocation-ledger"));
        Assert.That(parsed.AssumeYes, Is.False);
        Assert.That(CommandLine.Parse(["rules", "reset-revocation-ledger", "--yes"]).AssumeYes, Is.True);
        TestAssert.Throws<CliUsageException>(
            () => CommandLine.Parse(["rules", "reset-revocation-ledger", "--bogus"]));

        // 账本可读时是空操作，退出码 0。
        var service = new PersistentCommandRuleService(_userConfigPath);
        var noopCode = await RulesCommand.ExecuteAsync(context, parsed, CancellationToken.None);
        Assert.That(noopCode, Is.EqualTo(0));
        Assert.That(io.Output, Does.Contain("nothing to repair"));
        Assert.That(File.Exists(service.RulesFilePath), Is.False);

        // 账本损坏且非交互、未传 --yes：必须拒绝执行并保留账本。
        var rule = new PersistentCommandRule
        {
            Id               = "cli-ledger-repair-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        var commit = await service.CommitProposalAsync(proposal, CancellationToken.None);
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var prepared = shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"]));
        var before = engine.Evaluate(prepared);
        Assert.That(before.Decision, Is.EqualTo(PermissionDecision.Allow));
        Assert.That(before.MatchedConfirmationId, Is.EqualTo(commit.ConfirmationId).And.Not.Null);

        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(service.RulesFilePath);
        await File.WriteAllTextAsync(ledgerPath, corruptLedger);

        var blocked = engine.Evaluate(prepared);
        Assert.That(blocked.Decision, Is.EqualTo(PermissionDecision.Ask));
        Assert.That(blocked.Level, Is.EqualTo(PermissionLevel.Level3));
        Assert.That(blocked.MatchedConfirmationId, Is.Null);

        var refusedCode = await RulesCommand.ExecuteAsync(context, parsed, CancellationToken.None);
        Assert.That(refusedCode, Is.EqualTo(1));
        Assert.That(await File.ReadAllTextAsync(ledgerPath), Is.EqualTo(corruptLedger));
        var configBeforeRepair = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(configBeforeRepair.Settings?.Permissions?.CommandRuleConfirmations?.Single().ConfirmationId,
                    Is.EqualTo(commit.ConfirmationId));

        // 传 --yes 后清理当前配置并替换账本，规则保持待确认。
        var yesCode = await RulesCommand.ExecuteAsync(
            context, CommandLine.Parse(["rules", "reset-revocation-ledger", "--yes"]), CancellationToken.None);
        Assert.That(yesCode, Is.EqualTo(0), io.Output);
        AssertRepairedLedger(service.RulesFilePath);
        var repaired = engine.Evaluate(prepared);
        Assert.That(repaired.Decision, Is.EqualTo(PermissionDecision.Ask));
        Assert.That(repaired.MatchedConfirmationId, Is.Null);
        var config = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(config.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
        var loaded = await service.LoadAsync(CancellationToken.None);
        Assert.That(loaded.IsValid, Is.True);
        Assert.That(loaded.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));

        var ledgerSnapshot = await File.ReadAllTextAsync(ledgerPath);
        var priorOutputLength = io.Output.Length;
        var repeatCode = await RulesCommand.ExecuteAsync(context, parsed, CancellationToken.None);
        Assert.That(repeatCode, Is.Zero, io.Output);
        Assert.That(io.Output[priorOutputLength..], Does.Contain("Revocation ledger is readable; nothing to repair."));
        Assert.That(await File.ReadAllTextAsync(ledgerPath), Is.EqualTo(ledgerSnapshot));
    }

    [Test]
    public async Task ProposalFreezesTargetIdentity_RejectsDrift_AndInPlaceOverwriteInvalidatesRule()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var tempBin = Path.Combine(_root, "mutable-tool.exe");
        await File.WriteAllBytesAsync(tempBin, [0x4D, 0x5A, 0x01, 0x02, 0x03, 0x04]);

        var rule = new PersistentCommandRule
        {
            Id               = "freeze-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = tempBin,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--check"]
        };

        // P1-1：提案冻结目标身份后，若提交前程序内容被原地改写，提交必须拒绝。
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        using (var fs = new FileStream(tempBin, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            fs.Position = 2;
            fs.WriteByte(0x99);
        }

        _ = Assert.ThrowsAsync<InvalidDataException>(() => service.CommitProposalAsync(proposal, CancellationToken.None));
        Assert.That(File.Exists(service.RulesFilePath), Is.False);

        // 重新构造提案并提交后生效。
        var freshProposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                               "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(freshProposal, CancellationToken.None);

        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var prep = shell.Prepare(CreateHostDirectCall(tempBin, ["--check"]));
        Assert.That(engine.Evaluate(prep).Decision, Is.EqualTo(PermissionDecision.Allow));

        // P1-1/P1-2：Prepare 阶段不预读宿主文件；匹配阶段按已确认规则校验可执行文件身份与哈希，并在不匹配时拒绝。
        var planWithoutPreHash = new PreparedProcessExecution(tempBin, ["--check"], _workspaceA, 30, false, null);
        var matched = service.TryMatchHostDirect(_workspaceA, planWithoutPreHash);
        Assert.That(matched, Is.Not.Null);
        Assert.That(matched!.ExecutableSha256, Is.Not.Null.And.Not.Empty);
        var mismatchedHashPlan = planWithoutPreHash with { ExecutableSha256 = "sha256:0000" };
        Assert.That(service.TryMatchHostDirect(_workspaceA, mismatchedHashPlan), Is.Null);

        // P1-2：确认后若可执行文件被原地覆写（同路径同文件号、内容变化），规则立即失效。
        using (var fs = new FileStream(tempBin, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            fs.Position = 3;
            fs.WriteByte(0xAA);
        }

        // 同一次加锁加载内即持久撤销：内容哈希变化被观察并立即撤回旧确认。
        var loadedAfterOverwrite = await service.LoadAsync(CancellationToken.None);
        Assert.That(loadedAfterOverwrite.Entries.Single().Status,
                    Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        Assert.That(loadedAfterOverwrite.Entries.Single().Confirmation, Is.Null);
        var cfgAfterOverwrite = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(cfgAfterOverwrite.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(tempBin, ["--check"]))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));
    }

    [Test]
    public async Task ExternalJsonRevocation_PersistsRevocation_AndOldConfirmationGenerationStaysInvalid()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "revoke-persist-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var createProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                            "cli-rules", CancellationToken.None);
        var commit1 = await service.CommitProposalAsync(createProp, CancellationToken.None);

        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var prep            = shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"]));
        var eval1           = engine.Evaluate(prep);
        Assert.That(eval1.Decision, Is.EqualTo(PermissionDecision.Allow));
        var oldDispatch = engine.CreateDispatchAuthorization(prep, engine.AuthorizationRevision,
                                                             matchedRuleId: eval1.MatchedRuleId,
                                                             matchedRuleRevision: eval1.MatchedRuleRevision,
                                                             matchedConfirmationId: eval1.MatchedConfirmationId);

        // P1-3：手动把 JSON 改为 enabled=false 后读取，确认记录被持久化清除。
        var originalJson = await File.ReadAllTextAsync(service.RulesFilePath);
        var disabledJson = originalJson.Replace("\"enabled\": true", "\"enabled\": false", StringComparison.Ordinal);
        await File.WriteAllTextAsync(service.RulesFilePath, disabledJson);

        var afterDisableLoad = await service.LoadAsync(CancellationToken.None);
        Assert.That(afterDisableLoad.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Disabled));
        var configAfterDisable = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(configAfterDisable.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);

        // 把原 JSON 贴回 enabled=true，不能复用旧确认自动复活，必须处于 PendingConfirmation。
        await File.WriteAllTextAsync(service.RulesFilePath, originalJson);
        var afterRestoreLoad = await service.LoadAsync(CancellationToken.None);
        Assert.That(afterRestoreLoad.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        Assert.That(engine.Evaluate(prep).Decision, Is.EqualTo(PermissionDecision.Ask));

        // 即使重新确认同一条规则，也会签发新 ConfirmationId，旧派发凭据仍被 RevalidateForDispatch 拒绝。
        var reconfirmProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Confirm, rule.Id, null,
                                                               afterRestoreLoad.FileRevision, "cli-rules",
                                                               CancellationToken.None);
        var commit2 = await service.CommitProposalAsync(reconfirmProp, CancellationToken.None);
        Assert.That(commit2.ConfirmationId, Is.Not.EqualTo(commit1.ConfirmationId));
        Assert.That(engine.RevalidateForDispatch(prep, null, oldDispatch).Decision, Is.EqualTo(PermissionDecision.Deny));
    }

    [Test]
    public async Task ResetInvalid_AbortsWhenFileRepaired_AndModelListToolRestrictsToWorkspace_AndArgsEscapeJson()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var ruleA = new PersistentCommandRule
        {
            Id               = "ws-a-comma",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["a, b", "c"]
        };
        var ruleB = new PersistentCommandRule
        {
            Id               = "ws-b-secret",
            Enabled          = true,
            WorkspaceRoot    = _workspaceB,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--secret-project-arg"]
        };

        var pA = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, ruleA.Id, ruleA, null,
                                                    "cli-rules", CancellationToken.None);
        // P2-5：参数按带转义 JSON 数组展示，区分单个含逗号参数与多个独立参数。
        Assert.That(pA.DiffLines.Any(line => line.Contains("[\"a, b\",\"c\"]", StringComparison.Ordinal)), Is.True);
        await service.CommitProposalAsync(pA, CancellationToken.None);

        var pB = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, ruleB.Id, ruleB, null,
                                                    "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(pB, CancellationToken.None);

        // P2-4：模型 list_command_rules 仅返回当前工作区规则，不泄露其他项目规则。
        var listTool = new ListCommandRulesTool(service, _workspaceA);
        var listed   = await listTool.ExecuteAsync(listTool.Prepare(new ChatToolCall("c-list", "list_command_rules", "{}")),
                                                   CancellationToken.None);
        Assert.That(listed.Content, Does.Contain("ws-a-comma"));
        Assert.That(listed.Content, Does.Not.Contain("ws-b-secret"));
        Assert.That(listed.Content, Does.Not.Contain("--secret-project-arg"));

        // P2-2：损坏后构造重置提案，但在确认前文件已被修复时，ResetInvalidFileAsync 必须中止并保留有效规则。
        var validBackup = await File.ReadAllTextAsync(service.RulesFilePath);
        await File.WriteAllTextAsync(service.RulesFilePath, "{ broken");
        var staleReset = await service.PrepareResetInvalidProposalAsync("desktop-rules", CancellationToken.None);
        await File.WriteAllTextAsync(service.RulesFilePath, validBackup);

        _ = Assert.ThrowsAsync<InvalidDataException>(() => service.ResetInvalidFileAsync(staleReset, CancellationToken.None));
        var stillValid = await service.LoadAsync(CancellationToken.None);
        Assert.That(stillValid.IsValid, Is.True);
        Assert.That(stillValid.Entries, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task HostBackendLaunchVerification_BlocksInPlaceOverwrite_AndLocksHandleDuringVerification()
    {
        var tempBin = Path.Combine(_root, "launch-verify-tool.exe");
        await File.WriteAllBytesAsync(tempBin, [0x4D, 0x5A, 0x10, 0x20, 0x30, 0x40]);

        Assert.That(PersistentCommandExecutableResolver.TryResolveAbsolute(tempBin, out var resolved, out _), Is.True);
        Assert.That(resolved, Is.Not.Null);

        // 持有 TryOpenAndVerifyLocked 返回的 FileShare.Read 句柄期间，禁止其他句柄写入该可执行文件。
        Assert.That(PersistentCommandExecutableResolver.TryOpenAndVerifyLocked(
                        resolved!.Path, resolved.Identity, resolved.Sha256, out var lockedHandle, out _), Is.True);
        using (lockedHandle)
        {
            Assert.That(() => new FileStream(tempBin, FileMode.Open, FileAccess.Write, FileShare.ReadWrite),
                        Throws.InstanceOf<IOException>());
        }

        // 准备完成后原地覆写可执行文件：HostProcessBackend 在启动前复核失败并抛出 ProcessExecutionStartException。
        var plan = new PreparedProcessExecution(tempBin, ["--version"], _workspaceA, 10, false, null,
                                                ResolvedExecutable: resolved.Path,
                                                ExecutableIdentity: resolved.Identity,
                                                ExecutableSha256: resolved.Sha256);
        using (var fs = new FileStream(tempBin, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            fs.Position = 2;
            fs.WriteByte(0xEE);
        }

        var backend = new HostProcessBackend();
        var capture = new NullOutputCapture();
        await Assert.ThrowsAsync<ProcessExecutionStartException>(
            () => backend.ExecuteAsync(plan, capture, capture, CancellationToken.None));
    }

    [Test]
    public async Task UnpersistedObservedRevocation_StillBlocksMatch_AndPersistsOnceConfigUnlocked()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "pending-revoke-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var createProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                            "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(createProp, CancellationToken.None);

        var originalJson = await File.ReadAllTextAsync(service.RulesFilePath);
        await File.WriteAllTextAsync(service.RulesFilePath,
                                     originalJson.Replace("\"enabled\": true", "\"enabled\": false", StringComparison.Ordinal));

        // 模拟 user-config.json 暂时被其他进程独占锁住导致撤销无法落盘：
        using (new FileStream(_userConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var disabledView = await service.LoadAsync(CancellationToken.None);
            Assert.That(disabledView.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Disabled));

            // 此时即使把 JSON 恢复成 enabled=true，首次观察到的撤销仍在内存中持续阻止旧 ConfirmationId 匹配。
            await File.WriteAllTextAsync(service.RulesFilePath, originalJson);
            var restoredWhileLocked = await service.LoadAsync(CancellationToken.None);
            Assert.That(restoredWhileLocked.Entries.Single().Status,
                        Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));

            var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
            Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"]))).Decision,
                        Is.EqualTo(PermissionDecision.Ask));
        }

        // 解锁 user-config.json 后再次读取，挂起的撤销最终持久化并清除旧确认记录。
        var afterUnlock = await service.LoadAsync(CancellationToken.None);
        Assert.That(afterUnlock.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        var cfg = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(cfg.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
    }

    [Test]
    public async Task AuditAppendFailure_ReportsWarningWithoutHidingCommittedRule()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        Directory.CreateDirectory(service.RulesDirectory);
        var rule = new PersistentCommandRule
        {
            Id               = "audit-warn-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);

        // 独占锁住审计文件，验证规则仍成功提交生效且分开报告 AuditWarning。
        using (new FileStream(service.AuditFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var commit = await service.CommitProposalAsync(proposal, CancellationToken.None);
            Assert.That(commit.Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
            Assert.That(commit.AuditWarning, Is.Not.Null.And.Not.Empty);
        }
    }

    [Test]
    public void Prepare_DoesNotReadOrHashExecutable_BeforePermissionChecks()
    {
        var lockedBin = Path.Combine(_workspaceA, "exclusive-tool.exe");
        File.WriteAllBytes(lockedBin, [0x4D, 0x5A, 0x90, 0x00]);

        var service = new PersistentCommandRuleService(_userConfigPath);
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);

        // 独占打开目标文件，确认 Prepare 与未命中/受限路径的 Evaluate 均不会在审批前打开或读取该文件。
        using (new FileStream(lockedBin, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var workspaceCall = new ChatToolCall("call-ws", "shell", JsonSerializer.Serialize(new
            {
                mode             = "direct",
                executionScope   = "workspace",
                executable       = lockedBin,
                arguments        = new[] { "--check" },
                workingDirectory = "."
            }));
            var wsPrep = shell.Prepare(workspaceCall);
            var wsPlan = FrozenCapabilityScopeReader.TryGetProcessPlan(wsPrep)!;
            Assert.That(wsPlan.ResolvedExecutable, Is.Null);
            Assert.That(wsPlan.ExecutableIdentity, Is.Null);
            Assert.That(wsPlan.ExecutableSha256, Is.Null);

            var hostCall = CreateHostDirectCall(lockedBin, ["--check"]);
            var hostPrep = shell.Prepare(hostCall);
            var hostPlan = FrozenCapabilityScopeReader.TryGetProcessPlan(hostPrep)!;
            Assert.That(hostPlan.ResolvedExecutable, Is.Null);
            Assert.That(hostPlan.ExecutableIdentity, Is.Null);
            Assert.That(hostPlan.ExecutableSha256, Is.Null);

            // 未命中任何规则时，Evaluate 不读取模型指定的宿主文件。
            var eval = engine.Evaluate(hostPrep);
            Assert.That(eval.Decision, Is.EqualTo(PermissionDecision.Ask));

            // 未信任/只读工作区硬限制优先于规则匹配，同样不读取宿主文件。
            var readOnlyEngine = new PermissionEngine(_workspaceA, denyNonReadOnlyCapabilities: true, commandRules: service);
            Assert.That(readOnlyEngine.Evaluate(hostPrep).Decision, Is.EqualTo(PermissionDecision.Deny));
        }
    }

    [Test]
    public async Task HostBackendLaunchVerification_BindsWorkingDirectory_AndRejectsSwappedDirectoryIdentity()
    {
        var dirA = Path.Combine(_workspaceA, "dir-a");
        var dirB = Path.Combine(_workspaceA, "dir-b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        var idA = TinyHarness.Core.Services.Runtime.WindowsSandbox.SandboxFinalPathResolver.TryResolveDirectoryIdentity(dirA);
        var idB = TinyHarness.Core.Services.Runtime.WindowsSandbox.SandboxFinalPathResolver.TryResolveDirectoryIdentity(dirB);
        Assert.That(idA, Is.Not.Null);
        Assert.That(idB, Is.Not.Null);

        // 持有验证目录锁句柄期间，禁止重命名目标目录。
        Assert.That(TinyHarness.Core.Services.Runtime.WindowsSandbox.SandboxFinalPathResolver.TryOpenAndVerifyDirectoryLocked(
                        idA!.FinalPath, idA, _workspaceA, out var lockedDir, out _), Is.True);
        using (lockedDir)
        {
            if (OperatingSystem.IsWindows())
            {
                var movedPath = Path.Combine(_workspaceA, "dir-a-moved");
                Assert.That(() => Directory.Move(dirA, movedPath), Throws.InstanceOf<IOException>());
            }
        }

        // 传入与真实目录身份不匹配的 WorkingDirectoryIdentity（模拟复核后目录被重定向/替换）时拒绝启动。
        var plan = new PreparedProcessExecution(_probeExe, ["--version"], dirA, 10, false, null,
                                                VerifiedWorkingDirectory: idA.FinalPath,
                                                WorkingDirectoryIdentity: idB,
                                                VerifiedWorkspaceRoot: _workspaceA);
        var backend = new HostProcessBackend();
        var capture = new NullOutputCapture();
        await Assert.ThrowsAsync<ProcessExecutionStartException>(
            () => backend.ExecuteAsync(plan, capture, capture, CancellationToken.None));
    }

    [Test]
    public async Task RestartedService_RevalidatesAndLaunchesRealHostProcessWithVerifiedLaunchBinding()
    {
        if (!PersistentCommandExecutableResolver.TryResolve("dotnet", _workspaceA, out var dotnetExec, out _) ||
            dotnetExec is null)
            Assert.Ignore("dotnet executable not available on PATH.");

        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "restart-real-dotnet-version",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = "sub",
            Executable       = dotnetExec.Path,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        var commit = await service.CommitProposalAsync(proposal, CancellationToken.None);
        Assert.That(commit.Status, Is.EqualTo(PersistentCommandRuleStatus.Active));

        // 模拟重启后重建服务、引擎与 Shell，完整走 Evaluate -> RevalidateForDispatch -> 实际宿主进程启动。
        var restartedService  = new PersistentCommandRuleService(_userConfigPath);
        var (shell2, engine2) = CreateShellAndEngine(_workspaceA, restartedService);
        var call              = CreateHostDirectCall("dotnet", ["--version"], "sub");
        var prep2             = shell2.Prepare(call);
        var eval2             = engine2.Evaluate(prep2);
        Assert.That(eval2.Decision, Is.EqualTo(PermissionDecision.Allow));
        Assert.That(eval2.MatchedRuleId, Is.EqualTo(commit.RuleId));

        var dispatchAuth = engine2.CreateDispatchAuthorization(prep2, engine2.AuthorizationRevision,
                                                               matchedRuleId: eval2.MatchedRuleId,
                                                               matchedRuleRevision: eval2.MatchedRuleRevision,
                                                               matchedConfirmationId: eval2.MatchedConfirmationId);
        await using var startLock = await restartedService.AcquireExecutionLockAsync(CancellationToken.None);
        var revalidated = engine2.RevalidateForDispatch(prep2, null, dispatchAuth, ruleLockHeld: true);
        Assert.That(revalidated.Decision, Is.EqualTo(PermissionDecision.Allow));
        Assert.That(revalidated.LaunchBinding, Is.Not.Null);
        Assert.That(revalidated.LaunchBinding!.WorkingDirectoryFinalPath, Is.EqualTo(
                        TinyHarness.Core.Services.Runtime.WindowsSandbox.SandboxFinalPathResolver.TryGetFinalDirectoryPath(_subDirA)));

        using var lockScope = HostProcessDispatchLock.Attach(startLock, revalidated.LaunchBinding);
        var result = await shell2.ExecuteAsync(prep2, CancellationToken.None);
        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(result.Content, Does.Contain("Exit code: 0"));
    }

    [Test]
    public async Task ConcurrentLoadAndCommit_DoesNotRevokeNewlyWrittenConfirmation()
    {
        var writerService = new PersistentCommandRuleService(_userConfigPath);
        var readerService = new PersistentCommandRuleService(_userConfigPath);

        using var cts = new CancellationTokenSource();
        var readerTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                _ = await readerService.LoadAsync(CancellationToken.None);
                _ = readerService.LoadSync();
            }
        });

        try
        {
            for (var i = 0; i < 6; i++)
            {
                var rule = new PersistentCommandRule
                {
                    Id               = $"concurrent-rule-{i}",
                    Enabled          = true,
                    WorkspaceRoot    = _workspaceA,
                    WorkingDirectory = ".",
                    Executable       = _probeExe,
                    Match            = PersistentCommandRuleMatchKind.Exact,
                    Arguments        = ["--version", i.ToString()]
                };
                var prop = await writerService.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule,
                                                                    null, "cli-rules", CancellationToken.None);
                var commit = await writerService.CommitProposalAsync(prop, CancellationToken.None);
                Assert.That(commit.Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
            }
        }
        finally
        {
            await cts.CancelAsync();
            await readerTask;
        }

        var finalLoaded = await readerService.LoadAsync(CancellationToken.None);
        Assert.That(finalLoaded.IsValid, Is.True);
        Assert.That(finalLoaded.Entries.Count, Is.EqualTo(6));
        Assert.That(finalLoaded.Entries.All(e => e.Status == PersistentCommandRuleStatus.Active), Is.True);
    }

    [Test]
    public async Task CommitProposal_DetectsManualEditBeforeAtomicReplace_AndPreservesManualFile()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "manual-edit-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var createProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                            "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(createProp, CancellationToken.None);

        var disableProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Disable, rule.Id, null, null,
                                                             "cli-rules", CancellationToken.None);

        // 模拟手工编辑器在提交前修改了文件（新增了另一条规则或停用修改），提交应报基线冲突并保留手工内容。
        var manualJson = (await File.ReadAllTextAsync(service.RulesFilePath))
            .Replace("\"--version\"", "\"--info\"", StringComparison.Ordinal);
        await File.WriteAllTextAsync(service.RulesFilePath, manualJson);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => service.CommitProposalAsync(disableProp, CancellationToken.None));
        Assert.That(await File.ReadAllTextAsync(service.RulesFilePath), Is.EqualTo(manualJson));
    }

    [TestCase(PersistentCommandRuleAction.Disable)]
    [TestCase(PersistentCommandRuleAction.Delete)]
    public async Task RevokingProposal_WhenAnotherRuleIsManuallyEdited_PreservesFileAndBothConfirmations(
        PersistentCommandRuleAction action)
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "manual-edit-race-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var createProp = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                            "cli-rules", CancellationToken.None);
        var target = await service.CommitProposalAsync(createProp, CancellationToken.None);
        var otherRule = rule with { Id = "other-manual-edit-rule", Arguments = ["--info"] };
        var otherProposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, otherRule.Id,
                                                               otherRule, null, "cli-rules", CancellationToken.None);
        var other = await service.CommitProposalAsync(otherProposal, CancellationToken.None);

        const string earlierRevocation = "previously-revoked-id";
        await using (var ruleLock = await service.AcquireExecutionLockAsync(CancellationToken.None))
        {
            await PersistentCommandRuleStore.AppendRevocationsLockedAsync(service.RulesFilePath, [earlierRevocation],
                                                                          CancellationToken.None);
        }

        var proposal = await service.PrepareProposalAsync(action, rule.Id, null, null, "cli-rules", CancellationToken.None);
        var originalRules = await File.ReadAllTextAsync(service.RulesFilePath);
        var originalConfig = await File.ReadAllTextAsync(_userConfigPath);
        var manualJson = originalRules.Replace("\"--info\"", "\"--list-sdks\"", StringComparison.Ordinal);
        service.BeforeAtomicReplaceHookForTests = () => File.WriteAllText(service.RulesFilePath, manualJson);

        var conflict = await Assert.ThrowsAsync<InvalidDataException>(
            () => service.CommitProposalAsync(proposal, CancellationToken.None));
        Assert.That(conflict!.Message, Does.Contain("modified externally"));
        Assert.That(await File.ReadAllTextAsync(service.RulesFilePath), Is.EqualTo(manualJson));
        Assert.That(await File.ReadAllTextAsync(_userConfigPath), Is.EqualTo(originalConfig));
        var (ledgerIds, ledgerError) = PersistentCommandRuleStore.ReadRevocationLedger(service.RulesFilePath);
        Assert.That(ledgerError, Is.Null);
        Assert.That(ledgerIds, Is.EquivalentTo(new[] { earlierRevocation }));

        // 正常加载只撤销手工改动的规则。恢复外部规则和旧配置后，这条已撤确认仍不能重新生效。
        var restarted = new PersistentCommandRuleService(_userConfigPath);
        var reloaded = await restarted.LoadAsync(CancellationToken.None);
        Assert.That(reloaded.IsValid, Is.True);
        Assert.That(reloaded.Entries.Single(e => e.Rule.Id == rule.Id).Confirmation?.ConfirmationId,
                    Is.EqualTo(target.ConfirmationId).And.Not.Null);
        Assert.That(reloaded.Entries.Single(e => e.Rule.Id == otherRule.Id).Status,
                    Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        Assert.That(PersistentCommandRuleStore.ReadRevocationLedger(service.RulesFilePath).Ids,
                    Does.Contain(other.ConfirmationId));

        await File.WriteAllTextAsync(service.RulesFilePath, originalRules);
        await File.WriteAllTextAsync(_userConfigPath, originalConfig);
        var restored = restarted.LoadSync();
        Assert.That(restored.Entries.Single(e => e.Rule.Id == rule.Id).Confirmation?.ConfirmationId,
                    Is.EqualTo(target.ConfirmationId));
        Assert.That(restored.Entries.Single(e => e.Rule.Id == otherRule.Id).Status,
                    Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
    }

    [TestCase(PersistentCommandRuleAction.Disable, false)]
    [TestCase(PersistentCommandRuleAction.Delete, false)]
    [TestCase(PersistentCommandRuleAction.Disable, true)]
    public async Task RevokingProposal_AfterLedgerWrite_RejectsRestoredConfirmation(
        PersistentCommandRuleAction action, bool interruptBeforeReplace)
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id            = "ledger-backed-management-revocation",
            WorkspaceRoot = _workspaceA,
            Executable    = _probeExe,
            Arguments     = ["--version"]
        };
        var create = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                        "cli-rules", CancellationToken.None);
        var created = await service.CommitProposalAsync(create, CancellationToken.None);
        Assert.That(created.ConfirmationId, Is.Not.Null);
        var proposal = await service.PrepareProposalAsync(action, rule.Id, null, null, "cli-rules", CancellationToken.None);
        var originalRules = await File.ReadAllTextAsync(service.RulesFilePath);
        var originalConfig = await File.ReadAllTextAsync(_userConfigPath);

        service.BeforeAtomicReplaceHookForTests = () =>
        {
            Assert.That(PersistentCommandRuleStore.ReadRevocationLedger(service.RulesFilePath).Ids,
                        Does.Contain(created.ConfirmationId));
            Assert.That(File.ReadAllText(_userConfigPath), Is.EqualTo(originalConfig));
            if (interruptBeforeReplace) throw new IOException("Simulated interruption before rules-file replacement.");
        };

        if (interruptBeforeReplace)
        {
            var error = await Assert.ThrowsAsync<IOException>(
                () => service.CommitProposalAsync(proposal, CancellationToken.None));
            Assert.That(error!.Message, Does.Contain("revoked in the ledger"));
            Assert.That(error.InnerException?.Message, Is.EqualTo("Simulated interruption before rules-file replacement."));
            Assert.That(await File.ReadAllTextAsync(service.RulesFilePath), Is.EqualTo(originalRules));
            Assert.That(await File.ReadAllTextAsync(_userConfigPath), Is.EqualTo(originalConfig));
        }
        else
        {
            await service.CommitProposalAsync(proposal, CancellationToken.None);
            var ruleSet = await PersistentCommandRuleStore.LoadAsync(service.RulesFilePath, CancellationToken.None);
            if (action == PersistentCommandRuleAction.Delete)
                Assert.That(ruleSet.Rules, Is.Empty);
            else
                Assert.That(ruleSet.Rules.Single().Enabled, Is.False);

            var config = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
            Assert.That(config.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
            await File.WriteAllTextAsync(service.RulesFilePath, originalRules);
            await File.WriteAllTextAsync(_userConfigPath, originalConfig);
        }

        var restarted = new PersistentCommandRuleService(_userConfigPath);
        Assert.That(restarted.LoadSync().Entries.Single().Status,
                    Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
    }

    [Test]
    public async Task ObservedIdentityDrift_IsRemembered_AndOldConfirmationDoesNotReviveAfterRestore()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "drift-memory-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = "sub",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        var commit = await service.CommitProposalAsync(proposal, CancellationToken.None);
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"], "sub"))).Decision,
                    Is.EqualTo(PermissionDecision.Allow));

        // 观察一次身份漂移：规则文本保持不变，但同路径替换工作子目录（目录身份变化）。
        // 首次加载如实展示 WorkspaceChanged，同时把该确认记入待撤集合。
        Directory.Delete(_subDirA, true);
        Directory.CreateDirectory(_subDirA);
        // 首次观察到漂移的同一次加锁加载内即持久撤销：另一进程或重启进程拿不到旧确认。
        var drifted = await service.LoadAsync(CancellationToken.None);
        Assert.That(drifted.Entries.Single().Status,
                    Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation),
                    "首次观察必须在同一次加载内撤销确认。");
        Assert.That(drifted.Entries.Single().Confirmation, Is.Null);
        var cfgAfterRevocation = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(cfgAfterRevocation.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);

        // 新建服务实例（等价于另一进程/重启）读取磁盘，同样看不到旧确认。
        var otherProcess = new PersistentCommandRuleService(_userConfigPath);
        var otherLoaded   = await otherProcess.LoadAsync(CancellationToken.None);
        Assert.That(otherLoaded.Entries.Single().Status,
                    Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));

        // 恢复原目录（同路径重建为原始子目录）：旧确认已撤销，不得自动复活。
        var restored = await service.LoadAsync(CancellationToken.None);
        Assert.That(restored.Entries.Single().Status,
                    Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation),
                    "已观察到的失效必须被记住，原程序恢复后不得自动重新生效。");
        Assert.That(restored.Entries.Single().Confirmation, Is.Null);
        Assert.That(commit.ConfirmationId, Is.Not.Null);

        var (shellAfterRestore, engineAfterRestore) = CreateShellAndEngine(_workspaceA, service);
        Assert.That(engineAfterRestore.Evaluate(
                        shellAfterRestore.Prepare(CreateHostDirectCall(_probeExe, ["--version"], "sub"))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));
    }

    [Test]
    public async Task SyncLoad_WithCorruptUserConfig_FallsBackToOrdinaryApproval()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "corrupt-config-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(proposal, CancellationToken.None);

        // 用户配置（可信确认来源）损坏：加载必须按 fail-closed 撤回规则授权，而不是把解析异常抛出。
        await File.WriteAllTextAsync(_userConfigPath, "{ not json");
        var loaded = service.LoadSync();
        Assert.That(loaded.IsValid, Is.False);
        Assert.That(loaded.Entries, Is.Empty);

        // 权限匹配不抛异常，回落普通审批。
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var eval = engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"])));
        Assert.That(eval.Decision, Is.EqualTo(PermissionDecision.Ask));
    }

    [Test]
    public async Task ConfirmedRule_WorkingDirectoryReplacedAtSamePath_DoesNotMatchUntilReconfirmed()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "cwd-identity-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = "sub",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        // 确认记录必须携带工作目录身份。
        Assert.That(proposal.FrozenWorkingDirectoryIdentity, Is.Not.Null);
        await service.CommitProposalAsync(proposal, CancellationToken.None);

        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"], "sub"))).Decision,
                    Is.EqualTo(PermissionDecision.Allow));

        // 同路径替换工作子目录：路径不变、目录身份变化，旧确认不得复用。
        Directory.Delete(_subDirA, true);
        Directory.CreateDirectory(_subDirA);

        var (shell2, engine2) = CreateShellAndEngine(_workspaceA, service);
        Assert.That(engine2.Evaluate(shell2.Prepare(CreateHostDirectCall(_probeExe, ["--version"], "sub"))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));

        // 同一次替换会被观察为 WorkspaceChanged，随后确认被记住失效并持久撤销。
        var reloaded = await service.LoadAsync(CancellationToken.None);
        Assert.That(reloaded.Entries.Single().Status,
                    Is.AnyOf(PersistentCommandRuleStatus.WorkspaceChanged,
                             PersistentCommandRuleStatus.PendingConfirmation));
        var afterRevocation = await service.LoadAsync(CancellationToken.None);
        Assert.That(afterRevocation.Entries.Single().Status,
                    Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        Assert.That(afterRevocation.Entries.Single().Confirmation, Is.Null);
    }

    [Test]
    public async Task ManageCommandRules_PrepareReadsNoHostFile_AndRuleTargetBoundaryIsCheckedBeforeReading()
    {
        var service  = new PersistentCommandRuleService(_userConfigPath);
        var editTool = new ManageCommandRulesTool(service, _workspaceA);

        // 规则文件不存在时 Prepare 仍成功：Prepare 不读取规则文件，也不解析可执行文件。
        var args = new JsonObject
        {
            ["action"]           = "create",
            ["ruleId"]           = "no-read-rule",
            ["expectedRevision"] = "sha256:whatever",
            ["executable"]       = @"C:\Windows\System32\config\SAM",
            ["match"]            = "exact",
            ["arguments"]        = new JsonArray((JsonNode?)JsonValue.Create("--version"))
        };
        var prep = await editTool.PrepareAsync(
            new ChatToolCall("c1", "manage_command_rules", args.ToJsonString()), CancellationToken.None);
        Assert.That(prep.ExecutionPlan, Is.InstanceOf<ManageCommandRulesTool.PreparedRuleChange>());
        Assert.That(File.Exists(service.RulesFilePath), Is.False);

        // 授权点的资源边界判定必须拒绝权限系统保护目标，使提案构建不会读取该目标。
        // 注入真实资源策略：未注入时引擎按 fail-closed 分类，任何目标都不可读。
        var permissionSystemRoots = new[] { Path.GetTempPath() };
        var engine = new PermissionEngine(_workspaceA,
                                          resourcePolicy : new ResourceAccessPolicy(_workspaceA,
                                              permissionSystemRoots : permissionSystemRoots),
                                          commandRules : service);
        Assert.That(engine.IsReadAllowedWithoutApproval(Path.Combine(Path.GetTempPath(), "protected.txt")), Is.False);
        Assert.That(engine.IsReadAllowedWithoutApproval(_probeExe), Is.True);
    }

    [Test]
    public async Task ConfirmedRuleProposalDispatch_RejectsProposalThatNoLongerMatchesPreparedChange()
    {
        var service  = new PersistentCommandRuleService(_userConfigPath);
        var editTool = new ManageCommandRulesTool(service, _workspaceA);
        var args = new JsonObject
        {
            ["action"]           = "create",
            ["ruleId"]           = "dispatch-match-rule",
            ["expectedRevision"] = "sha256:base",
            ["executable"]       = _probeExe,
            ["match"]            = "exact",
            ["arguments"]        = new JsonArray((JsonNode?)JsonValue.Create("--version"))
        };
        var prep = await editTool.PrepareAsync(
            new ChatToolCall("c1", "manage_command_rules", args.ToJsonString()), CancellationToken.None);

        var service2 = new PersistentCommandRuleService(Path.Combine(_userConfigDir, "other-config.json"));
        var foreignProposal = await service2.PrepareProposalAsync(
            PersistentCommandRuleAction.Create, "other-rule",
            new PersistentCommandRule
            {
                Id               = "other-rule",
                WorkspaceRoot    = _workspaceB,
                WorkingDirectory = ".",
                Executable       = _probeExe,
                Arguments        = ["--version"]
            },
            null, "cli-rules", CancellationToken.None);

        var engine   = new PermissionEngine(_workspaceA, commandRules: service);
        var dispatch = engine.CreateConfirmedRuleWriteDispatchAuthorization(prep, engine.AuthorizationRevision,
                                                                           foreignProposal);
        var result = engine.RevalidateForDispatch(prep, null, dispatch);
        Assert.That(result.Decision, Is.EqualTo(PermissionDecision.Deny));
        Assert.That(result.Reason, Does.Contain("no longer matches").IgnoreCase);
    }

    [Test]
    public async Task ApprovedHostTarget_IsSharedBySingleApprovalAndSaveRule_AndLaunchUsesCardIdentity()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var call = CreateHostDirectCall(_probeExe, ["--version"]);
        var prep = shell.Prepare(call);
        var eval = engine.Evaluate(prep);
        Assert.That(eval.Decision, Is.EqualTo(PermissionDecision.Ask));

        // 审批卡展示的身份由 Agent Loop 的解析入口产生；这里构造等价绑定，验证单次派发同样复核该身份。
        var plan = FrozenCapabilityScopeReader.TryGetProcessPlan(prep)!;
        var target = new PermissionEngine.ApprovedHostTarget(
            _probeExe, SandboxFinalPathResolver.TryResolveFileIdentity(_probeExe)!,
            "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(_probeExe))),
            SandboxFinalPathResolver.TryGetFinalDirectoryPath(_workspaceA)!,
            SandboxFinalPathResolver.TryGetFinalDirectoryPath(_workspaceA)!,
            SandboxFinalPathResolver.TryResolveDirectoryIdentity(_workspaceA)!);

        var dispatch = engine.CreateApprovedHostDispatchAuthorization(prep, engine.AuthorizationRevision, target);
        var revalidated = engine.RevalidateForDispatch(prep, null, dispatch);
        Assert.That(revalidated.Decision, Is.EqualTo(PermissionDecision.Allow));
        Assert.That(revalidated.LaunchBinding, Is.Not.Null);
        Assert.That(revalidated.LaunchBinding!.ResolvedExecutable, Is.EqualTo(_probeExe));
        Assert.That(revalidated.LaunchBinding.AllowInterpreters, Is.True);
        Assert.That(revalidated.LaunchBinding.WorkingDirectoryFinalPath, Is.EqualTo(target.WorkingDirectoryFinalPath));

        // 单次凭据只能用一次。
        Assert.That(engine.RevalidateForDispatch(prep, null, dispatch).Decision, Is.EqualTo(PermissionDecision.Deny));
    }

    [Test]
    public void DisallowedInterpreters_RejectedByPolicyAndRuleCreation()
    {
        string[] disallowed =
        [
            @"C:\Tools\python.exe",
            @"C:\Tools\python3.exe",
            @"C:\Tools\python3.12.exe",
            @"C:\Tools\py.exe",
            @"C:\Tools\node.exe",
            @"C:\Tools\deno.exe",
            @"C:\Tools\bun.exe",
            @"C:\Tools\ruby.exe",
            @"C:\Tools\perl.exe",
            @"C:\Tools\php.exe",
            @"C:\Tools\lua5.4.exe",
            @"C:\Windows\System32\cmd.exe",
            @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
            @"C:\Program Files\PowerShell\7\pwsh.exe",
            @"C:\Tools\bash.exe",
            @"C:\Windows\System32\wscript.exe",
            @"C:\Windows\System32\cscript.exe",
            @"C:\Windows\System32\mshta.exe"
        ];
        foreach (var path in disallowed)
            Assert.That(PersistentCommandExecutableResolver.IsDisallowedExecutable(path), Is.True, path);

        string[] allowed =
        [
            @"C:\Program Files\dotnet\dotnet.exe",
            @"C:\Program Files\Git\cmd\git.exe",
            @"C:\Users\dev\.cargo\bin\cargo.exe"
        ];
        foreach (var path in allowed)
            Assert.That(PersistentCommandExecutableResolver.IsDisallowedExecutable(path), Is.False, path);

        var fakePython = Path.Combine(_root, "python.exe");
        File.Copy(_probeExe, fakePython, overwrite: true);
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "reject-python",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = fakePython,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["-c", "print(1)"]
        };
        Assert.ThrowsAsync<InvalidDataException>(
            () => service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                               "cli-rules", CancellationToken.None));
    }

    [Test]
    public async Task DuplicateJsonKeys_ReturnsInvalidRulesFileState_InsteadOfThrowingArgumentException()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        Directory.CreateDirectory(service.RulesDirectory);

        var duplicateRootJson = """
            {
              "schemaVersion": 1,
              "schemaVersion": 1,
              "rules": []
            }
            """;
        await File.WriteAllTextAsync(service.RulesFilePath, duplicateRootJson);

        var loadedAsync = await service.LoadAsync(CancellationToken.None);
        Assert.That(loadedAsync.IsValid, Is.False);
        Assert.That(loadedAsync.FileError, Does.Contain("duplicate JSON property"));

        var loadedSync = service.LoadSync();
        Assert.That(loadedSync.IsValid, Is.False);

        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var eval = engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"])));
        Assert.That(eval.Decision, Is.EqualTo(PermissionDecision.Ask));

        var resetProposal = await service.PrepareResetInvalidProposalAsync("cli-rules", CancellationToken.None);
        Assert.That(resetProposal.ObservedFileError, Does.Contain("duplicate JSON property"));

        // 规则项内部重复键同样走损坏文件处理。
        var duplicateRuleJson = $$"""
            {
              "schemaVersion": 1,
              "rules": [
                {
                  "id": "dup-field",
                  "enabled": true,
                  "enabled": false,
                  "decision": "allow",
                  "executionScope": "host",
                  "workspaceRoot": {{JsonSerializer.Serialize(_workspaceA)}},
                  "workingDirectory": ".",
                  "executable": {{JsonSerializer.Serialize(_probeExe)}},
                  "match": "exact",
                  "arguments": ["--version"]
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(service.RulesFilePath, duplicateRuleJson);
        var loadedDupRule = await service.LoadAsync(CancellationToken.None);
        Assert.That(loadedDupRule.IsValid, Is.False);
        Assert.That(loadedDupRule.FileError, Does.Contain("duplicate JSON property"));
    }

    // ---- 审批卡到实际后端的端到端回归（单次 / 精确保存 / 前缀保存）----

    [Test]
    public async Task EndToEnd_AgentLoop_SingleApproval_LaunchesWithApprovedCardIdentity()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var (result, reported, _) = await RunAgentLoopHostCommandAsync(
            service, () => ApprovalResolution.Granted(GrantScope.SingleOperation));

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(reported, Does.Contain("Exit code: 0"), "单次批准必须真实启动并在审批卡所示身份下执行。");
        Assert.That(File.Exists(service.RulesFilePath), Is.False, "单次批准不写规则文件。");
    }

    [Test]
    public async Task EndToEnd_AgentLoop_ApproveAndSaveExact_CommitsRuleAndLaunchesThroughRuleBinding()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var (result, reported, _) = await RunAgentLoopHostCommandAsync(
            service, () => ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact));

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(reported, Does.Contain("Exit code: 0"), reported);

        var loaded = await service.LoadAsync(CancellationToken.None);
        Assert.That(loaded.Entries, Has.Count.EqualTo(1));
        Assert.That(loaded.Entries[0].Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
        Assert.That(loaded.Entries[0].Rule.Match, Is.EqualTo(PersistentCommandRuleMatchKind.Exact));
    }

    [Test]
    public async Task EndToEnd_AgentLoop_ApproveAndSavePrefix_CommitsPrefixRuleAndLaunches()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var (result, reported, _) = await RunAgentLoopHostCommandAsync(
            service, () => ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Prefix));

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(reported, Does.Contain("Exit code: 0"), reported);

        var loaded = await service.LoadAsync(CancellationToken.None);
        Assert.That(loaded.Entries, Has.Count.EqualTo(1));
        Assert.That(loaded.Entries[0].Rule.Match, Is.EqualTo(PersistentCommandRuleMatchKind.Prefix));
        Assert.That(loaded.Entries[0].Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
    }

    /// <summary>
    ///     <para>
    ///         用脚本模型驱动一次真实 AgentLoop 宿主命令：审批回调返回给定结论，Shell 走真实宿主后端，
    ///         并回传工具实际返回给模型的文本，用于断言命令确实启动。
    ///     </para>
    ///     <para>
    ///         Drives one real AgentLoop host command with a scripted model: the approval callback returns the
    ///         given resolution, the shell uses the real host backend, and the tool text returned to the model is
    ///         captured to assert the command actually started.
    ///     </para>
    /// </summary>
    private async Task<(AgentResult Result, string Reported, bool LockHeldDuringStart)>
        RunAgentLoopHostCommandAsync(
            PersistentCommandRuleService ruleService, Func<ApprovalResolution> approval,
            Action<PermissionEngine>? invalidateBeforeDispatch = null,
            bool                      observeLockDuringStart   = false)
    {
        var lockHeld = false;
        if (!PersistentCommandExecutableResolver.TryResolve("dotnet", _workspaceA, out var dotnetExec, out _) ||
            dotnetExec is null)
            Assert.Ignore("dotnet executable is not resolvable on PATH.");

        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("shell",
                                               JsonSerializer.Serialize(new
                                               {
                                                   mode             = "direct",
                                                   executionScope   = "host",
                                                   executable       = dotnetExec.Path,
                                                   arguments        = new[] { "--version" },
                                                   workingDirectory = "."
                                               })));
        client.Enqueue(FakeChatClient.Text("done"));

        var workspace = new Workspace(_workspaceA, true);
        // observeLockDuringStart：宿主后端在真正启动前探测规则锁占用，证明首次保存派发确实在持锁窗口内。
        IProcessExecutionBackend hostBackend = observeLockDuringStart
            ? new LockProbeBackend(ruleService, () => lockHeld = true,
                                   new TinyHarness.Core.Services.Runtime.HostProcessBackend())
            : new TinyHarness.Core.Services.Runtime.HostProcessBackend();
        var host = new ShellTool(workspace, processBackend : hostBackend,
                                 executionPolicy : ProcessExecutionPolicy.Host());
        var restricted = new ShellTool(workspace, executionPolicy : new ProcessExecutionPolicy
        {
            Backend        = ProcessExecutionBackendKind.WindowsSandbox,
            DisplayName    = "sandbox",
            PolicyIdentity = "sandbox-policy"
        });
        var shell    = new PermissionShellTool(restricted, host);
        // 注入真实资源策略：审批卡的目标解析只在引擎判定目标可读时发生，「批准并保存」选项才出现。
        var engine = new PermissionEngine(_workspaceA,
                                          resourcePolicy : new ResourceAccessPolicy(_workspaceA),
                                          commandRules : ruleService);
        var approver = new StubApprovalProvider(request =>
        {
            // 审批卡必须携带后端隔离与可执行文件事实；保存选项只在冻结目标可核实后出现。
            Assert.That(request.DisplayNotes, Is.Not.Null.And.Not.Empty);
            return approval();
        });
        // 执行检查点在凭据签发之后、派发复核之前触发：这里注入失效才真正命中派发前的复核。
        // （审批回调内注入会被审批返回时的既有修订检查提前拦下，无法区分实现。）
        Func<IReadOnlyList<ToolCallRecord>, CancellationToken, Task>? checkpoint =
            invalidateBeforeDispatch is null
                ? null
                : (_, _) =>
                {
                    invalidateBeforeDispatch(engine);
                    return Task.CompletedTask;
                };

        var loop = new AgentLoop(client, new ToolRegistry([shell]), new AgentOptions
        {
            Model                     = "test-model",
            MaxAgentSteps             = 10,
            DefaultToolTimeoutSeconds = 30
        }, engine, approver, executionCheckpoint : checkpoint);

        var result = await loop.RunAsync("sys", "run the host command", CancellationToken.None);
        var reported = string.Join("\n", loop.History.Where(message => message.Role == ChatRole.Tool)
                                                      .Select(message => message.Content));
        return (result, reported, lockHeld);
    }

    /// <summary>
    ///     <para>与真实宿主命令辅助相同，但注入会话记录器，用于验证持锁提交后的日志路径。</para>
    ///     <para>Same as the real host-command helper but with a session recorder, used to verify the post-commit logging path.</para>
    /// </summary>
    private async Task<(AgentResult Result, string Reported)> RunAgentLoopHostCommandWithRecorderAsync(
        PersistentCommandRuleService ruleService, Func<ApprovalResolution> approval, IRunRecorder recorder)
    {
        if (!PersistentCommandExecutableResolver.TryResolve("dotnet", _workspaceA, out var dotnetExec, out _) ||
            dotnetExec is null)
            Assert.Ignore("dotnet executable is not resolvable on PATH.");

        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("shell",
                                               JsonSerializer.Serialize(new
                                               {
                                                   mode             = "direct",
                                                   executionScope   = "host",
                                                   executable       = dotnetExec.Path,
                                                   arguments        = new[] { "--version" },
                                                   workingDirectory = "."
                                               })));
        client.Enqueue(FakeChatClient.Text("done"));

        var workspace = new Workspace(_workspaceA, true);
        var host      = new ShellTool(workspace, executionPolicy : ProcessExecutionPolicy.Host());
        var restricted = new ShellTool(workspace, executionPolicy : new ProcessExecutionPolicy
        {
            Backend        = ProcessExecutionBackendKind.WindowsSandbox,
            DisplayName    = "sandbox",
            PolicyIdentity = "sandbox-policy"
        });
        var shell    = new PermissionShellTool(restricted, host);
        var engine   = new PermissionEngine(_workspaceA,
                                            resourcePolicy : new ResourceAccessPolicy(_workspaceA),
                                            commandRules : ruleService);
        var approver = new StubApprovalProvider(_ =>
            ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact));
        var loop = new AgentLoop(client, new ToolRegistry([shell]), new AgentOptions
        {
            Model                     = "test-model",
            MaxAgentSteps             = 10,
            DefaultToolTimeoutSeconds = 30
        }, engine, approver, recorder);

        var result = await loop.RunAsync("sys", "run the host command", CancellationToken.None);
        var reported = string.Join("\n", loop.History.Where(message => message.Role == ChatRole.Tool)
                                                      .Select(message => message.Content));
        return (result, reported);
    }

    // ---- 复审补充：原批准失效不落盘 / 首次保存派发持规则锁到启动 ----

    [Test]
    public async Task RebindToRuleDispatch_KeepsOriginalRevision_AndRevokedApprovalCannotBeRefreshed()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "rebind-revision-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        var commit = await service.CommitProposalAsync(proposal, CancellationToken.None);

        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var prep     = shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"]));
        var original = engine.CreateDispatchAuthorization(prep, engine.AuthorizationRevision,
                                                          singleOperationApproved: true);

        // 原批准签发后授权修订变化（撤销全部授权），原凭据即失效。
        engine.RevokeGrants();
        var rebound = engine.RebindToRuleDispatch(original, prep, commit);

        // 换绑沿用原修订，不得刷新为当前修订。
        Assert.That(rebound.AuthorizationRevision, Is.EqualTo(original.AuthorizationRevision));
        Assert.That(rebound.AuthorizationRevision, Is.Not.EqualTo(engine.AuthorizationRevision));

        // 换绑后的凭据同样因修订不再匹配而被拒绝派发。
        var revalidated = engine.RevalidateForDispatch(prep, null, rebound);
        Assert.That(revalidated.Decision, Is.EqualTo(PermissionDecision.Deny),
                    "已失效的批准不能借换绑变成有效凭据。");
    }

    [Test]
    public async Task ApproveAndSave_WhenApprovalInvalidatedBeforeDispatch_DoesNotWriteRule()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var (result, reported, _) = await RunAgentLoopHostCommandAsync(
            service,
            () => ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact),
            invalidateBeforeDispatch : engine => engine.RevokeGrants());

        // 命令未启动，且规则文件从未写出：原批准在最终复核时已失效。
        Assert.That(reported, Does.Not.Contain("Exit code: 0"), reported);
        Assert.That(File.Exists(service.RulesFilePath), Is.False,
                    "原批准失效时「批准并保存」不得落盘。");
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed),
                    "循环把拒绝作为工具结果返回，不视为致命错误。");
    }

    [Test]
    public async Task ApproveAndSave_FirstDispatch_RevalidatesUnderRuleLock()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var (result, reported, lockHeldDuringStart) = await RunAgentLoopHostCommandAsync(
            service,
            () => ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact),
            observeLockDuringStart : true);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(reported, Does.Contain("Exit code: 0"), reported);
        Assert.That(lockHeldDuringStart, Is.True,
                    "保存后的首次执行必须在持有跨进程规则锁的路径中复核到启动。");
    }

    /// <summary>
    ///     <para>
    ///         测试探针后端：真正启动前尝试以独占方式打开规则锁文件；打不开说明派发路径正持有跨进程规则锁。
    ///         探测不改写执行行为，也不吞掉内层异常。
    ///     </para>
    ///     <para>
    ///         Test probe backend: before delegating, tries to open the rule lock file exclusively; failing to open
    ///         proves the dispatch path holds the cross-process rule lock. The probe changes no execution behavior
    ///         and never swallows inner exceptions.
    ///     </para>
    /// </summary>
    private sealed class LockProbeBackend(
        PersistentCommandRuleService ruleService, Action onLockObserved, IProcessExecutionBackend inner)
        : IProcessExecutionBackend
    {
        public Task<ProcessExecutionResult> ExecuteAsync(
            PreparedProcessExecution execution, IProcessOutputCapture stdoutCapture,
            IProcessOutputCapture stderrCapture, CancellationToken cancellationToken)
        {
            var lockPath = PersistentCommandRuleStore.GetLockFilePath(ruleService.RulesFilePath);
            try
            {
                using var probe = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                                                 FileShare.None);
            }
            catch (IOException)
            {
                // 锁被派发路径持有：这正是要验证的「复核到启动」窗口。
                onLockObserved();
            }

            return inner.ExecuteAsync(execution, stdoutCapture, stderrCapture, cancellationToken);
        }
    }

    [Test]
    public async Task ApproveAndSave_WithSessionRecorder_RecordsAllowWithoutReacquiringRuleLock()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var recorder = new RecordingRecorder();
        var (result, reported) = await RunAgentLoopHostCommandWithRecorderAsync(
            service, () => ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact), recorder);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(reported, Does.Contain("Exit code: 0"), reported);

        // 持锁提交后记录审批结论：不得重新求值，因此记录的是 Allow 而不是 Ask，且整轮未因抢锁超时失败。
        Assert.That(recorder.PermissionOutcomes, Is.Not.Empty);
        Assert.That(recorder.PermissionOutcomes,
                    Has.Some.StartsWith("allow (single operation + saved persistent-rule"),
                    "「批准并保存」的审计结论必须直接来自已有提交结果。");
        // 审批阶段本身会记录一次 Ask；持锁提交后再记录的那条必须是 Allow（重算会把已保存规则误记成 Ask）。
        Assert.That(recorder.PermissionDecisions, Is.Not.Empty);
        Assert.That(recorder.PermissionDecisions[^1], Is.EqualTo(PermissionDecision.Allow),
                    "持锁提交后不得为日志重新求值（会把已保存规则误记成 Ask）。");
    }

    /// <summary>
    ///     <para>记录权限结论的最简 recorder，用于验证日志路径不再重新求值。</para>
    ///     <para>Minimal recorder capturing permission outcomes, used to verify logging no longer re-evaluates.</para>
    /// </summary>
    private sealed class RecordingRecorder : IRunRecorder
    {
        public List<string>             PermissionOutcomes  { get; } = [];
        public List<PermissionDecision> PermissionDecisions { get; } = [];

        public Task StartAsync(string systemPrompt, string userInput, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPermissionAsync(
            ToolPreparation preparation, PermissionDecision decision, string outcome, CancellationToken cancellationToken)
        {
            PermissionDecisions.Add(decision);
            PermissionOutcomes.Add(outcome);
            return Task.CompletedTask;
        }

        public Task RecordResultAsync(ToolPreparation preparation, ToolResult result,
                                      CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RecordCompactionAsync(ContextChange change, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordModelUsageAsync(int? inputTokens, int? outputTokens, string? finishReason,
                                          CancellationToken cancellationToken) => Task.CompletedTask;

        public Task CompleteAsync(AgentResult result, IReadOnlyList<ChatMessage> messages,
                                  CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // ---- 第四轮复审：首次读取受准入 / 跨进程撤销账本 ----

    [Test]
    public async Task ModelProposal_FirstContentRead_HappensOnlyAfterReadAdmission()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "admission-first-read-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };

        // 在真实内容读取边界取证：删除是否成功（读取共享本来允许删除）不能证明未读，
        // 内容哈希对应哪一次内容才能。准入回调里原地改写目标内容，然后比较提案冻结的哈希：
        // 「先问后读」得到改写后的哈希，「先读后问」得到改写前的哈希。
        var targetPath   = Path.Combine(_root, "admission-probe.exe");
        var original     = await File.ReadAllBytesAsync(_probeExe);
        var replacement  = original.Concat([(byte)0x5A, (byte)0xA5, (byte)0x00]).ToArray();
        var originalHash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(original));
        var replacedHash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(replacement));
        Assert.That(originalHash, Is.Not.EqualTo(replacedHash), "两次内容必须产生不同哈希，探针才有判别力。");
        await File.WriteAllBytesAsync(targetPath, original);

        var sawTarget = false;
        var proposal = await service.PrepareProposalAsync(
            PersistentCommandRuleAction.Create, rule.Id, rule with { Executable = targetPath }, null,
            "cli-rules",
            finalPath =>
            {
                sawTarget = true;
                // 同一路径原地改写（保持文件身份不变）：此后从已打开句柄读到的就是新内容。
                using var writer = new FileStream(finalPath, FileMode.Open, FileAccess.Write,
                                                  FileShare.ReadWrite | FileShare.Delete);
                writer.SetLength(0);
                writer.Write(replacement);
                writer.Flush();
                return true;
            }, CancellationToken.None);

        Assert.That(sawTarget, Is.True, "准入必须对被读取的目标被问到。");
        Assert.That(proposal.FrozenExecutableSha256, Is.EqualTo(replacedHash),
                    "冻结哈希必须对应准入之后读取的内容；等于改写前的哈希就说明内容在准入之前已被读取。");
        Assert.That(proposal.FrozenExecutableSha256, Is.Not.EqualTo(originalHash));

        // 准入拒绝时不得产生提案；目标内容保持准入回调写入后的状态，证明回调先于任何内容结论。
        var denyObserved = false;
        _ = Assert.ThrowsAsync<InvalidDataException>(
            () => service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id,
                                               rule with { Executable = targetPath }, null, "cli-rules",
                                               _ =>
                                               {
                                                   denyObserved = true;
                                                   return false;
                                               }, CancellationToken.None));
        Assert.That(denyObserved, Is.True);
        Assert.That(await File.ReadAllBytesAsync(targetPath), Is.EqualTo(replacement));

        // 所有被问到的目标都是最终落点，且允许路径可正常冻结哈希。
        var allowChecks = new List<string>();
        var allowed = await service.PrepareProposalAsync(
            PersistentCommandRuleAction.Create, rule.Id, rule with { Executable = targetPath }, null,
            "cli-rules",
            finalPath =>
            {
                allowChecks.Add(finalPath);
                return true;
            }, CancellationToken.None);
        Assert.That(allowChecks, Is.Not.Empty);
        Assert.That(allowed.FrozenExecutableSha256, Is.EqualTo(replacedHash));
    }

    [Test]
    public async Task ModelProposal_BareCommandName_ResolvesToAbsolutePath_UnderAdmission()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        if (!PersistentCommandExecutableResolver.TryResolve("dotnet", _workspaceA, out var dotnetExec, out _) ||
            dotnetExec is null)
            Assert.Ignore("dotnet executable is not resolvable on PATH.");

        var rule = new PersistentCommandRule
        {
            Id               = "bare-name-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = "dotnet",
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(
            PersistentCommandRuleAction.Create, rule.Id, rule, null, "cli-rules",
            _ => true, CancellationToken.None);

        Assert.That(proposal.After, Is.Not.Null);
        Assert.That(Path.IsPathFullyQualified(proposal.After!.Executable), Is.True,
                    "裸命令名必须在提案构建时解析为绝对路径。");
        Assert.That(proposal.After.Executable, Does.EndWith("dotnet.exe").IgnoreCase);
    }

    [Test]
    public async Task ObservedDriftRevocation_StopsOldConfirmationEvenAfterOriginalDirectoryIsRestored()
    {
        var service  = new PersistentCommandRuleService(_userConfigPath);
        var subOrig  = _subDirA + "-orig";
        var rule = new PersistentCommandRule
        {
            Id               = "ledger-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = "sub",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        var commit = await service.CommitProposalAsync(proposal, CancellationToken.None);
        Assert.That(commit.ConfirmationId, Is.Not.Null);

        // 保存真实确认（含真实文件身份、目录身份与正确修订），后面原样写回；
        // 用零身份或占位哈希构造的「旧确认」即使不读账本也会被拒绝，无法证明账本起作用。
        var configAfterCommit = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        var realConfirmation  = configAfterCommit.Settings?.Permissions?.CommandRuleConfirmations
                                                 ?.Single(c => c.ConfirmationId == commit.ConfirmationId)
                            ?? throw new InvalidOperationException("Committed confirmation is missing from trusted settings.");
        Assert.That(realConfirmation.WorkingDirectoryFileIndexLow, Is.Not.Null,
                    "真实确认必须冻结工作目录身份，恢复原对象后才有命中可能。");

        // 目录暂时缺失在各平台都会触发撤销，同卷改名保留原目录对象。
        Directory.Move(_subDirA, subOrig);
        var drifted = await service.LoadAsync(CancellationToken.None);
        Assert.That(drifted.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));

        // 跨进程账本必须记录该确认 ID（配置写入之外的第二道跨进程证据）。
        var (ledgerIds, ledgerError) = PersistentCommandRuleStore.ReadRevocationLedger(service.RulesFilePath);
        Assert.That(ledgerError, Is.Null, ledgerError ?? string.Empty);
        Assert.That(ledgerIds, Does.Contain(realConfirmation.ConfirmationId),
                    "撤销必须写入跨进程账本，否则其它进程无法得知该确认已失效。");

        // 恢复原目录对象和原确认；接下来由独立进程先执行同步权限求值。
        Directory.Move(subOrig, _subDirA);
        await WriteConfirmationsForTestAsync(realConfirmation);

        var configBeforeProbe = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(configBeforeProbe.Settings?.Permissions?.CommandRuleConfirmations,
                    Is.EqualTo(new[] { realConfirmation }));

        var call = CreateHostDirectCall(_probeExe, ["--version"], "sub");
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var blocked = await EvaluateInSeparateProcessAsync(call, cancellationToken);
        Assert.That(blocked, Is.EqualTo("decision=Ask level=Level3 confirmation="),
                    "跨进程权限求值必须在旧确认仍落盘时由账本挡住授权。");

        var configAfterProbe = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(configAfterProbe.Settings?.Permissions?.CommandRuleConfirmations, Is.Null,
                    "同步求值观察到账本后应清理配置中的残留确认。");

        // 用第二个独立进程证明原确认与原目录仍能匹配。第一个进程已清理配置，需写回同一条确认。
        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(service.RulesFilePath);
        var savedLedgerPath = ledgerPath + ".saved";
        File.Move(ledgerPath, savedLedgerPath);
        try
        {
            await WriteConfirmationsForTestAsync(realConfirmation);
            var allowed = await EvaluateInSeparateProcessAsync(call, cancellationToken);
            Assert.That(allowed,
                        Is.EqualTo($"decision=Allow level=Level3 confirmation={realConfirmation.ConfirmationId}"));
        }
        finally
        {
            File.Move(savedLedgerPath, ledgerPath);
        }
    }

    /// <summary>
    ///     <para>启动独立测试宿主，返回同步权限求值结果；超时或取消时回收子进程。</para>
    ///     <para>Runs synchronous permission evaluation in a separate test host and reaps it on timeout or cancellation.</para>
    /// </summary>
    private async Task<string> EvaluateInSeparateProcessAsync(ChatToolCall call, CancellationToken cancellationToken)
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var start = new ProcessStartInfo(File.Exists(host) ? host! : "dotnet")
        {
            WorkingDirectory       = _workspaceA,
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(typeof(PersistentCommandRuleTestCommand).Assembly.Location);
        start.ArgumentList.Add(PersistentCommandRuleTestCommand.Name);
        start.ArgumentList.Add(_userConfigPath);
        start.ArgumentList.Add(_workspaceA);
        start.ArgumentList.Add(call.ArgumentsJson);

        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The permission probe did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            process.StandardInput.Close();
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr).WaitAsync(timeout.Token);
        }
        catch (Exception error)
        {
            try
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // 子进程可能在取消与终止之间自行退出。
                }

                using var reapTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(reapTimeout.Token);
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException($"Failed to reap permission probe {process.Id} for '{_root}'.",
                                             error, cleanupError);
            }

            if (error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new TimeoutException($"Permission probe {process.Id} timed out for '{_root}'.", error);
            throw;
        }

        var output = (await stdout).Trim();
        Assert.That(process.ExitCode, Is.Zero, $"Permission probe for '{_root}': {output}{Environment.NewLine}{await stderr}");
        return output;
    }

    /// <summary>
    ///     <para>测试辅助：把指定确认写回可信设置，模拟外部恢复或未清理的配置残留。</para>
    ///     <para>Test helper: writes the given confirmations back into trusted settings, simulating external restoration or leftover config.</para>
    /// </summary>
    private async Task WriteConfirmationsForTestAsync(params PersistentCommandRuleConfirmation[] items)
    {
        var current = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        var settings = (current.Settings ?? new UserConfigSettings()) with
        {
            Permissions = (current.Settings?.Permissions ?? new PermissionSettings()) with
            {
                CommandRuleConfirmations = items
            }
        };
        await UserConfigStore.SaveAsync(_userConfigPath, current with { Settings = settings }, current,
                                        CancellationToken.None);
    }

    [Test]
    public async Task CorruptRevocationLedger_DisablesMatching_AndHasExplicitRepairEntry()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "corrupt-ledger-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(proposal, CancellationToken.None);

        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(service.RulesFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(ledgerPath)!);
        await File.WriteAllTextAsync(ledgerPath, "{ not an array");

        // 账本不可读即禁用全部规则匹配（fail-closed），且错误如实指向账本而非规则文件。
        var loaded = await service.LoadAsync(CancellationToken.None);
        Assert.That(loaded.IsValid, Is.False);
        Assert.That(loaded.FileError, Does.Contain("Revocation ledger").IgnoreCase);
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"]))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));

        // 规则重置不能修账本：必须明确拒绝并指出这是另一类损坏。
        var resetError = await Assert.CatchAsync<InvalidDataException>(
            () => service.PrepareResetInvalidProposalAsync("cli-rules", CancellationToken.None));
        var resetMessage = resetError!.Message;
        Assert.That(resetMessage, Does.Contain("rules file itself is valid").IgnoreCase);
        Assert.That(resetMessage, Does.Contain("revocation ledger").IgnoreCase);

        // 修复入口先清理当前配置中的确认，再建立新的共享确认代次。
        var repair = await service.ResetRevocationLedgerAsync("cli-rules", CancellationToken.None);
        AssertRepairedLedger(service.RulesFilePath);

        // 核心断言先行：修复前配置里仍有完整有效的旧确认，修复后不得让这条确认重新变为 Active。
        var repaired = await service.LoadAsync(CancellationToken.None);
        Assert.That(repaired.IsValid, Is.True);
        Assert.That(repaired.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation),
                    "修复后规则必须保持待确认，由用户重新确认后才恢复生效。");
        Assert.That(repaired.Entries.Single().Confirmation, Is.Null);

        var configAfterRepair = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(configAfterRepair.Settings?.Permissions?.CommandRuleConfirmations, Is.Null,
                    "修复账本前须清空当前可信设置中的确认。");
        Assert.That(repair.AuditSummary, Does.Contain("confirmationsRevoked=1"));
        Assert.That(engine.Evaluate(shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"]))).Decision,
                    Is.EqualTo(PermissionDecision.Ask));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RepairSharedLedger_BlocksOtherConfigsStoredConfirmationUntilReconfirmed(bool loadAsync)
    {
        var firstService = new PersistentCommandRuleService(_userConfigPath);
        var secondConfigPath = Path.Combine(_userConfigDir, "other-user.json");
        var secondService = new PersistentCommandRuleService(secondConfigPath);
        Assert.That(secondService.RulesFilePath, Is.EqualTo(firstService.RulesFilePath));

        var executable = Path.Combine(_root, "shared-ledger-probe.exe");
        await File.WriteAllBytesAsync(executable, [0x4D, 0x5A, 0x01, 0x02]);
        var rule = new PersistentCommandRule
        {
            Id               = "shared-ledger-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = executable,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var create = await firstService.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                             "test", CancellationToken.None);
        var firstCommit = await firstService.CommitProposalAsync(create, CancellationToken.None);
        var confirm = await secondService.PrepareProposalAsync(PersistentCommandRuleAction.Confirm, rule.Id, null, null,
                                                               "test", CancellationToken.None);
        var secondCommit = await secondService.CommitProposalAsync(confirm, CancellationToken.None);
        Assert.That(firstCommit.ConfirmationId, Is.Not.Null);
        Assert.That(secondCommit.ConfirmationId, Is.Not.Null.And.Not.EqualTo(firstCommit.ConfirmationId));

        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(firstService.RulesFilePath);
        await File.WriteAllTextAsync(ledgerPath, """["unrelated-revocation"]""");

        var call = CreateHostDirectCall(executable, ["--version"]);
        var (shell, engine) = CreateShellAndEngine(_workspaceA, secondService);
        var before = engine.Evaluate(shell.Prepare(call));
        Assert.That(before.Decision, Is.EqualTo(PermissionDecision.Allow));
        Assert.That(before.MatchedConfirmationId, Is.EqualTo(secondCommit.ConfirmationId));

        // 模拟撤销已写入共享账本，但第二份可信配置还保留对应记录。
        var secondSnapshot = await File.ReadAllTextAsync(secondConfigPath);
        var rulesSnapshot = await File.ReadAllTextAsync(firstService.RulesFilePath);
        await using (await firstService.AcquireExecutionLockAsync(CancellationToken.None))
        {
            var revoked = await PersistentCommandRuleStore.AppendRevocationsLockedAsync(
                firstService.RulesFilePath, [secondCommit.ConfirmationId!], CancellationToken.None);
            Assert.That(revoked, Does.Contain(secondCommit.ConfirmationId));
        }

        const string corruptLedger = "{ invalid";
        await File.WriteAllTextAsync(ledgerPath, corruptLedger);
        await firstService.ResetRevocationLedgerAsync("test", CancellationToken.None);
        var firstConfig = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(firstConfig.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
        Assert.That(await File.ReadAllTextAsync(firstService.RulesFilePath), Is.EqualTo(rulesSnapshot));
        Assert.That(await File.ReadAllTextAsync(secondConfigPath), Is.EqualTo(secondSnapshot));
        var secondConfig = await UserConfigStore.LoadAsync(secondConfigPath, CancellationToken.None);
        Assert.That(secondConfig.Settings?.Permissions?.CommandRuleConfirmations?.Single().ConfirmationId,
                    Is.EqualTo(secondCommit.ConfirmationId));

        var restartedService = new PersistentCommandRuleService(secondConfigPath);
        // 同步用例让实际权限匹配先读取第二份配置，避免先由异步加载清理残留记录。
        PersistentCommandRuleLoadResult? loaded = null;
        if (loadAsync)
        {
            // 旧确认若进入目标身份检查，会把临时缺失误记为新观察到的身份漂移。
            var unavailablePath = executable + ".unavailable";
            File.Move(executable, unavailablePath);
            try
            {
                loaded = await restartedService.LoadAsync(CancellationToken.None);
            }
            finally
            {
                File.Move(unavailablePath, executable);
            }
        }

        var (restartedShell, restartedEngine) = CreateShellAndEngine(_workspaceA, restartedService);
        var blocked = restartedEngine.Evaluate(restartedShell.Prepare(call));
        Assert.That(blocked.Decision, Is.EqualTo(PermissionDecision.Ask));
        Assert.That(blocked.Level, Is.EqualTo(PermissionLevel.Level3));
        Assert.That(blocked.MatchedConfirmationId, Is.Null);

        loaded ??= restartedService.LoadSync();
        Assert.That(loaded.IsValid, Is.True, loaded.FileError);
        var entry = loaded.Entries.Single();
        Assert.That(entry.Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        Assert.That(entry.Confirmation, Is.Null);
        Assert.That(await File.ReadAllTextAsync(secondConfigPath), Is.EqualTo(secondSnapshot));

        var repairedLedger = AssertRepairedLedger(firstService.RulesFilePath);
        var reconfirm = await restartedService.PrepareProposalAsync(PersistentCommandRuleAction.Confirm, rule.Id, null,
                                                                    loaded.FileRevision, "test", CancellationToken.None);
        var reconfirmed = await restartedService.CommitProposalAsync(reconfirm, CancellationToken.None);
        Assert.That(reconfirmed.ConfirmationId, Is.Not.Null.And.Not.EqualTo(secondCommit.ConfirmationId));
        Assert.That(repairedLedger.IsConfirmationCurrent(reconfirmed.ConfirmationId!), Is.True);

        var (freshShell, freshEngine) = CreateShellAndEngine(_workspaceA, new PersistentCommandRuleService(secondConfigPath));
        var after = freshEngine.Evaluate(freshShell.Prepare(call));
        Assert.That(after.Decision, Is.EqualTo(PermissionDecision.Allow));
        Assert.That(after.MatchedRuleId, Is.EqualTo(rule.Id));
        Assert.That(after.MatchedConfirmationId, Is.EqualTo(reconfirmed.ConfirmationId));
    }

    [TestCase("disable-enable")]
    [TestCase("delete-restore")]
    [TestCase("update-restore")]
    [TestCase("update-publication-blocked")]
    [TestCase("manual-edit-restore")]
    [TestCase("reset-invalid-restore")]
    [TestCase("reset-invalid-legacy-restore")]
    [TestCase("reset-invalid-legacy-conflict")]
    public async Task SharedRuleRevocation_InvalidatesOldConfirmationWithoutLoadingIntermediateState(string change)
    {
        var token = CancellationToken.None;
        var first = new PersistentCommandRuleService(_userConfigPath);
        var secondPath = Path.Combine(_userConfigDir, "other-user.json");
        var second = new PersistentCommandRuleService(secondPath);
        var observer = new PersistentCommandRuleService(Path.Combine(_userConfigDir, "observer.json"));
        var executable = Path.Combine(_root, "shared-revocation.exe");
        await File.WriteAllBytesAsync(executable, [0x4D, 0x5A, 0x07, 0x08], token);
        var target = new PersistentCommandRule
        {
            Id            = "shared-target",
            WorkspaceRoot = _workspaceA,
            Executable    = executable,
            Arguments     = ["--version"]
        };
        var other = target with { Id = "shared-other", Arguments = ["--info"] };
        await CommitAsync(first, PersistentCommandRuleAction.Create, target.Id, target);
        var oldTarget = await CommitAsync(second, PersistentCommandRuleAction.Confirm, target.Id);
        await CommitAsync(first, PersistentCommandRuleAction.Create, other.Id, other);
        var oldOther = await CommitAsync(second, PersistentCommandRuleAction.Confirm, other.Id);
        Assert.That(second.LoadSync().Entries.Select(entry => entry.Confirmation?.ConfirmationId),
                    Is.EquivalentTo(new[] { oldTarget.ConfirmationId, oldOther.ConfirmationId }));

        var originalRules = await File.ReadAllTextAsync(first.RulesFilePath, token);
        var originalOtherConfig = await File.ReadAllTextAsync(secondPath, token);
        var legacyReset = change is "reset-invalid-legacy-restore" or "reset-invalid-legacy-conflict";
        var resetConflict = change == "reset-invalid-legacy-conflict";
        switch (change)
        {
            case "disable-enable" :
                await CommitAsync(first, PersistentCommandRuleAction.Disable, target.Id);
                await CommitAsync(first, PersistentCommandRuleAction.Enable, target.Id);
                break;

            case "delete-restore" :
                await CommitAsync(observer, PersistentCommandRuleAction.Delete, target.Id);
                await File.WriteAllTextAsync(first.RulesFilePath, originalRules, token);
                break;

            case "update-restore" :
                await CommitAsync(first, PersistentCommandRuleAction.Update, target.Id, target with { Arguments = ["--help"] });
                await CommitAsync(first, PersistentCommandRuleAction.Update, target.Id, target);
                break;

            case "update-publication-blocked" :
                var update = await first.PrepareProposalAsync(PersistentCommandRuleAction.Update, target.Id,
                                                              target with { Arguments = ["--help"] }, null, "test", token);
                var blocked = new InvalidOperationException("Synthetic interruption before publishing the confirmation.");
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    first.CommitProposalAsync(update, token, static _ => Task.CompletedTask,
                                              (_, _) => Task.FromException(blocked)));
                Assert.That(failure, Is.SameAs(blocked));
                Assert.That(await File.ReadAllTextAsync(first.RulesFilePath, token), Is.EqualTo(originalRules));
                break;

            case "manual-edit-restore" :
                var edited = originalRules.Replace("\"--version\"", "\"--help\"", StringComparison.Ordinal);
                await File.WriteAllTextAsync(first.RulesFilePath, edited, token);
                Assert.That((await observer.LoadAsync(token)).IsValid, Is.True);
                await File.WriteAllTextAsync(first.RulesFilePath, originalRules, token);
                break;

            case "reset-invalid-restore" :
            case "reset-invalid-legacy-restore" :
            case "reset-invalid-legacy-conflict" :
                if (legacyReset)
                {
                    var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(first.RulesFilePath);
                    await File.WriteAllTextAsync(ledgerPath, """["previous-revocation"]""", token);
                    var originalLedger = PersistentCommandRuleStore.ReadRevocationLedgerState(first.RulesFilePath).Ledger!;
                    Assert.That(originalLedger.Generation, Is.Null);
                    Assert.That(originalLedger.RuleStates, Is.Empty);
                    await UserConfigStore.SaveAsync(observer.UserConfigPath, new UserConfig(), token);
                    var observedConfig = await UserConfigStore.LoadAsync(observer.UserConfigPath, token);
                    Assert.That(observedConfig.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
                    Assert.That(second.LoadSync().Entries.Select(entry => entry.Confirmation?.ConfirmationId),
                                Is.EquivalentTo(new[] { oldTarget.ConfirmationId, oldOther.ConfirmationId }));
                }

                await File.WriteAllTextAsync(first.RulesFilePath, "{ invalid", token);
                var reset = await observer.PrepareResetInvalidProposalAsync("test", token);
                if (resetConflict)
                {
                    observer.BeforeAtomicReplaceHookForTests = () => File.WriteAllText(first.RulesFilePath, originalRules);
                    await Assert.ThrowsAsync<InvalidDataException>(() => observer.ResetInvalidFileAsync(reset, token));
                    Assert.That(await File.ReadAllTextAsync(first.RulesFilePath, token), Is.EqualTo(originalRules));
                    var rolledBack = PersistentCommandRuleStore.ReadRevocationLedgerState(first.RulesFilePath).Ledger!;
                    Assert.That(rolledBack.Generation, Is.Null);
                    Assert.That(rolledBack.Ids, Is.EquivalentTo(new[] { "previous-revocation" }));
                }
                else
                {
                    await observer.ResetInvalidFileAsync(reset, token);
                    Assert.That(PersistentCommandRuleStore.LoadSync(first.RulesFilePath).Rules, Is.Empty);
                    var revoked = PersistentCommandRuleStore.ReadRevocationLedgerState(first.RulesFilePath).Ledger!;
                    Assert.That(revoked.Generation, Is.Not.Null);
                    if (legacyReset)
                        Assert.That(revoked.Ids, Is.EquivalentTo(new[] { "previous-revocation" }));
                    await File.WriteAllTextAsync(first.RulesFilePath, originalRules, token);
                }
                break;
        }

        Assert.That(await File.ReadAllTextAsync(secondPath, token), Is.EqualTo(originalOtherConfig));
        var restarted = new PersistentCommandRuleService(secondPath);
        var (shell, engine) = CreateShellAndEngine(_workspaceA, restarted);
        var targetCall = shell.Prepare(CreateHostDirectCall(executable, ["--version"]));
        var otherCall = shell.Prepare(CreateHostDirectCall(executable, ["--info"]));
        var otherResult = engine.Evaluate(otherCall);
        if (change is "reset-invalid-restore" or "reset-invalid-legacy-restore")
            Assert.That(otherResult.Decision, Is.EqualTo(PermissionDecision.Ask));
        else
            Assert.That(otherResult.MatchedConfirmationId, Is.EqualTo(oldOther.ConfirmationId).And.Not.Null);

        if (change == "update-publication-blocked" || resetConflict)
        {
            Assert.That(engine.Evaluate(targetCall).MatchedConfirmationId, Is.EqualTo(oldTarget.ConfirmationId));
            return;
        }

        Assert.That(engine.Evaluate(targetCall).Decision, Is.EqualTo(PermissionDecision.Ask));
        var reconfirmed = await CommitAsync(restarted, PersistentCommandRuleAction.Confirm, target.Id);
        Assert.That(reconfirmed.ConfirmationId, Is.Not.EqualTo(oldTarget.ConfirmationId).And.Not.Null);
        Assert.That(engine.Evaluate(targetCall).MatchedConfirmationId, Is.EqualTo(reconfirmed.ConfirmationId));

        async Task<PersistentCommandRuleCommitResult> CommitAsync(
            PersistentCommandRuleService service, PersistentCommandRuleAction action, string id, PersistentCommandRule? rule = null)
        {
            var proposal = await service.PrepareProposalAsync(action, id, rule, null, "test", token);
            return await service.CommitProposalAsync(proposal, token);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Load_PersistsIdentityDriftObservedOnEitherPassBeforeUnlocking(bool loadAsync)
    {
        var token = CancellationToken.None;
        var service = new PersistentCommandRuleService(_userConfigPath);
        var secondDirectory = Path.Combine(_workspaceA, "second");
        Directory.CreateDirectory(secondDirectory);
        var executable = Path.Combine(_root, "identity-probe.exe");
        await File.WriteAllBytesAsync(executable, [0x4D, 0x5A, 0x09, 0x0A], token);
        var first = new PersistentCommandRule
        {
            Id               = "first-drift",
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = "sub",
            Executable       = executable,
            Arguments        = ["--version"]
        };
        var second = first with { Id = "second-drift", WorkingDirectory = "second" };
        var firstId = await ConfirmAsync(first);
        var secondId = await ConfirmAsync(second);
        var originalConfig = await File.ReadAllTextAsync(_userConfigPath, token);
        Assert.That(service.LoadSync().Entries.Select(entry => entry.Confirmation?.ConfirmationId),
                    Is.EquivalentTo(new[] { firstId, secondId }));

        var firstMoved = _subDirA + "-moved";
        var secondMoved = secondDirectory + "-moved";
        var reevaluations = 0;
        Directory.Move(_subDirA, firstMoved);
        service.BeforeRuleReevaluationForTests = () =>
        {
            reevaluations++;
            var (ids, error) = PersistentCommandRuleStore.ReadRevocationLedger(service.RulesFilePath);
            Assert.That(error, Is.Null);
            Assert.That(ids, Is.EquivalentTo(new[] { firstId }));
            Directory.Move(secondDirectory, secondMoved);
        };

        var loaded = loadAsync ? await service.LoadAsync(token) : service.LoadSync();
        Assert.That(loaded.IsValid, Is.True, loaded.FileError);
        Assert.That(reevaluations, Is.EqualTo(1));
        Assert.That(loaded.Entries.Select(entry => entry.Status), Is.All.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        Assert.That(PersistentCommandRuleStore.ReadRevocationLedger(service.RulesFilePath).Ids,
                    Is.EquivalentTo(new[] { firstId, secondId }));
        var cleared = await UserConfigStore.LoadAsync(_userConfigPath, token);
        Assert.That(cleared.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);

        Directory.Move(firstMoved, _subDirA);
        Directory.Move(secondMoved, secondDirectory);
        await File.WriteAllTextAsync(_userConfigPath, originalConfig, token);
        var restarted = new PersistentCommandRuleService(_userConfigPath);
        var restored = await restarted.LoadAsync(token);
        Assert.That(restored.Entries.Select(entry => entry.Status), Is.All.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));

        async Task<string> ConfirmAsync(PersistentCommandRule rule)
        {
            var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                              "test", token);
            var committed = await service.CommitProposalAsync(proposal, token);
            return committed.ConfirmationId!;
        }
    }

    [Test]
    public async Task ResetRevocationLedger_WhenLedgerPathIsADirectory_PreservesConfirmationsUntilManualRepair()
    {
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "ledger-directory-rule",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        await service.CommitProposalAsync(proposal, CancellationToken.None);
        var before = await service.LoadAsync(CancellationToken.None);
        Assert.That(before.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.Active));
        var configBefore = await File.ReadAllTextAsync(_userConfigPath);

        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(service.RulesFilePath);
        var originalLedger = Path.Combine(_root, "original-ledger.json");
        File.Move(ledgerPath, originalLedger);
        Directory.CreateDirectory(ledgerPath);
        const string savedFileName = "preserve.txt";
        await File.WriteAllTextAsync(Path.Combine(ledgerPath, savedFileName), "keep this data");

        var error = await Assert.CatchAsync<IOException>(
            () => service.ResetRevocationLedgerAsync("cli-rules", CancellationToken.None));
        Assert.That(await File.ReadAllTextAsync(_userConfigPath), Is.EqualTo(configBefore));
        Assert.That(Directory.Exists(ledgerPath), Is.True);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(ledgerPath, savedFileName)), Is.EqualTo("keep this data"));
        Assert.That(error!.Message, Does.Contain(ledgerPath)
                                        .And.Contain("Close all TinyHarness CLI and Desktop instances before changing this path.")
                                        .And.Contain("Inspect the directory and move it intact to a different path")
                                        .And.Contain("zero-byte regular file at the original path")
                                        .And.Contain("'[]' would skip the repair")
                                        .And.Contain("Keep all other instances closed until"));

        var io = new FakeCliConsole(interactive: false);
        var context = new CommandContext
        {
            Io               = io,
            Credentials      = new FakeCredentialStore(),
            UserConfigPath   = _userConfigPath,
            WorkingDirectory = _workspaceA
        };
        var listCode = await RulesCommand.ExecuteAsync(context, CommandLine.Parse(["rules", "list"]),
                                                       CancellationToken.None);
        Assert.That(listCode, Is.EqualTo(1));
        Assert.That(io.Output, Does.Contain(error.Message));

        var movedDirectory = Path.Combine(_root, "moved-ledger-directory");
        Directory.Move(ledgerPath, movedDirectory);
        var reset = CommandLine.Parse(["rules", "reset-revocation-ledger", "--yes"]);
        Assert.That(await RulesCommand.ExecuteAsync(context, reset, CancellationToken.None), Is.Zero, io.Output);
        Assert.That(io.Output, Does.Contain("Revocation ledger is readable; nothing to repair."));
        Assert.That(await File.ReadAllTextAsync(_userConfigPath), Is.EqualTo(configBefore));

        await File.WriteAllBytesAsync(ledgerPath, []);
        var blocked = await service.LoadAsync(CancellationToken.None);
        Assert.That(blocked.FailureKind, Is.EqualTo(PersistentCommandRuleLoadFailureKind.RevocationLedgerUnreadable));
        Assert.That(await RulesCommand.ExecuteAsync(context, reset, CancellationToken.None), Is.Zero, io.Output);
        Assert.That(io.Output, Does.Contain("Revocation ledger repaired."));
        AssertRepairedLedger(service.RulesFilePath);
        Assert.That(File.Exists(originalLedger), Is.True);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(movedDirectory, savedFileName)), Is.EqualTo("keep this data"));

        var repaired = await service.LoadAsync(CancellationToken.None);
        Assert.That(repaired.IsValid, Is.True);
        Assert.That(repaired.Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
        var config = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(config.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
    }

    [Test]
    public async Task ResetRevocationLedger_WhenTrustedConfigPathIsADirectory_KeepsLedgerAndBlocksRestoredConfirmation()
    {
        const string corruptLedger = "{ not an array";
        var service = new PersistentCommandRuleService(_userConfigPath);
        var call = CreateHostDirectCall(_probeExe, ["--version"]);
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var prepared = shell.Prepare(call);
        var proposal = await service.PrepareProposalFromHostDirectCallAsync(
            _workspaceA, FrozenCapabilityScopeReader.TryGetProcessPlan(prepared)!, PersistentCommandRuleMatchKind.Exact,
            "approval-prompt", CancellationToken.None);
        var commit = await service.CommitProposalAsync(proposal, CancellationToken.None);
        var before = engine.Evaluate(prepared);
        Assert.That(before.Decision, Is.EqualTo(PermissionDecision.Allow));
        Assert.That(before.MatchedConfirmationId, Is.EqualTo(commit.ConfirmationId).And.Not.Null);

        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(service.RulesFilePath);
        await File.WriteAllTextAsync(ledgerPath, corruptLedger);

        // File.Exists 会把目录视作文件缺失。先移走原配置，修复结束后把同一个文件移回。
        var savedConfigPath = _userConfigPath + ".saved";
        File.Move(_userConfigPath, savedConfigPath);
        try
        {
            Directory.CreateDirectory(_userConfigPath);
            Assert.That(File.Exists(_userConfigPath), Is.False);
            _ = await Assert.CatchAsync<IOException>(
                () => service.ResetRevocationLedgerAsync("cli-rules", CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(_userConfigPath)) Directory.Delete(_userConfigPath);
            File.Move(savedConfigPath, _userConfigPath);
        }

        Assert.That(File.Exists(ledgerPath), Is.True, "可信配置不可读时必须保留账本。");
        Assert.That(await File.ReadAllTextAsync(ledgerPath), Is.EqualTo(corruptLedger));
        var config = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(config.Settings?.Permissions?.CommandRuleConfirmations?.Single().ConfirmationId,
                    Is.EqualTo(commit.ConfirmationId));

        var restoredService = new PersistentCommandRuleService(_userConfigPath);
        var (restoredShell, restoredEngine) = CreateShellAndEngine(_workspaceA, restoredService);
        var blocked = restoredEngine.Evaluate(restoredShell.Prepare(call));
        Assert.That(blocked.Decision, Is.EqualTo(PermissionDecision.Ask));
        Assert.That(blocked.Level, Is.EqualTo(PermissionLevel.Level3));
        Assert.That(blocked.MatchedConfirmationId, Is.Null);
    }

    /// <summary>
    ///     <para>
    ///         修复损坏账本时若无法撤销可信确认（配置不可写），必须保留账本并继续禁用匹配，
    ///         不能删除唯一的撤销证据。
    ///     </para>
    ///     <para>
    ///         When trust revocation fails (unwritable config) during a corrupt-ledger repair, the ledger must be
    ///         kept and matching must stay disabled; the only revocation evidence is never dropped.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ResetRevocationLedger_WhenRevocationFails_KeepsLedgerAndStaysFailClosed()
    {
        const string corruptLedger = "{ not an array";
        var service = new PersistentCommandRuleService(_userConfigPath);
        var rule = new PersistentCommandRule
        {
            Id               = "ledger-repair-blocks-on-revocation",
            Enabled          = true,
            WorkspaceRoot    = _workspaceA,
            WorkingDirectory = ".",
            Executable       = _probeExe,
            Match            = PersistentCommandRuleMatchKind.Exact,
            Arguments        = ["--version"]
        };
        var proposal = await service.PrepareProposalAsync(PersistentCommandRuleAction.Create, rule.Id, rule, null,
                                                          "cli-rules", CancellationToken.None);
        var commit = await service.CommitProposalAsync(proposal, CancellationToken.None);

        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(service.RulesFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(ledgerPath)!);
        await File.WriteAllTextAsync(ledgerPath, corruptLedger);

        // 让可信设置保存失败：配置文件设为只读时原子替换会被拒绝，撤销无法落盘。
        File.SetAttributes(_userConfigPath, FileAttributes.ReadOnly);
        try
        {
            var error = await Assert.CatchAsync<IOException>(
                () => service.ResetRevocationLedgerAsync("cli-rules", CancellationToken.None));
            Assert.That(error!.Message, Does.Contain("kept").IgnoreCase);
            Assert.That(await File.ReadAllTextAsync(ledgerPath), Is.EqualTo(corruptLedger));

            var stillFailClosed = await service.LoadAsync(CancellationToken.None);
            Assert.That(stillFailClosed.IsValid, Is.False);
            Assert.That(stillFailClosed.FileError, Does.Contain("Revocation ledger").IgnoreCase);
        }
        finally
        {
            File.SetAttributes(_userConfigPath, FileAttributes.Normal);
        }

        var config = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(config.Settings?.Permissions?.CommandRuleConfirmations?.Single().ConfirmationId,
                    Is.EqualTo(commit.ConfirmationId));
        Assert.That(await File.ReadAllTextAsync(service.AuditFilePath),
                    Does.Contain("\"outcome\":\"aborted-confirmations-still-present\""));
    }

    [Test]
    [Platform("Win")]
    public async Task ResetRevocationLedger_WhenReplacementFails_ReportsCompletedConfigCleanup()
    {
        const string corruptLedger = "{ invalid ledger";
        var service = new PersistentCommandRuleService(_userConfigPath);
        var (shell, engine) = CreateShellAndEngine(_workspaceA, service);
        var prepared = shell.Prepare(CreateHostDirectCall(_probeExe, ["--version"]));
        var plan = FrozenCapabilityScopeReader.TryGetProcessPlan(prepared)!;
        var proposal = await service.PrepareProposalFromHostDirectCallAsync(
            _workspaceA, plan, PersistentCommandRuleMatchKind.Exact, "test", CancellationToken.None);
        await service.CommitProposalAsync(proposal, CancellationToken.None);
        Assert.That(engine.Evaluate(prepared).Decision, Is.EqualTo(PermissionDecision.Allow));

        var ledgerPath = PersistentCommandRuleStore.GetRevocationLedgerPath(service.RulesFilePath);
        await File.WriteAllTextAsync(ledgerPath, corruptLedger);
        // 读共享允许识别损坏内容，但拒绝替换时所需的删除共享。
        using (File.Open(ledgerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = await Assert.CatchAsync<IOException>(
                () => service.ResetRevocationLedgerAsync("test", CancellationToken.None));
            Assert.That(error!.Message, Does.Contain("were cleared")
                                            .And.Contain("replacing the corrupt revocation ledger")
                                            .And.Contain("did not complete"));
        }

        var config = await UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None);
        Assert.That(config.Settings?.Permissions?.CommandRuleConfirmations, Is.Null);
        Assert.That(await File.ReadAllTextAsync(ledgerPath), Is.EqualTo(corruptLedger));
        Assert.That(await File.ReadAllTextAsync(service.AuditFilePath),
                    Does.Contain("\"outcome\":\"confirmations-revoked-ledger-replacement-failed\""));
        Assert.That(service.LoadSync().FailureKind, Is.EqualTo(PersistentCommandRuleLoadFailureKind.RevocationLedgerUnreadable));
        Assert.That(engine.Evaluate(prepared).Decision, Is.EqualTo(PermissionDecision.Ask));

        var retry = await service.ResetRevocationLedgerAsync("test", CancellationToken.None);
        Assert.That(retry.AuditSummary, Does.Contain("confirmationsRevoked=0"));
        AssertRepairedLedger(service.RulesFilePath);
        Assert.That(service.LoadSync().Entries.Single().Status, Is.EqualTo(PersistentCommandRuleStatus.PendingConfirmation));
    }

    private static PersistentCommandRuleStore.RevocationLedger AssertRepairedLedger(string rulesPath)
    {
        var (ledger, error) = PersistentCommandRuleStore.ReadRevocationLedgerState(rulesPath);
        Assert.That(error, Is.Null);
        Assert.That(ledger?.Generation, Is.Not.Null.And.Not.EqualTo(Guid.Empty));
        Assert.That(ledger!.Ids, Is.Empty);
        return ledger!;
    }

    private sealed class NullOutputCapture : IProcessOutputCapture
    {
        public ValueTask AppendAsync(ReadOnlyMemory<char> chunk, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public CapturedProcessOutput Complete() => new(string.Empty, false, 0, null);
        public void Discard() { }
    }

    private static ChatToolCall CreateHostDirectCall(string executable, string[] arguments, string workingDirectory = ".") =>
        new("call-1", "shell", JsonSerializer.Serialize(new
        {
            mode             = "direct",
            executionScope   = "host",
            executable,
            arguments,
            workingDirectory
        }));

    private sealed class StubAiReviewer(Func<AiReviewOutcome> handler) : IAiReviewer
    {
        public Task<AiReviewOutcome> ReviewAsync(ApprovalRequest request, ApprovalContext context,
                                                 CancellationToken cancellationToken) =>
            Task.FromResult(handler());
    }

    private sealed class StubApprovalProvider(Func<ApprovalRequest, ApprovalResolution> handler) : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class FakeCliConsole(bool interactive) : ICliConsole
    {
        private readonly List<string> _out = [];
        public bool IsInteractive => interactive;
        public string Output => string.Join(Environment.NewLine, _out);

        public Task WriteAsync(string text, CancellationToken cancellationToken)
        {
            _out.Add(text);
            return Task.CompletedTask;
        }

        public Task WriteLineAsync(string text, CancellationToken cancellationToken)
        {
            _out.Add(text);
            return Task.CompletedTask;
        }

        public Task WriteErrorLineAsync(string text, CancellationToken cancellationToken)
        {
            _out.Add(text);
            return Task.CompletedTask;
        }

        public Task<string?> ReadLineAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> ReadHiddenLineAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private sealed class FakeCredentialStore : ICredentialStore
    {
        public bool    IsSupported => false;
        public string? Read(string target) => null;
        public void    Save(string target, string secret) { }
        public bool    Delete(string target) => false;
    }
}
