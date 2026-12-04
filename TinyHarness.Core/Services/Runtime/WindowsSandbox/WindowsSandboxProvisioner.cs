using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         provisioning 计划：校验后的组件、构造完成的 setup payload、base64 形态与审计文件路径。
///         由 <see cref="WindowsSandboxProvisioner.BuildPlan" /> 产生；本身无副作用，不创建任何目录或
///         文件（tempRoot 只以路径形式进入 payload）。
///     </para>
///     <para>
///         The provisioning plan: validated components, the constructed setup
///         payload, its base64 form, and the audit file path. Produced by
///         <see cref="WindowsSandboxProvisioner.BuildPlan" />; it is side-effect
///         free and creates no directory or file (the temp root enters the payload
///         as a path only).
///     </para>
/// </summary>
public sealed record WindowsSandboxProvisionPlan
{
    public required WindowsSandboxComponents Components { get; init; }

    public required WindowsSandboxComponentResolution ResolvedComponents { get; init; }

    public SandboxFileIdentity? SetupIdentity { get; init; }

    public required SandboxSetupPayload Payload { get; init; }

    /// <summary>
    ///     <para>payload JSON 的规范字节（版本固定的 source-gen 序列化）。</para>
    ///     <para>The canonical bytes of the payload JSON (version-pinned source-generated serialization).</para>
    /// </summary>
    public required byte[] PayloadJson { get; init; }

    public required string Base64Payload { get; init; }

    /// <summary>
    ///     <para>payload JSON 字节的 SHA-256（大写十六进制），进入审计记录。</para>
    ///     <para>SHA-256 of the payload JSON bytes (uppercase hex), included in the audit record.</para>
    /// </summary>
    public required string PayloadSha256 { get; init; }

    /// <summary>
    ///     <para>&lt;home&gt;\.sandbox\tinyharness-provision.jsonl；仅在提权尝试结束后由 provisioner 创建。</para>
    ///     <para>
    ///         &lt;home&gt;\.sandbox\tinyharness-provision.jsonl; created by the provisioner only after an elevation attempt
    ///         ends.
    ///     </para>
    /// </summary>
    public required string AuditPath { get; init; }

    /// <summary>
    ///     <para>
    ///         显式 <c>SandboxTempRoot</c> 的绝对路径；未显式配置时为 null，表示每次执行使用独占槽位目录，
    ///         payload 中不存在静态临时根。
    ///     </para>
    ///     <para>
    ///         The absolute explicit <c>SandboxTempRoot</c>; null when unconfigured, meaning each execution uses its
    ///         exclusive slot directory and the payload carries no static temp root.
    ///     </para>
    /// </summary>
    public string? TempRoot { get; init; }

    /// <summary>
    ///     <para>
    ///         按生效 NUGET_PACKAGES 规范化路径映射的受管 scratch 根（绝对路径）；provisioning 只把它作为宿主侧
    ///         ACL/诊断信息，绝不进入 helper write_roots。
    ///     </para>
    ///     <para>
    ///         The managed scratch root mapped from the effective NUGET_PACKAGES normalized path (absolute);
    ///         provisioning treats it as host-side ACL/diagnostic information only, and it never enters the helper's
    ///         write_roots.
    ///     </para>
    /// </summary>
    public required string NuGetScratchRoot { get; init; }

    /// <summary>
    ///     <para>
    ///         生效的物理 NUGET_PACKAGES 根；提权前只读归属检查据此核对包缓存绑定，缺省时按 home 默认缓存推导。
    ///     </para>
    ///     <para>
    ///         The effective physical NUGET_PACKAGES root used by the pre-elevation read-only ownership check; when
    ///         absent, the home's default cache root is derived.
    ///     </para>
    /// </summary>
    public string? NuGetCacheRoot { get; init; }

    /// <summary>
    ///     <para>生效的 NuGet HTTP 缓存根；非空时其归属声明也纳入提权前只读检查。</para>
    ///     <para>
    ///         The effective NuGet HTTP cache root; when nonblank, its ownership declaration joins the
    ///         pre-elevation read-only check.
    ///     </para>
    /// </summary>
    public string? EffectiveHttpCacheRoot { get; init; }

    /// <summary>
    ///     <para>过滤后实际传给沙箱的包缓存根；归属声明键由此推导，不使用 scratch 目录名反推。</para>
    ///     <para>
    ///         The filtered package cache root actually delivered to the sandbox; ownership keys derive from it and
    ///         never from the scratch directory name.
    ///     </para>
    /// </summary>
    public required string EffectiveNuGetPackagesRoot { get; init; }

    /// <summary>
    ///     <para>过滤后实际传给 NuGet 的 scratch 根，可与 ACL 管理的派生 key 目录不同。</para>
    ///     <para>
    ///         The filtered scratch root actually delivered to NuGet; it may differ from the ACL-managed derived key
    ///         directory.
    ///     </para>
    /// </summary>
    public required string EffectiveNuGetScratchRoot { get; init; }

    /// <summary>
    ///     <para>归属声明使用的包缓存键，由生效包缓存根经最终路径接缝派生。</para>
    ///     <para>
    ///         The package cache key used by ownership declarations, derived from the effective package cache root
    ///         through the final-path seam.
    ///     </para>
    /// </summary>
    public required string EffectiveBindingCacheKey { get; init; }

    public required IReadOnlyList<string> AdditionalWriteRoots { get; init; }
}

/// <summary>
///     <para>provisioning 的终态。</para>
///     <para>The terminal outcomes of provisioning.</para>
/// </summary>
public enum SandboxProvisionOutcome
{
    /// <summary>
    ///     <para>提权 helper 以退出码 0 结束（事后状态见 PostInspection）。</para>
    ///     <para>The elevated helper finished with exit code 0 (see PostInspection for the follow-up status).</para>
    /// </summary>
    Completed,

