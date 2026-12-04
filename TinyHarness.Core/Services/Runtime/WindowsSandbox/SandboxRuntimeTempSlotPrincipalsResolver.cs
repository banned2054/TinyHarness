using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         解析一次沙箱执行所需的槽位主体：本次执行的沙箱账户 SID（来自 <c>LoadAccount</c>）与受管沙箱组
///         （<c>TinyHarnessUsers</c>，以及当前部署代要求的 <c>TinyHarnessAuthUsers</c>）。组 SID 与账户族无关，
///         每次解析都会查询当前组 SID，使长驻宿主在 provisioning 重建受管组后立即使用新代主体。
///     </para>
///     <para>
///         Resolves the slot principals of one sandbox execution: the execution's sandbox account SID (from
///         <c>LoadAccount</c>) plus the managed sandbox groups (<c>TinyHarnessUsers</c> and, on the current
///         deployment generation, <c>TinyHarnessAuthUsers</c>). The group SIDs are independent of the account family
///         and are resolved on every call so a long-lived host observes new principals after provisioning recreates
///         the managed groups.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         <c>TinyHarnessUsers</c> 无条件必需：组缺失或任何翻译错误都抛出，由调用方按“命令未启动”fail-closed。
///         普通执行只有在 home 被确认为 legacy 时才允许缺少 <c>TinyHarnessAuthUsers</c>：marker 版本等于当前模式的
///         <c>RequiredSetupVersion</c>（严格模式 5、TCP 环回 6）且 <c>sandbox_users.json</c> 版本为
///         <see cref="SandboxUsersFile.RequiredVersion" />。凭据为 v7 时（即使 marker 仍是 v6）授权组必需；
///         任何非“组确实不存在”的翻译错误、以及 marker/凭据读取或 JSON 解析失败都不允许降级。C2 授权执行
///         始终要求两组。
///     </para>
///     <para>
///         <c>TinyHarnessUsers</c> is always required: a missing group or any translation error throws and the
///         caller fails closed with the command not started. An ordinary execution may only miss
///         <c>TinyHarnessAuthUsers</c> when the home is confirmed legacy: the marker version equals the current
///         mode's <c>RequiredSetupVersion</c> (5 strict, 6 TCP loopback) and <c>sandbox_users.json</c> is version
///         <see cref="SandboxUsersFile.RequiredVersion" />. With v7 credentials (even under a v6 marker) the
///         authorization group is required; any translation error other than a genuinely missing group, and any
///         marker or credential read or JSON failure, forbids the fallback. C2 authorized executions always require
///         both groups.
///     </para>
///     <para>
///         组 SID 不跨调用缓存，因此 provisioning 更换受管组后下一次解析即采用新主体。解析只读本地账户数据库与
///         两个小型 JSON 文件，必须在 <c>LoadAccount</c> 之后、槽位获取之前调用，且禁止在拒读刷新门内调用。
///     </para>
///     <para>
///         Group SIDs are not cached across calls, so the next resolution observes replacement managed groups after
///         provisioning. Resolution only reads the local account database and two small JSON files and must run after
///         <c>LoadAccount</c> and before acquiring a slot, never inside the deny-read refresh gate.
///     </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class SandboxRuntimeTempSlotPrincipalsResolver
{
    /// <summary>
    ///     <para>普通沙箱主体使用的受管本地组名。</para>
    ///     <para>The managed local group name used by the ordinary sandbox principals.</para>
    /// </summary>
    internal const string SandboxUsersGroupName = "TinyHarnessUsers";

    /// <summary>
    ///     <para>C2 授权沙箱主体使用的受管本地组名。</para>
    ///     <para>The managed local group name used by the C2 authorized sandbox principals.</para>
    /// </summary>
    internal const string SandboxAuthorizedUsersGroupName = "TinyHarnessAuthUsers";

    /// <summary>
    ///     <para>
    ///         解析本次执行的槽位主体；共享组集合按部署代返回两组或 legacy 单组，账户集合只含传入的沙箱账户 SID。
    ///         解析失败抛出含组名的 <see cref="InvalidOperationException" />，由调用方按启动期失败包装。
    ///     </para>
    ///     <para>
    ///         Resolves this execution's slot principals: the shared set is either both managed groups or the legacy
    ///         single group, and the account set contains only the supplied sandbox account SID. A failed resolution
    ///         throws an <see cref="InvalidOperationException" /> naming the group, which the caller wraps as a start-up
    ///         failure.
    ///     </para>
    /// </summary>
    /// <param name="sandboxAccountSid">
    ///     <para>本次执行的沙箱账户 SID；不得为空。</para>
    ///     <para>The execution's sandbox account SID; must not be null.</para>
    /// </param>
    /// <param name="components">
    ///     <para>
    ///         本次生效的沙箱组件：用于判定 legacy 代的 marker 与凭据路径来自它，因此 C2 窗口 home 也按窗口内的
    ///         代际证据判定。
    ///     </para>
    ///     <para>
    ///         The effective sandbox components: the marker and credential paths used to judge the legacy generation
    ///         come from it, so a C2 window home is judged by its own in-window generation evidence.
    ///     </para>
    /// </param>
    /// <param name="authorizedReadRequired">
    ///     <para>C2 授权执行时必须为 true：此时无条件要求两组受管组都存在。</para>
    ///     <para>Must be true for a C2 authorized execution, which then unconditionally requires both managed groups.</para>
    /// </param>
    internal static SandboxRuntimeTempSlotPrincipals Resolve(
        SecurityIdentifier       sandboxAccountSid,
        WindowsSandboxComponents components,
        bool                     authorizedReadRequired) =>
        ResolveCore(sandboxAccountSid, components, authorizedReadRequired, resolveGroupSid: null);

    /// <summary>
    ///     <para>
    ///         带组查询接缝的解析重载：<paramref name="resolveGroupSid" /> 返回 null 表示该组确实不存在，抛出
///         异常表示翻译失败。
    ///     </para>
    ///     <para>
    ///         The resolver overload with a group-lookup seam: <paramref name="resolveGroupSid" /> returns null when
///         the group genuinely does not exist and throws when the translation fails.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempSlotPrincipals Resolve(
        SecurityIdentifier                  sandboxAccountSid,
        WindowsSandboxComponents            components,
        bool                                authorizedReadRequired,
        Func<string, SecurityIdentifier?>   resolveGroupSid)
    {
        ArgumentNullException.ThrowIfNull(resolveGroupSid);
        return ResolveCore(sandboxAccountSid, components, authorizedReadRequired, resolveGroupSid);
    }

    /// <summary>
    ///     <para>
    ///         只解析受管共享组集合（不涉及执行账户、不读取 marker/凭据），供组合期受管 NuGet scratch 模板使用。
    ///         缺少 <c>TinyHarnessUsers</c> 或任何翻译错误返回 null，调用方据此退回宿主专用骨架；本方法不缓存，
    ///         使组合期失败不会固化为进程级状态。
    ///     </para>
    ///     <para>
    ///         Resolves only the managed shared-group set (no execution account, no marker or credential read) for
    ///         the composition-time managed NuGet scratch template. A missing <c>TinyHarnessUsers</c> or any
    ///         translation error returns null so callers fall back to the host-only skeleton; nothing is cached, so a
    ///         composition-time failure never becomes process-wide state.
    ///     </para>
    /// </summary>
    internal static IReadOnlyList<SecurityIdentifier>? TryResolveSharedGroups(
        Func<string, SecurityIdentifier?>? resolveGroupSid = null)
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            var lookup = resolveGroupSid ?? TranslateGroup;
            var users = lookup(SandboxUsersGroupName);
            if (users is null) return null;

            // 授权组缺失或不可翻译都退回单组：组合骨架不负责判定部署代。
            var authorized = lookup(SandboxAuthorizedUsersGroupName);
            return authorized is null ? [users] : [users, authorized];
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>
    ///         按当前部署代解析受管共享组：普通组必需，授权组缺失时只有已确认 legacy 的普通 home 才允许单组。
    ///         组缺失、翻译失败或 legacy 证据不足都抛出，由调用方计入就绪问题，绝不静默降级。
    ///     </para>
    ///     <para>
    ///         Resolves the managed shared groups for the current deployment generation: the ordinary group is always
    ///         required, and a missing authorization group is only allowed for a confirmed legacy ordinary home.
    ///         Missing groups, translation failures, or insufficient legacy evidence throw so the caller records a
    ///         readiness problem instead of silently degrading.
    ///     </para>
    /// </summary>
    /// <param name="components">
    ///     <para>用于判定 legacy 证据的生效组件。</para>
    ///     <para>The effective components used to judge legacy-generation evidence.</para>
    /// </param>
    /// <param name="authorizedReadRequired">
    ///     <para>C2 授权执行为 true，此时无条件要求两组。</para>
    ///     <para>True for a C2 authorized execution, which unconditionally requires both groups.</para>
    /// </param>
    /// <param name="resolveGroupSid">
    ///     <para>组查询接缝；null 时查询本机组，返回 null 表示该组确实不存在。</para>
    ///     <para>
    ///         Group-lookup seam; null queries the local machine, and a null result means the group genuinely does not
    ///         exist.
    ///     </para>
    /// </param>
    internal static IReadOnlyList<SecurityIdentifier> ResolveSharedGroups(
        WindowsSandboxComponents components, bool authorizedReadRequired,
        Func<string, SecurityIdentifier?>? resolveGroupSid = null) =>
        ResolveSharedGroupSidsCore(components, authorizedReadRequired, resolveGroupSid ?? TranslateGroup);

    private static SandboxRuntimeTempSlotPrincipals ResolveCore(
        SecurityIdentifier                  sandboxAccountSid,
        WindowsSandboxComponents            components,
        bool                                authorizedReadRequired,
        Func<string, SecurityIdentifier?>?  resolveGroupSid)
    {
        ArgumentNullException.ThrowIfNull(sandboxAccountSid);
        ArgumentNullException.ThrowIfNull(components);

        var shared  = ResolveSharedGroupSidsCore(components, authorizedReadRequired,
                                                 resolveGroupSid ?? TranslateGroup);
        return new SandboxRuntimeTempSlotPrincipals(shared, [sandboxAccountSid]);
    }

    private static IReadOnlyList<SecurityIdentifier> ResolveSharedGroupSidsCore(
        WindowsSandboxComponents            components,
        bool                                authorizedReadRequired,
        Func<string, SecurityIdentifier?>   resolveGroupSid)
    {
        // 普通组无条件必需：组缺失与任何翻译错误都必须 fail-closed，绝不降级为空集合。
        var users = resolveGroupSid(SandboxUsersGroupName)
                    ?? throw new InvalidOperationException(
                        $"The sandbox local group '{SandboxUsersGroupName}' could not be resolved on machine " +
                        $"'{Environment.MachineName}'; the runtime temp slot principals require it. Re-run provisioning " +
                        "from the management entry point so the managed sandbox groups exist, then retry the command.");

        // 授权组在翻译错误时直接上抛（即使 legacy home 也绝不吞掉非“组不存在”的错误）。
        var authorized = resolveGroupSid(SandboxAuthorizedUsersGroupName);
        if (authorized is not null) return [users, authorized];

        if (authorizedReadRequired)
            throw new InvalidOperationException(
                $"The sandbox local group '{SandboxAuthorizedUsersGroupName}' could not be resolved on machine " +
                $"'{Environment.MachineName}', but a C2 authorized-read execution always requires it. Re-run " +
                "provisioning from the management entry point so both managed sandbox groups exist, then retry the command.");

        if (!IsConfirmedLegacyOrdinaryHome(components))
            throw new InvalidOperationException(
                $"The sandbox local group '{SandboxAuthorizedUsersGroupName}' could not be resolved on machine " +
                $"'{Environment.MachineName}', and the sandbox home '{components.SandboxHome}' is not a confirmed " +
                "legacy deployment generation (a matching legacy setup marker plus v5 sandbox credentials), so the " +
                "single-group compatibility fallback is not allowed. Re-run provisioning from the management entry " +
                "point so both managed sandbox groups exist, then retry the command.");

        SandboxDiagnosticLog.Event(
            "runtime-tmp-slot",
            $"principals-legacy-fallback home='{components.SandboxHome}' group='{SandboxUsersGroupName}'");
        return [users];
    }

    /// <summary>
    ///     <para>
    ///         确认 home 是否属于 legacy 普通执行代：marker 版本等于当前模式的 <c>RequiredSetupVersion</c>，且
    ///     <c>sandbox_users.json</c> 版本为 5。任一文件缺失、不可读或 JSON 解析失败都返回 false（不允许降级）。
    ///     </para>
    ///     <para>
    ///         Confirms whether the home belongs to the legacy ordinary execution generation: the marker version
    ///         equals the current mode's <c>RequiredSetupVersion</c> and <c>sandbox_users.json</c> is version 5. Any
    ///         missing, unreadable, or unparsable file returns false (the fallback is not allowed).
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         只读取版本字段，绝不读取或记录密码 blob；marker 单独不足以判定 legacy，凭据为 v7 时即使 marker
    ///         仍是 v6（TCP 环回对）也必须要求授权组。
    ///     </para>
    ///     <para>
    ///         Only the version fields are read; the password blobs are never read or logged. The marker alone cannot
    ///         prove legacy status: with v7 credentials the authorization group stays required even under a v6 marker
    ///         (the TCP loopback pair).
    ///     </para>
    /// </remarks>
    private static bool IsConfirmedLegacyOrdinaryHome(WindowsSandboxComponents components)
    {
        if (!TryReadDeclaredVersion(components.MarkerPath, WindowsSandboxJsonContext.Default.SandboxSetupMarker,
                                    static marker => marker.Version, out var markerVersion))
            return false;
        if (markerVersion != components.RequiredSetupVersion) return false;

        return TryReadDeclaredVersion(components.UsersFilePath, WindowsSandboxJsonContext.Default.SandboxUsersFile,
                                      static users => users.Version, out var usersVersion) &&
               usersVersion == SandboxUsersFile.RequiredVersion;
    }

    private static bool TryReadDeclaredVersion<T>(
        string path, JsonTypeInfo<T> typeInfo, Func<T, uint> versionSelector, out uint version)
        where T : class
    {
        version = 0;
        try
        {
            using var stream = File.OpenRead(path);
            var value = JsonSerializer.Deserialize(stream, typeInfo);
            if (value is null) return false;

            version = versionSelector(value);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                      or NotSupportedException or ArgumentException or SecurityException)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot",
                $"slot-generation-unreadable path='{path}' type={ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    ///     <para>
    ///         用真实 NTAccount 翻译查询本地组；组确实不存在返回 null，其他翻译失败包装成带组名的
    ///         <see cref="InvalidOperationException" />。
    ///     </para>
    ///     <para>
    ///         Looks the local group up through the real NTAccount translation; a genuinely missing group returns
    ///         null while any other translation failure is wrapped in an <see cref="InvalidOperationException" /> that
    ///         names the group.
    ///     </para>
    /// </summary>
    private static SecurityIdentifier? TranslateGroup(string groupName)
    {
        try
        {
            return new NTAccount(Environment.MachineName, groupName).Translate(typeof(SecurityIdentifier))
                   as SecurityIdentifier
                ?? throw new InvalidOperationException(
                       $"The sandbox group '{groupName}' on machine '{Environment.MachineName}' did not translate to a security identifier.");
        }
        catch (IdentityNotMappedException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"The sandbox local group '{groupName}' could not be resolved on machine '{Environment.MachineName}': {ex.Message}",
                ex);
        }
    }
}
