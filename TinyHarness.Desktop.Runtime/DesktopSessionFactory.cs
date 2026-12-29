using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.ProjectInstructions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Desktop.Runtime.Prompts;

namespace TinyHarness.Desktop.Runtime;

/// <summary>
///     <para>提供桌面文本与历史投影，诊断脱敏，不暴露原始协议载荷或不透明推理。</para>
///     <para>
///         Provides desktop text and history projections with redacted diagnostics, without raw protocol payloads or
///         opaque reasoning.
///     </para>
/// </summary>
public sealed record DesktopEvent(
    string                       Kind,
    string?                      RunId,
    string?                      Text            = null,
    SessionHistoryItem?          History         = null,
    DesktopWorkspaceRepairState? WorkspaceRepair = null,
    DesktopToolStart?            ToolStart       = null)
{
    internal ImageObservationUpdate?  ImageObservation { get; init; }
    public   DesktopModelRequestState? ModelRequest    { get; init; }
}

/// <summary>
///     <para>
///         单次模型请求向桌面投影的只读阶段与计时快照；只携带脱敏后的阶段元数据与工具名，
///         不包含模型原文、思考内容、未完成工具参数或凭据。
///     </para>
///     <para>
///         Read-only phase and timing snapshot of one model request projected to the desktop; carries only redacted
///         phase metadata and tool name, never model text, reasoning, incomplete tool arguments or credentials.
///     </para>
/// </summary>
public sealed record DesktopModelRequestState(
    int               RequestNumber,
    bool              SummaryRequest,
    ModelRequestPhase Phase,
    long              ElapsedMilliseconds,
    long?             FirstStreamEventMilliseconds,
    long?             LastStreamEventMilliseconds,
    long?             PhaseStartedMilliseconds,
    string?           ActiveToolName,
    bool              IsFinished,
    string?           Outcome,
    long?             ActiveToolStartedMilliseconds = null,
    int               ObservedToolCallCount         = 0,
    bool              HasInterleavedToolCalls       = false,
    bool              ToolCallTrackingOverflowed    = false)
{
    internal (int Slot, string? Id, string? Name)? ToolPreview { get; init; }
}

/// <summary>
///     <para>
///         已授权工具调用开始执行时的只读展示投影：只含展示所需的名称、参数、摘要与脱敏后的 MCP 来源，
///         不含能力凭据、执行计划或 endpoint；它不代表已落盘，正式状态以随后的历史条目为准。
///     </para>
///     <para>
///         A read-only display projection of an authorized call that started executing: only the display name,
///         arguments, summary and redacted MCP source, never capability credentials, execution plans or endpoints.
///         It is not a recorded fact; the history item that follows decides the final state.
///     </para>
/// </summary>
public sealed record DesktopToolStart(
    string CallId,
    string ToolName,
    string? ArgumentsJson,
    string? Summary,
    string? Capability,
    string? McpServerId,
    string? McpOriginalToolName);

/// <summary>
///     <para>一次打开请求；新会话采用用户选择，恢复已有会话模式但不继承临时批准。</para>
///     <para>
///         An opening request; new sessions use the user's choice, while resume restores the mode without temporary
///         approvals.
///     </para>
/// </summary>
public sealed record DesktopSessionRequest(
    string                WorkspaceRoot,
    SessionApprovalMode?  PermissionMode  = null,
    string?               SessionId       = null,
    string?               ProfileName     = null,
    string?               ModelId         = null,
    bool                  ShowReasoning   = false,
    ModelReasoningEffort? Effort          = null,
    bool                  EffortSpecified = false,
    bool                  Reselect        = false)
{
    public string? ProjectId      { get; init; }
    public string? StoreDirectory { get; init; }

    public SessionProjectAssignmentState ProjectAssignmentState { get; init; } =
        SessionProjectAssignmentState.PendingInitialization;
}

/// <summary>
///     <para>独立于 CLI 组装桌面宿主，复用 Core 的模型、权限、工具和唯一日志。</para>
///     <para>Composes desktop hosts independently of the CLI, reusing Core models, permissions, tools and journal.</para>
/// </summary>
public sealed partial class DesktopSessionFactory
{
    internal bool UseLegacyStoreForTests { get; init; }

    private readonly ICredentialStore                                            _credentials;
    private readonly Func<TinyHarnessConfig, string, IChatCompletionClient>?     _modelFactory;
    private readonly ConditionalWeakTable<ChatSessionHost, ResolvedNetworkRoute> _networkRoutes = new();
    private readonly ConcurrentDictionary<string, string>                        _secrets = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, SessionIndexUpdater> _sessionIndexUpdaters =
        new(StringComparer.Ordinal);

    private readonly Func<TinyHarnessConfig, string, IChatCompletionClient>? _titleModelFactory;

    private readonly string? _userConfigPath;

    private readonly string _appBaseDirectory;

    /// <summary>
    ///     <para>允许离线验收注入模型与凭据存储；生产默认使用 Core 的正式客户端和系统凭据。</para>
    ///     <para>
    ///         Allows offline acceptance to inject models and credentials; production uses Core clients and system
    ///         credentials.
    ///     </para>
    /// </summary>
    public DesktopSessionFactory(Func<TinyHarnessConfig, string, IChatCompletionClient>? modelFactory = null,
                                 ICredentialStore? credentials = null, string? userConfigPath = null,
                                 string? appBaseDirectory = null)
        : this(modelFactory, credentials, userConfigPath, null, appBaseDirectory)
    {
    }

    /// <summary>
    ///     <para>离线验收须单独注入命名客户端；仅注入主模型的旧夹具不启动命名，也不回退真实请求。</para>
    ///     <para>
    ///         Offline title checks inject their own client; legacy worker-only fixtures neither name sessions nor fall back
    ///         to live calls.
    ///     </para>
    /// </summary>
    public DesktopSessionFactory(Func<TinyHarnessConfig, string, IChatCompletionClient>? modelFactory,
                                 ICredentialStore? credentials, string? userConfigPath,
                                 Func<TinyHarnessConfig, string, IChatCompletionClient>? titleModelFactory,
                                 string? appBaseDirectory = null)
    {
        _modelFactory      = modelFactory;
        _titleModelFactory = titleModelFactory;
        _credentials       = credentials ?? new WindowsCredentialStore();
        _userConfigPath    = userConfigPath;
        _appBaseDirectory  = WindowsSandboxComponentResolver.NormalizeAppBaseDirectory(appBaseDirectory);
    }

    /// <summary>
    ///     <para>用入口生命周期内全部已知密钥处理诊断。</para>
    ///     <para>Redacts diagnostics with every key known during this entry's lifetime.</para>
    /// </summary>
    public string Redact(string text) => new DisplaySecretRedactor(_secrets).Redact(text);

    /// <summary>
    ///     <para>只读解析草稿的生效模型配置（仅来自全局用户配置，不读取工作目录配置）；不读取密钥、不创建客户端或会话。</para>
    ///     <para>
    ///         Resolves the effective draft model configuration from the global user config only (never a working
    ///         directory config), without reading secrets or creating clients or sessions.
    ///     </para>
    /// </summary>
    public Task<ConfigResolution>
        ResolveDefaultConfigAsync(CancellationToken cancellationToken) =>
        ConfigResolver.ResolveAsync(null, cancellationToken, _userConfigPath);

