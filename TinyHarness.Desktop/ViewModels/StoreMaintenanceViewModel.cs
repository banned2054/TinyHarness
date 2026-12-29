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

    internal StoreMaintenanceViewModel(Func<string, string, string, Task<MaintenanceResult>> execute)
    {
        _execute = execute;
        foreach (var action in new[] { "status", "preserve", "prepare", "migrate", "resume", "abort", "preview", "rollback" })
            _commands[action] = new AsyncCommand(() => RunAsync(action), ex =>
            {
                Message = $"维护失败 · {SessionContentErrorClassifier.ClassifyException(ex)} ({ex.HResult})";
            }) { Enabled = () => Allowed(action) };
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
        foreach (var command in _commands.Values) command.RefreshCanExecute();
    }

    private async Task RunAsync(string action)
    {
        Busy = true;
        _preview = false;
        Message = $"维护中 · {action}…";
        Refresh();
        try
        {
            _result = await _execute(action, Backup, Restore);
            if (action == "status" && _result.Evidence is { } evidence) Backup = evidence.Backup;
            _preview = action == "preview" && _result is { ExitCode: 0, Delta: not null };
            Message = _result.ToString();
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
