using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         构造沙箱目标环境：白名单复制系统变量，用户目录默认限制在给定根内，重定向 CLI home 时关闭 SDK 全局工具
///         PATH 注入与 .NET 常驻编译服务器，可信附加变量覆盖后移除已知密钥，最后按 spawn 语义追加工具根。提供组合期
///         静态根形态（<see cref="Build" />）、单次执行的槽位形态（<see cref="BuildForSlot" />）与只用于策略身份哈希
///         的槽位模板形态（<see cref="BuildSlotTemplate" />）。
///     </para>
///     <para>
///         Builds the sandbox target environment: copies allowlisted system variables, defaults user directories
///         to the supplied root, disables SDK global-tool PATH injection and persistent .NET build servers while
///         the CLI home is redirected, applies trusted overrides, removes known secret keys, and finally appends
///         the tools root as at spawn. Exposes the static-root form used at composition (<see cref="Build" />),
///         the per-slot form used for one execution (<see cref="BuildForSlot" />), and the slot-template form used
///         only for policy-identity hashing (<see cref="BuildSlotTemplate" />).
///     </para>
/// </summary>
public static class SandboxTargetEnvironment
{
    /// <summary>
    ///     <para>
    ///         槽位模板占位根：只在策略身份哈希中替代运行时槽位路径，绝不进入任何 payload、写根或 spawn 请求。
    ///     </para>
    ///     <para>
    ///         The slot-template placeholder root: it substitutes the runtime slot path only inside the policy
    ///         identity hash and never reaches any payload, write root, or spawn request.
    ///     </para>
    /// </summary>
    internal const string SlotTemplatePlaceholderRoot = "<runtime-tmp-slot>";

    /// <summary>
    ///     <para>只复制命令发现和系统路径基础变量；其他宿主变量须经可信 extraEnvironment 显式声明。</para>
    ///     <para>
    ///         Copies only command discovery and system path basics; other host variables require explicit
    ///         declaration through trusted extraEnvironment settings.
    ///     </para>
    /// </summary>
    private static readonly string[] HostAllowList =
    [
        "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "ComSpec", "OS", "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE", "ProgramFiles", "ProgramFiles(x86)", "ProgramData"
    ];