    /// <summary>
    ///     <para>只读加载可信用户配置供迁移说明使用；不读取凭据、不创建宿主或模型客户端。</para>
    ///     <para>
    ///         Loads trusted user configuration for migration notices without reading credentials or creating hosts or model
    ///         clients.
    ///     </para>
    /// </summary>
    public Task<UserConfig> LoadUserConfigAsync(CancellationToken cancellationToken) =>
        UserConfigStore.LoadAsync(_userConfigPath ?? UserConfigStore.DefaultFilePath(), cancellationToken);

    /// <summary>
    ///     <para>读取可信设置，建立新会话或严格恢复；失败释放所有已打开的资源，不发送模型请求。</para>
    ///     <para>
    ///         Reads trusted settings and creates or strictly resumes a session; failures release resources without model
    ///         calls.
    ///     </para>
    ///     <para>恢复按最后选择绑定当前目录目标，已保存强度失效时改用模型默认档；目标缺失时保持未绑定并等待显式选择，不在对话中追加错误。</para>
    ///     <para>
    ///         Resume binds the last selection against the current catalog and adopts the model's default effort when
    ///         the saved one is unsupported; a missing target stays unbound and awaits explicit selection without
    ///         appending errors to the conversation.
    ///     </para>
    /// </summary>
    public Task<DesktopSession> OpenAsync(
        DesktopSessionRequest             request,         Func<DesktopEvent, ValueTask> events,
        Func<DesktopApproval?, ValueTask>? approvalChanged, CancellationToken            cancellationToken) =>
        OpenAsync(request, events, approvalChanged, null, cancellationToken);

    internal Func<Task>? BeforeOpenForMaintenanceTests { get; set; }
    private readonly Lock _maintenanceLock = new();
    private TaskCompletionSource? _idle;
    private int _opens;
    internal bool MaintenanceActive { get; private set; }
    internal bool Reopening { get; private set; }
    internal bool AdmissionsClosed => MaintenanceActive || Reopening;

