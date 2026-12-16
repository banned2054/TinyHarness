using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Models.Permissions;

/// <summary>
///     <para>持久命令规则的参数匹配方式。</para>
///     <para>The argument matching mode of a persistent command rule.</para>
/// </summary>
public enum PersistentCommandRuleMatchKind
{
    /// <summary>完整参数数组逐项相等。Exact element-by-element match of the full argument array.</summary>
    Exact,

    /// <summary>按参数项前缀匹配，允许追加额外参数。Element-wise prefix match allowing appended arguments.</summary>
    Prefix
}

/// <summary>
///     <para>持久命令规则的生效状态。</para>
///     <para>The effective runtime status of a persistent command rule.</para>
/// </summary>
public enum PersistentCommandRuleStatus
{
    /// <summary>规则已启用且与可信确认记录及文件身份一致，可用于跳过宿主逐次审批。</summary>
    Active,

    /// <summary>规则已停用，不参与匹配。</summary>
    Disabled,

    /// <summary>规则已启用但缺少匹配当前修订的确认记录，需人工确认后生效。</summary>
    PendingConfirmation,

    /// <summary>可执行文件已缺失、被替换或路径重定向，需重新确认后生效。</summary>
    ExecutableIdentityChanged,

    /// <summary>工作区目录已缺失或最终路径已变更，需重新确认后生效。</summary>
    WorkspaceChanged,

    /// <summary>规则定义或绑定目标无效，不参与匹配。</summary>
    Invalid
}

/// <summary>
///     <para>持久命令规则管理操作类型。</para>
///     <para>The management action kind for a persistent command rule.</para>
/// </summary>
public enum PersistentCommandRuleAction
{
    Create,
    Update,
    Enable,
    Disable,
    Delete,
    Confirm
}

/// <summary>
///     <para>
///         一条持久宿主命令规则，定义允许在指定工作区内直接运行的宿主可执行文件、工作目录和参数条件。
///         规则 JSON 只表达规则内容，是否生效以可信设置中的确认记录为准。
///     </para>
///     <para>
///         One persistent host command rule defining an executable, working directory, and argument condition
///         allowed to run directly on the host inside a bound workspace. The rule JSON defines rule content only;
///         activation depends on the matching confirmation record in trusted settings.
///     </para>
/// </summary>
public sealed record PersistentCommandRule
{
    // 同名规则共存后保持授权键稳定，删除其他工作区的规则也不回退到旧键。
    internal bool ScopedAuthorization { get; init; }

    public const string AllowDecision  = "allow";
    public const string HostScope      = "host";
    public const int    CurrentVersion = 1;

    public string                         Id               { get; init; } = string.Empty;
    public bool                           Enabled          { get; init; } = true;
    public string                         Decision         { get; init; } = AllowDecision;
    public string                         ExecutionScope   { get; init; } = HostScope;
    public string                         WorkspaceRoot    { get; init; } = string.Empty;
    public string                         WorkingDirectory { get; init; } = ".";
    public string                         Executable       { get; init; } = string.Empty;
    public PersistentCommandRuleMatchKind Match            { get; init; } = PersistentCommandRuleMatchKind.Exact;
    public IReadOnlyList<string>          Arguments        { get; init; } = [];
}

/// <summary>
///     <para>规则文件的结构化内容（schemaVersion 与规则列表）。</para>
///     <para>The structured content of a persistent command rules file (schemaVersion and rules list).</para>
/// </summary>
public sealed record PersistentCommandRuleSet(
    int                                  SchemaVersion,
    IReadOnlyList<PersistentCommandRule> Rules)
{
    public static PersistentCommandRuleSet Empty { get; } = new(PersistentCommandRule.CurrentVersion, []);
}

