using System.Globalization;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         从可信设置推导沙箱策略要素（组件绝对路径、派生的受管基础设施根、目标环境与有效隔离策略）的共享
///         规划器。组合器（WindowsSandboxComposer）与管理入口（WindowsSandboxProvisioner）共用同一份推导，
///         保证 refresh 与 provisioning 的 root/环境语义不会漂移。规划本身无副作用：它不创建任何目录或文件，
///         因此可在 provisioning 之前的机器上运行。
///     </para>
///     <para>
///         Shared planner that derives the sandbox policy pieces (absolute component paths, derived managed
///         infrastructure roots, the target environment, and the effective isolation policy) from trusted
///         settings. The composer (WindowsSandboxComposer) and the management entry point
///         (WindowsSandboxProvisioner) consume the same derivation so refresh and provisioning can never drift
///         apart on roots or environment semantics. Planning itself is side-effect free: it creates no directory
///         or file and therefore runs on machines that are not provisioned yet.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         默认临时根不再是 &lt;sandboxHome&gt;\tmp：每次执行的临时与用户目录由独占槽位承载，
///         只有显式 <c>SandboxTempRoot</c> 才产生静态临时根；旧目录既不扫描、也不创建、也不授权。
///         NuGet 临时目录按生效 <c>NUGET_PACKAGES</c> 规范化路径稳定映射到受管
///         &lt;sandboxHome&gt;\nuget-scratch\&lt;key&gt;，由宿主单独建立受保护显式 DACL。
///     </para>
///     <para>
///         The default temp root is no longer &lt;sandboxHome&gt;\tmp: per-execution temp and user directories come
///         from the exclusive slot, and only an explicit <c>SandboxTempRoot</c> produces a static temp root; the
///         legacy directory is neither scanned, created, nor authorized. The NuGet scratch directory maps
///         stably from the normalized effective <c>NUGET_PACKAGES</c> path to the managed
///         &lt;sandboxHome&gt;\nuget-scratch\&lt;key&gt;, whose protected explicit DACL the host owns.
///     </para>
/// </remarks>
internal static class WindowsSandboxPolicyPlanner
{
    /// <summary>
    ///     <para>
    ///         校验可信设置并推导策略要素。路径缺失/非绝对、额外写根或只读根非法、NUGET_PACKAGES
    ///         覆盖非绝对时抛带上下文的异常；workspaceRoot 必须是完全限定的绝对路径。
    ///         baselineReadProtection 携带基线广泛读根与 deny-read 保护集（GAP-1），形态已由
    ///         组合器校验。不触碰文件系统。
    ///     </para>
    ///     <para>
    ///         Validates the trusted settings and derives the policy pieces. Missing
    ///         or non-absolute paths, invalid additional write or read roots, and a
    ///         non-absolute NUGET_PACKAGES override throw contextual exceptions;
    ///         workspaceRoot must be a fully qualified absolute path. baselineReadProtection
    ///         carries the baseline broad-read root and the deny-read protection set (GAP-1),
    ///         whose shape the composer has already validated. The file system is never touched.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         生效 HTTP 缓存根规范化后同时回写组合期环境与可信覆盖层：每次执行按槽位重建环境时叠加该层，
    ///         因此显式路径与可信共享 LOCALAPPDATA 默认值都会把同一规范路径交给 NuGet，不会因别名分裂锁名。
    ///         每槽默认 LOCALAPPDATA 不产生绑定，也不写入该键。
    ///     </para>
    ///     <para>
    ///         The normalized effective HTTP cache root is written back to both the composition environment and the
    ///         trusted override layer, which each execution replays when rebuilding its slot environment: explicit
    ///         paths and trusted shared LOCALAPPDATA defaults therefore hand NuGet one canonical path instead of
    ///         splitting lock names across aliases. A per-slot LOCALAPPDATA default creates no binding and writes no
    ///         key.
    ///     </para>
    /// </remarks>
    internal static PolicyPlan Plan(
        WindowsSandboxSettings               settings,
        string                               workspaceRoot,
        IReadOnlyDictionary<string, string>? knownSecrets           = null,
        SandboxBaselineReadProtection?       baselineReadProtection = null,
        string?                              appBaseDirectory       = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        if (!Path.IsPathFullyQualified(workspaceRoot))
            throw new
                InvalidOperationException($"The workspace root must be a fully qualified absolute path to enable the Windows sandbox: '{workspaceRoot}'.");

        var resolvedComponents = WindowsSandboxComponentResolver.RequireValidPaths(settings, appBaseDirectory);
        var setupPath          = resolvedComponents.Setup.CandidatePath!;
        var runnerPath         = resolvedComponents.Runner.CandidatePath!;
        // 空白 home 解析为独立的固定默认 home；显式值必须保持绝对（fail closed）。
        var sandboxHome = WindowsSandboxComponents.ResolveSandboxHome(settings.SandboxHome, settings.AllowTcpLoopback);
        var extraEnvironment = NormalizeExtraEnvironment(settings.ExtraEnvironment);
        var (nugetCacheRoot, nugetScratchRoot, toolsRoot, tempRoot) =
            DeriveInfrastructureRoots(settings, sandboxHome, extraEnvironment);
        var extraRoots = SandboxPolicyResolver.NormalizeAdditionalWriteRoots(
        [
            nugetCacheRoot, toolsRoot, .. settings.AdditionalWriteRoots
        ], workspaceRoot, sandboxHome);

        // 派生的可信环境：NUGET_PACKAGES 默认值、可信 extraEnvironment 与 Git 配置；NUGET_SCRATCH 作为受管
        // 默认值注入，可信 extraEnvironment 仍可覆盖，密钥键最后过滤。本层不写入工具根：工具根在环境构造末尾
        // 按 spawn 语义追加到 PATH（显式 PATH 覆盖先整键替换宿主 PATH，随后仍追加工具根）。
        var trustedExtras = BuildTrustedEnvironmentExtras(extraEnvironment, workspaceRoot, nugetCacheRoot,
                                                         nugetScratchRoot);
        var hostEnvironment = SandboxTargetEnvironment.CaptureHostEnvironment();
        var policyEnvironment =
            SandboxTargetEnvironment.BuildCompositionEnvironment(tempRoot, toolsRoot, trustedExtras, knownSecrets,
                                                                  hostEnvironment);
        // 绑定校验针对最终过滤后将要交给 runner 的值；秘密过滤若移除了任一必需变量，不能回退到派生路径。
        RequireEffectiveBindingPath(policyEnvironment, "NUGET_PACKAGES");
        var effectiveScratchBinding = RequireEffectiveBindingPath(policyEnvironment, "NUGET_SCRATCH", nugetScratchRoot);
        var canonicalExtras = new Dictionary<string, string>(trustedExtras, StringComparer.OrdinalIgnoreCase)
        {
            ["NUGET_SCRATCH"] = effectiveScratchBinding
        };
        trustedExtras = canonicalExtras;
        policyEnvironment =
            SandboxTargetEnvironment.BuildCompositionEnvironment(tempRoot, toolsRoot, trustedExtras, knownSecrets,
                                                                  hostEnvironment);
        var effectiveHttpCacheRoot = ResolveEffectiveHttpCacheRoot(policyEnvironment, trustedExtras);
        if (effectiveHttpCacheRoot is not null)
        {
            // 规范路径回写两层：槽位 spawn 叠加可信覆盖层，规划环境用于归属登记，两者必须下发同一值。
            // 若规范缓存键被过滤，下面会拒绝继续，避免登记 runner 实际未收到的共享缓存绑定。
            var boundExtras = new Dictionary<string, string>(trustedExtras, StringComparer.OrdinalIgnoreCase)
            {
                ["NUGET_HTTP_CACHE_PATH"] = effectiveHttpCacheRoot
            };
            var boundEnvironment =
                SandboxTargetEnvironment.BuildCompositionEnvironment(tempRoot, toolsRoot, boundExtras, knownSecrets,
                                                                      hostEnvironment);
            if (boundEnvironment.TryGetValue("NUGET_HTTP_CACHE_PATH", out var delivered) &&
                string.Equals(delivered, effectiveHttpCacheRoot, StringComparison.Ordinal))
            {
                trustedExtras     = boundExtras;
                policyEnvironment = boundEnvironment;
            }
            else
            {
                throw new InvalidOperationException(
                    "The canonical NUGET_HTTP_CACHE_PATH was removed by knownSecrets filtering while the NuGet " +
                    "HTTP cache remains shared; refusing to claim a cache binding that the runner will not receive.");
            }
        }

        var policy = SandboxPolicyResolver.Resolve(settings.Policy, workspaceRoot, policyEnvironment,
                                                   [nugetCacheRoot, toolsRoot, .. settings.AdditionalWriteRoots],
                                                   settings.AllowTcpLoopback,
                                                   settings.NetworkPolicy,
                                                   settings.AdditionalReadRoots,
                                                   sandboxHome,
                                                   baselineReadProtection?.ReadRoots,
                                                   baselineReadProtection?.DenyReadPaths,
                                                   nugetScratchRoot);
        return new PolicyPlan
        {
            ResolvedComponents        = resolvedComponents,
            SetupExecutablePath       = setupPath,
            RunnerExecutablePath      = runnerPath,
            SandboxHome               = sandboxHome,
            TempRoot                  = tempRoot,
            NuGetCacheRoot            = nugetCacheRoot,
            NuGetScratchRoot          = nugetScratchRoot,
            ToolsRoot                 = toolsRoot,
            EffectiveHttpCacheRoot    = effectiveHttpCacheRoot,
            HostEnvironment            = hostEnvironment,
            TrustedEnvironmentExtras  = trustedExtras,
            AdditionalWriteRoots      = extraRoots,
            TargetEnvironment         = policyEnvironment,
            Policy                    = policy
        };
    }

