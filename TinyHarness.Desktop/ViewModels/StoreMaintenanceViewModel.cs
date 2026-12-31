using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>设置页和受阻提示共享的维护操作与确认状态。</para>
///     <para>Shares maintenance operations and confirmation state across both entry points.</para>
/// </summary>
public sealed class StoreMaintenanceViewModel : ObservableObject
{
    private readonly Func<string, string, string, Task<MaintenanceResult>> _execute;
    private readonly Dictionary<string, AsyncCommand> _commands = [];
    private MaintenanceResult? _result;
    internal string? PreviewHash => _result?.PreviewHash;
    internal MaintenanceDelta? PreviewDelta => _result?.Delta;
    private bool _preview;
    private string _backup = "";
    private string _restore = "";
    private string _message = "请先预检当前会话库。";
    private bool _busy;
    private string? _store;
    private bool _failed;

    private string? _openDiagnostic;

    /// <summary>
    ///     <para>记录启动诊断并预检受阻的会话目录。</para>
    ///     <para>Records the startup diagnostic and inspects the blocked session directory.</para>
    /// </summary>
    internal async Task StartAsync(string store, string? detail = null)
    {
        _openDiagnostic = detail?.StartsWith("Migration required:", StringComparison.Ordinal) == true ||
                          detail?.StartsWith("Failed to open session store (MigrationDiagnostic", StringComparison.Ordinal) == true
            ? detail : null;
        _store = Path.TrimEndingDirectorySeparator(store);
        await Inspect.ExecuteAsync();
    }

    private bool CanContinue => _result is { Evidence: { } evidence } &&
        evidence.Backup == Backup && (_result.Actions.Contains("resume") || _result.Actions.Contains("migrate"));
    private bool CanStart => _result is { State: MigrationState.S1 or MigrationState.S2, Evidence: null } &&
                             (_result.ExitCode == 0 || _result.CanCreateGlobalLock) &&
        _result.Actions.Contains("prepare") && !_result.Actions.Contains("migrate");
    public bool HasPlan => !_failed && (CanStart || CanContinue) && Path.IsPathFullyQualified(Backup);
    public string Heading => Busy ? "正在处理会话数据" : _failed ? "操作未完成" :
        !HasPlan ? "暂时无法打开会话" : CanContinue ? "继续迁移会话" : "升级会话存储";
    public string PrimaryLabel => CanContinue ? "继续迁移" : "备份并迁移";
    public string Summary => _result?.SourceSize is { } size && _result.State is MigrationState.S1 or MigrationState.S2
        ? $"{size.Sessions} 个会话  ·  旧数据 {size.Bytes:N0} 字节" : "";
    public string Guidance => Busy ? Message :
        _failed ? BlockGuidance(_result?.Reason, "请保留原目录和已有备份，重新检查后再继续。") :
        HasPlan ? CanContinue ? "已找到迁移备份。继续后会重新核验备份并完成迁移。" :
            "新版需要升级会话存储。我们会先备份并验证旧数据，再迁移会话。请先退出其他 TinyHarness 实例。" :
        BlockGuidance(_result?.Reason, "无法确认会话存储状态，已暂停写入。请保留原始文件，并在设置中检查存储。");

    private static string BlockGuidance(string? reasons, string fallback) =>
        string.Join(" ", (reasons ?? "").Split(',').Select(reason => reason switch
        {
            "BusyLock" => "锁文件正被占用，请退出其他 TinyHarness 实例后重新检查。",
            "DatabaseSidecar" => "发现数据库边车文件，请退出其他 TinyHarness 实例后重新检查，保留所有文件。",
            "MissingLock" => "缺少迁移所需的锁文件，请确认会话目录完整。",
            "DeletionResidue" => "待删除目录有残留或无法安全检查，请保留原始文件。",
            "PendingDeletion" => "存在尚未完成的会话删除操作。",
            "Space" => "磁盘可用空间不足。",
            "RestorePending" => "上次恢复尚未完成。",
            "InvalidEvidence" => "无法核验会话存储文件或迁移记录。",
            "MissingMaintenanceEvidence" => "未找到续作所需的备份记录。请在设置中检查恢复选项。",
            _ => fallback
        }).Distinct());

