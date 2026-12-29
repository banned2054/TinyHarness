using TinyHarness.Tests.SessionStorage.R6;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.ProjectInstructions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         权限权威与项目说明覆盖边界的离线回归：会话拥有权限权威（注入引擎或任一时代的持久化选择）
///         时，工作区外工具范围可交给加载器、指令覆盖允许外部目标在审批/基线放行后执行；无权威会话
///         保持 fail-closed。另固定迁移待确认与 NeedsInspection 门禁不受本判定影响，以及 Turn 读授权
///         经真实 AgentLoop 审批后登记为带 GrantId 的活动读根。
///     </para>
///     <para>
///         Offline regressions for the permission-authority and project-instruction coverage boundary:
///         when a session owns permission authority (an injected engine or a persisted selection from
///         either generation), out-of-workspace tool scopes may reach the loader and instruction
///         coverage admits external targets after approval or baseline allowance; sessions without
///         authority stay fail-closed. The tests also pin that the pending-migration and NeedsInspection
///         gates are unchanged and that a Turn read grant approved by the real AgentLoop is registered as
///         an active read root with a readable GrantId.
///     </para>
/// </summary>
public class PermissionAuthorityInstructionCoverageTests
{
    private const string SystemPrompt = "system prompt";

    private static readonly SessionModelIdentity Identity =
        new("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);

    private static AgentOptions Options() => new()
    {
        Model = Identity.ModelId, MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30
    };

    // ---- 1. V2-only 获批后正常执行工作区外工具 ----

    [Test]
    public async Task V2OnlyApprovedExternalTools_ExecuteThroughCoverageBoundary()
    {
        using var dir     = new TestTempDir();
        using var listDir = new TestTempDir();
        using var fileDir = new TestTempDir();
        var       externalFile = fileDir.WriteFile("data.txt", "EXTERNAL_CONTENT_SENTINEL");
        var       listTool     = new CountingTool(new ListFilesTool(new Workspace(dir.Root, true)));
        var       readTool     = new CountingTool(new ReadFileTool(new Workspace(dir.Root, true)));
        var       client       = new FakeChatClient();
        client.Enqueue(ToolRound(("list_files", JsonPath(listDir.Root), "call_list"),
                                 ("read_file", JsonPath(externalFile), "call_read")));
        client.Enqueue(FakeChatClient.Text("done"));
        var approver = new CountingApprover(ApprovalResolution.Granted(GrantScope.Turn));
        using var host = new ChatSessionHost(dir.Root, Identity, Options(), client,
                                             new ToolRegistry([listTool, readTool]), SystemPrompt,
                                             approver : approver,
                                             instructionLoader : new ProjectInstructionLoader(dir.Workspace));

        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval);
        Assert.Multiple(() =>
        {
            Assert.That(host.Session.PermissionSelection, Is.Null, "新会话不应携带 /1 选择。");
            Assert.That(host.Session.PermissionSelectionV2, Is.Not.Null, "切换审批模式写入 /2 选择。");
        });

        var run = await host.SubmitTurnAsync("list and read outside", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={run.Result.Status} error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(2));
            Assert.That(listTool.ExecuteCount, Is.EqualTo(1));
            Assert.That(readTool.ExecuteCount, Is.EqualTo(1));
            Assert.That(run.Result.ToolCalls!.Select(call => call.State),
                        Is.EqualTo(new[]
                        {
                            ToolCallExecutionState.ConfirmedResult, ToolCallExecutionState.ConfirmedResult
                        }));
            Assert.That(AllRequestText(client), Does.Not.Contain("instruction coverage"));
            Assert.That(AllRequestText(client), Does.Not.Contain("escapes the workspace root"));
            Assert.That(AllRequestText(client), Does.Contain("EXTERNAL_CONTENT_SENTINEL"),
                        "工作区外文件内容必须被读回。");
            Assert.That(approver.Prompts, Is.EqualTo(2), "每个外部只读调用各经一次审批。");
        });
    }

    // ---- 2. 审批被拒时保持未派发 ----

    [Test]
    public async Task V2OnlyDeniedExternalTools_StayUnexecuted()
    {
        using var dir     = new TestTempDir();
        using var listDir = new TestTempDir();
        using var fileDir = new TestTempDir();
        var       externalFile = fileDir.WriteFile("data.txt", "DENIED_CONTENT_SENTINEL");
        var       listTool     = new CountingTool(new ListFilesTool(new Workspace(dir.Root, true)));
        var       readTool     = new CountingTool(new ReadFileTool(new Workspace(dir.Root, true)));
        var       client       = new FakeChatClient();
        client.Enqueue(ToolRound(("list_files", JsonPath(listDir.Root), "call_list"),
                                 ("read_file", JsonPath(externalFile), "call_read")));
        client.Enqueue(FakeChatClient.Text("denied"));
        var approver = new CountingApprover(ApprovalResolution.Denied("test denial"));
        using var host = new ChatSessionHost(dir.Root, Identity, Options(), client,
                                             new ToolRegistry([listTool, readTool]), SystemPrompt,
                                             approver : approver,
                                             instructionLoader : new ProjectInstructionLoader(dir.Workspace));
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval);

        var run = await host.SubmitTurnAsync("list and read outside", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(run.Result.ToolExecutions, Is.Zero, "被拒调用不得进入执行。");
            Assert.That(listTool.ExecuteCount, Is.Zero);
            Assert.That(readTool.ExecuteCount, Is.Zero);
            Assert.That(run.Result.ToolCalls!.Select(call => call.State),
                        Is.EqualTo(new[]
                        {
                            ToolCallExecutionState.KnownNotStarted, ToolCallExecutionState.KnownNotStarted
                        }));
            Assert.That(AllRequestText(client), Does.Contain("Permission denied by the approver"));
            Assert.That(AllRequestText(client), Does.Not.Contain("DENIED_CONTENT_SENTINEL"),
                        "外部文件内容不得因审批拒绝而泄露。");
            Assert.That(AllRequestText(client), Does.Not.Contain("instruction coverage"));
            Assert.That(approver.Prompts, Is.EqualTo(2));
        });
    }

    // ---- 3. 预检传给加载器的范围限于工作区（V2-only） ----

    [Test]
    public async Task V2OnlyPreflight_LoadsWorkspaceRulesButNeverExternalRules()
    {
        const string workspaceRule  = "WORKSPACE_RULE_SENTINEL";
        const string externalRule   = "EXTERNAL_RULE_SENTINEL";
        const string externalRead   = "EXTERNAL_READ_SENTINEL";
        using var    dir            = new TestTempDir();
        using var    outside        = new TestTempDir();
        dir.WriteFile("AGENTS.md", workspaceRule);
        dir.WriteFile("data.txt", "inside");
        outside.WriteFile("AGENTS.md", externalRule);
        var externalFile = outside.WriteFile("data.txt", externalRead);
        var client       = new FakeChatClient();
        client.Enqueue(ToolRound(("read_file", JsonPath(Path.Combine(dir.Root, "data.txt")), "inside_read")));
        client.Enqueue(FakeChatClient.Text("inside done"));
        client.Enqueue(ToolRound(("read_file", JsonPath(externalFile), "outside_read")));
        client.Enqueue(FakeChatClient.Text("outside done"));
        var approver = new CountingApprover(ApprovalResolution.Granted(GrantScope.Turn));
        using var host = new ChatSessionHost(dir.Root, Identity, Options(), client,
                                             new ToolRegistry([
                                                 new ReadFileTool(new Workspace(dir.Root, true))
                                             ]), SystemPrompt,
                                             approver : approver,
                                             instructionLoader : new ProjectInstructionLoader(dir.Workspace));
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval);

        var inside = await host.SubmitTurnAsync("read inside", CancellationToken.None);
        Assert.That(inside.Result!.Status, Is.EqualTo(AgentStatus.Completed));

        // 审批模式下模型视图在系统提示后插入审批说明，绝对下标不再稳定：按渲染头定位规则消息。
        var workspaceInstruction = InstructionMessage(client.RequestLog[1].Messages);
        Assert.That(workspaceInstruction, Does.Contain(workspaceRule));

        var outsideRun = await host.SubmitTurnAsync("read outside", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outsideRun.Result!.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={outsideRun.Result.Status} error={outsideRun.Result.Error}");
            Assert.That(outsideRun.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(AllRequestText(client), Does.Not.Contain(externalRule),
                        "工作区外 AGENTS.md 不得进入任何模型请求消息。");
            Assert.That(AllRequestText(client), Does.Contain(externalRead),
                        "外部文件正文本身仍可经批准读回。");
        });
    }

    // ---- 4. 历史 /1 选择（legacy-only） ----

    [Test]
    public async Task LegacyOnlySelection_AdmitsExternalFileToolAfterApproval()
    {
        using var dir     = new TestTempDir();
        using var outside = new TestTempDir();
        using var store   = await V3TestSessionStore.CreateAsync();
        var       externalFile = outside.WriteFile("legacy.txt", "LEGACY_EXTERNAL_CONTENT");
        var       client       = new FakeChatClient();
        client.Enqueue(ToolRound(("read_file", JsonPath(externalFile), "legacy_read")));
        client.Enqueue(FakeChatClient.Text("legacy done"));
        using var host = await LegacyHostAsync(dir, store, client,
                                               [new ReadFileTool(new Workspace(dir.Root, true))],
                                               new CountingApprover(ApprovalResolution.Granted(GrantScope.Turn)),
                                               new ProjectInstructionLoader(dir.Workspace));

        // 恢复出的 /1 会话本应迁移待确认；本用例只隔离覆盖权威分支，门禁语义由迁移用例固定。
        Assert.Multiple(() =>
        {
            Assert.That(host.Session.PermissionSelection, Is.Not.Null);
            Assert.That(host.Session.PermissionSelectionV2, Is.Null);
            Assert.That(host.Session.PermissionMigrationPending, Is.True);
        });
        host.Session.PermissionMigrationPending = false;

        var run = await host.SubmitTurnAsync("read outside", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={run.Result.Status} error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(AllRequestText(client), Does.Contain("LEGACY_EXTERNAL_CONTENT"));
            Assert.That(AllRequestText(client), Does.Not.Contain("instruction coverage"));
        });
    }

    // ---- 5. 仅显式注入权限引擎 ----

    [Test]
    public async Task InjectedEngineWithoutSelection_AdmitsExternalReadAtBaseline()
    {
        using var dir     = new TestTempDir();
        using var outside = new TestTempDir();
        var       externalFile = outside.WriteFile("baseline.txt", "BASELINE_ENGINE_CONTENT");
        var       engine = new PermissionEngine(dir.Root, resourcePolicy : new TestResourcePolicy(dir.Root));
        var       client = new FakeChatClient();
        client.Enqueue(ToolRound(("read_file", JsonPath(externalFile), "engine_read")));
        client.Enqueue(FakeChatClient.Text("engine done"));
        using var host = new ChatSessionHost(dir.Root, Identity, Options(), client,
                                             new ToolRegistry([
                                                 new ReadFileTool(new Workspace(dir.Root, true))
                                             ]), SystemPrompt, engine,
                                             instructionLoader : new ProjectInstructionLoader(dir.Workspace));

        Assert.Multiple(() =>
        {
            Assert.That(host.Session.PermissionSelection, Is.Null);
            Assert.That(host.Session.PermissionSelectionV2, Is.Null);
        });

        var run = await host.SubmitTurnAsync("read outside", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={run.Result.Status} error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(AllRequestText(client), Does.Contain("BASELINE_ENGINE_CONTENT"));
            Assert.That(AllRequestText(client), Does.Not.Contain("instruction coverage"));
        });
    }

    // ---- 5b. 生产态 V2 会话（/2 选择 + 真实 ResourceAccessPolicy）：L1 自动外读 / C2 走审批 / C1 硬拒 ----

    [Test]
    public async Task V2WithResourcePolicy_AutoAllowsOrdinaryExternalRead_ApprovesC2_AndHardDeniesC1()
    {
        using var dir          = new TestTempDir();
        using var ordinaryDir  = new TestTempDir();
        using var sensitiveDir = new TestTempDir();
        using var protectedDir = new TestTempDir();
        var       ordinaryFile = ordinaryDir.WriteFile("note.txt", "ORDINARY_EXTERNAL_L1_SENTINEL");
        var       kubeDir      = sensitiveDir.CreateDirectory(".kube");
        sensitiveDir.WriteFile(Path.Combine(".kube", "config"), "KUBE_C2_SENTINEL");
        var protectedFile = protectedDir.WriteFile("trust.json", "PROTECTED_C1_SENTINEL");

        var resourcePolicy = new ResourceAccessPolicy(dir.Root, permissionSystemRoots : [protectedDir.Root]);
        var engine         = new PermissionEngine(dir.Root, resourcePolicy : resourcePolicy);
        var readTool       = new CountingTool(new ReadFileTool(new Workspace(dir.Root, true), resourcePolicy : resourcePolicy));
        var listTool       = new CountingTool(new ListFilesTool(new Workspace(dir.Root, true), resourcePolicy : resourcePolicy));
        var client         = new FakeChatClient();
        client.Enqueue(ToolRound(("read_file", JsonPath(ordinaryFile), "l1_ordinary_read")));
        client.Enqueue(ToolRound(("list_files", JsonPath(kubeDir), "l2_c2_list")));
        client.Enqueue(ToolRound(("read_file", JsonPath(protectedFile), "c1_protected_read")));
        client.Enqueue(FakeChatClient.Text("all checked"));
        var approver = new CountingApprover(ApprovalResolution.Granted(GrantScope.Turn));

        using var host = new ChatSessionHost(dir.Root, Identity, Options(), client,
                                             new ToolRegistry([readTool, listTool]), SystemPrompt, engine, approver,
                                             instructionLoader : new ProjectInstructionLoader(dir.Workspace));
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval);

        Assert.Multiple(() =>
        {
            Assert.That(host.Session.PermissionSelection, Is.Null);
            Assert.That(host.Session.PermissionSelectionV2, Is.Not.Null);
        });

        var run = await host.SubmitTurnAsync("check L1, C2, and C1 external reads", CancellationToken.None);

        var c1Call = run.Result!.ToolCalls!.Single(call => call.CallId == "c1_protected_read");
        Assert.Multiple(() =>
        {
            Assert.That(run.Result.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={run.Result.Status} error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(2), "L1 普通外读与获批 C2 外读执行，C1 硬拒不执行。");
            Assert.That(readTool.ExecuteCount, Is.EqualTo(1), "仅普通外读执行，C1 保护路径在准备期硬拒。");
            Assert.That(listTool.ExecuteCount, Is.EqualTo(1), "获批后的 C2 目录列举正常执行。");
            Assert.That(approver.Prompts, Is.EqualTo(1), "普通外读按 L1 免审批、C1 硬拒不询问，仅 C2 触发 1 次审批。");
            Assert.That(c1Call.State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(AllRequestText(client), Does.Contain("ORDINARY_EXTERNAL_L1_SENTINEL"));
            Assert.That(AllRequestText(client), Does.Contain("config"));
            Assert.That(AllRequestText(client), Does.Not.Contain("PROTECTED_C1_SENTINEL"),
                        "C1 权限系统保护文件内容绝不得泄露。");
            Assert.That(AllRequestText(client), Does.Not.Contain("instruction coverage"));
            Assert.That(AllRequestText(client), Does.Not.Contain("escapes the workspace root"));
        });
    }

    // ---- 6. 无权限权威 fail-closed ----

    [Test]
    public async Task NoAuthorityExternalTool_IsRejectedByCoverageAndReadsNothing()
    {
        using var dir     = new TestTempDir();
        using var outside = new TestTempDir();
        outside.WriteFile("secret-entry.txt", "SECRET_ENTRY_CONTENT");
        var       listTool = new CountingTool(new ListFilesTool(new Workspace(dir.Root, true)));
        var       client   = new FakeChatClient();
        client.Enqueue(ToolRound(("list_files", JsonPath(outside.Root), "no_authority_list")));
        client.Enqueue(FakeChatClient.Text("blocked"));
        using var host = new ChatSessionHost(dir.Root, Identity, Options(), client,
                                             new ToolRegistry([listTool]), SystemPrompt,
                                             instructionLoader : new ProjectInstructionLoader(dir.Workspace));

        Assert.Multiple(() =>
        {
            Assert.That(host.Session.PermissionSelection, Is.Null);
            Assert.That(host.Session.PermissionSelectionV2, Is.Null);
        });

        var run = await host.SubmitTurnAsync("list outside", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            // 覆盖检查发生在工具的 Execute 内，派发计数已在进入执行前递增：ToolExecutions 为 1，
            // 但工具在遍历前即被覆盖边界拒绝，外部条目与内容均未产生。
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(listTool.ExecuteCount, Is.EqualTo(1), "Execute 已进入，但覆盖边界先于遍历拒绝。");
            Assert.That(run.Result.ToolCalls!.Single().State,
                        Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(AllRequestText(client), Does.Contain("instruction coverage"));
            Assert.That(AllRequestText(client), Does.Contain("escapes the workspace root"));
            Assert.That(AllRequestText(client), Does.Not.Contain("SECRET_ENTRY_CONTENT"));
            Assert.That(AllRequestText(client), Does.Not.Contain("secret-entry.txt"), "外部目录条目不得被列举。");
        });
    }

    // ---- 7a. 迁移待确认门禁优先于覆盖边界 ----

    [Test]
    public async Task MigrationPendingGate_DeniesAtPrepareBeforeAnyCoverageCheck()
    {
        using var dir     = new TestTempDir();
        using var outside = new TestTempDir();
        using var store   = await V3TestSessionStore.CreateAsync();
        var       externalFile = outside.WriteFile("pending.txt", "PENDING_CONTENT");
        var       client       = new FakeChatClient();
        client.Enqueue(ToolRound(("read_file", JsonPath(externalFile), "pending_read")));
        client.Enqueue(FakeChatClient.Text("still pending"));
        using var host = await LegacyHostAsync(dir, store, client,
                                               [new ReadFileTool(new Workspace(dir.Root, true))],
                                               new CountingApprover(ApprovalResolution.Granted(GrantScope.Turn)),
                                               new ProjectInstructionLoader(dir.Workspace));

        Assert.That(host.Session.PermissionMigrationPending, Is.True);
        var run = await host.SubmitTurnAsync("read while pending", CancellationToken.None);

        var call = run.Result!.ToolCalls!.Single();
        Assert.Multiple(() =>
        {
            Assert.That(run.Result.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(run.Result.ToolExecutions, Is.Zero, "迁移门禁在准备期拒绝，不进入执行。");
            Assert.That(call.PreparationError,
                        Does.Contain("permission migration pending; confirm to enable tool execution"));
            Assert.That(call.PreparationError, Does.Not.Contain("instruction coverage"));
            Assert.That(AllRequestText(client), Does.Not.Contain("PENDING_CONTENT"));
        });
    }

    // ---- 7b. NeedsInspection 只拦非只读能力 ----

    [Test]
    public async Task NeedsInspection_AllowsReadOnlyAndStillDeniesNonReadOnly()
    {
        using var dir    = new TestTempDir();
        var       read   = new CountingTool(new ListFilesTool(new Workspace(dir.Root)));
        var       write  = new ProbeTool("write_probe", "filesystem.write", dir.Root);
        var       engine = new PermissionEngine(dir.Root, resourcePolicy : new TestResourcePolicy(dir.Root));
        var       client = new FakeChatClient();
        client.Enqueue(ToolRound(("list_files", "{}", "inspect_read"),
                                 ("write_probe", "{}", "inspect_write")));
        client.Enqueue(FakeChatClient.Text("inspected"));
        var session = new ChatSession(Guid.NewGuid().ToString("N"), dir.Root, Identity);
        using var host = new ChatSessionHost(session, new ConversationContext(), Options(), client,
                                             new ToolRegistry([read, write]), SystemPrompt, engine,
                                             new CountingApprover(ApprovalResolution.Granted(GrantScope.Turn)),
                                             needsInspection : "unknown effects");

        var run = await host.SubmitTurnAsync("inspect", CancellationToken.None);

        var writeCall = run.Result!.ToolCalls!.Single(call => call.CallId == "inspect_write");
        Assert.Multiple(() =>
        {
            Assert.That(run.Result.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(read.ExecuteCount, Is.EqualTo(1), "只读 list_files 不受检查阻断，照常执行。");
            Assert.That(write.ExecuteCount, Is.Zero, "非只读能力在检查确认前一律拒绝。");
            Assert.That(writeCall.Approval, Does.Contain("Blocked pending inspection"));
            Assert.That(host.InspectionPending, Is.True);
        });
    }

    // ---- 8A. Turn 读授权经真实 AgentLoop 审批后登记且可读 ----

    [Test]
    public async Task AgentLoopTurnReadApproval_RegistersReadRootGrantIdAndAuditEvent()
    {
        using var dir       = new TestTempDir();
        using var outside   = new TestTempDir();
        var       sensitive = outside.WriteFile(Path.Combine(".ssh", "id_rsa"), "PRIVATE_KEY_SENTINEL");
        var       policy    = new ResourceAccessPolicy(dir.Root);
        var       engine    = new PermissionEngine(dir.Root, resourcePolicy : policy);
        var       client    = new FakeChatClient();
        client.Enqueue(ToolRound(("read_file", JsonPath(sensitive), "sensitive_read")));
        client.Enqueue(FakeChatClient.Text("read done"));
        var       tool     = new ReadFileTool(new Workspace(dir.Root, true), resourcePolicy : policy);
        var       approver = new CountingApprover(ApprovalResolution.Granted(GrantScope.Turn));
        var       recorder = new GrantEventRecorder();
        var       loop     = new AgentLoop(client, new ToolRegistry([tool]), Options(), engine, approver, recorder);

        var result = await loop.RunAsync(SystemPrompt, "read the sensitive file", CancellationToken.None);

        var grant = engine.Grants.SnapshotGrants().Single(candidate => candidate.Scope == GrantScope.Turn);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={result.Status} error={result.Error}");
            Assert.That(result.ToolExecutions, Is.EqualTo(1));
            Assert.That(AllRequestText(client), Does.Contain("PRIVATE_KEY_SENTINEL"));
            Assert.That(grant.GrantId, Does.StartWith("grant-"));
            Assert.That(grant.State, Is.EqualTo(GrantState.Active));
            Assert.That(grant.MissingCapability, Is.EqualTo("additional-path-read"));
            Assert.That(grant.Targets, Does.Contain(Path.GetFullPath(sensitive)));
            Assert.That(engine.Grants.Snapshot().AdditionalReadRoots,
                        Does.Contain(Path.GetFullPath(sensitive)),
                        "Turn 授权聚合进活动能力快照，供后续 shell 批次冻结。");
            Assert.That(recorder.GrantEvents.Any(grantEvent => grantEvent.Event == "granted" &&
                                                               grantEvent.GrantId == grant.GrantId &&
                                                               grantEvent.Scope == "turn"),
                        Is.True, "Turn 批准必须经授权审计以同一 GrantId 落盘 granted 事件。");
        });
    }

    // ---- 装置 ----

    /// <summary>
    ///     <para>写入 /1 选择、恢复会话并移交唯一写入端，复刻持久化测试的落盘→恢复→接管模式。</para>
    ///     <para>Writes a /1 selection, restores the session and transfers the sole writer.</para>
    /// </summary>
    private static async Task<ChatSessionHost> LegacyHostAsync(
        TestTempDir workspace, V3TestSessionStore store, FakeChatClient client, IReadOnlyList<ITool> tools,
        IApprovalProvider approver, ProjectInstructionLoader? loader = null)
    {
        var session = new ChatSession(Guid.NewGuid().ToString("N"), workspace.Root, Identity);
        var context = new ConversationContext();
        context.Append(ChatMessage.System(SystemPrompt));
        var selection = new LegacyPermissionSelection { Revision = 1, Mode = "ProjectWrite" };
        var writer    = store.CreateWriter(session.Id);
        try
        {
            await writer.CommitControlAsync(session, context,
            [
                new SessionLogRecord(string.Empty, "permission-selection",
                                     JsonSerializer.SerializeToElement(selection,
                                                                       PermissionPersistenceJsonContext.Default
                                                                          .LegacyPermissionSelection))
            ], CancellationToken.None);
            var snapshot = await store.ReadAsync(session.Id, CancellationToken.None);
            var restored = SessionResume.Restore(snapshot!, workspace.Root, SystemPrompt);
            return new ChatSessionHost(restored.Session, restored.Context, Options(), client,
                                       new ToolRegistry(tools), SystemPrompt, approver : approver,
                                       sessionWriter : writer, instructionLoader : loader);
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private static string JsonPath(string path) =>
        new JsonObject { ["path"] = Path.GetFullPath(path) }.ToJsonString();

    private static IReadOnlyList<ChatStreamEvent> ToolRound(
        params (string Name, string Arguments, string Id)[] calls)
    {
        var events = new List<ChatStreamEvent>(calls.Length + 1);
        for (var index = 0; index < calls.Length; index++)
            events.Add(new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = index,
                ToolCallId             = calls[index].Id,
                ToolCallFunctionName   = calls[index].Name,
                ToolCallArgumentsDelta = calls[index].Arguments
            });
        events.Add(new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" });
        return events;
    }

    /// <summary>
    ///     <para>把所有请求消息正文拼接为一段文本，供包含/缺失断言使用。</para>
    ///     <para>Joins every request message body into one text for containment and absence assertions.</para>
    /// </summary>
    private static string AllRequestText(FakeChatClient client) =>
        string.Join("\n", client.RequestLog.SelectMany(request => request.Messages).Select(message => message.Content));

    /// <summary>
    ///     <para>按固定渲染头定位项目说明消息，避免依赖审批提示插入后的绝对下标。</para>
    ///     <para>Finds the project-instruction message by its render header instead of an absolute index.</para>
    /// </summary>
    private static string InstructionMessage(IReadOnlyList<ChatMessage> messages) =>
        messages.Single(message => message.Content.StartsWith("Host project instructions", StringComparison.Ordinal))
                .Content;

    /// <summary>
    ///     <para>按固定结论应答并计数的审批器。</para>
    ///     <para>A fixed-resolution approver with a prompt counter.</para>
    /// </summary>
    private sealed class CountingApprover(ApprovalResolution resolution) : IApprovalProvider
    {
        public int Prompts { get; private set; }

        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            Prompts++;
            return Task.FromResult(resolution);
        }
    }

    /// <summary>
    ///     <para>委托真实工具并统计 Execute 进入次数。</para>
    ///     <para>Delegates to a real tool and counts Execute entries.</para>
    /// </summary>
    private sealed class CountingTool(ITool inner) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition => inner.Definition;

        public ToolPreparation Prepare(ChatToolCall call) => inner.Prepare(call);

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            return inner.ExecuteAsync(preparation, cancellationToken);
        }
    }

    /// <summary>
    ///     <para>只收集授权审计事件的极简运行记录器（其余成员走接口空实现）。</para>
    ///     <para>A minimal run recorder for grant-audit events; other members use interface defaults.</para>
    /// </summary>
    private sealed class GrantEventRecorder : IRunRecorder
    {
        public List<PermissionGrantEventRecord> GrantEvents { get; } = [];

        public Task StartAsync(string systemPrompt, string userInput, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPermissionAsync(ToolPreparation preparation, PermissionDecision decision,
                                          string outcome, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordResultAsync(ToolPreparation preparation, ToolResult result,
                                      CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RecordCompactionAsync(ContextChange change, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordModelUsageAsync(int? inputTokens, int? outputTokens, string? finishReason,
                                          CancellationToken cancellationToken) => Task.CompletedTask;

        public Task CompleteAsync(AgentResult result, IReadOnlyList<ChatMessage> messages,
                                  CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RecordGrantEventsAsync(IReadOnlyList<PermissionGrantEventRecord> events,
                                           CancellationToken                         cancellationToken)
        {
            GrantEvents.AddRange(events);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    ///     <para>可配置能力与目标的探针工具，用于观察门禁下的执行差异。</para>
    ///     <para>A probe tool with configurable capability and target for observing gate execution differences.</para>
    /// </summary>
    private sealed class ProbeTool(string name, string capability, string target) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = name, Description = name, Parameters = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName   = Definition.Name,
            CallId     = call.Id,
            Arguments  = new JsonObject(),
            Capability = capability,
            Summary    = name,
            TargetPaths = [target]
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            return Task.FromResult(new ToolResult { Succeeded = true, Content = $"{name} ok" });
        }
    }
}
