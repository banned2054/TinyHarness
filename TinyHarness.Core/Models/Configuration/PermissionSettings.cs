using TinyHarness.Core.Models.Permissions;

namespace TinyHarness.Core.Models.Configuration;

/// <summary>
///     <para>
///         可信用户层的权限设置。当前形状只区分审批模式（defaultApprovalMode）与独立审批模型；
///         仍携带 defaultMode/composerModes 的旧配置按迁移待确认态读取，确认前不拒载其余字段。
///     </para>
///     <para>
///         Trusted user-level permission settings. The current shape carries only the default approval mode
///         and the independent reviewer model; legacy configs still holding defaultMode/composerModes load as
///         pending-migration state without rejecting their other fields.
///     </para>
/// </summary>
public sealed record PermissionSettings
{
    /// <summary>
    ///     <para>
    ///         旧七模式默认值；仅在配置仍处于旧形状（迁移待确认或显式编辑旧形状）时非空。
    ///         运行时授权不再读取它，仅供迁移映射与界面过渡展示。
    ///     </para>
    ///     <para>
    ///         The legacy seven-preset default; non-null only while the config is still in the legacy shape
    ///         (pending migration or an explicit legacy edit). Runtime authorization never reads it; it feeds
    ///         the migration mapping and transitional UI display only.
    ///     </para>
    /// </summary>
    public string? LegacyDefaultMode { get; init; }

    /// <summary>
    ///     <para>旧 Composer 菜单可见集；与 <see cref="LegacyDefaultMode" /> 同生同灭。</para>
    ///     <para>
    ///         The legacy composer-menu visibility set; lives and dies together with <see cref="DefaultMode" />.
    ///     </para>
    /// </summary>
    public IReadOnlyList<string>? LegacyComposerModes { get; init; }

    /// <summary>
    ///     <para>当前形状的默认审批模式；缺省为人工审批。</para>
    ///     <para>The current-shape default approval mode; defaults to human approval.</para>
    /// </summary>
    public SessionApprovalMode DefaultApprovalMode { get; init; } = SessionApprovalMode.HumanApproval;

    public bool    UseCurrentModel { get; init; } = true;
    public string? ReviewerProfile { get; init; }
    public string? ReviewerModel   { get; init; }

    /// <summary>
    ///     <para>
    ///         检测到旧 defaultMode/composerModes 且迁移尚未确认；为 true 时配置其余字段照常可用。
    ///     </para>
    ///     <para>
    ///         Legacy defaultMode/composerModes were detected and migration is not yet confirmed; other config
    ///         fields stay fully usable while this is true.
    ///     </para>
    /// </summary>
    public bool PendingMigration { get; init; }

    /// <summary>
    ///     <para>
    ///         常设信任的显式确认记录；null 表示用户尚未确认（检测到常设设置即迁移待确认态，
    ///         联网与附加写根写一律逐次审批）。范围修订与记录不一致时同样视为未确认。
    ///     </para>
    ///     <para>
    ///         The explicit standing-trust confirmation record; null means the user has not confirmed yet
    ///         (detected standing settings keep networking and additional-root writes on per-call approval).
    ///         A scope revision that no longer matches the record counts as unconfirmed as well.
    ///     </para>
    /// </summary>
    public StandingTrustConfirmation? StandingTrustConfirmation { get; init; }

    /// <summary>
    ///     <para>
    ///         可信用户设置中保存的持久宿主命令规则确认记录；每条记录把规则 ID、归一化修订、
    ///         工作区根、工作目录及可执行文件身份绑定。缺失或与规则文件不一致时规则处于待确认态。
    ///     </para>
    ///     <para>
    ///         Persistent host command rule confirmation records stored in trusted user settings; each record
    ///         binds the rule ID and normalized revision to the workspace root, working directory and executable identities.
    ///         Missing or mismatched records keep the rule pending confirmation.
    ///     </para>
    /// </summary>
    public IReadOnlyList<PersistentCommandRuleConfirmation>? CommandRuleConfirmations { get; init; }