    public AsyncCommand Upgrade { get; }

    internal StoreMaintenanceViewModel(Func<string, string, string, Task<MaintenanceResult>> execute)
    {
        _execute = execute;
        Upgrade = new AsyncCommand(() => RunAsync(CanStart ? "upgrade" :
            _result!.Actions.Contains("resume") ? "resume" : "migrate"), ReportFailure)
            { Enabled = () => !Busy && HasPlan };
        foreach (var action in new[] { "status", "preserve", "prepare", "migrate", "resume", "abort", "preview", "rollback" })
            _commands[action] = new AsyncCommand(() => RunAsync(action), ReportFailure) { Enabled = () => Allowed(action) };
    }

    private void ReportFailure(Exception ex)
    {
        _failed = true;
        _result = null;
        Message = $"维护失败 · {SessionContentErrorClassifier.ClassifyException(ex)} ({ex.HResult})";
        Refresh();
    }

    public AsyncCommand Inspect => _commands["status"];
    public AsyncCommand Preserve => _commands["preserve"];
    public AsyncCommand Prepare => _commands["prepare"];
    public AsyncCommand Migrate => _commands["migrate"];
    public AsyncCommand Resume => _commands["resume"];
    public AsyncCommand Abort => _commands["abort"];
    public AsyncCommand Preview => _commands["preview"];
    public AsyncCommand Confirm => _commands["rollback"];
    public bool Busy { get => _busy; private set => SetProperty(ref _busy, value); }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }

    public string Backup
    {
        get => _backup;
        set
        {
            if (!SetProperty(ref _backup, value)) return;
            _preview = false;
            Refresh();
        }
    }

    public string Restore
    {
        get => _restore;
        set
        {
            if (SetProperty(ref _restore, value)) Refresh();
        }
    }

    internal void Reset()
    {
        _preview = false;
        _result = null;
        _store = null;
        _openDiagnostic = null;
        _failed = false;
        Backup = Restore = "";
        Message = "请先预检当前会话库。";
        Refresh();
    }

    private bool Allowed(string action) =>
        !Busy && (action == "status" ||
            _result?.Actions.Contains(action) == true && Path.IsPathFullyQualified(Backup) &&
            (action != "rollback" || _preview) &&
            (action is not ("abort" or "rollback") || Path.IsPathFullyQualified(Restore)));

    private void Refresh()
    {
        OnPropertyChanged(nameof(Heading));
        OnPropertyChanged(nameof(Guidance));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(PrimaryLabel));
        Upgrade.RefreshCanExecute();
        foreach (var command in _commands.Values) command.RefreshCanExecute();
    }

    private async Task RunAsync(string action)
    {
        Busy = true;
        _preview = false;
        Message = action switch
        {
            "status" => "正在检查会话目录和备份记录…",
            "upgrade" => "正在备份、校验并迁移会话，请勿关闭窗口…",
            "resume" or "migrate" => "正在核验备份并迁移会话，请勿关闭窗口…",
            _ => $"维护中 · {action}…"
        };
        Refresh();
        try
        {
            _result = await _execute(action, Backup, Restore);
            _failed = _result.ExitCode != 0 && (action != "status" || _result.State == MigrationState.S7);
            if (_result is { State: MigrationState.S7, ExitCode: 0 }) _openDiagnostic = null;
            if (action == "status" && _result.Evidence is { } evidence) Backup = evidence.Backup;
            else if (action == "status" && CanStart && string.IsNullOrWhiteSpace(Backup) &&
                     _store != null && Path.GetDirectoryName(_store) is { } parent)
                Backup = Path.Combine(parent, $"TinyHarness-backup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
            _preview = action == "preview" && _result is { ExitCode: 0, Delta: not null };
            Message = _result.ToString();
            if (action == "status" && _openDiagnostic != null) Message += $"\n启动时：{_openDiagnostic}";
            if (_result.Snapshot != null) Message += $"\n新库备份 {_result.Snapshot}";
            if (_result.Restored != null) Message += $"\n已恢复到 {_result.Restored}";
            if (_preview) Message += "\n旧副本将缺少上述增量。确认后仅发布到独立空目录。";
        }
        finally
        {
            Busy = false;
            Refresh();
        }
    }
}