    internal Task BeginMaintenance()
    {
        lock (_maintenanceLock)
        {
            if (AdmissionsClosed) throw new InvalidOperationException("存储维护中。");
            MaintenanceActive = true;
            return _opens == 0 ? Task.CompletedTask :
                (_idle = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    internal void SetReopening(bool value)
    {
        lock (_maintenanceLock)
        {
            Reopening = value;
            MaintenanceActive = false;
        }
    }

    /// <summary>
    ///     <para>为本次会话绑定桌面预览解码器，缺少解码器时不能批准 MCP 图片外发。</para>
    ///     <para>Binds the desktop preview decoder for this session. Without it MCP image approval is unavailable.</para>
    /// </summary>
    internal async Task<DesktopSession> OpenAsync(
        DesktopSessionRequest request, Func<DesktopEvent, ValueTask> events,
        Func<DesktopApproval?, ValueTask>? approvalChanged,
        Func<byte[], UserImageAttachment, CancellationToken, Task<bool>>? canPreviewImageAsync,
        CancellationToken cancellationToken)
    {
        lock (_maintenanceLock)
        {
            if (AdmissionsClosed) throw new InvalidOperationException("存储维护中。");
            _opens++;
        }
        try
        {
            if (BeforeOpenForMaintenanceTests is { } wait) await wait();
            return await OpenAdmittedAsync(request, events, approvalChanged, canPreviewImageAsync, cancellationToken);
        }
        finally
        {
            lock (_maintenanceLock)
            {
                if (--_opens == 0) _idle?.TrySetResult();
            }
        }
    }

    private async Task<DesktopSession> OpenAdmittedAsync(
        DesktopSessionRequest request, Func<DesktopEvent, ValueTask> events,
        Func<DesktopApproval?, ValueTask>? approvalChanged,
        Func<byte[], UserImageAttachment, CancellationToken, Task<bool>>? canPreviewImageAsync,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(request.ProjectAssignmentState))
            throw new ArgumentOutOfRangeException(nameof(request), "The project-assignment state is invalid.");
        var root = Path.GetFullPath(request.WorkspaceRoot);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var userPath = Path.GetFullPath(_userConfigPath ?? UserConfigStore.DefaultFilePath());
        var user     = await UserConfigStore.LoadAsync(userPath, cancellationToken).ConfigureAwait(false);
        EnsurePermissionConfigConfirmed(user);
        // 常设信任三态只来自可信用户设置与显式确认记录；未确认时组合与引擎都按逐次审批消费。
        var sandboxSettings        = user.Settings?.WindowsSandbox;
        var standingTrust          = StandingTrustEvaluation.Evaluate(sandboxSettings, user.Settings?.Permissions);
        // 组合实际消费的设置决定常设网络是否启用：与传给沙箱组合器的 EffectiveSandboxSettings
        // 同源同值；常设网络 restricted 时网络申请走逐次审批，写根确认不得复用为网络免审批。
        var compositionSettings    = StandingTrustEvaluation.EffectiveSandboxSettings(sandboxSettings, standingTrust);
        var standingNetworkEnabled = compositionSettings?.NetworkPolicy == SandboxNetworkPolicy.Enabled;
        // 恢复和显式选择不依赖全局默认目标可用；配置一律来自可信用户设置，不读取工作目录的 tinyharness.json。
        var resolution = request.SessionId is null && request.ProfileName is null
            ? await ConfigResolver.ResolveAsync(null, cancellationToken, userPath).ConfigureAwait(false)
            : null;
        var config = (resolution?.Config ?? new TinyHarnessConfig
            {
                MaxAgentSteps        = user.Settings?.MaxAgentSteps        ?? 0,
                ReservedOutputTokens = user.Settings?.ReservedOutputTokens ?? 8000,
                CompactionThreshold  = user.Settings?.CompactionThreshold  ?? 0,
                DefaultToolTimeoutSeconds =
                    user.Settings is { } userSettings ? userSettings.DefaultToolTimeoutSeconds : 120,
                CommandRules = user.Settings?.CommandRules ?? new TinyHarnessConfig().CommandRules
            }) with
            {
                WorkspaceRoot = root
            };
        var directory = SessionStorePaths.ResolveProtected(user.Settings?.SessionStoreDirectory, root);
        if (request.StoreDirectory is { } expectedDirectory &&
            !ProjectRoots.AreEqual(directory, Path.GetFullPath(expectedDirectory)))
            throw new InvalidOperationException("会话存储位置已改变，请刷新后重试。");
        var secrets   = _secrets;
        var redactor  = new DisplaySecretRedactor(secrets);
        var approvals = new DesktopApprovalProvider(approvalChanged, redactor.Redact)
        {
            CanPreviewImageAsync = canPreviewImageAsync
        };
        var sink      = new DesktopEventSink(events, secrets, request.ShowReasoning);
        var access    = new WorkspaceAccessState(WorkspaceDirectoryIdentity.Capture(root));
        // 用户模式由权限引擎审批；硬只读仍专用于未信任工作区和 worker。
        access.SetReadOnly(false);
        var                       sandboxConfigured = sandboxSettings is { Enabled: true };
        WindowsSandboxComponents? sandboxComponents = null;
        // 共享的 CLI workspace-trust.json（B7 两端超集）：OS deny 仅在文件已存在时配对
        // （helper 会把缺失条目物化为目录，绝不能让信任文件被物化）；应用层保护按路径形态恒生效。
        var                       trustPath = Path.Combine(Path.GetDirectoryName(userPath)!, "workspace-trust.json");
        // C1 权限系统实例（实际路径）：组合期写根重叠校验与 grant 校验共用，底层不重新猜默认路径。
        var commandRules            = new PersistentCommandRuleService(userPath);
        var rulesDirectory          = commandRules.RulesDirectory;
        var provisionLeaseDirectory = GlobalDenyReadRefreshGate.DefaultProvisionLeaseDirectory;
        var permissionSystemPaths   = new List<string>
        {
            userPath, trustPath, rulesDirectory, directory, provisionLeaseDirectory
        };
        // 规则目录的就绪和身份由进程准备与派发复核；可修复的目录状态不进入会话指纹。
        var                       baselineProtectedPaths = new List<string> { userPath };
        WindowsSandboxComponentResolution? resolvedSandboxComponents = null;
        if (sandboxSettings is { Enabled: true } settings)
        {
            // 只派生应用层保护路径；组件检查与顶层读根规划延迟到首次沙箱工具准备。
            if (File.Exists(trustPath)) baselineProtectedPaths.Add(trustPath);
            resolvedSandboxComponents = WindowsSandboxComponentResolver.Resolve(settings, _appBaseDirectory);
            sandboxComponents = new WindowsSandboxComponents
            {
                SetupExecutablePath  = resolvedSandboxComponents.Setup.CandidatePath  ?? settings.SetupExecutablePath.Trim(),
                RunnerExecutablePath = resolvedSandboxComponents.Runner.CandidatePath ?? settings.RunnerExecutablePath.Trim(),
                SandboxHome =
                    WindowsSandboxComponents.ResolveSandboxHome(settings.SandboxHome, settings.AllowTcpLoopback),
                AllowTcpLoopback = settings.AllowTcpLoopback
            };
        }

        SandboxDiagnosticLog.Event("session",
                                   $"workspace='{root}' identity='{access.Identity.FileIdentity}' requestedMode={request.PermissionMode} " +
                                   $"sandbox={(sandboxConfigured ? "deferred" : "disabled")} store='{directory}' user='{Environment.UserName}'");

        // 活动授权登记表：引擎与 Shell 工具共享同一实例，派发复核与快照聚合看到同一状态。
        var grants                = new GrantRegistry();
        // 文件工具与 Shell 的统一资源访问策略：权限系统保护路径（用户配置、共享 trust.json、
        // 会话存储与沙箱组件）与可信附加根集中分类；保护根集合与 CLI 取超集（B7），
        // trust.json 尚未由 CLI 创建时按路径形态保护（将来落盘即受保护）。
        // 与 CLI 共用应用层宿主管理路径清单，常驻包缓存和工具目录继续按运行时根分类。
        var permissionSystemRoots = new List<string>
        {
            userPath, trustPath, rulesDirectory, directory, provisionLeaseDirectory
        };
        if (sandboxComponents is not null)
        {
            if (resolvedSandboxComponents?.Setup.CandidatePath is { } setupPath)
                permissionSystemRoots.Add(setupPath);
            if (resolvedSandboxComponents?.Runner.CandidatePath is { } runnerPath)
                permissionSystemRoots.Add(runnerPath);
            permissionSystemRoots.AddRange(SandboxProtectedPathsStore.GetApplicationProtectedPaths(sandboxComponents));
        }

        // 应用层分类只消费可信配置；沙箱工具在冻结计划前必须完成同一配置的实际组合。
        var resourcePolicy = new ResourceAccessPolicy(root,
                                                      user.Settings?.WindowsSandbox?.AdditionalReadRoots,
                                                      user.Settings?.WindowsSandbox?.AdditionalWriteRoots,
                                                      permissionSystemRoots : permissionSystemRoots,
                                                      sandboxRuntimeRoots : sandboxConfigured
                                                          ? WindowsSandboxComposer.DeriveRuntimeWriteRoots(
                                                           user.Settings?.WindowsSandbox)
                                                          : null,
                                                      standingTrust : standingTrust);
        // 组合授权指纹守卫：捕获组合实际消费的可信配置指纹，并注入同一函数的取值器——
        // 每次发送/派发前重读该配置重算，失配或取值失败即撤销授权并闩死会话（快照失效机制，
        // 独立于审批模式切换与 NeedsInspection）。
        var compositionGuard = new PermissionCompositionGuard(
                                                              PermissionCompositionFingerprint.Compute(sandboxSettings,
                                                                  user.Settings?.Permissions,
                                                                  user.Settings?.Network, root,
                                                                  sandboxConfigured,
                                                                  baselineProtectedPaths,
                                                                  user.Settings?.SessionStoreDirectory,
                                                                  _appBaseDirectory),
                                                              PermissionCompositionFingerprint.CreateEvaluator(userPath,
                                                                  root, sandboxConfigured,
                                                                  baselineProtectedPaths,
                                                                  true,
                                                                  _appBaseDirectory));
        // 常设信任只来自可信用户设置与显式确认记录：Confirmed 之外联网与附加写根写一律逐次审批；
        // 常设网络 restricted 时网络申请恒逐次审批，写根确认不复用为网络免审批。
        // 启用沙箱时准备阶段先组合成功才产出可授权的冻结计划；禁用时拒绝沙箱进程执行。
        var permissions = new PermissionEngine(root,
                                               workspaceReadOnly : () => access.IsReadOnly,
                                               standingTrust : standingTrust,
                                               sandboxExecutionAvailable : sandboxConfigured,
                                               standingNetworkEnabled : standingNetworkEnabled,
                                               resourcePolicy : resourcePolicy,
                                               grantRegistry : grants,
                                               frozenScopeReader : FrozenCapabilityScopeReader.FromPreparation,
                                               commandRules : commandRules);
        DesktopWorkspaceCoordinator? repair = null;
        if (sandboxComponents is not null && sandboxSettings is { } aclSandboxSettings)
        {
            var grantProtected = new List<string>
            {
                userPath, rulesDirectory, directory, sandboxComponents.SandboxHome
            };
            if (resolvedSandboxComponents?.Setup.CandidatePath is { } setupPath)
                grantProtected.Add(setupPath);
            if (resolvedSandboxComponents?.Runner.CandidatePath is { } runnerPath)
                grantProtected.Add(runnerPath);
            var grant = new ProcessWorkspaceAclGrant(grantProtected,
                                                     [root, .. aclSandboxSettings.AdditionalWriteRoots],
                                                     aclSandboxSettings,
                                                     _appBaseDirectory);
            var services = new DesktopWorkspaceRepairServices(async token =>
            {
                if (!await grant.CanChangePermissionsAsync(access.Identity, token).ConfigureAwait(false)) return false;
                await grant.PrepareWithoutElevationAsync(access.Identity, token).ConfigureAwait(false);
                return true;
            }, grant, async token =>
            {
                if (!await grant.IsReadyAsync(access.Identity, token).ConfigureAwait(false))
                    throw new InvalidOperationException("工作区沙箱权限仍未就绪。");
            }, () => grant.ValidatePreparationScope(access.Identity),
               token => WorkspaceAclInheritance.InspectWorkspaceForRequiredSidsAsync(access.Identity,
                                                                                     sandboxComponents.SandboxHome,
                                                                                     token));
            repair = new DesktopWorkspaceCoordinator(access.Identity, services, state =>
                                                         events(new DesktopEvent("workspace-repair", null,
                                                                    WorkspaceRepair : state)));
        }

        var              workspace      = new Workspace(root, true);
        ChatSessionHost? permissionHost = null;
        var routedApprovals = new DesktopAutoApprovalProvider(approvals, () => permissions.ApprovalMode,
                                                              token => CreateReviewerAsync(permissionHost!, token),
                                                              () => ReviewContext(permissionHost!, permissions),
                                                              text => events(new DesktopEvent("state", null, text)),
                                                              () => TimeSpan.FromSeconds(permissionHost!
                                                                 .EffectiveModelTimeouts
                                                                 .ApprovalTimeoutSeconds));
        var hostShell = new ShellTool(workspace, config.DefaultToolTimeoutSeconds, secrets,
                                      executionPolicy : ProcessExecutionPolicy.Host());
        PermissionShellTool shellRouter;
        Func<CancellationToken, ValueTask<bool>>? stdioSandboxReady = null;
        if (sandboxSettings is { Enabled: true })
        {
            // 两个作用域共用就绪门。必须先组合包含规则目录保护的沙箱，才能冻结进程计划。
            (shellRouter, stdioSandboxReady) = CreateDeferredSandboxShell(rulesDirectory, hostShell, (readyRulesDirectory, token) =>
            {
                foreach (var writeRoot in sandboxSettings.AdditionalWriteRoots)
                    SessionStorePaths.EnsureOutsideWorkspace(directory, writeRoot, "settings.sessionStoreDirectory");
                SandboxBaselineReadProtection? baseline;
                if (BaselineReadProtectionOverride is { } planner)
                {
                    // internal 测试钩子：计划并非来自真实规划调用，TopLevel 诊断事件不适用。
                    baseline = planner(token);
                }
                else
                {
                    // 正常生产入口走顶层读根规划：只枚举 profile 直接子项一层，诊断事件由
                    // 规划器自带（baseline-top-level）；顶层枚举或簿记协调失败时准备失败
                    // （fail-closed），命令保持未启动。
                    string[] protectedReadPaths = [.. baselineProtectedPaths, readyRulesDirectory];
                    baseline = WindowsSandboxComposer.PlanBaselineReadProtectionTopLevel(protectedReadPaths, directory,
                                                                                         sandboxSettings, token);
                }

                token.ThrowIfCancellationRequested();
                var sandbox = WindowsSandboxComposer.Compose(compositionSettings ?? sandboxSettings, root, secrets,
                                                             user.Settings?.Network, baseline, permissionSystemPaths,
                                                             _appBaseDirectory);
                EnsureCommandRulesReadProtection(sandbox.Policy, readyRulesDirectory);
                token.ThrowIfCancellationRequested();
                var backend = repair is null ? sandbox.Backend : new DesktopWorkspaceBackend(sandbox.Backend, repair);
                return CreateWorkspaceShellTool(workspace, config.DefaultToolTimeoutSeconds, backend, sandbox,
                                                grants, permissionSystemPaths);
            });
        }
        else
        {
            var restrictedShell = CreateWorkspaceShellTool(workspace, config.DefaultToolTimeoutSeconds,
                                                          new HostProcessBackend(secrets), null, grants,
                                                          permissionSystemPaths);
            shellRouter = new PermissionShellTool(restrictedShell, hostShell);
        }

        // 外部 MCP 工具：权限引擎与工作区访问状态就是本宿主实际派发所用的实例；连接设置取自本次组合读取的
        // 同一份用户配置文件，每次发现与每次派发前重新读取。可见诊断经会话事件通道交给桌面。
        var mcpTools = new McpToolProvider(permissions, access, new UserConfigMcpSettingsSource(userPath),
                                           diagnostics : sink);
        ITool[] toolSet =
        [
            new ListFilesTool(workspace, resourcePolicy : resourcePolicy),
            new SearchTextTool(workspace, resourcePolicy : resourcePolicy),
            new ReadFileTool(workspace, resourcePolicy : resourcePolicy),
            new ApplyPatchTool(workspace, resourcePolicy),
            new EditFileTool(workspace, resourcePolicy),
            new WriteFileTool(workspace, resourcePolicy),
            // 路由只按 executionScope：host 是显式 Level 3 申请，权限模式不再参与工具路由。
            shellRouter,
            new ListCommandRulesTool(commandRules, root),
            new ManageCommandRulesTool(commandRules, root)
        ];
        var tools = new ToolRegistry(toolSet.Select(tool => access.Guard(() => tool)));
        var options = new AgentOptions
        {
            Model                     = config.Model,
            MaxAgentSteps             = config.MaxAgentSteps,
            EnableWorkItems           = true,
            Budget                    = user.Settings?.RunBudget ?? new RunBudgetLimits(),
            DefaultToolTimeoutSeconds = config.DefaultToolTimeoutSeconds,
            Context = new ContextOptions
            {
                ContextWindowTokens       = config.ContextWindowTokens,
                ReservedOutputTokens      = config.ReservedOutputTokens,
                CompactionThresholdTokens = config.CompactionThreshold
            }
        };
        var identity     = new SessionModelIdentity(config.Model, config.Endpoint, config.ChatApi);
        var instructions = new ProjectInstructionLoader(new Workspace(root));

        IChatCompletionClient?          model        = null;
        SessionContentIncrementalStore? contentStore = null;
        SessionContentStoreWriter?      innerWriter  = null;
        ISessionStoreWriter?            writer       = null;
        FileStream?                     lockStream   = null;
        ChatSessionHost?                host         = null;
        try
        {
            if (request.SessionId is { } sessionId)
            {
                var normalizedId = sessionId.ToLowerInvariant();
                PersistedSession snapshot;
                SessionStoreRuntimeResult? runtime = null;
                if (UseLegacyStoreForTests)
                {
                    var legacy = await SessionStoreWriter.OpenExistingAsync(directory, sessionId, secrets, cancellationToken,
                        SessionIndexUpdaterFor(directory).HandleBatchCommittedAsync).ConfigureAwait(false);
                    writer = legacy;
                    snapshot = legacy.LoadedSnapshot!;
                }
                else
                {
                    runtime = await SessionStoreRuntime
                                       .OpenExistingAsync(directory, cancellationToken, normalizedId)
                                       .ConfigureAwait(false);
                    if (runtime.IsReadOnly)
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.ReadOnly,
                            $"会话存储检测到旧目录变更（{runtime.Warning ?? SessionContentAccess.LegacyDriftWarning}），当前为只读模式，禁止续聊写入。");

                    lockStream = SessionContentIsolatedRuntime.AcquireSessionLock(
                        runtime.Database.StoreDirectory, normalizedId);
                    snapshot = await SessionContentIsolatedRuntime
                                        .ReadPersistedSessionAsync(runtime.Database, normalizedId, cancellationToken)
                                        .ConfigureAwait(false);
                }
                // 会话沿用保存的系统提示；应用升级不改变历史指令，当前权限由执行引擎独立约束。
                var systemPrompt = snapshot.Conversation?.Messages.FirstOrDefault()?.Content ??
                                   WorkspacePrompts.Current;
                var restored = SessionResume.Restore(snapshot, root, systemPrompt, options.Context);
                if (writer is SessionStoreWriter legacyWriter)
                    await SessionProjectBinding.BindRestoredAsync(directory, restored.Session, legacyWriter, cancellationToken)
                                               .ConfigureAwait(false);
                else
                {
                    await SessionStoreRuntimeOrganization
                         .BindRestoredAsync(runtime!.Database, restored.Session, cancellationToken)
                         .ConfigureAwait(false);
                    contentStore = new SessionContentIncrementalStore(runtime!.Database);
                    innerWriter  = await SessionContentStoreWriter
                                        .OpenExistingAsync(contentStore, normalizedId, secrets, ownsStore : true,
                                                           cancellationToken)
                                        .ConfigureAwait(false);
                    writer = new SessionContentLockedWriter(innerWriter, lockStream!);
                }
                var     saved       = restored.Session.ModelSelection;
                // 旧日志允许没有选择记录；宿主接管前按初始模型定位，缺失强度保持未知。
                var     savedModel  = saved?.Model ?? restored.Session.InitialModel;
                var     savedEffort = saved?.ReasoningEffort;
                var     target      = FindTarget(user, saved, savedModel);
                string? reason      = null;
                if (!request.Reselect && target is { } resolved)
                    try
                    {
                        model = CreateClient(ConfigFor(config, resolved.Profile, resolved.Model),
                                             resolved.Profile, user.Settings?.Network,
                                             user.Settings?.ModelTimeouts);
                    }
                    catch (Exception ex) when (ex is ConfigException or InvalidOperationException)
                    {
                        reason = Redact(ex.Message);
                    }

                // 客户端按当前目录构造，接管后先提交配置刷新；提交前不发送任何历史。
                host = new ChatSessionHost(restored.Session, restored.Context,
                                           options with
                                           {
                                               Model = savedModel.ModelId,
                                               Context = saved is null ? options.Context : saved.Context,
                                               ReasoningEffort = savedEffort
                                           }, model, tools, systemPrompt, permissions, routedApprovals,
                                           sink,
                                           sessionWriter : writer, needsInspection : restored.NeedsInspection,
                                           instructionLoader : instructions, knownSecrets : secrets,
                                           modelTimeouts : user.Settings?.ModelTimeouts,
                                           compositionGuard : compositionGuard, mcpTools : mcpTools)
                {
                    EnsureMcpStdioSandboxReadyAsync = approvalChanged is null ? null : StdioSandboxReadinessOverride ?? stdioSandboxReady
                };
                // 目标缺失或显式重选时保持未绑定，历史仍可浏览；缺失由选择器状态提示，不向对话追加错误。
                if (!request.Reselect && target is not null)
                {
                    if (model is null)
                        await events(new DesktopEvent("error", null, "模型配置暂不可用，请检查配置后重试。" + reason))
                           .ConfigureAwait(false);
                    else
                        try
                        {
                            await ChangeAsync(host, target.Value.Profile, target.Value.Model,
                                              CurrentEffort(savedEffort, target.Value.Model),
                                              host.Session.ModelSelection!.Revision, cancellationToken, model,
                                              user.Settings?.Network, user.Settings?.ModelTimeouts)
                               .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is ConfigException or InvalidOperationException)
                        {
                            await events(new DesktopEvent("error", null,
                                                          "模型配置暂不可用，请检查配置后重试。" + Redact(ex.Message)))
                               .ConfigureAwait(false);
                        }
                }
            }
            else
            {
                config = SelectConfig(config, user, request);
                var profileName = request.ProfileName ?? resolution?.ProfileName;
                var profile     = user.Profiles.SingleOrDefault(item => item.Name == profileName);
                model = CreateClient(config, profile, user.Settings?.Network, user.Settings?.ModelTimeouts);
                options = options with
                {
                    Model = config.Model,
                    Context = options.Context! with { ContextWindowTokens = config.ContextWindowTokens }
                };
                identity = new SessionModelIdentity(config.Model, config.Endpoint, config.ChatApi);
                var selected = profile?.Models.SingleOrDefault(item => item.Id == config.Model);
                options = options with
                {
                    ReasoningEffort = request.EffortSpecified ? request.Effort : selected?.DefaultReasoningEffort
                };
                if (options.ReasoningEffort is { } level && selected?.ReasoningEfforts?.Contains(level) != true)
                    throw new InvalidOperationException("所选模型未声明该推理强度。");
                var credentialRoute =
                    CredentialRoute.Describe(profile?.Name, config.ApiKeyEnvironmentVariable,
                                             config.ApiKeyCredentialTarget);
                var networkRoute = NetworkRouteResolver.Resolve(user.Settings?.Network, profile?.Network);
                var initial      = await instructions.LoadAsync(null, [], cancellationToken).ConfigureAwait(false);
                var runtime = UseLegacyStoreForTests ? null : await SessionStoreRuntime.OpenOrInitializeAsync(directory, cancellationToken)
                                                       .ConfigureAwait(false);
                if (runtime?.IsReadOnly == true)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.ReadOnly,
                        $"会话存储检测到旧目录变更（{runtime.Warning ?? SessionContentAccess.LegacyDriftWarning}），当前为只读模式，禁止新建会话。");

                Project? project = null;
                if (request.ProjectAssignmentState != SessionProjectAssignmentState.NoProject)
                {
                    project = runtime is null
                        ? await SessionProjectBinding.GetProjectAsync(directory, root, cancellationToken).ConfigureAwait(false)
                        : await SessionStoreRuntimeOrganization
                                   .GetOrCreateProjectAsync(runtime.Database, root, null, cancellationToken)
                                   .ConfigureAwait(false);
                    if (request.ProjectId is { } expectedProject && expectedProject != project.Id)
                        throw new InvalidOperationException("项目归属已改变，请刷新项目后重试。");
                }
                else if (request.ProjectId is not null)
                {
                    throw new InvalidOperationException("无项目会话不能同时携带项目 ID。");
                }

                var assignmentState = project is null
                    ? SessionProjectAssignmentState.NoProject
                    : SessionProjectAssignmentState.Project;
                var session = new ChatSession(Guid.NewGuid().ToString("N"), root, identity, null, project?.Id,
                                              assignmentState);
                var context = new ConversationContext(options.Context);
                context.Append(ChatMessage.System(WorkspacePrompts.Current));
                if (runtime is null)
                    writer = new SessionStoreWriter(directory, session.Id, secrets,
                                                    SessionIndexUpdaterFor(directory).HandleBatchCommittedAsync);
                else
                {
                    contentStore = new SessionContentIncrementalStore(runtime.Database);
                    writer = SessionContentIsolatedRuntime.CreateLockedWriter(contentStore, session.Id, secrets, ownsStore : true);
                    await SessionStoreRuntimeOrganization.SetPlacementAsync(runtime.Database, session.Id, project?.Id,
                                                                             cancellationToken).ConfigureAwait(false);
                }
                host = new ChatSessionHost(session, context, options, model, tools, WorkspacePrompts.Current,
                                           permissions, routedApprovals, sink, sessionWriter : writer,
                                           instructionLoader : instructions, initialInstructions : initial,
                                           knownSecrets : secrets, credentialRoute : credentialRoute,
                                           modelTimeouts : user.Settings?.ModelTimeouts,
                                           compositionGuard : compositionGuard, mcpTools : mcpTools)
                {
                    EnsureMcpStdioSandboxReadyAsync = approvalChanged is null ? null : StdioSandboxReadinessOverride ?? stdioSandboxReady
                };
                await host.ChangeModelAsync(new SessionModelBinding(identity, model!, options.Context,
                                                                    options.ReasoningEffort,
                                                                    credentialRoute, profile?.Name,
                                                                    selected?.ReasoningEfforts, false,
                                                                    NetworkRouteResolver.BindingIdentity(networkRoute),
                                                                    user.Settings?.ModelTimeouts)
                {
                    SupportsImageInput = selected?.SupportsImageInput == true
                },
                                            cancellationToken).ConfigureAwait(false);
                _networkRoutes.Add(host, networkRoute);
            }

            permissionHost = host;
            if (host.Session.PermissionMigrationPending)
            {
                await host.ConfirmPermissionMigrationAsync(SessionApprovalMode.HumanApproval, cancellationToken)
                          .ConfigureAwait(false);
            }
            else if (host.Session.PermissionSelectionV2 is null && host.Session.PermissionSelection is null)
            {
                // 全新会话采用请求或可信默认；旧会话自动迁移为人工审批，已有 /2 选择保持不变。
                var requested = request.PermissionMode ??
                                user.Settings?.Permissions?.DefaultApprovalMode ??
                                SessionApprovalMode.HumanApproval;
                await host.ChangeApprovalModeAsync(requested, cancellationToken).ConfigureAwait(false);
            }

            ConfigureImageAssistance(host, user, approvals);
            var desktop = new DesktopSession(host, approvals,
                                             (profile, modelId, effort, revision, token) =>
                                                 ChangeAsync(host, profile, modelId, effort, revision, token),
                                             token => RefreshCurrentAsync(host, approvals, token), repair,
                                             generateTitle : _modelFactory is null || _titleModelFactory is not null
                                                 ? token => GenerateTitleAsync(host, events, token)
                                                 : null);
            host.TurnCompleted += desktop.RequestTitleGeneration;
            return desktop;
        }
        catch
        {
            // 已构造宿主拥有 writer、store、锁与客户端；未构造时按创建进度逐层释放。
            if (host is not null)
            {
                host.Dispose();
            }
            else
            {
                if (writer is not null)
                {
                    writer.Dispose();
                }
                else if (innerWriter is not null)
                {
                    innerWriter.Dispose();
                    lockStream?.Dispose();
                }
                else
                {
                    contentStore?.Dispose();
                    lockStream?.Dispose();
                }

                (model as IDisposable)?.Dispose();
            }

            throw;
        }
    }

