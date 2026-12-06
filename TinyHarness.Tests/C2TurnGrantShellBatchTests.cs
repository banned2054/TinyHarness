using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.ProjectInstructions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         C2 Turn 批准的离线端到端：同一 <see cref="ChatSessionHost" /> 回合内，第一轮外部敏感读取经真实
///         AgentLoop 审批登记 Turn 读授权；下一工具批次的 <see cref="ShellTool" /> 在 Prepare 期从真实
///         <see cref="GrantRegistry" /> 冻结该读根，读根落入沙箱 deny-read 集时进入 authorized 通道，
///         既覆盖冻结计划直达后端，也覆盖经真实 <see cref="AuthorizedReadCoordinator" /> 与
///         <see cref="WindowsSandboxBackend" /> 接线生成 v7 payload、持窗执行与退出恢复 refresh。
///         全程不启动沙箱、不触碰 ACL。
///     </para>
///     <para>
///         The offline end-to-end of a C2 Turn approval: inside one <see cref="ChatSessionHost" /> turn, an
///         external sensitive read is approved by the real AgentLoop and registers a Turn read grant; the next
///         tool batch's <see cref="ShellTool" /> freezes that root from the real <see cref="GrantRegistry" /> at
///         Prepare and routes it into the authorized channel when it falls inside the sandbox deny-read set,
///         covering both direct frozen-plan delivery and full wiring through the real
///         <see cref="AuthorizedReadCoordinator" /> and <see cref="WindowsSandboxBackend" /> to emit the v7
///         payload, execute inside the window, and run the exit restore refresh. No sandbox starts and no ACL is
///         touched.
///     </para>
/// </summary>
public class C2TurnGrantShellBatchTests
{
    private const string SystemPrompt = "system prompt";

    private static readonly SessionModelIdentity Identity =
        new("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);

    private static AgentOptions Options() => new()
    {
        Model = "test-model", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30
    };

    [Test]
    public async Task TurnReadApproval_SameRunNextShellBatch_FreezesAuthorizedReadRoot()
    {
        using var home     = new SandboxTestHome();
        using var grants   = new TestTempDir();
        var       denyRoot = grants.CreateDirectory("sensitive");
        grants.CreateDirectory(Path.Combine("sensitive", "approved"));
        var       sensitive = grants.WriteFile(Path.Combine("sensitive", "approved", ".env"), "PRIVATE_KEY_SENTINEL");
        var       full      = Path.GetFullPath(sensitive);
        var policy = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite,
                                                   home.WorkspaceRoot,
                                                   new Dictionary<string, string>
                                                   {
                                                       ["TEMP"] = home.WorkspaceRoot
                                                   },
                                                   baselineDenyReadPaths : [denyRoot],
                                                   sandboxHome           : home.Components.SandboxHome);
        var engine = new PermissionEngine(home.WorkspaceRoot,
                                          resourcePolicy : new ResourceAccessPolicy(home.WorkspaceRoot),
                                          frozenScopeReader : FrozenCapabilityScopeReader.FromPreparation);
        var client  = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("read_file", JsonPath(full), "sensitive_read"));
        client.Enqueue(FakeChatClient.ToolCall("shell",
                                               new JsonObject
                                               {
                                                   ["mode"] = "direct", ["executable"] = "cmd.exe"
                                               }.ToJsonString(), "shell_batch"));
        client.Enqueue(FakeChatClient.Text("done"));
        var approver = new CountingApprover(ApprovalResolution.Granted(GrantScope.Turn));
        var backend  = new FakeProcessExecutionBackend();
        var shell    = new ShellTool(new Workspace(home.WorkspaceRoot),
                                     artifactRoot : grants.CreateDirectory("shell-artifacts"),
                                     processBackend : backend,
                                     executionPolicy : SandboxPolicy(),
                                     activeCapabilities : engine.Grants,
                                     grantContext : new SandboxGrantContext(policy, home.Components));
        var sink = new TestHostEventSink();
        using var host = new ChatSessionHost(home.WorkspaceRoot, Identity, Options(), client,
                                             new ToolRegistry([
                                                 new ReadFileTool(new Workspace(home.WorkspaceRoot, true)), shell
                                             ]), SystemPrompt, engine, approver, sink);