    /// <summary>
    ///     <para>提权 helper 以非 0 退出码结束；SetupError 携带 setup_error.json 详情。</para>
    ///     <para>The elevated helper finished with a non-zero exit code; SetupError carries the setup_error.json details.</para>
    /// </summary>
    Failed,

    /// <summary>
    ///     <para>用户在 UAC 对话框拒绝提权。</para>
    ///     <para>The user declined elevation in the UAC dialog.</para>
    /// </summary>
    Declined,

    /// <summary>
    ///     <para>超时或取消；机器状态未知，不 kill 提权进程。</para>
    ///     <para>Timeout or cancellation; the machine state is unknown and the elevated process is never killed.</para>
    /// </summary>
    NotFinished
}

/// <summary>
///     <para>
///         provisioning 结果：终态、退出码、setup_error 描述、事后状态检查与审计写入失败说明
///         （审计尽力而为，失败不改写终态）。
///     </para>
///     <para>
///         The provisioning result: outcome, exit code, the setup_error
///         description, the post-run inspection, and an explanation when the
///         best-effort audit append failed (an audit failure never rewrites the
///         outcome).
///     </para>
/// </summary>
public sealed record WindowsSandboxProvisionResult
{
    public required SandboxProvisionOutcome Outcome { get; init; }

    public int? ExitCode { get; init; }

    /// <summary>
    ///     <para>Failed 时为 "code: message" 或 setup_error.json 缺失时的占位说明。</para>
    ///     <para>On Failed, a "code: message" string or a placeholder when setup_error.json is missing.</para>
    /// </summary>
    public string? SetupError { get; init; }

    /// <summary>
    ///     <para>Completed 时对 home 的重新检查；Ready 仍可能为 false（如 runner 未放置）。</para>
    ///     <para>
    ///         The post-run re-inspection of the home on Completed; Ready can still be false (e.g. the runner was not
    ///         placed).
    ///     </para>
    /// </summary>
    public WindowsSandboxStatus? PostInspection { get; init; }

    public string? AuditWriteError { get; init; }
}

/// <summary>
///     <para>
///         显式 provisioning 的 Core 编排：校验并构造 payload（复用组合器同一份 root/环境推导）、经
///         <see cref="ISandboxSetupElevator" /> 提权执行 setup.exe、读取 setup_error.json、事后重新检查
///         状态，并把每次提权尝试追加进轻量审计 JSONL。确认门、副作用展示与退出码映射属于 CLI；
///         日常执行路径仍由 <see cref="ProcessSandboxSetupInvoker" /> 只做 refresh，本类型不放宽它。
///     </para>
///     <para>
///         Core orchestration for explicit provisioning: it validates and builds
///         the payload (reusing the composer's exact root/environment
///         derivation), runs setup.exe through <see cref="ISandboxSetupElevator" />,
///         reads setup_error.json, re-inspects the home afterward, and appends
///         every elevation attempt to a lightweight audit JSONL. The confirmation
///         gate, the side-effect presentation, and exit-code mapping belong to the
///         CLI; the execution path keeps refreshing only via
///         <see cref="ProcessSandboxSetupInvoker" />, which this type never widens.
///     </para>
/// </summary>
public sealed class WindowsSandboxProvisioner
{
    private static readonly TimeSpan PostInspectionTimeout = TimeSpan.FromSeconds(15);
    private const    int                        ErrorSummaryLimit   = 400;
    private readonly ISandboxSetupElevator       _elevator;
    private readonly ISandboxDenyReadRefreshGate _denyReadRefreshGate;
    private readonly TimeSpan                    _denyReadGateTimeout;

    /// <summary>
    ///     <para>受管 scratch 刷新使用的部署感知组解析接缝；null 时查询本机受管组。</para>
    ///     <para>
    ///         The deployment-aware group-resolution seam used by the managed scratch refresh; null queries the local
    ///         managed groups.
    ///     </para>
    /// </summary>
    private readonly Func<WindowsSandboxComponents, IReadOnlyList<SecurityIdentifier>?>? _resolveScratchSharedGroups;

    /// <summary>
    ///     <para>创建 provisioning 编排器，使用真实本机受管组刷新 scratch。</para>
    ///     <para>Creates the provisioning orchestrator, using the real local managed groups for scratch refresh.</para>
    /// </summary>
    public WindowsSandboxProvisioner(
        ISandboxSetupElevator elevator, ISandboxDenyReadRefreshGate? denyReadRefreshGate = null,
        TimeSpan? denyReadGateTimeout = null)
        : this(elevator, denyReadRefreshGate, denyReadGateTimeout, resolveScratchSharedGroups : null)
    {
    }

    /// <summary>
    ///     <para>创建带组解析接缝的 provisioning 编排器，供离线测试注入受管组证据。解析失败计入就绪问题，不改变终态。</para>
    ///     <para>
    ///         Creates the provisioning orchestrator with a group-resolution seam for offline tests. A resolution
    ///         failure becomes a readiness problem and never rewrites the outcome.
    ///     </para>
    /// </summary>
    internal WindowsSandboxProvisioner(
        ISandboxSetupElevator elevator, ISandboxDenyReadRefreshGate? denyReadRefreshGate,
        TimeSpan? denyReadGateTimeout,
        Func<WindowsSandboxComponents, IReadOnlyList<SecurityIdentifier>?>? resolveScratchSharedGroups)
    {
        ArgumentNullException.ThrowIfNull(elevator);
        _elevator                   = elevator;
        _denyReadRefreshGate        = denyReadRefreshGate ?? new GlobalDenyReadRefreshGate();
        _denyReadGateTimeout        = denyReadGateTimeout ?? GlobalDenyReadRefreshGate.DefaultAcquireTimeout;
        _resolveScratchSharedGroups = resolveScratchSharedGroups;
    }