    /// <summary>
    ///     <para>按生产组合结果构建工作区 Shell；活动能力快照、沙箱身份上下文与 C1 实例路径成对注入。</para>
    ///     <para>
    ///         Builds the workspace Shell from production composition, injecting the active-capability
    ///         snapshot, the sandbox identity context, and the C1 instance paths together.
    ///     </para>
    /// </summary>
    /// <param name="permissionSystemPaths">
    ///     <para>
    ///         C1 权限系统实例路径（用户配置、共享信任文件与会话存储目录）；grant 写根与之双向重叠
    ///         在 Prepare 期 fail-closed。
    ///     </para>
    ///     <para>
    ///         The C1 permission-system instance paths (the user config, the shared trust file, and the
    ///         session-store directory); a grant write root overlapping one bidirectionally fails closed
    ///         at Prepare.
    ///     </para>
    /// </param>
    internal ShellTool CreateWorkspaceShellTool(Workspace                workspace, int? timeoutSeconds,
                                                IProcessExecutionBackend backend,
                                                WindowsSandboxExecution? sandbox, GrantRegistry grants,
                                                IReadOnlyList<string>    permissionSystemPaths)
    {
        var grantContext = sandbox is null
            ? null
            : new SandboxGrantContext(sandbox.Policy, sandbox.Components, permissionSystemPaths);
        return new ShellTool(workspace, timeoutSeconds, _secrets,
                             processBackend : backend,
                             executionPolicy : sandbox?.ExecutionPolicy,
                             // 快照源仅在沙箱组合成功时接入：无身份形态下 source 会触发
                             // fail-closed 组合错误，而这里语义是"沙箱不可用"而非组合错误。
                             activeCapabilities : sandbox is null ? null : grants,
                             grantContext : grantContext);
    }

