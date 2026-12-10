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
