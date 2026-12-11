using System.Security.Principal;
using System.Text.Json;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         沙箱就绪状态检查：setup/runner 组件存在、setup marker 完成且版本一致、marker 与凭据文件
///         的账户名与本 build 期望一致（仍为旧 Codex 用户名时明确拒绝复用）、cap_sid 可解析、凭据文件
///         可解析；另有在线账户就绪变体供生效在线执行的前置检查使用。聚合全部问题返回，不做任何
///         修复；执行路径据此 fail closed。
///     </para>
///     <para>
///         Sandbox readiness check: setup/runner components exist, the setup marker
///         is complete with a matching version, the marker's and credentials' account
///         names match this build's expectations (legacy Codex usernames are
///         explicitly refused), cap_sid parses, and the credentials file parses; an
///         online-account readiness variant feeds the preflight of network-enabled
///         execution. All problems are aggregated; nothing is repaired, and the
///         execution path fails closed on the result.
///     </para>
/// </summary>
public sealed class WindowsSandboxStateInspector
{
    /// <summary>
    ///     <para>创建仅检查组件与 marker/cap_sid/凭据的状态检查器。</para>
    ///     <para>Creates an inspector that checks components and the marker/cap_sid/credentials only.</para>
    /// </summary>
    public WindowsSandboxStateInspector(WindowsSandboxComponents components) : this(components, null) { }

    /// <summary>
    ///     <para>
    ///         创建附带受管 scratch 只读诊断的状态检查器；诊断问题并入就绪问题，诊断信息由调用方单独展示。
    ///     </para>
    ///     <para>
    ///         Creates an inspector with read-only managed scratch diagnostics; diagnostic problems join the readiness
    ///         problems while informational lines stay with the caller for display.
    ///     </para>
    /// </summary>
    public WindowsSandboxStateInspector(
        WindowsSandboxComponents components, WindowsSandboxScratchDiagnostics? scratchDiagnostics)
    {
        Components         = components;
        ScratchDiagnostics = scratchDiagnostics;
    }

    public WindowsSandboxComponents             Components          { get; }
    public WindowsSandboxScratchDiagnostics?    ScratchDiagnostics  { get; }

    /// <summary>
    ///     <para>离线状态检查用的组 SID 查询接缝。省略时查询本机组。</para>
    ///     <para>Group SID lookup for offline status checks. Defaults to the local group lookup.</para>
    /// </summary>
    internal static Func<string, SecurityIdentifier?>? SharedGroupLookupForTests { get; set; }

    public async Task<WindowsSandboxStatus> InspectAsync(CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        if (!File.Exists(Components.SetupExecutablePath))
            problems.Add($"Setup executable not found: {Components.SetupExecutablePath}");

        if (!File.Exists(Components.RunnerExecutablePath))
            problems.Add($"Runner executable not found: {Components.RunnerExecutablePath}");

        await InspectMarkerAsync(problems, cancellationToken).ConfigureAwait(false);
        await InspectCapabilitySidsAsync(problems, cancellationToken).ConfigureAwait(false);
        await InspectUsersFileAsync(problems, cancellationToken).ConfigureAwait(false);
        if (ScratchDiagnostics is not null) problems.AddRange(ScratchDiagnostics.Problems);
        return problems.Count == 0
            ? WindowsSandboxStatus.Ok()
            : WindowsSandboxStatus.Blocked(problems);
    }

    /// <summary>
    ///     <para>启动宿主进程前只读复核受信配置指向的实际沙箱部署；常设联网时也检查本机在线账户。</para>
    ///     <para>Rechecks the live sandbox deployment selected by trusted settings before host launch, including the local online account when required.</para>
    /// </summary>
    internal static async ValueTask<bool> IsDeploymentReadyForHostLaunchAsync(
        WindowsSandboxSettings? settings, string workspaceRoot, IReadOnlyDictionary<string, string> knownSecrets,
        string? appBaseDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || settings is not { Enabled: true }) return false;

        var components = await Task.Run(() => ResolveDeployment(settings, workspaceRoot, knownSecrets, appBaseDirectory),
                                        cancellationToken).ConfigureAwait(false);
        if (components is null) return false;