    /// <summary>
    ///     <para>
    ///         按已解析的会话存储目录取共享索引更新器：writer 每次可靠提交后增量推进列表索引，
    ///         索引故障不改变提交结果，由后台对账追平。
    ///     </para>
    ///     <para>
    ///         Returns the shared index updater for the resolved session-store directory: writers advance the list
    ///         index incrementally after every durable commit, and index faults never change commit outcomes —
    ///         background reconciliation catches up.
    ///     </para>
    /// </summary>
    private SessionIndexUpdater SessionIndexUpdaterFor(string directory) =>
        _sessionIndexUpdaters.GetOrAdd(directory,
                                       static resolved => new SessionIndexUpdater(new SessionIndexStore(resolved)));

    private IChatCompletionClient CreateClient(TinyHarnessConfig config, UserProfile? profile,
                                               NetworkSettings?  networkSettings,
                                               ModelTimeouts?    modelTimeouts = null, bool titleRequest = false)
    {
        var key = ApiKeyReader.Read(config.ApiKeyEnvironmentVariable, config.ApiKeyCredentialTarget, _credentials,
                                    profile?.Name)
               ?? throw new InvalidOperationException("没有可用的模型凭据，请重新选择模型或配置凭据引用。");
        _secrets[Guid.NewGuid().ToString("N")] = key;
        if (config.ApiKeyEnvironmentVariable.Length > 0) _secrets[config.ApiKeyEnvironmentVariable] = key;
        var factory = titleRequest ? _titleModelFactory : _modelFactory;
        return factory is null
            ? ModelClientFactory.Create(config.Model, config.Endpoint, key, config.ChatApi,
                                        networkSettings, profile?.Network, _credentials,
                                        modelTimeouts ?? ModelTimeouts.Default)
            : factory(config, key);
    }

