using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Permissions;

/// <summary>
///     <para>
///         持久命令规则文件（<c>rules/default.rules.json</c>）的路径定位、严格 JSON 编解码、归一化修订计算、
///         跨进程锁与原子替换提交。
///     </para>
///     <para>
///         Path resolution, strict JSON serialization, canonical revision hashing, cross-process locking, and
///         atomic replacement for the persistent command rules file (<c>rules/default.rules.json</c>).
///     </para>
/// </summary>
public static class PersistentCommandRuleStore
{
    public const string RulesDirectoryName = "rules";
    public const string RulesFileName      = "default.rules.json";
    public const string AuditFileName      = "rules-audit.jsonl";
    public const string RevocationLedgerFileName = "revoked-confirmations.json";
    public const string LockSuffix         = ".lock";

    private const int MaximumRuleIdLength    = 128;
    private const int MaximumArguments       = 256;
    private const int MaximumArgumentLength  = 32 * 1024;
    private const int LockTimeoutMs          = 5000;
    private const int LockRetryDelayMs       = 25;

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactJsonOptions  = new() { WriteIndented = false };
    private static readonly JsonDocumentOptions RevocationJsonOptions = new() { AllowDuplicateProperties = false };
    private static readonly Encoding            RevocationEncoding    = new UTF8Encoding(true, true);