/// <summary>
///     <para>
///         可信用户设置中的命令规则确认，将规则 ID、归一化修订与工作区根、工作目录及可执行文件的身份绑定。
///     </para>
///     <para>
///         A command rule confirmation in trusted user settings, binding the rule ID and normalized revision to
///         the identities of the workspace root, working directory, and executable.
///     </para>
/// </summary>
public sealed record PersistentCommandRuleConfirmation(
    string         RuleId,
    string         RuleRevision,
    DateTimeOffset ConfirmedUtc,
    string         ExecutableFinalPath,
    uint           ExecutableVolumeSerialNumber,
    uint           ExecutableFileIndexHigh,
    uint           ExecutableFileIndexLow,
    string         ExecutableSha256,
    string         WorkspaceFinalPath,
    string         WorkingDirectoryFinalPath,
    string         ConfirmationId,
    string         Source)
{
    /// <summary>
    ///     <para>确认时冻结的工作区根卷序列号。旧记录缺少根身份时需重新确认。</para>
    ///     <para>The workspace root volume serial at confirmation. Legacy records without root identity need re-confirmation.</para>
    /// </summary>
    public uint? WorkspaceVolumeSerialNumber { get; init; }

    /// <summary>
    ///     <para>确认时冻结的工作区根高 32 位文件索引。</para>
    ///     <para>The high 32-bit file index of the workspace root at confirmation.</para>
    /// </summary>
    public uint? WorkspaceFileIndexHigh { get; init; }

    /// <summary>
    ///     <para>确认时冻结的工作区根低 32 位文件索引。</para>
    ///     <para>The low 32-bit file index of the workspace root at confirmation.</para>
    /// </summary>
    public uint? WorkspaceFileIndexLow { get; init; }

    internal SandboxFileIdentity? WorkspaceIdentity =>
        WorkspaceVolumeSerialNumber is { } volumeSerial &&
        WorkspaceFileIndexHigh is { } indexHigh &&
        WorkspaceFileIndexLow is { } indexLow
            ? new SandboxFileIdentity(WorkspaceFinalPath, volumeSerial, indexHigh, indexLow)
            : null;

    /// <summary>
    ///     <para>
    ///         确认时冻结的工作目录卷序列号；与高/低文件索引一起绑定目录身份。缺失（旧记录或外部编辑）
    ///         视为未绑定，规则不参与匹配，避免同路径替换目录后复用旧确认。
    ///     </para>
    ///     <para>
    ///         The working-directory volume serial number frozen at confirmation, binding the directory
    ///         identity together with the high/low file index. Absence (legacy records or external edits)
    ///         counts as unbound so a replaced directory at the same path never reuses the old confirmation.
    ///     </para>
    /// </summary>
    public uint? WorkingDirectoryVolumeSerialNumber { get; init; }

    /// <summary>
    ///     <para>确认时冻结的工作目录高 32 位文件索引；缺失表示目录身份未绑定。</para>
    ///     <para>The high 32-bit file index frozen at confirmation; absent means the directory identity is unbound.</para>
    /// </summary>
    public uint? WorkingDirectoryFileIndexHigh { get; init; }

    /// <summary>
    ///     <para>确认时冻结的工作目录低 32 位文件索引；缺失表示目录身份未绑定。</para>
    ///     <para>The low 32-bit file index frozen at confirmation; absent means the directory identity is unbound.</para>
    /// </summary>
    public uint? WorkingDirectoryFileIndexLow { get; init; }
}

/// <summary>
///     <para>规则文件条目与其当前归一化修订、确认记录和生效状态。</para>
///     <para>A rule entry paired with its normalized revision, confirmation record, and effective status.</para>
/// </summary>
public sealed record PersistentCommandRuleEntry(
    PersistentCommandRule              Rule,
    string                             Revision,
    PersistentCommandRuleStatus        Status,
    PersistentCommandRuleConfirmation? Confirmation,
    string?                            Diagnostic);

/// <summary>
///     <para>持久命令规则加载失败的原因，用于选择对应的恢复路径。</para>
///     <para>The cause of a persistent command rule load failure, used to select the recovery path.</para>
/// </summary>
public enum PersistentCommandRuleLoadFailureKind
{
    None,

