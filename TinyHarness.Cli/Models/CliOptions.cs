namespace TinyHarness.Cli.Models;

/// <summary>
///     支持的顶层命令。
///     Supported top-level commands.
/// </summary>
internal enum CliCommandKind
{
    Run,
    Chat,
    Smoke,
    Mcp,
    Init,
    Config,
    Provider,
    Auth,
    Model,
    Doctor,
    Sandbox,
    Session,
    Rules,
    Help,
    ProcessSmokeChild
}

/// <summary>
///     解析后的命令行意图。一个命令最多带一个主位置参数和一个次位置参数，
///     例如 `config set &lt;key&gt; &lt;value&gt;` 或 `provider add &lt;name&gt;`。
///     The parsed command-line intent. A command carries at most one primary and one secondary positional
///     argument, e.g. `config set &lt;key&gt; &lt;value&gt;` or `provider add &lt;name&gt;`.
/// </summary>
internal sealed record CliOptions
{
    public required CliCommandKind Kind { get; init; }

    /// <summary>run/无动词形式的提示词。The prompt for run/verbless invocations.</summary>
    public string? Prompt { get; init; }

    public string? ConfigPath { get; init; }

    public ReasoningDisplayMode ReasoningDisplay { get; init; } = ReasoningDisplayMode.Status;

    /// <summary>chat --session 的待续聊会话 ID（32 位十六进制）。The stored session id to resume (32 hex characters) for chat --session.</summary>
    public string? ResumeSessionId { get; init; }

    /// <summary>help 的主题命令；null 表示总览。Help topic command; null means the overview.</summary>
    public string? HelpTopic { get; init; }

    /// <summary>管理命令的子动词（show/set/list/add/use）。Sub-verb of a management command (show/set/list/add/use).</summary>
    public string? Subcommand { get; init; }

    /// <summary>主位置参数：profile 名、model id 或 config set 的键。Primary positional: profile name, model id, or config set key.</summary>
    public string? Primary { get; init; }

    /// <summary>次位置参数：config set 的值。Secondary positional: the config set value.</summary>
    public string? Secondary { get; init; }

    /// <summary>--provider 选项值。The --provider option value.</summary>
    public string? ProviderName { get; init; }

    /// <summary>model add 的 --context-window 值。The --context-window value of model add.</summary>
    public int? ContextWindowTokens { get; init; }

    public string? ModelDisplayName   { get; init; }
    public string? ModelEfforts       { get; init; }
    public string? ModelDefaultEffort { get; init; }

    /// <summary>auth set --env 选项值。The auth set --env option value.</summary>
    public string? EnvironmentVariable { get; init; }

    /// <summary>auth set --store 是否选择凭据存储。Whether auth set --store selected the credential store.</summary>
    public bool UseCredentialStore { get; init; }

    /// <summary>doctor --connect 是否联网测试。Whether doctor --connect was requested.</summary>
    public bool Connect { get; init; }

    /// <summary>sandbox provision --yes 是否跳过确认门。Whether sandbox provision --yes skipped the confirmation gate.</summary>
    public bool AssumeYes { get; init; }

    /// <summary>sandbox verify --case 的用例名过滤（逗号分隔）。Case-name filter of sandbox verify --case (comma separated).</summary>
    public IReadOnlyList<string>? CaseFilter { get; init; }

    /// <summary>sandbox verify --workspace 的验收工作区路径。The acceptance workspace path of sandbox verify --workspace.</summary>
    public string? VerifyWorkspace { get; init; }

    /// <summary>
    ///     sandbox verify --network 的网络模式（restricted|enabled；缺省 restricted）；隐藏的
    ///     verify-worker 亦经该字段接收父进程解析出的同一验收网络模式（缺省按常设设置同路）。
    ///     The network mode of sandbox verify --network (restricted|enabled; defaults
    ///     to restricted); the hidden verify-worker receives the same acceptance
    ///     network mode resolved by the parent through this field (defaulting to the
    ///     standing setting when absent).
    /// </summary>
    public string? VerifyNetwork { get; init; }

    /// <summary>sandbox verify-worker --marker 的 marker 文件路径。The marker file path of sandbox verify-worker --marker.</summary>
    public string? VerifyMarkerPath { get; init; }

    /// <summary>
    ///     sandbox verify-worker --hold-seconds 的保持秒数。The hold duration in seconds of sandbox verify-worker
    ///     --hold-seconds.
    /// </summary>
    public int? VerifyHoldSeconds { get; init; }

    /// <summary>
    ///     session store 的子命令：status／migrate／backup／verify／restore。
    ///     The session-store subcommand: status, migrate, backup, verify, or restore.
    /// </summary>
    public string? StoreOperation { get; init; }

    /// <summary>session store 的 --directory 值（受保护的 store 目录绝对路径）。The --directory value of session store (absolute protected store directory).</summary>
    public string? StoreDirectoryPath { get; init; }

    /// <summary>session store backup 的 --output 值（备份目录绝对路径）。The --output value of session store backup (absolute backup directory).</summary>
    public string? StoreOutputPath { get; init; }

    /// <summary>session store verify／restore 的 --backup 值（备份目录绝对路径）。The --backup value of session store verify/restore (absolute backup directory).</summary>
    public string? StoreBackupPath { get; init; }

    /// <summary>
    ///     session store migrate 的 --sidebar-preferences 值（桌面侧栏偏好文件绝对路径）。
    ///     The --sidebar-preferences value of session store migrate (absolute desktop sidebar preferences file path).
    /// </summary>
    public string? StoreSidebarPreferencesPath { get; init; }

    public string?                RuleWorkspace        { get; init; }
    public string?                RuleWorkingDirectory { get; init; }
    public string?                RuleExecutable       { get; init; }
    public string?                RuleMatch            { get; init; }
    public bool?                  RuleEnabled          { get; init; }
    public IReadOnlyList<string>? RuleArguments        { get; init; }
}