    /// <summary>
    ///     <para>
    ///         派生沙箱基础设施根：NuGet 缓存根（可信 NUGET_PACKAGES 覆盖或 home 派生）、按生效缓存规范路径
    ///         映射的受管 NuGet scratch 根、工具根（home\tools）与可选静态临时根（仅可信 SandboxTempRoot 声明）。
    ///         派生根先于用户声明根进入 resolver，与用户声明根一起接受凭据目录重叠校验，不绕过规范化。
    ///     </para>
    ///     <para>
    ///         Derives the sandbox infrastructure roots: the NuGet cache root (a trusted NUGET_PACKAGES override
    ///         or derived from the home), the managed NuGet scratch root mapped from the effective cache's
    ///         normalized path, the tools root (home\tools), and the optional static temp root (only when the
    ///         trusted SandboxTempRoot is declared). Derived roots enter the resolver ahead of user-declared roots
    ///         and go through the same credentials-overlap validation, bypassing no normalization.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>纯推导，无副作用；组合器与管理入口共用，防止派生语义漂移。</para>
    ///     <para>
    ///         Pure derivation without side effects; shared by the composer and the provisioning
    ///         entry so the derivation can never drift.
    ///     </para>
    /// </remarks>
    internal static (string NuGetCacheRoot, string NuGetScratchRoot, string ToolsRoot, string? TempRoot)
        DeriveInfrastructureRoots(WindowsSandboxSettings settings, string sandboxHome)
    {
        return DeriveInfrastructureRoots(settings, sandboxHome, NormalizeExtraEnvironment(settings.ExtraEnvironment));
    }

