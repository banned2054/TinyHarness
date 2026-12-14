using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.ChatCompletions.Configuration;

/// <summary>
///     <para>用户配置文件路径解析与读写。文件由 TinyHarness 拥有：保存时会整体重写为当前 schema。</para>
///     <para>
///         User config file path resolution and load/save. TinyHarness owns this file: saving rewrites it to
///         the current schema.
///     </para>
/// </summary>
public static partial class UserConfigStore
{
    /// <summary>
    ///     <para>覆盖用户配置目录的环境变量；用于便携部署与测试，普通用户无需设置。</para>
    ///     <para>Environment variable that overrides the user config directory; used for portable setups and tests.</para>
    /// </summary>
    public const string DirectoryOverrideVariable = "TINYHARNESS_USER_CONFIG_DIR";

    /// <summary>
    ///     <para>用户配置文件名。</para>
    ///     <para>The user config file name.</para>
    /// </summary>
    public const string FileName = "user-config.json";

    /// <summary>
    ///     <para>保存锁文件名后缀；锁以独占句柄为准，进程崩溃即由操作系统释放，残留文件不阻塞后续保存。</para>
    ///     <para>
    ///         Save-lock file name suffix; the lock is the exclusive handle, released by the OS on process death, and a
    ///         leftover file never blocks later saves.
    ///     </para>
    /// </summary>
    public const string SaveLockSuffix = ".lock";

    private const int SaveLockTimeoutMs    = 5000;
    private const int SaveLockRetryDelayMs = 25;

    /// <summary>
    ///     <para>保存与基线比较共用的写出设置，保证两侧产生同一规范形式。</para>
    ///     <para>Serialization settings shared by saving and baseline comparison so both produce one canonical form.</para>
    /// </summary>
    private static readonly JsonSerializerOptions SerializedJsonOptions = new() { WriteIndented = true };

    /// <summary>
    ///     <para>
    ///         严格绑定用户权限设置并识别形状：旧 defaultMode/composerModes 自动迁移为人工审批，
    ///         新旧字段混用一律拒绝；未知枚举不得回退成更宽松的授权。
    ///     </para>
    ///     <para>
    ///         Strictly binds user permission settings and detects the shape: legacy defaultMode/composerModes
    ///         automatically become human approval, mixing both shapes is always rejected, and unknown enums never fall back
    ///         to a looser authorization.
    ///     </para>
    /// </summary>
    private static PermissionSettings? BindPermissions(JsonObject settings, string filePath)
    {
        if (!settings.TryGetPropertyValue("permissions", out var node)) return null;
        if (node is not JsonObject value) throw new InvalidDataException("settings.permissions must be an object.");
        ValidatePermissionObjectKeys(value, "settings.permissions", filePath);

        var hasLegacy = value.ContainsKey("defaultMode") || value.ContainsKey("composerModes");
        if (hasLegacy && value.ContainsKey("defaultApprovalMode"))
            throw new InvalidDataException("settings.permissions cannot mix legacy (defaultMode/composerModes) " +
                                           "and current (defaultApprovalMode) fields.");

        return hasLegacy ? BindLegacyPermissions(value, filePath) : BindCurrentPermissions(value, filePath);
    }

    /// <summary>
    ///     <para>
    ///         按旧形状绑定权限设置：严格校验旧枚举后自动转为人工审批，其余配置不受影响。
    ///     </para>
    ///     <para>
    ///         Binds permission settings in the legacy shape: the legacy enums parse strictly and map to
    ///         human approval automatically while every other config field stays usable.
    ///     </para>
    /// </summary>
    private static PermissionSettings BindLegacyPermissions(JsonObject value, string filePath)
    {
        // 旧形状仅按已知旧模式名做最小解析（迁移判定与过渡展示），不做授权解释。
        static string Parse(JsonNode? item)
        {
            var text = item?.GetValue<string>();
            if (text is null || !LegacyPermissionSelection.KnownLegacyModeNames.Contains(text, StringComparer.Ordinal))
                throw new InvalidDataException("Unknown permission mode.");
            return text;
        }

        var modes = value["composerModes"] is null
            ? LegacyPermissionSelection.KnownLegacyModeNames
            : value["composerModes"] is JsonArray array
                ? array.Select(Parse).ToArray()
                : throw new InvalidDataException("permissions.composerModes must be an array.");
        var legacyDefault = value["defaultMode"] is null
            ? "ReadOnly"
            : Parse(value["defaultMode"]);
        var result = new PermissionSettings
        {
            LegacyDefaultMode   = legacyDefault,
            LegacyComposerModes = modes,
            DefaultApprovalMode = LegacyPermissionSelectionMapper.FromLegacyName(legacyDefault) ??
                                  throw new InvalidDataException("Unknown legacy permission mode."),
            UseCurrentModel           = value["useCurrentModel"]?.GetValue<bool>() ?? true,
            ReviewerProfile           = value["reviewerProfile"]?.GetValue<string>(),
            ReviewerModel             = value["reviewerModel"]?.GetValue<string>(),
            PendingMigration          = true,
            StandingTrustConfirmation = BindStandingTrustConfirmation(value, filePath),
            CommandRuleConfirmations  = BindCommandRuleConfirmations(value, filePath)
        };
        result.Validate();
        return result with
        {
            LegacyDefaultMode = null,
            LegacyComposerModes = null,
            DefaultApprovalMode = SessionApprovalMode.HumanApproval,
            PendingMigration = false
        };
    }

    /// <summary>
    ///     <para>
    ///         按当前形状绑定权限设置：defaultApprovalMode 严格解析（缺省人工审批），旧字段一律缺席。
    ///     </para>
    ///     <para>
    ///         Binds permission settings in the current shape: defaultApprovalMode parses strictly (defaulting to
    ///         human approval) and no legacy field is present.
    ///     </para>
    /// </summary>
    private static PermissionSettings BindCurrentPermissions(JsonObject value, string filePath)
    {
        var result = new PermissionSettings
        {
            DefaultApprovalMode = value["defaultApprovalMode"] is null
                ? SessionApprovalMode.HumanApproval
                : ParseApprovalMode(value["defaultApprovalMode"]),
            UseCurrentModel           = value["useCurrentModel"]?.GetValue<bool>() ?? true,
            ReviewerProfile           = value["reviewerProfile"]?.GetValue<string>(),
            ReviewerModel             = value["reviewerModel"]?.GetValue<string>(),
            StandingTrustConfirmation = BindStandingTrustConfirmation(value, filePath),
            CommandRuleConfirmations  = BindCommandRuleConfirmations(value, filePath)
        };
        result.Validate();
        return result;
    }

    /// <summary>
    ///     <para>
    ///         绑定可选的常设信任确认记录：缺省保持 null（检测到常设扩大设置即未确认态）；
    ///         时间必须是 RFC 3339 往返格式，修订必须非空。
    ///     </para>
    ///     <para>
    ///         Binds the optional standing-trust confirmation record: absent stays null (detected standing
    ///         expansion then counts as unconfirmed); the time must be an RFC 3339 round-trip value and the
    ///         revision must be non-empty.
    ///     </para>
    /// </summary>
    private static StandingTrustConfirmation? BindStandingTrustConfirmation(JsonObject value, string filePath)
    {
        if (value["standingTrust"] is null) return null;
        if (value["standingTrust"] is not JsonObject node)
            throw new
                InvalidDataException($"User config field 'settings.permissions.standingTrust' in '{filePath}' must be an object.");

        var confirmedText = ReadString(node, "confirmedUtc", filePath)
                         ?? throw new
                                InvalidDataException($"User config field 'settings.permissions.standingTrust.confirmedUtc' in '{filePath}' is required.");
        if (!DateTimeOffset.TryParse(confirmedText, CultureInfo.InvariantCulture,
                                     DateTimeStyles.RoundtripKind, out var confirmedUtc))
            throw new
                InvalidDataException($"User config field 'settings.permissions.standingTrust.confirmedUtc' in '{filePath}' must be an RFC 3339 timestamp.");

        var scopeRevision = ReadString(node, "scopeRevision", filePath)
                         ?? throw new
                                InvalidDataException($"User config field 'settings.permissions.standingTrust.scopeRevision' in '{filePath}' is required.");
        return new StandingTrustConfirmation(confirmedUtc, scopeRevision);
    }

