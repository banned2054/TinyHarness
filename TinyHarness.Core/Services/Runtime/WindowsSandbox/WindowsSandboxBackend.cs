using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>定义沙箱后端各执行与清理阶段的独立期限。</para>
///     <para>Defines independent deadlines for sandbox execution and cleanup stages.</para>
/// </summary>
/// <remarks>
///     <para>
///         涵盖 refresh、spawn_ready、命令通信宽限、终止排空与 runner 回收。
///         取消后的清理不复用已取消的 token。
///     </para>
///     <para>
///         Covers refresh, spawn_ready, command communication grace, termination drain,
///         and runner reclamation. Cancellation cleanup never reuses an already-cancelled token.
///     </para>
/// </remarks>
public sealed record WindowsSandboxBackendLimits
{
    public static readonly WindowsSandboxBackendLimits Default = new();

    public TimeSpan RefreshTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     <para>
    ///         拒读刷新门的限时获取期限；默认须覆盖另一端最坏 refresh 时长（调用器默认 60s 超时 +
    ///         余量），超时按命令未启动 fail-closed。
    ///     </para>
    ///     <para>
    ///         The bounded acquisition deadline of the deny-read refresh gate; the default must cover
    ///         the other side's worst refresh duration (the invoker's default 60s timeout plus
    ///         margin), and a timeout fails closed with the command not started.
    ///     </para>
    /// </summary>
    public TimeSpan DenyReadRefreshGateTimeout { get; init; } = TimeSpan.FromSeconds(90);

    public TimeSpan SpawnReadyTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    ///     <para>命令超时后等待 runner 终态的额外宽限；命令超时由 runner 自行判定。</para>
    ///     <para>
    ///         Extra grace for the runner's verdict after the command timeout;
    ///         the runner enforces the command timeout itself.
    ///     </para>
    /// </summary>
    public TimeSpan CommunicationGrace { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan TerminationDrainTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan RunnerExitTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan TerminationKillGrace { get; init; } = TimeSpan.FromSeconds(5);

    internal TimeSpan TerminateWriteTimeout { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
///     <para>通过 Windows 沙箱 runner 的 v6 帧协议执行已准备的进程计划，失败时不回退宿主。</para>
///     <para>
///         Executes prepared process plans through the Windows sandbox runner's v6 frame protocol,
///         without falling back to the host on failure.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         启动前在按 home 键控的拒读刷新门内检查状态（生效在线时另查在线账户就绪；home 缺失走
///         无门预检路径保持 "not ready" 语义）并完成 [读簿记并集 → ACL 刷新]（门等待超时按命令
///         未启动 fail-closed）、加载凭据，并在同一键控门的再次限时获取内解析 capability SID
///         （get-or-create 与整表写回同另一端解析及门内 helper 的表写互斥；门等待超时按命令未启动
///         fail-closed），再创建私有桌面；spawn 网络与代理环境按生效网络填写，账户按生效网络选择。
///         生效在线时以 LOGON_WITH_PROFILE 加载在线账户 profile，使登录会话具备 schannel
///         客户端凭据；offline 不加载 profile。
///         退出码仅来自 exit 帧，超时标志独立保留；缺失终态不补造退出码。
///         运行期协议失败或回收无法确认时保留执行不确定性，停止后续工具。
///         命令启动前在拒读刷新门外解析槽位主体并获取有界池租约，随后在最终 home 门内、spawn 之前无条件复核
///         当前部署主体与租约主体（普通与 C2 同路径）；可写执行把槽位 capability SID 追加到 <c>cap_sids</c>
///         末尾（ReadOnly 绝不追加），spawn 前统一校验槽位契约；每个租约按普通/严格进程树策略恰好终结一次，
///         证据不足一律保留该槽位。
///     </para>
///     <para>
///         Before launch, the backend checks readiness inside the home-keyed deny-read refresh gate
///         (plus online-account readiness whenever the effective network is online; a missing home
///         takes the ungated pre-check path keeping the "not ready" semantics) and completes
///         [bookkeeping union → ACL refresh] there (a gate-wait timeout fails closed with the command
///         not started), loads credentials, and resolves capability SIDs behind a second bounded
///         acquisition of the same keyed gate (the get-or-create plus whole-table write-back is
///         mutually exclusive with the other side's resolution and the helper's in-gate table
///         writes; a gate-wait timeout fails closed with the command not started), then creates a
///         private desktop; the spawn network and proxy environment follow the effective network,
///         which also selects the launch account. While online, the launch
///         loads the online account profile via LOGON_WITH_PROFILE so the logon session gains
///         schannel client credentials; offline launches load no profile.
///         Exit codes come only from exit frames;
///         timeout flags remain independent and missing verdicts never fabricate exit codes.
///         Runtime protocol failures or unconfirmed reclamation preserve execution uncertainty and stop subsequent tools.
///         Before launch the backend resolves the slot principals outside the deny-read refresh gate and acquires a
///         bounded-pool lease; inside the final home gate the current deployed principals are rechecked against the
///         lease before every spawn (ordinary and C2 alike), writable executions append the slot capability SID to the
///         end of <c>cap_sids</c> (ReadOnly never appends), the slot contract is validated once before spawn, and every
///         lease is finalized exactly once under the ordinary or strict process-tree policy, retaining the slot
///         whenever evidence is missing.
///     </para>
/// </remarks>
public sealed class WindowsSandboxBackend : IProcessExecutionBackend, IWorkspaceAclProblemNotifier
{
    private const ulong MaximumRunnerTimeoutMilliseconds = 4_294_967_294;

    private readonly Action<SecurityIdentifier> _allowNullDeviceAccess;
    private readonly SandboxCapabilitySidStore  _capabilitySidStore;

    private readonly WindowsSandboxComponents                                   _components;
    private readonly ISandboxCredentialSource                                   _credentialSource;
    private readonly Func<WindowsSandboxComponents, ISandboxCredentialSource>?  _credentialSourceFactory;
    private readonly ISandboxDenyReadRefreshGate                                _denyReadRefreshGate;
    private readonly ISandboxDesktopFactory                              _desktopFactory;
    private readonly Func<CancellationToken, Task<WindowsSandboxStatus>> _inspectOnlineAccount;
    private readonly IReadOnlyDictionary<string, string>                 _knownSecrets;
    private readonly WindowsSandboxBackendLimits                         _limits;
    private readonly SandboxIsolationPolicy                              _policy;
    private readonly IReadOnlyDictionary<string, string>                 _proxyEnvironment;
    private readonly Func<SandboxProcessTreeJob, int>                    _readActiveProcessCount;
    private readonly ISandboxRunnerLauncher                              _runnerLauncher;
    private readonly ISandboxSetupInvoker                                _setupInvoker;
    private readonly Func<string, ISandboxRuntimeTempSlotPool>           _slotPoolFactory;
    private readonly bool                                                _standingNetworkAccessEnabled;
    private readonly WindowsSandboxStateInspector                        _stateInspector;

    /// <summary>
    ///     <para>
    ///         每次执行重建槽位环境时叠加的可信覆盖层（含受管 NUGET_SCRATCH 默认值、Git 配置等）；与组合期冻结
    ///         环境同源，保证单次执行与策略规划不会漂移。工具根不在此层，由 <see cref="_toolsRoot" /> 单独追加。
    ///     </para>
    ///     <para>
    ///         The trusted override layer merged when the per-slot environment is rebuilt for every execution (the
    ///         managed NUGET_SCRATCH default, the Git configuration, and so on); it shares one source with the
    ///         composition-time frozen environment so execution and policy planning never drift. The tools root is
    ///         not part of this layer and is appended separately from <see cref="_toolsRoot" />.
    ///     </para>
    /// </summary>
    private readonly IReadOnlyDictionary<string, string> _slotEnvironmentExtras;

    /// <summary>
    ///     <para>旧构造形态下不会进入槽位环境的冻结目录键名。</para>
    ///     <para>Frozen directory key names omitted from the slot environment in the legacy construction shape.</para>
    /// </summary>
    private readonly IReadOnlyList<string> _legacyIgnoredSlotDirectoryKeys;

    /// <summary>
    ///     <para>
    ///         沙箱工具根；非空时按 spawn 语义追加到 PATH 末尾（不覆盖宿主 PATH）。null 表示本端不追加（旧构造
    ///         形态，冻结目标环境已自带完整 PATH）。
    ///     </para>
    ///     <para>
    ///         The sandbox tools root; when non-null it is appended to the end of PATH as at spawn (never replacing
    ///         the host PATH). Null means this side appends nothing (the legacy construction shape, whose frozen
    ///         target environment already carries a complete PATH).
    ///     </para>
    /// </summary>
    private readonly string? _toolsRoot;

    /// <summary>
    ///     <para>
    ///         显式 <c>SandboxTempRoot</c>；null 表示未配置，槽位环境把 TEMP/TMP 指向本次槽位可写目录。
    ///     </para>
    ///     <para>
    ///         The explicit <c>SandboxTempRoot</c>; null means unconfigured, and the slot environment points
    ///         TEMP/TMP at the slot's writable directory.
    ///     </para>
    /// </summary>
    private readonly string? _explicitSandboxTempRoot;

    /// <summary>
    ///     <para>
    ///         组合期受管 NuGet scratch key 目录；null 表示本端未启用受管 scratch（例如非 Windows 测试形态）。
    ///     </para>
    ///     <para>
    ///         The composition-time managed NuGet scratch key directory; null means this side has no managed scratch
    ///         (for example non-Windows test shapes).
    ///     </para>
    /// </summary>
    private readonly string? _nugetScratchRoot;

    /// <summary>
    ///     <para>
    ///         spawn 前受管 scratch 确保与校验：接收组合期 key 目录、本次执行的槽位主体、已解析的 <c>cap_sids</c> 与
    ///         "本令牌是否可写"标志，返回补齐后的 scratch 定义与本次 spawn 实际使用的完整 <c>cap_sids</c>；组合期
    ///         未启用受管 scratch（key 目录为 null）时不会调用。
    ///     </para>
    ///     <para>
    ///         The pre-spawn managed scratch ensure/validate step: receives the composition-time key directory, this
    ///         execution's slot principals, the already resolved <c>cap_sids</c>, and whether this token is writable,
    ///         and returns the repaired scratch definition plus the complete <c>cap_sids</c> this spawn actually uses;
    ///         it is never called when the composition did not enable managed scratch (a null key directory).
    ///     </para>
    /// </summary>
    private readonly Func<string, SandboxRuntimeTempSlotPrincipals, IReadOnlyList<string>, bool, Action?,
        SandboxManagedNuGetScratchSpawn> _ensureScratch;

    private readonly Func<SandboxProcessTreeJob, CancellationToken, Task> _confirmWholeTreeExit;

    /// <summary>
    ///     <para>测试注入的握手成功同步钩子；为 null 时不触发。</para>
    ///     <para>The test-injected handshake-succeeded synchronization hook; null means it is never invoked.</para>
    /// </summary>
    private readonly Action? _onHandshakeAccepted;

    /// <summary>
    ///     <para>测试注入的槽位主体解析器；为 null 时走真实的部署代感知解析路径。</para>
    ///     <para>
    ///         The test-injected slot principal resolver; null selects the real deployment-generation-aware resolution
    ///         path.
    ///     </para>
    /// </summary>
    private readonly Func<SecurityIdentifier, SandboxRuntimeTempSlotPrincipals>? _resolveSlotPrincipals;

    private readonly Action<SandboxRuntimeTempSlot, IReadOnlyList<SecurityIdentifier>> _validateSlot;

    private readonly Func<SandboxSetupPayload, CancellationToken, Task> _validateWriteAcls;

    private readonly Func<SandboxSetupPayload, CancellationToken, Task> _validateReadRootReadiness;

    /// <summary>
    ///     <para>非阻断写 ACL 检查发现问题时的通知回调；未设置时仅写诊断日志。</para>
    ///     <para>Notification callback when non-blocking write-ACL inspection finds a problem; logs only when unset.</para>
    /// </summary>
    Func<WorkspaceAclProblem, ValueTask>? IWorkspaceAclProblemNotifier.ReportAclProblem { get; set; }

    internal Func<WorkspaceAclProblem, ValueTask>? ReportAclProblem
    {
        get => ((IWorkspaceAclProblemNotifier)this).ReportAclProblem;
        set => ((IWorkspaceAclProblemNotifier)this).ReportAclProblem = value;
    }

    /// <summary>
    ///     <para>
    ///         旧构造形态（未提供 <c>slotEnvironmentExtras</c>）下从冻结目标环境派生槽位覆盖层时，被槽位接管的
    ///         用户目录键诊断；每条仅含键名、原因与迁移说明，绝不含环境值。旧构造形态的执行还会把迁移提示写入
    ///         调用方的 stderr 捕获器；显式提供覆盖层时为空且不产生提示。
    ///     </para>
    ///     <para>
    ///         Diagnostics for slot-owned user-directory keys ignored while deriving the slot override layer from
    ///         the frozen target environment in the legacy construction shape (no <c>slotEnvironmentExtras</c>).
    ///         Each entry carries only the key name, reason, and migration hint, never environment values. Legacy
    ///         executions also write the migration notice to the caller's stderr capture; an explicit layer produces
    ///         neither diagnostics nor a notice.
    ///     </para>
    /// </summary>
    public IReadOnlyList<string> LegacySlotEnvironmentDiagnostics { get; }

    /// <summary>
    ///     <para>
    ///         创建沙箱后端。<paramref name="slotEnvironmentExtras" /> 是单次执行按槽位重建环境时叠加的可信覆盖层
    ///         （受管 NUGET_SCRATCH 默认值、Git 配置等）。显式传入该层时按整键覆盖语义应用：它在槽位默认目录之后
    ///         覆盖，因此七个用户目录键（例如 TEMP）也可以由该层显式生效；未传入时由冻结目标环境派生 legacy
    ///         覆盖层（见 <see cref="LegacySlotEnvironmentExtras" />），并剔除七个槽位接管的用户目录键，让本次槽位
    ///         的默认目录生效。<paramref name="toolsRoot" /> 非空时在最终 PATH 末尾追加该工具根（显式 PATH 覆盖
    ///         优先，随后仍追加）；未提供时不追加。生产组合点必须显式传入覆盖层与工具根；漏传覆盖层时把冻结
    ///         环境里被采纳或忽略的键记录为诊断，忽略项还写入普通执行的 stderr 捕获器，并报告键名与迁移路径，并作为
    ///         <see cref="LegacySlotEnvironmentDiagnostics" /> 暴露给调用方，绝不静默丢弃调用方显式配置的目录覆盖。
    ///     </para>
    ///     <para>
    ///         Creates the sandbox backend. <paramref name="slotEnvironmentExtras" /> is the trusted override layer
    ///         merged when a single execution rebuilds its environment per slot (the managed NUGET_SCRATCH default,
    ///         Git configuration, and so on). A supplied layer applies as whole-key overrides: it overrides after the slot
    ///         default directories, so the seven user-directory keys (TEMP, for example) can take effect explicitly
    ///         from the layer. When the layer is omitted, the legacy override layer is derived from the frozen target
    ///         environment (see <see cref="LegacySlotEnvironmentExtras" />) and the seven slot-owned user-directory
    ///         keys are dropped so this slot's defaults apply. A non-null
    ///         <paramref name="toolsRoot" /> is appended to the end of the final PATH (an explicit PATH override leads
    ///         and still receives the append); when omitted nothing is appended. Production composition must pass both
    ///         explicitly; when the layer is omitted, adopted and ignored keys of the frozen environment are recorded
    ///         as diagnostics, and ignored keys are also written to the ordinary execution's stderr capture with their
    ///         names and a migration hint and exposed through <see cref="LegacySlotEnvironmentDiagnostics" />, so an
    ///         explicitly configured directory override is never dropped silently.
    ///     </para>
    /// </summary>
    public WindowsSandboxBackend(
        WindowsSandboxComponents                            components,
        SandboxIsolationPolicy                              policy,
        IReadOnlyDictionary<string, string>                 targetEnvironment,
        IReadOnlyDictionary<string, string>?                knownSecrets                 = null,
        ISandboxSetupInvoker?                               setupInvoker                 = null,
        ISandboxCredentialSource?                           credentialSource             = null,
        SandboxCapabilitySidStore?                          capabilitySidStore           = null,
        ISandboxDesktopFactory?                             desktopFactory               = null,
        ISandboxRunnerLauncher?                             runnerLauncher               = null,
        WindowsSandboxBackendLimits?                        limits                       = null,
        Action<SecurityIdentifier>?                         allowNullDeviceAccess        = null,
        Func<SandboxSetupPayload, CancellationToken, Task>? validateWriteAcls            = null,
        Func<SandboxSetupPayload, CancellationToken, Task>? validateReadRootReadiness    = null,
        bool                                                standingNetworkAccessEnabled = false,
        IReadOnlyDictionary<string, string>?                proxyEnvironment             = null,
        ISandboxDenyReadRefreshGate?                        denyReadRefreshGate          = null,
        IReadOnlyDictionary<string, string>?                slotEnvironmentExtras        = null,
        string?                                             explicitSandboxTempRoot      = null,
        string?                                             nugetScratchRoot             = null,
        string?                                             toolsRoot                    = null)
        : this(components, policy, targetEnvironment, knownSecrets, setupInvoker, credentialSource,
               capabilitySidStore, desktopFactory, runnerLauncher, limits, allowNullDeviceAccess,
               validateWriteAcls, validateReadRootReadiness, standingNetworkAccessEnabled, proxyEnvironment,
               null, denyReadRefreshGate, slotEnvironmentExtras : slotEnvironmentExtras,
               explicitSandboxTempRoot : explicitSandboxTempRoot, nugetScratchRoot : nugetScratchRoot,
               toolsRoot : toolsRoot)
    {
    }

    /// <summary>
    ///     <para>创建沙箱后端，并允许测试替换在线账户就绪检查。</para>
    ///     <para>Creates the sandbox backend and allows tests to replace the online-account readiness check.</para>
    /// </summary>
    /// <param name="onHandshakeAccepted">
    ///     <para>握手成功且无 runner 错误、即将进入会话主体读循环时触发的测试同步钩子；生产调用方不传。</para>
    ///     <para>
    ///         A test synchronization hook invoked when the handshake succeeded without a runner error and the session
    ///         body read loop is about to start; production callers do not pass it.
    ///     </para>
    /// </param>
    internal WindowsSandboxBackend(
        WindowsSandboxComponents                             components,
        SandboxIsolationPolicy                               policy,
        IReadOnlyDictionary<string, string>                  targetEnvironment,
        IReadOnlyDictionary<string, string>?                 knownSecrets,
        ISandboxSetupInvoker?                                setupInvoker,
        ISandboxCredentialSource?                            credentialSource,
        SandboxCapabilitySidStore?                           capabilitySidStore,
        ISandboxDesktopFactory?                              desktopFactory,
        ISandboxRunnerLauncher?                              runnerLauncher,
        WindowsSandboxBackendLimits?                         limits,
        Action<SecurityIdentifier>?                          allowNullDeviceAccess,
        Func<SandboxSetupPayload, CancellationToken, Task>?  validateWriteAcls,
        Func<SandboxSetupPayload, CancellationToken, Task>?  validateReadRootReadiness,
        bool                                                 standingNetworkAccessEnabled,
        IReadOnlyDictionary<string, string>?                 proxyEnvironment,
        Func<CancellationToken, Task<WindowsSandboxStatus>>? inspectOnlineAccount,
        ISandboxDenyReadRefreshGate?                         denyReadRefreshGate,
        Func<WindowsSandboxComponents, ISandboxCredentialSource>? credentialSourceFactory = null,
        Func<string, ISandboxRuntimeTempSlotPool>?               slotPoolFactory          = null,
        Action<SandboxRuntimeTempSlot, IReadOnlyList<SecurityIdentifier>>? validateSlot  = null,
        Func<SecurityIdentifier, SandboxRuntimeTempSlotPrincipals>? resolveSlotPrincipals = null,
        Func<SandboxProcessTreeJob, int>?                          readActiveProcessCount = null,
        Func<SandboxProcessTreeJob, CancellationToken, Task>?      confirmWholeTreeExit   = null,
        Action?                                                    onHandshakeAccepted    = null,
        IReadOnlyDictionary<string, string>?                       slotEnvironmentExtras  = null,
        string?                                                    explicitSandboxTempRoot = null,
        string?                                                    nugetScratchRoot        = null,
        string?                                                    toolsRoot               = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows sandbox backend is available on Windows only.");

        ArgumentNullException.ThrowIfNull(targetEnvironment);

        _components = components;
        _policy = policy;
        // targetEnvironment 是组合期冻结环境；未显式提供覆盖层时由它派生（见 LegacySlotEnvironmentExtras）。
        _knownSecrets = knownSecrets is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(knownSecrets, StringComparer.Ordinal);
        _standingNetworkAccessEnabled = standingNetworkAccessEnabled;
        _proxyEnvironment = proxyEnvironment is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(proxyEnvironment, StringComparer.Ordinal);
        _stateInspector = new WindowsSandboxStateInspector(components);
        _inspectOnlineAccount = inspectOnlineAccount ?? _stateInspector.InspectOnlineAccountAsync;
        _setupInvoker = setupInvoker ?? new ProcessSandboxSetupInvoker(components, limits?.RefreshTimeout);
        // 门按 home 键控串行化 [读簿记→合并→refresh→持久化]；不可用时拒绝本次 refresh（fail-closed）。
        _denyReadRefreshGate = denyReadRefreshGate ?? new GlobalDenyReadRefreshGate();
        _credentialSource = credentialSource ?? new SandboxCredentialReader(components);
        _credentialSourceFactory = credentialSourceFactory;
        _capabilitySidStore = capabilitySidStore ?? new SandboxCapabilitySidStore(components);
        _desktopFactory = desktopFactory ?? new WindowsSandboxDesktopFactory();
        _runnerLauncher = runnerLauncher ?? new WindowsSandboxRunnerLauncher();
        _limits = limits ?? WindowsSandboxBackendLimits.Default;
        // NUL 设备 ACE 是机器级共享状态；默认测试注入空操作，避免修改宿主 ACL。
        _allowNullDeviceAccess = allowNullDeviceAccess ?? SandboxNullDeviceAcl.AllowCapabilitySid;
        _validateWriteAcls = validateWriteAcls ??
                             ((payload, token) =>
                                 WorkspaceAclInheritance.ValidateAdvisoryAsync(payload, ReportAclProblem, token));
        // 读根就绪门与写校验同形注入：生产默认走真实 DACL 就绪判定，测试可整体替换。
        _validateReadRootReadiness = validateReadRootReadiness ?? SandboxReadRootReadiness.ValidateAsync;
        // 槽位池与 spawn 前槽位契约校验按 home 与槽位形态注入：生产默认有界池 + 真实契约校验。
        _slotPoolFactory = slotPoolFactory ?? CreateDefaultSlotPool;
        _validateSlot    = validateSlot    ?? ValidateSlotContract;
        // 槽位主体解析与进程树证据读取/整树确认同形注入：解析器未注入时走按生效组件与执行形态判定的真实解析。
        _resolveSlotPrincipals  = resolveSlotPrincipals;
        _readActiveProcessCount = readActiveProcessCount ?? (static job => job.ActiveProcesses);
        _confirmWholeTreeExit   = confirmWholeTreeExit   ?? ConfirmWholeTreeExitDefault;
        _onHandshakeAccepted    = onHandshakeAccepted;
        // 槽位环境覆盖层、工具根与受管 scratch 位置来自组合期规划，生产组合点必须显式传入。未传覆盖层的调用方
        // （测试与旧入口）从冻结环境派生覆盖层：剔除槽位接管的七个用户目录键，其余键全部保留到 spawn。
        // 被忽略键的诊断同时收集到实例属性，Release 中调用方无需订阅事件即可观察。
        var legacyDiagnostics    = new List<string>();
        _legacyIgnoredSlotDirectoryKeys = slotEnvironmentExtras is null
            ? targetEnvironment.Keys.Where(SandboxTargetEnvironment.IsSlotUserDirectoryVariable).ToArray()
            : [];
        _slotEnvironmentExtras = slotEnvironmentExtras is null
            ? LegacySlotEnvironmentExtras(targetEnvironment, legacyDiagnostics)
            : WindowsSandboxPolicyPlanner.NormalizeExtraEnvironment(slotEnvironmentExtras);
        LegacySlotEnvironmentDiagnostics = legacyDiagnostics;
        _toolsRoot               = toolsRoot;
        _explicitSandboxTempRoot = explicitSandboxTempRoot;
        _nugetScratchRoot        = nugetScratchRoot;
        _ensureScratch           = EnsureManagedScratch;
    }

    /// <summary>
    ///     <para>组合期已声明的物理缓存与 scratch 绑定，供每次启动重新核对。</para>
    ///     <para>The physical cache and scratch binding declared at composition, rechecked before each spawn.</para>
    /// </summary>
    internal (string Packages, string Scratch, string? HttpCache)? NuGetCacheBinding { get; init; }

    /// <summary>
    ///     <para>规划与策略身份使用的宿主白名单快照。独立构造的后端在构造时捕获。</para>
    ///     <para>The host allowlist shared by planning and policy identity. Standalone backends capture it at construction.</para>
    /// </summary>
    internal IReadOnlyDictionary<string, string> HostEnvironmentSnapshot { private get; init; } =
        SandboxTargetEnvironment.CaptureHostEnvironment();

    /// <summary>
    ///     <para>
    ///         默认槽位主体解析：按生效组件（C2 窗口 home 时为窗口内组件）与是否 C2 授权执行转发真实解析器，
    ///         非 Windows 平台直接拒绝。
    ///     </para>
    ///     <para>
    ///         The default slot principal resolution: forwards the effective components (the in-window ones for a C2
    ///         window home) and the authorized-read flag to the real resolver, and refuses non-Windows platforms.
    ///     </para>
    /// </summary>
    private static SandboxRuntimeTempSlotPrincipals ResolveSlotPrincipalsDefault(
        SecurityIdentifier sandboxAccountSid, WindowsSandboxComponents components, bool authorizedReadRequired)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows sandbox backend is available on Windows only.");
        return SandboxRuntimeTempSlotPrincipalsResolver.Resolve(sandboxAccountSid, components, authorizedReadRequired);
    }

    /// <summary>
    ///     <para>默认整树退出确认：以既有有界期限（5s 排空 + 5s 终止宽限）调用真实的 <see cref="SandboxProcessTreeExit" />。</para>
    ///     <para>
    ///         The default whole-tree exit confirmation: calls the real <see cref="SandboxProcessTreeExit" /> with the
    ///         existing bounded deadlines (5s drain plus 5s termination grace).
    ///     </para>
    /// </summary>
    private static Task ConfirmWholeTreeExitDefault(SandboxProcessTreeJob tree, CancellationToken cancellationToken) =>
        SandboxProcessTreeExit.ConfirmWholeTreeExitAsync(tree, SandboxProcessTreeExit.DefaultDrainTimeout,
                                                         SandboxProcessTreeExit.DefaultTerminationGrace,
                                                         cancellationToken);

    /// <summary>
    ///     <para>默认槽位池工厂：按 home 建有界池；非 Windows 平台直接拒绝。</para>
    ///     <para>The default slot pool factory: builds the bounded pool for a home and refuses non-Windows platforms.</para>
    /// </summary>
    private static ISandboxRuntimeTempSlotPool CreateDefaultSlotPool(string sandboxHome)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows sandbox backend is available on Windows only.");
        return new SandboxRuntimeTempSlotPool(sandboxHome);
    }

    /// <summary>
    ///     <para>默认 spawn 前槽位契约校验：转发真实的槽位契约校验器；非 Windows 平台直接拒绝。</para>
    ///     <para>
    ///         The default pre-spawn slot contract validation: forwards to the real slot contract validator and refuses
    ///         non-Windows platforms.
    ///     </para>
    /// </summary>
    private static void ValidateSlotContract(
        SandboxRuntimeTempSlot slot, IReadOnlyList<SecurityIdentifier> foreignCapabilitySids)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows sandbox backend is available on Windows only.");
        SandboxRuntimeTempSlotContract.ValidateSlot(slot, foreignCapabilitySids);
    }