    /// <summary>
    ///     <para>
    ///         校验两种形状：当前形状要求已定义的审批模式；旧形状沿用"菜单互异且含默认值"规则；
    ///         指定审批模型时必须同时提供供应商和模型。
    ///     </para>
    ///     <para>
    ///         Validates both shapes: the current shape requires a defined approval mode; the legacy shape keeps
    ///         the "distinct visible modes including the default" rule; a fixed reviewer requires both provider
    ///         and model.
    ///     </para>
    /// </summary>
    public void Validate()
    {
        if (!Enum.IsDefined(DefaultApprovalMode))
            throw new InvalidDataException("Permission settings require a defined default approval mode.");
        if (PendingMigration && LegacyDefaultMode is null)
            throw
                new InvalidDataException("A pending-migration permission setting must carry its legacy default mode.");
        if (LegacyDefaultMode is { } legacyDefault)
            if (LegacyPermissionSelectionMapper.FromLegacyName(legacyDefault) is null ||
                LegacyComposerModes is null || LegacyComposerModes.Count == 0 ||
                LegacyComposerModes.Any(mode => LegacyPermissionSelectionMapper.FromLegacyName(mode) is null) ||
                LegacyComposerModes.Distinct().Count() != LegacyComposerModes.Count ||
                !LegacyComposerModes.Contains(legacyDefault, StringComparer.Ordinal))
                throw new
                    InvalidDataException("Legacy permission settings require distinct visible modes including the default.");

        if (!UseCurrentModel &&
            (string.IsNullOrWhiteSpace(ReviewerProfile) || string.IsNullOrWhiteSpace(ReviewerModel)))
            throw new InvalidDataException("Select a provider and model for AI approval.");

        if (StandingTrustConfirmation is { } confirmation)
        {
            if (confirmation.ConfirmedUtc == default)
                throw new InvalidDataException("A standing-trust confirmation must carry its confirmation time.");
            if (string.IsNullOrWhiteSpace(confirmation.ScopeRevision))
                throw new
                    InvalidDataException("A standing-trust confirmation must carry the confirmed scope revision.");
        }

        if (CommandRuleConfirmations is { Count: > 0 } ruleConfirmations)
        {
            var seenRuleIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in ruleConfirmations)
            {
                if (string.IsNullOrWhiteSpace(item.RuleId))
                    throw new InvalidDataException("A command-rule confirmation must carry its ruleId.");
                if (!seenRuleIds.Add(item.RuleId))
                    throw new InvalidDataException($"Duplicate command-rule confirmation for '{item.RuleId}'.");
                if (string.IsNullOrWhiteSpace(item.RuleRevision))
                    throw new InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry its ruleRevision.");
                if (item.ConfirmedUtc == default)
                    throw new InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry its confirmation time.");
                if (string.IsNullOrWhiteSpace(item.ExecutableFinalPath))
                    throw new InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry its executableFinalPath.");
                if (string.IsNullOrWhiteSpace(item.ExecutableSha256))
                    throw new InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry its executableSha256.");
                if (string.IsNullOrWhiteSpace(item.WorkspaceFinalPath))
                    throw new InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry its workspaceFinalPath.");
                if (string.IsNullOrWhiteSpace(item.WorkingDirectoryFinalPath))
                    throw new InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry its workingDirectoryFinalPath.");
                if (item.WorkspaceIdentity is null &&
                    (item.WorkspaceVolumeSerialNumber.HasValue ||
                     item.WorkspaceFileIndexHigh.HasValue ||
                     item.WorkspaceFileIndexLow.HasValue))
                    throw new
                        InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry either all or none of its workspace-root identity fields.");
                // 目录身份必须三项齐全或三项全缺：半套记录无法可靠比较，按无效记录拒绝。
                var directoryIdentityParts = new[]
                {
                    item.WorkingDirectoryVolumeSerialNumber.HasValue,
                    item.WorkingDirectoryFileIndexHigh.HasValue,
                    item.WorkingDirectoryFileIndexLow.HasValue
                };
                if (directoryIdentityParts.Any(present => present) && directoryIdentityParts.Any(present => !present))
                    throw new
                        InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry either all or none of its working-directory identity fields.");
                if (string.IsNullOrWhiteSpace(item.ConfirmationId))
                    throw new InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry its confirmationId.");
                if (string.IsNullOrWhiteSpace(item.Source))
                    throw new InvalidDataException($"Command-rule confirmation '{item.RuleId}' must carry its source.");
            }
        }
    }
}

/// <summary>
///     <para>
///         常设信任的显式确认记录：确认时间与确认时的范围修订（网络策略与附加读写根的稳定指纹）。
///         设置范围变化会使记录与当前范围修订不一致，回到未确认态等待重新确认。
///     </para>
///     <para>
///         The explicit standing-trust confirmation record: the confirmation time and the scope revision at
///         confirmation time (a stable fingerprint of the network policy and additional read/write roots). A
///         settings change makes the record diverge from the current scope revision, returning to the
///         unconfirmed state until re-confirmed.
///     </para>
/// </summary>
public sealed record StandingTrustConfirmation(DateTimeOffset ConfirmedUtc, string ScopeRevision);