    private static (string NuGetCacheRoot, string NuGetScratchRoot, string ToolsRoot, string? TempRoot)
        DeriveInfrastructureRoots(WindowsSandboxSettings settings, string sandboxHome,
                                  IReadOnlyDictionary<string, string> extraEnvironment)
    {
        // 默认不再派生 &lt;home&gt;\tmp：每次执行的临时目录由独占槽位承载，旧目录不扫描、不创建、不授权。
        var tempRoot = string.IsNullOrWhiteSpace(settings.SandboxTempRoot)
            ? null
            : RequireAbsoluteSetting(settings.SandboxTempRoot, "sandboxTempRoot");
        var resolveFinalPath = SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam;
        var nugetCacheRoot = SandboxManagedNuGetScratchLayout.NormalizePath(
            ResolveNuGetCacheRoot(extraEnvironment, sandboxHome), resolveFinalPath);
        // 包根已在上方通过最终路径接缝定型；key 派生和组合期创建都直接消费该路径，不再二次解析。
        var nugetScratchRoot = SandboxManagedNuGetScratchLayout.KeyDirectory(sandboxHome, nugetCacheRoot);
        var toolsRoot        = Path.Combine(sandboxHome, "tools");
        return (nugetCacheRoot, nugetScratchRoot, toolsRoot, tempRoot);
    }

