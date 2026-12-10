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
