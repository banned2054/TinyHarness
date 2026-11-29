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
///         完整的两组结果在进程内缓存，使同一槽位索引在普通执行与 C2 授权执行之间复用同一份 DACL 主体集合，
///         避免“一端创建、另一端校验失败”的自伤。
///     </para>
///     <para>
///         Resolves the slot principals of one sandbox execution: the execution's sandbox account SID (from
///         <c>LoadAccount</c>) plus the managed sandbox groups (<c>TinyHarnessUsers</c> and, on the current
///         deployment generation, <c>TinyHarnessAuthUsers</c>). The group SIDs are independent of the account family
///         and the complete two-group result is cached per process, so the same slot index reuses one DACL principal
///         set across ordinary and C2 authorized executions instead of letting one side create a slot the other side
///         can never re-validate.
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
///         只缓存两组齐全的成功结果：单组 fallback 绝不进入缓存，因此 provisioning 升级到 v7 后同一进程内的下一次
///         解析仍能解析出两组。解析只读本地账户数据库与两个小型 JSON 文件，必须在 <c>LoadAccount</c> 之后、槽位
///         获取之前调用，且禁止在拒读刷新门内调用。
///     </para>
///     <para>
///         Only a successful two-group result is cached: the single-group fallback never enters the cache, so after
///         provisioning upgrades to v7 the same process still resolves both groups on its next call. Resolution only
///         reads the local account database and two small JSON files and must run after <c>LoadAccount</c> and before
///         acquiring a slot, never inside the deny-read refresh gate.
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

    private static readonly Lock Gate = new();

    private static IReadOnlyList<SecurityIdentifier>? _cachedSharedSids;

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
    ///         异常表示翻译失败。接缝旁路进程内缓存，避免测试注入的合成 SID 污染生产解析结果。
    ///     </para>
    ///     <para>
    ///         The resolver overload with a group-lookup seam: <paramref name="resolveGroupSid" /> returns null when
    ///         the group genuinely does not exist and throws when the translation fails. The seam bypasses the
    ///         process-wide cache so test-injected synthetic SIDs never pollute production resolution.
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

    private static SandboxRuntimeTempSlotPrincipals ResolveCore(
        SecurityIdentifier                  sandboxAccountSid,
        WindowsSandboxComponents            components,
        bool                                authorizedReadRequired,
        Func<string, SecurityIdentifier?>?  resolveGroupSid)
    {
        ArgumentNullException.ThrowIfNull(sandboxAccountSid);
        ArgumentNullException.ThrowIfNull(components);

        var shared  = ResolveSharedGroupSids(components, authorizedReadRequired, resolveGroupSid);
        return new SandboxRuntimeTempSlotPrincipals(shared, [sandboxAccountSid]);
    }

    private static IReadOnlyList<SecurityIdentifier> ResolveSharedGroupSids(
        WindowsSandboxComponents            components,
        bool                                authorizedReadRequired,
        Func<string, SecurityIdentifier?>?  resolveGroupSid)
    {
        if (resolveGroupSid is not null)
            return ResolveSharedGroupSidsCore(components, authorizedReadRequired, resolveGroupSid);

        lock (Gate)
        {
            // 只有两组齐全的结果才进入缓存：失败与单组 fallback 必须每次重新解析，避免把暂时性失败或旧部署代
            // 固化为进程级状态。
            if (_cachedSharedSids is { } cached) return cached;

            var resolved = ResolveSharedGroupSidsCore(components, authorizedReadRequired, TranslateGroup);
            if (resolved.Count > 1) _cachedSharedSids = resolved;
            return resolved;
        }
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