    private static string Route(UserProfile profile) =>
        CredentialRoute.Describe(profile.Name, profile.ApiKeyEnvironmentVariable, profile.ApiKeyCredentialTarget);

    private static TinyHarnessConfig ConfigFor(TinyHarnessConfig config, UserProfile profile, UserProfileModel model) =>
        config with
        {
            Model = model.Id, Endpoint = profile.Endpoint, ChatApi = profile.ChatApi,
            ContextWindowTokens = model.ContextWindowTokens,
            ApiKeyCredentialTarget = profile.ApiKeyCredentialTarget,
            ApiKeyEnvironmentVariable = profile.ApiKeyEnvironmentVariable
        };

    private async Task<SessionModelSelection> ChangeAsync(ChatSessionHost host, string profileName, string modelId,
                                                          ModelReasoningEffort? effort, long revision,
                                                          CancellationToken token)
    {
        var user = await UserConfigStore.LoadAsync(_userConfigPath ?? UserConfigStore.DefaultFilePath(), token)
                                        .ConfigureAwait(false);
        var profile = user.Profiles.SingleOrDefault(item => item.Name == profileName) ??
                      throw new InvalidOperationException("供应商已不存在。");
        var model = profile.Models.SingleOrDefault(item => item.Id == modelId) ??
                    throw new InvalidOperationException("模型已不存在。");
        return await ChangeAsync(host, profile, model, effort, revision, token,
                                 networkSettings : user.Settings?.Network,
                                 modelTimeouts : user.Settings?.ModelTimeouts).ConfigureAwait(false);
    }