    private static IReadOnlyList<PersistentCommandRuleConfirmation>? BindCommandRuleConfirmations(
        JsonObject value, string filePath)
    {
        if (value["commandRuleConfirmations"] is null) return null;
        if (value["commandRuleConfirmations"] is not JsonArray array)
            throw new
                InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations' in '{filePath}' must be an array.");

        var list = new List<PersistentCommandRuleConfirmation>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject node)
                throw new
                    InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}]' in '{filePath}' must be an object.");

            ValidatePermissionObjectKeys(node, $"settings.permissions.commandRuleConfirmations[{i}]", filePath);

            var ruleId = ReadString(node, "ruleId", filePath)
                      ?? throw new
                             InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].ruleId' in '{filePath}' is required.");
            var ruleRevision = ReadString(node, "ruleRevision", filePath)
                            ?? throw new
                                   InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].ruleRevision' in '{filePath}' is required.");
            var confirmedText = ReadString(node, "confirmedUtc", filePath)
                             ?? throw new
                                    InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].confirmedUtc' in '{filePath}' is required.");
            if (!DateTimeOffset.TryParse(confirmedText, CultureInfo.InvariantCulture,
                                         DateTimeStyles.RoundtripKind, out var confirmedUtc))
                throw new
                    InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].confirmedUtc' in '{filePath}' must be an RFC 3339 timestamp.");

            var execPath = ReadString(node, "executableFinalPath", filePath)
                        ?? throw new
                               InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].executableFinalPath' in '{filePath}' is required.");
            var volumeSerial = ReadUInt32(node, "executableVolumeSerialNumber", filePath,
                                          $"settings.permissions.commandRuleConfirmations[{i}].executableVolumeSerialNumber");
            var indexHigh = ReadUInt32(node, "executableFileIndexHigh", filePath,
                                       $"settings.permissions.commandRuleConfirmations[{i}].executableFileIndexHigh");
            var indexLow = ReadUInt32(node, "executableFileIndexLow", filePath,
                                      $"settings.permissions.commandRuleConfirmations[{i}].executableFileIndexLow");
            var execSha256 = ReadString(node, "executableSha256", filePath)
                          ?? throw new
                                 InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].executableSha256' in '{filePath}' is required.");
            var workspacePath = ReadString(node, "workspaceFinalPath", filePath)
                             ?? throw new
                                    InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].workspaceFinalPath' in '{filePath}' is required.");
            var workingDirPath = ReadString(node, "workingDirectoryFinalPath", filePath)
                              ?? throw new
                                     InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].workingDirectoryFinalPath' in '{filePath}' is required.");
            var confirmationId = ReadString(node, "confirmationId", filePath)
                              ?? throw new
                                     InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].confirmationId' in '{filePath}' is required.");
            var source = ReadString(node, "source", filePath)
                      ?? throw new
                             InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations[{i}].source' in '{filePath}' is required.");

            list.Add(new PersistentCommandRuleConfirmation(ruleId, ruleRevision, confirmedUtc, execPath,
                                                           volumeSerial, indexHigh, indexLow, execSha256,
                                                           workspacePath, workingDirPath, confirmationId, source)
            {
                // 目录身份可选：旧记录没有该字段时保持未绑定（不参与匹配），不因此拒绝整份配置。
                WorkspaceVolumeSerialNumber        = ReadOptionalUInt32(node, "workspaceVolumeSerialNumber", filePath),
                WorkspaceFileIndexHigh             = ReadOptionalUInt32(node, "workspaceFileIndexHigh", filePath),
                WorkspaceFileIndexLow              = ReadOptionalUInt32(node, "workspaceFileIndexLow", filePath),
                WorkingDirectoryVolumeSerialNumber = ReadOptionalUInt32(node, "workingDirectoryVolumeSerialNumber", filePath),
                WorkingDirectoryFileIndexHigh      = ReadOptionalUInt32(node, "workingDirectoryFileIndexHigh", filePath),
                WorkingDirectoryFileIndexLow       = ReadOptionalUInt32(node, "workingDirectoryFileIndexLow", filePath)
            });
        }

        return list.Count == 0 ? null : list;
    }

    private static void ValidatePermissionObjectKeys(JsonObject node, string fieldPath, string filePath)
    {
        try
        {
            // JsonNode 延迟构建属性字典；这里只转换解析对象在构建字典时报告的重复键。
            _ = node.Count;
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' contains a duplicate JSON key.", ex);
        }
    }

    private static uint ReadUInt32(JsonObject node, string property, string filePath, string fieldPath)
    {
        if (!node.TryGetPropertyValue(property, out var raw) || raw is not JsonValue value ||
            !value.TryGetValue<uint>(out var parsed))
            throw new
                InvalidDataException($"User config field '{fieldPath}' in '{filePath}' must be an unsigned 32-bit integer.");
        return parsed;
    }

    private static uint? ReadOptionalUInt32(JsonObject node, string property, string filePath)
    {
        if (!node.TryGetPropertyValue(property, out var raw) || raw is null) return null;
        if (raw is not JsonValue value || !value.TryGetValue<uint>(out var parsed))
            throw new
                InvalidDataException($"User config field 'settings.permissions.commandRuleConfirmations.{property}' in '{filePath}' must be an unsigned 32-bit integer.");
        return parsed;
    }

    /// <summary>
    ///     <para>严格解析审批模式：未知取值或大小写变体一律拒绝，不回落到更宽松的授权。</para>
    ///     <para>
    ///         Parses an approval mode strictly: unknown values and case variants are rejected and never fall
    ///         back to a looser authorization.
    ///     </para>
    /// </summary>
    private static SessionApprovalMode ParseApprovalMode(JsonNode? item)
    {
        var text = item?.GetValue<string>();
        if (text is null          || !Enum.TryParse<SessionApprovalMode>(text, out var mode) ||
            !Enum.IsDefined(mode) || mode.ToString() != text)
            throw new InvalidDataException("Unknown permission approval mode.");
        return mode;
    }

    /// <summary>
    ///     <para>
    ///         返回固定的用户配置文件绝对路径：优先 <see cref="DirectoryOverrideVariable" />；Windows 使用
    ///         %APPDATA%\tinyharness；其他平台使用 XDG_CONFIG_HOME 或 ~/.config；目录 API 不可用时退回当前目录。
    ///     </para>
    ///     <para>
    ///         Returns the fixed absolute user config path: <see cref="DirectoryOverrideVariable" /> first; on
    ///         Windows %APPDATA%\tinyharness; elsewhere XDG_CONFIG_HOME or ~/.config; falls back to the current
    ///         directory when the folder APIs are unavailable.
    ///     </para>
    /// </summary>
    public static string DefaultFilePath()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable(DirectoryOverrideVariable);
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
            return Path.GetFullPath(Path.Combine(overrideDirectory.Trim(), FileName));

        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData)) return Path.Combine(appData, "tinyharness", FileName);
        }
        else
        {
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(configHome))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home)) configHome = Path.Combine(home, ".config");
            }

            if (!string.IsNullOrWhiteSpace(configHome)) return Path.Combine(configHome, "tinyharness", FileName);
        }

        return Path.GetFullPath(Path.Combine("tinyharness", FileName));
    }

    /// <summary>
    ///     <para>
    ///         读取用户配置；文件不存在时返回空配置（由调用方决定是否视为错误）。格式错误抛出带路径的异常。
    ///     </para>
    ///     <para>
    ///         Loads the user config; a missing file yields an empty config (the caller decides whether that is an
    ///         error). Malformed content throws with the file path included.
    ///     </para>
    /// </summary>
    public static Task<UserConfig> LoadAsync(string filePath, CancellationToken cancellationToken) =>
        LoadAsync(filePath, cancellationToken, strictFileAccess : false);

    /// <summary>
    ///     <para>严格模式下，只有明确缺失的目标文件视为空配置；父目录或读取错误直接传播。</para>
    ///     <para>In strict mode, only a definitively missing target file yields an empty config; directory and read errors propagate.</para>
    /// </summary>
    internal static async Task<UserConfig> LoadAsync(
        string filePath, CancellationToken cancellationToken, bool strictFileAccess) =>
        (await LoadSnapshotAsync(filePath, cancellationToken, strictFileAccess).ConfigureAwait(false)).Config;

    internal readonly record struct ConfigSnapshot(UserConfig Config, byte[]? Bytes);

    internal static async Task<ConfigSnapshot> LoadSnapshotAsync(
        string filePath, CancellationToken cancellationToken, bool strictFileAccess)
    {
        var bytes = await ReadConfigBytesAsync(filePath, cancellationToken, strictFileAccess).ConfigureAwait(false);
        if (bytes is null) return new ConfigSnapshot(new UserConfig(), null);

        using var reader = new StreamReader(new MemoryStream(bytes));
        using var document = JsonDocument.Parse(reader.ReadToEnd());
        var element = document.RootElement;
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"User config '{filePath}' must contain a JSON object.");

        var config = Bind(JsonObject.Create(element)!, element, filePath);
        if (config.Settings?.Media?.Image?.Backend == ImageAssistanceBackend.Mcp)
            config = config with { ImageSettingsSourcePath = Path.GetFullPath(filePath) };
        return new ConfigSnapshot(config, bytes);
    }

    private static async Task<byte[]?> ReadConfigBytesAsync(
        string filePath, CancellationToken cancellationToken, bool strictFileAccess)
    {
        if (strictFileAccess)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(filePath) & FileAttributes.Directory) != 0)
                    throw new InvalidDataException($"User config path '{filePath}' is a directory, not a file.");
            }
            catch (FileNotFoundException)
            {
                // 复核父目录，避免某些文件系统把路径缺失也报告为目标文件缺失。
                var parentDirectory = Path.GetDirectoryName(Path.GetFullPath(filePath));
                if (parentDirectory is null || (File.GetAttributes(parentDirectory) & FileAttributes.Directory) == 0)
                    throw new DirectoryNotFoundException($"User config parent directory for '{filePath}' could not be verified.");

                return null;
            }
        }
        else if (!File.Exists(filePath))
        {
            return null;
        }

        return await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>保存用户配置：获取同目录保存锁，锁内校验候选、临时写入并安全替换，自动创建父目录。</para>
    ///     <para>
    ///         Saves the user config: acquires the sibling save lock, then validates the candidate, writes a temp file, and
    ///         safely replaces the target inside it, creating parent directories.
    ///     </para>
    /// </summary>
    public static Task SaveAsync(string filePath, UserConfig config, CancellationToken cancellationToken)
        => SaveAsync(filePath, config, null, cancellationToken);

    /// <summary>
    ///     <para>
    ///         保存用户配置：先校验候选，再获取同目录保存锁，锁内完成基线复查、临时写入与安全替换；
    ///         自动创建父目录。基线被其他入口改动则明确失败，由调用方重载后重试，不用旧快照覆盖新数据。
    ///     </para>
    ///     <para>
    ///         Saves the user config: validates the candidate first, acquires the sibling save lock, then re-checks
    ///         the baseline, writes a temp file and safely replaces the target inside one critical section, creating
    ///         parent directories. A baseline changed by another entry point fails explicitly; the caller reloads and
    ///         retries instead of overwriting newer data.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         基线复查与最终替换之间没有锁外的窗口；并发保存按锁串行，后到者会看到前者的写入并按基线失败。
    ///         锁跨进程生效，等待期间响应取消，超时抛出带锁路径的 IOException。
    ///     </para>
    ///     <para>
    ///         No window is left between the baseline recheck and the final replacement; concurrent saves serialize
    ///         on the lock, and the later one observes the earlier write and fails its baseline. The lock spans
    ///         processes, waiting honors cancellation, and a timeout throws an IOException naming the lock path.
    ///     </para>
    /// </remarks>
    public static Task SaveAsync(string filePath, UserConfig config, UserConfig? expectedBaseline,
                                 CancellationToken cancellationToken) =>
        SaveCoreAsync(filePath, config, expectedBaseline, null, null, null, cancellationToken, null);

    internal static Task SaveWithActivationCheckAsync(
        string filePath, UserConfig config, ConfigSnapshot expectedSnapshot,
        Func<CancellationToken, Task> validateBeforeReplaceAsync, Action verifyRuleBaseline,
        CancellationToken cancellationToken, Func<Action, CancellationToken, Task>? commitConfirmationAsync = null) =>
        SaveCoreAsync(filePath, config, null, expectedSnapshot, validateBeforeReplaceAsync, verifyRuleBaseline,
                      cancellationToken, commitConfirmationAsync);

    private static async Task SaveCoreAsync(
        string filePath, UserConfig config, UserConfig? expectedBaseline, ConfigSnapshot? expectedSnapshot,
        Func<CancellationToken, Task>? validateBeforeReplaceAsync, Action? verifyRuleBaseline,
        CancellationToken cancellationToken, Func<Action, CancellationToken, Task>? commitConfirmationAsync)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(config);

        // 先校验候选：非法输入不获取锁、不触碰文件系统。
        UserConfigValidator.Validate(config);

        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        await using var saveLock = await OpenSaveLockAsync(filePath, cancellationToken).ConfigureAwait(false);
        if (expectedSnapshot is { } snapshot)
            await VerifyConfigSnapshotAsync(filePath, snapshot, cancellationToken).ConfigureAwait(false);

        if (expectedBaseline is not null)
        {
            var current = await LoadAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (!ConfigEquals(current, expectedBaseline))
                throw new
                    InvalidDataException($"User config '{filePath}' changed while it was being edited; reload it and retry.");
        }

        var content  = SerializeConfig(config) + Environment.NewLine;
        var tempPath = filePath                                              + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);
            await AtomicFileReplacement.CommitAsync(
                tempPath, filePath, cancellationToken,
                beforeAttempt: expectedSnapshot is null ? null : VerifyActivationBaselines,
                validateBeforeAttemptAsync: expectedSnapshot is null ? null : ValidateActivationAttemptAsync,
                commitAttemptAsync: commitConfirmationAsync)
                                       .ConfigureAwait(false);
        }
        catch
        {
            // 替换失败时尽力清理同目录临时文件；清理失败不得掩盖原始错误。
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (IOException)
            {
            }

            throw;
        }

        async Task ValidateActivationAttemptAsync(CancellationToken token)
        {
            await VerifyConfigSnapshotAsync(filePath, expectedSnapshot!.Value, token).ConfigureAwait(false);
            // 组合守卫读取正式配置，不获取保存锁，也不读取尚未提交的临时配置。
            await validateBeforeReplaceAsync!(token).ConfigureAwait(false);
        }

        void VerifyActivationBaselines()
        {
            verifyRuleBaseline!();
            VerifyConfigSnapshotBeforeReplacement(filePath, expectedSnapshot!.Value);
        }
    }

    internal static async Task VerifyConfigSnapshotAsync(
        string filePath, ConfigSnapshot expectedSnapshot, CancellationToken cancellationToken)
    {
        var current = await ReadConfigBytesAsync(filePath, cancellationToken, strictFileAccess: true)
                           .ConfigureAwait(false);
        VerifyConfigSnapshot(filePath, expectedSnapshot, current);
    }

    internal static void VerifyConfigSnapshotBeforeReplacement(string filePath, ConfigSnapshot expectedSnapshot)
    {
        byte[]? current;
        try
        {
            current = File.ReadAllBytes(filePath);
        }
        catch (FileNotFoundException)
        {
            current = null;
        }
        VerifyConfigSnapshot(filePath, expectedSnapshot, current);
    }

    private static void VerifyConfigSnapshot(string filePath, ConfigSnapshot expectedSnapshot, byte[]? current)
    {
        if ((current is null) != (expectedSnapshot.Bytes is null) ||
            !current.AsSpan().SequenceEqual(expectedSnapshot.Bytes))
            throw new InvalidDataException($"User config '{filePath}' changed before rule activation; reload it and retry.");
    }

    /// <summary>
    ///     <para>获取配置文件的跨进程保存锁；被占用时短暂等待，超时抛出带锁路径的 IOException。</para>
    ///     <para>
    ///         Acquires the cross-process save lock for a config file; waits briefly while held and throws an IOException
    ///         naming the lock path on timeout.
    ///     </para>
    /// </summary>
    internal static async Task<FileStream> OpenSaveLockAsync(string filePath, CancellationToken cancellationToken)
    {
        var lockPath = filePath                + SaveLockSuffix;
        var deadline = Environment.TickCount64 + SaveLockTimeoutMs;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(SaveLockRetryDelayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new
                    IOException($"Could not acquire the user-config save lock '{lockPath}' within " +
                                $"{SaveLockTimeoutMs} ms; another writer may be saving the same file. Retry the save.",
                                ex);
            }
        }
    }

    private static readonly string[] McpHttpFields =
    [
        "enabled", "transport", "url", "bearerTokenEnvironmentVariable", "allowedTools"
    ];

    private static readonly string[] McpStdioFields =
    [
        "enabled", "transport", "command", "arguments", "workingDirectory", "backend", "environmentAllowlist", "allowedTools"
    ];

    /// <summary>
    ///     <para>
    ///         绑定可信的 settings.mcpServers。整段不是对象或 server ID 重复时拒绝整个配置；
    ///         单个 server 条目的错误只记为诊断并跳过，其原始 JSON 保留供保存时写回。
    ///     </para>
    ///     <para>
    ///         Binds the trusted settings.mcpServers. A non-object section or duplicate server ID rejects the whole
    ///         config. An invalid server entry is skipped with a diagnostic, and its raw JSON is preserved when saving.
    ///     </para>
    /// </summary>
    private static McpServersSettings? BindMcpServers(JsonElement settings, string filePath, UserProfile[]? profiles)
    {
        const string sectionPath = "settings.mcpServers";
        if (!settings.TryGetProperty("mcpServers", out var section) || section.ValueKind == JsonValueKind.Null) return null;
        if (section.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"User config field '{sectionPath}' in '{filePath}' must be an object.");

        var servers     = new Dictionary<string, McpServerSettings>(StringComparer.Ordinal);
        var diagnostics = new List<McpConfigDiagnostic>();
        var rejected    = new List<McpRejectedServerEntry>();
        var rejectedProperties = new List<string>();
        var serverIds   = new HashSet<string>(StringComparer.Ordinal);
        var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
        var duplicateId = $"User config field '{sectionPath}' in '{filePath}' contains a duplicate server ID.";
        var position    = 0;
        foreach (var property in section.EnumerateObject())
        {
            position++;
            string id;
            try
            {
                id = property.Name;
            }
            catch (InvalidOperationException)
            {
                var rawName = Encoding.UTF8.GetString(JsonMarshal.GetRawUtf8PropertyName(property));
                if (!unreadableIds.Add(rawName)) throw new InvalidDataException(duplicateId);

                var location = $"entry {position}";
                diagnostics.Add(new McpConfigDiagnostic(location,
                    $"User config field '{sectionPath}' in '{filePath}' has an invalid Unicode server ID at {location}; the server was skipped."));
                rejectedProperties.Add($"\"{rawName}\":{property.Value.GetRawText()}");
                continue;
            }

            if (!serverIds.Add(id)) throw new InvalidDataException(duplicateId);

            var value     = property.Value;
            var fieldPath = $"{sectionPath}.{id}";
            try
            {
                if (value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' must be an object.");

                var entry = JsonObject.Create(value)!;
                try
                {
                    ValidatePermissionObjectKeys(entry, fieldPath, filePath);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' contains an invalid Unicode field name.", ex);
                }

                var transport = ReadMcpTransport(entry, fieldPath, filePath);
                var stdio = transport == McpTransportKind.Stdio;
                var fields = stdio ? McpStdioFields : McpHttpFields;
                var unknown = entry.Select(pair => pair.Key)
                                   .Where(key => !fields.Contains(key, StringComparer.Ordinal))
                                   .ToArray();
                if (unknown.Length > 0 && stdio)
                    throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' contains field(s) outside the stdio transport schema.");
                if (unknown.Length > 0)
                    throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' contains unknown field(s) " +
                                                   $"{string.Join(", ", unknown.Select(QuoteField))}; expected: " +
                                                   $"{string.Join(", ", fields)}.");

                var enabledNode = entry["enabled"];
                if (enabledNode is not null && enabledNode.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException($"User config field '{fieldPath}.enabled' in '{filePath}' must be a boolean.");

                var server = new McpServerSettings
                {
                    Id                            = id,
                    Enabled                       = enabledNode?.GetValue<bool>() ?? false,
                    Transport                     = transport,
                    Url                           = ReadMcpString(entry, "url", fieldPath, filePath)?.Trim() ?? string.Empty,
                    BearerTokenEnvironmentVariable = ReadMcpString(entry, "bearerTokenEnvironmentVariable", fieldPath, filePath),
                    Stdio                         = stdio ? ReadMcpStdio(entry, fieldPath, filePath) : null,
                    AllowedTools                  = ReadMcpStrings(entry, "allowedTools", fieldPath, filePath)
                };
                if (McpServerSettingsValidator.GetError(server) is { } error)
                    throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' {error}; the server was skipped.");

                servers[server.Id] = server;
            }
            catch (InvalidDataException ex)
            {
                diagnostics.Add(new McpConfigDiagnostic(id, ex.Message));
                // 保留未解码的 JSON，保存时无须重新访问坏字段或重建重复字段的字典。
                var rawJson = value.GetRawText();
                rejected.Add(new McpRejectedServerEntry(id, JsonNode.Parse(rawJson)) { RawJson = rawJson });
            }
        }

        return new McpServersSettings
        {
            Servers         = servers,
            Diagnostics     = diagnostics,
            RejectedEntries = rejected,
            ModelCredentialEnvironmentNames = profiles?.Select(profile => profile.ApiKeyEnvironmentVariable)
                                                       .Where(name => !string.IsNullOrEmpty(name)).ToArray() ?? [],
            RejectedPropertiesWithUnreadableIds = rejectedProperties
        };
    }

    private static McpTransportKind ReadMcpTransport(JsonObject entry, string fieldPath, string filePath)
    {
        var text = ReadMcpString(entry, "transport", fieldPath, filePath);
        if (text is null) return McpTransportKind.StreamableHttp;
        return McpTransportParser.TryParse(text, out var transport)
            ? transport
            : throw new InvalidDataException($"User config field '{fieldPath}.transport' in '{filePath}' has an " +
                                             $"unsupported value; expected {McpTransportParser.AcceptedValuesText}.");
    }

    private static McpStdioSettings ReadMcpStdio(JsonObject entry, string fieldPath, string filePath)
    {
        var backend = ReadMcpString(entry, "backend", fieldPath, filePath) switch
        {
            McpStdioSettings.HostBackend    => ProcessExecutionBackendKind.Host,
            McpStdioSettings.SandboxBackend => ProcessExecutionBackendKind.WindowsSandbox,
            _ => throw new InvalidDataException($"User config field '{fieldPath}.backend' in '{filePath}' must explicitly select " +
                                               $"'{McpStdioSettings.HostBackend}' or '{McpStdioSettings.SandboxBackend}'.")
        };
        return new McpStdioSettings
        {
            Command              = ReadMcpString(entry, "command", fieldPath, filePath) ?? string.Empty,
            Arguments            = ReadMcpStrings(entry, "arguments", fieldPath, filePath, allowNull : false),
            WorkingDirectory     = ReadMcpString(entry, "workingDirectory", fieldPath, filePath) ?? string.Empty,
            Backend              = backend,
            EnvironmentAllowlist = ReadMcpStrings(entry, "environmentAllowlist", fieldPath, filePath, allowNull : false)
        };
    }

    private static IReadOnlyList<string> ReadMcpStrings(
        JsonObject entry, string property, string fieldPath, string filePath, bool allowNull = true)
    {
        if (!entry.TryGetPropertyValue(property, out var node) || (allowNull && node is null)) return [];
        if (node is not JsonArray array)
            throw new InvalidDataException($"User config field '{fieldPath}.{property}' in '{filePath}' must be an array.");

        var values = new List<string>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonValue element || element.GetValueKind() is not JsonValueKind.String)
                throw new InvalidDataException($"User config field '{fieldPath}.{property}[{i}]' in '{filePath}' must be a string.");

            values.Add(DecodeMcpString(element, $"{fieldPath}.{property}[{i}]", filePath));
        }

        return values;
    }

    private static string? ReadMcpString(JsonObject entry, string property, string fieldPath, string filePath)
    {
        if (entry[property] is not { } node) return null;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
            throw new InvalidDataException($"User config field '{fieldPath}.{property}' in '{filePath}' must be a string.");

        var text = DecodeMcpString(value, $"{fieldPath}.{property}", filePath);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string DecodeMcpString(JsonValue value, string fieldPath, string filePath)
    {
        try
        {
            return value.GetValue<string>();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' contains invalid Unicode text.", ex);
        }
    }

    /// <summary>
    ///     <para>把字段名截短并转义控制字符后用于诊断；只处理键名，不复述任何取值。</para>
    ///     <para>
    ///         Truncates a field name and escapes control characters for diagnostics; it handles key names only and
    ///         never repeats a value.
    ///     </para>
    /// </summary>
    private static string QuoteField(string key)
    {
        var text     = key.Length > 64 ? key[..64] : key;
        var readable = new StringBuilder(text.Length);
        foreach (var character in text)
            readable.Append(char.IsControl(character) ? '?' : character);
        return $"'{readable}'";
    }

    /// <summary>
    ///     <para>按同一写出规范比较两份配置的结构内容，忽略文件级空白差异。</para>
    ///     <para>Compares two configs structurally through the same canonical writer, ignoring file-level whitespace.</para>
    /// </summary>
    private static bool ConfigEquals(UserConfig left, UserConfig right) =>
        string.Equals(SerializeConfig(left), SerializeConfig(right), StringComparison.Ordinal);

    /// <summary>
    ///     <para>写出配置。被拒的 MCP 条目保留原始 JSON，避免写出时解码损坏的 Unicode。</para>
    ///     <para>Serializes the config, preserving rejected MCP entries as raw JSON to avoid decoding invalid Unicode.</para>
    /// </summary>
    private static string SerializeConfig(UserConfig config)
    {
        var root = WriteRoot(config);
        if (config.Settings?.McpServers is not { } mcpServers ||
            (mcpServers.RejectedEntries.Count == 0 && mcpServers.RejectedPropertiesWithUnreadableIds.Count == 0))
            return root.ToJsonString(SerializedJsonOptions);

        var settings = root["settings"]!.AsObject();
        var servers  = settings["mcpServers"]!.AsObject();
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            WriteConfigProperties(writer, root, "settings");
            writer.WriteStartObject("settings");
            WriteConfigProperties(writer, settings, "mcpServers");
            writer.WritePropertyName("mcpServers");
            WriteMcpServerSection(writer, servers, mcpServers);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(output.GetBuffer().AsSpan(0, (int)output.Length));
    }

    private static void WriteMcpServerSection(Utf8JsonWriter writer, JsonObject servers, McpServersSettings settings)
    {
        var unreadableIds = settings.RejectedPropertiesWithUnreadableIds;
        if (unreadableIds.Count == 0)
        {
            WriteNamedMcpEntries(writer, servers, settings.RejectedEntries);
            return;
        }

        // JSON 写入器只接受已解码的属性名，因此把保留下来的原始属性作为整个对象的一部分写回。
        using var buffer = new MemoryStream();
        using (var namedWriter = new Utf8JsonWriter(buffer))
            WriteNamedMcpEntries(namedWriter, servers, settings.RejectedEntries);

        var namedJson = Encoding.UTF8.GetString(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        var separator = namedJson.Length > 2 ? "," : string.Empty;
        writer.WriteRawValue(namedJson[..^1] + separator + string.Join(',', unreadableIds) + "}");
    }

    private static void WriteNamedMcpEntries(
        Utf8JsonWriter writer, JsonObject servers, IReadOnlyList<McpRejectedServerEntry> rejectedEntries)
    {
        writer.WriteStartObject();
        WriteConfigProperties(writer, servers);
        var writtenIds = new HashSet<string>(servers.Select(property => property.Key), StringComparer.Ordinal);
        foreach (var rejected in rejectedEntries)
        {
            if (!writtenIds.Add(rejected.Id)) continue;
            writer.WritePropertyName(rejected.Id);
            if (rejected.RawJson is { } rawJson) writer.WriteRawValue(rawJson);
            else if (rejected.Source is { } source) source.WriteTo(writer, SerializedJsonOptions);
            else writer.WriteNullValue();
        }

        writer.WriteEndObject();
    }

    private static void WriteConfigProperties(Utf8JsonWriter writer, JsonObject node, string? skip = null)
    {
        foreach (var (name, value) in node)
        {
            if (name == skip) continue;
            writer.WritePropertyName(name);
            if (value is null) writer.WriteNullValue();
            else value.WriteTo(writer, SerializedJsonOptions);
        }
    }

    private static JsonObject WriteRoot(UserConfig config)
    {
        var root                                                                      = new JsonObject();
        if (!string.IsNullOrWhiteSpace(config.DefaultProfile)) root["defaultProfile"] = config.DefaultProfile;

        if (config.Profiles.Count > 0)
        {
            var profiles = new JsonArray();
            foreach (var profile in config.Profiles)
            {
                var models = new JsonArray();
                foreach (var model in profile.Models)
                {
                    // 强转为 JsonNode? 以绑定非泛型 JsonArray.Add；泛型 Add<T> 重载不满足 trimming/AOT 约束。
                    var modelNode = new JsonObject
                    {
                        ["id"]                  = model.Id,
                        ["contextWindowTokens"] = model.ContextWindowTokens,
                        ["supportsImageInput"]  = model.SupportsImageInput,
                        ["supportsVideoInput"]  = model.SupportsVideoInput,
                        ["supportsPdfInput"]    = model.SupportsPdfInput
                    };
                    if (!string.IsNullOrWhiteSpace(model.DisplayName))
                        modelNode["displayName"] = model.DisplayName;
                    if (model.ReasoningEfforts is { Count: > 0 } efforts)
                    {
                        var effortArray = new JsonArray();
                        foreach (var effort in efforts)
                            effortArray.Add((JsonNode?)
                                            JsonValue.Create(ModelReasoningEffortParser.ToValueString(effort)));
                        modelNode["reasoningEfforts"] = effortArray;
                    }

                    if (model.DefaultReasoningEffort is { } defaultEffort)
                        modelNode["defaultReasoningEffort"] =
                            ModelReasoningEffortParser.ToValueString(defaultEffort);
                    models.Add((JsonNode?)modelNode);
                }

                var profileNode = new JsonObject
                {
                    ["name"]     = profile.Name,
                    ["endpoint"] = profile.Endpoint,
                    ["apiKeyEnvironmentVariable"] =
                        string.IsNullOrWhiteSpace(profile.ApiKeyEnvironmentVariable)
                            ? null
                            : profile.ApiKeyEnvironmentVariable,
                    ["apiKeyCredentialTarget"] =
                        string.IsNullOrWhiteSpace(profile.ApiKeyCredentialTarget)
                            ? null
                            : profile.ApiKeyCredentialTarget,
                    ["chatApi"] = ChatApiKindParser.ToValueString(profile.ChatApi),
                    ["defaultModel"] =
                        string.IsNullOrWhiteSpace(profile.DefaultModel) ? null : profile.DefaultModel,
                    ["models"] = models
                };
                if (profile.Network is { } networkRoute)
                    profileNode["network"] = WriteNetworkRoute(networkRoute);
                profiles.Add((JsonNode?)profileNode);
            }

            root["profiles"] = profiles;
        }

        var settings = config.Settings;
        if (settings is not null)
        {
            var settingsNode = new JsonObject();
            if (settings.Media is { } media)
                settingsNode["media"] = WriteMediaSettings(media);
            if (settings.SessionTitles is { } titles)
            {
                titles.Validate();
                settingsNode["sessionTitles"] = new JsonObject
                {
                    ["useCurrentModel"] = titles.UseCurrentModel,
                    ["profile"]         = titles.Profile,
                    ["model"]           = titles.Model
                };
            }

            if (settings.Permissions is { } permissions)
            {
                permissions.Validate();
                // 形状随实例走：携带旧形状字段时原样保留（迁移未被确认不静默改写）；
                // 确认迁移后的新形状只写出当前字段，旧字段从此消失。
                var permissionsNode = permissions.LegacyDefaultMode is { } legacyDefault
                    ? new JsonObject
                    {
                        ["defaultMode"] = legacyDefault,
                        ["composerModes"] = new JsonArray(permissions.LegacyComposerModes!
                                                                     .Select(mode =>
                                                                                 (JsonNode?)JsonValue.Create(mode))
                                                                     .ToArray()),
                        ["useCurrentModel"] = permissions.UseCurrentModel,
                        ["reviewerProfile"] = permissions.ReviewerProfile,
                        ["reviewerModel"]   = permissions.ReviewerModel
                    }
                    : new JsonObject
                    {
                        ["defaultApprovalMode"] = permissions.DefaultApprovalMode.ToString(),
                        ["useCurrentModel"]     = permissions.UseCurrentModel,
                        ["reviewerProfile"]     = permissions.ReviewerProfile,
                        ["reviewerModel"]       = permissions.ReviewerModel
                    };
                // 常设信任确认记录与形状正交：仅显式确认写入，普通保存原样保留。
                if (permissions.StandingTrustConfirmation is { } standingTrust)
                    permissionsNode["standingTrust"] = new JsonObject
                    {
                        ["confirmedUtc"]  = standingTrust.ConfirmedUtc.ToString("O", CultureInfo.InvariantCulture),
                        ["scopeRevision"] = standingTrust.ScopeRevision
                    };
                if (permissions.CommandRuleConfirmations is { Count: > 0 } ruleConfirmations)
                {
                    var confirmationArray = new JsonArray();
                    foreach (var item in ruleConfirmations)
                    {
                        var confirmationNode = new JsonObject
                        {
                            ["ruleId"]                       = item.RuleId,
                            ["ruleRevision"]                 = item.RuleRevision,
                            ["confirmedUtc"]                 = item.ConfirmedUtc.ToString("O", CultureInfo.InvariantCulture),
                            ["executableFinalPath"]          = item.ExecutableFinalPath,
                            ["executableVolumeSerialNumber"] = item.ExecutableVolumeSerialNumber,
                            ["executableFileIndexHigh"]      = item.ExecutableFileIndexHigh,
                            ["executableFileIndexLow"]       = item.ExecutableFileIndexLow,
                            ["executableSha256"]             = item.ExecutableSha256,
                            ["workspaceFinalPath"]           = item.WorkspaceFinalPath,
                            ["workingDirectoryFinalPath"]    = item.WorkingDirectoryFinalPath,
                            ["confirmationId"]               = item.ConfirmationId,
                            ["source"]                       = item.Source
                        };
                        // 目录身份只在已绑定时写出；未绑定的记录保持旧形状（读取端同样不参与匹配）。
                        if (item.WorkspaceIdentity is { } workspaceIdentity)
                        {
                            confirmationNode["workspaceVolumeSerialNumber"] = workspaceIdentity.VolumeSerialNumber;
                            confirmationNode["workspaceFileIndexHigh"]      = workspaceIdentity.FileIndexHigh;
                            confirmationNode["workspaceFileIndexLow"]       = workspaceIdentity.FileIndexLow;
                        }
                        if (item.WorkingDirectoryVolumeSerialNumber is { } dirVolume)
                            confirmationNode["workingDirectoryVolumeSerialNumber"] = dirVolume;
                        if (item.WorkingDirectoryFileIndexHigh is { } dirIndexHigh)
                            confirmationNode["workingDirectoryFileIndexHigh"] = dirIndexHigh;
                        if (item.WorkingDirectoryFileIndexLow is { } dirIndexLow)
                            confirmationNode["workingDirectoryFileIndexLow"] = dirIndexLow;
                        confirmationArray.Add((JsonNode?)confirmationNode);
                    }

                    permissionsNode["commandRuleConfirmations"] = confirmationArray;
                }
                settingsNode["permissions"] = permissionsNode;
            }

            if (settings.RunBudget is { } budget)
            {
                budget.Validate();
                settingsNode["runBudget"] =
                    JsonSerializer.SerializeToNode(budget, RunBudgetJsonContext.Default.RunBudgetLimits);
            }

            if (settings.ModelTimeouts is { } modelTimeouts)
            {
                modelTimeouts.Validate();
                settingsNode["modelTimeouts"] =
                    JsonSerializer.SerializeToNode(modelTimeouts, ModelTimeoutsJsonContext.Default.ModelTimeouts);
            }

            if (settings.MaxAgentSteps is { } maxAgentSteps) settingsNode["maxAgentSteps"] = maxAgentSteps;

            if (settings.ReservedOutputTokens is { } reservedOutputTokens)
                settingsNode["reservedOutputTokens"] = reservedOutputTokens;

            if (settings.CompactionThreshold is { } compactionThreshold)
                settingsNode["compactionThreshold"] = compactionThreshold;

            if (settings.DefaultToolTimeoutSeconds is { } defaultToolTimeoutSeconds)
                settingsNode["defaultToolTimeoutSeconds"] = defaultToolTimeoutSeconds;

            if (!string.IsNullOrWhiteSpace(settings.SessionDirectory))
                settingsNode["sessionDirectory"] = settings.SessionDirectory;

            if (!string.IsNullOrWhiteSpace(settings.SessionStoreDirectory))
                settingsNode["sessionStoreDirectory"] = settings.SessionStoreDirectory;

            if (settings.CommandRules is { Count: > 0 } commandRules)
                settingsNode["commandRules"] = CommandRuleJson.Write(commandRules);

            if (settings.Worker is { } worker)
            {
                var workerNode = new JsonObject();
                if (!string.IsNullOrWhiteSpace(worker.WorkspaceRoot))
                    workerNode["workspaceRoot"] = worker.WorkspaceRoot;
                if (worker.RunTimeoutSeconds is { } runTimeoutSeconds)
                    workerNode["runTimeoutSeconds"] = runTimeoutSeconds;
                if (worker.MaxAgentSteps is { } workerMaxAgentSteps)
                    workerNode["maxAgentSteps"] = workerMaxAgentSteps;
                if (worker.DefaultToolTimeoutSeconds is { } workerToolTimeoutSeconds)
                    workerNode["defaultToolTimeoutSeconds"] = workerToolTimeoutSeconds;
                if (worker.MaxTaskPackageCharacters is { } maxTaskPackageCharacters)
                    workerNode["maxTaskPackageCharacters"] = maxTaskPackageCharacters;
                if (worker.MaxToolCalls is { } maxToolCalls)
                    workerNode["maxToolCalls"] = maxToolCalls;
                if (worker.MaxToolOutputCharacters is { } maxToolOutputCharacters)
                    workerNode["maxToolOutputCharacters"] = maxToolOutputCharacters;
                if (worker.MaxContextTokensPerRequest is { } maxContextTokensPerRequest)
                    workerNode["maxContextTokensPerRequest"] = maxContextTokensPerRequest;
                if (worker.MaxCumulativeContextTokens is { } maxCumulativeContextTokens)
                    workerNode["maxCumulativeContextTokens"] = maxCumulativeContextTokens;
                if (worker.MaxModelResponseCharacters is { } maxModelResponseCharacters)
                    workerNode["maxModelResponseCharacters"] = maxModelResponseCharacters;

                if (workerNode.Count > 0)
                    settingsNode["worker"] = workerNode;
            }

            if (settings.WindowsSandbox is { } sandbox)
            {
                var sandboxNode = new JsonObject();
                if (sandbox.Enabled)
                    sandboxNode["enabled"] = true;
                if (!string.IsNullOrWhiteSpace(sandbox.SetupExecutablePath))
                    sandboxNode["setupExecutablePath"] = sandbox.SetupExecutablePath;
                if (!string.IsNullOrWhiteSpace(sandbox.RunnerExecutablePath))
                    sandboxNode["runnerExecutablePath"] = sandbox.RunnerExecutablePath;
                if (!string.IsNullOrWhiteSpace(sandbox.SandboxHome))
                    sandboxNode["sandboxHome"] = sandbox.SandboxHome;
                if (sandbox.Policy != SandboxPolicyKind.WorkspaceWrite)
                    sandboxNode["policy"] =
                        sandbox.Policy == SandboxPolicyKind.ReadOnly ? "read-only" : "workspace-write";
                if (sandbox.NetworkPolicy != SandboxNetworkPolicy.Restricted)
                    sandboxNode["networkPolicy"] = WriteSandboxNetworkPolicy(sandbox.NetworkPolicy);
                if (sandbox.Proxy is { } proxy && proxy.Mode != SandboxProxyMode.FollowAppDefault)
                    sandboxNode["proxy"] = WriteSandboxProxyPolicy(proxy);
                if (!string.IsNullOrWhiteSpace(sandbox.SandboxTempRoot))
                    sandboxNode["sandboxTempRoot"] = sandbox.SandboxTempRoot;
                if (sandbox.AdditionalWriteRoots is { Count: > 0 } writeRoots)
                {
                    var rootsArray = new JsonArray();
                    foreach (var writeRoot in writeRoots)
                        rootsArray.Add((JsonNode?)JsonValue.Create(writeRoot));
                    sandboxNode["additionalWriteRoots"] = rootsArray;
                }

                if (sandbox.AdditionalReadRoots is { Count: > 0 } readRoots)
                {
                    var readRootsArray = new JsonArray();
                    foreach (var readRoot in readRoots)
                        readRootsArray.Add((JsonNode?)JsonValue.Create(readRoot));
                    sandboxNode["additionalReadRoots"] = readRootsArray;
                }

                if (sandbox.ExtraEnvironment is { Count: > 0 } environment)
                {
                    var environmentNode = new JsonObject();
                    foreach (var (name, value) in environment)
                        environmentNode[name] = value;
                    sandboxNode["extraEnvironment"] = environmentNode;
                }

                if (sandboxNode.Count > 0)
                    settingsNode["windowsSandbox"] = sandboxNode;
            }

            if (settings.Network is { } network)
            {
                var networkNode = new JsonObject
                {
                    ["defaultRoute"] = WriteNetworkRoute(network.DefaultRoute)
                };
                var proxies = new JsonArray();
                foreach (var proxy in network.Proxies)
                {
                    var proxyNode = new JsonObject
                    {
                        ["id"]       = proxy.Id,
                        ["name"]     = proxy.Name,
                        ["protocol"] = ProxyProtocolParser.ToValueString(proxy.Protocol),
                        ["host"]     = proxy.Host,
                        ["port"]     = proxy.Port
                    };
                    if (!string.IsNullOrWhiteSpace(proxy.CredentialTarget))
                        proxyNode["credentialTarget"] = proxy.CredentialTarget;
                    proxies.Add((JsonNode?)proxyNode);
                }

                networkNode["proxies"]  = proxies;
                settingsNode["network"] = networkNode;
            }

            if (settings.McpServers is { } mcpServers &&
                (mcpServers.Servers.Count > 0 || mcpServers.RejectedEntries.Count > 0 ||
                 mcpServers.RejectedPropertiesWithUnreadableIds.Count > 0))
                settingsNode["mcpServers"] = WriteMcpServers(mcpServers);

            if (settingsNode.Count > 0) root["settings"] = settingsNode;
        }

        return root;
    }

    /// <summary>
    ///     <para>把有效的 MCP server 设置按 ID 排序并写成规范 JSON。</para>
    ///     <para>Writes valid MCP server settings as canonical JSON sorted by ID.</para>
    /// </summary>
    private static JsonObject WriteMcpServers(McpServersSettings settings)
    {
        var node = new JsonObject();
        foreach (var server in settings.Servers.Values.OrderBy(server => server.Id, StringComparer.Ordinal))
        {
            var entry = new JsonObject
            {
                // transport 始终显式写出，默认禁用时不写 enabled，与其余设置段省略缺省值的写法一致。
                ["transport"] = McpTransportParser.ToValueString(server.Transport)
            };
            if (server.Stdio is { } stdio)
            {
                entry["command"] = stdio.Command;
                entry["arguments"] = WriteMcpStrings(stdio.Arguments);
                entry["workingDirectory"] = stdio.WorkingDirectory;
                entry["backend"] = stdio.Backend == ProcessExecutionBackendKind.Host
                    ? McpStdioSettings.HostBackend
                    : McpStdioSettings.SandboxBackend;
                entry["environmentAllowlist"] = WriteMcpStrings(stdio.EnvironmentAllowlist);
            }
            else
            {
                entry["url"] = server.Url;
                if (!string.IsNullOrEmpty(server.BearerTokenEnvironmentVariable))
                    entry["bearerTokenEnvironmentVariable"] = server.BearerTokenEnvironmentVariable;
            }
            if (server.Enabled) entry["enabled"] = true;
            if (server.AllowedTools.Count > 0)
                entry["allowedTools"] = WriteMcpStrings(server.AllowedTools);

            node[server.Id] = entry;
        }

        return node;
    }

    private static JsonArray WriteMcpStrings(IReadOnlyList<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }

    /// <summary>
    ///     <para>手工、无反射地把 JSON 绑定为 <see cref="UserConfig" />，错误消息包含字段路径与文件位置。</para>
    ///     <para>
    ///         Binds JSON to <see cref="UserConfig" /> manually without reflection; errors include field paths and
    ///         the file location.
    ///     </para>
    /// </summary>
    private static UserConfig Bind(JsonObject root, JsonElement rawRoot, string filePath)
    {
        var defaultProfile = ReadString(root, "defaultProfile", filePath);

        UserProfile[]? profiles = null;
        if (root["profiles"] is not null)
        {
            if (root["profiles"] is not JsonArray profileArray)
                throw new InvalidDataException($"User config field 'profiles' in '{filePath}' must be an array.");

            profiles = new UserProfile[profileArray.Count];
            var seenProfiles = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < profileArray.Count; i++)
            {
                if (profileArray[i] is not JsonObject profileNode)
                    throw new
                        InvalidDataException($"User config field 'profiles[{i}]' in '{filePath}' must be an object.");

                var name = ReadString(profileNode, "name", filePath)
                        ?? throw new
                               InvalidDataException($"User config field 'profiles[{i}].name' in '{filePath}' is required and must be a non-empty string.");
                if (!seenProfiles.Add(name))
                    throw new
                        InvalidDataException($"User config field 'profiles[{i}].name' in '{filePath}' duplicates profile name '{name}'.");

                UserProfileModel[]? models = null;
                if (profileNode["models"] is not null)
                {
                    if (profileNode["models"] is not JsonArray modelArray)
                        throw new
                            InvalidDataException($"User config field 'profiles[{i}].models' in '{filePath}' must be an array.");

                    models = new UserProfileModel[modelArray.Count];
                    var seenModels = new HashSet<string>(StringComparer.Ordinal);
                    for (var m = 0; m < modelArray.Count; m++)
                    {
                        if (modelArray[m] is not JsonObject modelNode)
                            throw new
                                InvalidDataException($"User config field 'profiles[{i}].models[{m}]' in '{filePath}' must be an object.");

                        var id = ReadString(modelNode, "id", filePath)
                              ?? throw new
                                     InvalidDataException($"User config field 'profiles[{i}].models[{m}].id' in '{filePath}' is required and must be a non-empty string.");
                        if (!seenModels.Add(id))
                            throw new
                                InvalidDataException($"User config field 'profiles[{i}].models[{m}].id' in '{filePath}' duplicates model id '{id}'.");

                        var contextWindow = ReadPositiveInt(modelNode, "contextWindowTokens", filePath,
                                                            $"profiles[{i}].models[{m}].contextWindowTokens")
                                         ?? throw new
                                                InvalidDataException($"User config field 'profiles[{i}].models[{m}].contextWindowTokens' in '{filePath}' is required and must be a positive integer.");
                        var displayName = ReadString(modelNode, "displayName", filePath);

                        IReadOnlyList<ModelReasoningEffort>? reasoningEfforts = null;
                        if (modelNode["reasoningEfforts"] is not null)
                        {
                            if (modelNode["reasoningEfforts"] is not JsonArray effortArray)
                                throw new
                                    InvalidDataException($"User config field 'profiles[{i}].models[{m}].reasoningEfforts' in '{filePath}' must be an array.");

                            var parsed      = new List<ModelReasoningEffort>();
                            var seenEfforts = new HashSet<ModelReasoningEffort>();
                            for (var e = 0; e < effortArray.Count; e++)
                            {
                                if (effortArray[e] is not JsonValue { } effortValue        ||
                                    effortValue.GetValueKind() is not JsonValueKind.String ||
                                    !ModelReasoningEffortParser.TryParse(effortValue.GetValue<string>(),
                                                                         out var effort))
                                    throw new
                                        InvalidDataException($"User config field 'profiles[{i}].models[{m}].reasoningEfforts[{e}]' in '{filePath}' has an invalid effort value; expected one of: {ModelReasoningEffortParser.AcceptedValuesText}.");
                                if (!seenEfforts.Add(effort))
                                    throw new
                                        InvalidDataException($"User config field 'profiles[{i}].models[{m}].reasoningEfforts[{e}]' in '{filePath}' duplicates effort '{ModelReasoningEffortParser.ToValueString(effort)}'.");

                                parsed.Add(effort);
                            }

                            // 空数组与缺省同义：未声明强度能力。
                            if (parsed.Count > 0) reasoningEfforts = parsed;
                        }

                        var defaultEffort = ReadReasoningEffort(modelNode, "defaultReasoningEffort", filePath,
                                                                $"profiles[{i}].models[{m}].defaultReasoningEffort");
                        if (defaultEffort is { } declaredDefault &&
                            (reasoningEfforts is null || !reasoningEfforts.Contains(declaredDefault)))
                            throw new
                                InvalidDataException($"User config field 'profiles[{i}].models[{m}].defaultReasoningEffort' in '{filePath}' must be one of the model's declared reasoningEfforts.");
                        models[m] = new UserProfileModel
                        {
                            Id                  = id,
                            DisplayName         = displayName,
                            ContextWindowTokens = contextWindow,
                            SupportsImageInput = ReadBool(modelNode, "supportsImageInput", filePath,
                                                          $"profiles[{i}].models[{m}].supportsImageInput") ?? false,
                            SupportsVideoInput = ReadBool(modelNode, "supportsVideoInput", filePath,
                                                          $"profiles[{i}].models[{m}].supportsVideoInput") ?? false,
                            SupportsPdfInput = ReadBool(modelNode, "supportsPdfInput", filePath,
                                                        $"profiles[{i}].models[{m}].supportsPdfInput") ?? false,
                            ReasoningEfforts       = reasoningEfforts,
                            DefaultReasoningEffort = defaultEffort
                        };
                    }
                }

                var endpoint = ReadString(profileNode, "endpoint", filePath) ?? string.Empty;
                if (UserConfigValidator.GetEndpointError(endpoint) is { } endpointError)
                    throw new
                        InvalidDataException($"User config field 'profiles[{i}].endpoint' in '{filePath}' {endpointError}.");
                var apiKeyEnvironmentVariable =
                    ReadString(profileNode, "apiKeyEnvironmentVariable", filePath) ?? string.Empty;
                var apiKeyCredentialTarget =
                    ReadString(profileNode, "apiKeyCredentialTarget", filePath) ?? string.Empty;
                var chatApi = ReadChatApi(profileNode, "chatApi", filePath, $"profiles[{i}].chatApi");

                profiles[i] = new UserProfile
                {
                    Name                      = name,
                    Endpoint                  = endpoint,
                    ApiKeyEnvironmentVariable = apiKeyEnvironmentVariable,
                    ApiKeyCredentialTarget    = apiKeyCredentialTarget,
                    ChatApi                   = chatApi,
                    DefaultModel              = ReadString(profileNode, "defaultModel", filePath) ?? string.Empty,
                    Models                    = models                                            ?? [],
                    Network = BindNetworkRoute(profileNode, "network", filePath,
                                               $"profiles[{i}].network")
                };
            }
        }

        UserConfigSettings? settings = null;
        if (root["settings"] is not JsonObject settingsNode)
        {
            var config = new UserConfig
            {
                DefaultProfile = defaultProfile,
                Profiles       = profiles ?? [],
                Settings       = null
            };
            UserConfigValidator.Validate(config);
            return config;
        }

        UserWorkerSettings? workerSettings = null;
        if (settingsNode["worker"] is not null)
        {
            if (settingsNode["worker"] is not JsonObject workerNode)
                throw new
                    InvalidDataException($"User config field 'settings.worker' in '{filePath}' must be an object.");

            workerSettings = new UserWorkerSettings
            {
                WorkspaceRoot = ReadString(workerNode, "workspaceRoot", filePath),
                RunTimeoutSeconds = ReadPositiveInt(workerNode, "runTimeoutSeconds", filePath,
                                                    "settings.worker.runTimeoutSeconds"),
                MaxAgentSteps =
                    ReadPositiveInt(workerNode, "maxAgentSteps", filePath, "settings.worker.maxAgentSteps"),
                DefaultToolTimeoutSeconds = ReadPositiveInt(workerNode, "defaultToolTimeoutSeconds", filePath,
                                                            "settings.worker.defaultToolTimeoutSeconds"),
                MaxTaskPackageCharacters = ReadPositiveInt(workerNode, "maxTaskPackageCharacters", filePath,
                                                           "settings.worker.maxTaskPackageCharacters"),
                MaxToolCalls =
                    ReadPositiveInt(workerNode, "maxToolCalls", filePath, "settings.worker.maxToolCalls"),
                MaxToolOutputCharacters = ReadPositiveInt(workerNode, "maxToolOutputCharacters", filePath,
                                                          "settings.worker.maxToolOutputCharacters"),
                MaxContextTokensPerRequest = ReadPositiveInt(workerNode, "maxContextTokensPerRequest", filePath,
                                                             "settings.worker.maxContextTokensPerRequest"),
                MaxCumulativeContextTokens = ReadPositiveInt(workerNode, "maxCumulativeContextTokens", filePath,
                                                             "settings.worker.maxCumulativeContextTokens"),
                MaxModelResponseCharacters = ReadPositiveInt(workerNode, "maxModelResponseCharacters", filePath,
                                                             "settings.worker.maxModelResponseCharacters")
            };
        }

        settings = new UserConfigSettings
        {
            Media         = BindMediaSettings(rawRoot.GetProperty("settings")),
            SessionTitles = BindSessionTitles(settingsNode, filePath),
            Permissions   = BindPermissions(settingsNode, filePath),
            RunBudget     = BindRunBudget(settingsNode, filePath),
            ModelTimeouts = BindModelTimeouts(settingsNode, filePath),
            MaxAgentSteps = ReadNonNegativeInt(settingsNode, "maxAgentSteps", filePath, "settings.maxAgentSteps"),
            ReservedOutputTokens =
                ReadNonNegativeInt(settingsNode, "reservedOutputTokens", filePath, "settings.reservedOutputTokens"),
            CompactionThreshold =
                ReadNonNegativeInt(settingsNode, "compactionThreshold", filePath, "settings.compactionThreshold"),
            DefaultToolTimeoutSeconds = ReadNonNegativeInt(settingsNode, "defaultToolTimeoutSeconds", filePath,
                                                           "settings.defaultToolTimeoutSeconds"),
            SessionDirectory      = ReadString(settingsNode, "sessionDirectory", filePath),
            SessionStoreDirectory = ReadString(settingsNode, "sessionStoreDirectory", filePath),
            CommandRules = root["settings"] is JsonObject s && s["commandRules"] is not null
                ? CommandRuleJson.Read(settingsNode, "commandRules", $"user config '{filePath}'")
                : null,
            Worker         = workerSettings,
            WindowsSandbox = BindWindowsSandbox(settingsNode, filePath),
            Network        = BindNetworkSettings(settingsNode, filePath),
            McpServers     = BindMcpServers(rawRoot.GetProperty("settings"), filePath, profiles)
        };

        var result = new UserConfig
        {
            DefaultProfile = defaultProfile,
            Profiles       = profiles ?? [],
            Settings       = settings
        };
        UserConfigValidator.Validate(result);
        return result;
    }

    private static JsonObject WriteNetworkRoute(NetworkRoute route) => new()
    {
        ["mode"]    = NetworkModeParser.ToValueString(route.Mode),
        ["proxyId"] = route.ProxyId
    };

    private static NetworkRoute? BindNetworkRoute(JsonObject parent, string property, string filePath,
                                                  string     fieldPath)
    {
        if (parent[property] is null) return null;
        if (parent[property] is not JsonObject routeNode)
            throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' must be an object.");

        var modeValue = ReadString(routeNode, "mode", filePath)
                     ?? throw new
                            InvalidDataException($"User config field '{fieldPath}.mode' in '{filePath}' is required.");
        if (!NetworkModeParser.TryParse(modeValue, out var mode))
            throw new
                InvalidDataException($"User config field '{fieldPath}.mode' in '{filePath}' has an invalid value '{modeValue}'; expected 'system', 'direct', or 'proxy'.");

        return new NetworkRoute
        {
            Mode    = mode,
            ProxyId = ReadString(routeNode, "proxyId", filePath)
        };
    }

    private static NetworkSettings? BindNetworkSettings(JsonObject settingsNode, string filePath)
    {
        if (settingsNode["network"] is null) return null;
        if (settingsNode["network"] is not JsonObject networkNode)
            throw new InvalidDataException($"User config field 'settings.network' in '{filePath}' must be an object.");

        var defaultRoute = networkNode["defaultRoute"] is null
            ? new NetworkRoute()
            : BindNetworkRoute(networkNode, "defaultRoute", filePath, "settings.network.defaultRoute")!;
        ProxyDefinition[] proxies = [];
        if (networkNode["proxies"] is not null)
        {
            if (networkNode["proxies"] is not JsonArray proxyArray)
                throw new
                    InvalidDataException($"User config field 'settings.network.proxies' in '{filePath}' must be an array.");

            proxies = new ProxyDefinition[proxyArray.Count];
            for (var i = 0; i < proxyArray.Count; i++)
            {
                if (proxyArray[i] is not JsonObject proxyNode)
                    throw new
                        InvalidDataException($"User config field 'settings.network.proxies[{i}]' in '{filePath}' must be an object.");
                var protocolText = ReadString(proxyNode, "protocol", filePath)
                                ?? throw new
                                       InvalidDataException($"User config field 'settings.network.proxies[{i}].protocol' in '{filePath}' is required.");
                if (!ProxyProtocolParser.TryParse(protocolText, out var protocol))
                    throw new
                        InvalidDataException($"User config field 'settings.network.proxies[{i}].protocol' in '{filePath}' has an invalid value '{protocolText}'; expected 'http', 'https', or 'socks5'.");
                var port = ReadPositiveInt(proxyNode, "port", filePath, $"settings.network.proxies[{i}].port")
                        ?? throw new
                               InvalidDataException($"User config field 'settings.network.proxies[{i}].port' in '{filePath}' is required.");
                proxies[i] = new ProxyDefinition
                {
                    Id               = ReadString(proxyNode, "id", filePath)   ?? string.Empty,
                    Name             = ReadString(proxyNode, "name", filePath) ?? string.Empty,
                    Protocol         = protocol,
                    Host             = ReadString(proxyNode, "host", filePath) ?? string.Empty,
                    Port             = port,
                    CredentialTarget = ReadString(proxyNode, "credentialTarget", filePath)
                };
            }
        }

        return new NetworkSettings { DefaultRoute = defaultRoute, Proxies = proxies };
    }

    /// <summary>
    ///     <para>严格绑定可信累计预算；拒绝未知字段、错误类型和非法上限。</para>
    ///     <para>Strictly binds trusted cumulative limits, rejecting unknown fields, wrong types and invalid limits.</para>
    /// </summary>
    private static RunBudgetLimits? BindRunBudget(JsonObject settings, string filePath)
    {
        if (!settings.TryGetPropertyValue("runBudget", out var node)) return null;
        try
        {
            if (node is not JsonObject supplied) throw new JsonException("runBudget must be an object");

            // source generation 会将缺省 init 属性赋为类型零值，先补齐宿主默认值。
            var complete =
                JsonSerializer.SerializeToNode(new RunBudgetLimits(), RunBudgetJsonContext.Default.RunBudgetLimits)!
                              .AsObject();
            foreach (var (name, value) in supplied) complete[name] = value?.DeepClone();

            var budget = complete.Deserialize(RunBudgetJsonContext.Default.RunBudgetLimits)
                      ?? throw new JsonException("runBudget must be an object");
            budget.Validate();
            return budget;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException)
        {
            throw new
                InvalidDataException($"User config field 'settings.runBudget' in '{filePath}' is invalid: {ex.Message}",
                                     ex);
        }
    }

    /// <summary>
    ///     <para>独立读取命名模型配置，不使用权限配置作为默认值。</para>
    ///     <para>Reads title-model settings independently, without defaults from permission settings.</para>
    /// </summary>
    private static SessionTitleSettings? BindSessionTitles(JsonObject settings, string filePath)
    {
        if (!settings.TryGetPropertyValue("sessionTitles", out var node)) return null;
        if (node is not JsonObject value)
            throw new InvalidDataException("settings.sessionTitles must be an object.");
        var result = new SessionTitleSettings
        {
            UseCurrentModel = ReadBool(value, "useCurrentModel", filePath, "settings.sessionTitles.useCurrentModel") ?? true,
            Profile = ReadString(value, "profile", filePath),
            Model = ReadString(value, "model", filePath)
        };
        result.Validate();
        return result;
    }

    /// <summary>
    ///     <para>严格绑定可信模型请求超时策略；拒绝未知字段、错误类型和非法期限，缺省沿用内置默认值。</para>
    ///     <para>Strictly binds model timeouts, rejecting unknown fields and invalid values; absence keeps built-in defaults.</para>
    /// </summary>
    private static ModelTimeouts? BindModelTimeouts(JsonObject settings, string filePath)
    {
        if (!settings.TryGetPropertyValue("modelTimeouts", out var node)) return null;
        try
        {
            if (node is not JsonObject supplied) throw new JsonException("modelTimeouts must be an object");

            // source generation 会将缺省 init 属性赋为类型零值，先补齐宿主默认值。
            var complete =
                JsonSerializer.SerializeToNode(ModelTimeouts.Default, ModelTimeoutsJsonContext.Default.ModelTimeouts)!
                              .AsObject();
            foreach (var (name, value) in supplied) complete[name] = value?.DeepClone();

            var timeouts = complete.Deserialize(ModelTimeoutsJsonContext.Default.ModelTimeouts)
                        ?? throw new JsonException("modelTimeouts must be an object");
            timeouts.Validate();
            return timeouts;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException)
        {
            throw new
                InvalidDataException($"User config field 'settings.modelTimeouts' in '{filePath}' is invalid: {ex.Message}",
                                     ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         绑定可信的 settings.windowsSandbox；字段缺失沿用保守默认（enabled=false、workspace-write、
    ///         网络受限、跟随软件默认代理）。绑定只做结构校验（类型与枚举值），
    ///         路径与组件存在性由组合器 fail-closed 校验。
    ///     </para>
    ///     <para>
    ///         Binds the trusted settings.windowsSandbox; missing fields keep the conservative defaults
    ///         (enabled=false, workspace-write, restricted network, app-default proxy). Binding checks
    ///         structure only (types and enum values); paths and component existence are validated
    ///         fail-closed by the composer.
    ///     </para>
    /// </summary>
    private static WindowsSandboxSettings? BindWindowsSandbox(JsonObject settingsNode, string filePath)
    {
        if (settingsNode["windowsSandbox"] is not JsonObject sandboxNode) return null;

        IReadOnlyList<string> additionalRoots = [];
        if (sandboxNode["additionalWriteRoots"] is not null)
        {
            if (sandboxNode["additionalWriteRoots"] is not JsonArray rootsArray)
                throw new
                    InvalidDataException($"User config field 'settings.windowsSandbox.additionalWriteRoots' in '{filePath}' must be an array.");

            var roots = new List<string>();
            foreach (var node in rootsArray)
            {
                if (node is not JsonValue value || value.GetValueKind() is not JsonValueKind.String)
                    throw new
                        InvalidDataException($"User config field 'settings.windowsSandbox.additionalWriteRoots' in '{filePath}' must contain strings only.");

                roots.Add(value.GetValue<string>());
            }

            additionalRoots = roots;
        }

        var additionalReadRoots = BindAdditionalReadRoots(sandboxNode, filePath);

        IReadOnlyDictionary<string, string>? extraEnvironment = null;
        // 沙箱网络固定为两态（全断网 / 全联网），忽略旧配置中残留的 allowTcpLoopback。
        if (sandboxNode["extraEnvironment"] is null)
            return new WindowsSandboxSettings
            {
                Enabled              = ReadBool(sandboxNode, "enabled", filePath, "settings.windowsSandbox.enabled") ?? false,
                AllowTcpLoopback     = false,
                SetupExecutablePath  = ReadString(sandboxNode, "setupExecutablePath", filePath)  ?? string.Empty,
                RunnerExecutablePath = ReadString(sandboxNode, "runnerExecutablePath", filePath) ?? string.Empty,
                SandboxHome          = ReadString(sandboxNode, "sandboxHome", filePath)          ?? string.Empty,
                Policy               = ReadSandboxPolicyKind(sandboxNode, filePath),
                NetworkPolicy        = ReadSandboxNetworkPolicy(sandboxNode, filePath),
                Proxy                = ReadSandboxProxyPolicy(sandboxNode, filePath),
                SandboxTempRoot      = ReadString(sandboxNode, "sandboxTempRoot", filePath),
                AdditionalWriteRoots = additionalRoots,
                AdditionalReadRoots  = additionalReadRoots,
                ExtraEnvironment     = extraEnvironment
            };

        if (sandboxNode["extraEnvironment"] is not JsonObject environmentNode)
            throw new
                InvalidDataException($"User config field 'settings.windowsSandbox.extraEnvironment' in '{filePath}' must be an object.");

        var environment = new List<KeyValuePair<string, string>>(environmentNode.Count);
        foreach (var (name, value) in environmentNode)
        {
            if (string.IsNullOrWhiteSpace(name)     ||
                value is not JsonValue { } envValue ||
                envValue.GetValueKind() is not JsonValueKind.String)
                throw new
                    InvalidDataException($"User config field 'settings.windowsSandbox.extraEnvironment' in '{filePath}' must map non-empty names to string values.");

            environment.Add(new KeyValuePair<string, string>(name, envValue.GetValue<string>()));
        }

        extraEnvironment = WindowsSandboxPolicyPlanner.NormalizeExtraEnvironment(environment);


        return new WindowsSandboxSettings
        {
            Enabled              = ReadBool(sandboxNode, "enabled", filePath, "settings.windowsSandbox.enabled") ?? false,
            AllowTcpLoopback     = false,
            SetupExecutablePath  = ReadString(sandboxNode, "setupExecutablePath", filePath)  ?? string.Empty,
            RunnerExecutablePath = ReadString(sandboxNode, "runnerExecutablePath", filePath) ?? string.Empty,
            SandboxHome          = ReadString(sandboxNode, "sandboxHome", filePath)          ?? string.Empty,
            Policy               = ReadSandboxPolicyKind(sandboxNode, filePath),
            NetworkPolicy        = ReadSandboxNetworkPolicy(sandboxNode, filePath),
            Proxy                = ReadSandboxProxyPolicy(sandboxNode, filePath),
            SandboxTempRoot      = ReadString(sandboxNode, "sandboxTempRoot", filePath),
            AdditionalWriteRoots = additionalRoots,
            AdditionalReadRoots  = additionalReadRoots,
            ExtraEnvironment     = extraEnvironment
        };
    }

    /// <summary>
    ///     <para>绑定可选的 additionalReadRoots；缺省为空列表，字符串之外的元素报出字段路径。</para>
    ///     <para>
    ///         Binds the optional additionalReadRoots; absent keeps an empty list, and non-string
    ///         elements fail with the field path.
    ///     </para>
    /// </summary>
    private static IReadOnlyList<string> BindAdditionalReadRoots(JsonObject sandboxNode, string filePath)
    {
        if (sandboxNode["additionalReadRoots"] is null) return [];
        if (sandboxNode["additionalReadRoots"] is not JsonArray rootsArray)
            throw new
                InvalidDataException($"User config field 'settings.windowsSandbox.additionalReadRoots' in '{filePath}' must be an array.");

        var roots = new List<string>();
        foreach (var node in rootsArray)
        {
            if (node is not JsonValue value || value.GetValueKind() is not JsonValueKind.String)
                throw new
                    InvalidDataException($"User config field 'settings.windowsSandbox.additionalReadRoots' in '{filePath}' must contain strings only.");

            roots.Add(value.GetValue<string>());
        }

        return roots;
    }

    /// <summary>
    ///     <para>读取可选的沙箱网络策略；缺失沿用 Restricted（默认逐次审批），非法值列出可接受取值。</para>
    ///     <para>
    ///         Reads the optional sandbox network policy; absent keeps Restricted (per-call approval),
    ///         an invalid value lists the accepted choices.
    ///     </para>
    /// </summary>
    private static SandboxNetworkPolicy ReadSandboxNetworkPolicy(JsonObject sandboxNode, string filePath)
    {
        var value = ReadString(sandboxNode, "networkPolicy", filePath);
        return value switch
        {
            null         => SandboxNetworkPolicy.Restricted,
            "restricted" => SandboxNetworkPolicy.Restricted,
            "enabled"    => SandboxNetworkPolicy.Enabled,
            _ => throw new
                InvalidDataException($"User config field 'settings.windowsSandbox.networkPolicy' in '{filePath}' has an invalid value '{value}'; " +
                                     "expected 'restricted' or 'enabled'.")
        };
    }

    /// <summary>
    ///     <para>
    ///         读取可选的沙箱代理策略；缺失或 mode 缺失沿用 FollowAppDefault，named 必须携带 proxyName。
    ///     </para>
    ///     <para>
    ///         Reads the optional sandbox proxy policy; absent node or mode keeps FollowAppDefault,
    ///         and named requires a proxyName.
    ///     </para>
    /// </summary>
    private static SandboxProxyPolicy ReadSandboxProxyPolicy(JsonObject sandboxNode, string filePath)
    {
        if (sandboxNode["proxy"] is null) return new SandboxProxyPolicy();
        if (sandboxNode["proxy"] is not JsonObject proxyNode)
            throw new
                InvalidDataException($"User config field 'settings.windowsSandbox.proxy' in '{filePath}' must be an object.");

        var modeValue = ReadString(proxyNode, "mode", filePath);
        var mode = modeValue switch
        {
            null                 => SandboxProxyMode.FollowAppDefault,
            "follow-app-default" => SandboxProxyMode.FollowAppDefault,
            "system"             => SandboxProxyMode.System,
            "direct"             => SandboxProxyMode.Direct,
            "named"              => SandboxProxyMode.Named,
            _ => throw new
                InvalidDataException($"User config field 'settings.windowsSandbox.proxy.mode' in '{filePath}' has an invalid value '{modeValue}'; " +
                                     "expected 'follow-app-default', 'system', 'direct', or 'named'.")
        };
        var proxyName = ReadString(proxyNode, "proxyName", filePath);
        if (mode == SandboxProxyMode.Named && string.IsNullOrWhiteSpace(proxyName))
            throw new
                InvalidDataException($"User config field 'settings.windowsSandbox.proxy.proxyName' in '{filePath}' is required when mode is 'named'.");

        return new SandboxProxyPolicy { Mode = mode, ProxyName = proxyName };
    }

    /// <summary>把沙箱网络策略写成规范字符串。Writes the sandbox network policy as its canonical string.</summary>
    private static string WriteSandboxNetworkPolicy(SandboxNetworkPolicy policy) => policy switch
    {
        SandboxNetworkPolicy.Enabled => "enabled",
        _                            => "restricted"
    };

    /// <summary>
    ///     把沙箱代理策略写成规范 JSON；凭据引用不写入，只保留名称。Writes the sandbox proxy policy as canonical JSON without credential
    ///     references, keeping only the name.
    /// </summary>
    private static JsonObject WriteSandboxProxyPolicy(SandboxProxyPolicy proxy)
    {
        var node = new JsonObject
        {
            ["mode"] = proxy.Mode switch
            {
                SandboxProxyMode.System => "system",
                SandboxProxyMode.Direct => "direct",
                SandboxProxyMode.Named  => "named",
                _                       => "follow-app-default"
            }
        };
        if (!string.IsNullOrWhiteSpace(proxy.ProxyName)) node["proxyName"] = proxy.ProxyName;
        return node;
    }

    /// <summary>
    ///     <para>读取可选布尔字段；类型非法时报出字段路径。</para>
    ///     <para>Reads an optional boolean property, reporting the field path on a type mismatch.</para>
    /// </summary>
    private static bool? ReadBool(JsonObject node, string property, string filePath, string fieldPath)
    {
        var value = node[property];
        if (value is null) return null;

        return value.GetValueKind() is not JsonValueKind.True and not JsonValueKind.False
            ? throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' must be a boolean.")
            : value.GetValue<bool>();
    }

    /// <summary>
    ///     <para>读取可选的沙箱策略种类；缺失沿用 workspace-write，非法值报出可接受的取值。</para>
    ///     <para>
    ///         Reads the optional sandbox policy kind; absent keeps workspace-write, an invalid value lists the
    ///         accepted choices.
    ///     </para>
    /// </summary>
    private static SandboxPolicyKind ReadSandboxPolicyKind(JsonObject sandboxNode, string filePath)
    {
        var value = ReadString(sandboxNode, "policy", filePath);
        return value switch
        {
            null              => SandboxPolicyKind.WorkspaceWrite,
            "workspace-write" => SandboxPolicyKind.WorkspaceWrite,
            "read-only"       => SandboxPolicyKind.ReadOnly,
            _ => throw new
                InvalidDataException($"User config field 'settings.windowsSandbox.policy' in '{filePath}' has an invalid value '{value}'; " +
                                     "expected 'workspace-write' or 'read-only'.")
        };
    }

    /// <summary>
    ///     <para>读取可选字符串字段。</para>
    ///     <para>Reads an optional string property.</para>
    /// </summary>
    private static string? ReadString(JsonObject node, string property, string filePath)
    {
        var value = node[property];
        if (value is null) return null;

        if (value.GetValueKind() is not JsonValueKind.String)
            throw new InvalidDataException($"User config field '{property}' in '{filePath}' must be a string.");

        var text = value.GetValue<string>();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>
    ///     <para>读取可选正整数字段，接受 JSON 数字或整数字符串。</para>
    ///     <para>Reads an optional positive integer property from a JSON number or an integer string.</para>
    /// </summary>
    private static int? ReadPositiveInt(JsonObject node, string property, string filePath, string fieldPath)
    {
        var value = ReadIntValue(node, property, filePath, fieldPath);
        return value is null or > 0
            ? value
            : throw new
                InvalidDataException($"User config field '{fieldPath}' in '{filePath}' must be a positive integer.");
    }

    /// <summary>
    ///     <para>读取可选非负整数字段，接受 JSON 数字或整数字符串。</para>
    ///     <para>Reads an optional non-negative integer property from a JSON number or an integer string.</para>
    /// </summary>
    private static int? ReadNonNegativeInt(JsonObject node, string property, string filePath, string fieldPath)
    {
        var value = ReadIntValue(node, property, filePath, fieldPath);
        if (value is null or >= 0) return value;

        throw new
            InvalidDataException($"User config field '{fieldPath}' in '{filePath}' must be a non-negative integer.");
    }

    /// <summary>
    ///     <para>
    ///         通过共享映射读取可选 chatApi 字段；字段缺失时沿用 Chat Completions 默认值，
    ///         非法值抛出包含字段路径与原值的错误。
    ///     </para>
    ///     <para>
    ///         Reads the optional chatApi property through the shared mapping; an absent property keeps the Chat
    ///         Completions default, an invalid one fails with the field path and raw value.
    ///     </para>
    /// </summary>
    private static ChatApiKind ReadChatApi(JsonObject node, string property, string filePath, string fieldPath)
    {
        var value = ReadString(node, property, filePath);
        if (value is null) return ChatApiKind.ChatCompletions;

        return ChatApiKindParser.TryParse(value, out var api)
            ? api
            : throw new
                InvalidDataException($"User config field '{fieldPath}' in '{filePath}' has an invalid value '{value}'; " +
                                     $"expected '{ChatApiKindParser.ChatCompletionsValue}' or '{ChatApiKindParser.ResponsesValue}'.");
    }

    /// <summary>
    ///     <para>
    ///         通过共享映射读取可选强度档位字段；非法值抛出包含字段路径、原值与可接受值列表的错误。
    ///     </para>
    ///     <para>
    ///         Reads the optional reasoning effort property through the shared mapping; an invalid value fails with
    ///         the field path, raw value, and the accepted values.
    ///     </para>
    /// </summary>
    private static ModelReasoningEffort? ReadReasoningEffort(JsonObject node, string property, string filePath,
                                                             string     fieldPath)
    {
        var value = ReadString(node, property, filePath);
        if (value is null) return null;

        return ModelReasoningEffortParser.TryParse(value, out var effort)
            ? effort
            : throw new
                InvalidDataException($"User config field '{fieldPath}' in '{filePath}' has an invalid value '{value}'; " +
                                     $"expected one of: {ModelReasoningEffortParser.AcceptedValuesText}.");
    }

    /// <summary>
    ///     <para>读取整数字段原始值，类型非法时给出明确诊断。</para>
    ///     <para>Reads the raw integer value and reports clear diagnostics for wrong types.</para>
    /// </summary>
    private static int? ReadIntValue(JsonObject node, string property, string filePath, string fieldPath)
    {
        var value = node[property];
        if (value is null) return null;

        try
        {
            return value.GetValueKind() == JsonValueKind.String
                ? int.Parse(value.GetValue<string>())
                : value.GetValue<int>();
        }
        catch (FormatException)
        {
            throw new InvalidDataException($"User config field '{fieldPath}' in '{filePath}' must be an integer.");
        }
    }
}