    /// <summary>
    ///     <para>规则文件已成功读取，但 JSON 格式、版本或规则字段未通过校验。</para>
    ///     <para>The rules file was read successfully, but its JSON, version, or rule fields failed validation.</para>
    /// </summary>
    InvalidRulesFile,
    RevocationLedgerUnreadable,
    Other
}

/// <summary>
///     <para>规则加载结果，失败时携带诊断与失败类型，且不返回任何活动规则。</para>
///     <para>
///         The result of loading persistent rules. A failure carries a diagnostic and its kind with no active rules.
///     </para>
/// </summary>
public sealed record PersistentCommandRuleLoadResult(
    string                                    FilePath,
    string                                    FileRevision,
    IReadOnlyList<PersistentCommandRuleEntry> Entries,
    string?                                   FileError = null)
{
    public PersistentCommandRuleLoadFailureKind FailureKind { get; init; }

    public bool IsValid => FileError is null;
}

/// <summary>
///     <para>
///         一条冻结的规则变更提案，绑定基线文件修订、归一化前后内容、差异行与风险事实，
///         供人工确认并在提交时复核基线。
///     </para>
///     <para>
///         A frozen rule-change proposal binding the baseline file revision, normalized before/after content,
///         diff lines, and risk facts for human confirmation and commit-time baseline verification.
///     </para>
/// </summary>
public sealed record PersistentCommandRuleProposal(
    PersistentCommandRuleAction Action,
    string                      RuleId,
    string                      ExpectedFileRevision,
    PersistentCommandRule?      Before,
    PersistentCommandRule?      After,
    string?                     AfterRevision,
    bool                        RequiresConfirmation,
    string                      Source,
    IReadOnlyList<string>       DiffLines,
    IReadOnlyList<string>       RiskFacts,
    SandboxFileIdentity?        FrozenExecutableIdentity        = null,
    string?                     FrozenExecutableSha256          = null,
    string?                     FrozenWorkspaceFinalPath        = null,
    string?                     FrozenWorkingDirectoryFinalPath = null,
    SandboxFileIdentity?        FrozenWorkingDirectoryIdentity  = null)
{
    internal SandboxFileIdentity? FrozenWorkspaceIdentity { get; init; }
}

/// <summary>
///     <para>损坏规则文件重置提案，绑定用户确认时观察到的错误摘要与原始文件哈希，提交前在锁内复核。</para>
///     <para>
///         A reset proposal for a corrupt rules file, binding the observed error and raw file hash confirmed by
///         the user and re-verified under the cross-process lock before resetting.
///     </para>
/// </summary>
public sealed record PersistentCommandRuleResetProposal(
    string FilePath,
    string ObservedContentHash,
    string ObservedFileError,
    string Source);

/// <summary>
///     <para>持久命令规则命中的详细结果，携带规则标识、修订、确认记录、可执行文件身份与工作目录身份。</para>
///     <para>
///         The detailed result of a persistent command rule match, carrying the rule ID, revision,
///         confirmation record, verified executable identity, and verified working-directory identity.
///     </para>
/// </summary>
public sealed record PersistentCommandRuleMatch(
    PersistentCommandRule             Rule,
    string                            RuleRevision,
    PersistentCommandRuleConfirmation Confirmation,
    string                            ResolvedExecutablePath,
    SandboxFileIdentity               ExecutableIdentity,
    string                            ExecutableSha256,
    string                            WorkspaceFinalPath,
    string                            WorkingDirectoryFinalPath,
    SandboxFileIdentity               WorkingDirectoryIdentity);

/// <summary>
///     <para>规则提交成功后的返回摘要。</para>
///     <para>The summary returned after committing a persistent command rule change.</para>
/// </summary>
public sealed record PersistentCommandRuleCommitResult(
    string                       RuleId,
    PersistentCommandRuleAction  Action,
    string?                      RuleRevision,
    string                       FileRevision,
    PersistentCommandRuleStatus? Status,
    string                       AuditSummary,
    string?                      ConfirmationId = null,
    string?                      AuditWarning   = null);