        var inspector = new WindowsSandboxStateInspector(components);
        if (!(await inspector.InspectAsync(cancellationToken).ConfigureAwait(false)).Ready)
            return false;

        // 刷新门可能清理旧租约。并发刷新造成的读取失败按未就绪处理。
        return settings.NetworkPolicy != SandboxNetworkPolicy.Enabled ||
               (await inspector.InspectOnlineAccountAsync(cancellationToken).ConfigureAwait(false)).Ready;
    }

    private static WindowsSandboxComponents? ResolveDeployment(
        WindowsSandboxSettings settings, string workspaceRoot, IReadOnlyDictionary<string, string> knownSecrets,
        string? appBaseDirectory)
    {
        var plan = WindowsSandboxPolicyPlanner.Plan(settings, workspaceRoot, knownSecrets,
                                                    appBaseDirectory : appBaseDirectory);
        if (SandboxFinalPathResolver.TryResolveDirectoryIdentity(plan.SandboxHome) is not { } home) return null;

        var writeRoots = SandboxIsolationPolicy.Deduplicate(
        [
            workspaceRoot, .. plan.AdditionalWriteRoots, .. plan.Policy.EffectiveWriteRoots,
            .. plan.Policy.TempWriteRoots, .. plan.TempRoot is { } tempRoot ? new[] { tempRoot } : []
        ]);
        var exclusions = WindowsSandboxComponentResolver.ComponentExclusionRoots(writeRoots, plan.SandboxHome);
        var setup = WindowsSandboxComponentResolver.ValidateExecutableForUse(plan.ResolvedComponents.Setup,
                                                                             plan.ResolvedComponents.AppBaseDirectory, exclusions);
        var runner = WindowsSandboxComponentResolver.ValidateExecutableForUse(plan.ResolvedComponents.Runner,
                                                                               plan.ResolvedComponents.AppBaseDirectory, exclusions);
        var components = new WindowsSandboxComponents
        {
            SandboxHome = home.FinalPath,
            SetupExecutablePath = setup.FinalPath,
            RunnerExecutablePath = runner.FinalPath,
            AllowTcpLoopback = settings.AllowTcpLoopback
        };
        foreach (var path in components.ProtectedHomeSubpaths)
        {
            var finalPath = SandboxFinalPathResolver.TryGetFinalPathAllowMissing(path);
            if (WindowsSandboxComponentResolver.FindPlacementConflict(path, finalPath, writeRoots) is not null)
                return null;
        }

        return components;
    }

    /// <summary>
    ///     <para>
    ///         从可信设置推导受管 scratch 与生效 HTTP 缓存根，并只读检查归属声明及 scratch 是否已创建。
    ///         任何推导或读取失败都作为问题返回；本方法不创建目录、不写声明、不调用组合器或提权器。
    ///     </para>
    ///     <para>
    ///         Derives the managed scratch and effective HTTP cache roots from trusted settings and read-only checks
    ///         ownership declarations and scratch creation. Derivation and read failures become problem items;
    ///         nothing is created, no declaration is written, and neither the composer nor the elevator is called.
    ///     </para>
    /// </summary>
    public static async Task<WindowsSandboxScratchDiagnostics> InspectScratchForSettingsAsync(
        WindowsSandboxSettings settings, string workspaceRoot, string? appBaseDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        WindowsSandboxPolicyPlanner.PolicyPlan plan;
        try
        {
            plan = WindowsSandboxPolicyPlanner.Plan(settings, workspaceRoot, appBaseDirectory : appBaseDirectory);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or
                                       UnauthorizedAccessException)
        {
            return new WindowsSandboxScratchDiagnostics
            {
                SandboxHome      = "",
                NuGetScratchRoot = "",
                State            = SandboxManagedScratchInspectionState.Damaged,
                Problems         = [$"Cannot derive the managed NuGet scratch paths for status: {ex.Message}"],
                ConflictProblems = [$"Cannot derive the managed NuGet scratch paths for status: {ex.Message}"]
            };
        }

        // 归属声明记录的是过滤后实际下发的包缓存与 scratch；可信 NUGET_SCRATCH 覆盖时它们可能不同于派生默认根。
        var (effectivePackages, effectiveScratch, cacheKey) = ResolveEffectiveScratchBindings(
            plan.TargetEnvironment);
        var components = new WindowsSandboxComponents
        {
            SandboxHome          = plan.SandboxHome,
            SetupExecutablePath  = plan.SetupExecutablePath,
            RunnerExecutablePath = plan.RunnerExecutablePath,
            AllowTcpLoopback     = settings.AllowTcpLoopback
        };
        return await InspectScratchBindingsCoreAsync(plan.SandboxHome, effectivePackages, effectiveScratch,
                                                      plan.EffectiveHttpCacheRoot, cacheKey, cancellationToken,
                                                      currentSharedSids : null, statusComponents : components)
                    .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         从过滤后的目标环境解析归属声明实际对应的包缓存、有效 scratch 与包缓存键。可信
    ///         <c>NUGET_SCRATCH</c> 覆盖与派生 key 目录可以不同；声明键始终来自物理包缓存，绝不能从 scratch 目录名
    ///         反推，否则合法覆盖会被误判为归属冲突。缺失或非绝对的键回退到规划派生根，路径经同一最终路径接缝规范化。
    ///     </para>
    ///     <para>
    ///         Resolves the package cache, effective scratch, and package cache key that an ownership declaration
    ///         actually describes from the filtered target environment. A trusted <c>NUGET_SCRATCH</c> override may
    ///         differ from the derived key directory; the declaration key always comes from the physical package
    ///         cache and is never inferred from the scratch directory name, which would misreport a legal override as
    ///         an ownership conflict. Missing, blank, or non-absolute effective values fail closed; paths are
    ///         normalized through the planner's shared final-path binding validator.
    ///     </para>
    /// </summary>
    internal static (string Packages, string Scratch, string CacheKey) ResolveEffectiveScratchBindings(
        IReadOnlyDictionary<string, string> environment)
    {
        var packages = WindowsSandboxPolicyPlanner.RequireEffectiveBindingPath(environment, "NUGET_PACKAGES");
        var scratch  = WindowsSandboxPolicyPlanner.RequireEffectiveBindingPath(environment, "NUGET_SCRATCH");
        var cacheKey = SandboxManagedNuGetScratchLayout.Key(
            packages, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam);
        return (packages, scratch, cacheKey);
    }

    /// <summary>
    ///     <para>
    ///         只读检查受管 NuGet scratch 的归属声明、目录状态与已有 ACL/代际记录：归属冲突、声明损坏、已创建目录
    ///         却缺少声明以及无法证明的 ACL/代际损坏属于问题；首次尚未创建、合法自定义覆盖与可迁移旧代分别分类，
    ///         后两者不阻断 provisioning。读取使用共享/删除友好句柄，不获取写锁、不改 ACL、不创建任何路径。
    ///     </para>
    ///     <para>
    ///         Read-only check of managed NuGet scratch ownership declarations, directory state, and existing ACL and
    ///         generation records: ownership conflicts, corruption, an existing directory without a declaration, and
    ///         unprovable ACL/generation damage are problems; first-time creation, a legal custom binding, and a
    ///         migratable old generation are classified separately, with the latter two not blocking provisioning.
    ///         Reads use share/delete-friendly handles, never take a write lock, change an ACL, or create a path.
    ///     </para>
    /// </summary>
    public static Task<WindowsSandboxScratchDiagnostics> InspectScratchBindingsAsync(
        string sandboxHome, string nugetCacheRoot, string nugetScratchRoot, string? effectiveHttpCacheRoot,
        CancellationToken cancellationToken = default,
        IReadOnlyList<SecurityIdentifier>? currentSharedSids = null) =>
        InspectScratchBindingsAsync(sandboxHome, nugetCacheRoot, nugetScratchRoot, effectiveHttpCacheRoot,
                                    cacheKey : null, cancellationToken, currentSharedSids);

    /// <summary>
    ///     <para>允许调用方显式传入归属声明的缓存键；null 时从确定性 scratch 目录名推导。</para>
    ///     <para>
    ///         Accepts an explicit ownership cache key; when null, the key is derived from the deterministic scratch
    ///         directory name.
    ///     </para>
    /// </summary>
    public static Task<WindowsSandboxScratchDiagnostics> InspectScratchBindingsAsync(
        string sandboxHome, string nugetCacheRoot, string nugetScratchRoot, string? effectiveHttpCacheRoot,
        string? cacheKey, CancellationToken cancellationToken = default,
        IReadOnlyList<SecurityIdentifier>? currentSharedSids = null) =>
        InspectScratchBindingsCoreAsync(sandboxHome, nugetCacheRoot, nugetScratchRoot, effectiveHttpCacheRoot,
                                        cacheKey, cancellationToken, currentSharedSids, statusComponents : null);

    private static async Task<WindowsSandboxScratchDiagnostics> InspectScratchBindingsCoreAsync(
        string sandboxHome, string nugetCacheRoot, string nugetScratchRoot, string? effectiveHttpCacheRoot,
        string? cacheKey, CancellationToken cancellationToken, IReadOnlyList<SecurityIdentifier>? currentSharedSids,
        WindowsSandboxComponents? statusComponents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        ArgumentException.ThrowIfNullOrWhiteSpace(nugetCacheRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(nugetScratchRoot);
        if (!OperatingSystem.IsWindows())
            return new WindowsSandboxScratchDiagnostics
            {
                SandboxHome            = sandboxHome,
                NuGetScratchRoot       = nugetScratchRoot,
                EffectiveHttpCacheRoot = effectiveHttpCacheRoot,
                State                  = SandboxManagedScratchInspectionState.NotCreated,
                Information            = ["当前平台不是 Windows；受管 NUGET_SCRATCH 只读诊断不适用。"]
            };

        cancellationToken.ThrowIfCancellationRequested();
        var pendingOwnership = await SandboxManagedNuGetScratchOwnership
                                     .InspectPendingOwnershipCommitAsync(cancellationToken).ConfigureAwait(false);
        if (pendingOwnership.Problem is not null)
        {
            var problem = $"Managed NuGet scratch ownership commit state cannot be proven: {pendingOwnership.Problem}";
            return new WindowsSandboxScratchDiagnostics
            {
                SandboxHome            = sandboxHome,
                NuGetScratchRoot       = nugetScratchRoot,
                EffectiveHttpCacheRoot = effectiveHttpCacheRoot,
                State                  = SandboxManagedScratchInspectionState.Damaged,
                Problems               = [problem],
                ConflictProblems       = [problem]
            };
        }

        string key;
        string managedAclKeyScratch;
        SandboxManagedNuGetScratchOwnership.OwnerInspection packageOwner;
        SandboxManagedNuGetScratchOwnership.OwnerInspection? httpOwner;
        try
        {
            key = cacheKey ?? SandboxManagedNuGetScratchLayout.RequireKeyDirectory(nugetScratchRoot).Key;
            managedAclKeyScratch = Path.Combine(
                SandboxManagedNuGetScratchLayout.ContainerDirectory(NormalizeHomeBinding(sandboxHome)), key);
            (packageOwner, httpOwner) = await SandboxManagedNuGetScratchOwnership.InspectCompositionBindingsAsync(
                key, sandboxHome, nugetCacheRoot, nugetScratchRoot, effectiveHttpCacheRoot,
                pendingOwnership.Declarations, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or
                                        UnauthorizedAccessException)
        {
            var problem = $"Cannot inspect the managed NuGet scratch for '{sandboxHome}': {ex.Message}";
            return new WindowsSandboxScratchDiagnostics
            {
                SandboxHome            = sandboxHome,
                NuGetScratchRoot       = nugetScratchRoot,
                EffectiveHttpCacheRoot = effectiveHttpCacheRoot,
                State                  = SandboxManagedScratchInspectionState.Damaged,
                Problems               = [problem],
                ConflictProblems       = [problem]
            };
        }

        var problems = new List<string>();
        var readinessProblems = new List<string>();
        var information = new List<string>();
        CollectOwnerProblems(packageOwner);
        if (httpOwner is not null) CollectOwnerProblems(httpOwner);

        var scratchExists = Directory.Exists(nugetScratchRoot);
        if (Directory.Exists(managedAclKeyScratch) && !packageOwner.Exists && packageOwner.Problem is null)
            problems.Add($"the managed NuGet scratch '{managedAclKeyScratch}' exists without an ownership declaration " +
                          $"at '{packageOwner.Path}'; refusing to treat an existing scratch as newly created");
        else if (!scratchExists && problems.Count == 0 && packageOwner.Exists)
            information.Add($"受管 NUGET_SCRATCH '{nugetScratchRoot}' 尚未创建；归属声明已匹配当前 home，按首次 provisioning 信息处理。");
        else if (!scratchExists && problems.Count == 0 && !packageOwner.Exists && httpOwner is not { Exists: true })
            information.Add($"首次 provisioning：受管 NUGET_SCRATCH '{nugetScratchRoot}' 与归属声明均尚未创建；未发现已知冲突。");

        // ACL/代际诊断与归属冲突分开：provisioning 只按归属冲突拒绝，损坏留给状态与刷新后检查。
        var conflictProblems = problems.ToArray();
        var sharedGroups = currentSharedSids ?? ResolveStatusSharedGroups(statusComponents, problems);
        var aclInspection = SandboxManagedNuGetScratchInitializer.InspectForStatus(
            sandboxHome, nugetScratchRoot, key, packageOwner.Exists && conflictProblems.Length == 0,
            sharedGroups, cancellationToken);
        problems.AddRange(aclInspection.Problems);
        if (aclInspection.State == SandboxManagedScratchInspectionState.MigratableGeneration)
            readinessProblems.Add($"the managed NuGet scratch under '{sandboxHome}' has an old ACL generation and requires provisioning.");
        information.AddRange(aclInspection.Information);
        var hasInspectionErrors = problems.Count > 0;
        problems.AddRange(readinessProblems);

        return new WindowsSandboxScratchDiagnostics
        {
            SandboxHome            = sandboxHome,
            NuGetScratchRoot       = nugetScratchRoot,
            EffectiveHttpCacheRoot = effectiveHttpCacheRoot,
            State                  = hasInspectionErrors
                ? SandboxManagedScratchInspectionState.Damaged
                : aclInspection.State,
            Problems               = problems,
            ConflictProblems       = conflictProblems,
            Information            = information
        };

        void CollectOwnerProblems(SandboxManagedNuGetScratchOwnership.OwnerInspection owner)
        {
            if (owner.Problem is { } problem) problems.Add(problem);
            if (owner.Pending)
                readinessProblems.Add(
                    $"owner declaration '{owner.Path}' has a pending ownership commit; rerun provisioning to complete it.");
        }
    }

    /// <summary>
    ///     <para>
    ///         按生效部署代解析状态检查的共享组，将解析失败计入就绪问题。只有绑定诊断时使用可用组分类 ACL。
    ///     </para>
    ///     <para>
    ///         Resolves status groups for the effective deployment and reports lookup failures as readiness problems.
    ///         Binding-only diagnostics classify ACLs using the available groups.
    ///     </para>
    /// </summary>
    private static IReadOnlyList<SecurityIdentifier>? ResolveStatusSharedGroups(
        WindowsSandboxComponents? statusComponents, List<string> problems)
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            if (statusComponents is null)
                return SandboxRuntimeTempSlotPrincipalsResolver.TryResolveSharedGroups(SharedGroupLookupForTests);

            return SandboxRuntimeTempSlotPrincipalsResolver.ResolveSharedGroups(
                statusComponents, authorizedReadRequired : false, SharedGroupLookupForTests);
        }
        catch (Exception ex) when (ex is InvalidOperationException or SystemException)
        {
            if (statusComponents is not null) problems.Add(ex.Message);
            return null;
        }
    }

    private static string NormalizeHomeBinding(string path)
    {
        var lexical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        var resolved = SandboxFinalPathResolver.TryGetFinalPathAllowMissing(lexical);
        return string.IsNullOrWhiteSpace(resolved)
            ? lexical
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
    }

    /// <summary>
    ///     <para>
    ///         在线账户就绪检查：setup marker 完成且版本/环回模式/两个账户名一致，凭据文件 online
    ///         条目存在且账户名匹配，在线账户 SID 可在本机映射。供生效在线执行的前置检查调用；
    ///         不改变 <see cref="InspectAsync" /> 的离线就绪语义。
    ///     </para>
    ///     <para>
    ///         Online-account readiness check: the setup marker is complete with
    ///         matching version, loopback mode, and both account names, the credentials
    ///         file carries a complete online entry with a matching account name, and
    ///         the online account's SID maps on this machine. It feeds the preflight of
    ///         network-enabled execution and never changes the offline readiness
    ///         semantics of <see cref="InspectAsync" />.
    ///     </para>
    /// </summary>
    public async Task<WindowsSandboxStatus> InspectOnlineAccountAsync(CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        await InspectMarkerAsync(problems, cancellationToken).ConfigureAwait(false);
        await InspectOnlineUsersFileAsync(problems, cancellationToken).ConfigureAwait(false);
        InspectOnlineAccountSid(problems);
        return problems.Count == 0
            ? WindowsSandboxStatus.Ok()
            : WindowsSandboxStatus.Blocked(problems);
    }

    /// <summary>
    ///     <para>校验凭据文件的 online 条目：条目完整、密码 blob 存在且账户名与本 build 期望一致。</para>
    ///     <para>
    ///         Validates the credentials file's online entry: entry completeness, a
    ///         present password blob, and an account name matching this build's
    ///         expectation.
    ///     </para>
    /// </summary>
    private async Task InspectOnlineUsersFileAsync(List<string> problems, CancellationToken cancellationToken)
    {
        if (!File.Exists(Components.UsersFilePath))
        {
            problems.Add($"Sandbox account credentials not found: {Components.UsersFilePath}");
            return;
        }

        try
        {
            var content = await File.ReadAllTextAsync(Components.UsersFilePath, cancellationToken)
                                    .ConfigureAwait(false);
            var users = JsonSerializer.Deserialize(content, WindowsSandboxJsonContext.Default.SandboxUsersFile);
            if (users is null || !SandboxUsersFile.IsAcceptableDeploymentVersion(users.Version))
            {
                problems.Add($"Sandbox account credentials version {users?.Version.ToString() ?? "unknown"} " +
                             $"does not match the required {SandboxUsersFile.RequiredVersion} (or the authorized generation " +
                             $"{WindowsSandboxComponents.AuthorizedSetupVersion}).");
                return;
            }

            var online = users?.Online;
            if (online is null || string.IsNullOrEmpty(online.Username) || string.IsNullOrEmpty(online.ProtectedPassword))
            {
                problems.Add("Sandbox account credentials are missing the online account entry.");
                return;
            }

            InspectAccountName(problems, "Sandbox account credentials online username", online.Username,
                               Components.OnlineUsername);
        }
        catch (JsonException ex)
        {
            problems.Add($"Sandbox account credentials are not valid JSON: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"Sandbox account credentials could not be read at {Components.UsersFilePath}: {ex.Message}");
        }
    }

    /// <summary>
    ///     <para>确认在线沙箱账户可在本机映射为 SID；账户缺失或映射失败按未就绪报告，不抛出。</para>
    ///     <para>
    ///         Confirms the online sandbox account maps to a local SID; a missing
    ///         account or failed mapping is reported as unreadiness instead of throwing.
    ///     </para>
    /// </summary>
    private void InspectOnlineAccountSid(List<string> problems)
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            _ = new NTAccount(Environment.MachineName, Components.OnlineUsername)
               .Translate(typeof(SecurityIdentifier));
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            problems.Add($"The online sandbox account '{Components.OnlineUsername}' does not map to a local SID; " +
                         $"the account may not exist yet: {ex.Message}");
        }
    }

    /// <summary>
    ///     <para>在写入组合期状态前要求已完成且匹配当前配置的部署 marker。</para>
    ///     <para>Requires a completed marker matching the current deployment before composition writes state.</para>
    /// </summary>
    internal async Task RequireProvisionedMarkerAsync(CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        await InspectMarkerAsync(problems, cancellationToken).ConfigureAwait(false);
        if (problems.Count > 0)
            throw new InvalidOperationException(string.Join(" ", problems) + " Run provisioning before composing the sandbox.");
    }

    private async Task InspectMarkerAsync(List<string> problems, CancellationToken cancellationToken)
    {
        if (!File.Exists(Components.MarkerPath))
        {
            problems.Add($"Sandbox is not provisioned (missing setup marker: {Components.MarkerPath}).");
            return;
        }

        try
        {
            if (new FileInfo(Components.MarkerPath).Length == 0)
            {
                // helper 以 CREATE_NEW 创建 marker 且仅在成功后写入 JSON，空文件意味着 setup 未完成。
                problems.Add("Sandbox setup marker exists but is empty; provisioning did not complete.");
                return;
            }

            var content = await File.ReadAllTextAsync(Components.MarkerPath, cancellationToken).ConfigureAwait(false);
            var marker  = JsonSerializer.Deserialize(content, WindowsSandboxJsonContext.Default.SandboxSetupMarker);
            // v7 授权代 provisioning 重写 marker 版本：部署代接受旧代与本模式要求的版本及授权代。
            if (marker is null ||
                (marker.Version != Components.RequiredSetupVersion &&
                 marker.Version != WindowsSandboxComponents.AuthorizedSetupVersion))
                problems.Add($"Sandbox setup marker version {marker?.Version.ToString() ?? "unknown"} does not match the required {Components.RequiredSetupVersion} (or the authorized generation {WindowsSandboxComponents.AuthorizedSetupVersion}).");
            if (marker is not null && marker.AllowTcpLoopback != Components.AllowTcpLoopback)
                problems.Add("Sandbox setup marker TCP-loopback mode does not match the trusted settings; use a separate sandbox home.");

            InspectAccountName(problems, "Sandbox setup marker offline_username", marker?.OfflineUsername,
                               Components.OfflineUsername);
            InspectAccountName(problems, "Sandbox setup marker online_username", marker?.OnlineUsername,
                               Components.OnlineUsername);
        }
        catch (JsonException ex)
        {
            problems.Add($"Sandbox setup marker is not valid JSON: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"Sandbox setup marker could not be read at {Components.MarkerPath}: {ex.Message}");
        }
    }

    private async Task InspectCapabilitySidsAsync(List<string> problems, CancellationToken cancellationToken)
    {
        if (!File.Exists(Components.CapabilitySidPath))
        {
            problems.Add($"Capability SID table not found: {Components.CapabilitySidPath}");
            return;
        }

        try
        {
            var content = await File.ReadAllTextAsync(Components.CapabilitySidPath, cancellationToken)
                                    .ConfigureAwait(false);
            var capabilitySids = JsonSerializer.Deserialize(content,
                                                            WindowsSandboxJsonContext.Default.SandboxCapabilitySids);
            if (string.IsNullOrEmpty(capabilitySids?.ReadOnly))
                problems.Add("Capability SID table is missing its readonly SID.");
        }
        catch (JsonException ex)
        {
            problems.Add($"Capability SID table is not valid JSON: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"Capability SID table could not be read at {Components.CapabilitySidPath}: {ex.Message}");
        }
    }

    private async Task InspectUsersFileAsync(List<string> problems, CancellationToken cancellationToken)
    {
        if (!File.Exists(Components.UsersFilePath))
        {
            problems.Add($"Sandbox account credentials not found: {Components.UsersFilePath}");
            return;
        }

        try
        {
            var content = await File.ReadAllTextAsync(Components.UsersFilePath, cancellationToken)
                                    .ConfigureAwait(false);
            var users = JsonSerializer.Deserialize(content, WindowsSandboxJsonContext.Default.SandboxUsersFile);
            if (users is null || !SandboxUsersFile.IsAcceptableDeploymentVersion(users.Version))
            {
                problems.Add($"Sandbox account credentials version {users?.Version.ToString() ?? "unknown"} " +
                             $"does not match the required {SandboxUsersFile.RequiredVersion} (or the authorized generation " +
                             $"{WindowsSandboxComponents.AuthorizedSetupVersion}).");
                return;
            }

            if (string.IsNullOrEmpty(users?.Offline?.Username) || string.IsNullOrEmpty(users.Offline.ProtectedPassword))
                problems.Add("Sandbox account credentials are missing the offline account entry.");
            else
                InspectAccountName(problems, "Sandbox account credentials offline username", users.Offline.Username,
                                   Components.OfflineUsername);

            if (users?.Online is { } online && !string.IsNullOrEmpty(online.Username))
                InspectAccountName(problems, "Sandbox account credentials online username", online.Username,
                                   Components.OnlineUsername);
        }
        catch (JsonException ex)
        {
            problems.Add($"Sandbox account credentials are not valid JSON: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"Sandbox account credentials could not be read at {Components.UsersFilePath}: {ex.Message}");
        }
    }

    /// <summary>
    ///     <para>
    ///         校验 marker/凭据中的账户名与本 build 期望一致。仍为旧 Codex 用户名时给出明确的
    ///         拒绝复用说明（该 home 由 Codex 发布版 provisioning，必须换独立 home 重新 provision）；
    ///         其余不匹配按版本/命名漂移报告。两者都 fail closed。
    ///     </para>
    ///     <para>
    ///         Checks that an account name from the marker or credentials matches
    ///         this build's expectation. A legacy Codex username gets an explicit
    ///         do-not-reuse explanation (that home was provisioned by a Codex
    ///         release and must be re-provisioned into an independent home); any
    ///         other mismatch is reported as namespace drift. Both fail closed.
    ///     </para>
    /// </summary>
    private void InspectAccountName(List<string> problems, string label, string? actual, string expected)
    {
        if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) return;

        if (WindowsSandboxComponents.IsLegacyCodexAccountName(actual))
            problems.Add(
                         $"{label} '{actual}' is a legacy Codex-release account name; the sandbox home was provisioned by a Codex install. " +
                         "Refusing to reuse it — provision an independent TinyHarness sandbox home with this fork's setup executable.");
        else
            problems.Add($"{label} '{actual ?? "<missing>"}' does not match this build's expected account '{expected}'.");
    }
}

/// <summary>
///     <para>
///         受管 NuGet scratch 的只读诊断：问题并入就绪状态，信息由 status 单独输出，区分首次未创建与既有故障。
///     </para>
///     <para>
///         Read-only managed NuGet scratch diagnostics: problems join readiness while informational lines are printed
///         separately by status, distinguishing a first-time missing scratch from an existing failure.
///     </para>
/// </summary>
public sealed record WindowsSandboxScratchDiagnostics
{
    public required string SandboxHome { get; init; }

    public required string NuGetScratchRoot { get; init; }

    public string? EffectiveHttpCacheRoot { get; init; }

    /// <summary>
    ///     <para>只读 ACL/代际分类；问题项存在时统一按损坏处理。</para>
    ///     <para>The read-only ACL/generation classification; the presence of any problem is reported as damaged.</para>
    /// </summary>
    internal SandboxManagedScratchInspectionState State { get; init; } =
        SandboxManagedScratchInspectionState.NotCreated;

    /// <summary>
    ///     <para>归属声明冲突或无法推导绑定导致的提权前阻断问题，不含只读 ACL/代际诊断。</para>
    ///     <para>Pre-elevation blockers from ownership declarations or path derivation, excluding read-only ACL/generation diagnostics.</para>
    /// </summary>
    internal IReadOnlyList<string> ConflictProblems { get; init; } = [];

    public IReadOnlyList<string> Problems { get; init; } = [];

    public IReadOnlyList<string> Information { get; init; } = [];
}