    /// <summary>
    ///     <para>
    ///         默认 spawn 前受管 scratch 确保：以组合期 DACL 主体（宿主 owner、管理身份与共享组）加上本次槽位解析出的
    ///         实际沙箱账户 SID 构造完整模板，再按"本令牌是否可写"决定是否把 scratch capability SID 追加到 spawn
    ///         的 <c>cap_sids</c>，并在同一份列表上校验或补齐 key 目录契约；非 Windows 平台直接拒绝。
    ///     </para>
    ///     <para>
    ///         The default pre-spawn managed scratch ensure: builds the complete template from the composition-time
    ///         DACL principals (host owner, management identities, and shared groups) plus this slot's actual sandbox
    ///         account SIDs, then appends the scratch capability SID to the spawn <c>cap_sids</c> only when this token
    ///         is writable and validates or repairs the key-directory contract on that same list; refuses non-Windows
    ///         platforms.
    ///     </para>
    /// </summary>
    private static SandboxManagedNuGetScratchSpawn EnsureManagedScratch(
        string keyDirectory, SandboxRuntimeTempSlotPrincipals principals,
        IReadOnlyList<string> capabilitySids, bool writableToken, Action? verifyRepairPrincipals)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows sandbox backend is available on Windows only.");
        return SandboxManagedNuGetScratchExecution.Ensure(keyDirectory, principals, capabilitySids, writableToken,
                                                          verifyRepairPrincipals);
    }

    public async Task<ProcessExecutionResult> ExecuteAsync(
        PreparedProcessExecution execution,
        IProcessOutputCapture    stdoutCapture,
        IProcessOutputCapture    stderrCapture,
        CancellationToken        cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(stdoutCapture);
        ArgumentNullException.ThrowIfNull(stderrCapture);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows sandbox backend is available on Windows only.");
        cancellationToken.ThrowIfCancellationRequested();

        // 生效网络 = 常设在线策略（构造传入或冻结策略携带）或该命令的逐次审批授予；
        // 都不满足时保持离线，绝不降级或回退宿主。
        var networkAccessEnabled = _standingNetworkAccessEnabled || _policy.NetworkEnabled ||
                                   execution.NetworkAccessEnabled;

        // TCP 环回模式使用独立账户对（TcpOff/TcpOn）与独立 home，其凭据文件的 online 条目不具备
        // 外联能力；生效在线（无论来自常设策略还是逐次授予）都会以在线账户启动并呈现误导性网络
        // 身份。与组合器的常设互斥守卫语义一致，对逐次授予路径同样 fail closed。这是启动期校验，
        // 与同函数其他启动期拒绝一致抛 ProcessExecutionStartException。
        // The TCP loopback mode runs on a separate TcpOff/TcpOn account pair whose credentials
        // carry no egress capability; any effective-online state (standing or per-command grant)
        // would launch under the online account with a misleading network identity. Matching the
        // composer's standing mutual-exclusion guard, per-command grants fail closed here too.
        // This is a pre-launch validation and throws ProcessExecutionStartException like the
        // other pre-launch refusals in this method.
        if (_components.AllowTcpLoopback && networkAccessEnabled)
            throw new
                ProcessExecutionStartException("The TCP loopback mode and online network access are mutually exclusive: " +
                                               "tcp-loopback runs on a separate TcpOff/TcpOn account pair with a separate home whose " +
                                               "credentials file online entry carries no egress capability, and per-command online grants " +
                                               "are not supported in this mode; disable settings.windowsSandbox.allowTcpLoopback or run without the network request.",
                                               new
                                                   InvalidOperationException("TCP loopback mode forbids effective online network access."));

        if (!Workspace.IsInside(_policy.WorkspaceRoot, execution.WorkingDirectory))
            throw new
                ProcessExecutionStartException($"The command working directory '{execution.WorkingDirectory}' is outside the sandbox workspace root '{_policy.WorkspaceRoot}'.",
                                               new
                                                   InvalidOperationException("Working directory escaped the frozen sandbox policy workspace root."));

        var authorizedReads = SandboxAuthorizedReads.Split(_policy.DenyReadPaths,
                                                           execution.GrantScope?.ReadRoots ?? []);
        var windowHome = authorizedReads.HasAuthorizedReads ? AuthorizedReadWindowContext.Current : null;
        var effectiveComponents = windowHome is null
            ? _components
            : _components with { SandboxHome = windowHome.CanonicalPath };

        await PreflightAsync(execution, networkAccessEnabled, windowHome, effectiveComponents, cancellationToken)
           .ConfigureAwait(false);

        // 账户三态选择与 payload 构造共用同一份授权分流纯函数：获批读执行必须以专用授权账户
        // 启动 runner——其 token 的授权组 deny 面是“全量 deny − 获批路径”，获批读才真实可达；
        // 普通沙箱账户的全量 deny 会压制获批读，绝不回退。离线/在线语义映射到授权账户对
        // （AuthOff 携带离线防火墙面、AuthOn 仅在生效在线时使用），读授权不顺带开放网络。
        // 管道 ACL 与私有桌面按返回账户的 SID 构造，授权账户自动获得同等隔离形态。
        // The three-way account selection shares the same authorization-split pure function as
        // payload construction: an approved-read execution must launch the runner under the
        // dedicated authorization account — whose token's authorization-group deny face is
        // "full deny minus the approved paths", the only face under which the approved read is
        // actually reachable; the ordinary sandbox account's full deny would suppress it, so
        // there is no fallback. The offline/online semantics map onto the authorization pair
        // (AuthOff carries the offline firewall face, AuthOn is used only while effectively
        // online), so an approved read never opens the network along the way. The pipe ACL and
        // the private desktop are built from the returned account's SID, giving the authorization
        // account the same isolation shape automatically.
        var account = await LoadAccount(networkAccessEnabled, authorizedReads.HasAuthorizedReads,
                                        windowHome, effectiveComponents, cancellationToken)
                         .ConfigureAwait(false);
        // 槽位主体解析与获取都在拒读刷新门外（门只在 preflight 与 capability SID 解析期间持有）：
        // 池等待可达 60s，绝不占用门；解析失败与池耗尽都按命令未启动 fail-closed。
        var slotPrincipals = ResolveSlotPrincipals(account, effectiveComponents, authorizedReads.HasAuthorizedReads);
        var slotPool       = CreateSlotPool(effectiveComponents);
        var slotLease      = await AcquireSlotLeaseAsync(slotPool, slotPrincipals, cancellationToken)
                                .ConfigureAwait(false);

        // 租约从此刻起必须恰好终结一次：ExecuteWithSlotAsync 的 try/catch/finally 覆盖其后全部退出路径。
        return await ExecuteWithSlotAsync(execution, stdoutCapture, stderrCapture, cancellationToken, windowHome,
                                          effectiveComponents, account, networkAccessEnabled,
                                          authorizedReads.HasAuthorizedReads, slotPrincipals,
                                          new SlotLeaseGuard(slotLease))
           .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         在已取得的槽位租约下完成一次执行：解析 capability SID 并追加槽位 SID、spawn 前统一校验、启动 runner、
    ///         运行会话，并按普通/严格两种进程树策略终结租约。无论成功、取消还是失败，租约都恰好终结一次。
    ///     </para>
    ///     <para>
    ///         Completes one execution under the acquired slot lease: resolves capability SIDs and appends the slot SID,
    ///         validates the slot once before spawn, launches the runner, runs the session, and finalizes the lease
    ///         under the ordinary or strict process-tree policy. The lease is finalized exactly once on success,
    ///         cancellation, and failure alike.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task<ProcessExecutionResult> ExecuteWithSlotAsync(
        PreparedProcessExecution  execution,
        IProcessOutputCapture     stdoutCapture,
        IProcessOutputCapture     stderrCapture,
        CancellationToken         cancellationToken,
        AuthorizedReadWindowHome? windowHome,
        WindowsSandboxComponents  effectiveComponents,
        WindowsSandboxAccount     account,
        bool                      networkAccessEnabled,
        bool                      authorizedReadRequired,
        SandboxRuntimeTempSlotPrincipals slotPrincipals,
        SlotLeaseGuard            slotGuard)
    {
        var                      spawnAttempted    = false;
        var                      includeCleanupDetail = true;
        var                      timedOut          = false;
        SandboxRunnerConnection? launchedConnection = null;
        Exception?               runFailure        = null;
        var                      useUtf8Console    = false;
        try
        {
            await AppendLegacySlotEnvironmentNoticeAsync(stderrCapture, cancellationToken).ConfigureAwait(false);

            // 门内核对的环境与 spawn 下发环境共用同一字典，包含代理覆盖和最后一轮密钥过滤。
            var spawnEnvironment = BuildSpawnEnvironment(BuildSlotEnvironment(slotGuard.Slot), networkAccessEnabled);
            var writableToken = _policy.Kind == SandboxPolicyKind.WorkspaceWrite;
            var capabilitySids = await ResolveCapabilitySids(execution, windowHome, effectiveComponents,
                                                             account, authorizedReadRequired,
                                                             slotPrincipals, slotGuard.CapabilitySid.Value,
                                                             slotGuard.SlotIndex, writableToken, spawnEnvironment,
                                                             cancellationToken).ConfigureAwait(false);

            using var desktop = CreateDesktop(account);
            var request = BuildSpawnRequest(execution, effectiveComponents, capabilitySids, desktop.Name,
                                            networkAccessEnabled, spawnEnvironment);
            useUtf8Console = ShouldUseUtf8Console(execution, request);
            // 统一 spawn 前校验（普通 Shell 与 C2 内层执行同一代码路径）：此刻本租约内绝无沙箱进程进入，
            // 校验失败即按"证据充分"回收租约后 fail-closed。真实校验器在槽位目录被删或 ACL 拒绝时会抛裸
            // Win32Exception/PlatformNotSupportedException，因此除取消外一律包装为启动期失败。
            try
            {
                _validateSlot(slotGuard.Slot, slotGuard.ForeignCapabilitySids);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var slotProblem = ex as SandboxRuntimeTempSlotException;
                var failingPath = slotProblem?.Path ?? slotGuard.Slot.Directory;
                SandboxDiagnosticLog.Event("runtime-tmp-slot",
                                           $"validation-failed slot={slotGuard.SlotIndex} path='{failingPath}' " +
                                           $"type={ex.GetType().Name}" +
                                           (slotProblem is null
                                               ? string.Empty
                                               : $" problems=[{string.Join(" | ", slotProblem.Problems)}]"));
                await slotGuard.RetireAsync(wholeTreeExitConfirmed: true).ConfigureAwait(false);
                throw new ProcessExecutionStartException(
                    slotProblem is not null
                        ? $"The runtime temp slot '{failingPath}' failed its pre-spawn contract validation: {slotProblem.Message}"
                        : $"The runtime temp slot '{failingPath}' could not be validated before spawn: {ex.Message}",
                    ex);
            }

            SandboxRunnerConnection connection;
            try
            {
                // 生效在线时加载在线账户 profile：登录会话借此获得 schannel 客户端凭据
                // （否则沙箱内 TLS 全部 SEC_E_NO_CREDENTIALS）；账户 profile 目录成为该
                // 独立账户的可写面属有意权衡。offline 保持不加载。
                // 普通 Shell 以 Background 保留命令返回后的后台后代，C2 内层执行以 Strict 要求整树退出可确认。
                connection = await _runnerLauncher
                                  .LaunchAsync(new RunnerLaunchRequest(effectiveComponents.RunnerExecutablePath, account,
                                                                       execution.WorkingDirectory, networkAccessEnabled)
                                               {
                                                   UseUtf8Console  = useUtf8Console,
                                                   ProcessTreeMode = windowHome is null
                                                       ? SandboxProcessTreeMode.Background
                                                       : SandboxProcessTreeMode.Strict
                                               },
                                               cancellationToken)
                                  .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ToolExecutionUncertainException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ProcessExecutionStartException($"Failed to launch the sandbox runner: {ex.Message}", ex);
            }

            launchedConnection = connection;
            return await RunLaunchedRunnerAsync(execution, connection, request, useUtf8Console, stdoutCapture, stderrCapture,
                                                cancellationToken, () => spawnAttempted = true,
                                                include => includeCleanupDetail = include,
                                                () => timedOut = true)
               .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            runFailure = ex;
            throw;
        }
        finally
        {
            try
            {
                try
                {
                    // terminate 写入失败或根进程先退出时仍可能有后代存活，按实际执行结果决定是否允许移交。
                    var requireTreeExit = windowHome is not null ||
                                          (useUtf8Console && (timedOut || runFailure is OperationCanceledException or ToolExecutionUncertainException));
                    await ConcludeSlotAsync(slotGuard, launchedConnection, requireTreeExit, spawnAttempted, runFailure,
                                            useUtf8Console && includeCleanupDetail)
                       .ConfigureAwait(false);
                }
                finally
                {
                    // 安全网：ConcludeSlotAsync 未终结（例如自身抛错或提前返回）时必须留下 Retained，绝不复用槽位。
                    await slotGuard.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                // 连接在此释放；Background 移交后台追踪的外层 Job 已 Detach，连接不再持有其句柄。
                launchedConnection?.Dispose();
            }
        }
    }

    internal static bool ShouldUseUtf8Console(PreparedProcessExecution execution, RunnerSpawnRequest request) =>
        execution.UsesUtf8Output && !request.Tty;

    /// <summary>
    ///     <para>
    ///         在已启动的 runner 连接上完成既有帧协议会话（spawn_request、握手、输出与终态回收），并回报是否已开始
    ///         投递 spawn_request，供调用方判定槽位是否可能被沙箱进程占用。
    ///     </para>
    ///     <para>
    ///         Runs the existing frame-protocol session on the launched runner connection (spawn_request, handshake,
    ///         output, and terminal reclamation) and reports whether delivering spawn_request had begun, so the caller
    ///         can decide whether sandbox processes may have entered the slot.
    ///     </para>
    /// </summary>
    private async Task<ProcessExecutionResult> RunLaunchedRunnerAsync(
        PreparedProcessExecution execution,
        SandboxRunnerConnection  connection,
        RunnerSpawnRequest       request,
        bool                     useUtf8Console,
        IProcessOutputCapture    stdoutCapture,
        IProcessOutputCapture    stderrCapture,
        CancellationToken        cancellationToken,
        Action                   onSpawnAttempted,
        Action<bool>             setCleanupDetail,
        Action                   onTimedOut)
    {
        using (var session = RunnerSession.Start(connection, stdoutCapture, stderrCapture, useUtf8Console))
        using (var writerGate = new SemaphoreSlim(1, 1))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                await ReclaimRunnerOrThrowUncertainAsync(connection, "after cancellation before sending spawn_request")
                   .ConfigureAwait(false);
                await AwaitReadLoopAsync(session).ConfigureAwait(false);
                stdoutCapture.Discard();
                stderrCapture.Discard();
                cancellationToken.ThrowIfCancellationRequested();
            }

            byte[] encodedSpawnRequest;
            try
            {
                // 在写入流之前完成序列化与帧长校验：编码失败未向管道写入任何字节，但仍须先确认已启动的 runner 退出。
                var requestType = useUtf8Console ? "spawn_request_utf8" : "spawn_request";
                encodedSpawnRequest = RunnerFrameCodec.EncodeFrame(requestType, request);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or NotSupportedException
                                          or InvalidOperationException)
            {
                await ReclaimRunnerOrThrowUncertainAsync(connection, "after failing to encode spawn_request")
                   .ConfigureAwait(false);
                await AwaitReadLoopAsync(session).ConfigureAwait(false);
                stdoutCapture.Discard();
                stderrCapture.Discard();
                throw new ProcessExecutionStartException(
                    $"Failed to encode the spawn_request frame for the sandbox runner: {ex.Message}", ex);
            }

            var spawnWriteStarted = false;
            using var spawnWriteTimeout = new CancellationTokenSource(_limits.SpawnReadyTimeout);
            using var spawnWriteLinked  =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, spawnWriteTimeout.Token);
            if (!await TrySendFrameAsync(connection, writerGate,
                                         stream =>
                                         {
                                             spawnWriteStarted = true;
                                             // 开始投递 spawn_request 即视为沙箱进程可能进入槽位，供槽位终结判定使用。
                                             onSpawnAttempted();
                                             return RunnerFrameCodec.WriteEncodedFrameAsync(
                                                 stream, encodedSpawnRequest, spawnWriteLinked.Token);
                                         },
                                         spawnWriteLinked.Token).ConfigureAwait(false))
            {
                // 即使取消令牌已触发，也必须先确认已启动的 runner 退出，绝不能跳过回收或忽略回收失败。
                await ReclaimRunnerOrThrowUncertainAsync(connection, "after failing to send spawn_request")
                   .ConfigureAwait(false);
                await AwaitReadLoopAsync(session).ConfigureAwait(false);
                stdoutCapture.Discard();
                stderrCapture.Discard();
                if (!spawnWriteStarted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new ProcessExecutionStartException(
                        $"Timed out waiting to send the spawn_request frame within {(int)_limits.SpawnReadyTimeout.TotalSeconds}s.",
                        new TimeoutException("The spawn_request gate wait timed out."));
                }

                // 一旦已开始向管道写入 spawn_request，runner 可能已收到并启动子进程，执行结果必须按未知处理。
                var sendDetail = spawnWriteTimeout.IsCancellationRequested
                    ? $"sending the spawn_request frame timed out after {(int)_limits.SpawnReadyTimeout.TotalSeconds}s"
                    : cancellationToken.IsCancellationRequested
                        ? "sending the spawn_request frame was cancelled"
                        : "the spawn_request write did not complete";
                throw new ToolExecutionUncertainException(
                    $"Failed while sending spawn_request to the sandbox runner ({sendDetail}); " +
                    "whether the command was started is unknown.");
            }

            RunnerHandshake handshake;
            try
            {
                handshake = await session.HandshakeTask.WaitAsync(_limits.SpawnReadyTimeout, cancellationToken)
                                         .ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                await ReclaimRunnerOrThrowUncertainAsync(connection, "after spawn_ready timed out")
                   .ConfigureAwait(false);
                await AwaitReadLoopAsync(session).ConfigureAwait(false);
                stdoutCapture.Discard();
                stderrCapture.Discard();
                // Rust runner 先创建子进程再回写 spawn_ready：发出 spawn_request 后丢失握手即执行结果未知。
                throw new ToolExecutionUncertainException(
                    $"The sandbox runner did not report spawn_ready within {(int)_limits.SpawnReadyTimeout.TotalSeconds}s " +
                    "after spawn_request was sent; whether the command was started is unknown.",
                    ex);
            }
            catch (OperationCanceledException ex)
            {
                await ReclaimRunnerOrThrowUncertainAsync(connection, "after handshake cancellation")
                   .ConfigureAwait(false);
                await AwaitReadLoopAsync(session).ConfigureAwait(false);
                stdoutCapture.Discard();
                stderrCapture.Discard();
                throw new ToolExecutionUncertainException(
                    "Execution was cancelled after spawn_request was sent and before spawn_ready was received; " +
                    "whether the command was started is unknown.",
                    ex);
            }
            catch (Exception ex)
            {
                await ReclaimRunnerOrThrowUncertainAsync(connection, "after a handshake failure")
                   .ConfigureAwait(false);
                await AwaitReadLoopAsync(session).ConfigureAwait(false);
                stdoutCapture.Discard();
                stderrCapture.Discard();
                throw new ToolExecutionUncertainException(
                    $"The sandbox runner session failed during handshake after spawn_request was sent: {ex.Message}; " +
                    "whether the command was started is unknown.",
                    ex);
            }

            if (handshake.Error is not { } runnerError)
            {
                // 握手已返回且无 runner 错误；此后取消只会落入会话主体读循环，不会再回到握手期。
                setCleanupDetail(false);
                _onHandshakeAccepted?.Invoke();
                return await RunSessionToEndAsync(execution, connection, session, writerGate,
                                                  stdoutCapture, stderrCapture, cancellationToken, onTimedOut, useUtf8Console,
                                                  setCleanupDetail)
                   .ConfigureAwait(false);
            }
            await ReclaimRunnerOrThrowUncertainAsync(connection, $"after runner error at stage '{runnerError.Stage}'")
               .ConfigureAwait(false);
            await AwaitReadLoopAsync(session).ConfigureAwait(false);
            stdoutCapture.Discard();
            stderrCapture.Discard();
            var windowsCode = runnerError.WindowsErrorCode is { } code ? $" (Win32 error {code})" : string.Empty;
            var errorCause  = new InvalidOperationException($"Runner error at stage '{runnerError.Stage}'.");
            if (!IsPreSpawnRunnerErrorStage(runnerError.Stage))
                // Rust runner 先创建子进程再写 spawn_ready：write_spawn_ready 等创建后阶段失败时子进程可能已产生副作用。
                throw new ToolExecutionUncertainException(
                    $"The sandbox runner failed at post-spawn stage '{runnerError.Stage}'{windowsCode}: " +
                    $"{runnerError.Message}; whether the command was started is unknown.",
                    errorCause);

            var hint = useUtf8Console &&
                       string.Equals(runnerError.Stage, "read_spawn_request", StringComparison.OrdinalIgnoreCase)
                ? " The runner rejected spawn_request_utf8. Check that the installed runner supports a private UTF-8 console."
                : string.Empty;
            throw new ProcessExecutionStartException(
                $"The sandbox runner failed at stage '{runnerError.Stage}'{windowsCode}: {runnerError.Message}{hint}",
                errorCause);
        }
    }

    /// <summary>
    ///     <para>
    ///         解析本次执行的槽位主体（受管沙箱组加沙箱账户 SID）；解析失败按命令未启动 fail-closed，消息带缺失
    ///         组名与重新 provisioning 指引，绝不静默降级。主体解析器可注入：单元测试注入合成主体，生产与真机
    ///         验收走真实本地组解析；未注入时按生效组件与 C2 授权形态判定 legacy 单组兼容。
    ///     </para>
    ///     <para>
    ///         Resolves this execution's slot principals (the managed sandbox groups plus the sandbox account SID); a
    ///         failed resolution fails closed with the command not started, naming the missing group and pointing at
    ///         re-provisioning instead of degrading silently. The resolver is injectable: unit tests supply synthetic
    ///         principals while production and real-machine acceptance use the real local-group lookup; when no
    ///         resolver is injected, the legacy single-group compatibility follows the effective components and the
    ///         authorized-read shape.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private SandboxRuntimeTempSlotPrincipals ResolveSlotPrincipals(
        WindowsSandboxAccount account, WindowsSandboxComponents effectiveComponents, bool authorizedReadRequired)
    {
        try
        {
            return _resolveSlotPrincipals is { } resolver
                ? resolver(account.AccountSid)
                : ResolveSlotPrincipalsDefault(account.AccountSid, effectiveComponents, authorizedReadRequired);
        }
        catch (Exception ex)
        {
            SandboxDiagnosticLog.Event("runtime-tmp-slot", $"principals-failed type={ex.GetType().Name}");
            throw new ProcessExecutionStartException(
                "The sandbox runtime temp slot principals could not be resolved before the command started: " +
                $"{ex.Message} Re-run provisioning from the management entry point so the managed sandbox groups " +
                "exist, then retry the command.",
                ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         在最终 home 门内复核当前部署共享组与租约共享组一致：普通与 C2 执行、以及注入和真实解析器路径都
    ///         无条件调用；不一致或解析失败按命令未启动 fail-closed。组等待仍留在门外，本方法只做只读核对。
    ///     </para>
    ///     <para>
    ///         Rechecks that the current deployed shared groups match the lease inside the final home gate. Ordinary
    ///         and C2 executions and both injected and real resolver paths always call it; a mismatch or resolution
    ///         failure fails closed with the command not started. Slot waiting stays outside the gate, and this method
    ///         only performs a read-only check.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private void RequireCurrentSlotPrincipals(
        WindowsSandboxAccount account, WindowsSandboxComponents effectiveComponents, bool authorizedReadRequired,
        SandboxRuntimeTempSlotPrincipals slotPrincipals)
    {
        try
        {
            // 注入路径以同一解析器代表当前部署；真实路径按生效组件与 C2 形态重新查询本机受管组。
            var currentShared = _resolveSlotPrincipals is { } resolver
                ? resolver(account.AccountSid).SandboxSharedSids
                : SandboxRuntimeTempSlotPrincipalsResolver.ResolveSharedGroups(
                    effectiveComponents, authorizedReadRequired);
            var current = currentShared.Select(sid => sid.Value)
                                       .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var leased = slotPrincipals.SandboxSharedSids.Select(sid => sid.Value).ToArray();
            if (current.Count == 0 || !current.SetEquals(leased))
                throw new InvalidOperationException(
                    "The managed sandbox groups changed after the runtime temp slot lease was acquired " +
                    $"(leased [{string.Join(";", leased)}], current [{string.Join(";", current)}]).");
        }
        catch (Exception ex)
        {
            SandboxDiagnosticLog.Event("runtime-tmp-slot", $"principals-recheck-failed type={ex.GetType().Name}");
            throw new ProcessExecutionStartException(
                "The deployed sandbox principals changed while this command waited for a runtime temp slot; " +
                $"the slot was not used and the command was not started: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     <para>按本次生效 home 创建槽位池；构造失败按命令未启动 fail-closed。</para>
    ///     <para>Creates the slot pool for the effective home; a construction failure fails closed with the command not started.</para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private ISandboxRuntimeTempSlotPool CreateSlotPool(WindowsSandboxComponents effectiveComponents)
    {
        try
        {
            return _slotPoolFactory(effectiveComponents.SandboxHome);
        }
        catch (Exception ex)
        {
            throw new ProcessExecutionStartException(
                $"Failed to create the runtime temp slot pool for sandbox home '{effectiveComponents.SandboxHome}': {ex.Message}",
                ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         在拒读刷新门外按池期限获取租约；取消原样传播，池耗尽包装为启动期异常并保留容量、在用数与保留数。
    ///     </para>
    ///     <para>
    ///         Acquires a lease outside the deny-read refresh gate within the pool deadline; cancellation propagates
    ///         untouched and pool exhaustion is wrapped as a start-up failure that preserves the capacity, in-use, and
    ///         retained counts.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static async Task<ISandboxRuntimeTempSlotLease> AcquireSlotLeaseAsync(
        ISandboxRuntimeTempSlotPool pool, SandboxRuntimeTempSlotPrincipals principals, CancellationToken cancellationToken)
    {
        try
        {
            return await pool.AcquireAsync(principals, SandboxRuntimeTempSlotPool.DefaultAcquireWaitTimeout,
                                           cancellationToken)
                             .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SandboxRuntimeTempSlotPoolExhaustedException ex)
        {
            SandboxDiagnosticLog.Event("runtime-tmp-slot",
                                       $"pool-exhausted capacity={ex.Capacity} inUse={ex.InUseCount} " +
                                       $"retained={ex.RetainedCount}");
            throw new ProcessExecutionStartException(
                $"No runtime temp slot for sandbox home '{ex.SandboxHome}' became available within " +
                $"{(int)SandboxRuntimeTempSlotPool.DefaultAcquireWaitTimeout.TotalSeconds}s " +
                $"(capacity {ex.Capacity}, in use {ex.InUseCount}, retained {ex.RetainedCount}). Retained slots are " +
                "never reused because the process-tree exit evidence for their previous occupant is missing; retry " +
                "after the running commands finish.",
                ex);
        }
        catch (Exception ex)
        {
            throw new ProcessExecutionStartException(
                $"Failed to acquire a runtime temp slot for sandbox home '{pool.SandboxHome}': {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         按进程树策略与本次执行结果终结租约：spawn 前失败/取消直接回收；spawn 之后一律先 detach 外层 Job，
    ///         C2 严格执行必须确认整树退出（确认失败则保留并抛不确定性），普通 Shell 按活跃进程数决定回收或移交
    ///         后台追踪。终结只发生一次，终结自身失败不覆盖原始异常。
    ///     </para>
    ///     <para>
    ///         Finalizes the lease per the process-tree policy and this execution's outcome: pre-spawn failures and
    ///         cancellations reclaim directly; after spawn starts the outer job is always detached first, a strict C2
    ///         execution reclaims only after whole-tree exit is confirmed (retaining the slot and throwing the
    ///         uncertainty when confirmation fails), and an ordinary shell reclaims or hands off to background tracking
    ///         based on the active process count. Finalization happens exactly once and its own failures never replace
    ///         the original exception.
    ///     </para>
    /// </summary>
    /// <exception cref="ToolExecutionUncertainException">
    ///     <para>严格模式下缺少外层 Job，或整树退出确认失败。</para>
    ///     <para>The strict mode outer job is missing, or whole-tree exit confirmation failed.</para>
    /// </exception>
    [SupportedOSPlatform("windows")]
    private async Task ConcludeSlotAsync(
        SlotLeaseGuard          slotGuard,
        SandboxRunnerConnection? connection,
        bool                    strictProcessTree,
        bool                    spawnAttempted,
        Exception?              runFailure,
        bool                    includeCleanupDetail)
    {
        // 未开始投递 spawn_request：本租约内没有沙箱进程进入。但"没有进程进入"不等于"已确认整树退出"——
        // launcher 在 runner 已挂载/已恢复后握手或 PID 校验失败、且终止时整树确认失败会抛
        // ToolExecutionUncertainException（此时 spawnAttempted 仍为 false）。因此只有非不确定性失败才允许按
        // 证据充分回收；任何不确定性失败一律保留槽位（DESIGN §3.2：任一处 uncertain → Retain(false)）。
        if (!spawnAttempted)
        {
            await slotGuard.RetireAsync(runFailure is not ToolExecutionUncertainException).ConfigureAwait(false);
            return;
        }

        if (strictProcessTree)
        {
            await ConcludeStrictAsync(slotGuard, connection, runFailure, includeCleanupDetail).ConfigureAwait(false);
            return;
        }

        await ConcludeBackgroundAsync(slotGuard, connection).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         Strict（C2）收尾：spawn 之后无论成功、取消还是失败，都必须先 detach 外层 Job 并确认整树退出；
    ///         确认失败按"执行结果未知"保留槽位并抛出不确定性异常，保留原始失败，
    ///         确认成功才回收，原始失败由调用方 finally 自然继续上抛。
    ///     </para>
    ///     <para>
    ///         Strict (C2) teardown: after spawn starts, success, cancellation, and failure alike must detach the outer
    ///         job and confirm whole-tree exit first. A failed confirmation retains the slot as an unknown result and
    ///         throws an uncertainty exception preserving the original failure.
    ///         A successful confirmation reclaims the slot while the original failure keeps propagating from
    ///         the caller's finally.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task ConcludeStrictAsync(
        SlotLeaseGuard slotGuard, SandboxRunnerConnection? connection, Exception? runFailure, bool includeCleanupDetail)
    {
        var tree = connection?.DetachProcessTree();
        if (tree is null)
        {
            // 没有外层 Job 就没有整树证据：不可声称已退出，保留槽位并按执行结果未知处理。
            await slotGuard.RetireAsync(wholeTreeExitConfirmed: false).ConfigureAwait(false);
            throw CannotConfirmStrictWholeTreeExit(runFailure, "the sandbox runner outer job is unavailable", includeCleanupDetail);
        }

        try
        {
            // 有界期限自行兜底：不使用可能已被取消的命令令牌，避免把本可确认的收尾误判为不确定。
            await _confirmWholeTreeExit(tree, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ToolExecutionUncertainException confirmFailure)
        {
            await slotGuard.RetireAsync(wholeTreeExitConfirmed: false).ConfigureAwait(false);
            throw CannotConfirmStrictWholeTreeExit(runFailure, confirmFailure.Message, includeCleanupDetail);
        }
        catch (Exception confirmFailure) when (confirmFailure is Win32Exception or ObjectDisposedException)
        {
            await slotGuard.RetireAsync(wholeTreeExitConfirmed: false).ConfigureAwait(false);
            throw CannotConfirmStrictWholeTreeExit(runFailure, confirmFailure.Message, includeCleanupDetail);
        }
        finally
        {
            tree.Dispose();
        }

        // 整树退出已确认（自然排空或终止后清空）：可以回收；原始失败（含取消）由 finally 自然继续上抛。
        await slotGuard.RetireAsync(wholeTreeExitConfirmed: true).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>普通 Shell 收尾：先 detach 外层 Job，再按活跃进程数决定回收或移交后台追踪。</para>
    ///     <para>
    ///         Ordinary-shell teardown: detach the outer job first, then reclaim or hand off to background tracking based
    ///         on the active process count.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task ConcludeBackgroundAsync(SlotLeaseGuard slotGuard, SandboxRunnerConnection? connection)
    {
        var tree = connection?.DetachProcessTree();
        if (tree is null)
        {
            // 没有外层 Job 就没有整树证据：不声称已退出，保留槽位。
            await slotGuard.RetireAsync(wholeTreeExitConfirmed: false).ConfigureAwait(false);
            return;
        }

        var handedOff = false;
        try
        {
            int activeProcesses;
            try
            {
                activeProcesses = _readActiveProcessCount(tree);
            }
            catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException)
            {
                // 查询失败即证据不足，绝不把"查不到"当成 0。
                SandboxDiagnosticLog.Event("runtime-tmp-slot",
                                           $"background-query-failed slot={slotGuard.SlotIndex} type={ex.GetType().Name}");
                activeProcesses = -1;
            }

            if (activeProcesses == 0)
                await slotGuard.RetireAsync(wholeTreeExitConfirmed: true).ConfigureAwait(false);
            else if (activeProcesses < 0)
                await slotGuard.RetireAsync(wholeTreeExitConfirmed: false).ConfigureAwait(false);
            else
                handedOff = await slotGuard.HandOffToBackgroundAsync(tree).ConfigureAwait(false);
        }
        finally
        {
            // 移交成功后 Job 归后台追踪器，backend 不再触碰；未移交才由这里释放句柄。
            if (!handedOff) tree.Dispose();
        }
    }

    /// <summary>
    ///     <para>
    ///         整树退出无法确认时保留原始异常。UTF-8 握手未确认或会话协议出错时，为已有的不确定性异常补充回收失败原因。
    ///     </para>
    ///     <para>
    ///         Preserves the original failure when whole-tree exit is unconfirmed. For UTF-8 handshake or session protocol failures,
    ///         adds the cleanup failure to an existing uncertainty exception.
    ///     </para>
    /// </summary>
    private static ToolExecutionUncertainException CannotConfirmStrictWholeTreeExit(
        Exception? runFailure, string detail, bool includeCleanupDetail)
    {
        if (runFailure is ToolExecutionUncertainException originalUncertain)
        {
            if (!includeCleanupDetail) return originalUncertain;

            return new ToolExecutionUncertainException(
                $"{originalUncertain.Message} The sandbox runner whole process tree exit could not be confirmed " +
                $"({detail}). The runtime temp slot is retained.", originalUncertain);
        }

        return new ToolExecutionUncertainException(
            $"The sandbox runner whole process tree exit could not be confirmed after a strict authorized execution " +
            $"({detail}); the runtime temp slot is retained and authorized execution stays disabled until the process " +
            "tree exit is proven.",
            runFailure);
    }

    /// <summary>
    ///     <para>
    ///         槽位租约终结守卫：用 <see cref="Interlocked" /> 保证回收、后台移交与安全网 Dispose 竞争下每个租约恰好
    ///         终结一次；终结自身异常只记诊断并尽力补一次安全网 Dispose，绝不覆盖调用方的原始异常。
    ///     </para>
    ///     <para>
    ///         The slot lease finalization guard: <see cref="Interlocked" /> makes reclamation, background hand-off, and
    ///         the safety-net Dispose converge on exactly one finalization per lease; a finalization failure only logs
    ///         diagnostics and best-effort runs the safety-net Dispose, never replacing the caller's original exception.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private sealed class SlotLeaseGuard(ISandboxRuntimeTempSlotLease lease) : IAsyncDisposable
    {
        private int _concluded;

        internal int SlotIndex => lease.SlotIndex;

        internal SandboxRuntimeTempSlot Slot => lease.Slot;

        internal SecurityIdentifier CapabilitySid => lease.CapabilitySid;

        internal IReadOnlyList<SecurityIdentifier> ForeignCapabilitySids => lease.ForeignCapabilitySids;

        internal async Task RetireAsync(bool wholeTreeExitConfirmed)
        {
            if (Interlocked.Exchange(ref _concluded, 1) != 0) return;
            await RetireCoreAsync(wholeTreeExitConfirmed).ConfigureAwait(false);
        }

        internal async Task<bool> HandOffToBackgroundAsync(SandboxProcessTreeJob processTree)
        {
            if (Interlocked.Exchange(ref _concluded, 1) != 0) return false;
            try
            {
                await lease.HandOffToBackgroundAsync(processTree, CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                // 移交未完成：所有权仍在 backend，按证据不足保留槽位（绝不把"可能已移交"当成成功）。
                SandboxDiagnosticLog.Event("runtime-tmp-slot",
                                           $"handoff-failed slot={lease.SlotIndex} type={ex.GetType().Name}");
                await RetireCoreAsync(wholeTreeExitConfirmed: false).ConfigureAwait(false);
                return false;
            }
        }

        /// <summary>
        ///     <para>
        ///         安全网：尚未终结时按"证据不足"保留槽位（绝不复用）；已终结或已移交后台追踪时无操作（幂等）。
        ///     </para>
        ///     <para>
        ///         The safety net: retains the slot as evidence-free when it was never finalized (never reusing it), and
        ///         is a no-op once finalized or handed off to background tracking.
        ///     </para>
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _concluded, 1) != 0) return;
            await RetireCoreAsync(wholeTreeExitConfirmed: false).ConfigureAwait(false);
        }

        private async Task RetireCoreAsync(bool wholeTreeExitConfirmed)
        {
            try
            {
                await lease.RetireAsync(wholeTreeExitConfirmed, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 回收失败已在租约内落 Retained；这里只补一次安全网 Dispose 并记诊断，不上抛以免覆盖原始异常。
                SandboxDiagnosticLog.Event("runtime-tmp-slot",
                                           $"retire-failed slot={lease.SlotIndex} " +
                                           $"confirmed={wholeTreeExitConfirmed} type={ex.GetType().Name}");
                try
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeError)
                {
                    SandboxDiagnosticLog.Event("runtime-tmp-slot",
                                               $"dispose-failed slot={lease.SlotIndex} type={disposeError.GetType().Name}");
                }
            }
        }
    }

    private async Task PreflightAsync(
        PreparedProcessExecution execution,
        bool                     networkAccessEnabled,
        AuthorizedReadWindowHome? windowHome,
        WindowsSandboxComponents effectiveComponents,
        CancellationToken        cancellationToken)
    {
        var effectiveHome = effectiveComponents.SandboxHome;
        var stateInspector = windowHome is null
            ? _stateInspector
            : new WindowsSandboxStateInspector(effectiveComponents);

        SandboxDiagnosticLog.Event("preflight",
                                   $"network={(networkAccessEnabled ? "enabled" : "restricted")} " +
                                   $"proxyVariables={(networkAccessEnabled ? _proxyEnvironment.Count : 0)}");
        // 就绪检查读 cap_sid，门外执行会撞上门内整表写回的中间态（共享冲突/半 JSON），把另一端
        // 正在进行的 refresh 误报成沙箱未就绪；因此就绪检查随 payload 构造与 refresh 一起移入门内
        // （纯读毫秒级）。home 缺失时不可能有同 home 的门内写者，而门键控对缺失目录必抛（最终路径
        // 解析失败），故先廉价预检走既有无门路径，保住 "not ready" 的失败语义。
        if (!Directory.Exists(effectiveHome))
        {
            var missingHomeStatus = await stateInspector.InspectAsync(cancellationToken).ConfigureAwait(false);
            SandboxDiagnosticLog.Event("readiness",
                                       $"blocked problems=[{string.Join(" | ", missingHomeStatus.Problems)}]");
            throw new ProcessExecutionStartException("The Windows sandbox is not ready; refusing to execute: " +
                                                     string.Join("; ", missingHomeStatus.Problems),
                                                     new
                                                         InvalidOperationException("Sandbox readiness check failed; failing closed without fallback."));
        }

        var stopwatch = Stopwatch.StartNew();
        // 诊断只输出本地 phase 与异常类型；ex.Message 可携带 setup_error.json 的任意 helper 文本，不属白名单。
        var phase = "deny-read-gate";
        try
        {
            // 门限时获取：超时抛启动期异常（inner=TimeoutException），命令保持未启动，绝不无门
            // refresh——否则后到的旧 payload 会撤销另一端刚同步的共享主体 deny。就绪检查与
            // payload 构造同入门内（见上），不改变任何检查语义。
            var lease = await SandboxRefreshGateLease.TryAcquireAsync(_denyReadRefreshGate, effectiveHome,
                                                                     _limits.DenyReadRefreshGateTimeout, cancellationToken)
                                                    .ConfigureAwait(false)
                ?? throw new
                       ProcessExecutionStartException($"The deny-read refresh gate for sandbox home '{effectiveHome}' " +
                                                      $"was not acquired within {(int)_limits.DenyReadRefreshGateTimeout.TotalSeconds}s; " +
                                                      "the command was not started, so no stale refresh can revoke deny entries " +
                                                      "another side just persisted. Retry the command once the concurrent refresh completes.",
                                                      new TimeoutException("The deny-read refresh gate acquisition timed out."));
            SandboxSetupPayload payload;
            try
            {
                string? pinBlockReason = null;
                using var pinnedHomeHandle = windowHome is not null && OperatingSystem.IsWindows()
                    ? AuthorizedReadDisableFile.TryPinVerifiedWindowHome(
                        windowHome, "authorized preflight", out pinBlockReason)
                    : null;
                if (windowHome is not null && OperatingSystem.IsWindows() && pinnedHomeHandle is null)
                {
                    phase = "pin-window-home";
                    throw new ProcessExecutionStartException(
                        pinBlockReason ??
                        $"The pinned authorized sandbox home '{effectiveHome}' could not be verified before refresh.",
                        new InvalidOperationException("Pinned window home verification failed."));
                }

                phase = "inspect";
                var status = await stateInspector.InspectAsync(cancellationToken).ConfigureAwait(false);
                if (!status.Ready)
                {
                    SandboxDiagnosticLog.Event("readiness", $"blocked problems=[{string.Join(" | ", status.Problems)}]");
                    throw new ProcessExecutionStartException("The Windows sandbox is not ready; refusing to execute: " +
                                                             string.Join("; ", status.Problems),
                                                             new
                                                                 InvalidOperationException("Sandbox readiness check failed; failing closed without fallback."));
                }

                if (networkAccessEnabled)
                {
                    var onlineStatus = windowHome is null
                        ? await _inspectOnlineAccount(cancellationToken).ConfigureAwait(false)
                        : await stateInspector.InspectOnlineAccountAsync(cancellationToken).ConfigureAwait(false);
                    if (!onlineStatus.Ready)
                    {
                        SandboxDiagnosticLog.Event("readiness",
                                                   $"online-blocked problems=[{string.Join(" | ", onlineStatus.Problems)}]");
                        throw new
                            ProcessExecutionStartException("The Windows sandbox online account is not ready; refusing network-enabled execution: " +
                                                           string.Join("; ", onlineStatus.Problems),
                                                           new
                                                               InvalidOperationException("Online sandbox readiness check failed; failing closed without fallback."));
                    }
                }

                // 每命令 refresh 的 grant 范围仍冻结于 Prepare（活动快照不在执行期查询）；deny-read 在
                // 冻结语义集之上叠加 helper 拒读簿记的只增并集——该并集是执行期唯一实时源，且只收窄
                // （只追加 deny，绝不授读、绝不撤销既有 deny）。[读簿记 → 合并 → refresh → 簿记持久化]
                // 运行在按 home 键控的跨进程拒读刷新门内：后到的 refresh 必然重新读到先到者已持久化的
                // 条目，撤销集不会收缩共享主体依赖的 deny；门等待本身 fail-closed（超时=命令未启动）。
                phase   = "payload";
                payload = _policy.CreateSetupPayload(effectiveComponents, execution.WorkingDirectory,
                                                     Environment.UserName, true, execution.GrantScope);
                // 门内复核最终写根（含基线写根、临时写根与 grant 写根）不得覆盖共享 home 下后来登记的另一端组件或 C1 路径：
                // 本校验与组合期登记共用同一把按 home 键控的跨进程刷新门，消除跨端并发竞态。
                // 运行时临时槽容器的双向互斥不依赖共享清单，也不要求容器已创建：refresh 前无条件显式校验一次。
                phase = "protected-paths-check";
                ValidateManagedScratchReadRoots(effectiveHome, execution.GrantScope);
                WindowsSandboxComposer.ValidateWriteRootsAgainstRuntimeTempSlotContainer(payload.WriteRoots,
                                                                                         effectiveHome,
                                                                                         "sandbox refresh write root");
                WindowsSandboxComposer.ValidateWriteRootsAgainstManagedScratch(payload.WriteRoots, effectiveHome,
                                                                              "sandbox refresh write root");
                WindowsSandboxComposer.ValidateWriteRootsAgainstRegisteredProtectedPaths(payload.WriteRoots,
                                                                                         effectiveHome,
                                                                                         "sandbox refresh write root");
#if DEBUG
                // run id 经 AsyncLocal 流入本轮 union/helper/validate 诊断事件；不新增参数，也不改变执行语义。
                SandboxDiagnosticLog.BeginRun(Guid.NewGuid().ToString("N")[..8]);
#endif
                // 门内重读簿记做只增并集：会话冻结期间另一端写入簿记的条目同样被并入，refresh
                // 不撤销共享主体依赖的既有 deny；簿记不可读经瞬态重试后 fail-closed，命令保持未启动。
                phase   = "deny-read-union";
                payload = ApplyDenyReadBookkeepingUnion(payload, effectiveHome);
                phase   = "refresh";
                SandboxDiagnosticLog.Event("refresh",
                                           $"request workspace='{_policy.WorkspaceRoot}' cwd='{execution.WorkingDirectory}' " +
                                           $"writeRoots=[{string.Join(";", payload.WriteRoots)}] denyWriteCount={payload.DenyWritePaths.Count} " +
                                           $"denyReadCount={payload.DenyReadPaths.Count} version={payload.Version} refreshOnly={payload.RefreshOnly}");
#if DEBUG
                // 宿主 token 单独成行并显式标注 subject=host；不得与 helper 实际身份混淆。
                SandboxProcessDiagnostics.LogHostToken();
#endif
                await _setupInvoker
                     .RefreshAsync(payload, cancellationToken).ConfigureAwait(false);
                SandboxDiagnosticLog.Event("refresh", $"helper-finished elapsedMs={stopwatch.ElapsedMilliseconds}");

                if (windowHome is not null &&
                    !AuthorizedReadDisableFile.VerifyPostRefreshWindowHome(
                        windowHome, pinnedHomeHandle, payload,
                        AuthorizedReadDisableFile.TryCaptureCanonicalHomeIdentity,
                        "authorized preflight", out var postBlockReason))
                {
                    phase = "post-refresh-home-check";
                    throw new ProcessExecutionStartException(
                        postBlockReason ??
                        $"The authorized refresh could not be confirmed on '{effectiveHome}'.",
                        new InvalidOperationException("Post-refresh window home verification failed."));
                }
            }
            catch (Exception ex) when (SandboxRefreshExitUncertainty.TryGetConfirmation(ex, out var confirmation))
            {
                SandboxDiagnosticLog.Event("refresh",
                                           $"helper-exit-uncertain type={ex.GetType().Name} elapsedMs={stopwatch.ElapsedMilliseconds}");
                lease.ReleaseWhenConfirmed(confirmation!);
                throw;
            }
            finally
            {
                // 后续读写根校验在门外运行。
                lease.Dispose();
            }

            stopwatch.Restart();
            phase = "validate";
            SandboxDiagnosticLog.Event("validate",
                                       $"start writeRoots=[{string.Join(";", payload.WriteRoots)}] readRootCount={payload.ReadRoots.Count}");
            await SandboxPostRefreshValidation
                 .ValidateAsync(payload, _validateWriteAcls, _validateReadRootReadiness, cancellationToken)
                 .ConfigureAwait(false);
            SandboxDiagnosticLog.Event("validate", $"passed elapsedMs={stopwatch.ElapsedMilliseconds}");
        }
        catch (OperationCanceledException ex)
        {
            SandboxDiagnosticLog.Event("preflight",
                                       $"phase={phase} cancelled type={ex.GetType().Name} elapsedMs={stopwatch.ElapsedMilliseconds}");
            throw;
        }
        catch (ProcessExecutionStartException ex)
        {
            // 读根就绪门已带启动期语义（阶段与未就绪读根在消息内）：保留原始异常，不再叠加 refresh 前缀。
            SandboxDiagnosticLog.Event("preflight",
                                       $"phase={phase} failed elapsedMs={stopwatch.ElapsedMilliseconds} type={ex.GetType().Name}");
            throw;
        }
        catch (Exception ex)
        {
            SandboxDiagnosticLog.Event("preflight",
                                       $"phase={phase} failed elapsedMs={stopwatch.ElapsedMilliseconds} type={ex.GetType().Name}");
            throw new ProcessExecutionStartException($"The sandbox ACL refresh failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         在冻结语义 deny 集之上叠加 helper 拒读簿记的只增并集：语义集 ∪ 全部主体的可配对
    ///         簿记条目，去重后替换 payload 的 deny_read_paths。与首次准备共用
    ///         <see cref="SandboxDenyReadBookkeeping.Merge" /> 同一实现；只增不减——会话冻结期间
    ///         另一端写入簿记的条目同样被并入。调用方须持有按 home 键控的拒读刷新门，使
    ///         [读簿记 → 合并 → refresh → 持久化] 跨进程串行化。
    ///     </para>
    ///     <para>
    ///         Folds the helper deny-read bookkeeping into the frozen semantic deny set as an
    ///         add-only union: the semantic set plus every principal's pairable bookkeeping entries,
    ///         deduplicated into the payload's deny_read_paths. Shares
    ///         <see cref="SandboxDenyReadBookkeeping.Merge" /> with the first preparation; strictly
    ///         add-only — entries another side writes while this session is frozen are folded in too.
    ///         The caller must hold the home-keyed deny-read refresh gate so
    ///         [read → merge → refresh → persist] stays serialized across processes.
    ///     </para>
    /// </summary>
    private SandboxSetupPayload ApplyDenyReadBookkeepingUnion(
        SandboxSetupPayload payload, string sandboxHome)
    {
        var (denyPaths, bookkeepingEntries, bookkeepingMerged) = SandboxDenyReadBookkeeping.Merge(
            "per-command refresh", payload.DenyReadPaths, payload.ReadRoots, sandboxHome);
        var unioned = SandboxIsolationPolicy.Deduplicate(denyPaths);
        SandboxDiagnosticLog.Event("deny-read-union",
                                   $"bookkeepingEntries={bookkeepingEntries} bookkeepingMerged={bookkeepingMerged} " +
                                   $"denyReadCount={unioned.Count}");
        return payload with { DenyReadPaths = unioned };
    }

    /// <summary>
    ///     <para>在 home 门内复核静态和本次授权读根，基线广泛读根沿用既有契约。</para>
    ///     <para>Rechecks configured and granted read roots under the home gate, preserving broad baseline roots.</para>
    /// </summary>
    private void ValidateManagedScratchReadRoots(string sandboxHome, SandboxGrantScope? grantScope)
    {
        var container = SandboxManagedNuGetScratchLayout.ContainerDirectory(sandboxHome);
        var readRoots = _policy.EffectiveReadRoots.Select(root => (Root: root, Label: "additional read root"))
                               .Concat((grantScope?.ReadRoots ?? []).Select(root => (Root: root, Label: "grant read root")));
        foreach (var (root, label) in readRoots)
        {
            if (!WindowsSandboxComposer.OverlapsProtection(root, container)) continue;

            throw new ProcessExecutionStartException(
                $"The {label} '{root}' overlaps the managed NuGet scratch container '{container}'; " +
                "host-managed scratch paths cannot be exposed to the sandbox.",
                new InvalidOperationException("A configured or granted read root overlaps the managed NuGet scratch container."));
        }
    }

    private async Task<WindowsSandboxAccount> LoadAccount(
        bool                      networkAccessEnabled,
        bool                      authorizedReads,
        AuthorizedReadWindowHome? windowHome,
        WindowsSandboxComponents  effectiveComponents,
        CancellationToken         cancellationToken)
    {
        try
        {
            var credentialSource = windowHome is null
                ? _credentialSource
                : _credentialSourceFactory is not null
                    ? _credentialSourceFactory(effectiveComponents)
                    : _credentialSource is SandboxCredentialReader
                        ? new SandboxCredentialReader(effectiveComponents)
                        : _credentialSource;

            // 生效在线时必须以在线账户启动 runner；任何失败都 fail closed，不降级离线账户。
            // 获批读执行切换到专用授权账户（离线↔AuthOff、在线↔AuthOn），凭据缺失或代际不足
            // 在凭据读取处明确失败，绝不回退普通沙箱账户。
            // While effectively online the runner must launch under the online account; every
            // failure fails closed without demoting to offline. An approved-read execution
            // switches to the dedicated authorization accounts (offline↔AuthOff, online↔AuthOn);
            // missing credentials or an insufficient generation fail explicitly at credential
            // loading and never fall back to the ordinary sandbox accounts.
            return await (authorizedReads
                    ? networkAccessEnabled
                        ? credentialSource.LoadAuthorizedOnlineAccount(cancellationToken)
                        : credentialSource.LoadAuthorizedOfflineAccount(cancellationToken)
                    : networkAccessEnabled
                        ? credentialSource.LoadOnlineAccount(cancellationToken)
                        : credentialSource.LoadOfflineAccount(cancellationToken))
               .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ProcessExecutionStartException($"Failed to load the sandbox account credentials: {ex.Message}",
                                                     ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         在按 home 键控的拒读刷新门内先复核当前部署主体与租约主体，再解析 capability SID 并确保受管 NuGet
    ///         scratch，使主体判定、SID 表写回与 scratch ACL 校验共用同一 home 代际。C2 verified home pin 覆盖
    ///         这些操作；runner 启动与桌面创建不持门，此处无 helper 参与，门经 Dispose 直接归还。
    ///     </para>
    ///     <para>
    ///         Rechecks the current deployed principals against the lease inside the home-keyed deny-read refresh gate,
    ///         then resolves capability SIDs and ensures the managed NuGet scratch, so principal verification, SID
    ///         writes, and scratch ACL validation use one home generation. The verified C2 home pin covers these
    ///         operations. Desktop creation and runner launch happen after the gate is released; no helper participates
    ///         here.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task<IReadOnlyList<string>> ResolveCapabilitySids(
        PreparedProcessExecution  execution,
        AuthorizedReadWindowHome? windowHome,
        WindowsSandboxComponents  effectiveComponents,
        WindowsSandboxAccount     account,
        bool                      authorizedReadRequired,
        SandboxRuntimeTempSlotPrincipals slotPrincipals,
        string                    slotCapabilitySid,
        int                       slotIndex,
        bool                      writableToken,
        IReadOnlyDictionary<string, string> spawnEnvironment,
        CancellationToken         cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows sandbox backend is available on Windows only.");

        var effectiveHome = effectiveComponents.SandboxHome;
        ISandboxDenyReadRefreshGateHandle? gate = null;
        try
        {
            // SID 表操作与 scratch ACL 准备共用此 home 临界区，避免并行 refresh 后仍按旧部署组改 ACL。
            gate = await _denyReadRefreshGate
                         .TryAcquireAsync(effectiveHome, _limits.DenyReadRefreshGateTimeout,
                                          cancellationToken).ConfigureAwait(false)
                   ?? throw new
                       ProcessExecutionStartException($"The deny-read refresh gate for sandbox home '{effectiveHome}' " +
                                                      $"was not acquired within {(int)_limits.DenyReadRefreshGateTimeout.TotalSeconds}s " +
                                                      "before resolving capability SIDs and preparing managed scratch; the command was not started, so the shared " +
                                                      "capability SID table is never written without the gate. Retry the command once " +
                                                      "the concurrent refresh completes.",
                                                      new TimeoutException("The deny-read refresh gate acquisition timed out."));
            string? pinBlockReason = null;
            using var pinnedHomeHandle = windowHome is not null
                ? AuthorizedReadDisableFile.TryPinVerifiedWindowHome(
                    windowHome, "capability SID and managed NuGet scratch preparation", out pinBlockReason)
                : null;
            if (windowHome is not null && pinnedHomeHandle is null)
                throw new ProcessExecutionStartException(
                    pinBlockReason ??
                    $"The pinned authorized sandbox home '{effectiveHome}' could not be verified before resolving capability SIDs.",
                    new InvalidOperationException("Pinned window home verification failed."));

            // 等待槽位期间，读根的最终落点和组 SID 都可能变化。
            ValidateManagedScratchReadRoots(effectiveHome, execution.GrantScope);
            // 槽位等待在门外完成，等门期间组 SID 可能已变化：此刻在最终 home 门内、spawn 之前无条件复核，
            // 不一致按启动期失败由现有生命周期退役未使用槽位。测试注入的解析器同样参与复核。
            RequireCurrentSlotPrincipals(account, effectiveComponents, authorizedReadRequired, slotPrincipals);
            RequireCurrentNuGetCacheBinding(spawnEnvironment);

            var capabilitySidStore = windowHome is null
                ? _capabilitySidStore
                : new SandboxCapabilitySidStore(effectiveComponents);

            // cwd 必须与 refresh 的 command_cwd 一致，使 spawn token 的工作区 SID 匹配目录 ACE。
            // 此约束与 Rust 的 workspace_write_cap_sid_for_root 保持一致。
            // grant 冻结写根一并并入 SID 解析：refresh payload 已含相同根（先 refresh 后解析，
            // 与基线写根共享 helper 写入的同一张 SID 表）。
            var capabilitySids = await capabilitySidStore
                                      .ResolveForPolicy(_policy, execution.GrantScope?.WriteRoots,
                                                        execution.WorkingDirectory, cancellationToken)
                                      .ConfigureAwait(false);
            // 保持既有顺序：NUL ACL 只取 capability 表解析结果首项，scratch SID 尚未追加。
            _allowNullDeviceAccess(new SecurityIdentifier(capabilitySids[0]));

            if (writableToken)
            {
                capabilitySids = [..capabilitySids, slotCapabilitySid];
                SandboxDiagnosticLog.Event("runtime-tmp-slot", $"capability-sid-appended slot={slotIndex}");
            }
            else
            {
                SandboxDiagnosticLog.Event("runtime-tmp-slot",
                                           $"capability-sid-not-appended slot={slotIndex} kind=read-only " +
                                           $"writeRoots={_policy.EffectiveWriteRoots.Count}");
            }

            if (_nugetScratchRoot is { } scratchRoot)
            {
                var (scratchKey, _) = SandboxManagedNuGetScratchLayout.RequireKeyDirectory(scratchRoot);
                var lexicalScratchHome = Path.GetDirectoryName(
                    Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(scratchRoot)))!);
                var canonicalHome = SandboxFinalPathResolver.TryGetFinalPath(effectiveHome);
                var canonicalScratchHome = lexicalScratchHome is null
                    ? null
                    : SandboxFinalPathResolver.TryGetFinalPath(lexicalScratchHome);
                if (canonicalHome is null || canonicalScratchHome is null)
                    throw new ProcessExecutionStartException(
                        $"The active sandbox home '{effectiveHome}' or managed NuGet scratch '{scratchRoot}' " +
                        "home ancestor could not be resolved to a canonical final path while holding the home gate; refusing to " +
                        "apply an unverified managed-group ACL.",
                        new InvalidOperationException("Canonical managed NuGet scratch path resolution failed."));

                if (!string.Equals(canonicalScratchHome, canonicalHome, StringComparison.OrdinalIgnoreCase))
                    throw new ProcessExecutionStartException(
                        $"The managed NuGet scratch home '{canonicalScratchHome}' does not match the active sandbox " +
                        $"home '{canonicalHome}'; refusing to apply stale managed groups.",
                        new InvalidOperationException("Managed NuGet scratch home mismatch."));

                // 保留原容器与 key 叶名，让初始化器沿句柄链拒绝容器/key 重解析点。
                var canonicalKeyPath = Path.Combine(canonicalHome,
                                                    SandboxManagedNuGetScratchLayout.ContainerDirectoryName,
                                                    scratchKey);
                try
                {
                    // 只在确需改 ACL 时重新核对本机组，避免把等门前取得的旧主体持久化为新一代。
                    Action? verifyRepairPrincipals = _resolveSlotPrincipals is null
                        ? () => RequireCurrentScratchGroups(slotPrincipals)
                        : null;
                    var scratchSpawn = _ensureScratch(canonicalKeyPath, slotPrincipals,
                                                      capabilitySids, writableToken, verifyRepairPrincipals);
                    capabilitySids = scratchSpawn.CapabilitySids;
                    if (writableToken)
                        SandboxDiagnosticLog.Event("managed-nuget-scratch",
                                                   $"capability-sid-appended path='{scratchSpawn.Scratch.Directory}'");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    SandboxDiagnosticLog.Event("managed-nuget-scratch",
                                               $"validation-failed path='{canonicalKeyPath}' " +
                                               $"type={ex.GetType().Name}");
                    throw new ProcessExecutionStartException(
                        $"The managed NuGet scratch '{canonicalKeyPath}' failed its pre-spawn contract validation: " +
                        ex.Message, ex);
                }
            }

            return capabilitySids;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ProcessExecutionStartException)
        {
            // 门限时获取的启动期拒绝原样上抛，不叠加解析失败前缀。
            throw;
        }
        catch (Exception ex)
        {
            throw new ProcessExecutionStartException($"Failed to resolve sandbox capability SIDs: {ex.Message}", ex);
        }
        finally
        {
            // 本段无 helper 参与；SID 解析或 scratch 准备失败时命令未启动，直接归还门。
            gate?.Dispose();
        }
    }

    private void RequireCurrentNuGetCacheBinding(IReadOnlyDictionary<string, string> spawnEnvironment)
    {
        if (NuGetCacheBinding is not { } expected) return;

        try
        {
            RequireSamePath("NUGET_PACKAGES", expected.Packages, WindowsSandboxPolicyPlanner.RequireEffectiveBindingPath(
                spawnEnvironment, "NUGET_PACKAGES", resolveFinalPath : RequireFinalPath));
            RequireSamePath("NUGET_SCRATCH", expected.Scratch, WindowsSandboxPolicyPlanner.RequireEffectiveBindingPath(
                spawnEnvironment, "NUGET_SCRATCH", resolveFinalPath : RequireFinalPath));
            RequireSamePath("NUGET_HTTP_CACHE_PATH", expected.HttpCache,
                WindowsSandboxPolicyPlanner.ResolveEffectiveHttpCacheRoot(spawnEnvironment, _slotEnvironmentExtras,
                                                                         RequireFinalPath));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException
                                       or UnauthorizedAccessException)
        {
            throw new ProcessExecutionStartException(
                $"The managed NuGet cache binding could not be verified before spawn: {ex.Message} Recompose the sandbox before retrying.",
                ex);
        }

        static string RequireFinalPath(string path) =>
            SandboxFinalPathResolver.TryGetFinalPathAllowMissing(path) ??
            throw new InvalidOperationException($"The final cache or scratch location '{path}' could not be resolved.");

        static void RequireSamePath(string variable, string? expectedPath, string? actualPath)
        {
            if (!string.Equals(actualPath, expectedPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The effective {variable} no longer matches its declared binding.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RequireCurrentScratchGroups(SandboxRuntimeTempSlotPrincipals principals)
    {
        var deployed = SandboxRuntimeTempSlotPrincipalsResolver.TryResolveSharedGroups();
        if (deployed is null || !deployed.ToHashSet().SetEquals(principals.SandboxSharedSids))
            throw new InvalidOperationException(
                "The deployed managed sandbox groups could not be verified against this execution's principals. " +
                "Retry the command with current sandbox principals before repairing the managed NuGet scratch ACL.");
    }

    private PrivateDesktop CreateDesktop(WindowsSandboxAccount account)
    {
        try
        {
            return _desktopFactory.CreatePrivateDesktop(account.AccountSid);
        }
        catch (Exception ex)
        {
            throw new ProcessExecutionStartException($"Failed to create the private sandbox desktop: {ex.Message}", ex);
        }
    }

    private RunnerSpawnRequest BuildSpawnRequest(
        PreparedProcessExecution execution,
        WindowsSandboxComponents effectiveComponents,
        IReadOnlyList<string>    capabilitySids,
        string                   desktopName,
        bool                     networkAccessEnabled,
        Dictionary<string, string> spawnEnvironment)
    {
        var timeoutMilliseconds = (ulong)execution.TimeoutSeconds * 1000;
        if (timeoutMilliseconds > MaximumRunnerTimeoutMilliseconds)
            timeoutMilliseconds = MaximumRunnerTimeoutMilliseconds;

        return new RunnerSpawnRequest
        {
            Command          = [execution.Executable, .. execution.Arguments],
            WorkingDirectory = execution.WorkingDirectory,
            Environment      = spawnEnvironment,
            PermissionProfile = _policy.SpawnProfile with
            {
                Network = SandboxNetworkPolicyParser.ToProfileValue(networkAccessEnabled
                                                                        ? SandboxNetworkPolicy.Enabled
                                                                        : SandboxNetworkPolicy.Restricted)
            },
            WorkspaceRoots             = [_policy.WorkspaceRoot],
            SandboxDirectory           = effectiveComponents.SandboxDirectory,
            RealSandboxHome            = effectiveComponents.SandboxHome,
            CapabilitySids             = capabilitySids,
            NetworkProxyRestrictingSid = null,
            TimeoutMilliseconds        = timeoutMilliseconds,
            Tty                        = false,
            StdinOpen                  = false,
            PrivateDesktopName         = desktopName
        };
    }

    /// <summary>
    ///     <para>
    ///         从冻结目标环境构造 spawn 字典；仅生效在线时合并代理环境，并最后移除已知秘密对应的
    ///         环境变量。"受限执行的 env 无代理键"指默认派生路径——代理键只在生效在线时由后端注入；
    ///         可信显式 extraEnvironment 是优先级更高的显式覆盖，可为受限子进程携带代理键（不推荐）。
    ///     </para>
    ///     <para>
    ///         Builds the spawn dictionary from the frozen target environment; the
    ///         proxy environment merges only while the effective network is online,
    ///         and known-secret keys are removed last. "A restricted execution env
    ///         never carries proxy keys" describes the default derived path — the
    ///         backend injects proxy keys only while online; the trusted explicit
    ///         extraEnvironment is a higher-priority explicit override and may carry
    ///         proxy keys for restricted child processes (not recommended).
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         wire 模型要求可变 Dictionary；原环境已由可信 allowlist 构建，
    ///         再次移除秘密键用于防止键复用，不替代前置清理。
    ///     </para>
    ///     <para>
    ///         The wire model requires a mutable Dictionary; the source environment already uses a trusted allowlist.
    ///         Removing secret keys again guards against key reuse and does not replace earlier cleanup.
    ///     </para>
    /// </remarks>
    private Dictionary<string, string> BuildSpawnEnvironment(
        IReadOnlyDictionary<string, string> slotEnvironment, bool networkAccessEnabled)
    {
        var environment = new Dictionary<string, string>(slotEnvironment, StringComparer.OrdinalIgnoreCase);
        if (networkAccessEnabled)
            foreach (var (name, value) in _proxyEnvironment)
                environment[name] = value;

        foreach (var secret in _knownSecrets) environment.Remove(secret.Key);

        return environment;
    }

    /// <summary>
    ///     <para>
    ///         按本次独占槽位重建目标环境：槽位可写目录、显式 <c>SandboxTempRoot</c>、组合期可信覆盖层
    ///         （含受管 <c>NUGET_SCRATCH</c> 默认值与 Git 配置）、已知密钥过滤，最后按 spawn 语义把工具根追加到
    ///         PATH 末尾；代理环境留给 spawn 字典构造按生效网络追加，保持 base env → 代理 → 密钥移除的顺序。
    ///     </para>
    ///     <para>
    ///         Rebuilds the target environment for this exclusive slot: the slot writable directory, the explicit
    ///         <c>SandboxTempRoot</c>, the composition-time trusted override layer (the managed
    ///         <c>NUGET_SCRATCH</c> default and the Git configuration), known-secret filtering, and finally the
    ///         tools root appended to the end of PATH as at spawn; the proxy environment stays for the
    ///         spawn-dictionary construction to append per effective network, keeping the base env → proxy →
    ///         secret-removal order.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private IReadOnlyDictionary<string, string> BuildSlotEnvironment(SandboxRuntimeTempSlot slot) =>
        SandboxTargetEnvironment.BuildForSlot(slot.WritableDirectory, _explicitSandboxTempRoot, _toolsRoot,
                                              _slotEnvironmentExtras, _knownSecrets, HostEnvironmentSnapshot);

    /// <summary>
    ///     <para>
    ///         将已忽略的旧目录键及迁移提示写入本次执行的 stderr 捕获器，不包含任何环境值。
    ///     </para>
    ///     <para>
    ///         Writes ignored legacy directory keys and the migration hint to this execution's stderr capture,
    ///         without environment values.
    ///     </para>
    /// </summary>
    private async Task AppendLegacySlotEnvironmentNoticeAsync(
        IProcessOutputCapture stderrCapture, CancellationToken cancellationToken)
    {
        if (_legacyIgnoredSlotDirectoryKeys.Count == 0) return;

        var notice = "TinyHarness migration notice: frozen directory keys " +
                     $"[{string.Join(", ", _legacyIgnoredSlotDirectoryKeys)}] may be explicit overrides or legacy defaults; " +
                     "the legacy constructor cannot distinguish them, so the exclusive slot supplies these keys. " +
                     "Pass intentional overrides through slotEnvironmentExtras." + Environment.NewLine;
        await stderrCapture.AppendAsync(notice.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         未显式提供槽位环境覆盖层时的旧构造语义：从冻结目标环境派生覆盖层，剔除
    ///         <see cref="SandboxTargetEnvironment.SlotUserDirectoryVariables" /> 中由本次槽位接管的键，其余键
    ///         （PATH、NUGET_PACKAGES、Git 配置、代理与自定义扩展）全部保留。该路径不追加工具根（冻结环境的 PATH
    ///         已含它），也绝不把旧的 tools-only PATH 重新注入。每个键名按采纳/忽略记录诊断；旧形态无法区分显式目录
    ///         覆盖与旧默认值，因此忽略项同时通过 <see cref="SandboxReleaseDiagnostic" /> 在 Release 中报告键名和
    ///         迁移路径（传入显式 slotEnvironmentExtras），绝不记录值；同一份脱敏消息也写入
    ///         <paramref name="diagnostics" />，供 <see cref="LegacySlotEnvironmentDiagnostics" /> 在 Release 中
    ///         直接暴露给调用方。
    ///     </para>
    ///     <para>
    ///         The legacy construction semantics when no slot environment override layer was supplied: derive the layer
    ///         from the frozen target environment, dropping the keys the slot takes over (see
    ///         <see cref="SandboxTargetEnvironment.SlotUserDirectoryVariables" />) while keeping every other key (PATH,
    ///         NUGET_PACKAGES, Git configuration, proxy, and custom extensions). This path appends no tools root (the
    ///         frozen PATH already carries it) and never re-injects a legacy tools-only PATH. Each key name is recorded
    ///         as adopted or ignored; because this shape cannot distinguish an explicit directory override from a legacy
    ///         default, ignored keys are also reported in Release through <see cref="SandboxReleaseDiagnostic" /> with
    ///         their names and a migration hint (pass explicit slotEnvironmentExtras). Values are never logged. The same
    ///         sanitized messages are added to <paramref name="diagnostics" /> so
    ///         <see cref="LegacySlotEnvironmentDiagnostics" /> exposes them to callers in Release without events.
    ///     </para>
    /// </summary>
    private static IReadOnlyDictionary<string, string> LegacySlotEnvironmentExtras(
        IReadOnlyDictionary<string, string> targetEnvironment, ICollection<string> diagnostics)
    {
        var extras       = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ignoredNames = new List<string>();
        foreach (var (name, value) in targetEnvironment)
        {
            if (SandboxTargetEnvironment.IsSlotUserDirectoryVariable(name))
            {
                ignoredNames.Add(name);
                var ignoredMessage =
                    $"frozen-user-directory-override-ignored name={name} " +
                    "reason=provided-by-exclusive-slot " +
                    "migration=pass-slotEnvironmentExtras";
                // Debug 文件日志、Release 可见通道与实例诊断共用同一份键名，值始终不进入诊断。
                SandboxDiagnosticLog.Event("slot-environment",
                                           $"frozen-user-directory-override-ignored name={name} " +
                                           "reason=provided-by-exclusive-slot");
                SandboxReleaseDiagnostic.Report("slot-environment", ignoredMessage);
                diagnostics.Add(ignoredMessage);
                continue;
            }

            extras[name] = value;
            SandboxDiagnosticLog.Event("slot-environment",
                                       $"derived-from-frozen-environment name={name} " +
                                       "reason=caller-passed-no-override-layer");
        }

        var summary =
            $"derived-extras keys={extras.Count} ignored={ignoredNames.Count} " +
            $"ignoredNames=[{string.Join(",", ignoredNames)}] toolsAppended=false " +
            "migration=pass-slotEnvironmentExtras-to-preserve-explicit-directory-overrides";
        SandboxDiagnosticLog.Event("slot-environment",
                                   $"derived-extras keys={extras.Count} ignored={ignoredNames.Count} toolsAppended=false");
        SandboxReleaseDiagnostic.Report("slot-environment", summary);
        diagnostics.Add(summary);
        return extras;
    }

    private async Task<ProcessExecutionResult> RunSessionToEndAsync(
        PreparedProcessExecution execution,  SandboxRunnerConnection connection,    RunnerSession         session,
        SemaphoreSlim            writerGate, IProcessOutputCapture   stdoutCapture, IProcessOutputCapture stderrCapture,
        CancellationToken        cancellationToken, Action onTimedOut, bool useUtf8Console, Action<bool> setCleanupDetail)
    {
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(execution.TimeoutSeconds) +
                                                         _limits.CommunicationGrace);
        using var         linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, watchdog.Token);
        RunnerExitOutcome outcome;
        try
        {
            outcome = await session.ExitTask.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (watchdog.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            onTimedOut();
            return await HandleUnresponsiveRunnerAsync(connection, session, writerGate,
                                                       stdoutCapture, stderrCapture).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return await HandleUserCancellationAsync(connection, session, writerGate,
                                                     stdoutCapture, stderrCapture,
                                                     cancellationToken).ConfigureAwait(false);
        }

        // 输出收尾可能抛错，槽位回收不能依赖最终返回值。
        if (outcome.TimedOut) onTimedOut();
        if (!await ReclaimRunnerAsync(connection).ConfigureAwait(false))
            throw new
                ToolExecutionUncertainException($"The sandbox runner did not exit within {(int)_limits.RunnerExitTimeout.TotalSeconds}s " +
                                                "after reporting the command exit and could not be reclaimed.");

        await AwaitReadLoopAsync(session).ConfigureAwait(false);
        if (outcome.FailureMessage is not null) setCleanupDetail(true);
        try
        {
            await session.FlushDecodersAsync().ConfigureAwait(false);
            await CompleteCapturesAsync(stdoutCapture, stderrCapture).ConfigureAwait(false);
        }
        catch (Exception ex) when (useUtf8Console && outcome.FailureMessage is not null)
        {
            // 保留协议故障的不确定性分类，避免收尾异常使存活后代被移交。
            throw new ToolExecutionUncertainException(outcome.FailureMessage, ex);
        }

        if (outcome.FailureMessage is { } failure)
            throw new ToolExecutionUncertainException(failure);

        return new ProcessExecutionResult(outcome.ExitCode, outcome.TimedOut, null);
    }

    /// <summary>
    ///     <para>终止超时后无响应的 runner，限时回收并保留已捕获输出。</para>
    ///     <para>
    ///         Terminates an unresponsive runner after timeout,
    ///         reclaims it within deadlines, and retains captured output.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         先发送 terminate 并等待终态，超时后强制杀除。
    ///         后端超时标志始终为 true；缺少 exit 帧时退出码为 null，不补造结果。
    ///     </para>
    ///     <para>
    ///         Sends terminate and waits for a verdict before forcing a kill on deadline expiry.
    ///         The backend timeout flag remains true; without an exit frame the exit code is null, never fabricated.
    ///     </para>
    /// </remarks>
    /// <exception cref="ToolExecutionUncertainException">
    ///     <para>无法确认 runner 已回收。</para>
    ///     <para>Runner reclamation cannot be confirmed.</para>
    /// </exception>
    private async Task<ProcessExecutionResult> HandleUnresponsiveRunnerAsync(
        SandboxRunnerConnection connection,    RunnerSession         session, SemaphoreSlim writerGate,
        IProcessOutputCapture   stdoutCapture, IProcessOutputCapture stderrCapture)
    {
        await TrySendTerminateAsync(connection, writerGate).ConfigureAwait(false);
        RunnerExitOutcome outcome;
        try
        {
            outcome = await session.ExitTask.WaitAsync(_limits.TerminationDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await KillAndReclaimAsync(connection).ConfigureAwait(false);
            await AwaitReadLoopAsync(session).ConfigureAwait(false);
            await session.FlushDecodersAsync().ConfigureAwait(false);
            await CompleteCapturesAsync(stdoutCapture, stderrCapture).ConfigureAwait(false);
            return new ProcessExecutionResult(null, true, null);
        }

        if (!await ReclaimRunnerAsync(connection).ConfigureAwait(false))
            throw new
                ToolExecutionUncertainException($"The sandbox runner did not exit within {(int)_limits.RunnerExitTimeout.TotalSeconds}s " +
                                                "after the command timeout and could not be reclaimed.");

        await AwaitReadLoopAsync(session).ConfigureAwait(false);
        await session.FlushDecodersAsync().ConfigureAwait(false);
        await CompleteCapturesAsync(stdoutCapture, stderrCapture).ConfigureAwait(false);

        // 后端已强制超时；即使 runner 未标超时，被终止的命令也不是自然完成。
        return new ProcessExecutionResult(outcome.ExitCode, true,
                                          outcome.FailureMessage is { } failure
                                              ? new ProcessExecutionFailure(failure)
                                              : null);
    }

    private async Task<ProcessExecutionResult> HandleUserCancellationAsync(
        SandboxRunnerConnection connection,    RunnerSession         session, SemaphoreSlim writerGate,
        IProcessOutputCapture   stdoutCapture, IProcessOutputCapture stderrCapture,
        CancellationToken       cancellationToken)
    {
        // 清理使用独立期限，不能被用户已取消的 token 跳过。
        await TrySendTerminateAsync(connection, writerGate).ConfigureAwait(false);
        try
        {
            await session.ExitTask.WaitAsync(_limits.TerminationDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await KillAndReclaimAsync(connection).ConfigureAwait(false);
        }

        if (!await ReclaimRunnerAsync(connection).ConfigureAwait(false))
            throw new
                ToolExecutionUncertainException($"The sandbox runner did not exit within {(int)_limits.RunnerExitTimeout.TotalSeconds}s " +
                                                "after cancellation and could not be reclaimed.");

        await AwaitReadLoopAsync(session).ConfigureAwait(false);
        stdoutCapture.Discard();
        stderrCapture.Discard();
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Unreachable: cancellation must have thrown above.");
    }

    /// <summary>
    ///     <para>限时等待 runner 自然退出，超时后终止并等待杀除宽限。</para>
    ///     <para>
    ///         Waits for the runner to exit within its deadline,
    ///         then terminates it on timeout and waits through the kill grace.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>仅在等待确认退出后返回 true；终止时的退出竞态由后续等待确认。</para>
    ///     <para>
    ///         True only when a wait confirms exit;
    ///         an exit race during termination is resolved by the subsequent wait.
    ///     </para>
    /// </returns>
    private async Task ReclaimRunnerOrThrowUncertainAsync(SandboxRunnerConnection connection, string phase)
    {
        if (!await ReclaimRunnerAsync(connection).ConfigureAwait(false))
            throw new ToolExecutionUncertainException(
                $"The sandbox runner did not exit {phase} within {(int)_limits.RunnerExitTimeout.TotalSeconds}s " +
                $"(plus {(int)_limits.TerminationKillGrace.TotalSeconds}s kill grace) and could not be reclaimed.");
    }

    private async Task<bool> ReclaimRunnerAsync(SandboxRunnerConnection connection)
    {
        Exception? firstWaitError = null;
        try
        {
            if (await connection.WaitForExitAsync(_limits.RunnerExitTimeout).ConfigureAwait(false)) return true;
        }
        catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException)
        {
            // 原生句柄等待失败（如 WAIT_FAILED）属于退出未知，仍先尽力终止再二次确认。
            firstWaitError = ex;
        }

        try
        {
            connection.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            // 可能与自然退出竞态；后续等待仍须确认退出。
        }

        try
        {
            return await connection.WaitForExitAsync(_limits.TerminationKillGrace).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException)
        {
            throw new ToolExecutionUncertainException(
                $"Waiting for the sandbox runner process to exit failed ({ex.Message}); process exit is unconfirmed.",
                firstWaitError is null ? ex : new AggregateException(firstWaitError, ex));
        }
    }

    private async Task KillAndReclaimAsync(SandboxRunnerConnection connection)
    {
        try
        {
            connection.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            // 可能已经退出，但仍须由后续等待确认。
        }

        bool exited;
        try
        {
            exited = await connection.WaitForExitAsync(_limits.TerminationKillGrace).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException)
        {
            throw new ToolExecutionUncertainException(
                $"Waiting for the terminated sandbox runner process to exit failed ({ex.Message}); process exit is unconfirmed.",
                ex);
        }

        if (!exited)
            throw new
                ToolExecutionUncertainException($"Terminating the unresponsive sandbox runner did not complete within {(int)_limits.TerminationKillGrace.TotalSeconds}s.");
    }

    /// <summary>
    ///     <para>在收尾操作捕获器前限时等待会话读循环，不以等待异常覆盖原结束语义。</para>
    ///     <para>
    ///         Waits a bounded time for the session read loop before capture teardown,
    ///         without replacing the original termination semantics with wait failures.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         读循环内部将异常转换为会话状态，不会 fault。
    ///         正常等待结束后不再有并发 Append；超时不证明循环已退出，仍继续兜底收尾。
    ///     </para>
    ///     <para>
    ///         The read loop converts exceptions to session state and never faults.
    ///         Normal completion ends concurrent appends; a timeout does not confirm loop exit,
    ///         but fallback teardown still proceeds.
    ///     </para>
    /// </remarks>
    private async Task AwaitReadLoopAsync(RunnerSession session)
    {
        try
        {
            await session.ReadTask.WaitAsync(_limits.TerminationDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 未确认读循环退出也继续兜底收尾，不覆盖原结束语义。
        }
        catch (Exception)
        {
            // ReadFramesAsync 内部处理异常；防御性等待失败不得改变收尾结果。
        }
    }

    private static async Task CompleteCapturesAsync(IProcessOutputCapture stdoutCapture,
                                                    IProcessOutputCapture stderrCapture)
    {
        await stdoutCapture.AppendAsync(ReadOnlyMemory<char>.Empty, CancellationToken.None).ConfigureAwait(false);
        await stderrCapture.AppendAsync(ReadOnlyMemory<char>.Empty, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<bool> TrySendFrameAsync(SandboxRunnerConnection connection, SemaphoreSlim     writerGate,
                                               Func<Stream, Task>      writeFrame, CancellationToken cancellationToken)
    {
        try
        {
            await writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            await writeFrame(connection.Downstream).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
                                      or TimeoutException or OperationCanceledException or InvalidDataException
                                      or JsonException or NotSupportedException)
        {
            // terminate 写入期限取消按发送失败处理；spawn_request 路径由 ExecuteAsync 重新抛出用户取消。
            return false;
        }
        finally
        {
            writerGate.Release();
        }
    }

    private static bool IsPreSpawnRunnerErrorStage(string? stage) =>
        string.Equals(stage, "read_spawn_request", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(stage, "spawn_child", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> TrySendTerminateAsync(SandboxRunnerConnection connection, SemaphoreSlim writerGate)
    {
        // 必须 await，确保 writeCancellation 在整个等锁与写帧期间保持有效而不提前释放。
        using var writeCancellation = new CancellationTokenSource(_limits.TerminateWriteTimeout);
        return await TrySendFrameAsync(connection, writerGate,
                                       stream => RunnerFrameCodec.WriteControlFrameAsync(stream, "terminate",
                                                writeCancellation.Token),
                                       writeCancellation.Token)
                  .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>读取一次 runner 会话的握手、输出与终态帧，并维护对应任务状态。</para>
    ///     <para>
    ///         Reads handshake, output, and terminal frames for one runner session
    ///         and maintains the corresponding task states.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         output 经 base64 与跨帧 UTF-8 增量解码送入捕获器。
    ///         循环不受用户 token 取消，以便排空终态；exit、流关闭或 Dispose 结束读取。
    ///         握手前失败使握手任务失败，握手后缺失 exit 或协议损坏记录无退出码的失败终态。
    ///     </para>
    ///     <para>
    ///         Output is base64-decoded and incrementally UTF-8-decoded across frames into captures.
    ///         User cancellation does not cancel the loop, allowing terminal draining;
    ///         exit, stream closure, or Dispose ends reading.
    ///         Pre-handshake failures fault the handshake task;
    ///         missing exit or protocol damage after handshake records a failed end state without an exit code.
    ///     </para>
    /// </remarks>
    private sealed class RunnerSession : IDisposable
    {
        private readonly CancellationTokenSource _disposeSource = new();

        private readonly TaskCompletionSource<RunnerExitOutcome> _exit =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<RunnerHandshake> _handshake =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly IProcessOutputCapture _stderrCapture;
        private readonly Decoder               _stderrDecoder = Encoding.UTF8.GetDecoder();
        private readonly IProcessOutputCapture _stdoutCapture;
        private readonly Decoder               _stdoutDecoder = Encoding.UTF8.GetDecoder();
        private          bool                  _exitCompleted;
        private          bool                  _handshakeCompleted;

        private RunnerSession(IProcessOutputCapture stdoutCapture, IProcessOutputCapture stderrCapture)
        {
            _stdoutCapture = stdoutCapture;
            _stderrCapture = stderrCapture;
        }

        public Task<RunnerHandshake> HandshakeTask => _handshake.Task;

        public Task<RunnerExitOutcome> ExitTask => _exit.Task;

        /// <summary>
        ///     <para>读循环任务；未启动时已完成，循环异常转为会话状态而不使此任务 fault。</para>
        ///     <para>
        ///         The read-loop task, completed before startup;
        ///         loop exceptions become session state instead of faulting this task.
        ///     </para>
        /// </summary>
        public Task ReadTask { get; private set; } = Task.CompletedTask;

        public void Dispose()
        {
            _disposeSource.Cancel();
        }

        public static RunnerSession Start(SandboxRunnerConnection connection, IProcessOutputCapture stdoutCapture,
                                          IProcessOutputCapture   stderrCapture, bool useUtf8Console)
        {
            var session = new RunnerSession(stdoutCapture, stderrCapture);
            session.ReadTask = session.ReadFramesAsync(connection.Upstream, useUtf8Console);
            return session;
        }

        /// <summary>
        ///     <para>冲刷两条流的 UTF-8 解码尾部，将剩余字符送入对应捕获器。</para>
        ///     <para>
        ///         Flushes the UTF-8 decoder tails of both streams
        ///         into their corresponding captures.
        ///     </para>
        /// </summary>
        /// <remarks>
        ///     <para>仅在读循环退出后调用一次；不完整字符序列可能产生替换符。</para>
        ///     <para>
        ///         Call once after the read loop exits;
        ///         incomplete character sequences may produce replacement characters.
        ///     </para>
        /// </remarks>
        public async Task FlushDecodersAsync()
        {
            await FlushDecoderAsync(_stdoutDecoder, _stdoutCapture).ConfigureAwait(false);
            await FlushDecoderAsync(_stderrDecoder, _stderrCapture).ConfigureAwait(false);
        }

        private static async Task FlushDecoderAsync(Decoder decoder, IProcessOutputCapture capture)
        {
            // 空输入的最终 flush 只可能为尾部不完整序列产生替换符。
            var characters = new char[Encoding.UTF8.GetMaxCharCount(0)];
            var decoded    = decoder.GetChars(ReadOnlySpan<byte>.Empty, characters, true);
            if (decoded > 0)
                await capture.AppendAsync(characters.AsMemory(0, decoded), CancellationToken.None)
                             .ConfigureAwait(false);
        }

        private async Task ReadFramesAsync(Stream upstream, bool useUtf8Console)
        {
            try
            {
                while (true)
                {
                    // 确认帧不能靠同名字段的先后顺序决定进程身份或 UTF-8 能力。
                    var frame = await RunnerFrameCodec.ReadFrameAsync(upstream, _disposeSource.Token,
                                                                      rejectDuplicateProperties: useUtf8Console && !_handshakeCompleted)
                                                      .ConfigureAwait(false);
                    if (frame is null)
                    {
                        CompleteEof();
                        return;
                    }

                    switch (frame.Type)
                    {
                        case "spawn_ready" :
                            if (_handshakeCompleted)
                                throw new InvalidDataException("The runner sent a duplicate spawn_ready frame.");

                            var ready = RunnerFrameCodec.ParsePayload<RunnerSpawnReady>(frame);
                            if (useUtf8Console && ready.ProcessId == 0)
                                throw new InvalidDataException("The UTF-8 spawn_ready frame requires a nonzero process_id.");
                            if (useUtf8Console && ready.Utf8ConsoleApplied is not true)
                                throw new InvalidDataException(
                                    "The runner did not confirm UTF-8 console initialization (expected utf8_console_applied=true).");

                            CompleteHandshake(new RunnerHandshake(ready.ProcessId, null));
                            break;
                        case "output" :
                            if (!_handshakeCompleted)
                                throw new InvalidDataException("The runner sent output before spawn_ready.");

                            await PushOutputAsync(RunnerFrameCodec.ParsePayload<RunnerOutputPayload>(frame))
                               .ConfigureAwait(false);
                            break;
                        case "error" :
                            if (_handshakeCompleted)
                                throw new InvalidDataException("The runner sent an error frame after spawn_ready.");

                            var error = RunnerFrameCodec.ParsePayload<RunnerErrorPayload>(frame);
                            CompleteHandshake(new RunnerHandshake(null, error));
                            break;
                        case "exit" :
                            if (!_handshakeCompleted)
                                throw new InvalidDataException("The runner sent exit before spawn_ready.");

                            var exit = RunnerFrameCodec.ParsePayload<RunnerExitPayload>(frame);
                            if (_exitCompleted)
                                throw new InvalidDataException("The runner sent a duplicate exit frame.");

                            _exitCompleted = true;
                            _exit.TrySetResult(new RunnerExitOutcome(exit.ExitCode, exit.TimedOut, null));
                            return;
                        default :
                            throw new InvalidDataException($"The runner sent an unknown frame type '{frame.Type}'.");
                    }
                }
            }
            catch (Exception ex)
            {
                FailSession(ex);
            }
        }

        private void CompleteHandshake(RunnerHandshake handshake)
        {
            _handshakeCompleted = true;
            _handshake.TrySetResult(handshake);
        }

        private void CompleteEof()
        {
            if (!_handshakeCompleted)
            {
                _handshake.TrySetException(new
                                               IOException("The runner closed the pipe before spawn_ready; command execution state is unknown."));
            }
            else if (!_exitCompleted)
            {
                _exitCompleted = true;
                _exit.TrySetResult(new RunnerExitOutcome(null, false,
                                                         "The runner pipe closed before the exit frame; no command exit code is available."));
            }
        }

        private void FailSession(Exception ex)
        {
            if (!_handshakeCompleted)
            {
                _handshake.TrySetException(new IOException($"The runner session failed: {ex.Message}", ex));
            }
            else if (!_exitCompleted)
            {
                _exitCompleted = true;
                _exit.TrySetResult(new RunnerExitOutcome(null, false,
                                                         $"The runner session ended with a protocol failure: {ex.Message}"));
            }
        }

        private async Task PushOutputAsync(RunnerOutputPayload output)
        {
            if (output.Stream is not ("stdout" or "stderr"))
                throw new InvalidDataException($"The runner sent output for an unknown stream '{output.Stream}'.");

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(output.DataBase64);
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException($"The runner sent malformed base64 output: {ex.Message}", ex);
            }

            if (bytes.Length == 0) return;

            var decoder    = output.Stream == "stderr" ? _stderrDecoder : _stdoutDecoder;
            var capture    = output.Stream == "stderr" ? _stderrCapture : _stdoutCapture;
            var characters = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            var decoded    = decoder.GetChars(bytes, characters, false);
            if (decoded > 0)
                await capture.AppendAsync(characters.AsMemory(0, decoded), CancellationToken.None)
                             .ConfigureAwait(false);
        }
    }
}

/// <summary>
///     <para>runner 握手结果：spawn_ready 的进程 PID 或 error 的启动失败信息。</para>
///     <para>
///         The runner handshake result: a process PID from spawn_ready
///         or launch-failure details from error.
///     </para>
/// </summary>
internal sealed record RunnerHandshake(uint? ProcessId, RunnerErrorPayload? Error);

/// <summary>
///     <para>会话终态：exit 帧的退出码与超时标志，或无退出码的协议失败信息。</para>
///     <para>
///         The session end state: exit-frame code and timeout flag,
///         or protocol-failure details without an exit code.
///     </para>
/// </summary>
internal sealed record RunnerExitOutcome(int? ExitCode, bool TimedOut, string? FailureMessage);

/// <summary>
///     <para>持有按 home 获取的刷新门，直到离开刷新范围或将释放责任移交给 helper 退出确认任务。</para>
///     <para>Owns the home refresh gate until scope exit or transfer to the helper exit confirmation task.</para>
/// </summary>
internal sealed class SandboxRefreshGateLease : IDisposable
{
    private ISandboxDenyReadRefreshGateHandle? _handle;

    private SandboxRefreshGateLease(ISandboxDenyReadRefreshGateHandle handle) => _handle = handle;

    internal static async Task<SandboxRefreshGateLease?> TryAcquireAsync(
        ISandboxDenyReadRefreshGate gate, string home, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var handle = await gate.TryAcquireAsync(home, timeout, cancellationToken).ConfigureAwait(false);
        return handle is null ? null : new SandboxRefreshGateLease(handle);
    }

    internal void ReleaseWhenConfirmed(Task<bool> confirmation)
    {
        _handle!.ReleaseWhenConfirmed(confirmation);
        _handle = null;
    }

    public void Dispose() => _handle?.Dispose();
}
