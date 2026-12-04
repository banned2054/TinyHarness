using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         受管 NuGet scratch 容器的路径与 capability SID 规则：容器固定为
///         &lt;sandboxHome&gt;\nuget-scratch，每个生效 <c>NUGET_PACKAGES</c> 规范化路径映射到一个由 SHA-256
///         派生的定长键目录；capability SID 由同一键确定性派生，使 ACL 写入与 spawn token 无需额外元数据即可
///         稳定一致。容器位于沙箱写权限之外，只有宿主创建 key 目录与写入受保护显式 DACL。
///     </para>
///     <para>
///         Path and capability-SID rules for the managed NuGet scratch container: the container is fixed at
///         &lt;sandboxHome&gt;\nuget-scratch, every effective <c>NUGET_PACKAGES</c> normalized path maps to one
///         fixed-length key directory derived by SHA-256, and the capability SID is deterministically derived from
///         the same key so ACL writes and spawn tokens stay consistent without extra metadata. The container sits
///         outside sandbox write permissions; only the host creates key directories and writes their protected
///         explicit DACLs.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         键规范化 = <see cref="Path.GetFullPath" /> 去尾分隔符后统一大写；大小写与尾分隔符差异因此映射到同一
///     key。确定性 SID 不授予访问：token 只由宿主构造，本地进程无法凭 SID 值获得写权限。本类型只做路径与哈希
///     推导，不触达 Win32，因此可在任意平台加载；真实 ACL 操作仍由 Windows 专属的初始化与契约类型完成。
///     </para>
///     <para>
///         别名边界：默认重载仍是纯词法规范化，junction/symlink 与 8.3 短名指向同一缓存目录时会得到不同 key。
///     规划器（<c>WindowsSandboxPolicyPlanner.DeriveInfrastructureRoots</c>）与组合期创建（
///     <see cref="SandboxManagedNuGetScratchInitializer.EnsureForComposition" />）共用
///     <see cref="FinalPathResolutionSeam" /> 作为最终路径解析接缝，使组合期已存在的缓存目录把别名收敛到同一 key，
///     规划得到的 scratch 根与组合期创建的 key 目录因此同源；解析失败、非 Windows 或组合期目录尚未创建时回退纯词法。
///     本类型自身不读取文件系统，平台无关性不变；直接调用默认重载的调用方仍应与规划器使用同一条
///     <c>NUGET_PACKAGES</c> 字符串。
///     </para>
///     <para>
///         Key normalization is <see cref="Path.GetFullPath" /> with the trailing separator removed and the
///         invariant form uppercased, so case and trailing-separator differences map to one key. The deterministic
///         SID grants nothing by itself: only the host builds tokens, so knowing the value confers no write access.
///         This type only derives paths and hashes and touches no Win32 API, so it loads on any platform; the real
///         ACL work stays in the Windows-only initializer and contract types.
///     </para>
///     <para>
///         Alias boundary: the default overload is still purely lexical, so a junction/symlink alias and an 8.3 short
///         name designating one cache directory yield different keys. The planner
///         (<c>WindowsSandboxPolicyPlanner.DeriveInfrastructureRoots</c>) and composition-time creation
///         (<see cref="SandboxManagedNuGetScratchInitializer.EnsureForComposition" />) share
///         <see cref="FinalPathResolutionSeam" /> as the final-path resolution seam, converging aliases of a cache
///         directory that already exists at composition time onto one key so the planned scratch root and the key
///         directory composition creates come from one source; resolution failure, non-Windows platforms, and a
///         directory that does not exist yet fall back to lexical normalization. This type itself never reads the
///         file system, so it stays platform-agnostic; callers using the default overload directly must still feed
///         the same <c>NUGET_PACKAGES</c> string as the planner.
///     </para>
/// </remarks>
internal static class SandboxManagedNuGetScratchLayout
{
    internal const string ContainerDirectoryName = "nuget-scratch";

    /// <summary>
    ///     <para>capability SID 的派生域前缀：与位置键一起哈希，避免与其他确定性 SID 方案混淆。</para>
    ///     <para>
    ///         The derivation-domain prefix hashed together with the location key so this scheme cannot collide
    ///         with other deterministic SID schemes.
    ///     </para>
    /// </summary>
    private const string CapabilitySidPurpose = "tinyharness-managed-nuget-scratch";

    internal const int KeyLength = 64;

    /// <summary>
    ///     <para>
    ///         唯一的最终路径解析接缝：Windows 上解析缓存根（含缺失尾部段）的最终落点，其他平台返回 null 使键派生
    ///         回退纯词法。规划器与组合期创建共用同一属性，禁止两处各自推算导致 scratch 根与创建的 key 目录分叉。
    ///     </para>
    ///     <para>
    ///         The single final-path resolution seam: on Windows it resolves the cache root's final location
    ///         (missing tail segments included) and on every other platform returns null so key derivation falls
    ///         back to lexical normalization. The planner and composition-time creation share this one property so
    ///         the scratch root and the created key directory can never diverge through independent derivation.
    ///     </para>
    /// </summary>
    internal static Func<string, string?>? FinalPathResolutionSeam =>
        OperatingSystem.IsWindows() ? SandboxFinalPathResolver.TryGetFinalPathAllowMissing : null;

    /// <summary>
    ///     <para>返回受管 scratch 容器目录；拒绝相对路径与空白入参。</para>
    ///     <para>Returns the managed scratch container directory; relative paths and blank input are rejected.</para>
    /// </summary>
    internal static string ContainerDirectory(string sandboxHome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        if (!Path.IsPathFullyQualified(sandboxHome))
            throw new ArgumentException($"The sandbox home must be a fully qualified absolute path: '{sandboxHome}'.",
                                        nameof(sandboxHome));

        return Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxHome)), ContainerDirectoryName);
    }

    /// <summary>
    ///     <para>按生效 NuGet 缓存根派生规范化位置键（64 位小写十六进制）。</para>
    ///     <para>Derives the normalized location key (64 lowercase hex characters) from the effective NuGet cache root.</para>
    /// </summary>
    internal static string Key(string nugetCacheRoot) => Key(nugetCacheRoot, resolveFinalPath: null);

    /// <summary>
    ///     <para>
    ///         带最终路径解析接缝的键派生：<paramref name="resolveFinalPath" /> 返回缓存根的最终落点（组合期目录已创建
    ///         时可解析），使 junction/符号链接与 8.3 短名等别名映射到同一 key；返回 null 或未提供时回退纯词法规范化。
    ///         本类型仍不自行读取文件系统，平台无关性不变。
    ///     </para>
    ///     <para>
    ///         Key derivation with a final-path resolution seam: <paramref name="resolveFinalPath" /> returns the cache
    ///         root's final location (resolvable once composition created the directory), so junction, symlink, and
    ///         8.3 short-name aliases map to one key; null or an absent seam falls back to purely lexical
    ///         normalization. The type still never reads the file system itself, so it stays platform-agnostic.
    ///     </para>
    /// </summary>
    internal static string Key(string nugetCacheRoot, Func<string, string?>? resolveFinalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nugetCacheRoot);
        if (!Path.IsPathFullyQualified(nugetCacheRoot))
            throw new ArgumentException(
                $"The NuGet cache root must be a fully qualified absolute path: '{nugetCacheRoot}'.",
                nameof(nugetCacheRoot));

        var normalized = NormalizePath(nugetCacheRoot, resolveFinalPath);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ToUpperInvariant())))
                      .ToLowerInvariant();
    }

    /// <summary>
    ///     <para>规范化缓存根，使进程环境、scratch 键和归属声明使用同一物理路径。</para>
    ///     <para>Normalizes a cache root so process environments, scratch keys, and ownership claims use one physical path.</para>
    /// </summary>
    internal static string NormalizePath(string path, Func<string, string?>? resolveFinalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException($"The cache path must be a fully qualified absolute path: '{path}'.", nameof(path));

        var lexical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var resolved = resolveFinalPath?.Invoke(lexical);
        return string.IsNullOrWhiteSpace(resolved)
            ? lexical
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
    }

    /// <summary>
    ///     <para>规范生效的 scratch 路径，拒绝指向受管容器内其他键或其元数据的绑定。</para>
    ///     <para>Canonicalizes the effective scratch path and rejects bindings to other keys or metadata in the managed container.</para>
    /// </summary>
    internal static string NormalizeScratchBinding(string path, string managedKeyDirectory)
    {
        var container = ContainerDirectoryForKeyDirectory(managedKeyDirectory);
        var keyDirectory = NormalizePath(managedKeyDirectory, resolveFinalPath: null);
        var lexicalScratch = NormalizePath(path, resolveFinalPath: null);
        var resolvedScratch = NormalizePath(lexicalScratch, FinalPathResolutionSeam);
        // 只归一 home，避免把被重解析的容器或键本身当作可信目标。
        var resolvedHome = NormalizePath(Path.GetDirectoryName(container)!, FinalPathResolutionSeam);
        var resolvedContainer = ContainerDirectory(resolvedHome);
        var resolvedKey = Path.Combine(resolvedContainer, Path.GetFileName(keyDirectory));
        var insideContainer = Workspace.IsInside(container, lexicalScratch);
        if ((insideContainer && !Workspace.IsInside(keyDirectory, lexicalScratch)) ||
            ((insideContainer || Workspace.IsInside(resolvedContainer, resolvedScratch)) &&
             !Workspace.IsInside(resolvedKey, resolvedScratch)))
            throw new InvalidOperationException(
                $"The effective NUGET_SCRATCH '{path}' overlaps managed NuGet scratch outside the selected key " +
                $"directory '{keyDirectory}'. Use the selected key or a path outside the managed container.");

        return resolvedScratch;
    }

    /// <summary>
    ///     <para>返回某个缓存根对应的 key 目录绝对路径；<paramref name="resolveFinalPath" /> 见 <see cref="Key" /> 的可选重载。</para>
    ///     <para>
    ///         Returns the absolute key-directory path for one cache root; <paramref name="resolveFinalPath" /> matches
    ///         the optional <see cref="Key" /> overload.
    ///     </para>
    /// </summary>
    internal static string KeyDirectory(
        string sandboxHome, string nugetCacheRoot, Func<string, string?>? resolveFinalPath = null) =>
        Path.Combine(ContainerDirectory(sandboxHome), Key(nugetCacheRoot, resolveFinalPath));

    /// <summary>
    ///     <para>
    ///         从 key 目录反推其父容器：key 目录必须是 <c>nuget-scratch</c> 下的直接 64 位十六进制子目录，
    ///         其余形态拒绝。供组件可信位置与 ACL 准备范围在只有 key 路径时求容器，避免手抄目录名。
    ///     </para>
    ///     <para>
    ///         Derives the parent container from a key directory: the path must be a direct 64-character hex child
    ///         of <c>nuget-scratch</c> and every other shape is refused. Callers that only hold the key path use
    ///         this to obtain the container without duplicating the directory name.
    ///     </para>
    /// </summary>
    internal static string ContainerDirectoryForKeyDirectory(string keyDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyDirectory);
        if (!Path.IsPathFullyQualified(keyDirectory))
            throw new ArgumentException(
                $"The managed NuGet scratch key directory must be a fully qualified absolute path: '{keyDirectory}'.",
                nameof(keyDirectory));

        var full      = Path.TrimEndingDirectorySeparator(Path.GetFullPath(keyDirectory));
        var container = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(container)                                  ||
            !TryCanonicalKey(Path.GetFileName(full), out _)                  ||
            !string.Equals(Path.GetFileName(container), ContainerDirectoryName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "The managed NuGet scratch key directory must be a direct key child of " +
                $"'{ContainerDirectoryName}': '{keyDirectory}'.", nameof(keyDirectory));

        return container;
    }



    /// <summary>
    ///     <para>判断名称是否为规范 key（64 位小写十六进制）；大小写变体由 <see cref="TryCanonicalKey" /> 规范化后判重。</para>
    ///     <para>
    ///         Whether a name is a canonical key (64 lowercase hex characters); case variants are canonicalized by
    ///         <see cref="TryCanonicalKey" /> before de-duplication.
    ///     </para>
    /// </summary>
    internal static bool IsKey(string? name) =>
        name is not null && TryCanonicalKey(name, out var canonical) &&
        string.Equals(name, canonical, StringComparison.Ordinal);

    /// <summary>
    ///     <para>
    ///         把磁盘上的 64 位十六进制目录名统一成小写规范 key；接受大写命名，但只按规范 key 派生 SID 与判重。
    ///     </para>
    ///     <para>
    ///         Canonicalizes an on-disk 64-character hex directory name to lowercase; uppercase names are accepted,
    ///         while SID derivation and de-duplication always use the canonical key.
    ///     </para>
    /// </summary>
    internal static bool TryCanonicalKey(string? name, out string key)
    {
        key = string.Empty;
        if (name is not { Length: KeyLength } ||
            !name.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
            return false;

        key = name.ToLowerInvariant();
        return true;
    }

    /// <summary>
    ///     <para>按规范 key 确定性派生 scratch capability SID（S-1-5-21-{a}-{b}-{c}-{d}）。</para>
    ///     <para>
    ///         Deterministically derives the scratch capability SID (S-1-5-21-{a}-{b}-{c}-{d}) from the canonical key.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static SecurityIdentifier CapabilitySid(string key)
    {
        if (!TryCanonicalKey(key, out var canonical))
            throw new ArgumentException($"A managed NuGet scratch key must be {KeyLength} hex characters: '{key}'.",
                                        nameof(key));

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(CapabilitySidPurpose + ":" + canonical));
        return new SecurityIdentifier(
            $"S-1-5-21-{BitConverter.ToUInt32(digest, 0)}-{BitConverter.ToUInt32(digest, 4)}-" +
            $"{BitConverter.ToUInt32(digest, 8)}-{BitConverter.ToUInt32(digest, 12)}");
    }

    /// <summary>
    ///     <para>
    ///         从 key 目录解析规范 key 与确定性 capability SID；磁盘名可为大小写任意十六进制，但必须是容器下的直接
    ///         key 子目录，其余形态拒绝。
    ///     </para>
    ///     <para>
    ///         Parses the canonical key and its deterministic capability SID from a key directory; the on-disk name
    ///         may use any hex casing, but it must be a direct key child of the container and every other shape is
    ///         refused.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static (string Key, SecurityIdentifier CapabilitySid) RequireKeyDirectory(string keyDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyDirectory);
        if (!Path.IsPathFullyQualified(keyDirectory))
            throw new ArgumentException(
                $"The managed NuGet scratch key directory must be a fully qualified absolute path: '{keyDirectory}'.",
                nameof(keyDirectory));

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(keyDirectory));
        if (!TryCanonicalKey(Path.GetFileName(full), out var key) ||
            !string.Equals(Path.GetFileName(Path.GetDirectoryName(full)), ContainerDirectoryName,
                           StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "The managed NuGet scratch key directory must be a direct key child of " +
                $"'{ContainerDirectoryName}': '{keyDirectory}'.", nameof(keyDirectory));

        return (key, CapabilitySid(key));
    }
}

/// <summary>
///     <para>
///         宿主级 scratch 归属声明：每个生效 <c>NUGET_PACKAGES</c> 规范化键对应
///         <c>%LOCALAPPDATA%\tinyharness\managed-nuget-scratch\coordination\&lt;cacheKey&gt;.owner</c>，内容为首次声明该
///         缓存的 sandbox home 规范路径。同一物理缓存必须共用同一受管 scratch，而 scratch 目录按 home 隔离，
///         因此第二个 home 声明同一缓存时显式拒绝，而不是让 NuGet 跨进程锁分裂到两个目录。
///     </para>
///     <para>
///         Host-level scratch ownership declarations: each effective normalized <c>NUGET_PACKAGES</c> key maps to
///         <c>%LOCALAPPDATA%\tinyharness\managed-nuget-scratch\coordination\&lt;cacheKey&gt;.owner</c>, whose content
///         is the canonical sandbox-home path that first claimed the cache. One physical cache must share one
///         managed scratch while the scratch directory is per-home, so a second home claiming the same cache is
///         refused explicitly instead of letting NuGet's cross-process locks split across two directories.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         以 <see cref="FileShare.None" /> 独占协调锁文件；不同进程的声明与日志读取按有界等待串行化。
///         内容大小写不敏感、去尾分隔符比较；
///         空白/不可读/超长内容一律拒绝（不猜测归属）。协调目录固定在当前用户 LocalApplicationData 下的同一位置，
///         无法确定时直接失败，不回退 TEMP 或按当前目录猜测；唯一重定向入口是仅供测试的进程内接缝
///         <see cref="DirectoryOverrideForTests" />，生产路径没有环境变量开关，使同一宿主用户的 CLI 与 Desktop
///         必须指向同一目录。
///     </para>
///     <para>
///         The coordination lock file is held with <see cref="FileShare.None" />. Claims and journal inspection
///         serialize across processes with a bounded wait. Content is compared case-insensitively
///         with trailing separators trimmed; blank, unreadable, or over-long content is refused rather than guessed.
///         The coordination directory is fixed under the current user's LocalApplicationData; when it cannot be
///         determined the call fails instead of falling back to TEMP or guessing from the current directory. The
///         only redirect is the test-only in-process seam <see cref="DirectoryOverrideForTests" />; production has
///         no environment-variable switch, so the CLI and Desktop of one host user always share one directory.
///     </para>
///     <para>
///         多声明提交先原子落协调锁同目录的提交日志，再逐项以临时文件覆盖移动提交并推进度，全部完成后把日志
///         原子改为完成状态。中断后任一后续调用都可在同一锁内验证并恢复日志；与待恢复目标重叠且字段冲突的
///         调用在任何写入前拒绝。日志损坏或原／期望内容无法证明时 fail-closed。
///     </para>
///     <para>
///         Multi-declaration commits first persist a journal beside the coordination lock, then commit each item
///         with an overwrite move and advance progress, and finally flip the journal to completed atomically. An
///         later caller can validate and recover the journal under the same lock; an overlapping request with
///         conflicting fields is rejected before writes. A damaged journal or unprovable original/expected content
///         fails closed.
///     </para>
///     <para>
///         已知边界：声明不设过期或轮换（同一缓存第一次声明后长期有效）；协调目录按 Windows 用户作用域定位，
///         不覆盖跨用户共享同一缓存或漫游配置场景，两者都不在本类的当前契约内。
///     </para>
///     <para>
///         Known boundaries: declarations never expire or rotate (the first claim of a cache stays in force), and the
///         directory is scoped to one Windows user under LocalApplicationData, so sharing one cache across user
///         profiles or roaming configurations is outside this type's current contract.
///     </para>
/// </remarks>
internal static class SandboxManagedNuGetScratchOwnership
{
    private const int    MaximumOwnerBytes     = 32 * 1024;
    private const int    OwnerReadAttempts     = 3;
    private const int    ClaimRetryDelayMs     = 50;
    private const string OwnerFileExtension    = ".owner";
    private const string PackageOwnerMagic     = "THSCRATCHOWNER1";
    private const string HttpOwnerMagic        = "THHTTPCACHEOWNER1";
    private const string CoordinationLockName  = ".ownership.lock";
    private const string CommitJournalName     = ".ownership.commit.journal";

    private static readonly Lock     Gate                    = new();
    private static readonly TimeSpan CoordinationLockTimeout = TimeSpan.FromSeconds(10);

    private static string?        _directoryOverrideForTests;
    private static Func<string?>? _localApplicationDataOverrideForTests;
    private static Action<string>? _commitFaultForTests;

    /// <summary>
    ///     <para>
    ///         测试接缝：把归属声明目录指向测试临时目录；null 恢复默认 LocalApplicationData 路径。只影响声明文件位置，
    ///         不改变内容、锁语义或缓存键派生。这是唯一的重定向入口，生产路径没有环境变量开关。
    ///     </para>
    ///     <para>
    ///         Test seam: points the ownership directory at a test temporary directory; null restores the default
    ///         LocalApplicationData path. Only the declaration file location changes — content, locking semantics,
    ///         and cache-key derivation stay identical. This is the only redirect; production has no environment
    ///         switch.
    ///     </para>
    /// </summary>
    internal static string? DirectoryOverrideForTests
    {
        get => _directoryOverrideForTests;
        set
        {
            lock (Gate) _directoryOverrideForTests = value;
        }
    }

    /// <summary>
    ///     <para>
    ///         测试接缝：替换 LocalApplicationData 的解析结果，供注入空值或相对路径以验证 fail-closed；null 时使用
    ///         真实 <see cref="Environment.GetFolderPath(Environment.SpecialFolder, Environment.SpecialFolderOption)" />
    ///         结果。只返回基目录，不创建目录。
    ///     </para>
    ///     <para>
    ///         Test seam replacing the LocalApplicationData resolution so tests can inject a blank value or a relative
    ///         path and verify the fail-closed behavior; null uses the real
    ///         <see cref="Environment.GetFolderPath(Environment.SpecialFolder, Environment.SpecialFolderOption)" />
    ///         result. It only returns the base directory and never creates one.
    ///     </para>
    /// </summary>
    internal static Func<string?>? LocalApplicationDataOverrideForTests
    {
        get => _localApplicationDataOverrideForTests;
        set
        {
            lock (Gate) _localApplicationDataOverrideForTests = value;
        }
    }