    /// <summary>
    ///     <para>捕获只读宿主白名单环境，供同一策略的规划、身份哈希与启动复用。</para>
    ///     <para>Captures the read-only host allowlist for one policy's planning, identity hash, and spawn.</para>
    /// </summary>
    internal static IReadOnlyDictionary<string, string> CaptureHostEnvironment()
    {
        // 宿主代理键不在白名单内；后端按本次的生效网络注入代理。
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in HostAllowList)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value)) environment.Add(name, value);
        }

        return new ReadOnlyDictionary<string, string>(environment);
    }

    /// <summary>
    ///     <para>从绝对临时根构造目标环境；只推导路径，不创建目录，供策略规划与执行共用。</para>
    ///     <para>
    ///         Builds the target environment from an absolute temp root; derives paths without creating
    ///         directories so policy planning and execution share the same environment.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>可信附加变量覆盖同名默认项；knownSecrets 的键最后移除，即使覆盖默认目录也不额外授予读写根。</para>
    ///     <para>
    ///         Trusted extras override defaults; knownSecrets keys are removed last. Overriding a default
    ///         directory does not itself grant additional read or write roots.
    ///     </para>
    ///     <para>
    ///         本形态总会写入 DOTNET_CLI_HOME，因此同时把 DOTNET_ADD_GLOBAL_TOOLS_TO_PATH 默认设为 "0"，阻止 SDK
    ///         把临时 CLI home 下的全局工具目录写入持久用户 PATH；可信附加变量可在过滤前覆盖该值，knownSecrets
    ///         包含该键时仍会被移除。
    ///     </para>
    ///     <para>
    ///         This form always writes DOTNET_CLI_HOME and therefore also defaults
    ///         DOTNET_ADD_GLOBAL_TOOLS_TO_PATH to "0", so the SDK never appends the temporary CLI home's global-tool
    ///         directory to the persistent user PATH. Trusted extras may override the value before filtering, and a
    ///         knownSecrets entry for this key still removes it.
    ///     </para>
    ///     <para>
    ///         这是组合期静态根形态：TEMP/TMP 与全部用户目录都指向同一根；单次执行使用
    ///         <see cref="BuildForSlot" /> 把用户目录收敛到本次独占槽位。
    ///     </para>
    ///     <para>
    ///         This is the composition-time static-root form: TEMP/TMP and every user directory point at one
    ///         root; a single execution uses <see cref="BuildForSlot" /> to move user directories into its
    ///         exclusive slot.
    ///     </para>
    /// </remarks>
    public static IReadOnlyDictionary<string, string> Build(string                               tempRoot,
                                                            IReadOnlyDictionary<string, string>? extraVariables = null,
                                                            IReadOnlyDictionary<string, string>? knownSecrets   = null)
    {
        if (string.IsNullOrWhiteSpace(tempRoot) || !Path.IsPathFullyQualified(tempRoot))
            throw new ArgumentException($"The sandbox temp root must be a fully qualified absolute path: '{tempRoot}'.",
                                        nameof(tempRoot));

        return BuildSlotEnvironment(tempRoot, tempRoot, defaults: null, extraVariables, knownSecrets);
    }

    /// <summary>
    ///     <para>
    ///         按本次独占槽位构造目标环境：TEMP/TMP 指向显式 <c>SandboxTempRoot</c>（未显式配置时指向槽位可写
    ///         目录），HOME/USERPROFILE/DOTNET_CLI_HOME 指向槽位可写目录，两类 AppData 落在其受管子目录；随后应用
    ///         可信附加变量覆盖并移除已知密钥。只推导路径，不创建目录。
    ///     </para>
    ///     <para>
    ///         Builds the target environment for one exclusive slot: TEMP/TMP point at the explicit
    ///         <c>SandboxTempRoot</c> (falling back to the slot's writable directory when none is configured),
    ///         HOME/USERPROFILE/DOTNET_CLI_HOME point at the slot's writable directory, and both AppData
    ///         directories sit under its managed subdirectories; trusted extras then override defaults and known
    ///         secret keys are removed last. Paths are derived without creating directories.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         覆盖顺序与 <see cref="Build" /> 一致：宿主白名单 → 槽位默认目录 → 可信附加变量 → 移除密钥。
    ///         空白 <paramref name="explicitSandboxTempRoot" /> 表示未配置，绝不回退宿主 TEMP；非绝对路径直接拒绝。
    ///     </para>
    ///     <para>
    ///         The override order matches <see cref="Build" />: host allowlist, slot default directories, trusted
    ///         extras, then secret removal. A null or blank <paramref name="explicitSandboxTempRoot" /> means
    ///         unconfigured — the host TEMP is never a fallback — and a non-absolute value is refused.
    ///     </para>
    ///     <para>
    ///         槽位总会重定向 DOTNET_CLI_HOME，因此结果同时默认携带 DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="0"；
    ///         可信附加变量可在密钥过滤前覆盖该值。
    ///     </para>
    ///     <para>
    ///         The slot always redirects DOTNET_CLI_HOME, so the result also carries
    ///         DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="0" by default; trusted extras may override it before secret
    ///         filtering.
    ///     </para>
    /// </remarks>
    public static IReadOnlyDictionary<string, string> BuildForSlot(
        string                               slotWritableDirectory,
        string?                              explicitSandboxTempRoot,
        IReadOnlyDictionary<string, string>? extraVariables = null,
        IReadOnlyDictionary<string, string>? knownSecrets   = null) =>
        BuildForSlot(slotWritableDirectory, explicitSandboxTempRoot, toolsRoot: null, extraVariables, knownSecrets);

    /// <summary>
    ///     <para>
    ///         按本次独占槽位构造目标环境，并可选在最终 PATH 末尾追加工具根：顺序固定为宿主白名单（含宿主 PATH
    ///         原值）→ 七个槽位目录 → 可信附加变量（显式 PATH 整键覆盖）→ 移除已知密钥 → 追加工具根。
    ///     </para>
    ///     <para>
    ///         Builds the target environment for one exclusive slot and optionally appends the tools root to the
    ///         final PATH. The fixed order is the host allowlist (including the host PATH verbatim), the seven slot
    ///         directories, trusted extras (an explicit PATH replaces the key), known-secret removal, and finally
    ///         the tools-root append.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         工具根为空时不追加；没有 PATH 键时工具根成为唯一 PATH，否则按平台分隔符追加且不重复追加已存在
    ///         的末项。显式 PATH 覆盖优先于宿主 PATH，随后仍追加工具根。
    ///     </para>
    ///     <para>
    ///         A null tools root appends nothing; without a PATH key the tools root becomes PATH, otherwise it is
    ///         appended with the platform separator and never duplicated as the trailing entry. An explicit PATH
    ///         override wins over the host PATH and still gets the append.
    ///     </para>
    ///     <para>
    ///         槽位总会重定向 DOTNET_CLI_HOME，因此结果同时默认携带 DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="0"；可信
    ///         附加变量可在密钥过滤前覆盖该值。
    ///     </para>
    ///     <para>
    ///         The slot always redirects DOTNET_CLI_HOME, so the result also carries
    ///         DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="0" by default; trusted extras may override it before secret
    ///         filtering.
    ///     </para>
    /// </remarks>
    internal static IReadOnlyDictionary<string, string> BuildForSlot(
        string                               slotWritableDirectory,
        string?                              explicitSandboxTempRoot,
        string?                              toolsRoot,
        IReadOnlyDictionary<string, string>? extraVariables,
        IReadOnlyDictionary<string, string>? knownSecrets,
        IReadOnlyDictionary<string, string>? hostEnvironment = null)
    {
        if (string.IsNullOrWhiteSpace(slotWritableDirectory) || !Path.IsPathFullyQualified(slotWritableDirectory))
            throw new
                ArgumentException($"The slot writable directory must be a fully qualified absolute path: '{slotWritableDirectory}'.",
                                  nameof(slotWritableDirectory));

        var tempRoot = string.IsNullOrWhiteSpace(explicitSandboxTempRoot)
            ? slotWritableDirectory
            : RequireAbsoluteTempRoot(explicitSandboxTempRoot);

        return BuildSlotEnvironment(slotWritableDirectory, tempRoot, defaults: null, extraVariables, knownSecrets,
                                    toolsRoot, hostEnvironment);
    }

    /// <summary>
    ///     <para>
    ///         构造只用于策略身份哈希的槽位模板环境：槽位根替换为固定占位符
    ///         <see cref="SlotTemplatePlaceholderRoot" />，使同一配置跨执行得到同一身份，而具体槽位路径与
    ///         capability SID 不进入身份；显式 temp 根仍作为 TEMP/TMP 默认值进入模板（受可信覆盖与密钥过滤约束）。
    ///         工具根按实际 spawn 语义追加在末尾，因此身份调用方必须传入与 spawn 相同的工具根。本方法不做绝对
    ///         路径校验，其结果绝不进入任何 payload、写根或 spawn 请求。
    ///     </para>
    ///     <para>
    ///         Builds the slot-template environment used only for policy-identity hashing: the slot root is
    ///         replaced by the fixed placeholder <see cref="SlotTemplatePlaceholderRoot" /> so identical
    ///         configuration yields one identity across executions, while concrete slot paths and capability SIDs
    ///         stay out of the identity; an explicit temp root still enters the template as the TEMP/TMP default
    ///         (subject to trusted overrides and secret filtering). The tools root is appended last, matching the
    ///         real spawn semantics, so identity callers must pass the same root the spawn path uses. This method
    ///         performs no absolute-path validation, and its result never reaches any payload, write root, or spawn
    ///         request.
    ///     </para>
    /// </summary>
    internal static IReadOnlyDictionary<string, string> BuildSlotTemplate(
        string?                              explicitSandboxTempRoot,
        string?                              nugetScratchRoot,
        string?                              toolsRoot,
        IReadOnlyDictionary<string, string>? extraVariables = null,
        IReadOnlyDictionary<string, string>? knownSecrets   = null,
        IReadOnlyDictionary<string, string>? hostEnvironment = null)
    {
        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(nugetScratchRoot)) defaults["NUGET_SCRATCH"] = nugetScratchRoot;

        var tempRoot = string.IsNullOrWhiteSpace(explicitSandboxTempRoot)
            ? SlotTemplatePlaceholderRoot
            : explicitSandboxTempRoot;
        return BuildSlotEnvironment(SlotTemplatePlaceholderRoot, tempRoot, defaults, extraVariables, knownSecrets,
                                    toolsRoot, hostEnvironment);
    }

    /// <summary>
    ///     <para>
    ///         构造组合期静态目标环境：显式 <c>SandboxTempRoot</c> 存在时保持原有静态根形态（七个用户目录都指向它）；
    ///         未显式配置时不写入任何 TEMP/TMP/USERPROFILE/HOME/DOTNET_CLI_HOME/APPDATA/LOCALAPPDATA 默认值，
    ///         因此静态环境不再指向已退役的 &lt;sandboxHome&gt;\tmp，本次执行的目录改由 <see cref="BuildForSlot" /> 提供。
    ///         可信附加变量与密钥过滤语义与 <see cref="Build" /> 一致，工具根按 spawn 语义追加在 PATH 末尾。
    ///     </para>
    ///     <para>
    ///         Builds the composition-time static target environment: an explicit <c>SandboxTempRoot</c> keeps the
    ///         original static-root shape (all seven user directories point at it), while an unconfigured temp root
    ///         emits no TEMP/TMP/USERPROFILE/HOME/DOTNET_CLI_HOME/APPDATA/LOCALAPPDATA defaults so the static
    ///         environment no longer targets the retired &lt;sandboxHome&gt;\tmp and the per-execution directories
    ///         come from <see cref="BuildForSlot" /> instead. Trusted extras and secret filtering match
    ///         <see cref="Build" />, and the tools root is appended to the end of PATH as at spawn.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         未显式配置 temp 根时不写入 DOTNET_CLI_HOME，因此也不注入 DOTNET_ADD_GLOBAL_TOOLS_TO_PATH；配置后
    ///         两者一同进入静态环境，可信附加变量仍可覆盖，knownSecrets 仍可移除。
    ///     </para>
    ///     <para>
    ///         An unconfigured temp root writes no DOTNET_CLI_HOME and therefore injects no
    ///         DOTNET_ADD_GLOBAL_TOOLS_TO_PATH; once configured, both enter the static environment together, and
    ///         trusted extras can still override or knownSecrets remove them.
    ///     </para>
    /// </remarks>
    internal static IReadOnlyDictionary<string, string> BuildCompositionEnvironment(
        string?                              explicitSandboxTempRoot,
        string?                              toolsRoot,
        IReadOnlyDictionary<string, string>? extraVariables = null,
        IReadOnlyDictionary<string, string>? knownSecrets   = null,
        IReadOnlyDictionary<string, string>? hostEnvironment = null)
    {
        if (string.IsNullOrWhiteSpace(explicitSandboxTempRoot))
            return BuildSlotEnvironment(slotRoot: null, tempRoot: null, defaults: null, extraVariables, knownSecrets,
                                        toolsRoot, hostEnvironment);

        if (!Path.IsPathFullyQualified(explicitSandboxTempRoot))
            throw new
                ArgumentException($"The explicit sandbox temp root must be a fully qualified absolute path: '{explicitSandboxTempRoot}'.",
                                  nameof(explicitSandboxTempRoot));

        return BuildSlotEnvironment(explicitSandboxTempRoot, explicitSandboxTempRoot, defaults: null, extraVariables,
                                    knownSecrets, toolsRoot, hostEnvironment);
    }

    /// <summary>
    ///     <para>
    ///         槽位接管的用户目录定义表：环境变量名、相对槽位可写目录的子路径，以及是否改用临时根而非槽位根。
    ///         单次执行的实际写入（<see cref="BuildSlotEnvironment" />）与 legacy 覆盖层的剔除判定
    ///         （<see cref="SlotUserDirectoryVariables" />）都从这张表派生，使判定与写入在编译期同源。
    ///         <c>DOTNET_ADD_GLOBAL_TOOLS_TO_PATH</c> 是随 <c>DOTNET_CLI_HOME</c> 派生的安全默认值，刻意留在表外，
    ///         以保持“恰好七个目录”和 legacy 剔除语义。
    ///     </para>
    ///     <para>
    ///         The slot-owned user-directory table: the variable name, the subpath relative to the slot's writable
    ///         directory, and whether the temp root replaces the slot root. Both the per-execution writes
    ///         (<see cref="BuildSlotEnvironment" />) and the legacy override-layer exclusion
    ///         (<see cref="SlotUserDirectoryVariables" />) derive from this one table, so the predicate and the writes
    ///         stay structurally identical at compile time. <c>DOTNET_ADD_GLOBAL_TOOLS_TO_PATH</c> is a safety
    ///         default derived alongside <c>DOTNET_CLI_HOME</c> and deliberately stays outside this table so both the
    ///         "exactly seven directories" and the legacy exclusion semantics hold.
    ///     </para>
    /// </summary>
    private static readonly SlotUserDirectory[] SlotUserDirectories =
    [
        new("TEMP", "", UsesTempRoot: true),
        new("TMP", "", UsesTempRoot: true),
        new("USERPROFILE", ""),
        new("HOME", ""),
        new("DOTNET_CLI_HOME", ""),
        new("APPDATA", Path.Combine("AppData", "Roaming")),
        new("LOCALAPPDATA", Path.Combine("AppData", "Local"))
    ];

    /// <summary>
    ///     <para>
    ///         槽位接管的七个用户目录环境变量名，由 <see cref="SlotUserDirectories" /> 派生。未显式提供覆盖层时，
    ///         legacy 覆盖层派生会剔除这些键，让槽位默认目录生效；显式可信覆盖层仍按整键覆盖这些键。
    ///     </para>
    ///     <para>
    ///         The seven user-directory environment variable names the slot takes over, derived from
    ///         <see cref="SlotUserDirectories" />. When no override layer is supplied, legacy derivation drops these
    ///         keys so the slot defaults apply; an explicit trusted override layer still replaces them as whole keys.
    ///     </para>
    /// </summary>
    internal static readonly IReadOnlyList<string> SlotUserDirectoryVariables =
        SlotUserDirectories.Select(directory => directory.Name).ToArray();

    /// <summary>
    ///     <para>
    ///         判断某环境变量是否属于槽位接管的七个用户目录键（大小写不敏感，定义来自
    ///         <see cref="SlotUserDirectories" />）。
    ///     </para>
    ///     <para>
    ///         Whether a variable name is one of the seven slot-owned user-directory keys (case-insensitive; the
    ///         definition comes from <see cref="SlotUserDirectories" />).
    ///     </para>
    /// </summary>
    internal static bool IsSlotUserDirectoryVariable(string name) =>
        SlotUserDirectoryVariables.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     <para>按键排序，以大写键和原值的长度前缀编码生效环境，供身份和配置指纹共用。</para>
    ///     <para>Encodes sorted uppercase keys and original values with length prefixes for identities and fingerprints.</para>
    /// </summary>
    internal static void AppendCanonicalEntries(StringBuilder canonical, IReadOnlyDictionary<string, string> environment)
    {
        foreach (var (name, value) in environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var key = name.ToUpperInvariant();
            canonical.Append(key.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(key)
                     .Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        }
    }

    private static string RequireAbsoluteTempRoot(string explicitSandboxTempRoot) =>
        Path.IsPathFullyQualified(explicitSandboxTempRoot)
            ? explicitSandboxTempRoot
            : throw new
                ArgumentException($"The explicit sandbox temp root must be a fully qualified absolute path: '{explicitSandboxTempRoot}'.",
                                  nameof(explicitSandboxTempRoot));

    private static IReadOnlyDictionary<string, string> BuildSlotEnvironment(
        string?                              slotRoot,
        string?                              tempRoot,
        IReadOnlyDictionary<string, string>? defaults,
        IReadOnlyDictionary<string, string>? extraVariables,
        IReadOnlyDictionary<string, string>? knownSecrets,
        string?                              toolsRoot = null,
        IReadOnlyDictionary<string, string>? hostEnvironment = null)
    {
        var environment = new Dictionary<string, string>(hostEnvironment ?? CaptureHostEnvironment(),
                                                          StringComparer.OrdinalIgnoreCase);

        if (slotRoot is not null && tempRoot is not null)
        {
            // NuGet 在 Windows 上直接读取 APPDATA/LOCALAPPDATA；home 则优先使用 DOTNET_CLI_HOME，
            // 否则调用账户的已知文件夹 API，不能只依赖 USERPROFILE 环境变量重定向。键名与子路径由
            // SlotUserDirectories 单一表驱动，使实际写入与 legacy 覆盖层的剔除判定编译期同源。
            foreach (var directory in SlotUserDirectories)
            {
                var root = directory.UsesTempRoot ? tempRoot : slotRoot;
                environment[directory.Name] = directory.Subpath.Length == 0
                    ? root
                    : Path.Combine(root, directory.Subpath);
            }
        }

        // 本次装配实际重定向了 DOTNET_CLI_HOME 时，默认关闭 SDK 全局工具 PATH 注入与跨槽常驻 .NET 编译服务器：
        // 否则首跑会把 <临时 CLI home>\.dotnet\tools 写进持久用户 PATH，且同沙箱账户下常驻 MSBuild Server、
        // NodeReuse 或 VBCSCompiler 会滞留在旧槽并跨槽写新槽 TEMP 触发访问拒绝。判定与写入同源，先于可信覆盖
        // 与密钥过滤；同时写入 DOTNET_CLI_USE_MSBUILD_SERVER="0"（.NET 8+）与
        // DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER="1"（兼容旧版 SDK）。
        if (environment.ContainsKey("DOTNET_CLI_HOME"))
        {
            environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]      = "0";
            environment["DOTNET_CLI_USE_MSBUILD_SERVER"]        = "0";
            environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
            environment["MSBUILDDISABLENODEREUSE"]              = "1";
            environment["UseSharedCompilation"]                 = "false";
        }

        // 受管默认值（如 NUGET_SCRATCH）先于可信覆盖注入，保持可信配置的优先级。
        if (defaults is not null)
            foreach (var (name, value) in defaults)
                environment[name] = value;

        if (extraVariables is not null)
            foreach (var (name, value) in extraVariables)
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("An extra environment variable name must be a non-empty string.",
                                                nameof(extraVariables));

                environment[name.Trim()] = value;
            }

        // 密钥键最后移除，可信覆盖也不能把它们带入 spawn 请求。
        if (knownSecrets is not null)
            foreach (var secret in knownSecrets)
                environment.Remove(secret.Key);

        // 工具根在密钥过滤之后追加：显式 PATH 覆盖优先于宿主 PATH，随后仍按 spawn 语义得到工具根。
        // The tools root is appended after secret filtering: an explicit PATH override wins over the host PATH and
        // still receives the tools append, matching spawn semantics.
        AppendToolsRoot(environment, toolsRoot);
        return environment;
    }

    /// <summary>
    ///     <para>
    ///         把工具根追加到 PATH 末尾：为空时不追加；没有 PATH 键时工具根成为唯一 PATH；已等于末项时不重复
    ///         追加。分隔符沿用平台 <see cref="Path.PathSeparator" />。
    ///     </para>
    ///     <para>
    ///         Appends the tools root to the end of PATH: nothing happens when it is blank; without a PATH key the
    ///         tools root becomes PATH; an already-trailing entry is never duplicated. The platform
    ///         <see cref="Path.PathSeparator" /> is used.
    ///     </para>
    /// </summary>
    private static void AppendToolsRoot(Dictionary<string, string> environment, string? toolsRoot)
    {
        if (string.IsNullOrWhiteSpace(toolsRoot)) return;

        if (!environment.TryGetValue("PATH", out var path) || string.IsNullOrEmpty(path))
        {
            environment["PATH"] = toolsRoot;
            return;
        }

        var separator = Path.PathSeparator.ToString();
        environment["PATH"] = path.Equals(toolsRoot, StringComparison.OrdinalIgnoreCase) ||
                              path.EndsWith(separator + toolsRoot, StringComparison.OrdinalIgnoreCase)
            ? path
            : path + separator + toolsRoot;
    }

    /// <summary>
    ///     <para>
    ///         单个槽位用户目录的定义：环境变量名、相对槽位可写目录的子路径（空串表示槽位根本身）与是否使用
    ///         本次临时根。只供 <see cref="SlotUserDirectories" /> 表使用。
    ///     </para>
    ///     <para>
    ///         One slot user-directory definition: the variable name, the subpath relative to the slot's writable
    ///         directory (an empty string means the slot root itself), and whether the execution's temp root replaces
    ///         the slot root. Used only by the <see cref="SlotUserDirectories" /> table.
    ///     </para>
    /// </summary>
    private readonly record struct SlotUserDirectory(string Name, string Subpath, bool UsesTempRoot = false);
}
