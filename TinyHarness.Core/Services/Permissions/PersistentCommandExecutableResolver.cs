using System.Security.Cryptography;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Permissions;

/// <summary>
///     <para>已验证的可执行文件解析结果，包含规范最终路径、文件身份与内容 SHA-256 摘要。</para>
///     <para>A verified executable resolution result carrying the canonical final path, file identity, and SHA-256 digest.</para>
/// </summary>
public sealed record ResolvedCommandExecutable(
    string              Path,
    SandboxFileIdentity Identity,
    string              Sha256);

/// <summary>
///     <para>
///         为持久宿主命令规则解析并验证直接启动的可执行文件：支持绝对路径与经 PATH 解析的裸命令名，
///         冻结真实文件身份，并拒绝脚本、解释器与不可验证目标。
///     </para>
///     <para>
///         Resolves and validates directly launched executables for persistent host command rules: supports
///         absolute paths and PATH-resolved bare command names, freezes the file identity, and rejects scripts,
///         shell interpreters, and unverifiable targets.
///     </para>
/// </summary>
public static class PersistentCommandExecutableResolver
{
    private static readonly HashSet<string> DisallowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1",
        ".vbs", ".vbe", ".js", ".mjs", ".cjs", ".jse", ".wsf", ".wsh",
        ".sh", ".bash", ".zsh", ".fish", ".ksh", ".csh",
        ".py", ".pyw", ".rb", ".pl", ".pm", ".php", ".lua", ".awk", ".tcl", ".r", ".jl"
    };

    private static readonly HashSet<string> DisallowedInterpreterStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd",
        "powershell", "pwsh",
        "bash", "sh", "zsh", "dash", "ash", "fish", "ksh", "csh", "tcsh",
        "wsl", "busybox", "git-bash",
        "wscript", "cscript", "mshta",
        "python", "pythonw", "py", "pypy",
        "node", "deno", "bun",
        "ruby", "irb",
        "perl", "php", "lua", "luajit",
        "awk", "gawk", "mawk", "nawk",
        "tclsh", "wish", "rscript", "julia", "groovy", "jshell"
    };

    private static readonly string[] VersionedInterpreterPrefixes =
    [
        "pythonw", "python", "pypy", "ruby", "perl", "php", "luajit", "lua",
        "tclsh", "wish", "node", "pwsh", "bash", "ksh", "zsh", "groovy"
    ];

    /// <summary>
    ///     <para>判断绝对或裸命令名是否指向可被持久规则绑定的已验证可执行文件，并冻结其文件身份。</para>
    ///     <para>
    ///         Determines whether an absolute path or bare command name resolves to a verified executable eligible
    ///         for persistent rule binding, freezing its file identity.
    ///     </para>
    /// </summary>
    public static bool TryResolve(
        string rawExecutable, string? workingDirectory,
        out ResolvedCommandExecutable? resolved, out string? error) =>
        TryResolve(rawExecutable, workingDirectory, null, out resolved, out error);

    /// <summary>
    ///     <para>
    ///         同上，并把读取准入判定作用在「实际打开句柄解析出的最终落点」上：
    ///         判定不通过则不读取内容，避免分类后落点变化导致审批前读取未核准对象。
    ///     </para>
    ///     <para>
    ///         As above, applying the read-admission check to the final landing resolved from the actual opened
    ///         handle: a rejection means no content is read, so a landing change after classification cannot cause
    ///         an unapproved read before approval.
    ///     </para>
    /// </summary>
    public static bool TryResolve(
        string rawExecutable, string? workingDirectory, ReadAdmissionCheck? readAllowed,
        out ResolvedCommandExecutable? resolved, out string? error)
    {
        resolved = null;
        error    = null;

        if (string.IsNullOrWhiteSpace(rawExecutable))
        {
            error = "Executable path is required.";
            return false;
        }

        var trimmed = rawExecutable.Trim();
        var candidatePath = IsPathLike(trimmed)
            ? TryNormalizePath(trimmed, workingDirectory, out error)
            : TryResolveFromPath(trimmed, out error);
        if (candidatePath is null) return false;

        return TryVerifyCandidate(candidatePath, true, readAllowed, out resolved, out error);
    }

    /// <summary>
    ///     <para>
    ///         只解析规则可执行文件的当前最终路径与文件身份，不读取内容、不做名称准入检查：
    ///         供加载期先比身份、只有身份仍等于确认记录时才读内容的路径使用。
    ///     </para>
    ///     <para>
    ///         Resolves only the current final path and file identity of a rule executable, without reading
    ///         content or applying name admission: used by load-time checks that compare identity first and read
    ///         content only when the identity still matches the confirmation record.
    ///     </para>
    /// </summary>
    public static bool TryResolveFileIdentityForRuleIdentity(
        string absolutePath, out SandboxFileIdentity? identity, out string? error)
    {
        identity = null;
        error    = null;

        if (string.IsNullOrWhiteSpace(absolutePath) || !Path.IsPathFullyQualified(absolutePath.Trim()))
        {
            error = "Rule executable must be a fully qualified absolute path.";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(absolutePath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid executable path '{absolutePath}': {ex.Message}";
            return false;
        }

        identity = SandboxFinalPathResolver.TryResolveFileIdentity(full);
        if (identity is null)
        {
            error = $"Executable '{full}' does not exist or its file identity could not be verified.";
            return false;
        }

        return true;
    }

    /// <summary>
    ///     <para>
    ///         只解析候选可执行文件路径，不读取内容、不计算哈希：供授权前的资源边界检查使用，
    ///         使保护路径上的候选目标在发生任何内容读取之前就被拒绝。默认按持久规则准入拒绝
    ///         已知解释器与脚本名称。
    ///     </para>
    ///     <para>
    ///         Resolves only the candidate executable path without reading content or hashing it, for
    ///         resource-boundary checks before authorization so protected candidates are refused before any
    ///         content read. Known interpreter and script names are refused by default under the persistent-rule
    ///         admission policy.
    ///     </para>
    /// </summary>
    public static bool TryResolveCandidatePath(
        string rawExecutable, string? workingDirectory, out string? candidatePath, out string? error) =>
        TryResolveCandidatePath(rawExecutable, workingDirectory, true, out candidatePath, out error);

    /// <summary>
    ///     <para>
    ///         只解析单次宿主审批的启动目标候选路径：与持久规则不同，显式单次审批允许解释器与脚本，
    ///         因此不应用名称排除，只用于在读取目标前做资源边界检查。
    ///     </para>
    ///     <para>
    ///         Resolves the launch-target candidate path for a single host approval: unlike persistent rules, an
    ///         explicit single-operation approval may run interpreters and scripts, so name exclusions are not
    ///         applied; the result feeds the resource-boundary check before the target is read.
    ///     </para>
    /// </summary>
    public static bool TryResolveLaunchCandidatePath(
        string rawExecutable, string? workingDirectory, out string? candidatePath, out string? error) =>
        TryResolveCandidatePath(rawExecutable, workingDirectory, false, out candidatePath, out error);

    private static bool TryResolveCandidatePath(
        string rawExecutable, string? workingDirectory, bool enforceDisallowed,
        out string? candidatePath, out string? error)
    {
        candidatePath = null;
        error         = null;

        if (string.IsNullOrWhiteSpace(rawExecutable))
        {
            error = "Executable path is required.";
            return false;
        }

        var trimmed = rawExecutable.Trim();
        candidatePath = IsPathLike(trimmed)
            ? TryNormalizePath(trimmed, workingDirectory, out error)
            : TryResolveFromPath(trimmed, enforceDisallowed, out error);
        if (candidatePath is null) return false;

        if (enforceDisallowed && IsDisallowedExecutable(candidatePath))
        {
            error         = $"Shell interpreters and scripts ('{Path.GetFileName(candidatePath)}') cannot be bound to persistent host rules.";
            candidatePath = null;
            return false;
        }

        return true;
    }

    /// <summary>
    ///     <para>
    ///         解析并验证单次宿主审批的启动目标：允许解释器与脚本（显式单次审批绑定完整参数），
    ///         冻结最终路径、文件身份与内容摘要，供审批卡展示与启动时复核。
    ///     </para>
    ///     <para>
    ///         Resolves and verifies the launch target for a single host approval: interpreters and scripts are
    ///         allowed (an explicit single approval binds the exact argument array), and the final path, file
    ///         identity, and content digest are frozen for the approval card and launch-time re-verification.
    ///     </para>
    /// </summary>
    public static bool TryResolveForLaunch(
        string rawExecutable, string? workingDirectory,
        out ResolvedCommandExecutable? resolved, out string? error) =>
        TryResolveForLaunch(rawExecutable, workingDirectory, null, out resolved, out error);

    /// <summary>
    ///     <para>
    ///         同上，并把读取准入判定作用在实际句柄解析出的最终落点上，通过后才读取内容。
    ///     </para>
    ///     <para>
    ///         As above, applying the read-admission check to the final landing resolved from the actual handle;
    ///         content is read only after it passes.
    ///     </para>
    /// </summary>
    public static bool TryResolveForLaunch(
        string rawExecutable, string? workingDirectory, ReadAdmissionCheck? readAllowed,
        out ResolvedCommandExecutable? resolved, out string? error)
    {
        resolved = null;
        error    = null;

        if (!TryResolveLaunchCandidatePath(rawExecutable, workingDirectory, out var candidatePath, out error) ||
            candidatePath is null)
            return false;

        return TryVerifyCandidate(candidatePath, false, readAllowed, out resolved, out error);
    }

    /// <summary>
    ///     <para>严格校验规则中保存的绝对可执行文件路径并捕获其当前文件身份。</para>
    ///     <para>Strictly validates an absolute executable path stored in a rule and captures its current identity.</para>
    /// </summary>
    public static bool TryResolveAbsolute(
        string absolutePath, out ResolvedCommandExecutable? resolved, out string? error) =>
        TryResolveAbsolute(absolutePath, null, out resolved, out error);

    /// <summary>
    ///     <para>
    ///         同上，并把读取准入判定作用在实际句柄解析出的最终落点上。
    ///     </para>
    ///     <para>
    ///         As above, applying the read-admission check to the final landing resolved from the actual handle.
    ///     </para>
    /// </summary>
    public static bool TryResolveAbsolute(
        string absolutePath, ReadAdmissionCheck? readAllowed,
        out ResolvedCommandExecutable? resolved, out string? error)
    {
        resolved = null;
        error    = null;

        if (string.IsNullOrWhiteSpace(absolutePath) || !Path.IsPathFullyQualified(absolutePath.Trim()))
        {
            error = "Rule executable must be a fully qualified absolute path.";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(absolutePath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid executable path '{absolutePath}': {ex.Message}";
            return false;
        }

        return TryVerifyCandidate(full, true, readAllowed, out resolved, out error);
    }

    /// <summary>
    ///     <para>校验给定路径当前指向的文件身份是否与冻结身份完全一致。</para>
    ///     <para>Verifies whether the current file identity at the path matches the frozen identity exactly.</para>
    /// </summary>
    public static bool MatchesIdentity(SandboxFileIdentity current, SandboxFileIdentity expected) =>
        string.Equals(current.FinalPath, expected.FinalPath, PathComparison) &&
        current.VolumeSerialNumber == expected.VolumeSerialNumber            &&
        current.FileIndexHigh      == expected.FileIndexHigh                 &&
        current.FileIndexLow       == expected.FileIndexLow;

    /// <summary>
    ///     <para>校验当前解析到的可执行文件身份与内容哈希是否与预期完全一致。</para>
    ///     <para>Verifies whether the resolved executable identity and content digest match the expected snapshot.</para>
    /// </summary>
    public static bool Matches(
        ResolvedCommandExecutable current, SandboxFileIdentity expectedIdentity, string expectedSha256) =>
        MatchesIdentity(current.Identity, expectedIdentity) &&
        string.Equals(current.Sha256, expectedSha256, StringComparison.Ordinal);

    /// <summary>
    ///     <para>
    ///         以只读且禁止其他进程写入/删除（<see cref="FileShare.Read" />）的方式打开目标可执行文件，
    ///         在持有句柄期间复核其最终路径、文件身份与内容 SHA-256；校验通过时返回保持打开的句柄，
    ///         供宿主进程启动完成后释放，封闭复核到启动之间的 TOCTOU 窗口。
    ///     </para>
    ///     <para>
    ///         Opens the target executable read-only with <see cref="FileShare.Read" /> (blocking concurrent
    ///         writers and deletes/renames), verifies its canonical path, file identity, and SHA-256 while
    ///         holding the handle, and returns the open handle to keep the binary immutable until process start completes.
    ///     </para>
    /// </summary>
    public static bool TryOpenAndVerifyLocked(
        string resolvedExecutablePath, SandboxFileIdentity expectedIdentity, string expectedSha256,
        out FileStream? lockedHandle, out string? error, bool allowInterpreters = false,
        ReadAdmissionCheck? readAllowed = null)
    {
        lockedHandle = null;
        error        = null;

        if (string.IsNullOrWhiteSpace(resolvedExecutablePath) ||
            !Path.IsPathFullyQualified(resolvedExecutablePath))
        {
            error = "Resolved executable path must be a fully qualified absolute path.";
            return false;
        }

        if (!allowInterpreters && IsDisallowedExecutable(resolvedExecutablePath))
        {
            error = $"Executable '{resolvedExecutablePath}' is a shell interpreter or script and cannot be verified for persistent host launch.";
            return false;
        }

        FileStream? handle = null;
        try
        {
            handle = new FileStream(resolvedExecutablePath, FileMode.Open, FileAccess.Read, FileShare.Read);

            // 身份与最终路径从「已打开的这个句柄」读取，而不是按路径重新解析：
            // 校验对象与随后读内容的对象必须是同一个，路径在两步之间变化不会让校验落空。
            var liveIdentity = SandboxFinalPathResolver.TryReadFileIdentity(handle.SafeFileHandle,
                                                                            resolvedExecutablePath);
            if (liveIdentity is null || !MatchesIdentity(liveIdentity, expectedIdentity))
            {
                error = $"Executable '{resolvedExecutablePath}' identity changed before process launch.";
                handle.Dispose();
                return false;
            }

            if (!allowInterpreters && IsDisallowedExecutable(liveIdentity.FinalPath))
            {
                error = $"Resolved executable '{liveIdentity.FinalPath}' is a shell interpreter or script.";
                handle.Dispose();
                return false;
            }

            // 资源准入以这个句柄的最终落点为准；不通过则不读内容。
            if (readAllowed is not null && !readAllowed(liveIdentity.FinalPath))
            {
                error = $"Executable '{liveIdentity.FinalPath}' is outside the targets readable before approval.";
                handle.Dispose();
                return false;
            }

            var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(handle));
            if (!string.Equals(digest, expectedSha256, StringComparison.Ordinal))
            {
                error = $"Executable '{resolvedExecutablePath}' content hash changed before process launch.";
                handle.Dispose();
                return false;
            }

            lockedHandle = handle;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            handle?.Dispose();
            error = $"Could not lock and verify executable '{resolvedExecutablePath}' before launch: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    ///     <para>
    ///         先解析候选可执行文件路径与文件身份，仅当与已确认规则的文件身份一致时才读取内容并核对 SHA-256，
    ///         避免在权限匹配阶段读取或哈希未确认的任意宿主文件。
    ///     </para>
    ///     <para>
    ///         Resolves the candidate executable path and file identity first, and reads/hashes file contents only
    ///         after the identity matches the confirmed rule, avoiding content reads of unconfirmed host files.
    ///     </para>
    /// </summary>
    public static bool TryVerifyAgainstConfirmation(
        string rawExecutable, string? workingDirectory,
        SandboxFileIdentity confirmedIdentity, string confirmedSha256,
        out ResolvedCommandExecutable? resolved) =>
        TryVerifyAgainstConfirmation(rawExecutable, workingDirectory, confirmedIdentity, confirmedSha256, null,
                                    out resolved);

    /// <summary>
    ///     <para>
    ///         同上，并在同一句柄的最终落点上执行读取准入判定；判定通过后才计算内容哈希。
    ///     </para>
    ///     <para>
    ///         As above, applying the read-admission check to the same handle's final landing; the content hash is
    ///         computed only after it passes.
    ///     </para>
    /// </summary>
    public static bool TryVerifyAgainstConfirmation(
        string rawExecutable, string? workingDirectory,
        SandboxFileIdentity confirmedIdentity, string confirmedSha256, ReadAdmissionCheck? readAllowed,
        out ResolvedCommandExecutable? resolved)
    {
        resolved = null;
        if (string.IsNullOrWhiteSpace(rawExecutable) || string.IsNullOrWhiteSpace(confirmedSha256)) return false;

        var trimmed = rawExecutable.Trim();
        var candidatePath = IsPathLike(trimmed)
            ? TryNormalizePath(trimmed, workingDirectory, out _)
            : TryResolveFromPath(trimmed, out _);
        if (candidatePath is null || IsDisallowedExecutable(candidatePath)) return false;

        // 先以只读且禁止写入/删除的共享模式打开候选，再从该句柄取最终路径与身份：
        // 身份校验通过后才在同一句柄上读内容，保证校验与读取是同一个对象。
        FileStream? handle = null;
        try
        {
            handle = new FileStream(candidatePath, FileMode.Open, FileAccess.Read,
                                    FileShare.ReadWrite | FileShare.Delete);
            var identity = SandboxFinalPathResolver.TryReadFileIdentity(handle.SafeFileHandle, candidatePath);
            if (identity is null ||
                IsDisallowedExecutable(identity.FinalPath) ||
                !MatchesIdentity(identity, confirmedIdentity))
                return false;

            // 资源准入以这个句柄的最终落点为准；不通过则不读内容。
            if (readAllowed is not null && !readAllowed(identity.FinalPath)) return false;

            var sha256 = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(handle));
            if (!string.Equals(sha256, confirmedSha256, StringComparison.Ordinal)) return false;

            resolved = new ResolvedCommandExecutable(identity.FinalPath, identity, sha256);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            return false;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    /// <summary>
    ///     <para>校验路径是否为允许持久规则绑定的非脚本、非解释器可执行文件。</para>
    ///     <para>Checks whether a path is a non-script, non-interpreter executable eligible for persistent rules.</para>
    /// </summary>
    public static bool IsDisallowedExecutable(string path)
    {
        var fileName  = Path.GetFileName(path);
        var extension = Path.GetExtension(path);
        if (!string.IsNullOrEmpty(extension) && DisallowedExtensions.Contains(extension)) return true;

        var stem = extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(fileName)
            : fileName;
        if (string.IsNullOrEmpty(stem)) return false;
        if (DisallowedInterpreterStems.Contains(stem)) return true;

        foreach (var prefix in VersionedInterpreterPrefixes)
        {
            if (stem.Length > prefix.Length &&
                stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                IsVersionSuffix(stem.AsSpan(prefix.Length)))
                return true;
        }

        return false;
    }

    private static bool IsVersionSuffix(ReadOnlySpan<char> suffix)
    {
        if (suffix.IsEmpty || !char.IsAsciiDigit(suffix[0])) return false;
        foreach (var ch in suffix)
            if (!char.IsAsciiDigit(ch) && ch != '.')
                return false;
        return true;
    }

    private static bool TryVerifyCandidate(
        string fullPath, out ResolvedCommandExecutable? resolved, out string? error) =>
        TryVerifyCandidate(fullPath, true, out resolved, out error);

    /// <summary>
    ///     <para>
    ///         读取准入判定：对实际句柄解析出的最终落点调用；返回 false 时不得读取内容。
    ///         由调用方注入具体的资源分类策略，使边界检查与将要读取的对象一致。
    ///     </para>
    ///     <para>
    ///         Read-admission check invoked with the final landing resolved from the actual handle; returning
    ///         false forbids reading content. Callers inject the concrete resource-classification policy so the
    ///         boundary check applies to the very object that would be read.
    ///     </para>
    /// </summary>
    public delegate bool ReadAdmissionCheck(string finalPath);

    private static bool TryVerifyCandidate(
        string fullPath, bool enforceDisallowed,
        out ResolvedCommandExecutable? resolved, out string? error) =>
        TryVerifyCandidate(fullPath, enforceDisallowed, null, out resolved, out error);

    private static bool TryVerifyCandidate(
        string fullPath, bool enforceDisallowed, ReadAdmissionCheck? readAllowed,
        out ResolvedCommandExecutable? resolved, out string? error)
    {
        resolved = null;
        error    = null;

        if (enforceDisallowed && IsDisallowedExecutable(fullPath))
        {
            error = $"Shell interpreters and scripts ('{Path.GetFileName(fullPath)}') cannot be bound to persistent host rules.";
            return false;
        }

        // 从实际打开的句柄取最终路径与身份，校验通过后在同一句柄上读内容：
        // 路径在校验与读取之间被替换时不会出现「校验旧对象、读取新对象」。
        // 共享模式允许其它进程照常写入/替换（与历史行为一致），身份仍绑定这个句柄。
        FileStream? handle = null;
        try
        {
            handle = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                                    FileShare.ReadWrite | FileShare.Delete);
            var identity = SandboxFinalPathResolver.TryReadFileIdentity(handle.SafeFileHandle, fullPath);
            if (identity is null)
            {
                error = $"Executable '{fullPath}' does not exist or its file identity could not be verified.";
                return false;
            }

            if (enforceDisallowed && IsDisallowedExecutable(identity.FinalPath))
            {
                error = $"Resolved executable '{identity.FinalPath}' is a shell interpreter or script and cannot be bound to persistent host rules.";
                return false;
            }

            // 资源准入以「这个句柄的最终落点」为准：分类后到打开前落点变化时，读取被拒绝。
            if (readAllowed is not null && !readAllowed(identity.FinalPath))
            {
                error = $"Executable '{identity.FinalPath}' is outside the targets readable before approval.";
                return false;
            }

            var sha256 = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(handle));
            resolved = new ResolvedCommandExecutable(identity.FinalPath, identity, sha256);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            error = $"Could not read executable '{fullPath}' for identity verification: {ex.Message}";
            return false;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static bool TryComputeFileSha256(string path, out string? digest, out string? error)
    {
        digest = null;
        error  = null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                                              FileShare.ReadWrite | FileShare.Delete);
            var hash = SHA256.HashData(stream);
            digest = "sha256:" + Convert.ToHexStringLower(hash);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not read executable '{path}' for identity verification: {ex.Message}";
            return false;
        }
    }

    private static string? TryNormalizePath(string rawPath, string? workingDirectory, out string? error)
    {
        error = null;
        try
        {
            if (Path.IsPathFullyQualified(rawPath)) return Path.GetFullPath(rawPath);
            if (string.IsNullOrWhiteSpace(workingDirectory))
            {
                error = $"Executable '{rawPath}' must be an absolute path.";
                return null;
            }

            return Path.GetFullPath(Path.Combine(workingDirectory, rawPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid executable path '{rawPath}': {ex.Message}";
            return null;
        }
    }

    private static string? TryResolveFromPath(string bareName, out string? error) =>
        TryResolveFromPath(bareName, true, out error);

    private static string? TryResolveFromPath(string bareName, bool enforceDisallowed, out string? error)
    {
        error = null;
        if (enforceDisallowed && IsDisallowedExecutable(bareName))
        {
            error = $"Shell interpreters and scripts ('{bareName}') cannot be bound to persistent host rules.";
            return null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            error = $"Cannot resolve bare command '{bareName}' because PATH is empty.";
            return null;
        }

        var extensions = GetCandidateExtensions(bareName);
        foreach (var rawEntry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = rawEntry.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) continue;

            foreach (var extension in extensions)
            {
                string candidate;
                try
                {
                    candidate = Path.GetFullPath(Path.Combine(directory, bareName + extension));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                if (!File.Exists(candidate)) continue;
                return candidate;
            }
        }

        error = $"Could not resolve bare command '{bareName}' to a verified executable on PATH.";
        return null;
    }

    private static IReadOnlyList<string> GetCandidateExtensions(string bareName)
    {
        if (!OperatingSystem.IsWindows()) return [string.Empty];

        if (!string.IsNullOrEmpty(Path.GetExtension(bareName))) return [string.Empty];

        var pathExt = Environment.GetEnvironmentVariable("PATHEXT");
        if (string.IsNullOrWhiteSpace(pathExt)) return [".exe", ".com"];

        var list = new List<string>();
        foreach (var ext in pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = ext.Trim();
            if (trimmed.Length == 0) continue;
            if (!trimmed.StartsWith('.')) trimmed = "." + trimmed;
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) list.Add(trimmed);
        }

        return list.Count == 0 ? [".exe", ".com"] : list;
    }

    private static bool IsPathLike(string executable) =>
        Path.IsPathRooted(executable)                    ||
        executable.Contains(Path.DirectorySeparatorChar) ||
        executable.Contains(Path.AltDirectorySeparatorChar);

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