    /// <summary>
    ///     <para>清除两个测试接缝并回退到用户 LocalApplicationData 下的固定目录。</para>
    ///     <para>Clears both test seams and falls back to the fixed per-user LocalApplicationData directory.</para>
    /// </summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _directoryOverrideForTests             = null;
            _localApplicationDataOverrideForTests = null;
            _commitFaultForTests                   = null;
        }
    }

    /// <summary>
    ///     <para>
    ///         测试接缝：在某一项声明进入提交阶段后注入中断，参数为刚提交的声明路径；null 关闭注入。异常原样上抛，
    ///         协调锁由 finally 释放，日志保持 prepared 状态供合法重试恢复。
    ///     </para>
    ///     <para>
    ///         Test seam: injects an interruption after one declaration enters the commit phase, passing the just
    ///         committed declaration path; null disables injection. Exceptions propagate unchanged, the coordination
    ///         lock is released by finally, and the journal stays prepared for a legal retry.
    ///     </para>
    /// </summary>
    internal static Action<string>? CommitFaultForTests
    {
        get => _commitFaultForTests;
        set
        {
            lock (Gate) _commitFaultForTests = value;
        }
    }

    /// <summary>
    ///     <para>返回提交日志的绝对路径，供隔离测试检查或注入损坏内容。</para>
    ///     <para>Returns the absolute commit-journal path so isolated tests can inspect or damage it.</para>
    /// </summary>
    internal static string ResolveCommitJournalPath() => Path.Combine(ResolveDirectory(), CommitJournalName);

    /// <summary>
    ///     <para>读取日志状态供测试断言；日志不存在、不可读或损坏时返回 null。</para>
    ///     <para>Reads the journal state for test assertions; returns null when missing, unreadable, or damaged.</para>
    /// </summary>
    internal static SandboxManagedNuGetScratchCommitState? ReadCommitStateForTests()
    {
        var path = ResolveCommitJournalPath();
        if (!File.Exists(path)) return null;
        try
        {
            return SandboxManagedNuGetScratchCommitJournal.TryParse(
                File.ReadAllText(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false,
                                                        throwOnInvalidBytes: true)))?.State;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>在既有协调锁内验证 Prepared 日志并返回期望的 owner 内容；读取不创建文件或推进恢复。</para>
    ///     <para>Validates a Prepared journal under the existing coordination lock and projects expected owner
    ///     contents. Inspection neither creates files nor advances recovery.</para>
    /// </summary>
    internal static async Task<(IReadOnlyDictionary<string, byte[]> Declarations, string? Problem)>
        InspectPendingOwnershipCommitAsync(CancellationToken cancellationToken, TimeSpan? coordinationTimeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var projected = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        string directory;
        try
        {
            directory = ResolveDirectory();
        }
        catch (InvalidOperationException ex)
        {
            return (projected, ex.Message);
        }

        if (!TryGetPathAttributes(directory, out var directoryAttributes, out var directoryProblem))
            return (projected, directoryProblem);
        if ((directoryAttributes & FileAttributes.Directory) == 0 ||
            (directoryAttributes & FileAttributes.ReparsePoint) != 0)
            return (projected, $"ownership coordination path '{directory}' is not a regular directory");

        var journalPath = Path.Combine(directory, CommitJournalName);
        var lockPath    = Path.Combine(directory, CoordinationLockName);
        if (!TryGetPathAttributes(lockPath, out var lockAttributes, out var lockProblem))
        {
            if (lockProblem is not null) return (projected, lockProblem);
            var journalExists = TryGetPathAttributes(journalPath, out _, out var journalProblem);
            return (projected, journalExists
                ? $"the ownership commit journal '{journalPath}' exists without its coordination lock"
                : journalProblem);
        }
        if ((lockAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return (projected, $"coordination lock '{lockPath}' is not a regular file");

        var (coordinationLock, acquireProblem) = await AcquireCoordinationLockAsync(
            lockPath, writable: false, coordinationTimeout ?? CoordinationLockTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (coordinationLock is null)
            return (projected, acquireProblem);

        using (coordinationLock)
        {
            var problems = new List<ClaimProblem>();
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            var journal = await ReadCommitJournalAsync(journalPath, problems, utf8, directory, useAsync: true,
                                                       cancellationToken).ConfigureAwait(false);
            if (journal is not { State: SandboxManagedNuGetScratchCommitState.Prepared })
                return (projected, problems.FirstOrDefault()?.Problem);

            var targetProblem = await InspectJournalTargetsAsync(journal, useAsync: true, cancellationToken)
                                     .ConfigureAwait(false);
            if (targetProblem is not null) return (projected, targetProblem);
            foreach (var item in journal.Items) projected.Add(item.Path, item.ExpectedBytes);
            return (projected, null);
        }
    }

    /// <summary>
    ///     <para>
    ///         返回宿主级归属声明目录（%LOCALAPPDATA%\tinyharness\managed-nuget-scratch\coordination）。优先级：
    ///         进程内测试接缝 → 当前用户 LocalApplicationData（不校验目录存在）。LocalApplicationData 无法确定为
    ///         绝对路径时抛出 <see cref="InvalidOperationException" />，不回退 TEMP、也不按当前目录猜测，使同一宿主
    ///         用户的 CLI 与 Desktop 始终落在同一协调目录。
    ///     </para>
    ///     <para>
    ///         Returns the host-level ownership directory
    ///         (%LOCALAPPDATA%\tinyharness\managed-nuget-scratch\coordination). Precedence: the in-process test seam,
    ///         then the current user's LocalApplicationData (existence is not verified). A LocalApplicationData that
    ///         is not a determinable absolute path throws <see cref="InvalidOperationException" /> instead of falling
    ///         back to TEMP or guessing from the current directory, so the CLI and Desktop of one host user always
    ///         share one coordination directory.
    ///     </para>
    /// </summary>
    internal static string ResolveDirectory()
    {
        string?        overridden;
        Func<string?>? localAppDataOverride;
        lock (Gate)
        {
            overridden           = _directoryOverrideForTests;
            localAppDataOverride = _localApplicationDataOverrideForTests;
        }

        if (!string.IsNullOrWhiteSpace(overridden))
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(overridden));

        var baseDirectory = localAppDataOverride is null
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                                        Environment.SpecialFolderOption.DoNotVerify)
            : localAppDataOverride();
        if (string.IsNullOrWhiteSpace(baseDirectory) || !Path.IsPathFullyQualified(baseDirectory))
            throw new InvalidOperationException(
                "Cannot determine the current user's LocalApplicationData directory, so the managed NuGet scratch " +
                "coordination directory is unknown; refusing to guess it instead of falling back to TEMP or the " +
                "current directory. The production coordination directory must be one location shared by the CLI " +
                "and Desktop of the same host user, otherwise two homes can each claim the same NuGet cache.");

        return Path.Combine(baseDirectory, "tinyharness", "managed-nuget-scratch", "coordination");
    }

    /// <summary>
    ///     <para>返回某个缓存键对应的归属声明文件路径。</para>
    ///     <para>Returns the ownership-declaration path for one cache key.</para>
    /// </summary>
    internal static string ResolveOwnerPath(string cacheKey, string? directory = null)
    {
        if (!SandboxManagedNuGetScratchLayout.IsKey(cacheKey))
            throw new ArgumentException(
                $"A managed NuGet scratch cache key must be {SandboxManagedNuGetScratchLayout.KeyLength} lowercase " +
                $"hex characters: '{cacheKey}'.", nameof(cacheKey));
        return Path.Combine(directory ?? ResolveDirectory(), cacheKey + OwnerFileExtension);
    }

    /// <summary>
    ///     <para>
    ///         声明当前 sandbox home 对某个缓存键的归属：已有声明且与当前 home（规范化、大小写不敏感、去尾分隔符）
    ///         不同则抛出带原因的 <see cref="SandboxManagedNuGetScratchException" />；空白或损坏内容同样拒绝。相同
    ///         home 或首次声明成功返回 null。声明以 <see cref="FileShare.None" /> 打开并在有界重试内持有到写入完成。
    ///     </para>
    ///     <para>
    ///         Claims one cache key for the current sandbox home: an existing declaration naming a different home
    ///         (canonical, case-insensitive, trailing separators trimmed) throws a
    ///         <see cref="SandboxManagedNuGetScratchException" /> with the reason; blank or corrupted content is
    ///         refused the same way. The same home or a first claim returns null. The declaration is opened with
    ///         <see cref="FileShare.None" /> and held across the write within bounded retries.
    ///     </para>
    /// </summary>
    /// <summary>
    ///     <para>
    ///         声明当前 sandbox home 对某个缓存键的归属，写入旧的单路径格式，使后续组合可按确定性 scratch 承接。
    ///         单独声明用于 provisioning 刷新与既有测试调用；组合期改用
    ///         <see cref="ClaimCompositionBindings" /> 以原子提交包缓存与 HTTP 缓存绑定。
    ///     </para>
    ///     <para>
    ///         Claims one cache key for the current sandbox home in the legacy single-path format, so later
    ///         composition can adopt it through the deterministic scratch rule. Used by provisioning refresh and
    ///         existing callers; composition uses <see cref="ClaimCompositionBindings" /> for an atomic package+HTTP
    ///         commit.
    ///     </para>
    /// </summary>
    internal static void Claim(
        string cacheKey, string sandboxHome, Action<Action>? prepare = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        if (!Path.IsPathFullyQualified(sandboxHome))
            throw new ArgumentException(
                $"The sandbox home must be a fully qualified absolute path: '{sandboxHome}'.", nameof(sandboxHome));

        var ownerPath = ResolveOwnerPath(cacheKey);
        var normalizedHome = NormalizeHome(sandboxHome);

        var problem = TryClaimSingle(ownerPath, PackageOwnerMagic,
                                     [new("home", normalizedHome)],
                                     legacyValue: normalizedHome, legacyKey: "home", cacheKey: null,
                                     writeLegacy: true, prepare: prepare, cancellationToken: cancellationToken);
        // Claim 保持写入旧的单路径格式，使后续组合可按确定性 scratch 承接历史声明。
        if (problem is not null) throw new SandboxManagedNuGetScratchException(ownerPath, [problem]);
    }

    /// <summary>
    ///     <para>把共享 HTTP 缓存绑定到唯一的有效 NUGET_SCRATCH 目录。</para>
    ///     <para>Binds a shared HTTP cache to one effective NUGET_SCRATCH directory.</para>
    /// </summary>
    internal static void ClaimHttpCache(string httpCacheRoot, string scratchDirectory)
    {
        if (string.IsNullOrWhiteSpace(httpCacheRoot) || !Path.IsPathFullyQualified(httpCacheRoot))
            throw new InvalidOperationException(
                $"The effective NUGET_HTTP_CACHE_PATH must be a fully qualified absolute path: '{httpCacheRoot}'.");
        if (string.IsNullOrWhiteSpace(scratchDirectory) || !Path.IsPathFullyQualified(scratchDirectory))
            throw new InvalidOperationException(
                "A shared NUGET_HTTP_CACHE_PATH requires an effective fully qualified absolute " +
                "NUGET_SCRATCH path; refusing to fall back to a slot TEMP directory.");

        var normalizedScratch = NormalizeEffectivePath(scratchDirectory);
        var ownerPath = ResolveHttpOwnerPath(httpCacheRoot);

        var problem = TryClaimSingle(ownerPath, HttpOwnerMagic,
                                     [new("http", NormalizeEffectivePath(httpCacheRoot)), new("scratch", normalizedScratch)],
                                     legacyValue: normalizedScratch, legacyKey: "scratch", cacheKey: null);
        if (problem is not null) throw new SandboxManagedNuGetScratchException(ownerPath, [problem]);
    }

    /// <summary>
    ///     <para>
    ///         组合期原子绑定：把同一物理 NUGET_PACKAGES、home 与最终传给 runner 的 NUGET_SCRATCH 绑定在同一声明中；
    ///         同时把生效 HTTP 缓存（显式 NUGET_HTTP_CACHE_PATH 或共享 LOCALAPPDATA 下的 NuGet\v3-cache）绑定到唯一
    ///         scratch。所有声明在单一跨进程协调锁内一次性校验，任一冲突则全部不写入；提交经日志逐项原子推进，
    ///         中断后合法重试可补齐，已有有效声明保留。
    ///     </para>
    ///     <para>
    ///         Composition-time atomic binding: one declaration binds the physical NUGET_PACKAGES, home, and the
    ///         effective NUGET_SCRATCH passed to the runner; the effective HTTP cache (explicit
    ///         NUGET_HTTP_CACHE_PATH or NuGet\v3-cache under a shared LOCALAPPDATA) is bound to one scratch. All
    ///         declarations are validated under one cross-process coordination lock; any conflict commits nothing,
    ///         commits advance item by item through a journal that a legal retry can resume, and valid declarations
    ///         are preserved.
    ///     </para>
    /// </summary>
    internal static void ClaimCompositionBindings(
        string  cacheKey, string sandboxHome, string nugetPackagesRoot, string effectiveScratchRoot,
        string? effectiveHttpCacheRoot, Action<Action>? prepare = null, CancellationToken cancellationToken = default)
    {
        var (package, http) = BuildCompositionDeclarations(cacheKey, sandboxHome, nugetPackagesRoot,
                                                           effectiveScratchRoot, effectiveHttpCacheRoot);
        var problems = ClaimAtomic(http is null ? [package] : [package, http], prepare, cancellationToken);
        if (problems.Count > 0)
            throw new SandboxManagedNuGetScratchException(problems[0].Path, problems.Select(p => p.Problem).ToArray());
    }

    /// <summary>
    ///     <para>按包缓存、HTTP 缓存的固定顺序预留跨 home 绑定，复用提权租约的退出证明和崩溃恢复。</para>
    ///     <para>Reserves cross-home bindings in package/HTTP order using provisioning lease exit and recovery rules.</para>
    /// </summary>
    internal static async Task<ISandboxDenyReadRefreshGateHandle> AcquireBindingGatesAsync(
        string cacheKey, string? effectiveHttpCacheRoot, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!SandboxManagedNuGetScratchLayout.IsKey(cacheKey))
            throw new ArgumentException("A canonical package cache key is required.", nameof(cacheKey));

        var directory = ResolveDirectory();
        var gate = new GlobalDenyReadRefreshGate(Path.Combine(directory, "cache-provision-leases"));
        var keys = effectiveHttpCacheRoot is null
            ? new[] { cacheKey }
            : new[] { cacheKey, "http-" + SandboxManagedNuGetScratchLayout.Key(effectiveHttpCacheRoot) };
        var held = new List<ISandboxDenyReadRefreshGateHandle>(keys.Length);
        try
        {
            foreach (var key in keys)
            {
                var path = Path.Combine(directory, "cache-bindings", key);
                var handle = await gate.TryAcquireForProvisioningAsync(path, timeout, cancellationToken)
                                       .ConfigureAwait(false);
                if (handle is null)
                    throw new InvalidOperationException(
                        $"Timed out waiting for the managed NuGet cache reservation '{key}'; no elevation was attempted.");
                held.Add(handle);
            }

            return new BindingGateHandle(held);
        }
        catch
        {
            foreach (var handle in held) handle.Dispose();
            throw;
        }
    }

    private sealed class BindingGateHandle(IReadOnlyList<ISandboxDenyReadRefreshGateHandle> handles)
        : ISandboxDenyReadRefreshGateHandle
    {
        public void BeginProvisioning(string? setupExecutablePath = null)
        {
            foreach (var handle in handles) handle.BeginProvisioning(setupExecutablePath);
        }

        public void BeginExternalWriter(SandboxElevatedProcessIdentity writerProcess, string? setupExecutablePath = null)
        {
            foreach (var handle in handles) handle.BeginExternalWriter(writerProcess, setupExecutablePath);
        }

        public void PersistUntilProcessExits(
            SandboxElevatedProcessIdentity? writerProcess, Task<bool> confirmation, string? setupExecutablePath = null)
        {
            foreach (var handle in handles)
                handle.PersistUntilProcessExits(writerProcess, confirmation, setupExecutablePath);
        }

        public void ReleaseWhenConfirmed(Task<bool> confirmation)
        {
            foreach (var handle in handles) handle.ReleaseWhenConfirmed(confirmation);
        }

        public void Dispose()
        {
            foreach (var handle in handles) handle.Dispose();
        }
    }

    /// <summary>
    ///     <para>按提交时的规则只读检查包缓存和 HTTP 缓存声明，待提交的声明使用日志中的投影。</para>
    ///     <para>Inspects package and HTTP cache declarations with the commit rules, using journal projections for pending declarations.</para>
    /// </summary>
    internal static async Task<(OwnerInspection Package, OwnerInspection? Http)> InspectCompositionBindingsAsync(
        string cacheKey, string sandboxHome, string nugetPackagesRoot, string effectiveScratchRoot,
        string? effectiveHttpCacheRoot, IReadOnlyDictionary<string, byte[]> pendingDeclarations,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (package, http) = BuildCompositionDeclarations(cacheKey, sandboxHome, nugetPackagesRoot,
                                                           effectiveScratchRoot, effectiveHttpCacheRoot);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        return (await InspectOwnerAsync(package).ConfigureAwait(false),
                http is null ? null : await InspectOwnerAsync(http).ConfigureAwait(false));

        async ValueTask<OwnerInspection> InspectOwnerAsync(OwnerDeclaration declaration)
        {
            var pending = pendingDeclarations.TryGetValue(declaration.Path, out var projected);
            var (bytes, problem) = pending
                ? (projected, null)
                : await ReadOwnerFileAsync(declaration.Path, useAsync: true, cancellationToken).ConfigureAwait(false);
            return new OwnerInspection(declaration.Path, bytes is not null, pending,
                                       problem ?? ValidateOwner(bytes, declaration, utf8));
        }
    }

    internal sealed record OwnerInspection(string Path, bool Exists, bool Pending, string? Problem);

    private static (OwnerDeclaration Package, OwnerDeclaration? Http) BuildCompositionDeclarations(
        string cacheKey, string sandboxHome, string nugetPackagesRoot, string effectiveScratchRoot,
        string? effectiveHttpCacheRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        if (!Path.IsPathFullyQualified(sandboxHome))
            throw new ArgumentException(
                $"The sandbox home must be a fully qualified absolute path: '{sandboxHome}'.", nameof(sandboxHome));
        if (!Path.IsPathFullyQualified(nugetPackagesRoot))
            throw new ArgumentException(
                $"The physical NUGET_PACKAGES root must be a fully qualified absolute path: '{nugetPackagesRoot}'.",
                nameof(nugetPackagesRoot));

        var normalizedHome    = NormalizeHome(sandboxHome);
        var normalizedPackages = NormalizeEffectivePath(nugetPackagesRoot);
        var packagePath       = ResolveOwnerPath(cacheKey);
        var managedKey = Path.Combine(SandboxManagedNuGetScratchLayout.ContainerDirectory(sandboxHome), cacheKey);
        var normalizedScratch = SandboxManagedNuGetScratchLayout.NormalizeScratchBinding(effectiveScratchRoot, managedKey);

        var package = new OwnerDeclaration(packagePath, PackageOwnerMagic,
                                           [new("home", normalizedHome), new("packages", normalizedPackages), new("scratch", normalizedScratch)],
                                           LegacyValue: normalizedHome, LegacyKey: "home", CacheKey: cacheKey);
        if (string.IsNullOrWhiteSpace(effectiveHttpCacheRoot)) return (package, null);

        var httpPath = ResolveHttpOwnerPath(effectiveHttpCacheRoot);
        var http = new OwnerDeclaration(httpPath, HttpOwnerMagic,
                                        [new("http", NormalizeEffectivePath(effectiveHttpCacheRoot)), new("scratch", normalizedScratch)],
                                        LegacyValue: normalizedScratch, LegacyKey: "scratch", CacheKey: null);
        return (package, http);
    }

    private static string ResolveHttpOwnerPath(string httpCacheRoot)
    {
        var key = SandboxManagedNuGetScratchLayout.Key(NormalizeEffectivePath(httpCacheRoot));
        return Path.Combine(ResolveDirectory(), "http-" + key + OwnerFileExtension);
    }

    private static string NormalizeEffectivePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException(
                $"An ownership binding path must be a fully qualified absolute path: '{path}'.");
        return SandboxManagedNuGetScratchLayout.NormalizePath(
            path, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam);
    }

    private sealed record OwnerField(string Key, string Value);

    private sealed record OwnerDeclaration(
        string Path, string Magic, IReadOnlyList<OwnerField> Fields, string LegacyValue, string LegacyKey,
        string? CacheKey, bool WriteLegacy = false);

    private sealed record ClaimProblem(string Path, string Problem);

    private enum JournalOwnerKind { Packages, HttpCache }

    /// <summary>
    ///     <para>由日志期望字节解析出的 owner 绑定，路径均已验证为绝对路径。</para>
    ///     <para>An owner binding parsed from journal expected bytes, with every path verified as absolute.</para>
    /// </summary>
    private sealed record JournalOwnerBinding(
        JournalOwnerKind Kind,
        string Key,
        string? Home,
        string? PackagesPath,
        string? ScratchPath,
        string? HttpCachePath,
        bool IsLegacy);

    /// <summary>
    ///     <para>验证日志的全部目标路径、声明形状、代际转换与跨项 scratch 绑定。</para>
    ///     <para>Validates all journal target paths, declaration shapes, transitions, and cross-item scratch bindings.</para>
    /// </summary>
    private static bool TryValidateCommitJournal(
        SandboxManagedNuGetScratchCommitJournal journal,
        string directory,
        out string problem)
    {
        var bindings = new List<JournalOwnerBinding>(journal.Items.Count);
        problem  = string.Empty;
        var canonicalDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var seenKinds = new HashSet<JournalOwnerKind>();

        foreach (var item in journal.Items)
        {
            if (!TryReadJournalTarget(item.Path, canonicalDirectory, out var kind, out var key))
            {
                problem = $"the ownership commit journal target '{item.Path}' is not a canonical owner file directly " +
                          "inside the coordination directory";
                return false;
            }
            if (!seenKinds.Add(kind))
            {
                problem = $"the ownership commit journal contains more than one {kind} owner target";
                return false;
            }
            if (item.ExpectedBytes.Length is 0 or > MaximumOwnerBytes ||
                !TryParseJournalBinding(item.ExpectedBytes, kind, key, out var expected))
            {
                problem = $"the expected owner record for '{item.Path}' is malformed or inconsistent with its filename";
                return false;
            }
            if (item.OriginalBytes.Length > MaximumOwnerBytes)
            {
                problem = $"the original owner record for '{item.Path}' exceeds the declaration size limit";
                return false;
            }
            if (item.OriginalBytes.Length > 0)
            {
                if (!TryParseJournalBinding(item.OriginalBytes, kind, key, out var original) ||
                    !CanTransitionJournalBinding(original, expected))
                {
                    problem = $"the original and expected owner records for '{item.Path}' do not prove one binding";
                    return false;
                }
            }

            bindings.Add(expected);
        }

        var package = bindings.FirstOrDefault(binding => binding.Kind == JournalOwnerKind.Packages);
        var http    = bindings.FirstOrDefault(binding => binding.Kind == JournalOwnerKind.HttpCache);
        if (package is not null && http is not null)
        {
            var packageScratch = package.ScratchPath ?? Path.Combine(
                SandboxManagedNuGetScratchLayout.ContainerDirectory(package.Home!), package.Key);
            if (!PathsEqual(packageScratch, http.ScratchPath!))
            {
                problem = "the package and HTTP owner records in the commit journal project different NUGET_SCRATCH paths";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     <para>仅接受协调目录下以缓存键命名的包缓存或 HTTP 缓存 owner 文件。</para>
    ///     <para>Accepts only package-cache or HTTP-cache owner files named by their cache key directly under the coordination directory.</para>
    /// </summary>
    private static bool TryReadJournalTarget(
        string path,
        string directory,
        out JournalOwnerKind kind,
        out string key)
    {
        kind = default;
        key  = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var fullDirectory = Path.GetDirectoryName(fullPath);
        if (fullDirectory is null || !string.Equals(fullDirectory, directory, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(fullPath, path, StringComparison.OrdinalIgnoreCase))
            return false;

        var fileName = Path.GetFileName(fullPath);
        if (fileName.EndsWith(OwnerFileExtension, StringComparison.Ordinal))
        {
            var stem = fileName[..^OwnerFileExtension.Length];
            if (SandboxManagedNuGetScratchLayout.IsKey(stem))
            {
                kind = JournalOwnerKind.Packages;
                key  = stem;
                return true;
            }

            const string httpPrefix = "http-";
            if (stem.StartsWith(httpPrefix, StringComparison.Ordinal) &&
                SandboxManagedNuGetScratchLayout.IsKey(stem[httpPrefix.Length..]))
            {
                kind = JournalOwnerKind.HttpCache;
                key  = stem[httpPrefix.Length..];
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     <para>严格解析结构化或历史单路径 owner 内容，并核对文件名对应的缓存键。</para>
    ///     <para>Strictly parses structured or legacy single-path owner content and verifies the cache key encoded by the filename.</para>
    /// </summary>
    private static bool TryParseJournalBinding(
        byte[] bytes,
        JournalOwnerKind kind,
        string key,
        out JournalOwnerBinding binding)
    {
        binding = null!;
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                  .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (text.Contains('\0')) return false;
        if (text.Contains('\r'))
        {
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (text.Contains('\r')) return false;
        }

        var lines = text.Split('\n');
        if (lines.Length > 1 && lines[^1].Length == 0) lines = lines[..^1];
        if (lines.Any(string.IsNullOrEmpty)) return false;

        var magic = kind == JournalOwnerKind.Packages
            ? PackageOwnerMagic
            : HttpOwnerMagic;
        var structured = lines.Length > 1 && string.Equals(lines[0], magic, StringComparison.Ordinal);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (structured)
        {
            for (var index = 1; index < lines.Length; index++)
            {
                var separator = lines[index].IndexOf('=');
                if (separator <= 0 || !fields.TryAdd(lines[index][..separator], lines[index][(separator + 1)..]))
                    return false;
            }
        }
        else if (lines.Length == 1)
        {
            if (!TryNormalizeJournalPath(lines[0], out var legacyPath)) return false;
            binding = kind == JournalOwnerKind.Packages
                ? new JournalOwnerBinding(kind, key, legacyPath, null, null, null, IsLegacy: true)
                : new JournalOwnerBinding(kind, key, null, null, legacyPath, null, IsLegacy: true);
            return true;
        }
        else
        {
            return false;
        }

        if (kind == JournalOwnerKind.Packages)
        {
            if (fields.Count != 3 || !fields.TryGetValue("home", out var homeValue) ||
                !fields.TryGetValue("packages", out var packagesValue) ||
                !fields.TryGetValue("scratch", out var scratchValue) ||
                !TryNormalizeJournalPath(homeValue, out var home) ||
                !TryNormalizeJournalPath(packagesValue, out var packages) ||
                !TryNormalizeJournalPath(scratchValue, out var scratch) ||
                !string.Equals(SandboxManagedNuGetScratchLayout.Key(packages), key, StringComparison.Ordinal))
                return false;

            binding = new JournalOwnerBinding(kind, key, home, packages, scratch, null, IsLegacy: false);
            return true;
        }

        if (fields.Count != 2 || !fields.TryGetValue("http", out var httpValue) ||
            !fields.TryGetValue("scratch", out var httpScratchValue) ||
            !TryNormalizeJournalPath(httpValue, out var httpPath) ||
            !TryNormalizeJournalPath(httpScratchValue, out var httpScratch) ||
            !string.Equals(SandboxManagedNuGetScratchLayout.Key(httpPath), key, StringComparison.Ordinal))
            return false;

        binding = new JournalOwnerBinding(kind, key, null, null, httpScratch, httpPath, IsLegacy: false);
        return true;
    }

    /// <summary>
    ///     <para>判断原记录到期望记录是否仅改变受声明契约覆盖的格式或相同绑定值。</para>
    ///     <para>Checks that the transition changes only the declared format or values covered by the same binding contract.</para>
    /// </summary>
    private static bool CanTransitionJournalBinding(JournalOwnerBinding original, JournalOwnerBinding expected)
    {
        if (original.Kind != expected.Kind || !string.Equals(original.Key, expected.Key, StringComparison.Ordinal))
            return false;

        if (original.Kind == JournalOwnerKind.HttpCache)
            return PathsEqual(original.ScratchPath!, expected.ScratchPath!) &&
                   OptionalPathsEqual(original.HttpCachePath, expected.HttpCachePath);

        if (!PathsEqual(original.Home!, expected.Home!) ||
            !OptionalPathsEqual(original.PackagesPath, expected.PackagesPath) ||
            !OptionalPathsEqual(original.ScratchPath, expected.ScratchPath))
            return false;

        return !original.IsLegacy || expected.IsLegacy ||
               PathsEqual(expected.ScratchPath!, Path.Combine(
                   SandboxManagedNuGetScratchLayout.ContainerDirectory(expected.Home!), expected.Key));
    }

    /// <summary>
    ///     <para>规范化日志中的绝对路径；空白、相对或无效路径均拒绝。</para>
    ///     <para>Normalizes an absolute path from the journal and rejects blank, relative, or invalid paths.</para>
    /// </summary>
    private static bool TryNormalizeJournalPath(string value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(value))
            return false;

        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    ///     <para>仅当两侧都声明某路径时比较；缺失字段表示旧格式未保存该维度。</para>
    ///     <para>Compares a path only when both records declare it; an absent value means the legacy format omitted that dimension.</para>
    /// </summary>
    private static bool OptionalPathsEqual(string? left, string? right) =>
        left is null || right is null || PathsEqual(left, right);

    /// <summary>
    ///     <para>按绝对路径、尾分隔符和大小写不敏感规则比较绑定路径。</para>
    ///     <para>Compares binding paths as absolute paths, ignoring trailing separators and case.</para>
    /// </summary>
    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                      Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     单个声明的校验与写入：兼容旧的单路径文件（视为 legacyKey 的值），新文件使用带 magic 的结构化记录。
    /// </summary>
    private static string? TryClaimSingle(
        string ownerPath, string magic, IReadOnlyList<OwnerField> fields, string legacyValue, string legacyKey,
        string? cacheKey, bool writeLegacy = false, Action<Action>? prepare = null,
        CancellationToken cancellationToken = default)
    {
        var problems = ClaimAtomic(
            [new OwnerDeclaration(ownerPath, magic, fields, legacyValue, legacyKey, cacheKey, writeLegacy)],
            prepare, cancellationToken);
        return problems.Count == 0 ? null : problems[0].Problem;
    }

    /// <summary>
    ///     <para>在协调锁内先处理可证明的旧事务，再校验和提交本次声明；重叠且不一致的请求在写入前拒绝。</para>
    ///     <para>Settles a provable prior transaction under the coordination lock before validating and committing
    ///     this request. An incompatible overlapping claim is refused before writes.</para>
    /// </summary>
    /// <param name="prepare">
    ///     <para>可选目录准备步骤；通过只读预检后，在首次改动受管目录前调用传入的持久化动作。</para>
    ///     <para>Optional directory preparation. After read-only preflight, calls the supplied persistence action before the first managed-directory mutation.</para>
    /// </param>
    private static IReadOnlyList<ClaimProblem> ClaimAtomic(
        IReadOnlyList<OwnerDeclaration> declarations, Action<Action>? prepare, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = ResolveDirectory();
        Directory.CreateDirectory(directory);
        if (!TryGetPathAttributes(directory, out var directoryAttributes, out var directoryProblem) ||
            (directoryAttributes & FileAttributes.Directory) == 0 ||
            (directoryAttributes & FileAttributes.ReparsePoint) != 0)
            return [new ClaimProblem(directory,
                directoryProblem ?? $"ownership coordination path '{directory}' is not a regular directory")];

        var lockPath = Path.Combine(directory, CoordinationLockName);
        var lockExists = TryGetPathAttributes(lockPath, out var lockAttributes, out var lockProblem);
        if (lockProblem is not null ||
            lockExists && (lockAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return [new ClaimProblem(lockPath, lockProblem ?? $"coordination lock '{lockPath}' is not a regular file")];

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var (coordinationLock, acquireProblem) = AcquireCoordinationLockAsync(
            lockPath, writable: true, CoordinationLockTimeout, cancellationToken).GetAwaiter().GetResult();
        if (coordinationLock is null)
            return [new ClaimProblem(lockPath, acquireProblem!)];

        using (coordinationLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var problems = new List<ClaimProblem>();
            var journalPath = Path.Combine(directory, CommitJournalName);
            var journal = ReadCommitJournalAsync(journalPath, problems, utf8, directory, useAsync: false)
                          .GetAwaiter().GetResult();
            if (problems.Count > 0) return problems;

            if (journal is { State: SandboxManagedNuGetScratchCommitState.Prepared })
            {
                foreach (var declaration in declarations)
                {
                    var projected = journal.Items.Find(item =>
                        string.Equals(item.Path, declaration.Path, StringComparison.OrdinalIgnoreCase));
                    if (projected is null) continue;

                    var problem = ValidateOwner(projected.ExpectedBytes, declaration, utf8);
                    if (problem is not null)
                        problems.Add(new ClaimProblem(declaration.Path,
                            $"the request overlaps a different binding in the prepared ownership commit: {problem}"));
                }
                if (problems.Count > 0 || !RecoverPreparedJournal(journal, journalPath, utf8, problems))
                    return problems;
            }

            var items = new List<SandboxManagedNuGetScratchCommitItem>(declarations.Count);
            var needsWrite = false;
            foreach (var declaration in declarations)
            {
                var (current, readProblem) = ReadOwnerFileAsync(declaration.Path, useAsync: false).GetAwaiter().GetResult();
                if (readProblem is not null)
                {
                    problems.Add(new ClaimProblem(declaration.Path, $"cannot claim '{declaration.Path}': {readProblem}"));
                    continue;
                }

                var problem = ValidateOwner(current, declaration, utf8);
                if (problem is not null)
                {
                    problems.Add(new ClaimProblem(declaration.Path, problem));
                    continue;
                }

                // 只携带 home 的旧调用可承接已验证的声明，不能把完整绑定改写成旧格式。
                var expected = declaration.WriteLegacy
                    ? current ?? utf8.GetBytes(declaration.LegacyValue + "\n")
                    : utf8.GetBytes(EncodeRecord(declaration.Magic, declaration.Fields, utf8));
                var alreadyWritten = current is not null && current.AsSpan().SequenceEqual(expected);
                items.Add(new SandboxManagedNuGetScratchCommitItem(declaration.Path, expected, current ?? [],
                                                                   committed: alreadyWritten));
                needsWrite |= !alreadyWritten;
            }

            if (problems.Count > 0) return problems;
            if (!needsWrite)
            {
                prepare?.Invoke(static () => { });
                return problems;
            }

            var active = new SandboxManagedNuGetScratchCommitJournal(SandboxManagedNuGetScratchCommitState.Prepared, items);
            if (!TryValidateCommitJournal(active, directory, out var invalidJournal))
            {
                problems.Add(new ClaimProblem(journalPath, $"refusing to commit an invalid ownership journal: {invalidJournal}"));
                return problems;
            }
            var intentPersisted = false;
            void PersistIntent()
            {
                if (intentPersisted) return;
                if (!TryWriteJournal(active, journalPath, utf8, problems))
                    throw new SandboxManagedNuGetScratchException(journalPath, problems.Select(p => p.Problem).ToArray());
                intentPersisted = true;
            }

            // 日志保留已通过归属预检的绑定。目录准备失败后仍由正常入口重新核对目录、代际记录与 ACL。
            prepare?.Invoke(PersistIntent);
            PersistIntent();
            RecoverPreparedJournal(active, journalPath, utf8, problems);
            return problems;
        }
    }

    /// <summary>
    ///     <para>在有界、可取消的等待内打开协调锁，只重试共享或锁冲突。</para>
    ///     <para>Opens the coordination lock within a bounded, cancellable wait and retries sharing or lock violations.</para>
    /// </summary>
    private static async Task<(FileStream? Stream, string? Problem)> AcquireCoordinationLockAsync(
        string lockPath, bool writable, TimeSpan timeout, CancellationToken cancellationToken)
    {
        const int sharingViolation = unchecked((int)0x80070020);
        const int lockViolation     = unchecked((int)0x80070021);
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var mode = writable ? FileMode.OpenOrCreate : FileMode.Open;
                var access = writable ? FileAccess.ReadWrite : FileAccess.Read;
                return (new FileStream(lockPath, mode, access, FileShare.None), null);
            }
            catch (IOException ex) when (ex.HResult is sharingViolation or lockViolation)
            {
                var remaining = timeout - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero)
                    return (null, $"cannot acquire the ownership coordination lock '{lockPath}' ({ex.Message}); " +
                                  "bounded retries exhausted");

                var interval = TimeSpan.FromMilliseconds(ClaimRetryDelayMs);
                await Task.Delay(remaining < interval ? remaining : interval, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (null, $"cannot acquire the ownership coordination lock '{lockPath}' ({ex.Message})");
            }
        }
    }

    /// <summary>
    ///     <para>读取并验证提交日志；大小、路径、记录形状或绑定关系无法证明时 fail-closed。</para>
    ///     <para>Reads and validates the commit journal; fails closed when its size, paths, record shapes, or binding relationships cannot be proven.</para>
    /// </summary>
    private static async ValueTask<SandboxManagedNuGetScratchCommitJournal?> ReadCommitJournalAsync(
        string journalPath, List<ClaimProblem> problems, UTF8Encoding utf8, string directory, bool useAsync,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetPathAttributes(journalPath, out var attributes, out var pathProblem))
        {
            if (pathProblem is not null) problems.Add(new ClaimProblem(journalPath, pathProblem));
            return null;
        }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            problems.Add(new ClaimProblem(journalPath,
                $"the ownership commit journal path '{journalPath}' is not a regular file; refusing to continue"));
            return null;
        }

        SandboxManagedNuGetScratchCommitJournal? journal;
        try
        {
            var bytes = await ReadBoundedFileAsync(journalPath, SandboxManagedNuGetScratchCommitJournal.MaximumJournalBytes,
                                                   useAsync, cancellationToken).ConfigureAwait(false);
            journal = SandboxManagedNuGetScratchCommitJournal.TryParse(utf8.GetString(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException or
                                       InvalidDataException)
        {
            problems.Add(new ClaimProblem(journalPath,
                $"cannot read the ownership commit journal '{journalPath}' ({ex.Message}); refusing to guess whether " +
                "a previous binding commit completed"));
            return null;
        }

        if (journal is null)
        {
            problems.Add(new ClaimProblem(journalPath,
                $"the ownership commit journal '{journalPath}' is malformed or damaged; refusing to guess whether a " +
                "previous binding commit completed"));
            return null;
        }
        if (!TryValidateCommitJournal(journal, directory, out var invalidJournal))
        {
            problems.Add(new ClaimProblem(journalPath,
                $"the ownership commit journal '{journalPath}' cannot be authenticated ({invalidJournal}); refusing to replay it"));
            return null;
        }
        return journal;
    }

    private static bool TryGetPathAttributes(string path, out FileAttributes attributes, out string? problem)
    {
        try
        {
            attributes = File.GetAttributes(path);
            problem = null;
            return true;
        }
        catch (FileNotFoundException)
        {
            attributes = default;
            problem = null;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            attributes = default;
            problem = null;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                       NotSupportedException)
        {
            attributes = default;
            problem = $"cannot inspect path '{path}' ({ex.Message}); refusing to treat it as absent";
            return false;
        }
    }

    /// <summary>
    ///     <para>先验证所有 owner 的原内容或期望内容，再恢复待写项并持久化完成标记。</para>
    ///     <para>Validates original or expected contents for every owner before replaying pending writes and
    ///     persisting completion.</para>
    /// </summary>
    private static bool RecoverPreparedJournal(
        SandboxManagedNuGetScratchCommitJournal journal, string journalPath, UTF8Encoding utf8,
        List<ClaimProblem> problems)
    {
        var preflightProblem = InspectJournalTargetsAsync(journal, useAsync: false).GetAwaiter().GetResult();
        if (preflightProblem is not null)
        {
            problems.Add(new ClaimProblem(journalPath, preflightProblem));
            return false;
        }

        // 恢复可读日志时重新建立刷盘顺序，包括上一次在重命名成功后、刷新失败时留下的日志。
        try
        {
            FlushPublishedBinding(journalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add(new ClaimProblem(journalPath, $"cannot flush the prepared ownership commit journal: {ex.Message}"));
            return false;
        }

        foreach (var item in journal.Items)
        {
            if (item.Committed) continue;
            var (matchesExpected, problem) = InspectJournalTargetAsync(item, useAsync: false).GetAwaiter().GetResult();
            if (problem is not null)
            {
                problems.Add(new ClaimProblem(item.Path, problem));
                return false;
            }

            try
            {
                if (matchesExpected) FlushPublishedBinding(item.Path);
                else WriteAtomically(item.Path, item.ExpectedBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add(new ClaimProblem(item.Path,
                    $"cannot recover owner declaration '{item.Path}' ({ex.Message}); refusing to continue"));
                return false;
            }

            CommitFaultForTests?.Invoke(item.Path);
            item.Committed = true;
            if (!TryWriteJournal(journal, journalPath, utf8, problems)) return false;
        }

        journal.State = SandboxManagedNuGetScratchCommitState.Completed;
        return TryWriteJournal(journal, journalPath, utf8, problems);
    }

    private static async ValueTask<string?> InspectJournalTargetsAsync(
        SandboxManagedNuGetScratchCommitJournal journal, bool useAsync, CancellationToken cancellationToken = default)
    {
        foreach (var item in journal.Items)
        {
            var (_, problem) = await InspectJournalTargetAsync(item, useAsync, cancellationToken).ConfigureAwait(false);
            if (problem is not null) return problem;
        }

        return null;
    }

    private static async ValueTask<(bool MatchesExpected, string? Problem)> InspectJournalTargetAsync(
        SandboxManagedNuGetScratchCommitItem item, bool useAsync, CancellationToken cancellationToken = default)
    {
        var (current, problem) = await ReadOwnerFileAsync(item.Path, useAsync, cancellationToken).ConfigureAwait(false);
        if (problem is not null) return (false, problem);

        var matchesExpected = current is not null && current.AsSpan().SequenceEqual(item.ExpectedBytes);
        var matchesOriginal = current is null
            ? item.OriginalBytes.Length == 0
            : item.OriginalBytes.Length > 0 && current.AsSpan().SequenceEqual(item.OriginalBytes);
        if (matchesExpected || !item.Committed && matchesOriginal) return (matchesExpected, null);

        var expected = item.Committed ? "expected committed content" : "original or expected content";
        return (false, $"owner declaration '{item.Path}' does not match the journal's {expected}; refusing to recover");
    }

    private static async ValueTask<(byte[]? Bytes, string? Problem)> ReadOwnerFileAsync(
        string path, bool useAsync, CancellationToken cancellationToken = default)
    {
        if (!TryGetPathAttributes(path, out var attributes, out var pathProblem)) return (null, pathProblem);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return (null, $"owner declaration '{path}' is not a regular file");

        const int sharingViolation = unchecked((int)0x80070020);
        for (var attempt = 1;; attempt++)
        {
            try
            {
                var bytes = await ReadBoundedFileAsync(path, MaximumOwnerBytes, useAsync, cancellationToken)
                                 .ConfigureAwait(false);
                return (bytes, null);
            }
            catch (IOException ex) when (ex.HResult == sharingViolation)
            {
                if (attempt == OwnerReadAttempts)
                    return (null, $"cannot read owner declaration '{path}' ({ex.Message}); bounded retries exhausted");
                if (useAsync) await Task.Delay(ClaimRetryDelayMs, cancellationToken).ConfigureAwait(false);
                else Thread.Sleep(ClaimRetryDelayMs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return (null, $"cannot read owner declaration '{path}' ({ex.Message}); refusing to guess the binding");
            }
        }
    }

    /// <summary>
    ///     <para>有界读取声明或日志；同步写入方和异步状态检查使用同一大小限制。</para>
    ///     <para>Reads an owner or journal with the same size bound for synchronous writers and asynchronous status checks.</para>
    /// </summary>
    private static async ValueTask<byte[]> ReadBoundedFileAsync(
        string path, int maximumBytes, bool useAsync, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync);
        var length = stream.Length;
        if (length > maximumBytes) throw new InvalidDataException($"the file exceeds the {maximumBytes}-byte read limit");

        var buffer = new byte[(int)length];
        if (useAsync) await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        else stream.ReadExactly(buffer);
        return buffer;
    }

    /// <summary>
    ///     <para>原子持久化日志；写入失败记入问题并返回 false，调用方不进入任何声明提交。</para>
    ///     <para>
    ///         Persists the journal atomically; a write failure is recorded as a problem and returns false so the
    ///         caller never enters declaration commits.
    ///     </para>
    /// </summary>
    private static bool TryWriteJournal(
        SandboxManagedNuGetScratchCommitJournal journal, string journalPath, UTF8Encoding utf8,
        List<ClaimProblem> problems)
    {
        try
        {
            WriteAtomically(journalPath, utf8.GetBytes(journal.Serialize()));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add(new ClaimProblem(journalPath,
                $"cannot persist the ownership commit journal '{journalPath}' ({ex.Message}); refusing to continue " +
                "with an untracked binding commit"));
            return false;
        }
    }

    /// <summary>
    ///     <para>
    ///         同目录临时文件写透，覆盖移动后通过原句柄再次刷新，再返回成功。
    ///     </para>
    ///     <para>
    ///         Writes through a sibling temporary file and flushes the same handle again after replacing the target.
    ///     </para>
    /// </summary>
    private static void WriteAtomically(string path, byte[] content)
    {
        var tempPath = Path.Combine(Path.GetDirectoryName(path)!,
                                    Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete,
                                              bufferSize: 4096, FileOptions.WriteThrough);
            stream.Write(content);
            stream.Flush(flushToDisk: true);
            File.Move(tempPath, path, overwrite: true);
            stream.Flush(flushToDisk: true);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static void FlushPublishedBinding(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read,
                                          bufferSize: 1, FileOptions.WriteThrough);
        stream.Flush(flushToDisk: true);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件尽力清理；清理失败不影响写入结论。
        }
    }

    private static string EncodeRecord(string magic, IReadOnlyList<OwnerField> fields, UTF8Encoding utf8)
    {
        var text = magic + "\n" + string.Join("\n", fields.Select(field => field.Key + "=" + field.Value)) + "\n";
        // 提前验证可编码，避免写入阶段才因畸形内容失败。
        _ = utf8.GetBytes(text);
        return text;
    }

    private static string? ValidateOwner(
        byte[]? bytes, OwnerDeclaration declaration, UTF8Encoding utf8)
    {
        if (bytes is null) return null;
        var path = declaration.Path;
        if (bytes.Length == 0)
            return $"owner declaration '{path}' is blank; refusing to guess the binding. Delete the declaration " +
                   "after confirming no other home uses this cache.";

        string existing;
        try
        {
            existing = utf8.GetString(bytes).TrimEnd('\r', '\n');
        }
        catch (DecoderFallbackException)
        {
            return $"owner declaration '{path}' is not valid UTF-8; refusing to guess the binding. Delete the " +
                   "declaration after confirming no other home uses this cache.";
        }
        if (string.IsNullOrWhiteSpace(existing))
            return $"owner declaration '{path}' is blank; refusing to guess the binding.";

        if (!declaration.WriteLegacy &&
            (!TryReadJournalTarget(path, Path.GetDirectoryName(path)!, out var kind, out var key) ||
             !TryParseJournalBinding(bytes, kind, key, out _)))
            return $"owner declaration '{path}' is malformed or inconsistent with its filename; refusing to guess the binding.";

        var lines = existing.Split('\n');
        if (lines.Length > 1 && lines[0] == declaration.Magic)
        {
            var recorded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 1; index < lines.Length; index++)
            {
                var line = lines[index].TrimEnd('\r');
                if (line.Length == 0) continue;
                var separator = line.IndexOf('=');
                if (separator <= 0) return $"owner declaration '{path}' is malformed; refusing to guess the binding.";
                recorded[line[..separator]] = line[(separator + 1)..];
            }

            foreach (var field in declaration.Fields)
            {
                if (!recorded.TryGetValue(field.Key, out var value))
                    return $"owner declaration '{path}' is missing the '{field.Key}' binding; refusing to guess the binding.";
                if (!string.Equals(NormalizeRecordValue(value), NormalizeRecordValue(field.Value), StringComparison.OrdinalIgnoreCase))
                    return BindingMismatchMessage(declaration, field.Key, value, field.Value);
            }
            return null;
        }

        // 旧格式：单路径声明。仅含 home（包缓存）或 scratch（HTTP 缓存），缺少另一维绑定。
        if (lines.Length != 1)
            return $"owner declaration '{path}' is neither a legacy binding nor a supported structured record; " +
                   "refusing to guess the binding.";

        var legacy = lines[0].TrimEnd('\r');
        var expected = declaration.Fields.Single(field => field.Key == declaration.LegacyKey).Value;
        if (!string.Equals(NormalizeRecordValue(legacy), NormalizeRecordValue(expected), StringComparison.OrdinalIgnoreCase))
            return BindingMismatchMessage(declaration, declaration.LegacyKey, legacy, expected);

        // 仅含 home 的旧声明无法证明当前 scratch 与当初绑定一致：只有 scratch 等于由 home+缓存键派生的确定性值时
        // 才可安全承接；home-only 兼容声明本身不要求 scratch 字段。
        if (declaration.CacheKey is not null && declaration.Fields.Any(field => field.Key == "scratch"))
        {
            var deterministicScratch = Path.Combine(
                SandboxManagedNuGetScratchLayout.ContainerDirectory(expected), declaration.CacheKey);
            var claimedScratch = declaration.Fields.Single(field => field.Key == "scratch").Value;
            if (!string.Equals(NormalizeRecordValue(deterministicScratch), NormalizeRecordValue(claimedScratch),
                               StringComparison.OrdinalIgnoreCase))
                return $"the legacy owner declaration '{path}' records only the sandbox home and cannot prove that " +
                       $"the effective NUGET_SCRATCH '{claimedScratch}' matches the original binding (expected the " +
                       $"managed scratch '{deterministicScratch}'); refusing to guess the old binding. Re-run " +
                       "composition from the originally bound home or reset the declaration after confirming no " +
                       "other process uses this cache.";
        }
        return null;
    }

    private static string BindingMismatchMessage(OwnerDeclaration declaration, string field, string declared, string current)
    {
        if (declaration.Magic == HttpOwnerMagic)
            return "the NuGet HTTP cache is already bound to a different effective NUGET_SCRATCH " +
                   $"directory (declared '{declared.Trim()}', current '{current.Trim()}'). One physical " +
                   "NUGET_HTTP_CACHE_PATH must use one scratch directory so NuGet's locks cannot split; " +
                   "use the same NUGET_SCRATCH or separate HTTP caches.";
        if (field == "home")
            return "the NuGet cache is already owned by another sandbox home " +
                   $"(declared '{declared.Trim()}', current '{current.Trim()}'). One physical NUGET_PACKAGES " +
                   "must use one sandbox home and one managed NUGET_SCRATCH: otherwise NuGet's " +
                   "cross-process locks split across per-home scratch directories and no shared scratch can " +
                   "serve the cache. Point both installations at the same sandbox home or separate caches.";
        return $"the NuGet cache binding for '{field}' differs (declared '{declared.Trim()}', current '{current.Trim()}'); " +
               "one physical NUGET_PACKAGES must always map to the same sandbox home and NUGET_SCRATCH.";
    }

    private static string NormalizeRecordValue(string value)
    {
        var trimmed = value.Trim();
        return Path.IsPathFullyQualified(trimmed)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed))
            : trimmed;
    }

    private static string NormalizeHome(string path)
    {
        var lexical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        // 同一物理 home 的 junction/8.3 别名必须收敛：能解析最终落点时按最终落点比较，解析失败回落词法。
        var resolved = SandboxFinalPathResolver.TryGetFinalPathAllowMissing(lexical);
        return string.IsNullOrWhiteSpace(resolved)
            ? lexical
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
    }
}

/// <summary>
///     <para>
///         key 目录的 DACL 主体模板：宿主 owner 与管理身份完全控制；共享沙箱组（第一轮）与本 scratch 专属
///         capability SID（第二轮）获得与槽位 <c>work</c> 相同的根写权限（不含删除根）与子项继承 Modify，
///         并向子项传播 <c>OWNER RIGHTS</c>（<c>S-1-3-4</c>）<c>READ_CONTROL</c> 剥夺隐式 <c>WRITE_DAC</c>。
///         只在受管理初始化与执行期补齐时构造。
///     </para>
///     <para>
///         The DACL principal template for a key directory: the host owner and management identities get full
///         control; the shared sandbox groups (round 1) and this scratch's dedicated capability SID (round 2) get
///         the same root write rights as a slot <c>work</c> directory (excluding deletion of the root) plus
///         inherited child Modify, and a <c>OWNER RIGHTS</c> (<c>S-1-3-4</c>) <c>READ_CONTROL</c> ACE is propagated
///         to children to strip implicit <c>WRITE_DAC</c>. Built only by managed initialization and execution-time
///         repair.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         <c>WRITE_RESTRICTED</c> 写检查的写位取第一轮与第二轮交集：WorkspaceWrite token 含共享组、账户 SID、
///         本 capability SID，因此可写；ReadOnly token 第二轮只有账户 SID，写位为 0。共享组为空表示组合期尚
///         无法解析受管组时的宿主专用骨架（sandbox 完全不可写），执行期由持有主体的补齐路径升级。
///     </para>
///     <para>
///         The <c>WRITE_RESTRICTED</c> write check intersects write bits across both rounds: a WorkspaceWrite
///         token carries the shared group, the account SID, and this capability SID and can write, while a
///         ReadOnly token has only the account SID in round 2 and gets zero write bits. An empty shared set is the
///         host-only skeleton used at composition when the managed groups are unavailable (the sandbox cannot
///         write at all); the execution-time repair path upgrades it once principals are known.
///     </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class SandboxManagedNuGetScratchAclSpec
{
    private SandboxManagedNuGetScratchAclSpec(
        SecurityIdentifier                hostOwner,
        IReadOnlyList<SecurityIdentifier> managementSids,
        IReadOnlyList<SecurityIdentifier> sandboxSharedSids,
        IReadOnlyList<SecurityIdentifier> sandboxAccountSids,
        SecurityIdentifier                capabilitySid)
    {
        HostOwner          = hostOwner;
        ManagementSids     = managementSids;
        SandboxSharedSids  = sandboxSharedSids;
        SandboxAccountSids = sandboxAccountSids;
        CapabilitySid      = capabilitySid;
    }

    internal SecurityIdentifier HostOwner { get; }

    internal IReadOnlyList<SecurityIdentifier> ManagementSids { get; }

    /// <summary>
    ///     <para>第一轮写主体：共享沙箱组；空集表示组合期宿主专用骨架。</para>
    ///     <para>The round-1 write principals (shared sandbox groups); an empty set is the host-only composition skeleton.</para>
    /// </summary>
    internal IReadOnlyList<SecurityIdentifier> SandboxSharedSids { get; }

    /// <summary>
    ///     <para>第二轮 restricting 中的实际沙箱账户 SID；执行期校验用于 ReadOnly 零写验证，组合期为空。</para>
    ///     <para>
    ///         The actual sandbox account SIDs present in the round-2 restricting set; execution-time validation
    ///         uses them for the ReadOnly zero-write check, and composition leaves them empty.
    ///     </para>
    /// </summary>
    internal IReadOnlyList<SecurityIdentifier> SandboxAccountSids { get; }

    internal SecurityIdentifier CapabilitySid { get; }

    /// <summary>
    ///     <para>
    ///         创建并校验模板：管理主体与 capability SID 必须存在；共享组与账户集合各自不得重复、不得包含宽泛
    ///         或特殊主体，账户 SID 不得混入共享写主体。
    ///     </para>
    ///     <para>
    ///         Creates and validates the template: management principals and the capability SID must exist; the
    ///         shared and account sets must be duplicate-free and free of overly broad or special principals, and
    ///         no account SID may appear among the shared write principals.
    ///     </para>
    /// </summary>
    internal static SandboxManagedNuGetScratchAclSpec Create(
        SecurityIdentifier                hostOwner,
        IReadOnlyList<SecurityIdentifier> managementSids,
        IReadOnlyList<SecurityIdentifier> sandboxSharedSids,
        IReadOnlyList<SecurityIdentifier> sandboxAccountSids,
        SecurityIdentifier                capabilitySid)
    {
        ArgumentNullException.ThrowIfNull(hostOwner);
        ArgumentNullException.ThrowIfNull(managementSids);
        ArgumentNullException.ThrowIfNull(sandboxSharedSids);
        ArgumentNullException.ThrowIfNull(sandboxAccountSids);
        ArgumentNullException.ThrowIfNull(capabilitySid);

        if (managementSids.Count == 0)
            throw new ArgumentException("At least one management SID is required for a managed NuGet scratch ACL.",
                                        nameof(managementSids));

        var all = new List<SecurityIdentifier>(2 + managementSids.Count + sandboxSharedSids.Count +
                                              sandboxAccountSids.Count) { hostOwner, capabilitySid };
        all.AddRange(managementSids);
        all.AddRange(sandboxSharedSids);
        all.AddRange(sandboxAccountSids);
        // 合并了五组主体：问题不属于某一个形参，因此不传参数名，避免把错误误归到 shared 集。
        SandboxRuntimeTempSlotAclSpec.ValidatePrincipals(all);

        foreach (var accountSid in sandboxAccountSids)
            if (sandboxSharedSids.Any(shared => string.Equals(shared.Value, accountSid.Value,
                                                               StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException(
                    $"The sandbox account SID {accountSid.Value} must not appear among the managed NuGet scratch " +
                    "shared write principals (it is present in the runner's restricting SIDs).",
                    nameof(sandboxAccountSids));

        return new SandboxManagedNuGetScratchAclSpec(
            hostOwner, [.. managementSids], [.. sandboxSharedSids], [.. sandboxAccountSids], capabilitySid);
    }

    /// <summary>
    ///     <para>派生容器级模板（剥离 capability 与账户 SID）；共享组为空时同样得到宿主专用容器 DACL。</para>
    ///     <para>
    ///         Derives the container-level template without the capability and account SIDs; an empty shared set
    ///         yields the host-only container DACL.
    ///     </para>
    /// </summary>
    internal SandboxManagedNuGetScratchContainerAclSpec ToContainerSpec() =>
        new(HostOwner, ManagementSids, SandboxSharedSids);
}

/// <summary>
///     <para>受管 NuGet scratch 容器（&lt;sandboxHome&gt;\nuget-scratch）的 DACL 主体模板。</para>
///     <para>The DACL principal template for the managed NuGet scratch container (&lt;sandboxHome&gt;\nuget-scratch).</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed record SandboxManagedNuGetScratchContainerAclSpec(
    SecurityIdentifier                HostOwner,
    IReadOnlyList<SecurityIdentifier> ManagementSids,
    IReadOnlyList<SecurityIdentifier> SandboxSharedSids);

/// <summary>
///     <para>
///         一个受管 NuGet scratch key 目录：最终路径与其 128 位目录身份、确定性 capability SID，以及生成其 DACL
///         的主体模板。执行期 spawn 前据此复核契约。
///     </para>
///     <para>
///         One managed NuGet scratch key directory: its final path with the 128-bit directory identity, the
///         deterministic capability SID, and the principal template that produced its DACL. Pre-spawn validation
///         re-checks the contract against it.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed record SandboxManagedNuGetScratch(
    string                                   Directory,
    SandboxRuntimeTempSlotIdentity           Identity,
    string                                   ContainerDirectory,
    SecurityIdentifier                       CapabilitySid,
    SandboxManagedNuGetScratchAclSpec        AclSpec);

/// <summary>
///     <para>
///         执行期受管 scratch 确保结果：补齐后的 key 目录定义与本次 spawn 实际使用的完整 <c>cap_sids</c>
///         列表（工作区相关 SID 在前，槽位 SID 与本次 scratch capability SID 依调用方决定追加在后）。
///         契约校验按同一列表评估第二轮，调用方也用它构造 spawn 请求，禁止两处独立推算。
///     </para>
///     <para>
///         The execution-time managed scratch ensure result: the repaired key-directory definition plus the complete
///         <c>cap_sids</c> list this spawn actually uses (workspace-related SIDs first, then the slot SID and this
///         scratch's capability SID appended per the caller's decision). The contract check evaluates its second
///         round from that same list, and the caller builds the spawn request from it too, so the two never diverge.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed record SandboxManagedNuGetScratchSpawn(
    SandboxManagedNuGetScratch Scratch,
    IReadOnlyList<string>      CapabilitySids);

/// <summary>
///     <para>
///         provisioning 后受管 scratch 刷新的聚合结果：成功处理到的调用方 key 目录（不存在时为 null，绝不新建），
///         以及容器、其他 key 与枚举失败等全部问题项。调用方据此把问题并入就绪检查，绝不把失败当成功。
///     </para>
///     <para>
///         The aggregated result of the post-provisioning managed scratch refresh: the caller key directory when it
///         was processed (null when missing, never created), plus every problem from the container, the other keys,
///         and enumeration. Callers merge the problems into the readiness inspection and never treat failure as
///         success.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed record SandboxManagedNuGetScratchRefreshResult(
    SandboxManagedNuGetScratch? CurrentKeyDirectory,
    IReadOnlyList<string>       Problems);

/// <summary>
///     <para>
///         已有受管 NuGet scratch 的只读状态分类。区分可在执行时补齐的宿主骨架和须经 provisioning 迁移的旧代。
///     </para>
///     <para>
///         Read-only classification of a managed NuGet scratch. Distinguishes a host-only skeleton repairable
///         during execution from an old generation that requires provisioning.
///     </para>
/// </summary>
internal enum SandboxManagedScratchInspectionState
{
    NotCreated,
    Current,
    CustomBinding,
    RepairableSkeleton,
    MigratableGeneration,
    Damaged
}

/// <summary>
///     <para>一次只读 scratch 状态分类的结论、可进入问题列表的错误与供 status 单独展示的信息。</para>
///     <para>The verdict of one read-only scratch inspection, problems for the readiness list, and information for status display.</para>
/// </summary>
internal sealed record SandboxManagedScratchInspection(
    SandboxManagedScratchInspectionState State,
    IReadOnlyList<string>                Problems,
    IReadOnlyList<string>                Information);

/// <summary>
///     <para>
///         受管 NuGet scratch 契约校验失败：携带 key 目录或容器路径与全部问题，调用方据此在 spawn 前
///         fail-closed 并如实报出原因。
///     </para>
///     <para>
///         A failed managed NuGet scratch contract check: carries the key-directory or container path and every
///         problem so callers fail closed before spawn and report the real cause faithfully.
///     </para>
/// </summary>
internal sealed class SandboxManagedNuGetScratchException : InvalidOperationException
{
    internal SandboxManagedNuGetScratchException(
        string path, IReadOnlyList<string> problems, Exception? innerException = null)
        : base(BuildMessage(path, problems, innerException), innerException)
    {
        Path     = path;
        Problems = problems;
    }

    /// <summary>
    ///     <para>校验失败的 key 目录或容器路径。</para>
    ///     <para>The key-directory or container path that failed validation.</para>
    /// </summary>
    internal string Path { get; }

    /// <summary>
    ///     <para>全部问题项，顺序为校验顺序。</para>
    ///     <para>Every problem, in check order.</para>
    /// </summary>
    internal IReadOnlyList<string> Problems { get; }

    private static string BuildMessage(string path, IReadOnlyList<string> problems, Exception? innerException)
    {
        var message = $"The managed NuGet scratch contract check failed for '{path}': {string.Join("; ", problems)}";
        return innerException is null ? message : $"{message} (inspection error: {innerException.Message})";
    }
}

/// <summary>
///     <para>
///         执行期的受管 NuGet scratch 组装：把组合期解析到的宿主 owner、管理身份与共享组，与本端本次执行解析出的实际
///         沙箱账户 SID 合并成完整 DACL 模板，再委托初始化器校验或补齐 key 目录契约。组合、执行与直接调用共用同一
///         模板构造，避免身份来源在两侧漂移。
///     </para>
///     <para>
///         Execution-time managed NuGet scratch assembly: merges the composition-time host owner, management
///         identities, and shared groups with this execution's actual sandbox account SIDs into a complete DACL
///         template and delegates contract validation or repair of the key directory to the initializer. Composition,
///         execution, and direct callers share this template construction so principal sources never drift.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SandboxManagedNuGetScratchExecution
{
    /// <summary>
    ///     <para>
    ///         以本次执行的槽位主体构造可写形态模板：共享组与账户 SID 不得为空，否则按 fail-closed 拒绝而非静默退回
    ///         宿主骨架。返回的模板与 key 目录的确定性 capability SID 绑定，执行期校验与 spawn 追加共用同一份定义。
    ///     </para>
    ///     <para>
    ///         Builds the writable-shape template from this execution's slot principals; empty shared or account
    ///         sets fail closed instead of silently falling back to the host skeleton. The returned template is bound
    ///         to the key directory's deterministic capability SID, so execution-time validation and the spawn append
    ///         share one definition.
    ///     </para>
    /// </summary>
    internal static SandboxManagedNuGetScratchAclSpec CreateExecutionSpec(
        string keyDirectory, SandboxRuntimeTempSlotPrincipals principals)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyDirectory);
        ArgumentNullException.ThrowIfNull(principals);
        if (principals.SandboxSharedSids.Count == 0 ||
            principals.SandboxAccountSids.Count == 0)
            throw new InvalidOperationException(
                $"The managed NuGet scratch '{keyDirectory}' requires non-empty shared group and sandbox account " +
                "principals for its execution-time contract; refusing to continue without them (fail closed).");

        var (key, _) = SandboxManagedNuGetScratchLayout.RequireKeyDirectory(keyDirectory);
        using var identity = WindowsIdentity.GetCurrent();
        var hostUser = identity.User ?? throw new InvalidOperationException("The current process has no user SID.");
        var management = new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        return SandboxManagedNuGetScratchAclSpec.Create(
            hostUser, management, principals.SandboxSharedSids, principals.SandboxAccountSids,
            SandboxManagedNuGetScratchLayout.CapabilitySid(key));
    }

    /// <summary>
    ///     <para>
    ///         以本次执行的槽位主体在 key 目录上确保契约成立，并返回可直接用于 spawn 的完整 <c>cap_sids</c>。
    ///         <paramref name="spawnCapabilitySids" /> 是本次执行已解析的 <c>cap_sids</c>（含 WorkspaceWrite 已追加的
    ///         槽位 SID，不含本 scratch capability SID）；<paramref name="writableToken" /> 为 true 时把 scratch
    ///         capability SID 追加在末尾，并以"账号 ∪ 全部 cap_sids"作为第二轮校验可写；为 false（ReadOnly）时不追加，
    ///         第二轮只有账号与既有只读 SID，scratch 根必须保持零写。校验与返回值使用同一份列表，禁止两处独立推算。
    ///     </para>
    ///     <para>
    ///         Ensures the contract on the key directory from this execution's slot principals and returns the complete
    ///         <c>cap_sids</c> ready for spawn. <paramref name="spawnCapabilitySids" /> is this execution's already
    ///         resolved <c>cap_sids</c> (including the slot SID appended for WorkspaceWrite, excluding this scratch's
    ///         capability SID); when <paramref name="writableToken" /> is true the capability SID is appended at the
    ///         end and the second round is validated as "account ∪ all cap_sids" for writability, while false
    ///         (ReadOnly) appends nothing, leaves the second round as the account plus existing read-only SIDs, and
    ///         requires the scratch root to stay zero-write. Validation and the returned list are one source; the two
    ///         are never derived independently.
    ///     </para>
    /// </summary>
    internal static SandboxManagedNuGetScratchSpawn Ensure(
        string keyDirectory, SandboxRuntimeTempSlotPrincipals principals,
        IReadOnlyList<string> spawnCapabilitySids, bool writableToken, Action? verifyRepairPrincipals = null)
    {
        ArgumentNullException.ThrowIfNull(spawnCapabilitySids);
        var spec = CreateExecutionSpec(keyDirectory, principals);

        // 单一来源：可写令牌在既有 cap_sids 之后追加本 scratch capability SID，并以这份最终列表作为契约校验的
        // 第二轮；只读令牌不追加，改用最小可写形态核对磁盘契约。返回列表直接进入 spawn 请求，禁止两处推算。
        IReadOnlyList<string> effectiveSids = writableToken
            ? [..spawnCapabilitySids, spec.CapabilitySid.Value]
            : spawnCapabilitySids;
        var validationSids = effectiveSids.Select(value => new SecurityIdentifier(value)).ToArray();

        var scratch = SandboxManagedNuGetScratchInitializer.EnsureForExecution(
            keyDirectory, spec, validationSids, requireWritable : writableToken,
            verifyRepairPrincipals : verifyRepairPrincipals);
        return new SandboxManagedNuGetScratchSpawn(scratch, effectiveSids);
    }
}

/// <summary>
///     <para>
///         受管 NuGet scratch 初始化与执行期补齐：在已校验的 home/容器句柄链上创建容器与 key 目录，创建瞬间套用
///         受保护显式 DACL；已存在目录只读校验，只有同时满足组合期宿主专用骨架契约时才允许在执行期补齐为主体
///         感知契约，其余不符一律 fail-closed，绝不静默覆写未知 DACL。
///     </para>
///     <para>
///         Managed NuGet scratch initialization and execution-time repair: creates the container and key directory
///         on a validated home/container handle chain with the protected explicit DACL applied at creation time;
///         existing directories are validated read-only, and only a directory matching the composition-time
///         host-only skeleton may be upgraded to the principal-aware contract at execution time — every other
///         mismatch fails closed instead of silently rewriting an unknown DACL.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SandboxManagedNuGetScratchInitializer
{
    private const uint InitAccess = SandboxRuntimeTempSlotNative.ReadControl        |
                                    SandboxRuntimeTempSlotNative.WriteDac           |
                                    SandboxRuntimeTempSlotNative.WriteOwner         |
                                    SandboxRuntimeTempSlotNative.FileReadAttributes |
                                    SandboxRuntimeTempSlotNative.FileTraverse       |
                                    SandboxRuntimeTempSlotNative.Synchronize;

    /// <summary>
    ///     <para>刷新枚举上界：容器下的 key 数量应远小于该值，超出时停止并如实报告截断。</para>
    ///     <para>The refresh enumeration cap: the container should hold far fewer keys; exceeding it stops and reports truncation.</para>
    /// </summary>
    private const int MaximumRefreshEntries = 4096;

    /// <summary>
    ///     <para>
    ///         仅供测试在缺失记录补写的二次确认前注入并发写入；生产路径为 null，不改变真实刷新顺序或权限边界。
    ///     </para>
    ///     <para>
    ///         Test-only hook invoked before the second confirmation of a missing-record reseed; it is null in
    ///         production and never changes the real refresh order or permission boundary.
    ///     </para>
    /// </summary>
    internal static Action? MissingRecordReseedProbeForTests { get; set; }

    /// <summary>
    ///     <para>
    ///         仅供测试改写刷新枚举出的 key 目录名；生产路径为 null，不引入文件系统读取之外的发现机制。
    ///     </para>
    ///     <para>
    ///         Test-only transform applied to key-directory names reported by refresh enumeration; production leaves
    ///         it null and adds no discovery mechanism beyond the managed file-system handle enumeration.
    ///     </para>
    /// </summary>
    internal static Func<IReadOnlyList<string>, IReadOnlyList<string>>? RefreshKeyNamesTransformForTests { get; set; }

    /// <summary>
    ///     <para>
    ///         组合期幂等确保容器与指定缓存根的 key 目录存在并符合模板。home 必须已 provisioning（不存在即拒绝）；
    ///         新建容器先保留宿主专用骨架。持久化迁移意图后补齐容器及 key 的受保护 DACL，其他不符即 fail-closed。
    ///         <paramref name="spec" /> 为 null 时使用宿主专用骨架模板，仅授予管理身份访问。
    ///         <paramref name="resolveFinalPath" /> 是最终路径解析接缝，必须与规划器使用同一份定义，使创建的 key
    ///         目录与规划得到的 scratch 根同源；null 时按纯词法规范化。容器句柄校验通过后，首次改写 key ACL
    ///         之前先在同一 home 门内写入代际迁移意图，保留已经验证的历史；不可信记录不覆盖。因此调用方必须
    ///         已持有按 home 键控的拒读刷新门，使记录与 DACL 创建处于同一同步边界。提供
    ///         <paramref name="effectiveScratchRoot" /> 时归属声明走 <see cref="ClaimCompositionBindings" />，
    ///         把包缓存、home、生效 scratch 与 HTTP 缓存放在同一原子边界；未提供时维持旧 home-only 声明兼容路径。
    ///     </para>
    ///     <para>
    ///         Idempotently ensures at composition that the container and the key directory for the given cache root
    ///         exist and match the template. The home must already be provisioned. A new container starts as a
    ///         host-only skeleton. Its final DACL and the key DACL are applied after the migration intent is
    ///         persisted, and unexpected ACLs fail closed. A null
    ///         <paramref name="spec" /> selects the host-only skeleton template granting access to management only.
    ///         <paramref name="resolveFinalPath" /> is the final-path resolution seam and must be the same definition
    ///         the planner uses so the created key directory and the planned scratch root come from one source;
    ///         null falls back to purely lexical normalization. After the container handle is validated and before
    ///         any key ACL rewrite, the call records a generation-migration intent inside the same home gate and
    ///         preserves verified history. An untrusted record is never overwritten. Callers must therefore
    ///         hold the home-keyed deny-read refresh gate, keeping record and DACL creation in one boundary. When
    ///         <paramref name="effectiveScratchRoot" /> is supplied, ownership goes through
    ///         <see cref="ClaimCompositionBindings" /> so packages, home, the effective scratch, and the HTTP cache
    ///         commit atomically; omitting it keeps the legacy home-only declaration path.
    ///     </para>
    /// </summary>
    /// <param name="effectiveScratchRoot">
    ///     <para>过滤后实际传给沙箱的 scratch 绝对路径；提供时改写结构化归属声明，null 保留旧 home-only 兼容格式。</para>
    ///     <para>
    ///         The effective scratch absolute path passed to the sandbox; when supplied it is recorded in the
    ///         structured ownership declaration, while null keeps the legacy home-only compatibility format.
    ///     </para>
    /// </param>
    /// <param name="effectiveHttpCacheRoot">
    ///     <para>生效 HTTP 缓存根目录；与 <paramref name="effectiveScratchRoot" /> 一起在同一声明中绑定。</para>
    ///     <para>
    ///         The effective HTTP cache root; bound together with <paramref name="effectiveScratchRoot" /> in one
    ///         declaration.
    ///     </para>
    /// </param>
    internal static SandboxManagedNuGetScratch EnsureForComposition(
        string sandboxHome, string nugetCacheRoot, SandboxManagedNuGetScratchAclSpec? spec,
        Func<string, string?>? resolveFinalPath = null, string? effectiveScratchRoot = null,
        string? effectiveHttpCacheRoot = null)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        var containerPath = SandboxManagedNuGetScratchLayout.ContainerDirectory(sandboxHome);
        var key           = SandboxManagedNuGetScratchLayout.Key(nugetCacheRoot, resolveFinalPath);
        var effectiveSpec = spec ?? CreateHostOnlySpec(key);
        RequireSpecMatchesKey(effectiveSpec, key, containerPath);

        var fullHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxHome));
        if (!Directory.Exists(fullHome))
            throw new DirectoryNotFoundException(
                $"The sandbox home '{sandboxHome}' does not exist; refusing to create the managed NuGet scratch " +
                "directories before provisioning.");

        using var bindingGate = SandboxManagedNuGetScratchOwnership.AcquireBindingGatesAsync(
            key, effectiveHttpCacheRoot, WindowsSandboxBackendLimits.Default.DenyReadRefreshGateTimeout,
            CancellationToken.None).GetAwaiter().GetResult();

        // 目录预检与准备在归属校验后执行；首次目录写入必须先持久化对应的绑定意图。
        SandboxManagedNuGetScratch? scratch = null;
        void Prepare(Action persistIntent) =>
            scratch = PrepareCompositionDirectories(fullHome, key, effectiveSpec, persistIntent);

        if (effectiveScratchRoot is null)
            SandboxManagedNuGetScratchOwnership.Claim(key, sandboxHome, Prepare);
        else
            SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                key, sandboxHome, nugetCacheRoot, effectiveScratchRoot, effectiveHttpCacheRoot, Prepare);

        return scratch!;
    }

    private static SandboxManagedNuGetScratch PrepareCompositionDirectories(
        string fullHome, string key, SandboxManagedNuGetScratchAclSpec effectiveSpec, Action persistOwnershipIntent)
    {
        using var homeHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
            fullHome,
            SandboxRuntimeTempSlotNative.FileTraverse | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareAll, "sandbox home", openReparsePoint: false);
        SandboxRuntimeTempSlotNative.RequireDirectory(homeHandle, fullHome, out _);

        var resolvedHome = SandboxFinalPathResolver.TryReadFinalPath(homeHandle);
        if (string.IsNullOrWhiteSpace(resolvedHome))
            throw new Win32Exception(Marshal.GetLastPInvokeError(),
                                     $"Failed to resolve the canonical final path of sandbox home '{fullHome}'.");

        var resolvedContainer = SandboxManagedNuGetScratchLayout.ContainerDirectory(resolvedHome);
        var containerSpec     = effectiveSpec.ToContainerSpec();
        using var containerHandle =
            EnsureContainer(homeHandle, resolvedContainer, containerSpec, persistOwnershipIntent, out var repairContainer);

        // 组合期的骨架补齐也是一次代际迁移：在首次改写 key ACL 之前先落 intent，中断后仍可用已证明的历史代重试。
        var normalizedHome     = SandboxManagedScratchGenerationRecordStore.NormalizeCanonicalHome(resolvedHome);
        var containerIdentity  = SandboxRuntimeTempSlotIdentity.Capture(containerHandle, resolvedContainer);
        var recordPath         = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(resolvedContainer);
        if (!TryReadManagedGenerationRecord(containerHandle, normalizedHome, resolvedContainer, containerIdentity,
                                            containerSpec, requireContainerBoundary: false,
                                            out var compositionRead, out var readProblem))
            throw new SandboxManagedNuGetScratchException(
                recordPath, [readProblem ?? "the generation record could not be read through the container handle"]);

        var migration = TryPrepareGenerationRecordMigration(
            containerHandle, normalizedHome, resolvedContainer, containerIdentity, containerSpec,
            compositionRead, effectiveSpec.SandboxSharedSids, allowMissingRecord: true, out var prepareProblem);
        if (migration is null)
            throw new SandboxManagedNuGetScratchException(
                recordPath, [prepareProblem ?? "the trusted generation record could not be prepared for migration"]);

        void BeforeAclRewrite()
        {
            persistOwnershipIntent();
            PersistGenerationRecordBeforeAclRewrite(containerHandle, migration);
        }

        if (repairContainer)
        {
            BeforeAclRewrite();
            SandboxManagedNuGetScratchAcl.ApplyContainerHandle(containerHandle, resolvedContainer, containerSpec);
            SandboxManagedNuGetScratchContract.ValidateContainerHandle(containerHandle, resolvedContainer, containerSpec);
        }

        var keyPath = Path.Combine(resolvedContainer, key);
        using var keyHandle = OpenOrCreateKey(containerHandle, key, keyPath, effectiveSpec, BeforeAclRewrite);
        var identity = SandboxRuntimeTempSlotIdentity.Capture(keyHandle, keyPath);
        SandboxManagedNuGetScratchContract.ValidateRootHandle(keyHandle, keyPath, effectiveSpec, identity);

        // Compose 只核对本次 key；全局完成标记仅由枚举并验证容器和全部现存 key 的 provisioning 刷新提交。
        return new SandboxManagedNuGetScratch(keyPath, identity, resolvedContainer, effectiveSpec.CapabilitySid,
                                              effectiveSpec);
    }

    /// <summary>
    ///     <para>
    ///         一次迁移的受管记录与容器身份。只在调用方持有同一 home 门期间复用本次持久化结果。
    ///     </para>
    ///     <para>
    ///         The record and container identity for one migration. Reuses persistence evidence only while the
    ///         caller holds the same home gate.
    ///     </para>
    /// </summary>
    private sealed record GenerationRecordMigrationContext(
        string                                       NormalizedHome,
        string                                       ContainerPath,
        string                                       RecordPath,
        SandboxRuntimeTempSlotIdentity               ContainerIdentity,
        SandboxManagedScratchGenerationRecordSecurity RecordSecurity,
        SandboxManagedScratchGenerationRecord        NextRecord,
        int?                                         SourceGeneration,
        string[]?                                    SourceSharedSids)
    {
        internal bool IntentPersisted { get; set; }
    }

    /// <summary>
    ///     <para>
    ///         从已验证的容器句柄读取代际记录：刷新端必须先确认宿主受控边界，再从同一句柄读取；缺失与不可信都作为
    ///         正常状态返回，由调用方区分“当前代补写”与“来源不明 fail-closed”。
    ///     </para>
    ///     <para>
    ///         Reads the generation record through the verified container handle: refresh first validates the
    ///         host-controlled boundary and then reads through that same handle. Missing and untrusted are returned as
    ///         statuses so callers can distinguish “current-generation reseed” from “unknown source, fail closed”.
    ///     </para>
    /// </summary>
    private static bool TryReadManagedGenerationRecord(
        SafeFileHandle                                   containerHandle,
        string                                           normalizedHome,
        string                                           containerPath,
        SandboxRuntimeTempSlotIdentity                   containerIdentity,
        SandboxManagedNuGetScratchContainerAclSpec       containerSpec,
        bool                                             requireContainerBoundary,
        out SandboxManagedScratchGenerationRecordReadResult? recordRead,
        out string?                                      problem)
    {
        recordRead = null;
        var recordSecurity = SandboxManagedScratchGenerationRecordStore.BuildRecordSecurity(containerSpec);
        if (requireContainerBoundary &&
            !TryReadScratchContainerSharedPrincipals(containerHandle, containerPath, containerSpec,
                                                     out _, out var boundaryProblem))
        {
            problem = $"{containerPath}: the managed NuGet scratch container security boundary could not be " +
                      $"established from the validated handle; no generation record was read and all ACLs were " +
                      $"left untouched ({boundaryProblem ?? "unknown structural or principal mismatch"}).";
            return false;
        }

        recordRead = SandboxManagedScratchGenerationRecordStore.TryRead(
            containerHandle, containerPath, normalizedHome, containerIdentity, recordSecurity);
        problem = null;
        return true;
    }

    /// <summary>
    ///     <para>
    ///         准备迁移意图并持久化发生变化的记录。越界、不可信或写入失败时返回原因。刷新端缺失记录时独立验证
    ///         全部现存 key 后补写。ACL 改写方还须确认当前调用已成功持久化该意图。
    ///     </para>
    ///     <para>
    ///         Prepares the migration intent and persists changed records. An out-of-bounds advance, an untrusted
    ///         record, or a write failure returns a reason. Refresh verifies every existing key before reseeding a
    ///         missing record. ACL writers must also confirm persistence within the current call.
    ///     </para>
    /// </summary>
    private static GenerationRecordMigrationContext? TryPrepareGenerationRecordMigration(
        SafeFileHandle                                   containerHandle,
        string                                           normalizedHome,
        string                                           containerPath,
        SandboxRuntimeTempSlotIdentity                   containerIdentity,
        SandboxManagedNuGetScratchContainerAclSpec       containerSpec,
        SandboxManagedScratchGenerationRecordReadResult? recordRead,
        IReadOnlyList<SecurityIdentifier>                sharedSids,
        bool                                             allowMissingRecord,
        out string?                                      problem)
    {
        var recordPath     = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(containerPath);
        var recordSecurity = SandboxManagedScratchGenerationRecordStore.BuildRecordSecurity(containerSpec);
        var effectiveRead = recordRead ?? SandboxManagedScratchGenerationRecordStore.TryRead(
            containerHandle, containerPath, normalizedHome, containerIdentity, recordSecurity);
        if (effectiveRead.Status == SandboxManagedScratchGenerationRecordStatus.Untrusted)
        {
            problem = $"{recordPath}: the trusted generation record is untrusted " +
                      $"({effectiveRead.Reason ?? "unknown reason"}); the container and key ACLs were left untouched " +
                      "(fail closed).";
            return null;
        }
        if (effectiveRead.Status == SandboxManagedScratchGenerationRecordStatus.Missing && !allowMissingRecord)
        {
            problem = $"{recordPath}: the trusted generation record does not exist; the container and key ACLs were " +
                      "left untouched (fail closed).";
            return null;
        }

        if (!SandboxManagedScratchGenerationRecordStore.TryBuildNext(
                effectiveRead.Status == SandboxManagedScratchGenerationRecordStatus.Valid ? effectiveRead.Record : null,
                normalizedHome, containerIdentity, sharedSids,
                out var next, out var advanceFailure))
        {
            problem = $"{recordPath}: the generation record cannot be advanced ({advanceFailure}); the container " +
                      "and key ACLs were left untouched (fail closed).";
            return null;
        }

        bool intentPersisted;
        try
        {
            intentPersisted = SandboxManagedScratchGenerationRecordStore.WriteIfChanged(
                containerHandle, containerPath, normalizedHome, containerIdentity, next!, recordSecurity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
                                       InvalidDataException or ArgumentException)
        {
            problem = $"{recordPath}: the migration intent could not be persisted " +
                      $"({ex.GetType().Name}): {ex.Message}; the container and key ACLs were left untouched.";
            return null;
        }

        problem = null;
        return new GenerationRecordMigrationContext(
            normalizedHome, containerPath, recordPath, containerIdentity, recordSecurity, next!,
            next!.MigrationIntentGeneration, next.MigrationIntentSharedGroupSids?.ToArray())
        {
            IntentPersisted = intentPersisted
        };
    }

    private static void PersistGenerationRecordBeforeAclRewrite(
        SafeFileHandle containerHandle, GenerationRecordMigrationContext context)
    {
        if (context.IntentPersisted) return;

        try
        {
            // 已读的相同意图可能来自上次替换成功、刷新失败的写入，改写 ACL 前仍需持久化。
            SandboxManagedScratchGenerationRecordStore.WriteIfChanged(
                containerHandle, context.ContainerPath, context.NormalizedHome, context.ContainerIdentity,
                context.NextRecord, context.RecordSecurity, forcePersistence: true);
            context.IntentPersisted = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
                                       InvalidDataException or ArgumentException)
        {
            throw new SandboxManagedNuGetScratchException(
                context.RecordPath, [$"the migration intent could not be persisted ({ex.GetType().Name}): {ex.Message}"],
                ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         在 ACL 改写成功后提交 completion 证据；仍有迁移失败、枚举截断或提交写入失败时保持 intent 不动，
    ///         让下一次刷新继续按同一已证明历史代重试。
    ///     </para>
    ///     <para>
    ///         Commits completion evidence after ACL rewrites succeed; while any migration failure, enumeration
    ///         truncation, or commit-write failure remains, the intent stays untouched so the next refresh can retry
    ///         from the same proven history generation.
    ///     </para>
    /// </summary>
    private static void TryCompleteGenerationRecordMigration(
        SafeFileHandle                       containerHandle,
        GenerationRecordMigrationContext     context,
        bool                                 migrationBlocked,
        ICollection<string>                  problems)
    {
        if (migrationBlocked || context.SourceGeneration is not { } sourceGeneration ||
            context.SourceSharedSids is not { } sourceSids)
            return;

        try
        {
            var completed = SandboxManagedScratchGenerationRecordStore.MarkMigrationCompleted(
                context.NextRecord, sourceGeneration, sourceSids);
            SandboxManagedScratchGenerationRecordStore.WriteIfChanged(
                containerHandle, context.ContainerPath, context.NormalizedHome, context.ContainerIdentity,
                completed, context.RecordSecurity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
                                       InvalidDataException or ArgumentException)
        {
            problems.Add($"{context.RecordPath}: the migration completion could not be recorded " +
                         $"({ex.GetType().Name}): {ex.Message}; the recorded intent remains available for retry.");
        }
    }

    /// <summary>
    ///     <para>
    ///         按规范 key 合并刷新枚举结果：实际磁盘名保留用于打开句柄，规范小写 key 用于派生 SID 与判重；同一
    ///         规范 key 出现大小写变体时报告歧义，不猜测应迁移哪一个目录。
    ///     </para>
    ///     <para>
    ///         Merges refresh enumeration by canonical key: the actual on-disk name is kept for opening the handle,
    ///         while the lowercase canonical key derives SIDs and de-duplicates entries. Case variants of one
    ///         canonical key are reported as ambiguity rather than guessing which directory to migrate.
    ///     </para>
    /// </summary>
    private static Dictionary<string, string> CanonicalizeRefreshedKeyNames(
        IReadOnlyList<string> names, string containerPath, ICollection<string> problems)
    {
        var canonicalToActual = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!SandboxManagedNuGetScratchLayout.TryCanonicalKey(name, out var canonical)) continue;

            if (canonicalToActual.TryGetValue(canonical, out var existing))
            {
                problems.Add($"managed NuGet scratch key directories '{Path.Combine(containerPath, existing)}' and " +
                             $"'{Path.Combine(containerPath, name)}' are case variants of key '{canonical}'; " +
                             "the ambiguity cannot be migrated and the refresh stays incomplete (fail closed).");
                continue;
            }

            canonicalToActual.Add(canonical, name);
        }

        return canonicalToActual;
    }

    /// <summary>
    ///     <para>
    ///         记录缺失时的兼容路径：只在容器与全部现存 key 都通过同一受管句柄链验证为当前代、且没有任何骨架或异常
    ///         时补写第 1 代空历史记录；实际写入前再用同一句柄边界确认记录仍为 Missing，避免覆盖并发出现的 Valid
    ///         或不可信记录。旧代、骨架、枚举截断或其他异常一律保持原 ACL 且不补写，作为问题 fail-closed。
    ///     </para>
    ///     <para>
    ///         Compatibility path for a missing record: reseeds generation 1 with empty history only when the container
    ///         and every existing key are proven current through the same managed handle chain, with no skeleton or
    ///         anomaly; before the actual write it re-reads through that same handle boundary to confirm the record is
    ///         still missing, so a concurrent valid or untrusted record is never overwritten. An old generation,
    ///         skeleton, truncated enumeration, or any other anomaly preserves every ACL and leaves the record
    ///         unwritten, failing closed with a problem.
    ///     </para>
    /// </summary>
    private static SandboxManagedNuGetScratchRefreshResult RefreshForMissingGenerationRecord(
        string                               keyDirectory,
        SandboxManagedNuGetScratchAclSpec    spec,
        SafeFileHandle                       containerHandle,
        string                               containerPath,
        SandboxRuntimeTempSlotIdentity       containerIdentity,
        string                               normalizedHome,
        List<string>                         problems,
        CancellationToken                    cancellationToken)
    {
        var (key, _)     = SandboxManagedNuGetScratchLayout.RequireKeyDirectory(keyDirectory);
        var containerSpec = spec.ToContainerSpec();
        var recordPath    = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(containerPath);
        var allCurrent    = true;
        try
        {
            SandboxManagedNuGetScratchContract.ValidateContainerHandle(containerHandle, containerPath, containerSpec);
        }
        catch (SandboxManagedNuGetScratchException ex)
        {
            problems.AddRange(ex.Problems.Select(problem => $"{containerPath}: {problem}"));
            allCurrent = false;
        }

        var enumeratedEntries = 0;
        List<string> names;
        bool         truncated;
        try
        {
            (names, truncated) = SandboxRuntimeTempSlotNative.EnumerateChildNames(
                containerHandle, containerPath, MaximumRefreshEntries, ref enumeratedEntries, cancellationToken);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or PlatformNotSupportedException)
        {
            problems.Add($"the managed NuGet scratch container '{containerPath}' could not be enumerated: {ex.Message}");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }

        if (truncated)
        {
            problems.Add($"the managed NuGet scratch container '{containerPath}' holds more than " +
                         $"{MaximumRefreshEntries} entries; the missing record cannot be reseeded without verifying " +
                         "every key directory.");
            allCurrent = false;
        }

        var enumeratedNames = RefreshKeyNamesTransformForTests?.Invoke(names) ?? names;
        var keyNames = CanonicalizeRefreshedKeyNames(enumeratedNames, containerPath, problems);
        SandboxManagedNuGetScratch? current = null;
        foreach (var (canonicalKey, name) in keyNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var childPath = Path.Combine(containerPath, name);
            var childSpec = SandboxManagedNuGetScratchAclSpec.Create(
                spec.HostOwner, spec.ManagementSids, spec.SandboxSharedSids, spec.SandboxAccountSids,
                SandboxManagedNuGetScratchLayout.CapabilitySid(canonicalKey));
            SafeFileHandle? childHandle = null;
            try
            {
                childHandle = SandboxRuntimeTempSlotNative.OpenChild(
                    containerHandle, name, InitAccess, out var openError,
                    SandboxRuntimeTempSlotNative.FileShareReadWrite);
                if (childHandle is null)
                {
                    problems.Add($"managed NuGet scratch key '{childPath}' could not be opened " +
                                 $"(Win32 error {openError}); the missing record was not reseeded.");
                    allCurrent = false;
                    continue;
                }

                SandboxRuntimeTempSlotNative.RequireDirectory(childHandle, childPath, out _);
                var identity = SandboxRuntimeTempSlotIdentity.Capture(childHandle, childPath);
                try
                {
                    SandboxManagedNuGetScratchContract.ValidateRootHandle(childHandle, childPath, childSpec, identity);
                }
                catch (SandboxManagedNuGetScratchException ex)
                {
                    problems.AddRange(ex.Problems.Select(problem => $"{childPath}: {problem}"));
                    allCurrent = false;
                    continue;
                }

                if (string.Equals(canonicalKey, key, StringComparison.Ordinal))
                    current = new SandboxManagedNuGetScratch(childPath, identity, containerPath,
                                                             childSpec.CapabilitySid, childSpec);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidDataException or ArgumentException
                                           or SandboxManagedNuGetScratchException)
            {
                problems.Add($"{childPath}: {ex.Message}");
                allCurrent = false;
            }
            finally
            {
                childHandle?.Dispose();
            }
        }

        if (!allCurrent || problems.Count > 0)
        {
            problems.Add($"{recordPath}: the generation record does not exist and was not reseeded because the " +
                         "current generation could not be proven on this home and container.");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }

        // 校验期间另一端可能已补写记录：实际写入前用同一容器句柄与受控边界再读一次，绝不覆盖 Valid/Untrusted。
        try
        {
            MissingRecordReseedProbeForTests?.Invoke();
            if (!TryReadManagedGenerationRecord(containerHandle, normalizedHome, containerPath, containerIdentity,
                                                containerSpec, requireContainerBoundary: true,
                                                out var rechecked, out var recheckProblem) ||
                rechecked is null)
            {
                problems.Add($"{recordPath}: the generation record could not be re-read before reseeding " +
                             $"({recheckProblem ?? "no result returned"}); no record or ACL was changed.");
                return new SandboxManagedNuGetScratchRefreshResult(null, problems);
            }
            if (rechecked.Status != SandboxManagedScratchGenerationRecordStatus.Missing)
            {
                problems.Add($"{recordPath}: the generation record changed to {rechecked.Status} before reseeding; " +
                             "the existing record and all ACLs were left untouched.");
                return new SandboxManagedNuGetScratchRefreshResult(null, problems);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
                                       InvalidDataException or ArgumentException or InvalidOperationException)
        {
            problems.Add($"{recordPath}: the generation record re-check before reseeding failed " +
                         $"({ex.GetType().Name}): {ex.Message}; no record or ACL was changed.");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }

        // 仅恢复当前状态：BuildNext(null, ...) 的 history/intent/completion 全为空，不授予任何旧代迁移能力。
        var seed = SandboxManagedScratchGenerationRecordStore.BuildNext(
            null, normalizedHome, containerIdentity, spec.SandboxSharedSids);
        try
        {
            var recordSecurity = SandboxManagedScratchGenerationRecordStore.BuildRecordSecurity(containerSpec);
            SandboxManagedScratchGenerationRecordStore.WriteIfChanged(
                containerHandle, containerPath, normalizedHome, containerIdentity, seed, recordSecurity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
                                       InvalidDataException or ArgumentException)
        {
            problems.Add($"{recordPath}: the empty-history generation record could not be reseeded " +
                         $"({ex.GetType().Name}): {ex.Message}; no ACL was changed.");
        }

        return new SandboxManagedNuGetScratchRefreshResult(current, problems);
    }

    /// <summary>
    ///     <para>
    ///         执行期在 spawn 前确保 key 目录存在且符合含主体的完整契约：先只读校验；只有当前 DACL 精确匹配组合期
    ///         宿主专用骨架时才在原地补齐为主体感知模板并复验，其他任何不符都 fail-closed。
    ///         <paramref name="spawnCapabilitySids" /> 是本次 spawn 实际携带的完整 <c>cap_sids</c>（按 spawn 顺序，
    ///         不含账户 SID），校验用它构造模拟令牌的第二轮，使磁盘契约核对的就是真实令牌；
    ///         <paramref name="requireWritable" /> 决定该轮必须可写还是必须零写。返回的目录身份与最终路径供本次
    ///         spawn 前的后续校验复用。调用方必须持有该 home 的拒读刷新门，骨架 ACL 改写前先持久化迁移意图。
    ///     </para>
    ///     <para>
    ///         Ensures before spawn that the key directory exists and satisfies the full principal-aware contract:
    ///         it first validates read-only; only a DACL exactly matching the composition-time host-only skeleton is
    ///         repaired in place to the principal-aware template and re-validated, while any other mismatch fails
    ///         closed. <paramref name="spawnCapabilitySids" /> is the complete <c>cap_sids</c> this spawn actually
    ///         carries (in spawn order, excluding account SIDs) and forms the simulated token's second round, so the
    ///         on-disk contract is checked against the real token; <paramref name="requireWritable" /> selects whether
    ///         that round must write or must stay zero-write. The returned identity and final path feed the remaining
    ///         pre-spawn validation. Callers must hold the deny-read refresh gate for this home. An execution that
    ///         repairs a skeleton persists the migration intent before rewriting its ACL.
    ///     </para>
    /// </summary>
    /// <param name="verifyRepairPrincipals">
    ///     <para>仅需补齐骨架时，在持有 home 门期间复核当前部署主体。失败时保留记录及 ACL。</para>
    ///     <para>Rechecks the deployed principals under the home gate when repairing a skeleton. A failure preserves the record and ACLs.</para>
    /// </param>
    internal static SandboxManagedNuGetScratch EnsureForExecution(
        string keyDirectory, SandboxManagedNuGetScratchAclSpec spec,
        IReadOnlyList<SecurityIdentifier> spawnCapabilitySids, bool requireWritable = true,
        Action? verifyRepairPrincipals = null)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spawnCapabilitySids);
        var (key, capabilitySid) = SandboxManagedNuGetScratchLayout.RequireKeyDirectory(keyDirectory);
        if (!string.Equals(capabilitySid.Value, spec.CapabilitySid.Value, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"The managed NuGet scratch capability SID '{spec.CapabilitySid.Value}' does not match the " +
                $"deterministic SID for key '{key}'.", nameof(spec));

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(keyDirectory));
        var containerPath = Path.GetDirectoryName(fullPath)!;
        var homePath = Path.GetDirectoryName(containerPath)!;
        using var homeHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
            homePath, SandboxRuntimeTempSlotNative.FileTraverse | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.Synchronize, SandboxRuntimeTempSlotNative.FileShareReadWrite,
            "sandbox home", openReparsePoint: false);
        SandboxRuntimeTempSlotNative.RequireDirectory(homeHandle, homePath, out _);
        using var containerHandle = OpenExecutionContainer(homeHandle, containerPath);
        // 容器与 key 同属宿主独管资产：spawn 前必须确认它是真实目录（不是文件或重解析点）且 DACL/owner
        // 仍符合当前模板；只有组合期留下的宿主专用骨架允许就地补齐，其余任何异常一律拒绝启动。
        var containerIdentity = RequireScratchContainer(containerHandle, containerPath);

        var containerSpec = spec.ToContainerSpec();
        var repairContainer = RequiresContainerAclRepair(containerHandle, containerPath, containerSpec);

        using var keyHandle = SandboxRuntimeTempSlotNative.OpenChild(
            containerHandle, key, InitAccess, out var openError,
            SandboxRuntimeTempSlotNative.FileShareReadWrite)
            ?? throw new SandboxManagedNuGetScratchException(
                fullPath, [$"key directory: cannot open under the managed NuGet scratch container (Win32 error {openError})"]);
        SandboxRuntimeTempSlotNative.RequireDirectory(keyHandle, fullPath, out _);
        var identity = SandboxRuntimeTempSlotIdentity.Capture(keyHandle, fullPath);

        var repairKey = false;
        try
        {
            SandboxManagedNuGetScratchContract.ValidateRootHandle(keyHandle, fullPath, spec, identity,
                                                                  spawnCapabilitySids, requireWritable);
        }
        catch (SandboxManagedNuGetScratchException fullContractFailure)
        {
            if (spec.SandboxSharedSids.Count == 0) throw;

            var hostOnlySpec = SandboxManagedNuGetScratchAclSpec.Create(
                spec.HostOwner, spec.ManagementSids, [], [], spec.CapabilitySid);
            try
            {
                SandboxManagedNuGetScratchContract.ValidateRootHandle(keyHandle, fullPath, hostOnlySpec, identity);
            }
            catch (SandboxManagedNuGetScratchException)
            {
                throw fullContractFailure;
            }

            repairKey = true;
        }

        var resolvedHome = SandboxFinalPathResolver.TryReadFinalPath(homeHandle);
        if (string.IsNullOrWhiteSpace(resolvedHome))
            throw new SandboxManagedNuGetScratchException(homePath, ["cannot resolve the pinned sandbox home"]);

        var normalizedHome = SandboxManagedScratchGenerationRecordStore.NormalizeCanonicalHome(resolvedHome);
        var recordSecurity = SandboxManagedScratchGenerationRecordStore.BuildRecordSecurity(containerSpec);
        var recordRead = SandboxManagedScratchGenerationRecordStore.TryRead(
            containerHandle, containerPath, normalizedHome, containerIdentity, recordSecurity);
        var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(containerPath);
        if (recordRead.Status == SandboxManagedScratchGenerationRecordStatus.Untrusted)
            throw new SandboxManagedNuGetScratchException(recordPath,
                [$"the generation record is untrusted ({recordRead.Reason}); the ACLs were left untouched"]);

        var scratch = new SandboxManagedNuGetScratch(fullPath, identity, containerPath, spec.CapabilitySid, spec);
        if (!repairContainer && !repairKey) return scratch;

        verifyRepairPrincipals?.Invoke();
        var migration = TryPrepareGenerationRecordMigration(
            containerHandle, normalizedHome, containerPath, containerIdentity, containerSpec,
            recordRead, spec.SandboxSharedSids, allowMissingRecord: true, out var migrationProblem);
        if (migration is null)
            throw new SandboxManagedNuGetScratchException(recordPath, [migrationProblem!]);

        PersistGenerationRecordBeforeAclRewrite(containerHandle, migration);
        if (repairContainer)
        {
            SandboxDiagnosticLog.Event("managed-nuget-scratch", $"container-skeleton-repaired path='{containerPath}' " +
                                       $"identity={containerIdentity.FormatForDiagnostics()}");
            SandboxManagedNuGetScratchAcl.ApplyContainerHandle(containerHandle, containerPath, containerSpec);
            SandboxManagedNuGetScratchContract.ValidateContainerHandle(containerHandle, containerPath, containerSpec);
        }

        if (repairKey)
        {
            SandboxManagedNuGetScratchAcl.ApplyKeyHandle(keyHandle, fullPath, spec);
            SandboxManagedNuGetScratchContract.ValidateRootHandle(keyHandle, fullPath, spec, identity,
                                                                  spawnCapabilitySids, requireWritable);
        }

        return scratch;
    }

    /// <summary>
    ///     <para>以宿主管理权限打开受管 scratch 容器目录；失败转换为带容器路径的契约异常。</para>
    ///     <para>
    ///         Opens the managed scratch container with host management access; failures become contract exceptions
    ///         carrying the container path.
    ///     </para>
    /// </summary>
    private static SafeFileHandle OpenExecutionContainer(SafeFileHandle homeHandle, string containerPath)
    {
        const string name = SandboxManagedNuGetScratchLayout.ContainerDirectoryName;
        var handle = SandboxRuntimeTempSlotNative.OpenChild(homeHandle, name, InitAccess, out var error);
        if (handle is not null) return handle;

        // 联接点可能拒绝管理访问。只在原父句柄下读取属性以报告结构问题，之后仍拒绝执行。
        using var probe = SandboxRuntimeTempSlotNative.OpenChild(
            homeHandle, name, SandboxRuntimeTempSlotNative.FileReadAttributes | SandboxRuntimeTempSlotNative.Synchronize,
            out _);
        if (probe is not null && SandboxRuntimeTempSlotNative.TryGetFileInformation(probe, out var info, out _) &&
            (info.FileAttributes & SandboxRuntimeTempSlotNative.AttributeReparsePoint) != 0)
            throw new SandboxManagedNuGetScratchException(containerPath,
                ["container: the directory beneath the pinned home is a reparse point"]);

        throw new SandboxManagedNuGetScratchException(
            containerPath, [$"container: cannot open the directory beneath the pinned home (Win32 error {error})"]);
    }

    /// <summary>
    ///     <para>
    ///         要求容器句柄指向真实目录（拒绝普通文件与重解析点）并捕获其 128 位身份；失败转换为契约异常。
    ///     </para>
    ///     <para>
    ///         Requires the container handle to point at a real directory (rejecting regular files and reparse
    ///         points) and captures its 128-bit identity; failures become contract exceptions.
    ///     </para>
    /// </summary>
    private static SandboxRuntimeTempSlotIdentity RequireScratchContainer(
        SafeFileHandle containerHandle, string containerPath)
    {
        try
        {
            SandboxRuntimeTempSlotNative.RequireDirectory(containerHandle, containerPath, out _);
            return SandboxRuntimeTempSlotIdentity.Capture(containerHandle, containerPath);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
        {
            throw new SandboxManagedNuGetScratchException(containerPath, [$"container: {ex.Message}"], ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         provisioning 完成后对整棵受管 scratch 的受控刷新：先用已验证容器句柄确认宿主受控边界，再从同一句柄
    ///         读取绑定本 home 与容器 128 位身份的可信记录；任何 ACL 改写之前先落迁移 intent，越界、记录来源不明或
    ///         intent 落盘失败都保持原 ACL 并计为问题。记录缺失单独处理：只有容器与全部现存 key 都严格校验为当前代
    ///         时才补写第 1 代空历史且不报问题，不授予迁移能力；其他形态保持 ACL 与记录并 fail-closed。之后按当前模板
    ///         复核容器与全部合法 key：当前代不动，宿主专用骨架允许补齐，其他旧代 DACL 只有记录证明观测主体恰等于
    ///         某条历史代时才就地重建。成功后再提交完成态；部分迁移、枚举截断或完成态写失败都保留 intent 供重试。
    ///         其他异常形态同样不修改并计为问题，调用方 key 不存在时不新建。所有问题（含枚举失败）聚合在返回值中。
    ///     </para>
    ///     <para>
    ///         Controlled refresh of the whole managed scratch after provisioning: it first validates the
    ///         host-controlled boundary through the verified container handle and reads a trusted record bound to this
    ///         home and the container's 128-bit identity through that same handle; the migration intent is persisted
    ///         before any ACL rewrite, while an out-of-bounds advance, an unknown record source, or a failed intent
    ///         write preserves every ACL and records a problem. A missing record is handled separately: generation 1 with
    ///         empty history is reseeded without a problem only when the container and every existing key strictly
    ///         validate as current, granting no migration capability; every other shape fails closed with ACLs and record
    ///         untouched. The container and every valid key are then re-checked: the current generation is untouched,
    ///         the host-only skeleton may be completed, and any other old-generation DACL is rebuilt only when the record
    ///         proves the observed principals match a history entry. Completion is committed only after success; a
    ///         partial migration, truncated enumeration, or failed completion write retains the intent for retry. Every
    ///         other anomaly is likewise untouched and reported, and a missing caller key is never created. All problems,
    ///         enumeration failures included, are aggregated in the result.
    ///     </para>
    /// </summary>
    /// <param name="keyDirectory">
    ///     <para>ACL 管理的派生 key 目录；归属声明键仍由生效包缓存根派生，不从该目录名反推。</para>
    ///     <para>
    ///         The ACL-managed derived key directory; the ownership key still derives from the effective package cache
    ///         root and is never inferred from this directory name.
    ///     </para>
    /// </param>
    /// <param name="nugetPackagesRoot">
    ///     <para>生效包缓存根；提供 <paramref name="effectiveScratchRoot" /> 时必填。</para>
    ///     <para>
    ///         The effective package cache root; required when <paramref name="effectiveScratchRoot" /> is supplied.
    ///     </para>
    /// </param>
    /// <param name="effectiveScratchRoot">
    ///     <para>实际传给 NuGet 的 scratch 根；提供时声明走 <see cref="ClaimCompositionBindings" /> 原子绑定。</para>
    ///     <para>
    ///         The scratch root actually delivered to NuGet; when supplied, ownership goes through
    ///         <see cref="ClaimCompositionBindings" /> for an atomic binding.
    ///     </para>
    /// </param>
    /// <param name="effectiveHttpCacheRoot">
    ///     <para>生效共享 HTTP 缓存根；与包缓存和 scratch 一起绑定。</para>
    ///     <para>The effective shared HTTP cache root, bound together with the package cache and scratch.</para>
    /// </param>
    internal static SandboxManagedNuGetScratchRefreshResult RefreshForProvisioning(
        string sandboxHome, string keyDirectory, SandboxManagedNuGetScratchAclSpec spec,
        CancellationToken cancellationToken,
        string? nugetPackagesRoot = null, string? effectiveScratchRoot = null,
        string? effectiveHttpCacheRoot = null, bool ownershipAlreadyClaimed = false)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyDirectory);
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        var containerPath = SandboxManagedNuGetScratchLayout.ContainerDirectory(sandboxHome);
        var (key, _)      = SandboxManagedNuGetScratchLayout.RequireKeyDirectory(keyDirectory);
        var fullKeyPath   = Path.TrimEndingDirectorySeparator(Path.GetFullPath(keyDirectory));
        if (!string.Equals(Path.GetDirectoryName(fullKeyPath), containerPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"The managed NuGet scratch key directory '{keyDirectory}' must live directly under this home's " +
                $"container '{containerPath}'.", nameof(keyDirectory));
        RequireSpecMatchesKey(spec, key, containerPath);

        var problems = new List<string>();
        var fullHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxHome));
        if (!Directory.Exists(fullHome))
        {
            problems.Add($"managed NuGet scratch home '{fullHome}' does not exist; the scratch DACL cannot be " +
                         "refreshed before provisioning completes.");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }

        try
        {
            // 有效绑定由调用方带过来时提交结构化声明，避免 provisioning 把组合期声明降级成 home-only；
            // 未提供时保留旧入口的兼容声明。旧的单行声明只在 scratch 可证明为确定性派生目录时承接。
            if (!ownershipAlreadyClaimed)
            {
                if (effectiveScratchRoot is null)
                    SandboxManagedNuGetScratchOwnership.Claim(key, sandboxHome, cancellationToken: cancellationToken);
                else
                {
                    if (string.IsNullOrWhiteSpace(nugetPackagesRoot))
                        throw new ArgumentException(
                            "The effective NUGET_PACKAGES root is required when provisioning claims composition bindings.",
                            nameof(nugetPackagesRoot));
                    SandboxManagedNuGetScratchOwnership.ClaimCompositionBindings(
                        key, sandboxHome, nugetPackagesRoot, effectiveScratchRoot, effectiveHttpCacheRoot,
                        cancellationToken: cancellationToken);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 归属冲突或声明不可读时直接 fail-closed：不改写任何容器或 key DACL，问题原样上抛给就绪检查。
            problems.Add($"managed NuGet scratch ownership for cache key '{key}' could not be claimed: {ex.Message}");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }

        // 容器由组合期创建；尚未创建时没有可刷新的 DACL，既不新建容器，也不把它误报成刷新失败。
        // 但容器路径若已被普通文件或重解析点占据，则必须作为问题上报，绝不能当作"尚未创建"而静默成功。
        if (!Directory.Exists(containerPath))
        {
            if (File.Exists(containerPath) || new FileInfo(containerPath).LinkTarget is not null)
                problems.Add($"the managed NuGet scratch container '{containerPath}' is not a directory; refusing to " +
                             "refresh a scratch that has been replaced.");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }

        SafeFileHandle containerHandle;
        SafeFileHandle? unownedContainerHandle = null;
        try
        {
            unownedContainerHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
                containerPath, InitAccess | SandboxRuntimeTempSlotNative.FileListDirectory,
                SandboxRuntimeTempSlotNative.FileShareReadWrite, "managed NuGet scratch container");
            SandboxRuntimeTempSlotNative.RequireDirectory(unownedContainerHandle, containerPath, out _);
            containerHandle = unownedContainerHandle;
            unownedContainerHandle = null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
        {
            // 容器无法打开或不是普通目录：枚举与迁移都无从进行，按具体路径与原因聚合上报。
            problems.Add($"the managed NuGet scratch container '{containerPath}' could not be opened for refresh: " +
                         ex.Message);
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }
        finally
        {
            unownedContainerHandle?.Dispose();
        }

        using var containerLease = containerHandle;
        var containerSpec = spec.ToContainerSpec();
        SandboxRuntimeTempSlotIdentity containerIdentity;
        try
        {
            containerIdentity = SandboxRuntimeTempSlotIdentity.Capture(containerHandle, containerPath);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
        {
            // 容器身份无法捕获时，旧代迁移与记录绑定都不可证明：不修改任何 DACL，按具体路径上报。
            problems.Add($"the managed NuGet scratch container '{containerPath}' identity could not be captured: " +
                         ex.Message);
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }

        var normalizedHome = SandboxManagedScratchGenerationRecordStore.NormalizeHome(fullHome);
        var recordPath     = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(containerPath);
        var migrationBlocked = false;
        // 记录是迁移的唯一证明：先按容器句柄确认宿主受控边界并读同一句柄的记录；不可信一律 fail-closed，
        // 缺失则在严格证明整棵 scratch 均为当前代后才补写空历史，绝不授予旧代迁移能力。
        if (!TryReadManagedGenerationRecord(containerHandle, normalizedHome, containerPath, containerIdentity,
                                            containerSpec, requireContainerBoundary: true,
                                            out var recordRead, out var recordReadProblem))
        {
            problems.Add(recordReadProblem ?? $"{recordPath}: the generation record could not be read.");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }
        if (recordRead is null)
        {
            problems.Add($"{recordPath}: the generation record read returned no result.");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }
        if (recordRead.Status == SandboxManagedScratchGenerationRecordStatus.Untrusted)
        {
            problems.Add($"{recordPath}: the trusted generation record is untrusted " +
                         $"({recordRead.Reason ?? "unknown reason"}); the container and key ACLs were left untouched " +
                         "(fail closed).");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }
        if (recordRead.Status == SandboxManagedScratchGenerationRecordStatus.Missing)
            return RefreshForMissingGenerationRecord(keyDirectory, spec, containerHandle, containerPath,
                                                     containerIdentity, normalizedHome, problems,
                                                     cancellationToken);

        var migration = TryPrepareGenerationRecordMigration(
            containerHandle, normalizedHome, containerPath, containerIdentity, containerSpec,
            recordRead, spec.SandboxSharedSids, allowMissingRecord: false, out var prepareProblem);
        if (migration is null)
        {
            problems.Add(prepareProblem ?? $"{recordPath}: the generation migration could not be prepared.");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }

        var nextRecord = migration.NextRecord;

        bool TryPersistIntentBeforeRewrite()
        {
            try
            {
                PersistGenerationRecordBeforeAclRewrite(containerHandle, migration);
                return true;
            }
            catch (SandboxManagedNuGetScratchException ex)
            {
                problems.AddRange(ex.Problems.Select(problem => $"{ex.Path}: {problem}"));
                return false;
            }
        }

        try
        {
            SandboxManagedNuGetScratchContract.ValidateContainerHandle(containerHandle, containerPath, containerSpec);
        }
        catch (SandboxManagedNuGetScratchException containerFailure)
        {
            if (!TryReadScratchContainerSharedPrincipals(containerHandle, containerPath, containerSpec,
                                                         out var observedShared, out var containerBoundaryProblem))
            {
                // 结构、owner、deny 或白名单不通过：既不是骨架也不是可证明旧代，保持原样。
                problems.AddRange(containerFailure.Problems.Select(problem => $"{containerPath}: {problem}"));
                problems.Add($"{containerPath}: the container could not be classified as a managed DACL " +
                             $"({containerBoundaryProblem ?? "unknown structural or principal mismatch"}); " +
                             "the ACL was left untouched.");
                migrationBlocked = true;
            }
            else if (observedShared.Length == 0)
            {
                if (!TryPersistIntentBeforeRewrite())
                    return new SandboxManagedNuGetScratchRefreshResult(null, problems);

                try
                {
                    SandboxDiagnosticLog.Event("managed-nuget-scratch",
                                               $"container-dacl-rebuilt path='{containerPath}' generation=skeleton");
                    SandboxManagedNuGetScratchAcl.ApplyContainerHandle(containerHandle, containerPath, containerSpec);
                    SandboxManagedNuGetScratchContract.ValidateContainerHandle(containerHandle, containerPath,
                                                                               containerSpec);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidDataException or ArgumentException
                                               or SandboxManagedNuGetScratchException)
                {
                    // 容器重建失败只记为该容器的问题：key 枚举与逐 key 复核仍继续，其问题一并聚合进就绪结果。
                    problems.Add($"{containerPath}: the managed NuGet scratch container DACL rebuild failed " +
                                 $"({ex.GetType().Name}): {ex.Message}");
                    migrationBlocked = true;
                }
            }
            else if (RequireRecordedPreviousGeneration(nextRecord, observedShared, containerPath, recordPath,
                                                       out var containerProofKind) is
                     { } containerProofProblem)
            {
                // 非管理主体存在但无记录证明其属于历史代：不猜、不重建，按路径与原因 fail-closed。
                problems.Add(containerProofProblem);
                migrationBlocked = true;
                SandboxDiagnosticLog.Event("managed-nuget-scratch",
                                           $"container-dacl-{containerProofKind} path='{containerPath}' " +
                                           $"observed=[{string.Join(";", observedShared)}] record='{recordPath}' " +
                                           "record-status=valid");
            }
            else
            {
                if (!TryPersistIntentBeforeRewrite())
                    return new SandboxManagedNuGetScratchRefreshResult(null, problems);

                try
                {
                    SandboxDiagnosticLog.Event("managed-nuget-scratch",
                                               $"container-dacl-rebuilt path='{containerPath}' " +
                                               $"generation=recorded-previous observed=[{string.Join(";", observedShared)}]");
                    SandboxManagedNuGetScratchAcl.ApplyContainerHandle(containerHandle, containerPath, containerSpec);
                    SandboxManagedNuGetScratchContract.ValidateContainerHandle(containerHandle, containerPath,
                                                                               containerSpec);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidDataException or ArgumentException
                                               or SandboxManagedNuGetScratchException)
                {
                    problems.Add($"{containerPath}: the managed NuGet scratch container DACL rebuild failed " +
                                 $"({ex.GetType().Name}): {ex.Message}");
                    migrationBlocked = true;
                }
            }
        }

        var enumeratedEntries = 0;
        List<string> names;
        bool         truncated;
        try
        {
            (names, truncated) = SandboxRuntimeTempSlotNative.EnumerateChildNames(
                containerHandle, containerPath, MaximumRefreshEntries, ref enumeratedEntries, cancellationToken);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or PlatformNotSupportedException)
        {
            problems.Add($"the managed NuGet scratch container '{containerPath}' could not be enumerated: {ex.Message}");
            return new SandboxManagedNuGetScratchRefreshResult(null, problems);
        }

        if (truncated)
        {
            problems.Add($"the managed NuGet scratch container '{containerPath}' holds more than " +
                         $"{MaximumRefreshEntries} entries; the refresh stopped early and the remaining key " +
                         "directories were not verified.");
            migrationBlocked = true;
        }

        var enumeratedNames = RefreshKeyNamesTransformForTests?.Invoke(names) ?? names;
        var problemCount    = problems.Count;
        var keyNames        = CanonicalizeRefreshedKeyNames(enumeratedNames, containerPath, problems);
        var keyAmbiguous    = problems.Count > problemCount;
        if (keyAmbiguous) migrationBlocked = true;

        SandboxManagedNuGetScratch? current = null;
        foreach (var (canonicalKey, name) in keyAmbiguous
                                                  ? Enumerable.Empty<KeyValuePair<string, string>>()
                                                  : keyNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var childPath = Path.Combine(containerPath, name);
            var childSpec = SandboxManagedNuGetScratchAclSpec.Create(
                spec.HostOwner, spec.ManagementSids, spec.SandboxSharedSids, spec.SandboxAccountSids,
                SandboxManagedNuGetScratchLayout.CapabilitySid(canonicalKey));
            SafeFileHandle? childHandle = null;
            try
            {
                childHandle = SandboxRuntimeTempSlotNative.OpenChild(
                    containerHandle, name, InitAccess, out var openError,
                    SandboxRuntimeTempSlotNative.FileShareReadWrite);
                if (childHandle is null)
                {
                    problems.Add($"managed NuGet scratch key '{childPath}' could not be opened " +
                                 $"(Win32 error {openError}); it was left untouched.");
                    migrationBlocked = true;
                    continue;
                }

                SandboxRuntimeTempSlotNative.RequireDirectory(childHandle, childPath, out _);
                var identity = SandboxRuntimeTempSlotIdentity.Capture(childHandle, childPath);
                try
                {
                    SandboxManagedNuGetScratchContract.ValidateRootHandle(childHandle, childPath, childSpec, identity);
                }
                catch (SandboxManagedNuGetScratchException keyFailure)
                {
                    if (!TryReadScratchKeySharedPrincipals(childHandle, childPath, childSpec, identity,
                                                           out var observedShared, out var legacyRootDacl))
                    {
                        problems.AddRange(keyFailure.Problems.Select(problem => $"{childPath}: {problem}"));
                        migrationBlocked = true;
                        continue;
                    }
                    if (observedShared.Length > 0 &&
                        !(legacyRootDacl && IsRecordedScratchGroupSet(recordRead.Record!, observedShared)) &&
                        RequireRecordedPreviousGeneration(nextRecord, observedShared, childPath, recordPath,
                                                          out var keyProofKind) is { } keyProofProblem)
                    {
                        problems.Add(keyProofProblem);
                        migrationBlocked = true;
                        SandboxDiagnosticLog.Event("managed-nuget-scratch",
                                                   $"key-dacl-{keyProofKind} path='{childPath}' " +
                                                   $"observed=[{string.Join(";", observedShared)}] " +
                                                   $"record='{recordPath}' record-status=valid");
                        continue;
                    }

                    if (!TryPersistIntentBeforeRewrite())
                        return new SandboxManagedNuGetScratchRefreshResult(null, problems);

                    var repair = legacyRootDacl ? "legacy-root-acl" :
                                 observedShared.Length == 0 ? "skeleton" : "recorded-previous";
                    SandboxDiagnosticLog.Event("managed-nuget-scratch",
                                               $"key-dacl-rebuilt path='{childPath}' source={repair} " +
                                               $"observed=[{string.Join(";", observedShared)}]");
                    SandboxManagedNuGetScratchAcl.ApplyKeyHandle(childHandle, childPath, childSpec);
                    SandboxManagedNuGetScratchContract.ValidateRootHandle(childHandle, childPath, childSpec, identity);
                }

                if (string.Equals(canonicalKey, key, StringComparison.Ordinal))
                    current = new SandboxManagedNuGetScratch(childPath, identity, containerPath,
                                                             childSpec.CapabilitySid, childSpec);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidDataException or ArgumentException
                                           or SandboxManagedNuGetScratchException)
            {
                // 关键约束：异常 DACL / 不明主体 / 目录被替换都不修改，并作为具体问题聚合上报。
                if (ex is SandboxManagedNuGetScratchException scratchFailure)
                    problems.AddRange(scratchFailure.Problems.Select(problem => $"{childPath}: {problem}"));
                else
                    problems.Add($"{childPath}: {ex.Message}");
                migrationBlocked = true;
            }
            finally
            {
                childHandle?.Dispose();
            }
        }

        // intent 已在任何 ACL 改写前落盘；只有容器与全部现存 key 都没有迁移阻塞时才提交完成态。
        // 部分迁移、枚举截断或完成态写失败都保留 intent，下一次刷新仍可从同一已证明历史代重试。
        TryCompleteGenerationRecordMigration(containerHandle, migration, migrationBlocked, problems);
        return new SandboxManagedNuGetScratchRefreshResult(current, problems);
    }

    /// <summary>
    ///     <para>
    ///         provisioning 完成后的受控刷新（严格形态）：调用 <see cref="RefreshForProvisioning" />，存在任何问题或
    ///         调用方 key 目录不存在时抛出带路径与全部问题的异常；成功时返回调用方 key 目录的定义。
    ///     </para>
    ///     <para>
    ///         The strict form of the post-provisioning refresh: calls <see cref="RefreshForProvisioning" /> and throws
    ///         with the path and every problem when anything failed or the caller key directory is missing; a
    ///         successful call returns the caller key-directory definition.
    ///     </para>
    /// </summary>
    internal static SandboxManagedNuGetScratch EnsureForProvisioning(
        string sandboxHome, string keyDirectory, SandboxManagedNuGetScratchAclSpec spec)
    {
        var result = RefreshForProvisioning(sandboxHome, keyDirectory, spec, CancellationToken.None);
        var problems = new List<string>(result.Problems);
        if (result.CurrentKeyDirectory is null && problems.Count == 0)
            problems.Add($"key directory: the managed NuGet scratch key '{keyDirectory}' does not exist; the refresh " +
                         "never creates a missing caller key.");
        if (problems.Count > 0) throw new SandboxManagedNuGetScratchException(keyDirectory, problems);
        return result.CurrentKeyDirectory!;
    }

    private const uint StatusAccess = SandboxRuntimeTempSlotNative.ReadControl        |
                                      SandboxRuntimeTempSlotNative.FileReadAttributes |
                                      SandboxRuntimeTempSlotNative.FileTraverse       |
                                      SandboxRuntimeTempSlotNative.Synchronize;

    /// <summary>
    ///     <para>
    ///         只读分类当前 home 下已有受管 scratch 的 ACL 与代际记录：未创建、当前契约、合法自定义绑定、可由
    ///         provisioning 迁移的旧代、或无法证明的损坏。读取通过已校验的 home/容器句柄链完成，不创建目录、
    ///         不写声明、不改 ACL 或代际记录；只有无法证明的损坏进入问题列表。
    ///     </para>
    ///     <para>
    ///         Read-only classification of the existing managed scratch ACL and generation record for one home:
    ///         not created, current contract, legal custom binding, provisioning-migratable old generation, or
    ///         damaged. Reads follow a validated home/container handle chain; nothing is created, no declaration is
    ///         written, and no ACL or generation record changes. Only damage that cannot be proven enters problems.
    ///     </para>
    /// </summary>
    /// <param name="sandboxHome">
    ///     <para>生效 sandbox home 绝对路径。</para>
    ///     <para>The effective sandbox home absolute path.</para>
    /// </param>
    /// <param name="effectiveScratchRoot">
    ///     <para>过滤后实际下发的 NUGET_SCRATCH；与派生 key 目录不同时按合法自定义覆盖分类。</para>
    ///     <para>
    ///         The filtered NUGET_SCRATCH actually delivered to the sandbox; when it differs from the derived key
    ///         directory it is classified as a legal custom binding.
    ///     </para>
    /// </param>
    /// <param name="cacheKey">
    ///     <para>包缓存归属键，用于定位宿主管理的 ACL key 目录。</para>
    ///     <para>The package cache ownership key locating the host-managed ACL key directory.</para>
    /// </param>
    /// <param name="hasValidOwnerDeclaration">
    ///     <para>调用方已确认归属声明有效；只有有效声明的自定义路径才算合法覆盖。</para>
    ///     <para>
    ///         The caller has confirmed a valid ownership declaration; only a custom path with a valid declaration
    ///         counts as a legal override.
    ///     </para>
    /// </param>
    /// <param name="currentSharedSids">
    ///     <para>当前受管共享组；null 表示尚未解析，不能据此证明旧代 ACL。</para>
    ///     <para>Current managed shared groups; null means they were not resolved and cannot prove an old ACL.</para>
    /// </param>
    internal static SandboxManagedScratchInspection InspectForStatus(
        string                            sandboxHome,
        string                            effectiveScratchRoot,
        string                            cacheKey,
        bool                              hasValidOwnerDeclaration,
        IReadOnlyList<SecurityIdentifier>? currentSharedSids,
        CancellationToken                  cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        ArgumentException.ThrowIfNullOrWhiteSpace(effectiveScratchRoot);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            return new SandboxManagedScratchInspection(
                SandboxManagedScratchInspectionState.NotCreated, [],
                ["当前平台不是 Windows；受管 NUGET_SCRATCH ACL 只读分类不适用。"]);
        if (!SandboxManagedNuGetScratchLayout.TryCanonicalKey(cacheKey, out var key))
            return new SandboxManagedScratchInspection(
                SandboxManagedScratchInspectionState.Damaged,
                [$"the managed NuGet scratch cache key '{cacheKey}' is not canonical; refusing to classify the ACL."], []);

        var problems    = new List<string>();
        var information = new List<string>();
        var home        = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxHome));
        var container   = SandboxManagedNuGetScratchLayout.ContainerDirectory(home);
        var keyPath     = Path.Combine(container, key);
        var effective   = Path.TrimEndingDirectorySeparator(Path.GetFullPath(effectiveScratchRoot));
        var custom      = !string.Equals(keyPath, effective, StringComparison.OrdinalIgnoreCase);

        if (!Directory.Exists(home))
            return new SandboxManagedScratchInspection(
                SandboxManagedScratchInspectionState.NotCreated, [],
                [$"sandbox home '{home}' 尚未创建；受管 NUGET_SCRATCH 按首次 provisioning 信息处理。"]);

        try
        {
            using var homeHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
                home, StatusAccess, SandboxRuntimeTempSlotNative.FileShareAll, "sandbox home",
                openReparsePoint : false);
            SandboxRuntimeTempSlotNative.RequireDirectory(homeHandle, home, out _);
            var resolved = SandboxFinalPathResolver.TryReadFinalPath(homeHandle);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                home      = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
                container = SandboxManagedNuGetScratchLayout.ContainerDirectory(home);
                keyPath   = Path.Combine(container, key);
                custom    = !string.Equals(keyPath, effective, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or IOException or
                                       UnauthorizedAccessException or ArgumentException)
        {
            problems.Add($"the managed NuGet scratch home '{home}' could not be inspected read-only " +
                         $"({ex.GetType().Name}: {ex.Message}); no ACL was changed.");
            return new SandboxManagedScratchInspection(SandboxManagedScratchInspectionState.Damaged, problems,
                                                       information);
        }

        var customBinding = custom && hasValidOwnerDeclaration;
        if (IsBlockedPath(container) || IsBlockedPath(keyPath) || (customBinding && IsBlockedPath(effective)))
        {
            problems.Add($"the managed NuGet scratch path for '{home}' is not a plain directory; refusing to " +
                         "classify a replaced container, key, or custom binding.");
            return new SandboxManagedScratchInspection(SandboxManagedScratchInspectionState.Damaged, problems,
                                                       information);
        }

        var containerExists = Directory.Exists(container);
        var keyExists       = Directory.Exists(keyPath);
        if (!containerExists && !keyExists && !customBinding)
            return new SandboxManagedScratchInspection(
                SandboxManagedScratchInspectionState.NotCreated, [],
                [$"受管 NUGET_SCRATCH '{effective}' 尚未创建；未发现已有 ACL 或代际记录。"]);

        using var identity = WindowsIdentity.GetCurrent();
        var hostUser = identity.User ?? throw new InvalidOperationException("The current process has no user SID.");
        var spec = SandboxManagedNuGetScratchAclSpec.Create(
            hostUser,
            [
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            ],
            currentSharedSids ?? [], [], SandboxManagedNuGetScratchLayout.CapabilitySid(key));

        var states = new List<SandboxManagedScratchInspectionState>();
        SafeFileHandle? containerHandle = null;
        try
        {
            if (containerExists)
            {
                containerHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
                    container, StatusAccess, SandboxRuntimeTempSlotNative.FileShareAll,
                    "managed NuGet scratch container", openReparsePoint : false);
                SandboxRuntimeTempSlotNative.RequireDirectory(containerHandle, container, out _);
                var containerIdentity = SandboxRuntimeTempSlotIdentity.Capture(containerHandle, container);
                var normalizedHome    = SandboxManagedScratchGenerationRecordStore.NormalizeCanonicalHome(home);
                if (!TryReadManagedGenerationRecord(containerHandle, normalizedHome, container, containerIdentity,
                                                    spec.ToContainerSpec(), requireContainerBoundary : false,
                                                    out var recordRead, out var recordProblem))
                {
                    problems.Add(recordProblem ?? $"{container}: the generation record could not be read read-only.");
                    return new SandboxManagedScratchInspection(SandboxManagedScratchInspectionState.Damaged,
                                                               problems, information);
                }

                // 当前 ACL 也不能掩盖不可信记录：损坏记录无法证明任何迁移或当前代，status 必须 fail-closed。
                if (recordRead?.Status == SandboxManagedScratchGenerationRecordStatus.Untrusted)
                {
                    var recordPath = SandboxManagedScratchGenerationRecordStore.ResolveRecordPath(container);
                    problems.Add($"{recordPath}: the generation record is untrusted " +
                                 $"({recordRead.Reason ?? "unknown reason"}); the ACL was left untouched.");
                    return new SandboxManagedScratchInspection(SandboxManagedScratchInspectionState.Damaged,
                                                               problems, information);
                }

                states.Add(InspectContainerState(containerHandle, container, spec.ToContainerSpec(), recordRead,
                                                 currentSharedSids, problems, information));

                if (keyExists)
                    states.Add(InspectKeyState(containerHandle, key, keyPath, spec, recordRead,
                                               currentSharedSids, problems, information, cancellationToken));
            }
            else if (keyExists)
            {
                problems.Add($"{keyPath}: a managed NuGet scratch key exists without its container '{container}'.");
                return new SandboxManagedScratchInspection(SandboxManagedScratchInspectionState.Damaged,
                                                           problems, information);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or IOException or
                                       UnauthorizedAccessException or ArgumentException or
                                       SandboxManagedNuGetScratchException)
        {
            problems.Add($"the managed NuGet scratch under '{container}' could not be inspected read-only " +
                         $"({ex.GetType().Name}: {ex.Message}); no ACL was changed.");
            return new SandboxManagedScratchInspection(SandboxManagedScratchInspectionState.Damaged, problems,
                                                       information);
        }
        finally
        {
            containerHandle?.Dispose();
        }

        if (customBinding)
            information.Add($"受管 NUGET_SCRATCH '{effective}' 是已声明的自定义绑定；ACL 管理目录仍为 '{keyPath}'。");

        var state = SandboxManagedScratchInspectionState.NotCreated;
        if (states.Contains(SandboxManagedScratchInspectionState.Damaged))
            state = SandboxManagedScratchInspectionState.Damaged;
        else if (states.Contains(SandboxManagedScratchInspectionState.MigratableGeneration))
            state = SandboxManagedScratchInspectionState.MigratableGeneration;
        else if (states.Contains(SandboxManagedScratchInspectionState.RepairableSkeleton))
            state = SandboxManagedScratchInspectionState.RepairableSkeleton;
        else if (customBinding)
            state = SandboxManagedScratchInspectionState.CustomBinding;
        else if (states.Count > 0)
            state = SandboxManagedScratchInspectionState.Current;
        return new SandboxManagedScratchInspection(state, problems, information);
    }

    /// <summary>
    ///     <para>判断路径被普通文件或链接占据，不能作为受管目录继续分类。</para>
    ///     <para>Checks whether a path is occupied by a regular file or link and cannot be classified as a managed directory.</para>
    /// </summary>
    private static bool IsBlockedPath(string path) =>
        File.Exists(path) || new FileInfo(path).LinkTarget is not null;

    /// <summary>
    ///     <para>
    ///         只读分类容器 DACL：当前模板直接通过；其他形态只有在主机受控结构完整且主体可由代际记录证明时才归为
    ///         可迁移旧代，否则归为损坏。
    ///     </para>
    ///     <para>
    ///         Classifies a container DACL read-only: the current template passes directly; another shape is a
    ///         migratable old generation only when the host-controlled structure is intact and the record proves its
    ///         principals, otherwise it is damaged.
    ///     </para>
    /// </summary>
    private static SandboxManagedScratchInspectionState InspectContainerState(
        SafeFileHandle                                   containerHandle,
        string                                           container,
        SandboxManagedNuGetScratchContainerAclSpec       spec,
        SandboxManagedScratchGenerationRecordReadResult? recordRead,
        IReadOnlyList<SecurityIdentifier>?                currentSharedSids,
        List<string>                                     problems,
        List<string>                                     information)
    {
        try
        {
            SandboxManagedNuGetScratchContract.ValidateContainerHandle(containerHandle, container, spec);
            return SandboxManagedScratchInspectionState.Current;
        }
        catch (SandboxManagedNuGetScratchException)
        {
            if (!TryReadScratchContainerSharedPrincipals(containerHandle, container, spec,
                                                         out var observed, out var boundaryProblem))
            {
                problems.Add($"{container}: the container DACL is damaged and cannot be classified " +
                             $"({boundaryProblem ?? "unknown structural or principal mismatch"}).");
                return SandboxManagedScratchInspectionState.Damaged;
            }

            return ClassifyObservedState(container, observed, recordRead, currentSharedSids, problems, information);
        }
    }

    /// <summary>
    ///     <para>
    ///         只读分类 key 目录 DACL：当前模板直接通过；其他形态只有在主体可由代际记录证明时才归为可迁移旧代。
    ///         打开、身份捕获与结构校验均绑定到已验证的容器句柄，不写 ACL。
    ///     </para>
    ///     <para>
    ///         Classifies a key DACL read-only: the current template passes directly, while another shape is a
    ///         migratable old generation only when its principals are proven by the generation record. Opening,
    ///         identity capture, and structural checks bind to the validated container handle and never write ACLs.
    ///     </para>
    /// </summary>
    private static SandboxManagedScratchInspectionState InspectKeyState(
        SafeFileHandle                                   containerHandle,
        string                                           key,
        string                                           keyPath,
        SandboxManagedNuGetScratchAclSpec                spec,
        SandboxManagedScratchGenerationRecordReadResult? recordRead,
        IReadOnlyList<SecurityIdentifier>?                currentSharedSids,
        List<string>                                     problems,
        List<string>                                     information,
        CancellationToken                                cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var keyHandle = SandboxRuntimeTempSlotNative.OpenChild(
            containerHandle, key, StatusAccess, out var openError, SandboxRuntimeTempSlotNative.FileShareAll);
        if (keyHandle is null)
        {
            problems.Add($"{keyPath}: the managed NuGet scratch key could not be opened read-only " +
                         $"(Win32 error {openError}); no ACL was changed.");
            return SandboxManagedScratchInspectionState.Damaged;
        }

        try
        {
            SandboxRuntimeTempSlotNative.RequireDirectory(keyHandle, keyPath, out _);
            var identity = SandboxRuntimeTempSlotIdentity.Capture(keyHandle, keyPath);
            SandboxManagedNuGetScratchContract.ValidateRootHandle(keyHandle, keyPath, spec, identity);
            return SandboxManagedScratchInspectionState.Current;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or ArgumentException or
                                       SandboxManagedNuGetScratchException)
        {
            if (!TryReadScratchKeySharedPrincipals(keyHandle, keyPath, spec,
                                                   SandboxRuntimeTempSlotIdentity.Capture(keyHandle, keyPath),
                                                   out var observed, out var legacyRootDacl))
            {
                problems.Add($"{keyPath}: the key DACL is damaged and cannot be classified ({ex.Message}).");
                return SandboxManagedScratchInspectionState.Damaged;
            }

            if (legacyRootDacl)
            {
                if (recordRead is not { Status: SandboxManagedScratchGenerationRecordStatus.Valid, Record: { } record } ||
                    (observed.Length > 0 && !IsRecordedScratchGroupSet(record, observed)))
                {
                    problems.Add($"{keyPath}: the legacy key-root DACL cannot be tied to a trusted generation.");
                    return SandboxManagedScratchInspectionState.Damaged;
                }

                information.Add($"{keyPath}: 键根使用旧版属性权限模板，可由 provisioning 迁移。");
                return SandboxManagedScratchInspectionState.MigratableGeneration;
            }

            return ClassifyObservedState(keyPath, observed, recordRead, currentSharedSids, problems, information);
        }
    }

    /// <summary>
    ///     <para>
    ///         按观测到的非管理主体与代际记录给出当前、可迁移旧代或损坏结论；骨架可按记录补齐，其余未证明主体
    ///         只在问题列表中如实报告，绝不修改状态。
    ///     </para>
    ///     <para>
    ///         Turns observed non-management principals and the generation record into current, migratable, or
    ///         damaged. A skeleton may be completed from the record; any other unproven principal is only reported
    ///         in problems and never changes state.
    ///     </para>
    /// </summary>
    private static SandboxManagedScratchInspectionState ClassifyObservedState(
        string                                           path,
        IReadOnlyList<string>                            observed,
        SandboxManagedScratchGenerationRecordReadResult? recordRead,
        IReadOnlyList<SecurityIdentifier>?                currentSharedSids,
        List<string>                                     problems,
        List<string>                                     information)
    {
        if (observed.Count == 0)
        {
            if (currentSharedSids is { Count: 0 } &&
                recordRead?.Status == SandboxManagedScratchGenerationRecordStatus.Valid &&
                recordRead.Record is { } skeletonRecord &&
                SameSidSet(skeletonRecord.CurrentSharedGroupSids, []))
                return SandboxManagedScratchInspectionState.Current;

            information.Add($"{path}: 当前为宿主专用骨架，可在执行时按当前代际补齐；未修改 ACL。");
            return SandboxManagedScratchInspectionState.RepairableSkeleton;
        }

        if (currentSharedSids is not null && SameSidSet(currentSharedSids.Select(sid => sid.Value).ToArray(), observed))
            return SandboxManagedScratchInspectionState.Current;

        if (recordRead?.Status != SandboxManagedScratchGenerationRecordStatus.Valid || recordRead.Record is null)
        {
            problems.Add($"{path}: non-management principals [{string.Join(";", observed)}] cannot be proven because " +
                         $"the generation record is not trusted ({recordRead?.Reason ?? "missing"}); " +
                         "the ACL was left untouched.");
            return SandboxManagedScratchInspectionState.Damaged;
        }

        var proof = SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(recordRead.Record, observed);
        if (SameSidSet(recordRead.Record.CurrentSharedGroupSids, observed) ||
            proof == SandboxManagedScratchGenerationProof.Proven)
        {
            information.Add($"{path}: 非管理主体属于可信历史代，provisioning 可迁移；未修改 ACL。");
            return SandboxManagedScratchInspectionState.MigratableGeneration;
        }

        problems.Add($"{path}: non-management principals [{string.Join(";", observed)}] match neither the current " +
                     "generation nor a recorded previous generation (proof: " + $"{proof}); the ACL was left " +
                     "untouched.");
        return SandboxManagedScratchInspectionState.Damaged;
    }

    /// <summary>
    ///     <para>大小写不敏感地比较两个 SID 集合，忽略顺序与重复项之外的语义差异。</para>
    ///     <para>Compares two SID sets case-insensitively, ignoring order while preserving count.</para>
    /// </summary>
    private static bool SameSidSet(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count) return false;
        return left.OrderBy(sid => sid, StringComparer.OrdinalIgnoreCase)
                   .SequenceEqual(right.OrderBy(sid => sid, StringComparer.OrdinalIgnoreCase),
                                  StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsRecordedScratchGroupSet(
        SandboxManagedScratchGenerationRecord record, IReadOnlyList<string> observed) =>
        SameSidSet(record.CurrentSharedGroupSids, observed) ||
        SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(record, observed) ==
        SandboxManagedScratchGenerationProof.Proven;

    /// <summary>
    ///     <para>
    ///         观测容器 DACL 中除管理主体以外的全部 SID，并用它们构造替代容器模板做完整结构校验。只有结构、owner、
    ///         deny 与白名单全部通过时才返回 true（观测集合为空即宿主专用骨架）；宽泛主体或任何结构异常返回
    ///         false，调用方据此既不迁移也不当作骨架。
    ///     </para>
    ///     <para>
    ///         Observes every non-management SID in the container DACL and fully validates an alternative container
    ///         template built from them. True means structure, owner, deny, and allowlist checks all passed (an empty
    ///         observed set is the host-only skeleton); broad principals and structural anomalies return false so the
    ///         caller neither migrates nor treats the DACL as a skeleton.
    ///     </para>
    /// </summary>
    private static bool TryReadScratchContainerSharedPrincipals(
        SafeFileHandle containerHandle, string containerPath, SandboxManagedNuGetScratchContainerAclSpec spec,
        out string[] observedShared) =>
        TryReadScratchContainerSharedPrincipals(containerHandle, containerPath, spec,
                                                out observedShared, out _);

    /// <summary>
    ///     <para>
    ///         带失败原因的容器主体观测：任何结构、owner、deny 或白名单不符都返回 false 并给出可进入问题列表的
    ///         原因，供记录读取之前确认受管边界。
    ///     </para>
    ///     <para>
    ///         Container-principal observation with a failure reason: any structural, owner, deny, or allowlist
    ///         mismatch returns false with text suitable for a problem list, so the managed boundary can be confirmed
    ///         before the record is read.
    ///     </para>
    /// </summary>
    private static bool TryReadScratchContainerSharedPrincipals(
        SafeFileHandle containerHandle, string containerPath, SandboxManagedNuGetScratchContainerAclSpec spec,
        out string[] observedShared, out string? problem)
    {
        observedShared = [];
        problem        = null;
        var management = SandboxRuntimeTempSlotContract.ManagementPrincipals(spec.HostOwner, spec.ManagementSids);
        SandboxManagedNuGetScratchContainerAclSpec observed;
        try
        {
            var security = SandboxRuntimeTempSlotNative.ReadSecurity(containerHandle, containerPath);
            var shared   = security.Aces.Select(ace => ace.Sid)
                                   .Where(sid => !management.Contains(sid.Value))
                                   .DistinctBy(sid => sid.Value, StringComparer.OrdinalIgnoreCase)
                                   .ToArray();
            observed       = new SandboxManagedNuGetScratchContainerAclSpec(spec.HostOwner, spec.ManagementSids, shared);
            observedShared = shared.Select(sid => sid.Value).ToArray();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or ArgumentException)
        {
            problem = $"the container security descriptor could not be read ({ex.GetType().Name}: {ex.Message})";
            return false;
        }

        try
        {
            SandboxManagedNuGetScratchContract.ValidateContainerHandle(containerHandle, containerPath, observed);
            return true;
        }
        catch (SandboxManagedNuGetScratchException ex)
        {
            problem = string.Join("; ", ex.Problems);
            return false;
        }
    }

    /// <summary>
    ///     <para>
    ///         观测 key 目录 DACL 中除管理主体、本 key 确定性 capability SID 与 <c>OWNER RIGHTS</c> 以外的全部
    ///         SID，并用它们构造替代模板做完整结构校验。只有结构、owner、deny 与白名单全部通过时才返回 true
    ///         （观测集合为空即宿主专用骨架）；宽泛主体或任何结构异常返回 false。
    ///     </para>
    ///     <para>
    ///         Observes every key-directory DACL SID except the management principals, this key's deterministic
    ///         capability SID, and <c>OWNER RIGHTS</c>, and fully validates an alternative template built from them.
    ///         True means structure, owner, deny, and allowlist checks all passed (an empty observed set is the
    ///         host-only skeleton); broad principals and structural anomalies return false.
    ///     </para>
    /// </summary>
    private static bool TryReadScratchKeySharedPrincipals(
        SafeFileHandle keyHandle, string path, SandboxManagedNuGetScratchAclSpec spec,
        SandboxRuntimeTempSlotIdentity identity, out string[] observedShared, out bool legacyRootDacl)
    {
        observedShared = [];
        legacyRootDacl = false;
        var management = SandboxRuntimeTempSlotContract.ManagementPrincipals(spec.HostOwner, spec.ManagementSids);
        SandboxRuntimeTempSlotNative.RawSecurity security;
        SandboxManagedNuGetScratchAclSpec observed;
        try
        {
            security = SandboxRuntimeTempSlotNative.ReadSecurity(keyHandle, path);
            var shared   = security.Aces.Select(ace => ace.Sid)
                                   .Where(sid => !management.Contains(sid.Value)                             &&
                                                 !string.Equals(sid.Value, spec.CapabilitySid.Value,
                                                                StringComparison.OrdinalIgnoreCase)          &&
                                                 !string.Equals(sid.Value,
                                                                SandboxRuntimeTempSlotAcl.OwnerRightsSid.Value,
                                                                StringComparison.OrdinalIgnoreCase))
                                   .DistinctBy(sid => sid.Value, StringComparer.OrdinalIgnoreCase)
                                   .ToArray();
            observed = SandboxManagedNuGetScratchAclSpec.Create(spec.HostOwner, spec.ManagementSids, shared, [],
                                                               spec.CapabilitySid);
            observedShared = shared.Select(sid => sid.Value).ToArray();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or ArgumentException)
        {
            return false;
        }

        try
        {
            SandboxManagedNuGetScratchContract.ValidateRootHandle(keyHandle, path, observed, identity);
            return true;
        }
        catch (SandboxManagedNuGetScratchException)
        {
            legacyRootDacl = SandboxManagedNuGetScratchAcl.MatchesLegacyKeyDacl(security, observed);
            return legacyRootDacl;
        }
    }

    /// <summary>
    ///     <para>
    ///         用已验证的候选记录证明观测主体属于历史代：记录来源、home 绑定、容器身份与越界都已在 intent 落盘前
    ///         检查完毕，因此这里只做历史全量匹配。观测集合不是任何历史代时返回带路径、观测 SID 与记录路径的失败
    ///         文本，并以 <paramref name="failureKind" /> 区分 overlaps-current 与 unprovable；证明成立返回 null。
    ///     </para>
    ///     <para>
    ///         Proves the observed principals belong to a history generation using the already verified candidate
    ///         record: the record source, home binding, container identity, and advance bounds were all checked before
    ///         the intent was persisted, so only the full history match remains. An observed set that matches no
    ///         history generation returns failure text with the path, observed SIDs, and record path, and
    ///         <paramref name="failureKind" /> distinguishes overlaps-current from unprovable; a successful proof
    ///         returns null.
    ///     </para>
    /// </summary>
    private static string? RequireRecordedPreviousGeneration(
        SandboxManagedScratchGenerationRecord nextRecord, IReadOnlyList<string> observedShared,
        string path, string recordPath, out string failureKind)
    {
        var proof = SandboxManagedScratchGenerationRecordStore.ProvePreviousGeneration(nextRecord, observedShared);
        if (proof == SandboxManagedScratchGenerationProof.Proven)
        {
            failureKind = "";
            return null;
        }

        failureKind = proof == SandboxManagedScratchGenerationProof.OverlapsCurrentGeneration
            ? "overlaps-current"
            : "unprovable";
        return $"{path}: the non-management principals [{string.Join(";", observedShared)}] match no previous " +
               $"managed-group generation recorded in '{recordPath}' (proof: {proof}); the DACL was left untouched " +
               "(fail closed).";
    }

    /// <summary>
    ///     <para>
    ///         宿主专用骨架模板：管理主体完全控制，无任何沙箱主体；用于组合期无法解析受管本地组的机器
    ///         （例如尚未 provisioning 或离线测试环境），沙箱在该状态下完全不可写。
    ///     </para>
    ///     <para>
    ///         The host-only skeleton template: management identities get full control and no sandbox principal
    ///         appears; it serves machines where the managed local groups cannot be resolved at composition (for
    ///         example before provisioning or in offline test environments), and the sandbox cannot write at all in
    ///         that state.
    ///     </para>
    /// </summary>
    private static SandboxManagedNuGetScratchAclSpec CreateHostOnlySpec(string key)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var hostUser = identity.User ?? throw new InvalidOperationException("The current process has no user SID.");
        var management = new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        return SandboxManagedNuGetScratchAclSpec.Create(hostUser, management, [], [],
                                                        SandboxManagedNuGetScratchLayout.CapabilitySid(key));
    }

    private static void RequireSpecMatchesKey(
        SandboxManagedNuGetScratchAclSpec spec, string key, string containerPath)
    {
        var expected = SandboxManagedNuGetScratchLayout.CapabilitySid(key);
        if (string.Equals(expected.Value, spec.CapabilitySid.Value, StringComparison.OrdinalIgnoreCase)) return;

        throw new ArgumentException(
            $"The managed NuGet scratch capability SID '{spec.CapabilitySid.Value}' does not match the " +
            $"deterministic SID for the key directory under '{containerPath}'.");
    }

    private static SafeFileHandle EnsureContainer(
        SafeFileHandle parentHandle, string containerPath, SandboxManagedNuGetScratchContainerAclSpec containerSpec,
        Action beforeCreate, out bool repairContainer)
    {
        // 先建立仅授予管理身份访问的容器，以便读取用于绑定代际记录的身份。
        const string name = SandboxManagedNuGetScratchLayout.ContainerDirectoryName;
        var skeleton = containerSpec with { SandboxSharedSids = [] };
        var handle = SandboxRuntimeTempSlotNative.OpenChild(
            parentHandle, name, InitAccess, out var openError, SandboxRuntimeTempSlotNative.FileShareReadWrite);
        var created = handle is null;
        if (handle is null)
        {
            if (openError is not (SandboxRuntimeTempSlotNative.ErrorFileNotFound or SandboxRuntimeTempSlotNative.ErrorPathNotFound))
                throw new Win32Exception(openError, $"Cannot open the managed NuGet scratch container '{containerPath}'.");

            beforeCreate();
            var initialDacl = SandboxManagedNuGetScratchAcl.BuildContainerDacl(skeleton);
            handle = SandboxRuntimeTempSlotNative.CreateNewChildDirectory(
                parentHandle, name, InitAccess,
                SandboxRuntimeTempSlotNative.FileShareAll, containerPath, "managed NuGet scratch container",
                initialDacl);
        }

        try
        {
            SandboxRuntimeTempSlotNative.RequireDirectory(handle, containerPath, out _);
            if (created) SandboxManagedNuGetScratchAcl.ApplyContainerHandle(handle, containerPath, skeleton);
            repairContainer = RequiresContainerAclRepair(handle, containerPath, containerSpec);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static bool RequiresContainerAclRepair(
        SafeFileHandle handle, string containerPath, SandboxManagedNuGetScratchContainerAclSpec spec)
    {
        try
        {
            SandboxManagedNuGetScratchContract.ValidateContainerHandle(handle, containerPath, spec);
            return false;
        }
        catch (SandboxManagedNuGetScratchException fullContractFailure) when (spec.SandboxSharedSids.Count > 0)
        {
            try
            {
                SandboxManagedNuGetScratchContract.ValidateContainerHandle(handle, containerPath,
                                                                           spec with { SandboxSharedSids = [] });
            }
            catch (SandboxManagedNuGetScratchException)
            {
                throw fullContractFailure;
            }

            return true;
        }
    }

    private static SafeFileHandle OpenOrCreateKey(
        SafeFileHandle containerHandle, string key, string keyPath, SandboxManagedNuGetScratchAclSpec spec,
        Action beforeAclRewrite)
    {
        var handle = SandboxRuntimeTempSlotNative.OpenChild(
            containerHandle, key, InitAccess, out var openError, SandboxRuntimeTempSlotNative.FileShareReadWrite);
        var created = handle is null;
        if (handle is null)
        {
            if (openError is not (SandboxRuntimeTempSlotNative.ErrorFileNotFound or
                                  SandboxRuntimeTempSlotNative.ErrorPathNotFound))
                throw new Win32Exception(openError, $"Cannot open the managed NuGet scratch key directory '{keyPath}'.");

            beforeAclRewrite();
            handle = SandboxRuntimeTempSlotNative.CreateNewChildDirectory(
                containerHandle, key, InitAccess, SandboxRuntimeTempSlotNative.FileShareReadWrite, keyPath,
                "managed NuGet scratch key directory", SandboxManagedNuGetScratchAcl.BuildKeyDacl(spec));
        }

        try
        {
            SandboxRuntimeTempSlotNative.RequireDirectory(handle, keyPath, out _);
            if (created)
            {
                SandboxManagedNuGetScratchAcl.ApplyKeyHandle(handle, keyPath, spec);
                SandboxManagedNuGetScratchContract.ValidateRootHandle(
                    handle, keyPath, spec, SandboxRuntimeTempSlotIdentity.Capture(handle, keyPath));
            }
            else
            {
                var current = SandboxRuntimeTempSlotIdentity.Capture(handle, keyPath);
                try
                {
                    SandboxManagedNuGetScratchContract.ValidateRootHandle(handle, keyPath, spec, current);
                }
                catch (SandboxManagedNuGetScratchException fullContractFailure)
                {
                    if (spec.SandboxSharedSids.Count == 0) throw;

                    var hostOnly = SandboxManagedNuGetScratchAclSpec.Create(
                        spec.HostOwner, spec.ManagementSids, [], [], spec.CapabilitySid);
                    try
                    {
                        SandboxManagedNuGetScratchContract.ValidateRootHandle(handle, keyPath, hostOnly, current);
                    }
                    catch (SandboxManagedNuGetScratchException)
                    {
                        throw fullContractFailure;
                    }

                    beforeAclRewrite();
                    SandboxManagedNuGetScratchAcl.ApplyKeyHandle(handle, keyPath, spec);
                    SandboxManagedNuGetScratchContract.ValidateRootHandle(handle, keyPath, spec, current);
                }
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}

/// <summary>
///     <para>
///         受管 NuGet scratch 的受保护显式 DACL 模板与单句柄套用入口：模板集中定义权限位，契约校验读取同一份
///         常量核对磁盘 DACL，避免授予与校验漂移；所有写入绑定到已校验的目录句柄。
///     </para>
///     <para>
///         The protected explicit DACL template for the managed NuGet scratch plus handle-bound apply entry
///         points: the template owns the rights masks and the contract validator checks the on-disk DACL against
///         the same constants so grants and checks cannot drift; every write is bound to a validated directory
///         handle.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SandboxManagedNuGetScratchAcl
{
    /// <summary>
    ///     <para>key 根允许读、创建子项、执行、读控制与同步。根的普通属性由宿主管理。</para>
    ///     <para>
    ///         Key-root rights allow reading, creating children, traversal, read control, and synchronization.
    ///         The host manages the root's file attributes.
    ///     </para>
    /// </summary>
    internal const uint RootWriteRights = LegacyRootWriteRights & ~SandboxRuntimeTempSlotNative.FileWriteAttributes;

    /// <summary>
    ///     <para>key 内子项的继承写权限：完整 Modify，允许清理自己创建的临时文件与子目录。</para>
    ///     <para>Inherited child write rights: full Modify so the sandbox can clean up its own temporary entries.</para>
    /// </summary>
    internal const uint ChildWriteRights = 0x0013_01BF; // Modify

    /// <summary>
    ///     <para>key 根显式拒绝沙箱主体写普通属性、删除根自身、改 DACL 与改 owner。</para>
    ///     <para>
    ///         Explicitly denies sandbox principals root attribute writes, root deletion, DACL writes, and ownership changes.
    ///     </para>
    /// </summary>
    internal const uint RootDeniedRights = LegacyRootDeniedRights | SandboxRuntimeTempSlotNative.FileWriteAttributes;

    private const uint LegacyRootWriteRights  = 0x0012_01BF;
    private const uint LegacyRootDeniedRights = 0x000D_0000;

    internal const uint ContainerDeniedRights = SandboxRuntimeTempSlotContract.WriteBits;

    internal const uint ContainerTraverseRights = 0x0010_00A0; // FILE_TRAVERSE | FILE_READ_ATTRIBUTES | SYNCHRONIZE

    internal const uint ManagementRights = 0x001F_01FF; // FullControl

    internal const uint OwnerRightsChildRights = SandboxRuntimeTempSlotNative.ReadControl;

    private const uint InheritBoth = SandboxRuntimeTempSlotNative.ContainerInheritAce |
                                     SandboxRuntimeTempSlotNative.ObjectInheritAce;
    private const uint InheritToChildrenOnly = InheritBoth | SandboxRuntimeTempSlotNative.InheritOnlyAce;

    /// <summary>
    ///     <para>生成 key 目录的显式 ACE 列表：deny 在前、allow 在后，写主体为共享组与本 scratch capability SID。</para>
    ///     <para>
    ///         Builds the explicit ACE list for a key directory with denies before allows; the write principals are
    ///         the shared groups plus this scratch's capability SID.
    ///     </para>
    /// </summary>
    internal static IReadOnlyList<SandboxRuntimeTempSlotNative.RawAclEntry> BuildKeyDacl(
        SandboxManagedNuGetScratchAclSpec spec) => BuildKeyDacl(spec, RootWriteRights, RootDeniedRights);

    private static IReadOnlyList<SandboxRuntimeTempSlotNative.RawAclEntry> BuildKeyDacl(
        SandboxManagedNuGetScratchAclSpec spec, uint rootWriteRights, uint rootDeniedRights)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var entries = new List<SandboxRuntimeTempSlotNative.RawAclEntry>();
        foreach (var sid in SandboxPrincipals(spec))
            entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(true, sid, rootDeniedRights,
                                                                     SandboxRuntimeTempSlotNative.NoInherit));

        entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(false, spec.HostOwner, ManagementRights, InheritBoth));
        foreach (var sid in spec.ManagementSids)
            entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(false, sid, ManagementRights, InheritBoth));

        // 向子项传播 OWNER RIGHTS (S-1-3-4) 仅授 READ_CONTROL：关闭共享沙箱账户作为子项所有者时的隐式 WRITE_DAC。
        entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(false, SandboxRuntimeTempSlotAcl.OwnerRightsSid,
                                                                 OwnerRightsChildRights, InheritToChildrenOnly));

        foreach (var sid in SandboxPrincipals(spec))
        {
            // 子项继承完整 Modify，使 NuGet 能维护其创建的临时文件与子目录。
            entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(false, sid, rootWriteRights,
                                                                     SandboxRuntimeTempSlotNative.NoInherit));
            entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(false, sid, ChildWriteRights,
                                                                     InheritToChildrenOnly));
        }

        return entries;
    }

    /// <summary>
    ///     <para>识别可迁移的旧键根模板；要求宿主 owner 与受保护的显式 ACE 逐项匹配。</para>
    ///     <para>Recognizes the legacy key-root template for migration by matching the host owner and every protected explicit ACE.</para>
    /// </summary>
    internal static bool MatchesLegacyKeyDacl(
        SandboxRuntimeTempSlotNative.RawSecurity security, SandboxManagedNuGetScratchAclSpec spec)
    {
        if (!security.DaclPresent || !security.DaclProtected || !security.Owner.Equals(spec.HostOwner))
            return false;

        var expected = BuildKeyDacl(spec, LegacyRootWriteRights, LegacyRootDeniedRights);
        return security.Aces.Count == expected.Count && security.Aces.Zip(expected).All(pair =>
        {
            var (ace, entry) = pair;
            return ace.AceType == (entry.Denied ? (int)AceType.AccessDenied : (int)AceType.AccessAllowed) &&
                   ace.Sid.Equals(entry.Sid) &&
                   ace.Mask == entry.Mask &&
                   !ace.Inherited &&
                   !ace.NoPropagateInherit &&
                   ace.InheritOnly == ((entry.Inheritance & SandboxRuntimeTempSlotNative.InheritOnlyAce) != 0) &&
                   ace.ContainerInherit == ((entry.Inheritance & SandboxRuntimeTempSlotNative.ContainerInheritAce) != 0) &&
                   ace.ObjectInherit == ((entry.Inheritance & SandboxRuntimeTempSlotNative.ObjectInheritAce) != 0);
        });
    }

    /// <summary>
    ///     <para>生成容器的显式 ACE 列表：管理身份完全控制，共享沙箱身份显式拒写且仅允许最小穿越。</para>
    ///     <para>
    ///         Builds the explicit ACE list for the container: management identities get full control, while shared
    ///         sandbox identities are explicitly denied writes and granted minimal traverse only.
    ///     </para>
    /// </summary>
    internal static IReadOnlyList<SandboxRuntimeTempSlotNative.RawAclEntry> BuildContainerDacl(
        SandboxManagedNuGetScratchContainerAclSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var entries = new List<SandboxRuntimeTempSlotNative.RawAclEntry>();
        foreach (var sid in spec.SandboxSharedSids)
            entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(true, sid, ContainerDeniedRights,
                                                                     SandboxRuntimeTempSlotNative.NoInherit));

        entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(false, spec.HostOwner, ManagementRights, InheritBoth));
        foreach (var sid in spec.ManagementSids)
            entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(false, sid, ManagementRights, InheritBoth));
        foreach (var sid in spec.SandboxSharedSids)
            entries.Add(new SandboxRuntimeTempSlotNative.RawAclEntry(false, sid, ContainerTraverseRights,
                                                                     SandboxRuntimeTempSlotNative.NoInherit));

        return entries;
    }

    /// <summary>
    ///     <para>
    ///         在已校验的非重解析点 key 目录句柄上先固定 owner，再写入受保护显式 DACL；owner 不符时经同句柄重开。
    ///     </para>
    ///     <para>
    ///         Pins the owner first and then writes the key directory's protected explicit DACL through a validated
    ///         non-reparse handle, reopening the same handle when the owner differs.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         顺序是自愈契约的一部分：owner 写入失败时本方法不改任何状态，目录保持调用前的形态，不会造出
    ///         “新 DACL + 旧 owner” 这种既不能通过校验、也不再被判为可迁移的半途状态。若 owner 已固定而 DACL
    ///         写入失败，owner 已符合当前模板，旧 DACL 仍会被刷新识别为“另一代受管组”并在下次迁移，因此两个
    ///         中途失败点都不会永久卡住。
    ///     </para>
    ///     <para>
    ///         The order is part of the self-healing contract: a failed owner write changes nothing, so the directory
    ///         keeps its pre-call shape and can never end up as "new DACL + old owner", which would neither validate
    ///         nor qualify for migration. If the owner is pinned and the DACL write then fails, the owner already
    ///         matches the current template while the old DACL is still recognized as another generation and is
    ///         migrated by the next refresh, so neither mid-way failure sticks.
    ///     </para>
    /// </remarks>
    internal static void ApplyKeyHandle(SafeFileHandle handle, string path, SandboxManagedNuGetScratchAclSpec spec)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(spec);

        EnsureOwner(handle, path, spec.HostOwner);

        var result = SandboxRuntimeTempSlotNative.ApplyProtectedDacl(handle, BuildKeyDacl(spec));
        if (result != 0)
            throw new Win32Exception(result,
                                     $"Failed to write the protected DACL of the managed NuGet scratch '{path}'.");
    }

    /// <summary>
    ///     <para>
    ///         在已校验的非重解析点容器句柄上先固定 owner，再写入受保护显式 DACL；owner 不符时经同句柄重开。
    ///     </para>
    ///     <para>
    ///         Pins the owner first and then writes the container's protected explicit DACL through a validated
    ///         non-reparse handle, reopening the same handle when the owner differs.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>顺序理由与 <see cref="ApplyKeyHandle" /> 相同：owner 失败时 DACL 不动，保持可重试的旧状态。</para>
    ///     <para>
    ///         The ordering rationale matches <see cref="ApplyKeyHandle" />: an owner failure leaves the DACL
    ///         untouched so the old state stays retryable.
    ///     </para>
    /// </remarks>
    internal static void ApplyContainerHandle(
        SafeFileHandle handle, string path, SandboxManagedNuGetScratchContainerAclSpec spec)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(spec);

        EnsureOwner(handle, path, spec.HostOwner);

        var result = SandboxRuntimeTempSlotNative.ApplyProtectedDacl(handle, BuildContainerDacl(spec));
        if (result != 0)
            throw new Win32Exception(
                result, $"Failed to write the protected DACL of the managed NuGet scratch container '{path}'.");
    }

    internal static IEnumerable<SecurityIdentifier> SandboxPrincipals(SandboxManagedNuGetScratchAclSpec spec)
    {
        foreach (var sid in spec.SandboxSharedSids) yield return sid;
        yield return spec.CapabilitySid;
    }

    private static void EnsureOwner(SafeFileHandle handle, string path, SecurityIdentifier expectedOwner)
    {
        // 已是预期宿主 owner 时避免不必要地申请 WRITE_OWNER；不符时通过同句柄重开尝试修正。
        var current = SandboxRuntimeTempSlotNative.ReadSecurity(handle, path);
        if (string.Equals(current.Owner.Value, expectedOwner.Value, StringComparison.OrdinalIgnoreCase)) return;

        using var ownerHandle = SandboxRuntimeTempSlotNative.TryReOpenHandle(
            handle, SandboxRuntimeTempSlotNative.WriteOwner | SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, out var openError);
        if (ownerHandle is null)
            throw new Win32Exception(openError,
                                     $"Failed to reopen '{path}' with WRITE_OWNER to pin owner to '{expectedOwner.Value}'.");

        var setResult = SandboxRuntimeTempSlotNative.SetOwner(ownerHandle, expectedOwner);
        if (setResult != 0)
            throw new Win32Exception(setResult, $"Failed to pin the owner of '{path}' to '{expectedOwner.Value}'.");
    }
}

