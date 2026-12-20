namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>桌面端任务清单条目的展示状态。</para>
///     <para>The display status of a desktop work-list item.</para>
/// </summary>
public enum WorkItemVisualStatus
{
    /// <summary>
    ///     <para>待开始（wire 值 pending）。</para>
    ///     <para>Not started yet (wire value pending).</para>
    /// </summary>
    Pending,

    /// <summary>
    ///     <para>进行中（wire 值 in_progress）。</para>
    ///     <para>Currently in progress (wire value in_progress).</para>
    /// </summary>
    InProgress,

    /// <summary>
    ///     <para>已完成（wire 值 completed）。</para>
    ///     <para>Completed (wire value completed).</para>
    /// </summary>
    Completed,

    /// <summary>
    ///     <para>已取消（wire 值 cancelled）。</para>
    ///     <para>Cancelled (wire value cancelled).</para>
    /// </summary>
    Cancelled
}

/// <summary>
///     <para>会话任务清单的单条视图模型；按稳定 Id 原地更新以保持列表位置与进行中动画连续。</para>
///     <para>
///         View model for a single session work item; updates in place by stable Id to preserve list order and ongoing
///         animations.
///     </para>
/// </summary>
public sealed class WorkItemViewModel : ObservableObject
{
    private string               _title;
    private WorkItemVisualStatus _status;
    private bool                 _hostAnimationActive;

    /// <summary>
    ///     <para>创建任务清单条目视图模型。</para>
    ///     <para>Creates a work-item view model.</para>
    /// </summary>
    public WorkItemViewModel(string id, string title, WorkItemVisualStatus status, bool hostAnimationActive)
    {
        Id                   = id;
        _title               = title;
        _status              = status;
        _hostAnimationActive = hostAnimationActive;
    }

    public string Id { get; }

    public string Title
    {
        get => _title;
        private set
        {
            if (!SetProperty(ref _title, value)) return;
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public WorkItemVisualStatus Status
    {
        get => _status;
        private set
        {
            var wasAnimating = IsAnimating;
            if (!SetProperty(ref _status, value)) return;
            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(IsInProgress));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(IsCancelled));
            OnPropertyChanged(nameof(StatusLabel));
            OnPropertyChanged(nameof(ToolTipText));
            if (wasAnimating != IsAnimating) OnPropertyChanged(nameof(IsAnimating));
        }
    }

    public bool IsPending    => _status == WorkItemVisualStatus.Pending;
    public bool IsInProgress => _status == WorkItemVisualStatus.InProgress;
    public bool IsCompleted  => _status == WorkItemVisualStatus.Completed;
    public bool IsCancelled  => _status == WorkItemVisualStatus.Cancelled;
    public bool IsAnimating  => _hostAnimationActive && _status == WorkItemVisualStatus.InProgress;

    public string StatusLabel => _status switch
    {
        WorkItemVisualStatus.InProgress => "进行中",
        WorkItemVisualStatus.Completed  => "已完成",
        WorkItemVisualStatus.Cancelled  => "已取消",
        _                               => "待开始"
    };

    public string ToolTipText => $"{StatusLabel} · {_title}";

    /// <summary>
    ///     <para>原地更新条目标题与状态，仅在字段实际变化时发出通知。</para>
    ///     <para>Updates the item's title and status in place, raising notifications only when values change.</para>
    /// </summary>
    public void Update(string title, WorkItemVisualStatus status)
    {
        Title  = title;
        Status = status;
    }

    /// <summary>
    ///     <para>更新宿主动画门控；仅当会话选中且列表展开时允许进行中点阵动画运行。</para>
    ///     <para>Updates the host animation gate so the in-progress spinner runs only when selected and expanded.</para>
    /// </summary>
    public void SetHostAnimationActive(bool active)
    {
        var wasAnimating = IsAnimating;
        _hostAnimationActive = active;
        if (wasAnimating != IsAnimating) OnPropertyChanged(nameof(IsAnimating));
    }

    /// <summary>
    ///     <para>将后端工作项状态字符串解析为展示枚举；未知值回退为待开始。</para>
    ///     <para>Parses a backend work-item status string into the display enum, falling back to Pending.</para>
    /// </summary>
    public static WorkItemVisualStatus ParseStatus(string? status) => status switch
    {
        "in_progress" => WorkItemVisualStatus.InProgress,
        "completed"   => WorkItemVisualStatus.Completed,
        "cancelled"   => WorkItemVisualStatus.Cancelled,
        _             => WorkItemVisualStatus.Pending
    };
}