    private async Task<SessionModelSelection> ChangeAsync(
        ChatSessionHost  host, UserProfile profile, UserProfileModel model, ModelReasoningEffort? effort,
        long             revision, CancellationToken token, IChatCompletionClient? preparedClient = null,
        NetworkSettings? networkSettings = null, ModelTimeouts? modelTimeouts = null)
    {
        if (effort is { } level && model.ReasoningEfforts?.Contains(level) != true)
            throw new InvalidOperationException("模型未声明该强度。");
        if (string.IsNullOrWhiteSpace(profile.Endpoint)) throw new InvalidOperationException("请先配置供应商 Endpoint。");
        var current              = host.Session.ModelSelection!;
        var networkRoute         = NetworkRouteResolver.Resolve(networkSettings, profile.Network);
        var networkRouteIdentity = NetworkRouteResolver.BindingIdentity(networkRoute);
        var context = (current.Context ?? new ContextOptions()) with
        {
            ContextWindowTokens = model.ContextWindowTokens
        };
        // 本次组合实际采用的超时策略：与当前绑定不同时禁止快速复用，必须构造携带新策略的客户端。
        var effectiveTimeouts = modelTimeouts ?? ModelTimeouts.Default;
        if (host.HasModelBinding &&
            current.Revision            == revision &&
            current.Model.ModelId       == model.Id &&
            current.Model.Endpoint      == profile.Endpoint &&
            current.Model.ChatApi       == profile.ChatApi &&
            current.CredentialRoute     == Route(profile) &&
            current.ProfileHint         == profile.Name &&
            current.Context             == context &&
            host.SupportsImageInput     == model.SupportsImageInput &&
            host.EffectiveModelTimeouts == effectiveTimeouts &&
            (current.ReasoningCapabilities ?? []).SequenceEqual(model.ReasoningEfforts ?? []) &&
            _networkRoutes.TryGetValue(host, out var previousRoute) && previousRoute == networkRoute)
            return await host.ChangeReasoningEffortAsync(effort, token, model.ReasoningEfforts,
                                                         revision).ConfigureAwait(false);
        var client = preparedClient ??
                     CreateClient(ConfigFor(new TinyHarnessConfig { WorkspaceRoot = host.Session.WorkspaceRoot },
                                            profile, model), profile, networkSettings, modelTimeouts);
        var candidate = new SessionModelBinding(new SessionModelIdentity(model.Id, profile.Endpoint, profile.ChatApi),
                                                client,
                                                context, effort, Route(profile), profile.Name, model.ReasoningEfforts,
                                                preparedClient is null, networkRouteIdentity, effectiveTimeouts)
        {
            SupportsImageInput = model.SupportsImageInput
        };
        try
        {
            var selection = await host.ChangeModelAsync(candidate, token, revision).ConfigureAwait(false);
            _networkRoutes.Remove(host);
            _networkRoutes.Add(host, networkRoute);
            return selection;
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>发送前按原供应商和模型刷新绑定；目标缺失时保留草稿并要求重选，刷新失败不发送。</para>
    ///     <para>
    ///         Refreshes the binding for the same provider and model before sending; missing targets require re-selection
    ///         and failed refreshes prevent sending.
    ///     </para>
    /// </summary>
    private async Task RefreshCurrentAsync(ChatSessionHost host, DesktopApprovalProvider approvals, CancellationToken token)
    {
        var user = await UserConfigStore.LoadAsync(_userConfigPath ?? UserConfigStore.DefaultFilePath(), token)
                                        .ConfigureAwait(false);
        EnsurePermissionConfigConfirmed(user);
        ConfigureImageAssistance(host, user, approvals);
        var current = host.Session.ModelSelection!;
        // 无目录归属的项目配置仍沿用原路径，不擅自绑定目录中的同名模型。
        if (current.CredentialRoute is null) return;
        if (current.ProfileHint is null && current.CredentialRoute.StartsWith('|')) return;
        var target = FindTarget(user, current, current.Model) ??
                     throw new InvalidOperationException("当前供应商或模型已不存在，请重新选择模型后发送。");
        await ChangeAsync(host, target.Profile, target.Model, CurrentEffort(current.ReasoningEffort, target.Model),
                          current.Revision, token, networkSettings : user.Settings?.Network,
                          modelTimeouts : user.Settings?.ModelTimeouts).ConfigureAwait(false);
    }

    private void ConfigureImageAssistance(ChatSessionHost host, UserConfig user, DesktopApprovalProvider approvals) =>
        host.ConfigureImageAssistance(user, approvals.PromptImageObservationAsync, _credentials,
                                      registerScopedSecret: secret => new ScopedKnownCredential(_secrets, secret));

    private static void EnsurePermissionConfigConfirmed(UserConfig user)
    {
        if (user.Settings?.Permissions?.PendingMigration == true)
            throw new InvalidOperationException("旧权限配置尚未确认迁移，请先在设置中确认权限配置迁移。");
    }

    private static ModelReasoningEffort? CurrentEffort(ModelReasoningEffort? saved, UserProfileModel model) =>
        saved is null || model.ReasoningEfforts?.Contains(saved.Value) == true ? saved : model.DefaultReasoningEffort;

    /// <summary>
    ///     <para>按供应商名和模型 ID 定位当前目录项；无供应商信息的旧日志仅允许唯一身份匹配。</para>
    ///     <para>
    ///         Locates the current catalog entry by provider name and model ID; legacy logs without a provider require a
    ///         unique identity match.
    ///     </para>
    /// </summary>
    internal static (UserProfile Profile, UserProfileModel Model)? FindTarget(
        UserConfig user, SessionModelSelection? saved, SessionModelIdentity identity) =>
        saved?.GetProfileName() is { } name
            ? ModelCatalogLookup.FindByName(user.Profiles, name, identity.ModelId)
            : ModelCatalogLookup.FindUniqueByIdentity(user.Profiles, identity);

    private static TinyHarnessConfig SelectConfig(TinyHarnessConfig     config, UserConfig user,
                                                  DesktopSessionRequest request)
    {
        if (request.ProfileName is null) return config;
        var profile = user.Profiles.SingleOrDefault(profile => profile.Name == request.ProfileName)
                   ?? throw new InvalidOperationException("所选提供方已不在用户配置中。");
        var selected = profile.Models.SingleOrDefault(model => model.Id == request.ModelId)
                    ?? throw new InvalidOperationException("所选模型已不在用户配置中。");
        return ConfigFor(config, profile, selected);
    }
}

/// <summary>
///     <para>
///         把宿主事件投影成桌面事件，同时作为 MCP 可见诊断的出口：诊断经同一事件通道以
///         <c>mcp-diagnostic</c> 事件交给桌面，文本沿用诊断脱敏。
///     </para>
///     <para>
///         Projects host events into desktop events and doubles as the exit for visible MCP diagnostics: a diagnostic
///         reaches the desktop as an <c>mcp-diagnostic</c> event on the same event channel, its text passing through
///         the diagnostic redaction.
///     </para>
/// </summary>
internal sealed class DesktopEventSink(
    Func<DesktopEvent, ValueTask>       publish,
    IReadOnlyDictionary<string, string> secrets,
    bool                                includeReasoning) : IHostEventSink, IMcpDiagnosticSink
{
    private readonly DisplaySecretRedactor _diagnostics = new(secrets);
    public           bool                  IncludeReasoningText => includeReasoning;
    bool IHostEventSink.IncludeToolPreviews => true;

    /// <summary>
    ///     <para>
    ///         接收一条 MCP 可见诊断：需要让用户看到的才发布为 <c>mcp-diagnostic</c> 事件，派发与单纯成功不上屏。
    ///         诊断出口必须同步返回且不得抛出，而事件通道是异步的，所以这里只启动发布并在后台观察结果；
    ///         通道自身的故障不得改变任何工具调用的结局，该诊断随之丢弃。
    ///     </para>
    ///     <para>
    ///         Receives one visible MCP diagnostic: only what the user needs to see is published as an
    ///         <c>mcp-diagnostic</c> event, while a dispatch and a plain success stay off screen. A diagnostic sink must
    ///         return synchronously and never throw while the event channel is asynchronous, so this only starts the
    ///         publication and observes it in the background; a failure of the channel itself must not change any tool
    ///         call outcome and the diagnostic is dropped.
    ///     </para>
    /// </summary>
    public void Report(McpDiagnostic diagnostic)
    {
        ValueTask publication;
        try
        {
            if (McpDiagnosticDisplay.Describe(diagnostic) is not { } text) return;
            publication = publish(new DesktopEvent("mcp-diagnostic", null, _diagnostics.Redact(text)));
        }
        catch (Exception)
        {
            // 诊断通道自身的故障不得向调用方传播。
            return;
        }

        if (!publication.IsCompletedSuccessfully) _ = ObserveAsync(publication.AsTask());
    }

    /// <summary>
    ///     <para>在后台等待已启动的诊断发布结束并吞掉它的失败，不让异常逃逸到无人观察的任务。</para>
    ///     <para>
    ///         Awaits the started diagnostic publication in the background and swallows its failure so no exception
    ///         escapes into an unobserved task.
    ///     </para>
    /// </summary>
    private static async Task ObserveAsync(Task publication)
    {
        try
        {
            await publication.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 诊断已丢弃；工具调用的结局不受影响。
        }
    }

    public async ValueTask PublishAsync(HostEvent @event, CancellationToken cancellationToken)
    {
        var display = @event.Kind switch
        {
            HostEventKind.ImageObservationChanged when @event.Payload is ImageObservationUpdate observation =>
                new DesktopEvent("image-observation", @event.RunId)
                {
                    ImageObservation = observation with { Message = _diagnostics.Redact(observation.Message) }
                },
            HostEventKind.AssistantTextDelta when @event.Payload is string text =>
                new DesktopEvent("text", @event.RunId, text),
            HostEventKind.AssistantReasoningDelta when @event.Payload is string text =>
                new DesktopEvent("reasoning", @event.RunId, text),
            HostEventKind.HistoryItemCompleted when @event.Payload is SessionHistoryItem item =>
                new DesktopEvent("history", @event.RunId, History : item),
            HostEventKind.RunStarted => new DesktopEvent("state", @event.RunId, "运行中"),
            HostEventKind.RunControlChanged when @event.Payload is string state =>
                new DesktopEvent("state", @event.RunId, state),
            HostEventKind.ModelRequestStarted when @event.Payload is ModelRequestProgress started =>
                new DesktopEvent("model-request", @event.RunId)
                {
                    ModelRequest = ProjectModelRequest(started, false)
                },
            HostEventKind.ModelRequestActivity when @event.Payload is ModelRequestProgress activity =>
                new DesktopEvent(activity.PreviewOnly ? "tool-preview" : "model-request", @event.RunId)
                {
                    ModelRequest = ProjectModelRequest(activity, false)
                },
            HostEventKind.ModelRequestWaiting when @event.Payload is ModelRequestProgress waiting =>
                new DesktopEvent("model-request", @event.RunId)
                {
                    ModelRequest = ProjectModelRequest(waiting, false)
                },
            HostEventKind.ModelRequestFinished when @event.Payload is ModelRequestProgress finished =>
                new DesktopEvent("model-request", @event.RunId)
                {
                    ModelRequest = ProjectModelRequest(finished, true)
                },
            HostEventKind.ModelRequestStarted => new DesktopEvent("state", @event.RunId, "等待模型响应"),
            HostEventKind.ModelRequestWaiting => new DesktopEvent("state", @event.RunId, "等待模型响应"),
            // 工具开始执行：透传只读展示投影，让桌面在落盘前就能显示“运行中”条目；底栏状态语义不变。
            // A call started executing: pass a read-only display projection so the desktop shows a running row before
            // the record lands; the bottom status wording is unchanged.
            HostEventKind.ToolStarted when @event.Payload is ToolPreparation preparation =>
                new DesktopEvent("tool-started", @event.RunId, "工具执行中", ToolStart: ProjectToolStart(preparation)),
            HostEventKind.ToolStarted => new DesktopEvent("state", @event.RunId, "工具执行中"),
            HostEventKind.RunError when @event.Payload is string error => new DesktopEvent("error", @event.RunId,
                _diagnostics.Redact(error)),
            HostEventKind.RunFinished => new DesktopEvent("state", @event.RunId, "正在保存"),
            _                         => null
        };
        if (display is not null) await publish(display).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         把开始执行的计划投影为桌面展示字段：参数与摘要经诊断脱敏，MCP 来源只保留脱敏后的服务与工具名，
    ///         endpoint、执行计划与授权约束一律不进入展示通道。
    ///     </para>
    ///     <para>
    ///         Projects a started plan into desktop display fields: arguments and summary pass the diagnostic redaction,
    ///         the MCP source keeps only the redacted server and tool names, and endpoints, execution plans and grant
    ///         constraints never enter the display channel.
    ///     </para>
    /// </summary>
    private DesktopModelRequestState ProjectModelRequest(ModelRequestProgress progress, bool isFinished) =>
        new(progress.RequestNumber,
            progress.SummaryRequest,
            progress.Phase,
            Math.Max(0, progress.ElapsedMilliseconds),
            progress.FirstStreamEventMilliseconds,
            progress.LastStreamEventMilliseconds,
            progress.PhaseStartedMilliseconds,
            progress.HasInterleavedToolCalls || string.IsNullOrWhiteSpace(progress.ActiveToolName)
                ? null
                : _diagnostics.Redact(progress.ActiveToolName),
            isFinished,
            progress.Outcome,
            progress.HasInterleavedToolCalls ? null : progress.ActiveToolStartedMilliseconds,
            Math.Max(0, progress.ObservedToolCallCount),
            progress.HasInterleavedToolCalls,
            progress.ToolCallTrackingOverflowed)
        {
            ToolPreview = progress.ToolPreview is { } call
                ? (call.Slot, call.Id, call.Name is null ? null : _diagnostics.Redact(call.Name))
                : null
        };

    private DesktopToolStart ProjectToolStart(ToolPreparation preparation)
    {
        var target = preparation.ExternalCallTarget;
        return new DesktopToolStart(
            preparation.CallId,
            preparation.ToolName,
            _diagnostics.Redact(preparation.Arguments.ToJsonString()),
            _diagnostics.Redact(preparation.Summary),
            preparation.Capability,
            target is null ? null : _diagnostics.Redact(target.ServerId),
            target is null ? null : _diagnostics.Redact(target.OriginalToolName));
    }
}