    /// <summary>
    ///     <para>
    ///         构造 provisioning 计划：路径校验、root/环境推导、payload 构造与 base64 长度检查。
    ///         无副作用。设置非法（路径缺失/非绝对、额外写根相对、写根与运行时临时槽容器双向重叠）
    ///         或 payload base64 超过 UAC 位置参数上限时抛带上下文的异常——UAC 启动
    ///         （UseShellExecute=true）无法使用环境分块通道。
    ///     </para>
    ///     <para>
    ///         Builds the provisioning plan: path validation, root/environment
    ///         derivation, payload construction, and the base64 length check. No
    ///         side effects. Invalid settings (missing/non-absolute paths, relative
    ///         additional write roots, write roots overlapping the runtime temp slot
    ///         container bidirectionally) or a base64 payload past the UAC positional
    ///         argument limit throw contextual exceptions — the UAC launch
    ///         (UseShellExecute=true) cannot use the chunked environment channel.
    ///     </para>
    /// </summary>
    public WindowsSandboxProvisionPlan BuildPlan(
        WindowsSandboxSettings settings,
        string                 commandWorkingDirectory,
        string                 realUser,
        string?                appBaseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandWorkingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(realUser);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                                                    "Windows sandbox provisioning is available on Windows only.");

        var plan = WindowsSandboxPolicyPlanner.Plan(settings, commandWorkingDirectory,
                                                    appBaseDirectory : appBaseDirectory);
        // 归属声明与提权前后诊断都按过滤后实际下发的绑定核对；派生 key 目录只用于 ACL 与容器边界。
        var (effectivePackages, effectiveScratch, bindingCacheKey) =
            WindowsSandboxStateInspector.ResolveEffectiveScratchBindings(
                plan.TargetEnvironment);
        IReadOnlyList<string> effectiveWriteRoots = SandboxIsolationPolicy.Deduplicate(
        [
            commandWorkingDirectory,
            .. plan.Policy.EffectiveWriteRoots,
            .. plan.Policy.TempWriteRoots,
            .. plan.AdditionalWriteRoots,
            .. (string.IsNullOrWhiteSpace(plan.TempRoot) ? Array.Empty<string>() : new[] { plan.TempRoot })
        ]);
        // 提权前与运行时共用同一套组件与实际写根集合校验：setup 与 runner 均须存在、合法、随包不越界且落在所有写根之外。
        var componentWriteRoots = WindowsSandboxComponentResolver.ComponentExclusionRoots(effectiveWriteRoots,
                                                                                         plan.SandboxHome);
        var setupIdentity = WindowsSandboxComponentResolver.ValidateExecutableForUse(
            plan.ResolvedComponents.Setup, plan.ResolvedComponents.AppBaseDirectory, componentWriteRoots);
        WindowsSandboxComponentResolver.ValidateExecutableForUse(
            plan.ResolvedComponents.Runner, plan.ResolvedComponents.AppBaseDirectory, componentWriteRoots);
        // 运行时临时槽容器与受管 NuGet scratch 容器承载宿主独管状态：写根覆盖容器（含 home 或更上层祖先）、
        // 等于容器或落入容器（含 junction/8.3 别名）都在提权前拒绝，不依赖共享清单或容器已创建。
        WindowsSandboxComposer.ValidateWriteRootsAgainstRuntimeTempSlotContainer(effectiveWriteRoots,
                                                                                plan.SandboxHome,
                                                                                "provisioning write root");
        WindowsSandboxComposer.ValidateWriteRootsAgainstManagedScratch(effectiveWriteRoots, plan.SandboxHome,
                                                                       "provisioning write root");
        // 若该 home 已由另一端登记了保护路径（例如另一套安装包组件），provisioning 写根同样不得覆盖它们。
        WindowsSandboxComposer.ValidateWriteRootsAgainstRegisteredProtectedPaths(effectiveWriteRoots,
                                                                                 plan.SandboxHome,
                                                                                 "provisioning write root");

        var components = new WindowsSandboxComponents
        {
            SetupExecutablePath  = plan.SetupExecutablePath,
            RunnerExecutablePath = plan.RunnerExecutablePath,
            AllowTcpLoopback     = settings.AllowTcpLoopback,
            SandboxHome          = plan.SandboxHome
        };
        EnsureHomeCarriesNoLegacyCodexState(components);
        EnsureHomeModeMatches(components);

        // 显式 provisioning 使用 full 模式；两个网络模式均不开放代理端口。
        var payload = plan.Policy.CreateSetupPayload(components, commandWorkingDirectory, realUser, false);
        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(payload,
                                                              WindowsSandboxJsonContext.Default.SandboxSetupPayload);
        var base64Payload = Convert.ToBase64String(payloadJson);
        if (base64Payload.Length > ProcessSandboxSetupInvoker.PayloadArgumentCharacterLimit)
            throw new
                InvalidOperationException($"The provisioning payload is {base64Payload.Length} base64 characters, past the " +
                                          $"{ProcessSandboxSetupInvoker.PayloadArgumentCharacterLimit} argument limit of the UAC launch path " +
                                          "(the elevated helper cannot use the chunked environment channel). " +
                                          "Reduce settings.windowsSandbox.additionalWriteRoots and provision again.");