    /// <summary>
    ///     <para>按有效用户配置文件路径定位规则目录（<c>&lt;user-config-dir&gt;/rules</c>）。</para>
    ///     <para>Resolves the rules directory (<c>&lt;user-config-dir&gt;/rules</c>) from the effective user config path.</para>
    /// </summary>
    public static string GetRulesDirectory(string userConfigPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userConfigPath);
        var configDir = Path.GetDirectoryName(Path.GetFullPath(userConfigPath))
                     ?? throw new InvalidDataException($"Could not determine config directory from '{userConfigPath}'.");
        return Path.Combine(configDir, RulesDirectoryName);
    }

    /// <summary>
    ///     <para>按有效用户配置文件路径定位默认规则文件路径（<c>rules/default.rules.json</c>）。</para>
    ///     <para>Resolves the default rules file path (<c>rules/default.rules.json</c>) from the effective user config path.</para>
    /// </summary>
    public static string GetDefaultRulesFilePath(string userConfigPath) =>
        Path.Combine(GetRulesDirectory(userConfigPath), RulesFileName);

    /// <summary>
    ///     <para>确保规则目录已存在且不是符号链接/联接点，便于沙箱组合时提前建立 OS 拒读保护。</para>
    ///     <para>Ensures the rules directory exists and is not a symlink/junction so sandbox composition can protect it immediately.</para>
    /// </summary>
    public static string EnsureRulesDirectoryReady(string rulesDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesDirectory);
        var fullDir = Path.GetFullPath(rulesDirectory);
        Directory.CreateDirectory(fullDir);
        var attributes = File.GetAttributes(fullDir);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Command rules directory '{fullDir}' cannot be a symbolic link or junction.");
        return fullDir;
    }

    /// <summary>
    ///     <para>返回规则文件对应的跨进程锁路径。</para>
    ///     <para>Returns the cross-process lock file path for a rules file.</para>
    /// </summary>
    public static string GetLockFilePath(string rulesFilePath) => rulesFilePath + LockSuffix;

    /// <summary>
    ///     <para>返回规则目录内可信授权变更审计日志路径（<c>rules/rules-audit.jsonl</c>）。</para>
    ///     <para>Returns the trusted rule-change audit log path (<c>rules/rules-audit.jsonl</c>) inside the rules directory.</para>
    /// </summary>
    public static string GetAuditFilePath(string rulesFilePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(rulesFilePath))
                     ?? throw new InvalidDataException($"Could not determine rules directory from '{rulesFilePath}'.");
        return Path.Combine(directory, AuditFileName);
    }

    /// <summary>
    ///     <para>以带转义的 JSON 数组格式展示参数列表，避免含逗号参数与多参数混淆。</para>
    ///     <para>Formats an argument list as an escaped JSON array so embedded commas cannot be confused with separate items.</para>
    /// </summary>
    public static string FormatArgumentsJson(IReadOnlyList<string> arguments) =>
        BuildStringArray(arguments).ToJsonString(CompactJsonOptions);

    /// <summary>
    ///     <para>计算规则文件当前原始字节的 SHA-256 摘要，用于重置损坏文件前的锁内快照复核。</para>
    ///     <para>Computes the SHA-256 digest of the raw rules file bytes for lock-time verification before resetting a corrupt file.</para>
    /// </summary>
    public static string ReadRawFileHash(string rulesFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesFilePath);
        var fullPath = Path.GetFullPath(rulesFilePath);
        if (!ValidatePathSafety(fullPath)) return "missing";

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                                              FileShare.ReadWrite | FileShare.Delete);
            return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return "missing";
        }
    }

    /// <summary>
    ///     <para>从同一份原始字节计算重置基线并解码规则文本。</para>
    ///     <para>Computes the reset baseline and decodes the rules text from the same raw bytes.</para>
    /// </summary>
    internal static async Task<(string Hash, string? Json)> ReadResetSnapshotAsync(
        string fullPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidatePathSafety(fullPath)) return ("missing", null);

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ("missing", null);
        }

        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        return ("sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)), json);
    }

    /// <summary>
    ///     <para>同步获取规则文件的跨进程独占锁，供同步读取路径持久化观察到的撤销。</para>
    ///     <para>Synchronously acquires the cross-process exclusive lock for persisting observed revocations on sync paths.</para>
    /// </summary>
    public static FileStream OpenLockSync(string rulesFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesFilePath);
        var fullPath  = Path.GetFullPath(rulesFilePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        ValidateContainerSafety(fullPath);

        var lockPath = GetLockFilePath(fullPath);
        ValidateLockFileSafety(lockPath);
        var deadline = Environment.TickCount64 + LockTimeoutMs;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(LockRetryDelayMs);
            }
            catch (IOException ex)
            {
                throw new IOException($"Could not acquire the command-rules lock '{lockPath}' within {LockTimeoutMs} ms; retry the operation.",
                                      ex);
            }
        }
    }

    /// <summary>
    ///     <para>在已持有跨进程锁的前提下，向规则目录内的审计日志追加一条结构化记录。</para>
    ///     <para>Appends one structured record to the rules audit log while the caller holds the cross-process lock.</para>
    /// </summary>
    public static async Task AppendAuditLockedAsync(
        string rulesFilePath, JsonObject entry, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesFilePath);
        ArgumentNullException.ThrowIfNull(entry);

        var fullPath  = Path.GetFullPath(rulesFilePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        ValidateContainerSafety(fullPath);

        var auditPath = GetAuditFilePath(fullPath);
        ValidateLockFileSafety(auditPath);
        var line = entry.ToJsonString(CompactJsonOptions) + Environment.NewLine;
        await File.AppendAllTextAsync(auditPath, line, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>在已持有跨进程锁的前提下同步追加审计记录。</para>
    ///     <para>Synchronously appends an audit record while the caller holds the cross-process lock.</para>
    /// </summary>
    public static void AppendAuditLockedSync(string rulesFilePath, JsonObject entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesFilePath);
        ArgumentNullException.ThrowIfNull(entry);

        var fullPath  = Path.GetFullPath(rulesFilePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        ValidateContainerSafety(fullPath);

        var auditPath = GetAuditFilePath(fullPath);
        ValidateLockFileSafety(auditPath);
        var line = entry.ToJsonString(CompactJsonOptions) + Environment.NewLine;
        File.AppendAllText(auditPath, line);
    }

    /// <summary>
    ///     <para>获取规则文件的跨进程独占锁；等待期间响应取消，超时抛出带锁路径的 IOException。</para>
    ///     <para>
    ///         Acquires the cross-process exclusive lock for the rules file; honors cancellation while waiting and
    ///         throws an IOException naming the lock path on timeout.
    ///     </para>
    /// </summary>
    public static async Task<FileStream> OpenLockAsync(string rulesFilePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesFilePath);
        var fullPath  = Path.GetFullPath(rulesFilePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        ValidateContainerSafety(fullPath);

        var lockPath = GetLockFilePath(fullPath);
        ValidateLockFileSafety(lockPath);
        var deadline = Environment.TickCount64 + LockTimeoutMs;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(LockRetryDelayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new IOException($"Could not acquire the command-rules lock '{lockPath}' within {LockTimeoutMs} ms; retry the operation.",
                                      ex);
            }
        }
    }

    /// <summary>
    ///     <para>读取并严格校验规则文件；文件不存在返回空规则集。路径异常、格式损坏或未知版本抛出异常。</para>
    ///     <para>
    ///         Loads and strictly validates the rules file; returns an empty rule set if missing. Throws on path
    ///         violations, malformed JSON, or unknown schema versions.
    ///     </para>
    /// </summary>
    public static async Task<PersistentCommandRuleSet> LoadAsync(
        string rulesFilePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesFilePath);
        var fullPath = Path.GetFullPath(rulesFilePath);
        var json     = await ReadRulesJsonAsync(fullPath, cancellationToken).ConfigureAwait(false);
        return ParseRulesJson(json, fullPath);
    }

    /// <summary>
    ///     <para>同步读取并严格校验规则文件，供同步权限求值与派发复核路径使用。</para>
    ///     <para>Synchronously loads and strictly validates the rules file for synchronous evaluation and dispatch revalidation.</para>
    /// </summary>
    public static PersistentCommandRuleSet LoadSync(string rulesFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesFilePath);
        var fullPath = Path.GetFullPath(rulesFilePath);
        return ParseRulesJson(ReadRulesJsonSync(fullPath), fullPath);
    }

    /// <summary>
    ///     <para>校验完整路径并读取规则文件原文。文件缺失时返回空值。</para>
    ///     <para>Validates the full path and reads the rules file text. Returns null when the file is absent.</para>
    /// </summary>
    internal static async Task<string?> ReadRulesJsonAsync(string fullPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidatePathSafety(fullPath)) return null;

        try
        {
            return await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>同步校验完整路径并读取规则文件原文。文件缺失时返回空值。</para>
    ///     <para>Synchronously validates the full path and reads the rules file text. Returns null when the file is absent.</para>
    /// </summary>
    internal static string? ReadRulesJsonSync(string fullPath)
    {
        if (!ValidatePathSafety(fullPath)) return null;

        try
        {
            return File.ReadAllText(fullPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>在已持有跨进程锁的前提下校验、归一化并通过同目录原子替换写入规则文件。</para>
    ///     <para>Validates, normalizes, and atomically replaces the rules file while the caller holds the cross-process lock.</para>
    /// </summary>
    public static Task WriteLockedAsync(
        string rulesFilePath, PersistentCommandRuleSet ruleSet, CancellationToken cancellationToken,
        Action? beforeCommit = null) =>
        WriteLockedAsync(rulesFilePath, ruleSet, cancellationToken, beforeCommit, null);

    internal static async Task WriteLockedAsync(
        string rulesFilePath, PersistentCommandRuleSet ruleSet, CancellationToken cancellationToken,
        Action? beforeCommit, Func<CancellationToken, Task>? validateBeforeReplaceAsync,
        bool requireExistingDestination = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesFilePath);
        ArgumentNullException.ThrowIfNull(ruleSet);

        var normalized = NormalizeRuleSet(ruleSet);
        var fullPath   = Path.GetFullPath(rulesFilePath);
        var directory  = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        ValidatePathSafety(fullPath);

        var content  = WriteRoot(normalized).ToJsonString(IndentedJsonOptions) + Environment.NewLine;
        var tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);
            await AtomicFileReplacement.CommitAsync(tempPath, fullPath, cancellationToken,
                                                    beforeAttempt: () =>
                                                    {
                                                        ValidatePathSafety(fullPath);
                                                        beforeCommit?.Invoke();
                                                    },
                                                    destinationExists: path => requireExistingDestination ||
                                                                               ReadAttributesIfPresent(path) is not null,
                                                    validateBeforeAttemptAsync: validateBeforeReplaceAsync)
                                       .ConfigureAwait(false);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    /// <summary>
    ///     <para>校验并归一化单条规则（规范化路径、工作目录与参数）。</para>
    ///     <para>Validates and normalizes a single rule (canonicalizing paths, working directory, and arguments).</para>
    /// </summary>
    public static PersistentCommandRule NormalizeRule(PersistentCommandRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var id = rule.Id?.Trim() ?? string.Empty;
        ValidateRuleId(id);

        if (!string.Equals(rule.Decision, PersistentCommandRule.AllowDecision, StringComparison.Ordinal))
            throw new InvalidDataException($"Rule '{id}' has unsupported decision '{rule.Decision}'; only '{PersistentCommandRule.AllowDecision}' is supported.");

        if (!string.Equals(rule.ExecutionScope, PersistentCommandRule.HostScope, StringComparison.Ordinal))
            throw new InvalidDataException($"Rule '{id}' has unsupported executionScope '{rule.ExecutionScope}'; only '{PersistentCommandRule.HostScope}' is supported.");

        if (!Enum.IsDefined(rule.Match))
            throw new InvalidDataException($"Rule '{id}' has unsupported match mode.");

        var rawWorkspace = rule.WorkspaceRoot?.Trim() ?? string.Empty;
        ValidateNoControlChars(rawWorkspace, $"rules[{id}].workspaceRoot");
        if (string.IsNullOrWhiteSpace(rawWorkspace) || !Path.IsPathFullyQualified(rawWorkspace))
            throw new InvalidDataException($"Rule '{id}' workspaceRoot must be a fully qualified absolute path.");

        string workspaceRoot;
        try
        {
            workspaceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawWorkspace));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException($"Rule '{id}' workspaceRoot is invalid: {ex.Message}", ex);
        }

        var rawWorkingDirectory = string.IsNullOrWhiteSpace(rule.WorkingDirectory) ? "." : rule.WorkingDirectory.Trim();
        ValidateNoControlChars(rawWorkingDirectory, $"rules[{id}].workingDirectory");
        if (Path.IsPathRooted(rawWorkingDirectory))
            throw new InvalidDataException($"Rule '{id}' workingDirectory must be relative to workspaceRoot.");

        string resolvedWorkingDir;
        try
        {
            resolvedWorkingDir = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(workspaceRoot, rawWorkingDirectory)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException($"Rule '{id}' workingDirectory is invalid: {ex.Message}", ex);
        }

        if (!Workspace.IsInside(workspaceRoot, resolvedWorkingDir))
            throw new InvalidDataException($"Rule '{id}' workingDirectory escapes workspaceRoot.");

        var normalizedWorkingDir = string.Equals(resolvedWorkingDir, workspaceRoot, PathComparison)
            ? "."
            : Path.GetRelativePath(workspaceRoot, resolvedWorkingDir).Replace('\\', '/');

        var rawExecutable = rule.Executable?.Trim() ?? string.Empty;
        ValidateNoControlChars(rawExecutable, $"rules[{id}].executable");
        if (string.IsNullOrWhiteSpace(rawExecutable) || !Path.IsPathFullyQualified(rawExecutable))
            throw new InvalidDataException($"Rule '{id}' executable must be a fully qualified absolute path.");

        string executable;
        try
        {
            executable = Path.GetFullPath(rawExecutable);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException($"Rule '{id}' executable path is invalid: {ex.Message}", ex);
        }

        if (PersistentCommandExecutableResolver.IsDisallowedExecutable(executable))
            throw new InvalidDataException($"Rule '{id}' executable '{Path.GetFileName(executable)}' is a shell interpreter or script and cannot be added as a persistent host rule.");

        var arguments = rule.Arguments ?? [];
        if (arguments.Count > MaximumArguments)
            throw new InvalidDataException($"Rule '{id}' exceeds the maximum of {MaximumArguments} arguments.");

        var normalizedArguments = new string[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
        {
            var arg = arguments[i] ?? throw new InvalidDataException($"Rule '{id}' arguments[{i}] cannot be null.");
            ValidateNoControlChars(arg, $"rules[{id}].arguments[{i}]");
            if (arg.Length > MaximumArgumentLength)
                throw new InvalidDataException($"Rule '{id}' arguments[{i}] exceeds the {MaximumArgumentLength} character limit.");
            normalizedArguments[i] = arg;
        }

        return new PersistentCommandRule
        {
            Id               = id,
            Enabled          = rule.Enabled,
            Decision         = PersistentCommandRule.AllowDecision,
            ExecutionScope   = PersistentCommandRule.HostScope,
            WorkspaceRoot    = workspaceRoot,
            WorkingDirectory = normalizedWorkingDir,
            Executable       = executable,
            Match            = rule.Match,
            Arguments        = normalizedArguments
        };
    }

    /// <summary>
    ///     <para>校验并归一化完整规则集（检查版本与规则 ID 唯一性）。</para>
    ///     <para>Validates and normalizes a complete rule set (verifying schema version and unique rule IDs).</para>
    /// </summary>
    public static PersistentCommandRuleSet NormalizeRuleSet(PersistentCommandRuleSet ruleSet)
    {
        ArgumentNullException.ThrowIfNull(ruleSet);
        if (ruleSet.SchemaVersion != PersistentCommandRule.CurrentVersion)
            throw new InvalidDataException($"Unsupported command rules schemaVersion '{ruleSet.SchemaVersion}'; expected {PersistentCommandRule.CurrentVersion}.");

        var seen       = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<PersistentCommandRule>(ruleSet.Rules.Count);
        foreach (var rule in ruleSet.Rules)
        {
            var clean = NormalizeRule(rule);
            if (!seen.Add(clean.Id))
                throw new InvalidDataException($"Duplicate command rule id '{clean.Id}'.");
            normalized.Add(clean);
        }

        return new PersistentCommandRuleSet(PersistentCommandRule.CurrentVersion, normalized);
    }

    /// <summary>
    ///     <para>根据归一化规则内容计算稳定的 SHA-256 修订串（不包含 enabled 字段之外的外部状态，也不含格式空白）。</para>
    ///     <para>Computes a stable SHA-256 revision string from the normalized rule content, independent of formatting whitespace.</para>
    /// </summary>
    public static string ComputeRuleRevision(PersistentCommandRule rule)
    {
        var normalized = NormalizeRule(rule);
        // 修订覆盖规则的完整生效范围与字段（不含 enabled：停用会撤销确认，重新启用需重新确认）。
        var canonical = new JsonObject
        {
            ["id"]               = normalized.Id,
            ["decision"]         = normalized.Decision,
            ["executionScope"]   = normalized.ExecutionScope,
            ["workspaceRoot"]    = NormalizeCaseForHash(normalized.WorkspaceRoot),
            ["workingDirectory"] = NormalizeCaseForHash(normalized.WorkingDirectory),
            ["executable"]       = NormalizeCaseForHash(normalized.Executable),
            ["match"]            = MatchToString(normalized.Match),
            ["arguments"]        = BuildStringArray(normalized.Arguments)
        };
        return ComputeSha256(canonical.ToJsonString(CompactJsonOptions));
    }

    /// <summary>
    ///     <para>计算整个规则集文件的稳定基线修订，用于并发提交检测。</para>
    ///     <para>Computes a stable baseline revision for the entire rule set file for optimistic concurrency checks.</para>
    /// </summary>
    public static string ComputeFileRevision(PersistentCommandRuleSet ruleSet)
    {
        var normalized = NormalizeRuleSet(ruleSet);
        return ComputeSha256(WriteRoot(normalized).ToJsonString(CompactJsonOptions));
    }

    public static string MatchToString(PersistentCommandRuleMatchKind match) => match switch
    {
        PersistentCommandRuleMatchKind.Exact  => "exact",
        PersistentCommandRuleMatchKind.Prefix => "prefix",
        _ => throw new InvalidDataException($"Unsupported match kind '{match}'.")
    };

    public static PersistentCommandRuleMatchKind ParseMatch(string? value, string fieldPath) => value switch
    {
        "exact"  => PersistentCommandRuleMatchKind.Exact,
        "prefix" => PersistentCommandRuleMatchKind.Prefix,
        _ => throw new InvalidDataException($"Field '{fieldPath}' must be 'exact' or 'prefix'.")
    };

    /// <summary>
    ///     <para>校验已读取的规则 JSON 并归一化规则。缺失文件对应空规则集。</para>
    ///     <para>Validates rules JSON already read and normalizes its rules. An absent file yields an empty rule set.</para>
    /// </summary>
    internal static PersistentCommandRuleSet ParseRulesJson(string? json, string filePath)
    {
        if (json is null) return PersistentCommandRuleSet.Empty;

        JsonObject root;
        try
        {
            using (var document = JsonDocument.Parse(json))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"Command rules file '{filePath}' must contain a JSON object.");
                EnsureNoDuplicateProperties(document.RootElement, filePath);
            }

            root = JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidDataException($"Command rules file '{filePath}' must contain a JSON object.");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException($"Command rules file '{filePath}' contains invalid JSON: {ex.Message}", ex);
        }

        try
        {
            var versionNode = root["schemaVersion"];
            if (versionNode is not JsonValue versionValue || !versionValue.TryGetValue<int>(out var schemaVersion))
                throw new InvalidDataException($"Command rules file '{filePath}' requires an integer 'schemaVersion'.");
            if (schemaVersion != PersistentCommandRule.CurrentVersion)
                throw new InvalidDataException($"Command rules file '{filePath}' uses unsupported schemaVersion {schemaVersion}; expected {PersistentCommandRule.CurrentVersion}.");

            var rulesNode = root["rules"];
            if (rulesNode is not JsonArray rulesArray)
                throw new InvalidDataException($"Command rules file '{filePath}' requires a 'rules' array.");

            var rules = new List<PersistentCommandRule>(rulesArray.Count);
            for (var i = 0; i < rulesArray.Count; i++)
            {
                if (rulesArray[i] is not JsonObject item)
                    throw new InvalidDataException($"Command rules field 'rules[{i}]' in '{filePath}' must be an object.");

                var id               = ReadRequiredString(item, "id", filePath, $"rules[{i}].id");
                var enabled          = ReadRequiredBool(item, "enabled", filePath, $"rules[{i}].enabled");
                var decision         = ReadRequiredString(item, "decision", filePath, $"rules[{i}].decision");
                var executionScope   = ReadRequiredString(item, "executionScope", filePath, $"rules[{i}].executionScope");
                var workspaceRoot    = ReadRequiredString(item, "workspaceRoot", filePath, $"rules[{i}].workspaceRoot");
                var workingDirectory = ReadOptionalString(item, "workingDirectory", filePath, $"rules[{i}].workingDirectory") ?? ".";
                var executable       = ReadRequiredString(item, "executable", filePath, $"rules[{i}].executable");
                var matchRaw         = ReadRequiredString(item, "match", filePath, $"rules[{i}].match");
                var match            = ParseMatch(matchRaw, $"rules[{i}].match");
                var arguments        = ReadStringArray(item, "arguments", filePath, $"rules[{i}].arguments");

                rules.Add(new PersistentCommandRule
                {
                    Id               = id,
                    Enabled          = enabled,
                    Decision         = decision,
                    ExecutionScope   = executionScope,
                    WorkspaceRoot    = workspaceRoot,
                    WorkingDirectory = workingDirectory,
                    Executable       = executable,
                    Match            = match,
                    Arguments        = arguments
                });
            }

            return NormalizeRuleSet(new PersistentCommandRuleSet(schemaVersion, rules));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException($"Command rules file '{filePath}' contains invalid JSON: {ex.Message}", ex);
        }
    }

    private static void EnsureNoDuplicateProperties(JsonElement element, string filePath)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object :
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!seen.Add(property.Name))
                        throw new InvalidDataException(
                            $"Command rules file '{filePath}' contains duplicate JSON property '{property.Name}'.");
                    EnsureNoDuplicateProperties(property.Value, filePath);
                }
                break;

            case JsonValueKind.Array :
                foreach (var item in element.EnumerateArray())
                    EnsureNoDuplicateProperties(item, filePath);
                break;
        }
    }

    private static JsonObject WriteRoot(PersistentCommandRuleSet ruleSet)
    {
        var rulesArray = new JsonArray();
        foreach (var rule in ruleSet.Rules)
        {
            var node = new JsonObject
            {
                ["id"]               = rule.Id,
                ["enabled"]          = rule.Enabled,
                ["decision"]         = rule.Decision,
                ["executionScope"]   = rule.ExecutionScope,
                ["workspaceRoot"]    = rule.WorkspaceRoot,
                ["workingDirectory"] = rule.WorkingDirectory,
                ["executable"]       = rule.Executable,
                ["match"]            = MatchToString(rule.Match),
                ["arguments"]        = BuildStringArray(rule.Arguments)
            };
            rulesArray.Add((JsonNode?)node);
        }

        return new JsonObject
        {
            ["schemaVersion"] = ruleSet.SchemaVersion,
            ["rules"]         = rulesArray
        };
    }

    private static JsonArray BuildStringArray(IReadOnlyList<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }

    /// <summary>
    ///     <para>校验规则目录和文件的路径约束，仅在明确缺失时返回 false。</para>
    ///     <para>Validates the rules directory and file paths, returning false only for definite absence.</para>
    /// </summary>
    private static bool ValidatePathSafety(string rulesFilePath)
    {
        ValidateContainerSafety(rulesFilePath);
        if (ReadAttributesIfPresent(rulesFilePath) is not { } attributes) return false;
        if ((attributes & FileAttributes.Directory) != 0)
            throw new InvalidDataException($"Command rules path '{rulesFilePath}' is a directory, not a file.");
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Command rules file '{rulesFilePath}' cannot be a symbolic link or reparse point.");

        var directory = Path.GetDirectoryName(rulesFilePath)!;
        var finalDir  = SandboxFinalPathResolver.TryGetFinalDirectoryPath(directory) ?? directory;
        var finalFile = SandboxFinalPathResolver.TryGetFinalPath(rulesFilePath);
        if (finalFile is not null &&
            !string.Equals(Path.GetDirectoryName(finalFile), finalDir, PathComparison))
            throw new InvalidDataException($"Command rules file '{rulesFilePath}' resolved outside its rules directory.");

        return true;
    }

    private static void ValidateContainerSafety(string rulesFilePath)
    {
        var directory = Path.GetDirectoryName(rulesFilePath);
        if (string.IsNullOrEmpty(directory) || ReadAttributesIfPresent(directory) is not { } dirAttributes) return;
        if ((dirAttributes & FileAttributes.Directory) == 0)
            throw new InvalidDataException($"Command rules directory '{directory}' is occupied by a file.");
        if ((dirAttributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Command rules directory '{directory}' cannot be a symbolic link or junction.");
    }

    private static void ValidateLockFileSafety(string filePath)
    {
        if (ReadAttributesIfPresent(filePath) is not { } attributes) return;
        if ((attributes & FileAttributes.Directory) != 0)
            throw new InvalidDataException($"Command rules auxiliary path '{filePath}' cannot be a directory.");
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Command rules auxiliary file '{filePath}' cannot be a symbolic link or reparse point.");
    }

    private static FileAttributes? ReadAttributesIfPresent(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal static bool IsValidRuleId(string id) =>
        id.Length is > 0 and <= MaximumRuleIdLength && id.All(IsRuleIdCharacter);

    private static bool IsRuleIdCharacter(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.';

    private static void ValidateRuleId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("Command rule id is required.");
        if (id.Length > MaximumRuleIdLength)
            throw new InvalidDataException($"Command rule id '{id}' exceeds {MaximumRuleIdLength} characters.");
        if (!id.All(IsRuleIdCharacter))
            throw new InvalidDataException($"Command rule id '{id}' may contain only ASCII letters, digits, '-', '_', and '.'.");
    }

    private static void ValidateNoControlChars(string value, string fieldName)
    {
        if (value.IndexOf('\0') >= 0 || value.Any(ch => char.IsControl(ch) && ch != '\t'))
            throw new InvalidDataException($"Field '{fieldName}' contains an unsupported control character.");
    }

    private static string ReadRequiredString(JsonObject obj, string property, string filePath, string fieldPath)
    {
        var value = ReadOptionalString(obj, property, filePath, fieldPath);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"Command rules field '{fieldPath}' in '{filePath}' is required and must be a non-empty string.");
        return value;
    }

    private static string? ReadOptionalString(JsonObject obj, string property, string filePath, string fieldPath)
    {
        if (!obj.TryGetPropertyValue(property, out var node) || node is null) return null;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
            throw new InvalidDataException($"Command rules field '{fieldPath}' in '{filePath}' must be a string.");
        return text;
    }

    private static bool ReadRequiredBool(JsonObject obj, string property, string filePath, string fieldPath)
    {
        if (!obj.TryGetPropertyValue(property, out var node) ||
            node is not JsonValue value                      ||
            !value.TryGetValue<bool>(out var result))
            throw new InvalidDataException($"Command rules field '{fieldPath}' in '{filePath}' must be a boolean.");
        return result;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonObject obj, string property, string filePath, string fieldPath)
    {
        if (!obj.TryGetPropertyValue(property, out var node) || node is null) return [];
        if (node is not JsonArray array)
            throw new InvalidDataException($"Command rules field '{fieldPath}' in '{filePath}' must be an array of strings.");

        var list = new List<string>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonValue value || !value.TryGetValue<string>(out var text))
                throw new InvalidDataException($"Command rules field '{fieldPath}[{i}]' in '{filePath}' must be a string.");
            list.Add(text);
        }

        return list;
    }

    private static string NormalizeCaseForHash(string path) =>
        OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path;

    private static string ComputeSha256(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return "sha256:" + Convert.ToHexStringLower(hash);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