        var run    = await host.SubmitTurnAsync("read sensitive then run shell", CancellationToken.None);
        var result = run.Result ?? throw new AssertionException("The run produced no result.");

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={result.Status} error={result.Error}");
            Assert.That(result.ToolExecutions, Is.EqualTo(2), "同一回合内两轮各执行一次。");
            Assert.That(approver.Prompts, Is.EqualTo(1), "仅外部敏感读取需要审批；shell 属基线。");
            Assert.That(AllRequestText(client), Does.Contain("PRIVATE_KEY_SENTINEL"), "敏感文件正文必须读回。");
        });

        var readCall = result.ToolCalls!.Single(call => call.ToolName == "read_file");
        Assert.That(readCall.Approval, Does.Contain("turn grant grant-"),
                    $"读取批准必须登记 Turn 授权，实际：{readCall.Approval}");

        // 真实登记表：Turn 授权携带 additional-path-read 与获批目标（运行终态到期，范围仍可读）。
        var grant = engine.Grants.SnapshotGrants().Single(candidate => candidate.Scope == GrantScope.Turn);
        Assert.Multiple(() =>
        {
            Assert.That(grant.MissingCapability, Is.EqualTo("additional-path-read"));
            Assert.That(grant.Targets, Does.Contain(full));
            Assert.That(grant.State, Is.EqualTo(GrantState.Expired), "Turn 授权随运行终态到期。");
        });

        // 第二轮 shell 的真实批次准备：ToolPrepared 事件携带的冻结身份与计划。
        var shellPreparation = TestAssert.Single(sink.Events
                                                    .Where(@event => @event.Kind == HostEventKind.ToolPrepared)
                                                    .Select(@event => TestAssert.TypeOf<ToolPreparation>(@event.Payload))
                                                    .Where(preparation => preparation.ToolName == "shell"));
        Assert.Multiple(() =>
        {
            Assert.That(shellPreparation.ExecutionPolicy, Does.Contain("grantReadRoots="),
                        "批次准备必须携带活动读根段。");
            Assert.That(shellPreparation.ExecutionPolicy, Does.Contain("authorizedReadPaths="),
                        "读根落入 deny 集后身份必须携带授权读段。");
            Assert.That(shellPreparation.ExecutionPolicy,
                        Does.Contain(SandboxCapabilitySidStore.CanonicalRootKey(full)));
            Assert.That(shellPreparation.SessionGrantConstraint, Does.Contain("authorizedReadPaths="));
        });

        // 最强证据：执行后端实际收到的计划即第二轮批次冻结的计划。
        var shellCall = result.ToolCalls!.Single(call => call.ToolName == "shell");
        var shellResult = client.RequestLog.SelectMany(request => request.Messages)
                                .LastOrDefault(message => message.Role == ChatRole.Tool &&
                                                          message.ToolCallId == shellCall.CallId)?.Content;
        var received = backend.ReceivedExecution ??
                       throw new AssertionException($"shell 未进入执行后端；state={shellCall.State} " +
                                                    $"preparationError={shellCall.PreparationError} " +
                                                    $"approval={shellCall.Approval} result={shellResult}");
        var shellPlan = TestAssert.TypeOf<PreparedProcessExecution>(shellPreparation.ExecutionPlan);
        Assert.Multiple(() =>
        {
            Assert.That(received, Is.SameAs(shellPlan),
                        "后端收到的计划必须是本批次 Prepare 冻结的同一实例。");
            Assert.That(received.GrantScope, Is.Not.Null);
            Assert.That(received.GrantScope!.ReadRoots, Does.Contain(full),
                        "真实执行的冻结范围必须携带获批读根。");
        });

        // 同一冻结范围进入每命令 payload：v7 且 authorized_read_paths 恰为该读路径。
        var payload = policy.CreateSetupPayload(home.Components, home.WorkspaceRoot, "test-user", false,
                                                received.GrantScope!);
        Assert.Multiple(() =>
        {
            Assert.That(payload.Version, Is.EqualTo(WindowsSandboxComponents.AuthorizedSetupVersion));
            Assert.That(payload.AuthorizedReadPaths, Is.EqualTo([full]));
            Assert.That(payload.ReadRoots, Does.Not.Contain(full), "authorized 根不得并入组读通道。");
        });
        var json = JsonSerializer.Serialize(payload, WindowsSandboxJsonContext.Default.SandboxSetupPayload);
        TestAssert.Contains("\"version\":7", json, StringComparison.Ordinal);
        TestAssert.Contains("\"authorized_read_paths\"", json, StringComparison.Ordinal);
    }

    [Test]
    public async Task V2SessionTurnC2ListApproval_SameRunNextShellBatch_EntersAuthorizedReadCoordinatorAndGeneratesV7Payload()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home    = new SandboxTestHome();
        using var grants  = new TestTempDir();
        var       kubeDir = grants.CreateDirectory(".kube");
        grants.WriteFile(Path.Combine(".kube", "config"), "KUBE_CONFIG_SENTINEL");
        grants.WriteFile(Path.Combine(".kube", "AGENTS.md"), "EXTERNAL_KUBE_RULE_SENTINEL");
        var kubeFull  = Path.GetFullPath(kubeDir);
        var targetEnv = new Dictionary<string, string> { ["TEMP"] = home.WorkspaceRoot };
        var policy = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite,
                                                   home.WorkspaceRoot,
                                                   targetEnv,
                                                   baselineDenyReadPaths : [kubeFull],
                                                   sandboxHome           : home.Components.SandboxHome);
        var resourcePolicy = new ResourceAccessPolicy(home.WorkspaceRoot);
        var engine = new PermissionEngine(home.WorkspaceRoot,
                                          resourcePolicy    : resourcePolicy,
                                          frozenScopeReader : FrozenCapabilityScopeReader.FromPreparation);

        var trace        = new List<string>();
        var backendSetup = new FakeSetupInvoker();
        var restoreSetup = new FakeSetupInvoker();
        var windowHandle = new ScriptedWindowHandle();
        var windowLock   = new ScriptedWindowLock(trace)
        {
            Script = () => Task.FromResult<IAuthorizedReadWindowHandle?>(windowHandle)
        };
        var disableStore = new AuthorizedReadDisableFile(home.Components, home.Components.CredentialsDirectory);
        AuthorizedReadDisableState? observedGuardInWindow = null;
        AuthorizedReadWindowHome?   observedWindowHome    = null;

        var tracedBackendSetup = new CallbackSetupInvoker(backendSetup, (_, _) =>
        {
            trace.Add("backend-refresh");
            return Task.CompletedTask;
        });
        var runnerLauncher = new FakeSandboxRunnerLauncher
        {
            RunnerBody = async (downstream, upstream, end) =>
            {
                await RunnerFrameCodec.ReadFrameAsync(downstream, end);
                await RunnerFrameCodec.WriteFrameAsync(upstream, "spawn_ready", new RunnerSpawnReady { ProcessId = 91 },
                                                       end);
                trace.Add("runner");
                observedWindowHome    = AuthorizedReadWindowContext.Current;
                observedGuardInWindow = await disableStore.ReadStateAsync(CancellationToken.None);
                await RunnerFrameCodec.WriteFrameAsync(upstream, "exit",
                                                       new RunnerExitPayload { ExitCode = 0, TimedOut = false }, end);
            }
        };
        var sandboxBackend = new WindowsSandboxBackend(home.Components,
                                                       policy,
                                                       targetEnv,
                                                       slotEnvironmentExtras        : new Dictionary<string, string>(),
                                                       knownSecrets                 : null,
                                                       setupInvoker                 : tracedBackendSetup,
                                                       credentialSource             : new FakeCredentialSource(),
                                                       capabilitySidStore           : null,
                                                       desktopFactory               : new FakeDesktopFactory(),
                                                       runnerLauncher               : runnerLauncher,
                                                       limits                       : FastBackendLimits(),
                                                       allowNullDeviceAccess        : _ => { },
                                                       validateWriteAcls            : (_, _) => Task.CompletedTask,
                                                       validateReadRootReadiness    : (_, _) => Task.CompletedTask,
                                                       standingNetworkAccessEnabled : false,
                                                       proxyEnvironment             : null,
                                                       denyReadRefreshGate          : new ScriptedDenyReadGate(),
                                                       inspectOnlineAccount         : null,
                                                       slotPoolFactory              : SandboxSlotTestWiring.CreatePool,
                                                       resolveSlotPrincipals        : SandboxSlotTestWiring.ResolveSyntheticPrincipals);
        var coordinator = new AuthorizedReadCoordinator(sandboxBackend,
                                                        home.Components,
                                                        policy,
                                                        restoreInvoker        : new TracedSetupInvoker(restoreSetup, trace),
                                                        windowLock            : windowLock,
                                                        disableStore          : disableStore,
                                                        capabilityProbe       : _ => Task.FromResult<uint>(WindowsSandboxComponents.AuthorizedSetupVersion),
                                                        postRefreshValidation : (_, _) => Task.CompletedTask,
                                                        denyReadRefreshGate   : new ScriptedDenyReadGate());

        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("list_files", JsonPath(kubeFull), "c2_list"));
        client.Enqueue(FakeChatClient.ToolCall("shell",
                                               new JsonObject
                                               {
                                                   ["mode"] = "direct", ["executable"] = "cmd.exe"
                                               }.ToJsonString(), "c2_shell"));
        client.Enqueue(FakeChatClient.Text("done"));

        var approver = new CountingApprover(ApprovalResolution.Granted(GrantScope.Turn));
        var listTool = new ListFilesTool(new Workspace(home.WorkspaceRoot, true), resourcePolicy : resourcePolicy);
        var shell = new ShellTool(new Workspace(home.WorkspaceRoot),
                                  artifactRoot       : grants.CreateDirectory("shell-artifacts-e2e"),
                                  processBackend     : coordinator,
                                  executionPolicy    : SandboxPolicy(),
                                  activeCapabilities : engine.Grants,
                                  grantContext       : new SandboxGrantContext(policy, home.Components));
        using var host = new ChatSessionHost(home.WorkspaceRoot, Identity, Options(), client,
                                             new ToolRegistry([listTool, shell]), SystemPrompt, engine, approver,
                                             instructionLoader : new ProjectInstructionLoader(new Workspace(home.WorkspaceRoot)));
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval);

        Assert.Multiple(() =>
        {
            Assert.That(host.Session.PermissionSelection, Is.Null, "新建 V2 会话不应携带旧版 /1 选择。");
            Assert.That(host.Session.PermissionSelectionV2, Is.Not.Null, "V2 会话应写入 /2 审批模式选择。");
        });

        var run        = await host.SubmitTurnAsync("list c2 dir then run shell", CancellationToken.None);
        var result     = run.Result ?? throw new AssertionException("The run produced no result.");
        var afterClear = await disableStore.ReadStateAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={result.Status} error={result.Error}");
            Assert.That(result.ToolExecutions, Is.EqualTo(2));
            Assert.That(approver.Prompts, Is.EqualTo(1), "仅 C2 目录列举需审批；后续沙箱 shell 属基线。");
            Assert.That(AllRequestText(client), Does.Contain("config"), "获批后的外部 C2 目录列举必须成功。");
            Assert.That(AllRequestText(client), Does.Not.Contain("instruction coverage"));
            Assert.That(AllRequestText(client), Does.Not.Contain("escapes the workspace root"));
            Assert.That(AllRequestText(client), Does.Not.Contain("EXTERNAL_KUBE_RULE_SENTINEL"),
                        "工作区外 AGENTS.md 不得进入模型上下文。");
        });

        // 真实 AuthorizedReadCoordinator 接线：取锁 → 后端授权 v7 刷新 → 窗口内执行 → 退出 v7 恢复刷新 → 清除 WAL 并释锁。
        Assert.Multiple(() =>
        {
            Assert.That(windowLock.AcquireCalls, Is.EqualTo(1), "shell 必须进入 AuthorizedReadCoordinator 授权窗口。");
            Assert.That(windowHandle.Disposed, Is.EqualTo(1), "授权窗口句柄必须在退出后释放。");
            Assert.That(trace, Is.EqualTo(["acquire", "backend-refresh", "runner", "restore"]));
            TestAssert.NotNull(observedWindowHome);
            TestAssert.NotNull(observedGuardInWindow);
            Assert.That(observedGuardInWindow!.Disabled, Is.True);
            Assert.That(observedGuardInWindow.Kind, Is.EqualTo(AuthorizedReadDisableKind.WindowOpen));
            Assert.That(afterClear.Disabled, Is.False, "恢复刷新完成后必须清除 WindowOpen WAL 守卫。");
        });

        // 真实 WindowsSandboxBackend 生成的授权刷新 payload：v7 且 authorized_read_paths 恰为获批 C2 目录。
        Assert.That(backendSetup.RefreshPayloads, Has.Count.EqualTo(1));
        var authPayload = backendSetup.RefreshPayloads[0];
        var authJson    = JsonSerializer.Serialize(authPayload, WindowsSandboxJsonContext.Default.SandboxSetupPayload);
        Assert.Multiple(() =>
        {
            Assert.That(authPayload.Version, Is.EqualTo(WindowsSandboxComponents.AuthorizedSetupVersion));
            Assert.That(authPayload.AuthorizedReadPaths, Is.EqualTo([kubeFull]));
            Assert.That(authPayload.ReadRoots, Does.Not.Contain(kubeFull), "授权读根不得并入组读通道。");
            TestAssert.Contains("\"version\":7", authJson, StringComparison.Ordinal);
            TestAssert.Contains("\"authorized_read_paths\"", authJson, StringComparison.Ordinal);
        });

        // 协调器退出恢复刷新 payload：v7 且空 authorized_read_paths，重同步授权组全量 deny。
        Assert.That(restoreSetup.RefreshPayloads, Has.Count.EqualTo(1));
        var restorePayload = restoreSetup.RefreshPayloads[0];
        Assert.Multiple(() =>
        {
            Assert.That(restorePayload.Version, Is.EqualTo(WindowsSandboxComponents.AuthorizedSetupVersion));
            Assert.That(restorePayload.AuthorizedReadPaths, Is.Not.Null.And.Empty);
            Assert.That(restorePayload.ReadRoots, Does.Not.Contain(kubeFull));
        });
    }

    // ---- 装置 ----

    private static WindowsSandboxBackendLimits FastBackendLimits() => new()
    {
        RefreshTimeout          = TimeSpan.FromSeconds(5),
        SpawnReadyTimeout       = TimeSpan.FromSeconds(3),
        CommunicationGrace      = TimeSpan.FromMilliseconds(300),
        TerminationDrainTimeout = TimeSpan.FromMilliseconds(500),
        RunnerExitTimeout       = TimeSpan.FromMilliseconds(500),
        TerminationKillGrace    = TimeSpan.FromSeconds(1),
        TerminateWriteTimeout   = TimeSpan.FromSeconds(1)
    };

    private static string JsonPath(string path) =>
        new JsonObject { ["path"] = Path.GetFullPath(path) }.ToJsonString();

    /// <summary>
    ///     <para>把所有请求消息正文拼接为一段文本，供包含断言使用。</para>
    ///     <para>Joins every request message body into one text for containment assertions.</para>
    /// </summary>
    private static string AllRequestText(FakeChatClient client) =>
        string.Join("\n", client.RequestLog.SelectMany(request => request.Messages).Select(message => message.Content));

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
    ///     <para>构造带沙箱身份的执行策略；身份串只需稳定，不参与真实沙箱。</para>
    ///     <para>Builds an execution policy carrying the sandbox identity; the string only needs to be stable.</para>
    /// </summary>
    private static ProcessExecutionPolicy SandboxPolicy() => new()
    {
        Backend        = ProcessExecutionBackendKind.WindowsSandbox,
        DisplayName    = "windows-sandbox: workspace-write",
        PolicyIdentity = "backend=windows-sandbox\npolicyVersion=9\nkind=workspace-write"
    };
}