        return new WindowsSandboxProvisionPlan
        {
            Components           = components,
            ResolvedComponents   = plan.ResolvedComponents,
            SetupIdentity        = setupIdentity,
            Payload              = payload,
            PayloadJson          = payloadJson,
            Base64Payload        = base64Payload,
            PayloadSha256        = Convert.ToHexString(SHA256.HashData(payloadJson)),
            AuditPath            = Path.Combine(components.SandboxDirectory, "tinyharness-provision.jsonl"),
            TempRoot                   = plan.TempRoot,
            NuGetScratchRoot           = plan.NuGetScratchRoot,
            NuGetCacheRoot             = effectivePackages,
            EffectiveHttpCacheRoot     = plan.EffectiveHttpCacheRoot,
            EffectiveNuGetPackagesRoot = effectivePackages,
            EffectiveNuGetScratchRoot  = effectiveScratch,
            EffectiveBindingCacheKey   = bindingCacheKey,
            AdditionalWriteRoots       = plan.AdditionalWriteRoots
        };
    }

    /// <summary>
    ///     <para>
    ///         拒绝向仍带旧 Codex 用户名的 home provisioning：该 home 属于 Codex 发布版，继续写入会
    ///         覆写它的 setup marker/凭据并让两个安装争用同一目录。只读取已有 marker/users 文件，
    ///         解析失败按"无 legacy"处理（Inspector 会另行报告损坏状态）。无副作用。
    ///     </para>
    ///     <para>
    ///         Refuses provisioning into a home that still carries legacy Codex
    ///         usernames: that home belongs to a Codex release, and writing to it
    ///         would overwrite its setup marker/credentials and pit the two installs
    ///         against each other over one directory. Only existing marker/users
    ///         files are read; parse failures count as "not legacy" (the inspector
    ///         reports the corruption separately). No side effects.
    ///     </para>
    /// </summary>
    private static void EnsureHomeCarriesNoLegacyCodexState(WindowsSandboxComponents components)
    {
        if (ReadAccountNames(components.MarkerPath, WindowsSandboxJsonContext.Default.SandboxSetupMarker,
                             marker => marker?.OfflineUsername, marker => marker?.OnlineUsername)
            is { } legacyMarkerName)
            throw new
                InvalidOperationException($"The sandbox home '{components.SandboxHome}' still names the legacy Codex account '{legacyMarkerName}' in its setup marker; it belongs to a Codex release. " +
                                          "Refusing to provision into it — point settings.windowsSandbox.sandboxHome at an independent TinyHarness sandbox home instead.");

        if (ReadAccountNames(components.UsersFilePath, WindowsSandboxJsonContext.Default.SandboxUsersFile,
                             users => users?.Offline?.Username, users => users?.Online?.Username)
            is { } legacyUsersName)
            throw new
                InvalidOperationException($"The sandbox home '{components.SandboxHome}' still names the legacy Codex account '{legacyUsersName}' in its account credentials; it belongs to a Codex release. " +
                                          "Refusing to provision into it — point settings.windowsSandbox.sandboxHome at an independent TinyHarness sandbox home instead.");
    }

    /// <summary>
    ///     <para>提权前拒绝跨网络模式复用 home，避免覆盖另一模式的凭据。</para>
    ///     <para>Rejects home reuse across network modes before elevation to preserve the other mode's credentials.</para>
    /// </summary>
    private static void EnsureHomeModeMatches(WindowsSandboxComponents components)
    {
        try
        {
            InspectHomeMode(components);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new
                InvalidOperationException($"Cannot inspect the existing sandbox home '{components.SandboxHome}' before provisioning; no elevation was attempted.",
                                          ex);
        }
    }

    private static void InspectHomeMode(WindowsSandboxComponents components)
    {
        if (File.Exists(components.MarkerPath))
        {
            var marker = JsonSerializer.Deserialize(File.ReadAllText(components.MarkerPath),
                                                    WindowsSandboxJsonContext.Default.SandboxSetupMarker);
            if (marker is null || marker.AllowTcpLoopback != components.AllowTcpLoopback ||
                !string.Equals(marker.OfflineUsername, components.OfflineUsername,
                               StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(marker.OnlineUsername, components.OnlineUsername, StringComparison.OrdinalIgnoreCase))
                throw new
                    InvalidOperationException("The sandbox home belongs to another network mode or account pair; select a separate sandbox home.");
        }

        if (!File.Exists(components.UsersFilePath)) return;
        var users = JsonSerializer.Deserialize(File.ReadAllText(components.UsersFilePath),
                                               WindowsSandboxJsonContext.Default.SandboxUsersFile);
        if (users is null ||
            !string.Equals(users.Offline?.Username, components.OfflineUsername,
                           StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(users.Online?.Username, components.OnlineUsername, StringComparison.OrdinalIgnoreCase))
            throw new
                InvalidOperationException("The sandbox credentials belong to another account pair; select a separate sandbox home.");
    }

    /// <summary>
    ///     <para>
    ///         读取一个 JSON 文件并提取 offline/online 用户名，任一为 legacy Codex 名时返回它；文件不存在、
    ///         JSON 损坏或无 legacy 名时返回 null。
    ///     </para>
    ///     <para>
    ///         Reads a JSON file and extracts the offline/online usernames, returning
    ///         either one when it is a legacy Codex name; a missing file, broken
    ///         JSON, or no legacy name yields null.
    ///     </para>
    /// </summary>
    private static string? ReadAccountNames<T>(
        string path, JsonTypeInfo<T> jsonContext, Func<T?, string?> offlineSelector, Func<T?, string?> onlineSelector)
    {
        try
        {
            if (!File.Exists(path)) return null;

            var parsed  = JsonSerializer.Deserialize(File.ReadAllText(path), jsonContext);
            var offline = offlineSelector(parsed);
            var online  = onlineSelector(parsed);
            return WindowsSandboxComponents.IsLegacyCodexAccountName(offline) ? offline
                : WindowsSandboxComponents.IsLegacyCodexAccountName(online)   ? online
                    : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>
    ///         提权执行计划并汇总结果。开头顶型 payload 快照，并复核计划里的 base64/哈希/载荷对象与快照一致、
    ///         快照目标 home 与计划组件一致，任何不一致都在提权前拒绝；已知的受管 scratch/归属冲突同样在
    ///         取门与发起 UAC 前只读拒绝，未创建按首次信息处理。随后无论 <c>SandboxHome</c> 是已存在
    ///         还是首次初始化尚未创建，均在按 home 规范键控的拒读刷新门内串行执行最终身份复核、共享保护
    ///         清单与槽位容器双向复核、并以该快照下发提权写 ACL，使之与另一端的组件登记
    ///         （<see cref="WindowsSandboxComposer.Compose" />）使用同一同步边界。已知归属冲突在提权前拒绝；
    ///         ACL/代际损坏、可迁移旧代与合法自定义覆盖不阻断 provisioning，留到只读诊断与门内刷新处理。正常结束
    ///         （Completed / Failed / Declined）立即清理持久化租约并释放门；NotFinished 不 kill 提权进程，
    ///         通过 <see cref="ISandboxDenyReadRefreshGateHandle.PersistUntilProcessExits" /> 持久化绑定实际
    ///         写入者进程身份，使即便 CLI 进程立即退出、互斥体被内核标记为已放弃，保护仍持续到 OS 确认
    ///         实际写入者退出。每次调用都追加一行审计（内容取自快照），Completed 后重新 InspectAsync。
    ///     </para>
    ///     <para>
    ///         Runs the plan elevated and summarizes the outcome. It freezes a payload snapshot up front and
    ///         re-checks that the plan's base64 payload, hash, and payload object all match that snapshot,
    ///         and that the snapshot targets the plan's sandbox home; any mismatch is refused before
    ///         elevation. Known managed scratch/ownership conflicts are likewise refused read-only before taking
    ///         the gate or starting UAC, while a missing scratch is treated as first-time information. Then, for
    ///         both existing homes and first-time provisioning (before the home
    ///         directory exists), it holds the canonical home-keyed deny-read refresh gate across the
    ///         final identity check, the shared protected-path and slot-container bidirectional checks, and
    ///         the elevated ACL writes delivered from that snapshot, sharing the same synchronization
    ///         boundary with peer component registration (<see cref="WindowsSandboxComposer.Compose" />). Known ownership
    ///         conflicts are refused before elevation, while ACL/generation damage, migratable old generations, and
    ///         legal custom bindings stay non-blocking until read-only diagnostics and the in-gate refresh.
    ///         Completed / Failed / Declined clear the durable lease and release the gate immediately;
    ///         NotFinished never kills the elevated process and durably binds protection to the actual
    ///         writer process through
    ///         <see cref="ISandboxDenyReadRefreshGateHandle.PersistUntilProcessExits" /> so protection
    ///         survives even after the CLI exits and the mutex becomes abandoned, until the OS confirms the
    ///         writer has exited. Every call appends one audit line (taken from the snapshot), and Completed
    ///         re-runs InspectAsync.
    ///     </para>
    /// </summary>
    public async Task<WindowsSandboxProvisionResult> ProvisionAsync(
        WindowsSandboxProvisionPlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // 快照必须在拿门与发起 UAC 之前定型：校验、下发与审计只读这份字节，计划侧任何字段与快照
        // 不一致都按 fail-closed 拒绝，避免"校验 A、下发/审计 B"的错配。
        var snapshotJson   = plan.PayloadJson.ToArray();
        var snapshotBase64 = Convert.ToBase64String(snapshotJson);
        var snapshotSha256 = Convert.ToHexString(SHA256.HashData(snapshotJson));
        if (!string.Equals(plan.Base64Payload, snapshotBase64, StringComparison.Ordinal))
            throw new
                InvalidOperationException($"The provisioning plan base64 payload for sandbox home '{plan.Components.SandboxHome}' " +
                                          "does not match its payload snapshot; refusing to start provisioning.");
        if (!string.Equals(plan.PayloadSha256, snapshotSha256, StringComparison.OrdinalIgnoreCase))
            throw new
                InvalidOperationException($"The provisioning plan payload hash '{plan.PayloadSha256}' does not match the " +
                                          $"snapshot hash '{snapshotSha256}' for sandbox home '{plan.Components.SandboxHome}'; " +
                                          "refusing to start provisioning.");
        if (!JsonSerializer.SerializeToUtf8Bytes(plan.Payload, WindowsSandboxJsonContext.Default.SandboxSetupPayload)
                          .AsSpan().SequenceEqual(snapshotJson))
            throw new
                InvalidOperationException($"The provisioning plan payload object for sandbox home '{plan.Components.SandboxHome}' " +
                                          "no longer matches its serialized snapshot; refusing to start provisioning.");

        var snapshotPayload = JsonSerializer.Deserialize(snapshotJson,
                                                         WindowsSandboxJsonContext.Default.SandboxSetupPayload)
                              ?? throw new
                                  InvalidOperationException($"The provisioning payload snapshot for sandbox home " +
                                                            $"'{plan.Components.SandboxHome}' could not be deserialized; " +
                                                            "refusing to start provisioning.");
        if (!string.Equals(snapshotPayload.SandboxHome, plan.Components.SandboxHome, StringComparison.OrdinalIgnoreCase))
            throw new
                InvalidOperationException($"The provisioning payload snapshot targets sandbox home '{snapshotPayload.SandboxHome}' " +
                                          $"but the plan components target '{plan.Components.SandboxHome}'; " +
                                          "refusing to start provisioning.");

        // 已知归属冲突必须在获取门和发起 UAC 之前只读拦截；ACL/代际诊断不阻断提权，首次、合法覆盖与可迁移旧代同样不阻断。
        await RequireNoScratchOwnershipConflictAsync(plan, cancellationToken).ConfigureAwait(false);

        // 首次 provisioning（home 尚未创建）与已有 home 均使用同一规范 home 键获取跨进程刷新门，
        // 避免 helper 创建 home 后、ACL 尚未写完期间另一端并发登记组件。
        ISandboxDenyReadRefreshGateHandle? gate =
            await _denyReadRefreshGate
                  .TryAcquireForProvisioningAsync(plan.Components.SandboxHome, _denyReadGateTimeout, cancellationToken)
                  .ConfigureAwait(false)
            ?? throw new
                InvalidOperationException($"The deny-read refresh gate for sandbox home '{plan.Components.SandboxHome}' " +
                                          $"was not acquired within {(int)_denyReadGateTimeout.TotalSeconds}s; " +
                                          "refusing to start provisioning while another operation holds the home gate.");

        SandboxSetupElevationResult elevation;
        string?                            scratchProblem      = null;
        IReadOnlyList<SecurityIdentifier>? scratchSharedGroups = null;
        try
        {
            // 提权前重新核对计划里的 setup 文件身份与共享保护清单，发现替换或冲突即停止，绝不发起 UAC。
            if (plan.SetupIdentity is not null)
                WindowsSandboxComponentResolver.VerifyFileIdentityUnchanged(plan.Components.SetupExecutablePath,
                                                                            plan.SetupIdentity,
                                                                            "Windows sandbox setup executable");
            // 按快照写根及宿主独管容器复核两个组件的词法位置与最终落点。
            var componentWriteRoots = WindowsSandboxComponentResolver.ComponentExclusionRoots(
                snapshotPayload.WriteRoots, plan.Components.SandboxHome);
            WindowsSandboxComponentResolver.ValidateExecutableForUse(
                plan.ResolvedComponents.Setup, plan.ResolvedComponents.AppBaseDirectory, componentWriteRoots);
            WindowsSandboxComponentResolver.ValidateExecutableForUse(
                plan.ResolvedComponents.Runner, plan.ResolvedComponents.AppBaseDirectory, componentWriteRoots);
            // 提权前复核快照实际下发的写根：覆盖容器（home 及以上祖先）、等于容器或落入容器
            // （含 junction/8.3 别名）都必须在本端发起 UAC 之前拒绝。
            WindowsSandboxComposer.ValidateWriteRootsAgainstRuntimeTempSlotContainer(snapshotPayload.WriteRoots,
                                                                                     plan.Components.SandboxHome,
                                                                                     "provisioning write root");
            WindowsSandboxComposer.ValidateWriteRootsAgainstRegisteredProtectedPaths(snapshotPayload.WriteRoots,
                                                                                     plan.Components.SandboxHome,
                                                                                     "provisioning write root");

            using var cacheGate = await SandboxManagedNuGetScratchOwnership.AcquireBindingGatesAsync(
                plan.EffectiveBindingCacheKey, plan.EffectiveHttpCacheRoot, _denyReadGateTimeout, cancellationToken)
                .ConfigureAwait(false);
            // 在 home 与缓存租约内核对最终落点和最新声明，再持久化预启动租约。
            RequireUnchangedCachePath(plan.EffectiveNuGetPackagesRoot);
            RequireUnchangedCachePath(plan.EffectiveNuGetScratchRoot);
            if (plan.EffectiveHttpCacheRoot is { } httpCache) RequireUnchangedCachePath(httpCache);
            await RequireNoScratchOwnershipConflictAsync(plan, cancellationToken).ConfigureAwait(false);
            var setup = plan.Components.SetupExecutablePath;
            gate.BeginProvisioning(setup);
            cacheGate.BeginProvisioning(setup);
            cancellationToken.ThrowIfCancellationRequested();

            SandboxElevatedProcessIdentity? writer = null;
            try
            {
                elevation = await _elevator.ElevateAsync(plan.Components, snapshotBase64, identity =>
                {
                    writer = identity;
                    gate.BeginExternalWriter(identity, setup);
                    cacheGate.BeginExternalWriter(identity, setup);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (writer is null && _elevator is ProcessSandboxSetupElevator)
            {
                // 生产提权器在启动后用 DidNotFinish 表达取消。这里只可能还未请求提权。
                throw;
            }
            catch (Exception ex) when (ex is not SandboxSetupLaunchException)
            {
                // 没有退出结果的提权异常与 DidNotFinish 使用同一保守生命周期。
                var unconfirmed = Task.FromResult(false);
                cacheGate.PersistUntilProcessExits(writer, unconfirmed, setup);
                gate.PersistUntilProcessExits(writer, unconfirmed, setup);
                gate = null;
                throw;
            }
            if (elevation.Outcome == SandboxSetupElevationOutcome.DidNotFinish)
            {
                // helper 退出未确认（超时或取消，可能仍在后台修改 ACL）：先断开 finally 的 Dispose 路径，
                // 再转移所有权并尽力更新持久化租约（更新失败保留既有租约），确保 CLI 退出后保护不中断。
                var handedOffGate = gate;
                gate = null;
                var confirmation = elevation.ExitConfirmation ?? Task.FromResult(false);
                cacheGate.PersistUntilProcessExits(elevation.ProcessIdentity ?? writer, confirmation, setup);
                handedOffGate.PersistUntilProcessExits(elevation.ProcessIdentity ?? writer, confirmation, setup);
            }
            else if (elevation is { Outcome: SandboxSetupElevationOutcome.Completed, ExitCode: 0 })
            {
                // 受管组可能在本次 provisioning 中被重建（SID 变化）：刷新必须与 helper 写 ACL、组件登记
                // 同处 home 门的同步边界内，否则门释放后另一端可能并发登记而看到半刷新的 scratch DACL。
                // 刷新自身失败不改变 provisioning 终态，但会并入随后的就绪检查（Ready=false）。
                scratchProblem = TryRefreshManagedScratch(plan, cancellationToken, out scratchSharedGroups);
            }
        }
        finally
        {
            // 仅在确认 helper 未启动（前置校验失败/预启动租约失败/Declined/启动前异常）或已确认退出
            // （Completed/Failed）时经 Dispose 清理租约并释放门；DidNotFinish 已置空 gate。
            gate?.Dispose();
        }

        WindowsSandboxProvisionResult result;

        string  outcome;
        string? errorSummary = null;
        switch (elevation.Outcome)
        {
            case SandboxSetupElevationOutcome.DeclinedByUser :
                outcome = "declined";
                result  = new WindowsSandboxProvisionResult { Outcome = SandboxProvisionOutcome.Declined };
                break;

            case SandboxSetupElevationOutcome.DidNotFinish :
                outcome = "not-finished";
                result  = new WindowsSandboxProvisionResult { Outcome = SandboxProvisionOutcome.NotFinished };
                break;

            case SandboxSetupElevationOutcome.Completed when elevation.ExitCode != 0 :
                outcome = "failed";
                // helper 可能在调用方已取消（竞态 Ctrl+C）时失败；此处有界读取刻意忽略取消，让失败仍进入下方的审计行。
                errorSummary = await SandboxSetupErrorReader.DescribeAsync(plan.Components.SetupErrorPath)
                                                            .ConfigureAwait(false);
                result = new WindowsSandboxProvisionResult
                {
                    Outcome = SandboxProvisionOutcome.Failed, ExitCode = elevation.ExitCode, SetupError = errorSummary
                };
                break;

            case SandboxSetupElevationOutcome.Completed :
                outcome = "completed";
                result = new WindowsSandboxProvisionResult
                {
                    Outcome = SandboxProvisionOutcome.Completed, ExitCode = elevation.ExitCode
                };
                break;

            default :
                throw
                    new InvalidOperationException($"Unhandled sandbox setup elevation outcome '{elevation.Outcome}'.");
        }

        var auditError = await TryAppendAuditAsync(plan, snapshotPayload, snapshotSha256, outcome,
                                                  elevation.ExitCode, errorSummary)
           .ConfigureAwait(false);
        result = result with { AuditWriteError = auditError };

        if (result.Outcome == SandboxProvisionOutcome.Completed)
        {
            var inspection = await InspectAfterProvisioningAsync(plan, scratchSharedGroups).ConfigureAwait(false);
            if (scratchProblem is not null)
                inspection = inspection with
                {
                    Ready    = false,
                    Problems = [.. inspection.Problems, scratchProblem]
                };
            result = result with { PostInspection = inspection };
        }

        return result;
    }

    private static void RequireUnchangedCachePath(string path)
    {
        var current = SandboxFinalPathResolver.TryGetFinalPathAllowMissing(path);
        if (!string.Equals(path, current, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The managed NuGet cache binding for '{path}' changed or cannot be verified; rebuild the provisioning plan. " +
                "No elevation was attempted.");
    }

    private static async Task RequireNoScratchOwnershipConflictAsync(
        WindowsSandboxProvisionPlan plan, CancellationToken cancellationToken)
    {
        var diagnostics = await WindowsSandboxStateInspector.InspectScratchBindingsAsync(
            plan.Components.SandboxHome, plan.EffectiveNuGetPackagesRoot, plan.EffectiveNuGetScratchRoot,
            plan.EffectiveHttpCacheRoot, plan.EffectiveBindingCacheKey, cancellationToken).ConfigureAwait(false);
        if (diagnostics.ConflictProblems.Count > 0)
            throw new InvalidOperationException(
                $"Known managed NuGet scratch ownership conflict for sandbox home '{plan.Components.SandboxHome}'; " +
                "no elevation was attempted: " + string.Join("; ", diagnostics.ConflictProblems));
    }

    /// <summary>
    ///     <para>用独立的时间预算检查已完成 provisioning 后的就绪状态。</para>
    ///     <para>Checks readiness after completed provisioning with an independent time budget.</para>
    /// </summary>
    private static async Task<WindowsSandboxStatus> InspectAfterProvisioningAsync(
        WindowsSandboxProvisionPlan plan, IReadOnlyList<SecurityIdentifier>? scratchSharedGroups)
    {
        using var budget = new CancellationTokenSource(PostInspectionTimeout);
        var cancellationToken = budget.Token;
        try
        {
            var diagnostics = await WindowsSandboxStateInspector.InspectScratchBindingsAsync(
                plan.Components.SandboxHome, plan.EffectiveNuGetPackagesRoot, plan.EffectiveNuGetScratchRoot,
                plan.EffectiveHttpCacheRoot, plan.EffectiveBindingCacheKey,
                cancellationToken, scratchSharedGroups).ConfigureAwait(false);
            var status = await new WindowsSandboxStateInspector(plan.Components, diagnostics)
                              .InspectAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return status;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WindowsSandboxStatus.Blocked([
                $"The post-provisioning readiness check timed out for '{plan.Components.SandboxHome}'."
            ]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                        InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return WindowsSandboxStatus.Blocked([
                $"The post-provisioning readiness check failed for '{plan.Components.SandboxHome}': {ex.Message}"
            ]);
        }
    }

    /// <summary>
    ///     <para>
    ///         在 home 门的同步边界内按当前受管组受控刷新整棵受管 NuGet scratch：枚举容器下全部合法 key 目录，
    ///         只把“本受管 scratch 模板、但共享写主体属于另一代受管组”的容器与 key 就地重建；其他形态（宽泛主体、
    ///         缺失 deny、owner/结构/身份异常）不修改并计为失败。调用方 key 不存在的场景不提前返回：容器与其他
    ///         现存 key 仍要处理，且绝不为缺失 key 新建目录。当前受管组按部署代解析：缺必需组、翻译失败或解析接缝
    ///         失败都计为问题，不改记录与 ACL。返回本次刷新使用的主体快照和可选问题，供事后就绪检查复用。
    ///         刷新失败不改变 provisioning 终态，但会让事后就绪检查失败。
    ///     </para>
    ///     <para>
    ///         Refreshes the whole managed NuGet scratch against the current managed groups inside the home gate's
    ///         synchronization boundary: every valid key directory under the container is enumerated, and only
    ///         containers and keys matching this managed scratch template with another managed-group generation are
    ///         rebuilt in place; every other shape (broad principals, a missing deny, ownership, structural, or
    ///         identity anomalies) stays untouched and counts as a failure. A missing caller key never short-circuits
    ///         the refresh: the container and the other existing keys are still processed and the missing key is never
    ///         created. Managed groups are resolved per deployment generation: a missing required group, a translation
    ///         failure, or a failed resolution seam becomes a problem without changing the record or ACLs. Returns
    ///         the principal snapshot used by the refresh and any problem for the post-run readiness check.
    ///         A failed refresh never rewrites the provisioning outcome, but it fails the post-run readiness check.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         刷新使用同步的 Win32 句柄与 ACL 操作。刷新取消或失败时返回诊断，供事后检查报告 Ready=false。
    ///     </para>
    ///     <para>
    ///         The refresh uses synchronous Win32 handle and ACL operations. Cancellation or failure returns a
    ///         diagnostic for the post-provisioning inspection to report with Ready=false.
    ///     </para>
    /// </remarks>
    private string? TryRefreshManagedScratch(
        WindowsSandboxProvisionPlan plan, CancellationToken cancellationToken,
        out IReadOnlyList<SecurityIdentifier>? refreshedSharedGroups)
    {
        refreshedSharedGroups = null;
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            // helper 已确认成功。先提交保留的绑定，再处理可取消的 ACL 刷新。
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(plan.EffectiveBindingCacheKey,
                plan.Components.SandboxHome, plan.EffectiveNuGetPackagesRoot, plan.EffectiveNuGetScratchRoot,
                plan.EffectiveHttpCacheRoot);
            cancellationToken.ThrowIfCancellationRequested();
            // 部署感知解析保留 legacy 单组兼容；现代部署缺授权组或解析失败都成为就绪问题，
            // 在调用初始化器之前返回，确保记录与 ACL 一字不改。
            var sharedGroups = _resolveScratchSharedGroups?.Invoke(plan.Components) ??
                               SandboxRuntimeTempSlotPrincipalsResolver.ResolveSharedGroups(
                                   plan.Components, authorizedReadRequired : false);
            if (sharedGroups is null || sharedGroups.Count == 0)
                return $"the managed NuGet scratch DACL for '{plan.NuGetScratchRoot}' could not be refreshed after " +
                       "provisioning: the current managed sandbox groups could not be resolved; no record or ACL was changed.";

            using var identity = WindowsIdentity.GetCurrent();
            var hostUser = identity.User ?? throw new InvalidOperationException("The current process has no user SID.");
            var management = new[]
            {
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            };
            var (_, capabilitySid) = SandboxManagedNuGetScratchLayout.RequireKeyDirectory(plan.NuGetScratchRoot);
            // 账户 SID 由执行期补齐；这里只用当前受管组验证共享写主体是否仍属于本代。
            var spec = SandboxManagedNuGetScratchAclSpec.Create(hostUser, management, sharedGroups, [], capabilitySid);
            refreshedSharedGroups = spec.SandboxSharedSids;
            var refresh = SandboxManagedNuGetScratchInitializer.RefreshForProvisioning(
                plan.Components.SandboxHome, plan.NuGetScratchRoot, spec, cancellationToken,
                ownershipAlreadyClaimed : true);
            return refresh.Problems.Count == 0
                ? null
                : "the managed NuGet scratch could not be refreshed after provisioning: " +
                  string.Join("; ", refresh.Problems);
        }
        catch (OperationCanceledException)
        {
            // helper 已成功退出。将取消记录为未完成的 scratch 刷新，留给独立事后检查与结果报告。
            return $"the managed NuGet scratch DACL for '{plan.NuGetScratchRoot}' was not fully refreshed after " +
                   "provisioning: the refresh was cancelled before verification completed.";
        }
        catch (Exception ex)
        {
            // 契约校验、目录识别与 DACL 写入会抛出 Win32、IO、无效数据与状态异常等多种类型；本入口的职责是
            // 把任何刷新失败如实并入就绪检查，因此按边界统一记录为问题项，而不是让部分类型穿出跳过汇报。
            return $"the managed NuGet scratch DACL for '{plan.NuGetScratchRoot}' could not be refreshed after " +
                   $"provisioning ({ex.GetType().Name}): {ex.Message}";
        }
    }

    /// <summary>
    ///     <para>
    ///         尽力而为的审计追加：目录不存在则创建；记录内容取自提权前定型的 payload 快照（mode、refreshOnly
    ///         与哈希），不读计划里可能被改动的副本；写失败返回说明文本而不抛出、不改写命令结果。
    ///     </para>
    ///     <para>
    ///         Best-effort audit append: missing directories are created; the record is taken from the payload
    ///         snapshot frozen before elevation (mode, refreshOnly, and hash) rather than from the plan's
    ///         mutable copies; a write failure returns an explanation instead of throwing and never
    ///         rewrites the command result.
    ///     </para>
    /// </summary>
    private static async Task<string?> TryAppendAuditAsync(
        WindowsSandboxProvisionPlan plan, SandboxSetupPayload payload, string payloadSha256,
        string outcome, int? exitCode, string? error)
    {
        var record = new SandboxProvisionAuditRecord
        {
            TimestampUtc  = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            Outcome       = outcome,
            ExitCode      = exitCode,
            Mode          = payload.Mode,
            RefreshOnly   = payload.RefreshOnly,
            PayloadSha256 = payloadSha256,
            Error         = error is null ? null : Truncate(error)
        };
        try
        {
            var directory = Path.GetDirectoryName(plan.AuditPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var line = JsonSerializer.Serialize(record, WindowsSandboxJsonContext.Default.SandboxProvisionAuditRecord);
            // 每次提权尝试都承诺写入审计行——拒绝、失败、超时与取消在内——因此追加刻意忽略调用方取消。
            await File.AppendAllTextAsync(plan.AuditPath, line + Environment.NewLine)
                      .ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"could not append the provisioning audit record to '{plan.AuditPath}': {ex.Message}";
        }
    }

    private static string Truncate(string text) =>
        text.Length <= ErrorSummaryLimit ? text : text[..ErrorSummaryLimit] + "…";
}
