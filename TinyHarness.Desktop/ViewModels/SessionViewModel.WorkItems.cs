using TinyHarness.Core.Models.Session;

namespace TinyHarness.Desktop.ViewModels;

public sealed partial class SessionViewModel
{
    private bool _isWorkItemsExpanded = true;

    public RelayCommand ToggleWorkItemsCommand { get; private set; } = null!;

    public bool HasWorkItems => WorkItems.Count > 0;

    /// <summary>
    ///     <para>任务清单面板是否处于展开状态；默认展开，切换后保持用户选择。</para>
    ///     <para>Whether the work-items panel is expanded; defaults to expanded and preserves the user's choice.</para>
    /// </summary>
    public bool IsWorkItemsExpanded
    {
        get => _isWorkItemsExpanded;
        set
        {
            if (!SetProperty(ref _isWorkItemsExpanded, value)) return;
            NotifyWorkItemsPresentation();
        }
    }

    public bool HasInProgressWorkItem =>
        WorkItems.Any(item => item.IsInProgress);

    public bool AreAllWorkItemsCompleted
    {
        get
        {
            var hasCompleted = false;
            foreach (var item in WorkItems)
            {
                if (item.IsInProgress || item.IsPending) return false;
                if (item.IsCompleted) hasCompleted = true;
            }

            return hasCompleted;
        }
    }

    public string WorkItemsProgressText
    {
        get
        {
            var completed = 0;
            var active    = 0;
            foreach (var item in WorkItems)
            {
                if (item.IsCancelled) continue;
                active++;
                if (item.IsCompleted) completed++;
            }

            var total = active > 0 ? active : WorkItems.Count;
            return $"{completed}/{total}";
        }
    }

    public string WorkItemsHeaderText
    {
        get
        {
            if (_isWorkItemsExpanded) return "任务清单";
            var current = WorkItems.FirstOrDefault(item => item.IsInProgress);
            if (current is not null) return current.Title;
            return AreAllWorkItemsCompleted ? "任务清单 · 已完成" : "任务清单";
        }
    }

    /// <summary>
    ///     <para>折叠态头部点阵动画是否激活；仅在选中会话、已折叠且存在进行中条目时运行。</para>
    ///     <para>Whether the collapsed header spinner runs; active only when selected, collapsed, and an item is in progress.</para>
    /// </summary>
    public bool IsWorkItemsHeaderSpinnerActive =>
        IsSelected && !_isWorkItemsExpanded && HasInProgressWorkItem;

    public bool ShowWorkItemsHeaderSpinner =>
        !_isWorkItemsExpanded && HasInProgressWorkItem;

    public bool ShowWorkItemsHeaderCompletedIcon =>
        !_isWorkItemsExpanded && !HasInProgressWorkItem && AreAllWorkItemsCompleted;

    public bool ShowWorkItemsHeaderListIcon =>
        _isWorkItemsExpanded || (!HasInProgressWorkItem && !AreAllWorkItemsCompleted);

    private void InitializeWorkItems() =>
        ToggleWorkItemsCommand = new RelayCommand(() => IsWorkItemsExpanded = !IsWorkItemsExpanded);

    /// <summary>
    ///     <para>按稳定 Id 原地差分同步会话工作项，避免列表闪烁与进行中动画重置。</para>
    ///     <para>Synchronizes session work items in place by stable Id to avoid list flicker and animation resets.</para>
    /// </summary>
    internal void SyncWorkItems(IReadOnlyList<SessionWorkItem> items)
    {
        var hostAnimationActive = IsSelected && _isWorkItemsExpanded;
        if (items.Count == 0)
        {
            if (WorkItems.Count == 0) return;
            WorkItems.Clear();
            NotifyWorkItemsPresentation();
            return;
        }

        var byId = new Dictionary<string, WorkItemViewModel>(WorkItems.Count, StringComparer.Ordinal);
        foreach (var existing in WorkItems) byId[existing.Id] = existing;

        var incomingIds = new HashSet<string>(items.Count, StringComparer.Ordinal);
        foreach (var item in items) incomingIds.Add(item.Id);

        for (var i = WorkItems.Count - 1; i >= 0; i--)
        {
            if (!incomingIds.Contains(WorkItems[i].Id)) WorkItems.RemoveAt(i);
        }

        for (var i = 0; i < items.Count; i++)
        {
            var source = items[i];
            var title  = string.IsNullOrWhiteSpace(source.DisplayTitle) ? source.Title : source.DisplayTitle;
            var status = WorkItemViewModel.ParseStatus(source.Status);
            if (byId.TryGetValue(source.Id, out var existing))
            {
                existing.Update(title, status);
                existing.SetHostAnimationActive(hostAnimationActive);
                var currentIndex = WorkItems.IndexOf(existing);
                if (currentIndex >= 0 && currentIndex != i) WorkItems.Move(currentIndex, i);
            }
            else
            {
                WorkItems.Insert(i, new WorkItemViewModel(source.Id, title, status, hostAnimationActive));
            }
        }

        NotifyWorkItemsPresentation();
    }

    private void UpdateWorkItemAnimations()
    {
        var hostAnimationActive = IsSelected && _isWorkItemsExpanded;
        foreach (var item in WorkItems) item.SetHostAnimationActive(hostAnimationActive);
        OnPropertyChanged(nameof(IsWorkItemsHeaderSpinnerActive));
    }

    private void NotifyWorkItemsPresentation()
    {
        UpdateWorkItemAnimations();
        OnPropertyChanged(nameof(HasWorkItems));
        OnPropertyChanged(nameof(HasInProgressWorkItem));
        OnPropertyChanged(nameof(AreAllWorkItemsCompleted));
        OnPropertyChanged(nameof(WorkItemsProgressText));
        OnPropertyChanged(nameof(WorkItemsHeaderText));
        OnPropertyChanged(nameof(ShowWorkItemsHeaderSpinner));
        OnPropertyChanged(nameof(ShowWorkItemsHeaderCompletedIcon));
        OnPropertyChanged(nameof(ShowWorkItemsHeaderListIcon));
    }
}