    /// <summary>
    ///     <para>
    ///         解析用户显式配置的运行时根（temp 根与 NuGet 缓存根）：只有可信设置实际声明的条目
    ///         进入结果，默认派生根（home\nuget-cache）不在此列。识别逻辑与
    ///         <see cref="DeriveInfrastructureRoots" /> 同源，供组合器对用户配置根做组合期重叠校验。
    ///     </para>
    ///     <para>
    ///         Resolves the user-configured runtime roots (the temp root and the NuGet cache root): only
    ///         entries actually declared by trusted settings enter the result; the derived defaults
    ///         (home\nuget-cache) never do. The detection shares one source with
    ///         <see cref="DeriveInfrastructureRoots" /> so the composer can run its composition-time
    ///         overlap validation on user-configured roots only.
    ///     </para>
    /// </summary>
    internal static IReadOnlyList<string> ConfiguredInfrastructureRoots(WindowsSandboxSettings settings)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.SandboxTempRoot)) roots.Add(settings.SandboxTempRoot.Trim());

        var extras = NormalizeExtraEnvironment(settings.ExtraEnvironment);
        if (extras.TryGetValue("NUGET_PACKAGES", out var value) && !string.IsNullOrWhiteSpace(value))
            roots.Add(SandboxManagedNuGetScratchLayout.NormalizePath(
                value, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam));

        return roots;
    }

    /// <summary>
    ///     <para>去除环境键首尾空白，按 Windows 大小写规则合并，同键以输入中的最后一项为准。</para>
    ///     <para>Trims environment keys and merges them using Windows casing rules, with the last item winning.</para>
    /// </summary>
    internal static IReadOnlyDictionary<string, string> NormalizeExtraEnvironment(
        IEnumerable<KeyValuePair<string, string>>? configured)
    {
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (configured is null) return normalized;

        foreach (var (name, value) in configured)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            normalized[name.Trim()] = value;
        }

        return normalized;
    }

    /// <summary>
    ///     <para>
    ///         解析 NuGet 缓存根：可信 extraEnvironment 的 NUGET_PACKAGES（绝对路径）优先，否则派生
    ///         &lt;sandboxHome&gt;\nuget-cache；非绝对覆盖 fail closed。
    ///     </para>
    ///     <para>
    ///         Resolves the NuGet cache root: a trusted extraEnvironment NUGET_PACKAGES
    ///         (absolute path) wins, otherwise &lt;sandboxHome&gt;\nuget-cache is derived;
    ///         a non-absolute override fails closed.
    ///     </para>
    /// </summary>
    private static string ResolveNuGetCacheRoot(
        IReadOnlyDictionary<string, string> extraEnvironment, string sandboxHome)
    {
        if (!extraEnvironment.TryGetValue("NUGET_PACKAGES", out var configured))
            return Path.Combine(sandboxHome, "nuget-cache");

        if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured))
            throw new
                InvalidOperationException($"The trusted sandbox environment variable 'NUGET_PACKAGES' must be a fully qualified absolute path: '{configured}'.");

        return configured.Trim();
    }

    /// <summary>
    ///     <para>
    ///         构造组合期可信环境附加项：默认 NUGET_PACKAGES、Git 精确信任配置、可信 extraEnvironment 覆盖与
    ///         NUGET_SCRATCH 受管默认值（可信覆盖优先）。只推导字典，不创建目录。
    ///     </para>
    ///     <para>
    ///         Builds the composition-time trusted environment extras: the default NUGET_PACKAGES, the exact Git
    ///         trust configuration, trusted extraEnvironment overrides, and the managed NUGET_SCRATCH default
    ///         (trusted overrides win). Only a dictionary is derived; no directory is created.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         本层只承载可信环境附加项（默认 NUGET_PACKAGES、受管 NUGET_SCRATCH、Git 配置与可信
    ///         extraEnvironment 覆盖，其中可含显式 PATH）；planner 自身不生成 PATH。工具根不进入本层，而由环境
    ///         构造末尾按 spawn 语义追加：<see cref="SandboxTargetEnvironment.BuildForSlot" /> 先按整键覆盖应用
    ///         本层（显式 PATH 因此替换宿主 PATH），再把工具根追加到最终 PATH 末尾；
    ///         <see cref="SandboxTargetEnvironment.BuildCompositionEnvironment" /> 在组合期使用同一语义。
    ///     </para>
    ///     <para>
    ///         This layer carries trusted environment extras only (the default NUGET_PACKAGES, the managed
    ///         NUGET_SCRATCH, the Git configuration, and trusted extraEnvironment overrides, which may include an
    ///         explicit PATH); the planner itself produces no PATH. The tools root is not part of this layer and is
    ///         appended at the end of environment construction as at spawn:
    ///         <see cref="SandboxTargetEnvironment.BuildForSlot" /> applies the layer as whole-key overrides (so an
    ///         explicit PATH replaces the host PATH), then appends the tools root to the final PATH;
    ///         <see cref="SandboxTargetEnvironment.BuildCompositionEnvironment" /> uses the same semantics at
    ///         composition.
    ///     </para>
    /// </remarks>
    private static IReadOnlyDictionary<string, string> BuildTrustedEnvironmentExtras(
        IReadOnlyDictionary<string, string> extraEnvironment, string workspaceRoot, string nugetCacheRoot,
        string nugetScratchRoot)
    {
        var environment = new Dictionary<string, string>(
            BuildGitEnvironment(extraEnvironment, workspaceRoot, nugetCacheRoot),
            StringComparer.OrdinalIgnoreCase);
        if (environment.TryGetValue("NUGET_HTTP_CACHE_PATH", out var httpCacheRoot))
        {
            if (string.IsNullOrWhiteSpace(httpCacheRoot))
            {
                // NuGet 默认值只接受空字符串；把空白覆盖收敛为空，保留 slot-local fallback 语义。
                environment["NUGET_HTTP_CACHE_PATH"] = string.Empty;
            }
            else
            {
                if (!Path.IsPathFullyQualified(httpCacheRoot))
                    throw new InvalidOperationException(
                        $"The trusted sandbox environment variable 'NUGET_HTTP_CACHE_PATH' must be a fully qualified " +
                        $"absolute path when configured: '{httpCacheRoot}'.");

                environment["NUGET_HTTP_CACHE_PATH"] = SandboxManagedNuGetScratchLayout.NormalizePath(
                    httpCacheRoot, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam);
            }
        }
        // NUGET_SCRATCH 是受管默认值：可信 extraEnvironment 已显式给出时保持其覆盖优先级。
        if (!environment.ContainsKey("NUGET_SCRATCH")) environment["NUGET_SCRATCH"] = nugetScratchRoot;
        return environment;
    }

    /// <summary>
    ///     <para>
    ///         从过滤后的组合期环境推导需要绑定的 NuGet HTTP 缓存：显式非空 <c>NUGET_HTTP_CACHE_PATH</c> 优先；
    ///         缺失或空白但存在可信共享 <c>LOCALAPPDATA</c> 时按 NuGet 默认值 <c>&lt;LOCALAPPDATA&gt;\NuGet\v3-cache</c>
    ///         推导；没有 LOCALAPPDATA（每槽默认值）时不返回绑定路径。路径一律经最终路径接缝规范化，非绝对路径
    ///         fail-closed。
    ///     </para>
    ///     <para>
    ///         Derives the NuGet HTTP cache that must be bound from the filtered composition environment: a
    ///         nonblank explicit <c>NUGET_HTTP_CACHE_PATH</c> wins; when it is absent or blank but a trusted shared
    ///         <c>LOCALAPPDATA</c> exists, the NuGet default <c>&lt;LOCALAPPDATA&gt;\NuGet\v3-cache</c> is derived;
    ///         a missing LOCALAPPDATA (the per-slot default) produces no binding. Every path goes through the final-path
    ///         resolution seam, and non-absolute values fail closed.
    ///     </para>
    /// </summary>
    internal static string? ResolveEffectiveHttpCacheRoot(
        IReadOnlyDictionary<string, string> environment, IReadOnlyDictionary<string, string> trustedExtras,
        Func<string, string?>? resolveFinalPath = null)
    {
        var resolve = resolveFinalPath ?? SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam;
        if (environment.TryGetValue("NUGET_HTTP_CACHE_PATH", out var explicitPath) &&
            !string.IsNullOrWhiteSpace(explicitPath))
        {
            if (!Path.IsPathFullyQualified(explicitPath))
                throw new InvalidOperationException(
                    $"The trusted sandbox environment variable 'NUGET_HTTP_CACHE_PATH' must be a fully qualified " +
                    $"absolute path when configured: '{explicitPath}'.");

            return SandboxManagedNuGetScratchLayout.NormalizePath(explicitPath, resolve);
        }

        // 只有可信显式覆盖才代表跨执行共享的 LOCALAPPDATA；BuildCompositionEnvironment 可能由静态 SandboxTempRoot
        // 合成该键，这种值不能用于推导跨执行 HTTP 缓存绑定。
        if (!trustedExtras.TryGetValue("LOCALAPPDATA", out var localAppData) ||
            !environment.TryGetValue("LOCALAPPDATA", out var effectiveLocalAppData) ||
            !string.Equals(localAppData, effectiveLocalAppData, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(localAppData))
            return null;

        if (!Path.IsPathFullyQualified(localAppData))
            throw new InvalidOperationException(
                $"The trusted sandbox environment variable 'LOCALAPPDATA' must be a fully qualified absolute path " +
                $"when binding the default NuGet HTTP cache: '{localAppData}'.");

        var defaultHttpCache = Path.Combine(localAppData.Trim(), "NuGet", "v3-cache");
        return SandboxManagedNuGetScratchLayout.NormalizePath(defaultHttpCache, resolve);
    }

    /// <summary>
    ///     <para>读取并规范化过滤后环境中的绝对绑定路径；缺失、空白或相对值一律 fail-closed。</para>
    ///     <para>
    ///         Reads and normalizes an absolute binding path from the filtered environment; missing, blank, or
    ///         relative values fail closed.
    ///     </para>
    /// </summary>
    internal static string RequireEffectiveBindingPath(
        IReadOnlyDictionary<string, string> environment, string variableName, string? managedScratchKeyDirectory = null,
        Func<string, string?>? resolveFinalPath = null)
    {
        if (!environment.TryGetValue(variableName, out var value) ||
            string.IsNullOrWhiteSpace(value) ||
            !Path.IsPathFullyQualified(value))
            throw new InvalidOperationException(
                $"The effective sandbox environment variable '{variableName}' must be a fully qualified absolute " +
                "path; refusing to claim a managed NuGet scratch binding.");

        return managedScratchKeyDirectory is null
            ? SandboxManagedNuGetScratchLayout.NormalizePath(value,
                resolveFinalPath ?? SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam)
            : SandboxManagedNuGetScratchLayout.NormalizeScratchBinding(value, managedScratchKeyDirectory);
    }

    /// <summary>
    ///     <para>
    ///         保留可信附加配置，以进程级 Git 配置精确信任当前工作区；先统一键名与重复项，再写回已定型的
    ///         NUGET_PACKAGES 根，确保规划和 spawn 同源；畸形配置拒绝启动。
    ///     </para>
    ///     <para>
    ///         Preserves trusted extras and trusts the exact workspace through process-scoped Git configuration;
    ///         normalizes key names and duplicates before writing back the finalized NUGET_PACKAGES root so planning
    ///         and spawn share one path; rejects malformed configuration.
    ///     </para>
    /// </summary>
    private static IReadOnlyDictionary<string, string> BuildGitEnvironment(
        IReadOnlyDictionary<string, string> extras, string workspaceRoot, string nugetCacheRoot)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in extras) environment[name] = value;
        environment["NUGET_PACKAGES"] = nugetCacheRoot;

        var count = 0;
        if (environment.TryGetValue("GIT_CONFIG_COUNT", out var configuredCount) &&
            !string.IsNullOrEmpty(configuredCount)                               &&
            (!int.TryParse(configuredCount, NumberStyles.None, CultureInfo.InvariantCulture, out count) ||
             count > 1024))
            throw new InvalidOperationException("Sandbox GIT_CONFIG_COUNT must be an integer between 0 and 1024.");

        for (var index = 0; index < count; index++)
        {
            var suffix = index.ToString(CultureInfo.InvariantCulture);
            if (!environment.TryGetValue("GIT_CONFIG_KEY_" + suffix, out var key) ||
                string.IsNullOrEmpty(key)                                         ||
                !environment.ContainsKey("GIT_CONFIG_VALUE_" + suffix))
                throw new InvalidOperationException($"Sandbox Git configuration pair {suffix} is incomplete.");
        }

        // 清除系统、全局及附加配置中的旧信任列表，只自动信任本工作区，不包含子仓库通配符。
        var resetIndex     = count.ToString(CultureInfo.InvariantCulture);
        var workspaceIndex = (count + 1).ToString(CultureInfo.InvariantCulture);
        environment["GIT_CONFIG_KEY_"   + resetIndex]     = "safe.directory";
        environment["GIT_CONFIG_VALUE_" + resetIndex]     = "";
        environment["GIT_CONFIG_KEY_"   + workspaceIndex] = "safe.directory";
        environment["GIT_CONFIG_VALUE_" + workspaceIndex] =
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot)).Replace('\\', '/');
        environment["GIT_CONFIG_COUNT"] = (count + 2).ToString(CultureInfo.InvariantCulture);
        return environment;
    }

    private static string RequireAbsoluteSetting(string? value, string fieldName) =>
        string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value)
            ? throw new
                InvalidOperationException($"The trusted Windows sandbox setting '{fieldName}' must be a fully qualified absolute path" +
                                          (string.IsNullOrWhiteSpace(value) ? "." : $": '{value}'."))
            : value.Trim();

    /// <summary>
    ///     <para>
    ///         规划结果：已校验的组件绝对路径（去空白）、NuGet 缓存根/受管 scratch 根/工具根绝对路径（不创建）、
    ///         可选的显式临时根、规范化的有效额外写根（含派生根）、组合期目标环境、可信环境附加项与有效隔离策略。
    ///     </para>
    ///     <para>
    ///         The plan: validated absolute component paths (trimmed), the absolute NuGet cache root, managed
    ///         scratch root, and tools root (none created), the optional explicit temp root, the normalized
    ///         effective additional write roots (derived roots included), the composition-time target environment,
    ///         the trusted environment extras, and the effective isolation policy.
    ///     </para>
    /// </summary>
    internal sealed record PolicyPlan
    {
        public required WindowsSandboxComponentResolution ResolvedComponents { get; init; }

        public required string SetupExecutablePath { get; init; }

        public required string RunnerExecutablePath { get; init; }

        public required string SandboxHome { get; init; }

        /// <summary>
        ///     <para>
        ///         显式 <c>SandboxTempRoot</c> 的绝对路径；未显式配置时为 null，表示每次执行使用独占槽位目录，
        ///         不存在静态临时根。
        ///     </para>
        ///     <para>
        ///         The absolute explicit <c>SandboxTempRoot</c>; null when unconfigured, meaning each execution uses
        ///         its exclusive slot directory and no static temp root exists.
        ///     </para>
        ///     </summary>
        public string? TempRoot { get; init; }

        /// <summary>
        ///     <para>派生或可信覆盖的 NuGet 缓存根（绝对路径，组合器负责创建目录）。</para>
        ///     <para>
        ///         The derived or trusted-override NuGet cache root (absolute; the composer
        ///         creates the directory).
        ///     </para>
        /// </summary>
        public required string NuGetCacheRoot { get; init; }

        /// <summary>
        ///     <para>
        ///         按生效 NUGET_PACKAGES 规范化路径映射的受管 NuGet scratch 根（绝对路径，组合器按受保护显式 DACL
        ///         创建，绝不进入 helper write_roots）。
        ///     </para>
        ///     <para>
        ///         The managed NuGet scratch root mapped from the effective NUGET_PACKAGES normalized path
        ///         (absolute; the composer creates it under a protected explicit DACL, and it never enters the
        ///         helper's write_roots).
        ///     </para>
        /// </summary>
        public required string NuGetScratchRoot { get; init; }

        /// <summary>
        ///     <para>沙箱工具根 &lt;sandboxHome&gt;\tools（绝对路径，组合器负责创建目录）。</para>
        ///     <para>
        ///         The sandbox tools root &lt;sandboxHome&gt;\tools (absolute; the composer
        ///         creates the directory).
        ///     </para>
        /// </summary>
        public required string ToolsRoot { get; init; }

        /// <summary>
        ///     <para>
        ///         过滤后生效的 NuGet HTTP 缓存根：显式 <c>NUGET_HTTP_CACHE_PATH</c> 或可信共享
        ///         <c>LOCALAPPDATA</c> 下的 NuGet 默认缓存，均已规范化并回写到目标环境和可信覆盖层；
        ///         每槽默认 LOCALAPPDATA 时为 null，不创建声明，也不写入该键。
        ///     </para>
        ///     <para>
        ///         The effective NuGet HTTP cache root after filtering: an explicit <c>NUGET_HTTP_CACHE_PATH</c> or
        ///         the NuGet default under a trusted shared <c>LOCALAPPDATA</c>, normalized and written back to both
        ///         the target environment and the trusted extras; null for a per-slot LOCALAPPDATA default, so no
        ///         declaration or key is created.
        ///     </para>
        /// </summary>
        public string? EffectiveHttpCacheRoot { get; init; }

        /// <summary>
        ///     <para>
        ///         组合期可信环境附加项（默认 NUGET_PACKAGES、Git 配置、可信 extraEnvironment 与 NUGET_SCRATCH
        ///         默认值；有生效共享 HTTP 缓存时含规范化 NUGET_HTTP_CACHE_PATH）：单次执行按槽位重建环境时作为覆盖层
        ///         复用，保持同一份可信配置。工具根不在其中，由 <see cref="SandboxTargetEnvironment.BuildForSlot" />
        ///         在 PATH 末尾追加。
        ///     </para>
        ///     <para>
        ///         The composition-time trusted environment extras (the default NUGET_PACKAGES, the Git
        ///         configuration, trusted extraEnvironment, the NUGET_SCRATCH default, and a normalized
        ///         NUGET_HTTP_CACHE_PATH when a shared HTTP cache is effective): reused as the override layer when a
        ///         single execution rebuilds its environment per slot, keeping one trusted configuration source. The
        ///         tools root is not part of it; <see cref="SandboxTargetEnvironment.BuildForSlot" /> appends it to the
        ///         end of PATH.
        ///     </para>
        /// </summary>
        public required IReadOnlyDictionary<string, string> TrustedEnvironmentExtras { get; init; }

        public required IReadOnlyList<string> AdditionalWriteRoots { get; init; }

        public required IReadOnlyDictionary<string, string> TargetEnvironment { get; init; }

        public required IReadOnlyDictionary<string, string> HostEnvironment { get; init; }

        public required SandboxIsolationPolicy Policy { get; init; }
    }
}