/// <summary>
///     <para>
///         受管 NuGet scratch 契约校验器：直接核对 key 目录与容器的 owner、受保护显式 DACL、规范 ACE 顺序、
///         显式 deny 与传播标志、主体白名单，以及按固定版本 runner 实际 <c>WRITE_RESTRICTED</c> 受限令牌语义
///         评估的 WorkspaceWrite 可写与 ReadOnly 零写约束。
///     </para>
///     <para>
///         The managed NuGet scratch contract validator: checks the key directory and container owner, protected
///         explicit DACL, canonical ACE order, explicit denies and propagation flags, a principal allowlist, and
///         the WorkspaceWrite-writable / ReadOnly-zero-write constraint under the pinned runner's actual
///         <c>WRITE_RESTRICTED</c> token semantics.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         校验只读且绝不修复 DACL；任何缺失、越权、身份不符或检查出错都以
///         <see cref="SandboxManagedNuGetScratchException" /> 结束。执行期补齐只发生在初始化器的宿主专用骨架
///         分支，不在本校验器内写 ACL。
///     </para>
///     <para>
///         Validation is read-only and never repairs a DACL; any missing right, over-broad grant, identity
///         mismatch, or inspection error ends in <see cref="SandboxManagedNuGetScratchException" />. Execution-time
///         repair happens only in the initializer's host-only skeleton branch, never inside this validator.
///     </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class SandboxManagedNuGetScratchContract
{
    /// <summary>
    ///     <para>
    ///         在已打开的 key 目录句柄上执行完整契约校验；句柄归调用方所有，本方法不关闭也不写 ACL。
    ///     </para>
    ///     <para>
    ///         Runs the complete contract check on an already opened key-directory handle; the handle stays owned
    ///         by the caller, and this method neither closes it nor writes an ACL.
    ///     </para>
    /// </summary>
    /// <param name="spawnRestrictingSids">
    ///     <para>
    ///         本次 spawn 的 <c>cap_sids</c> 派生的第二轮 SID（不含沙箱账户 SID，账户由模板补齐）；null 表示按最小
    ///         可写形态（本 scratch capability SID）评估，供组合期与结构性校验使用。执行期传入与 spawn 请求同源的
    ///         同一份列表，使可写/零写结论描述生产令牌。
    ///     </para>
    ///     <para>
    ///         The second-round SIDs derived from this spawn's <c>cap_sids</c> (sandbox account SIDs excluded; the
    ///         template supplies them); null evaluates the minimal writable shape (this scratch's capability SID) for
    ///         composition and structural checks. Execution passes the same list the spawn request uses so the
    ///         writable/zero-write verdicts describe the production token.
    ///     </para>
    /// </param>
    /// <param name="requireWritable">
    ///     <para>
    ///         true 表示 WorkspaceWrite：第二轮必须获得键根与子项写权限；false 表示 ReadOnly：第二轮必须在键根与
    ///         子项上零写。
    ///     </para>
    ///     <para>
    ///         true means WorkspaceWrite (the second round must obtain key-root and inherited child write rights);
    ///         false means ReadOnly (the second round must gain zero write on the key root and children).
    ///     </para>
    /// </param>
    internal static void ValidateRootHandle(
        SafeFileHandle                        handle,
        string                                path,
        SandboxManagedNuGetScratchAclSpec     spec,
        SandboxRuntimeTempSlotIdentity        expectedIdentity,
        IReadOnlyList<SecurityIdentifier>?    spawnRestrictingSids = null,
        bool                                  requireWritable      = true)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(expectedIdentity);

        var problems = new List<string>();
        var actualIdentity = CaptureIdentity(handle, path);
        if (!expectedIdentity.Matches(actualIdentity))
            problems.Add("identity: the key directory was replaced " +
                         $"(expected {expectedIdentity.FormatForDiagnostics()}, " +
                         $"actual {actualIdentity.FormatForDiagnostics()})");

        SandboxRuntimeTempSlotNative.RawSecurity security;
        try
        {
            security = SandboxRuntimeTempSlotNative.ReadSecurity(handle, path);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
        {
            throw new SandboxManagedNuGetScratchException(path, [.. problems, $"dacl: {ex.Message}"], ex);
        }

        CheckKeySecurity(security, path, spec, problems, spawnRestrictingSids ?? [spec.CapabilitySid],
                         requireWritable);
        if (problems.Count > 0) throw new SandboxManagedNuGetScratchException(path, problems);
    }

    /// <summary>
    ///     <para>按路径打开并校验 key 目录；返回时身份与 DACL 校验均已通过、句柄已释放。</para>
    ///     <para>
    ///         Opens and validates the key directory by path; identity and DACL checks have passed and the handle
    ///         is released before returning.
    ///     </para>
    /// </summary>
    internal static SandboxManagedNuGetScratch ValidateRoot(
        string keyDirectory, SandboxManagedNuGetScratchAclSpec spec)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(spec);
        var (_, capabilitySid) = SandboxManagedNuGetScratchLayout.RequireKeyDirectory(keyDirectory);
        if (!string.Equals(capabilitySid.Value, spec.CapabilitySid.Value, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"The managed NuGet scratch capability SID '{spec.CapabilitySid.Value}' does not match the " +
                $"deterministic SID for '{keyDirectory}'.", nameof(spec));

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(keyDirectory));
        SafeFileHandle handle;
        try
        {
            handle = SandboxRuntimeTempSlotNative.OpenDirectory(
                fullPath,
                SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.FileReadAttributes |
                SandboxRuntimeTempSlotNative.Synchronize,
                SandboxRuntimeTempSlotNative.FileShareReadWrite, "managed NuGet scratch key directory");
        }
        catch (Win32Exception ex)
        {
            throw new SandboxManagedNuGetScratchException(fullPath, [$"key directory: {ex.Message}"], ex);
        }

        SandboxRuntimeTempSlotIdentity identity;
        using (handle)
        {
            identity = SandboxRuntimeTempSlotIdentity.Capture(handle, fullPath);
            ValidateRootHandle(handle, fullPath, spec, identity);
        }

        return new SandboxManagedNuGetScratch(fullPath, identity, Path.GetDirectoryName(fullPath)!,
                                              spec.CapabilitySid, spec);
    }

    /// <summary>
    ///     <para>按路径打开并校验容器；DACL 受保护、无继承入口、owner 正确，共享组只能穿越、不能写或列目录。</para>
    ///     <para>
    ///         Opens and validates the container by path: protected DACL, no inherited entries, correct owner, and
    ///         shared groups limited to traverse with no write or list access.
    ///     </para>
    /// </summary>
    internal static void ValidateContainerDirectory(
        string containerPath, SandboxManagedNuGetScratchContainerAclSpec spec)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(containerPath);
        ArgumentNullException.ThrowIfNull(spec);

        using var handle = SandboxRuntimeTempSlotNative.OpenDirectory(
            containerPath,
            SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, "managed NuGet scratch container");
        ValidateContainerHandle(handle, containerPath, spec);
    }

    /// <summary>
    ///     <para>在已打开的容器句柄上执行全部容器契约校验。</para>
    ///     <para>Runs every container contract check on an already opened container handle.</para>
    /// </summary>
    internal static void ValidateContainerHandle(
        SafeFileHandle handle, string containerPath, SandboxManagedNuGetScratchContainerAclSpec spec)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(containerPath);
        ArgumentNullException.ThrowIfNull(spec);

        var problems = new List<string>();
        SandboxRuntimeTempSlotNative.RawSecurity security;
        try
        {
            SandboxRuntimeTempSlotNative.RequireDirectory(handle, containerPath, out _);
            security = SandboxRuntimeTempSlotNative.ReadSecurity(handle, containerPath);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
        {
            throw new SandboxManagedNuGetScratchException(containerPath, [$"container: {ex.Message}"], ex);
        }

        SandboxRuntimeTempSlotContract.CheckBaseSecurity(security, "scratch container", spec.HostOwner,
                                                         spec.SandboxSharedSids, problems);

        var management = SandboxRuntimeTempSlotContract.ManagementPrincipals(spec.HostOwner, spec.ManagementSids);
        foreach (var sid in management)
            SandboxRuntimeTempSlotContract.RequirePropagatingInheritableAllow(
                security, sid, SandboxManagedNuGetScratchAcl.ManagementRights, problems,
                string.Equals(sid, spec.HostOwner.Value, StringComparison.OrdinalIgnoreCase)
                    ? "host owner"
                    : "management identity");

        foreach (var sid in spec.SandboxSharedSids)
        {
            SandboxRuntimeTempSlotContract.RequireExactNonPropagatingDeny(
                security.Aces, sid, SandboxManagedNuGetScratchAcl.ContainerDeniedRights, "scratch container",
                problems);

            var mask = SandboxRuntimeTempSlotContract.EffectiveMask(security.Aces, [sid]);
            if ((mask & SandboxManagedNuGetScratchAcl.ContainerTraverseRights) !=
                SandboxManagedNuGetScratchAcl.ContainerTraverseRights)
                problems.Add($"container: shared sandbox identity {sid.Value} cannot traverse the scratch container");
            if ((mask & SandboxRuntimeTempSlotContract.WriteBits) != 0)
                problems.Add($"container: shared sandbox identity {sid.Value} has write rights " +
                             $"0x{mask & SandboxRuntimeTempSlotContract.WriteBits:x8} on the scratch container");
            if ((mask & SandboxRuntimeTempSlotNative.FileListDirectory) != 0)
                problems.Add($"container: shared sandbox identity {sid.Value} must not list the scratch container");
            var extra = mask & ~SandboxManagedNuGetScratchAcl.ContainerTraverseRights;
            if (extra != 0)
                problems.Add($"container: shared sandbox identity {sid.Value} has rights beyond minimal traverse " +
                             $"(extra 0x{extra:x8})");

            foreach (var ace in security.Aces)
            {
                if (ace.Denied || !string.Equals(ace.Sid.Value, sid.Value, StringComparison.OrdinalIgnoreCase)) continue;
                var expanded = SandboxRuntimeTempSlotContract.Expand(ace.Mask);
                if ((expanded & ~SandboxManagedNuGetScratchAcl.ContainerTraverseRights) != 0)
                    problems.Add($"container: shared sandbox identity {sid.Value} allow ACE grants rights beyond " +
                                 $"minimal traverse (extra 0x{expanded & ~SandboxManagedNuGetScratchAcl.ContainerTraverseRights:x8})");
                if (ace.ContainerInherit || ace.ObjectInherit || ace.InheritOnly)
                    problems.Add($"container: shared sandbox identity {sid.Value} allow ACE must not inherit from the container");
            }
        }

        var allowed = new HashSet<string>(management, StringComparer.OrdinalIgnoreCase);
        foreach (var sid in spec.SandboxSharedSids) allowed.Add(sid.Value);
        SandboxRuntimeTempSlotContract.ReportNonAllowlistedPrincipals(security.Aces, allowed, "scratch container",
                                                                      problems);

        if (problems.Count > 0) throw new SandboxManagedNuGetScratchException(containerPath, problems);
    }

    /// <summary>
    ///     <para>
    ///         核对 key 目录的结构性 DACL 结论，并按调用方给出的真实令牌第二轮模拟
    ///         <c>WRITE_RESTRICTED</c> 语义：<paramref name="spawnRestrictingSids" /> 在
    ///         <paramref name="requireWritable" /> 为 true 时必须获得键根与子项写权限，为 false 时必须零写。
    ///         集合由 spawn 实际 <c>cap_sids</c> 派生，因此结论描述生产令牌而不是假设令牌。
    ///     </para>
    ///     <para>
    ///         Checks the key directory's structural DACL verdicts and simulates
    ///         <c>WRITE_RESTRICTED</c> semantics for the caller-supplied real second round:
    ///         <paramref name="spawnRestrictingSids" /> must obtain key-root and inherited child write rights when
    ///         <paramref name="requireWritable" /> is true and must gain zero write when it is false. The set comes
    ///         from the spawn's actual <c>cap_sids</c>, so the verdict describes the production token rather than a
    ///         hypothetical one.
    ///     </para>
    /// </summary>
    private static void CheckKeySecurity(
        SandboxRuntimeTempSlotNative.RawSecurity security,
        string                                   path,
        SandboxManagedNuGetScratchAclSpec         spec,
        List<string>                             problems,
        IReadOnlyList<SecurityIdentifier>         spawnRestrictingSids,
        bool                                     requireWritable)
    {
        var sandboxPrincipals = SandboxManagedNuGetScratchAcl.SandboxPrincipals(spec).ToArray();
        SandboxRuntimeTempSlotContract.CheckBaseSecurity(security, "scratch", spec.HostOwner, sandboxPrincipals,
                                                         problems);

        var accountSids = spec.SandboxAccountSids;
        foreach (var accountSid in accountSids)
            if (spec.SandboxSharedSids.Any(shared => string.Equals(shared.Value, accountSid.Value,
                                                                  StringComparison.OrdinalIgnoreCase)))
                problems.Add($"sandbox account in shared write principals: {accountSid.Value} is included in the " +
                             "runner's restricting SIDs and must not appear in the scratch shared set");

        var management = SandboxRuntimeTempSlotContract.ManagementPrincipals(spec.HostOwner, spec.ManagementSids);
        foreach (var sid in management)
            SandboxRuntimeTempSlotContract.RequirePropagatingInheritableAllow(
                security, sid, SandboxManagedNuGetScratchAcl.ManagementRights, problems,
                string.Equals(sid, spec.HostOwner.Value, StringComparison.OrdinalIgnoreCase)
                    ? "host owner"
                    : "management identity");

        foreach (var sid in sandboxPrincipals)
        {
            SandboxRuntimeTempSlotContract.RequireExactNonPropagatingDeny(
                security.Aces, sid, SandboxManagedNuGetScratchAcl.RootDeniedRights, "scratch", problems);

            var rootMask = SandboxRuntimeTempSlotContract.EffectiveMask(security.Aces, [sid]);
            if ((rootMask & SandboxManagedNuGetScratchAcl.RootWriteRights) !=
                SandboxManagedNuGetScratchAcl.RootWriteRights)
                problems.Add($"required write: scratch principal {sid.Value} lacks key-root rights " +
                             $"(missing 0x{SandboxManagedNuGetScratchAcl.RootWriteRights & ~rootMask:x8})");
            if ((rootMask & SandboxManagedNuGetScratchAcl.RootDeniedRights) != 0)
                problems.Add($"root protection: scratch principal {sid.Value} can delete or rewrite the key root " +
                             $"(granted 0x{rootMask & SandboxManagedNuGetScratchAcl.RootDeniedRights:x8})");
            var extraRoot = rootMask & ~SandboxManagedNuGetScratchAcl.RootWriteRights;
            if (extraRoot != 0)
                problems.Add($"over-broad root rights: scratch principal {sid.Value} has rights beyond the key-root " +
                             $"template (extra 0x{extraRoot:x8})");

            foreach (var directory in new[] { false, true })
            {
                var inherited = SandboxRuntimeTempSlotContract.InheritedMask(security.Aces, [sid], directory);
                if ((inherited & SandboxManagedNuGetScratchAcl.ChildWriteRights) !=
                    SandboxManagedNuGetScratchAcl.ChildWriteRights)
                    problems.Add($"required child write: scratch principal {sid.Value} lacks inherited rights on " +
                                 $"{(directory ? "child directories" : "child files")} " +
                                 $"(missing 0x{SandboxManagedNuGetScratchAcl.ChildWriteRights & ~inherited:x8})");
                var extraChild = inherited & ~SandboxManagedNuGetScratchAcl.ChildWriteRights;
                if (extraChild != 0)
                    problems.Add($"over-broad child rights: scratch principal {sid.Value} inherits rights beyond the " +
                                 $"child template on {(directory ? "child directories" : "child files")} " +
                                 $"(extra 0x{extraChild:x8})");
            }

            foreach (var ace in security.Aces)
            {
                if (ace.Denied || !string.Equals(ace.Sid.Value, sid.Value, StringComparison.OrdinalIgnoreCase)) continue;
                var expanded = SandboxRuntimeTempSlotContract.Expand(ace.Mask);
                if (!ace.InheritOnly && (expanded & ~SandboxManagedNuGetScratchAcl.RootWriteRights) != 0)
                    problems.Add($"over-broad root rights: scratch principal {sid.Value} allow ACE on root grants " +
                                 $"rights beyond template (extra 0x{expanded & ~SandboxManagedNuGetScratchAcl.RootWriteRights:x8})");
                if ((ace.ContainerInherit || ace.ObjectInherit) &&
                    (expanded & ~SandboxManagedNuGetScratchAcl.ChildWriteRights) != 0)
                    problems.Add($"over-broad child rights: scratch principal {sid.Value} inheritable allow ACE " +
                                 $"grants rights beyond template (extra 0x{expanded & ~SandboxManagedNuGetScratchAcl.ChildWriteRights:x8})");
            }

            var propagates = security.Aces.Any(ace =>
                !ace.Denied && ace.ContainerInherit && ace.ObjectInherit && !ace.NoPropagateInherit &&
                string.Equals(ace.Sid.Value, sid.Value, StringComparison.OrdinalIgnoreCase) &&
                (SandboxRuntimeTempSlotContract.Expand(ace.Mask) & SandboxManagedNuGetScratchAcl.ChildWriteRights) ==
                SandboxManagedNuGetScratchAcl.ChildWriteRights);
            if (!propagates)
                problems.Add($"propagation flags: scratch principal {sid.Value} has no propagating inheritable write ACE");
        }

        // 子项 OWNER RIGHTS (S-1-3-4) 必须只授 READ_CONTROL 并向全部深层子项传播，关闭隐式 WRITE_DAC。
        SandboxRuntimeTempSlotContract.CheckOwnerRightsInheritance(security.Aces, problems,
                                                                   SandboxManagedNuGetScratchAcl.OwnerRightsChildRights,
                                                                   "scratch");

        var allowedPrincipals = new HashSet<string>(management, StringComparer.OrdinalIgnoreCase)
        {
            SandboxRuntimeTempSlotAcl.OwnerRightsSid.Value
        };
        foreach (var sid in sandboxPrincipals) allowedPrincipals.Add(sid.Value);
        SandboxRuntimeTempSlotContract.ReportNonAllowlistedPrincipals(security.Aces, allowedPrincipals, "scratch",
                                                                      problems);

        // 共享组存在时才模拟真实 runner 令牌：第一轮 = 共享组 ∪ 账户，第二轮 = 账户 ∪ 本次 spawn 的 restricting SID。
        if (spec.SandboxSharedSids.Count == 0 || accountSids.Count == 0) return;

        SecurityIdentifier[] firstRound       = [.. spec.SandboxSharedSids, .. accountSids];
        SecurityIdentifier[] spawnSecondRound = [.. accountSids, .. spawnRestrictingSids];

        if (!requireWritable)
        {
            // ReadOnly 令牌：本次 spawn 的 restricting SID 一个都不能换来写位——与槽位 work 的只读边界一致。
            var readOnlyWrite = CollectWriteBits(security.Aces, firstRound, spawnSecondRound, ownerInBothRounds: true);
            if (readOnlyWrite != 0)
                problems.Add("read-only write: a runner token carrying only sandbox account and read-only restricting " +
                             $"SID(s) gains write rights 0x{readOnlyWrite:x8} on the managed NuGet scratch");
            return;
        }

        var effectiveRoot = SandboxRuntimeTempSlotContract.EffectiveWriteRestrictedMask(
            security.Aces, firstRound, spawnSecondRound);
        if ((effectiveRoot & SandboxManagedNuGetScratchAcl.RootWriteRights) !=
            SandboxManagedNuGetScratchAcl.RootWriteRights)
            problems.Add("write-restricted access check: the WorkspaceWrite runner token lacks effective scratch " +
                         $"key-root write rights (missing 0x{SandboxManagedNuGetScratchAcl.RootWriteRights & ~effectiveRoot:x8})");
        if ((effectiveRoot & SandboxManagedNuGetScratchAcl.RootDeniedRights) != 0)
            problems.Add("write-restricted access check: the WorkspaceWrite runner token can delete or rewrite the " +
                         $"scratch key root (granted 0x{effectiveRoot & SandboxManagedNuGetScratchAcl.RootDeniedRights:x8})");

        foreach (var directory in new[] { false, true })
        {
            var effectiveChild = SandboxRuntimeTempSlotContract.InheritedWriteRestrictedMask(
                security.Aces, firstRound, spawnSecondRound, directory);
            if ((effectiveChild & SandboxManagedNuGetScratchAcl.ChildWriteRights) !=
                SandboxManagedNuGetScratchAcl.ChildWriteRights)
                problems.Add("write-restricted access check: the WorkspaceWrite runner token lacks effective " +
                             $"inherited scratch write rights on {(directory ? "child directories" : "child files")} " +
                             $"(missing 0x{SandboxManagedNuGetScratchAcl.ChildWriteRights & ~effectiveChild:x8})");
        }

        // 同一 DACL 上最小只读令牌（第二轮只有账户 SID）也必须零写：ReadOnly 执行不能被可写形态带出写位。
        var minimalReadOnlyWrite = CollectWriteBits(security.Aces, firstRound, accountSids, ownerInBothRounds: true);
        if (minimalReadOnlyWrite != 0)
            problems.Add("read-only write: a runner token carrying only sandbox account restricting SID(s) gains " +
                         $"write rights 0x{minimalReadOnlyWrite:x8} on the managed NuGet scratch");
    }

    private static uint CollectWriteBits(
        IReadOnlyList<SandboxRuntimeTempSlotNative.RawAce> aces,
        IReadOnlyList<SecurityIdentifier>                  firstRound,
        IReadOnlyList<SecurityIdentifier>                  secondRound,
        bool                                               ownerInBothRounds)
    {
        var root  = SandboxRuntimeTempSlotContract.EffectiveWriteRestrictedMask(aces, firstRound, secondRound) &
                    SandboxRuntimeTempSlotContract.WriteBits;
        var dir = SandboxRuntimeTempSlotContract.InheritedWriteRestrictedMask(
                      aces, firstRound, secondRound, directory: true, ownerInBothRounds) &
                  SandboxRuntimeTempSlotContract.WriteBits;
        var files = SandboxRuntimeTempSlotContract.InheritedWriteRestrictedMask(
                        aces, firstRound, secondRound, directory: false, ownerInBothRounds) &
                    SandboxRuntimeTempSlotContract.WriteBits;
        return root | dir | files;
    }

    private static SandboxRuntimeTempSlotIdentity CaptureIdentity(SafeFileHandle handle, string path)
    {
        try
        {
            SandboxRuntimeTempSlotNative.RequireDirectory(handle, path, out _);
            return SandboxRuntimeTempSlotIdentity.Capture(handle, path);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
        {
            throw new SandboxManagedNuGetScratchException(path, [$"identity: {ex.Message}"], ex);
        }
    }
}
