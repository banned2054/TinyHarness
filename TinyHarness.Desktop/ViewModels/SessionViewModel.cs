using Avalonia.Threading;
using System.Collections.ObjectModel;
using System.Text;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Session;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.Utils;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>保存一个会话的草稿和显示投影；所有回调绑定该实例，不依赖当前选中页面。</para>
///     <para>Holds one session's draft and display projection; callbacks bind this instance rather than the selected page.</para>
/// </summary>
public sealed partial class SessionViewModel : ObservableObject
{
    private readonly List<(string Run, int Request, string? Id, ToolActivityItemViewModel Row)> _receivingTools = [];
    private bool _toolPreviewOverflowed;

    /// <summary>
    ///     <para>按请求内的首次出现顺序展示调用，名称和标识可以稍后补齐。</para>
    ///     <para>Shows calls in first-seen order within a request, allowing late names and IDs.</para>
    /// </summary>
    private void ShowReceivingTools(string run, DesktopModelRequestState state)
    {
        if (_receivingTools.Count > 0 && _receivingTools[0].Request != state.RequestNumber)
            InterruptReceivingTools();

        if (state.ToolPreview is { Slot: < 0 })
        {
            _toolPreviewOverflowed = true;
            RefreshModelRequestStatus();
            return;
        }
        if (state.ToolPreview is null && _receivingTools.Count > 0) return;
        var (slot, id, name) = state.ToolPreview ?? (0, null, state.ActiveToolName);
        if (slot >= 64 || slot > _receivingTools.Count) return;
        var key = $"{run}:receiving:{state.RequestNumber}:{slot}";
        if (slot < _receivingTools.Count)
        {
            var existing = _receivingTools[slot];
            if (id is not null) _receivingTools[slot] = (run, state.RequestNumber, id, existing.Row);
            if (name is not null && name != existing.Row.Name)
                existing.Row.SettleCore(new ToolActivity(-1, key, name, null, ToolActivityStatus.NotStarted,
                                                         null, null, DateTimeOffset.Now));
            return;
        }

        var group = EnsureProcessGroup(run, -1, 0);
        group.MarkRunning();
        var activity = new ToolActivity(-1, key, name ?? "工具调用", null, ToolActivityStatus.NotStarted,
                                        null, null, DateTimeOffset.Now);
        var row = new ToolActivityItemViewModel(activity);
        row.SetReceivingArguments(true);
        row.MarkInProcessGroup();
        _receivingTools.Add((run, state.RequestNumber, id, row));
        group.Items.Add(row);
    }

    /// <summary>
    ///     <para>优先匹配调用标识，仅在缺少标识时按名称匹配。</para>
    ///     <para>Matches call IDs first and falls back to names only for unidentified calls.</para>
    /// </summary>
    private ToolActivityItemViewModel? TakeReceivingTool(string run, string? id, string? name)
    {
        var index = _receivingTools.FindIndex(entry => entry.Run == run && id is not null && entry.Id == id);
        if (index < 0)
            index = _receivingTools.FindIndex(entry => entry.Run == run && entry.Id is null &&
                                                       (entry.Row.Name == name || entry.Row.Name == "工具调用"));
        if (index < 0) return null;
        var row = _receivingTools[index].Row;
        _receivingTools.RemoveAt(index);
        return row;
    }

    /// <summary>
    ///     <para>保留未进入执行阶段的中断记录。</para>
    ///     <para>Retains interrupted calls that never reached execution.</para>
    /// </summary>
    private void InterruptReceivingTools()
    {
        foreach (var entry in _receivingTools) entry.Row.SetReceivingArguments(false, interrupted: true);
        _receivingTools.Clear();
        _toolPreviewOverflowed = false;
    }

    /// <summary>
    ///     <para>会话提示里最多并列的外部 MCP 诊断行数；超出部分只注明数量。</para>
    ///     <para>
    ///         The maximum number of external MCP diagnostic lines listed side by side in the session notice; the rest
    ///         are only counted.
    ///     </para>
    /// </summary>
    private const int MaximumMcpDiagnosticLines = 5;

    /// <summary>
    ///     <para>
    ///         整轮复制文本的 UTF-8 字节预算；超限明确报错并保留原剪贴板，与历史页投影预算一致。
    ///     </para>
    ///     <para>
    ///         The UTF-8 byte budget for turn copy text; overflow errors explicitly and keeps the original clipboard,
    ///         matching the history-page projection budget.
    ///     </para>
    /// </summary>
    private const int MaxTurnCopyBytes = SessionHistoryReader.MaxPageBytes;

    /// <summary>
    ///     <para>待确认用户气泡在首发阶段的提示；正式历史替换占位后随之消失。</para>
    ///     <para>The hint on an unconfirmed first-send bubble; it disappears once recorded history replaces the placeholder.</para>
    /// </summary>
    private const string SendingHint = "正在发送…";

    /// <summary>
    ///     <para>时间线尾部等待提示的固定文字；待确认气泡仍显示“正在发送…”时不重复出现。</para>
    ///     <para>The fixed text of the timeline-tail waiting hint; it stays hidden while an unconfirmed bubble already reads "sending".</para>
    /// </summary>
    private const string WaitingHint = "正在等待响应…";

    /// <summary>
    ///     <para>运行中补充的待确认气泡提示；补充生效并落盘后由真实历史替换。</para>
    ///     <para>The hint on a queued amendment bubble; the recorded history replaces it once the amendment applies.</para>
    /// </summary>
    private const string AmendmentQueuedHint = "补充已排队，等待生效";

    private readonly Func<Action, ValueTask>                       _dispatch;
    private readonly DesktopSessionFactory                         _factory;
    private readonly HashSet<string>                               _historyIds = new(StringComparer.Ordinal);
    private readonly DesktopSessionManager                         _manager;
    private readonly Dictionary<string, ProcessGroupItemViewModel> _processGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string>                    _runLabels     = new(StringComparer.Ordinal);
    // 单个活动 Run 的用户消息锚点：单会话同一时刻至多一个活动 Run，在过程组落盘或运行结束时释放。
    private (string RunId, long Sequence, int RecordIndex)?        _activeRunAnchor;
    private readonly StreamingEventBatcher                         _streamingEvents;
    private readonly Dictionary<string, ToolActivityItemViewModel> _tools = new(StringComparer.Ordinal);
    // 运行中占位按 Run 与模型 CallId 登记；正式历史到达后迁移到 _tools 的正式键。
    // Running placeholders are keyed by run and model call id; they migrate to the formal _tools key once history arrives.
    private readonly Dictionary<string, ToolActivityItemViewModel> _runningTools = new(StringComparer.Ordinal);
    internal int RunningToolCountForTests => _runningTools.Count;
    // 待确认的用户消息占位按发送顺序排列；各自被对应的实时用户历史原地替换，失败或运行结束时移除。
    // Unconfirmed user placeholders in send order; each is replaced in place by its live user history and removed on failure or run end.
    private readonly List<MessageItemViewModel>                   _pendingUserMessages = [];
    // 首发的待确认占位：仍在时间线时气泡自身提示“正在发送…”，尾部等待提示隐藏，被替换或移除后改为“正在等待响应…”。
    // The first-send placeholder: while it is still in the timeline the bubble itself reads "sending" and the tail hint is hidden, then "waiting for a response".
    private          MessageItemViewModel?                       _pendingSendPlaceholder;
    private readonly List<string>                                  _mcpDiagnostics = new();
    private          string?                                       _activeRunId;
    private          bool                                          _awaitingResponse;
    private          DesktopApproval?                              _approval;
    private          bool                                          _archiveMutationPending;
    private          bool                                          _deleteMutationPending;
    private          string?                                       _cancellationError;
    private          bool                                          _changing;
    private          Task?                                         _completion;
    internal ComposerImageDraft ImageDraft { get; } = new();
    private          long                                          _draftRevision;
    private          bool                                          _historyBatchOpen;
    private readonly List<ProcessGroupItemViewModel>               _historyTouchedGroups = [];
    private          bool                                          _timelineNeedsSort;
    private          long                                          _historySequenceCursor = -1;
    private          int                                           _historyRecordIndex;
    private          bool                                          _titleFromFallback;
    private          (long Sequence, int RecordIndex)?             _titleSourcePosition;
    private          ModelReasoningEffort?                         _effort;
    private          bool                                          _established;
    private          bool                                          _hasUnreadCompletion;
    private          SessionModelIdentity?                         _historicalIdentity;
    private          SessionHistoryCatalog?                        _catalog;
    private          Task?                                         _metadataConfigTask;
    private          int                                           _historyGeneration;
    private          CancellationTokenSource?                      _viewportCancellation;
    private          Task?                                         _historyLoad;
    private          Task?                                         _metadataLoad;
    private          bool                                          _historyLoaded;
    private          bool                                          _isArchived;
    private          bool                                          _isPinned;
    private          ModelChoice?                                  _model;
    private          string                                        _notice = string.Empty;
    private          bool                                          _opening;
    private          CancellationTokenSource?                      _openingCancellation;
    private          bool                                          _permissionExplicit;
    private          string                                        _permissionMigrationError = string.Empty;
    private          bool                                          _permissionMigrationPending;
    private          string                                        _permissionMigrationSummary = string.Empty;
    private          PermissionSettings                            _permissionSettings         = new();
    private          string?                                       _runError;
    private          bool                                          _running;
    private          DesktopSession?                               _runtime;
    private          SessionModelSelection?                        _savedSelection;
    private          bool                                          _selected;
    private          string                                        _status = string.Empty;
    private          string?                                       _storedPermissionLabel;
    private          MessageItemViewModel?                         _stream;
    private          PendingDraftRestore?                          _pendingDraftRestore;
    private          string                                        _title;
    private          string                                        _workspaceRoot;

    public SessionViewModel(
        DesktopSessionManager    manager,         DesktopSessionFactory factory,               string  workspaceRoot,
        string?                  id       = null, string?               storeDirectory = null, string? title = null,
        Func<Action, ValueTask>? dispatch = null)
        : this(manager, factory, workspaceRoot, id, storeDirectory, title, dispatch, null, null)
    {
    }

    public SessionViewModel(
        DesktopSessionManager manager,   DesktopSessionFactory factory, string workspaceRoot,
        string?               id,        string? storeDirectory, string? title, Func<Action, ValueTask>? dispatch,
        string?               projectId, DateTimeOffset? lastActivityUtc)
        : this(manager, factory, workspaceRoot, id, storeDirectory, title, dispatch, projectId, lastActivityUtc,
               projectId is null
                   ? SessionProjectAssignmentState.PendingInitialization
                   : SessionProjectAssignmentState.Project)
    {
    }

    public SessionViewModel(
        DesktopSessionManager         manager, DesktopSessionFactory factory, string workspaceRoot,
        string?                       id, string? storeDirectory, string? title, Func<Action, ValueTask>? dispatch,
        string?                       projectId, DateTimeOffset? lastActivityUtc,
        SessionProjectAssignmentState projectAssignmentState)
    {
        _manager = manager;
        _factory = factory;
        _dispatch = dispatch ?? (async action =>
            await Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Background));
        _streamingEvents = new StreamingEventBatcher(updates => _dispatch(() =>
        {
            foreach (var update in updates) ApplyEvent(update);
        }));
        _workspaceRoot         = workspaceRoot;
        Id                     = id;
        StoreDirectory         = storeDirectory;
        ProjectId              = projectId;
        ProjectAssignmentState = projectAssignmentState;
        LastActivityUtc        = lastActivityUtc ?? DateTimeOffset.UtcNow;
        // 旧索引可能保留 CRLF 中的回车，侧栏在加载历史之前就会显示缓存标题。
        var cachedTitle = SessionTitlePreview.FirstLine(title ?? string.Empty, int.MaxValue);
        _title = cachedTitle.Length == 0 ? "新对话" : cachedTitle;
        SendCommand            = new AsyncCommand(SendAsync, ShowError) { Enabled = () => !_factory.AdmissionsClosed && ImageDraft.CanSend };
        ImageDraft.Changed += OnImageDraftChanged;
        ViewportChangedCommand = new RelayCommand<TimelineViewport?>(viewport =>
        {
            if (viewport is not null) UpdateViewport(viewport);
        });
        CancelCommand          = new RelayCommand(CancelRun);
        PauseCommand = new RelayCommand(() =>
        {
            if (_runtime?.Host.RequestPause() == true)
            {
                _pauseRequestedForActiveRun = true;
                ClearModelRequestProgress();
                Status = "已请求暂停";
            }
        });
        ResumeCommand = new RelayCommand(() =>
        {
            _pauseRequestedForActiveRun = false;
            _runtime?.Host.ResumeRun();
        });
        AllowOnceCommand =
            new RelayCommand<string>(id => Respond(id, ApprovalResolution.Granted(GrantScope.SingleOperation)),
                                     id => IsAllowedScope(id, GrantScope.SingleOperation));
        AllowAndSaveExactRuleCommand =
            new RelayCommand<string>(id => Respond(id, ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact)),
                                     id => IsCurrentApproval(id) && CanSavePersistentRule);
        AllowAndSavePrefixRuleCommand =
            new RelayCommand<string>(id => Respond(id, ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Prefix)),
                                     id => IsCurrentApproval(id) && CanSavePersistentRule);
        AllowTurnCommand = new RelayCommand<string>(id => Respond(id, ApprovalResolution.Granted(GrantScope.Turn)),
                                                    id => IsAllowedScope(id, GrantScope.Turn));
        AllowSessionCommand = new RelayCommand<string>(
                                                       id => Respond(id, ApprovalResolution
                                                                        .Granted(GrantScope.Session)),
                                                       id => IsAllowedScope(id, GrantScope.Session));
        DenyCommand = new RelayCommand<string>(id => Respond(id, ApprovalResolution.Denied("Denied by the user.")),
                                               IsCurrentApproval);
        ConfirmPermissionMigrationCommand = new AsyncCommand(ConfirmPermissionMigrationAsync,
                                                             exception => PermissionMigrationError =
                                                                 _factory.Redact(exception.Message));
        AcknowledgeInspectionCommand = new AsyncCommand(async () =>
        {
            if (_runtime is null || IsRunning) return;
            await _runtime.Host.AcknowledgeInspectionAsync(CancellationToken.None);
            UpdateNotices();
        }, ShowError);
        InitializeComposer();
        InitializeWorkspaceRepair();
        InitializeWorkItems();
    }

    internal long TraceSession { get; private set; }
    internal long TraceSelection { get; private set; }
    internal long TraceSelectionStart { get; private set; }
    internal bool TraceFirstPageReady { get; private set; }

    public string? Id { get; private set; }

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value)) return;
            if (value)
            {
                if (HistoryTrace.Enabled)
                {
                    if (TraceSession == 0) TraceSession = HistoryTrace.NewSession();
                    TraceSelection++;
                    TraceSelectionStart = HistoryTrace.Start();
                    TraceFirstPageReady = _historyLoaded;
                    HistoryTrace.Record(new TraceEvent(TraceKind.Selection, TraceSelectionStart, TraceSession, TraceSelection,
                                                       Count: _historyLoaded ? 1 : 0,
                                                       Gc0: GC.CollectionCount(0), Gc1: GC.CollectionCount(1),
                                                       Gc2: GC.CollectionCount(2), ProcessAllocatedBytes: GC.GetTotalAllocatedBytes(false),
                                                       HeapBytes: GC.GetTotalMemory(false)));
                }
                HasUnreadCompletion = false;
                LeaveResidentHistory();
                // 详情同步完成可能淘汰同组条目或整个过程组。
                var snapshot = Items.ToArray();
                foreach (var message in snapshot.OfType<MessageItemViewModel>())
                    if (message.ProcessReasoningExpanded && Items.Contains(message)) message.RetryReasoning();
                foreach (var group in snapshot.OfType<ProcessGroupItemViewModel>())
                {
                    if (!Items.Contains(group)) continue;
                    foreach (var item in group.Items.ToArray())
                    {
                        if (item is not (ToolActivityItemViewModel { IsExpanded: true } or
                                         MessageItemViewModel { ProcessReasoningExpanded: true })) continue;
                        if (!Items.Contains(group)) break;
                        if (!group.Items.Contains(item)) continue;
                        if (item is ToolActivityItemViewModel tool) tool.RetryArguments();
                        if (item is MessageItemViewModel message) message.RetryReasoning();
                    }
                }
                OnModelRequestSelectionChanged(true);
                UpdateWorkItemAnimations();
            }
            else
            {
                OnModelRequestSelectionChanged(false);
                UpdateWorkItemAnimations();
                CancelViewportLoads();
                JoinResidentHistory();
            }
        }
    }

    /// <summary>
    ///     <para>该会话是否有用户尚未查看的后台运行结果。</para>
    ///     <para>Whether this session has a background run result the user has not viewed.</para>
    /// </summary>
    public bool HasUnreadCompletion
    {
        get => _hasUnreadCompletion;
        private set => SetProperty(ref _hasUnreadCompletion, value);
    }

    public string?                       StoreDirectory         { get; private set; }
    public string?                       ProjectId              { get; private set; }
    public SessionProjectAssignmentState ProjectAssignmentState { get; private set; }

    public DateTimeOffset LastActivityUtc { get; private set; }

    /// <summary>
    ///     <para>该正式会话是否在侧栏中置顶。</para>
    ///     <para>Whether this established session is pinned in the sidebar.</para>
    /// </summary>
    public bool IsPinned
    {
        get => _isPinned;
        private set
        {
            if (!SetProperty(ref _isPinned, value)) return;
            OnPropertyChanged(nameof(PinActionName));
        }
    }

    /// <summary>
    ///     <para>该正式会话是否已归档。</para>
    ///     <para>Whether this established session is archived.</para>
    /// </summary>
    public bool IsArchived
    {
        get => _isArchived;
        private set
        {
            if (!SetProperty(ref _isArchived, value)) return;
            OnPropertyChanged(nameof(CanReorder));
            OnPropertyChanged(nameof(ArchiveActionName));
            OnPropertyChanged(nameof(CanDeleteArchived));
        }
    }

    /// <summary>
    ///     <para>该会话是否已建立且可由侧栏置顶。</para>
    ///     <para>Whether this session is established and can be pinned from the sidebar.</para>
    /// </summary>
    public bool CanPin => Id is not null && StoreDirectory is not null && !_deleteMutationPending;

    /// <summary>
    ///     <para>空闲且未归档的正式会话可在所属侧栏分类中手动排序。</para>
    ///     <para>An idle, unarchived session can be manually reordered within its sidebar category.</para>
    /// </summary>
    public bool CanReorder => CanPin && !IsRunning && !IsArchived;

    public bool CanArchive => CanPin && !IsRunning && !_archiveMutationPending && !_deleteMutationPending;

    public bool CanDeleteArchived => CanPin && IsArchived && !IsRunning && !_opening && !_changing &&
                                     !_archiveMutationPending && !_deleteMutationPending;

    public bool IsActionsMenuOpen
    {
        get => _isActionsMenuOpen;
        set => SetProperty(ref _isActionsMenuOpen, value);
    }

    private bool _isActionsMenuOpen;

    public double ActionsMenuHorizontalOffset { get; set; }
    public double ActionsMenuVerticalOffset   { get; set; }

    /// <summary>
    ///     <para>会话置顶按钮当前执行的操作名称。</para>
    ///     <para>The current action name for the session pin button.</para>
    /// </summary>
    public string PinActionName => IsPinned ? "取消置顶会话" : "置顶会话";

    public string ArchiveActionName => IsArchived ? "取消归档会话" : "归档会话";

    /// <summary>
    ///     <para>用户是否在页面未发送前做过显式预选（项目／目录、模型或权限）；自动解析与默认刷新不算。</para>
    ///     <para>
    ///         Whether the user made an explicit preselection (project/directory, model or permission) before sending;
    ///         automatic resolution and default refresh never count.
    ///     </para>
    /// </summary>
    public bool HasUserPreselection { get; private set; }

    /// <summary>
    ///     <para>页面目标选择的当前代际；目标意图登记时递增。</para>
    ///     <para>The page's target-intent revision, advanced whenever a target intent is registered.</para>
    /// </summary>
    internal int TargetIntentRevision { get; private set; }

    /// <summary>
    ///     <para>当前显式目标解析是否在途；自动绑定不得抢占。</para>
    ///     <para>Whether an explicit target resolution is pending; automatic binding must not outrank it.</para>
    /// </summary>
    internal bool TargetIntentPending { get; private set; }

    public ObservableCollection<ConversationItemViewModel> Items { get; } = new ConversationCollection();
    public ObservableCollection<WorkItemViewModel>         WorkItems { get; } = [];
    public Task                                            Completion => _completion ?? Task.CompletedTask;
    public IReadOnlyList<ModelChoice>                      ModelOptions { get; init; } = [];
    public AsyncCommand                                    SendCommand { get; }
    public RelayCommand                                    CancelCommand { get; }
    public RelayCommand                                    PauseCommand { get; }
    public RelayCommand                                    ResumeCommand { get; }
    public RelayCommand<string>                            AllowOnceCommand { get; }
    public RelayCommand<string>                            AllowAndSaveExactRuleCommand { get; }
    public RelayCommand<string>                            AllowAndSavePrefixRuleCommand { get; }
    public RelayCommand<string>                            AllowTurnCommand { get; }
    public RelayCommand<string>                            AllowSessionCommand { get; }
    public RelayCommand<string>                            DenyCommand { get; }
    public AsyncCommand                                    AcknowledgeInspectionCommand { get; }
    public AsyncCommand                                    ConfirmPermissionMigrationCommand { get; }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public string Notice
    {
        get => _notice;
        private set
        {
            if (SetProperty(ref _notice, value)) OnPropertyChanged(nameof(HasNotice));
        }
    }

    public bool HasNotice => Notice.Length > 0;

    public string WorkspaceRoot
    {
        get => _workspaceRoot;
        set
        {
            if (string.Equals(_workspaceRoot, value, StringComparison.Ordinal)) return;
            if (!CanChooseWorkspace) throw new InvalidOperationException("会话根目录已固定，请新建对话选择其他目录。");
            CaptureTargetIntent();
            TargetIntentPending = false;
            HasUserPreselection = true;
            if (SetProperty(ref _workspaceRoot, value))
            {
                ProjectId              = null;
                ProjectAssignmentState = SessionProjectAssignmentState.NoProject;
                StoreDirectory         = null;
                OnPropertyChanged(nameof(ProjectId));
                RefreshProjectMenuSelection();
                OnPropertyChanged(nameof(HasSelectedProject));
                OnPropertyChanged(nameof(IsNoProjectSelection));
                OnPropertyChanged(nameof(ProjectAssignmentState));
                OnPropertyChanged(nameof(WorkspaceLabel));
                OnPropertyChanged(nameof(WorkspaceTargetLabel));
                _ = RefreshDefaultModelAsync();
            }
        }
    }

    public ModelChoice? SelectedModel
    {
        get => _model;
        set
        {
            if (Equals(_model, value)) return;
            if (Id is not null || !CanChangeModel) throw new InvalidOperationException("已建立会话请通过异步选择入口切换模型。");
            if (SetProperty(ref _model, value))
            {
                _effort = value?.DefaultEffort;
                NotifyModelSelection();
            }
        }
    }

    public string Draft
    {
        get => ImageDraft.CopyText(0, ImageDraft.Text.Length);
        set
        {
            if (ImageDraft.HasImages || ImageDraft.Text != value) ImageDraft.Reset(value);
        }
    }

    internal bool HasDraft => ImageDraft.Text.Length != 0 || ImageDraft.HasImages || ImageDraft.HasPendingPaste;

    public string ImageSendHint
    {
        get
        {
            if (ImageDraft.HasPendingPaste) return "正在读取剪贴板";
            if (!ImageDraft.HasImages) return string.Empty;
            if (IsRunning && _runtime is { } active)
            {
                var availability = active.Host.GetImageInputAvailability(isAmendment: true);
                return availability.IsAvailable
                    ? DescribeImageInput(false, availability)
                    : _factory.Redact(availability.Message);
            }

            var supportsImages = Id is not null
                ? (_imageConfig is { } config ? ResolveSavedImageSupport(config) : null) ?? _runtime?.Host.SupportsImageInput
                : (SelectedModel ?? _defaultModel) is { } model
                    ? (_imageConfig is { } user
                        ? ModelCatalogLookup.FindByName(user.Profiles, model.ProfileName, model.ModelId)?.Model.SupportsImageInput
                        : null) ?? model.SupportsImageInput
                    : null;
            return DescribeImageInput(supportsImages, ChatSessionHost.DescribeImageAssistance(_imageConfig));
        }
    }

    private void OnImageDraftChanged(bool contentChanged)
    {
        if (contentChanged)
        {
            _draftRevision++;
            OnPropertyChanged(nameof(Draft));
        }
        SendCommand.RefreshCanExecute();
        OnPropertyChanged(nameof(ImageSendHint));
    }

    internal bool HasPendingDraftRestore => _pendingDraftRestore is not null;

    /// <summary>
    ///     <para>测试辅助：登记一条待确认的首发用户占位与回填快照，不经过真实宿主发送。</para>
    ///     <para>Test helper: registers an unconfirmed first-send placeholder and restore snapshot without opening a host.</para>
    /// </summary>
    internal void BeginPendingSendForTests(string text, UserImageInput? imageInput)
    {
        var snapshot = ImageDraft.CaptureSnapshot();
        var placeholder = MessageItemViewModel.CreatePendingUser(text, imageInput, ImageDraft, ShowError, SendingHint);
        _pendingUserMessages.Add(placeholder);
        _pendingSendPlaceholder = placeholder;
        _pendingDraftRestore    = new PendingDraftRestore(placeholder, snapshot, _draftRevision);
        Items.Add(placeholder);
    }

    /// <summary>
    ///     <para>待确认用户消息已由实时历史落盘确认时丢弃回填快照，避免后续模型失败误回填已发送内容。</para>
    ///     <para>Discards the restore snapshot once live history confirms the user message, preventing later model failures from refilling sent content.</para>
    /// </summary>
    private void ConfirmPendingDraft(MessageItemViewModel pending)
    {
        if (_pendingDraftRestore is { } restore && ReferenceEquals(restore.Placeholder, pending))
            _pendingDraftRestore = null;
    }

    /// <summary>
    ///     <para>待确认占位因失败或取消被移除且草稿仍处于发送清空态时，无损回填原草稿快照。</para>
    ///     <para>Losslessly restores the original draft snapshot when an unconfirmed placeholder is discarded on failure or cancellation and the composer is still unedited.</para>
    /// </summary>
    private void RestorePendingDraft(MessageItemViewModel pending)
    {
        if (_pendingDraftRestore is not { } restore || !ReferenceEquals(restore.Placeholder, pending)) return;
        _pendingDraftRestore = null;
        RestoreDraftSnapshotIfUnedited(restore.Snapshot, restore.ClearedRevision);
    }

    /// <summary>
    ///     <para>仅当发送清空后用户尚未输入、粘贴或添加图片时回填快照，绝不覆盖新输入。</para>
    ///     <para>Restores the snapshot only while the composer remains untouched and empty after sending, never overwriting new user input.</para>
    /// </summary>
    private void RestoreDraftSnapshotIfUnedited(ComposerImageDraft.Snapshot snapshot, long clearedRevision)
    {
        if (_draftRevision == clearedRevision && !HasDraft) ImageDraft.RestoreSnapshot(snapshot);
    }

    private sealed record PendingDraftRestore(
        MessageItemViewModel Placeholder, ComposerImageDraft.Snapshot Snapshot, long ClearedRevision);

    internal bool BusyForMaintenance => IsRunning || _opening || _changing || _deleteMutationPending || _archiveMutationPending;
    public bool CanConfigure       => _runtime is null && !_opening && !_changing && !_deleteMutationPending;
    public bool CanChooseWorkspace => Id is null       && CanConfigure;

    /// <summary>
    ///     <para>当前是否持有已打开的会话运行时。</para>
    ///     <para>Whether this view model currently owns an open session runtime.</para>
    /// </summary>
    internal bool HasOpenRuntime => _runtime is not null;

    public bool IsRunning
    {
        get => _running;
        private set
        {
            if (!SetProperty(ref _running, value)) return;
            OnPropertyChanged(nameof(CanReorder));
            OnPropertyChanged(nameof(CanChangeModel));
            OnPropertyChanged(nameof(CanConfirmPermissionMigration));
            OnPropertyChanged(nameof(ComposerSendHint));
            OnPropertyChanged(nameof(ImageSendHint));
            NotifyWorkspaceRepairState();
            OnPropertyChanged(nameof(CanArchive));
            OnPropertyChanged(nameof(CanDeleteArchived));
            OpenWorkspaceRepairCommand.RaiseCanExecuteChanged();
        }
    }

    public string ComposerSendHint => IsRunning ? "Enter 发送补充 · Shift+Enter 换行" : "Enter 发送 · Shift+Enter 换行";

    /// <summary>
    ///     <para>
    ///         发送后尚无任何有效响应：从本地校验通过起，到首个可见流式正文／思考、真实工具调用活动（非摘要
    ///         请求）、工具启动、审批等待或运行结束为止，时间线尾部显示等待提示；纯协议响应、隐藏思考和上下
    ///         文压缩摘要不提前结束该等待提示。它只表达等待态，不代表消息已保存。
    ///     </para>
    ///     <para>
    ///         No effective response yet after sending: from passing local validation until the first visible streamed
    ///         text/reasoning, non-summary tool-call activity, tool start, approval wait or run end, the timeline tail
    ///         shows a waiting hint; pure protocol framing, hidden reasoning and compaction summaries do not end it
    ///         early. It only expresses the wait and never implies the message was saved.
    ///     </para>
    /// </summary>
    public bool IsAwaitingResponse
    {
        get => _awaitingResponse;
        private set
        {
            if (!SetProperty(ref _awaitingResponse, value)) return;
            OnPropertyChanged(nameof(ShowWaitingText));
        }
    }

    /// <summary>
    ///     <para>
    ///         是否显示时间线尾部的等待提示：等待态且待确认气泡不再自行显示“正在发送…”时才显示，
    ///         避免同一提示在界面上紧邻出现两行。
    ///     </para>
    ///     <para>
    ///         Whether the timeline-tail waiting hint shows: only while awaiting and once no unconfirmed bubble already
    ///         reads "sending", so the same wording never stacks twice on screen.
    ///     </para>
    /// </summary>
    public bool ShowWaitingText => IsAwaitingResponse && _pendingSendPlaceholder is null;

    /// <summary>
    ///     <para>等待提示文字：待确认气泡仍显示“正在发送…”时尾部提示隐藏，因此这里固定为“正在等待响应…”。</para>
    ///     <para>The waiting hint text: the unconfirmed bubble already reads "sending", so the tail hint is hidden then and this is always "waiting for a response".</para>
    /// </summary>
    public string WaitingText => WaitingHint;

    public bool InspectionPending => _runtime?.Host.InspectionPending == true;

    public bool PermissionMigrationPending => _runtime?.Host.Session.PermissionMigrationPending == true ||
                                              (_runtime is null && _permissionMigrationPending);

    public string PermissionMigrationError
    {
        get => _permissionMigrationError;
        private set => SetProperty(ref _permissionMigrationError, value);
    }

    public string PermissionMigrationSummary
    {
        get => _permissionMigrationSummary;
        private set => SetProperty(ref _permissionMigrationSummary, value);
    }

    public bool HasApproval => _approval is not null;

    public bool CanSavePersistentRule => _approval is { CanSavePersistentRule: true };

    /// <summary>
    ///     <para>本次审批是否为持久规则变更：批准即提交持久变更，不再显示「仅批准本次」。</para>
    ///     <para>Whether this approval is a persistent rule change: approving commits a durable change, so the per-call label is not shown.</para>
    /// </summary>
    public bool IsRuleChangePrompt => _approval is { IsRuleChange: true };

    public bool IsNotRuleChange => !IsRuleChangePrompt;

    /// <summary>
    ///     <para>本次审批是一次外部 MCP 调用：卡片使用独立标题，不把它显示成普通的本机工具审批。</para>
    ///     <para>
    ///         This approval is an external MCP call: the card uses its own title instead of presenting it as an
    ///         ordinary local tool approval.
    ///     </para>
    /// </summary>
    public bool IsExternalCallPrompt => _approval is { IsExternalCall: true };

    /// <summary>
    ///     <para>审批卡标题：规则变更与外部 MCP 调用各用独立标题，不把持久变更或外部调用显示成普通工具审批。</para>
    ///     <para>
    ///         The approval card header: rule changes and external MCP calls each use a distinct title rather than a
    ///         generic tool-approval label.
    ///     </para>
    /// </summary>
    public string ApprovalHeader => _approval switch
    {
        { IsRuleChange: true } => "确认持久命令规则变更",
        { IsImageObservation: true, IsExternalCall: true } => "确认向外部 MCP 工具发送图片",
        { IsImageObservation: true } => "确认向视觉模型发送图片",
        { IsExternalCall: true } => "确认外部 MCP 调用",
        { ToolName: McpStdioLaunchApprovalRequest.Capability } => "确认启动本地 MCP 服务",
        _ => "工具请求审批"
    };

    public bool CanAllowTurn => _approval is { Level: not PermissionLevel.Level3 } approval &&
                                approval.AllowedScopes.Contains(GrantScope.Turn);

    public bool CanAllowSession => _approval is { Level: not PermissionLevel.Level3 } approval &&
                                   approval.AllowedScopes.Contains(GrantScope.Session);

    public string? ApprovalId => _approval?.Id;
    public bool IsImageObservationApproval => _approval is { IsImageObservation: true };
    public IReadOnlyList<DesktopImageApprovalPreview> ApprovalImages => _approval?.ImagePreviews ?? [];

    // 审批卡文本：Level 是展示/审计分类（D2），如实呈现执行等级；不构成授权来源。
    // 展示事实行（隔离声明、文件与网络权限、有效期、活动授权摘要）与 CLI 审批器同源一致。
    public string ApprovalText => _approval switch
    {
        { IsImageObservation: true, IsExternalCall: true } external =>
            $"{external.Summary}\n仅批准本次调用。工具可能产生外部副作用和费用。\n\n外发文字（question）\n{external.Arguments}",
        { IsImageObservation: true } image =>
            $"{image.ToolName}发送至\n{image.Summary}\n\n外发文字\n{image.Arguments}",
        { } approval =>
            $"{approval.ReviewerNote}\n[{approval.Level}] {ApprovalBackendIdentity(approval)}\n{approval.ToolName}\n{approval.Summary}\n{approval.Arguments}\n{string.Join('\n', approval.TargetPaths)}\n{approval.ExecutionPolicy}" +
            (approval.DisplayNotes is { } notes && notes.Count > 0 ? "\n" + string.Join('\n', notes) : string.Empty),
        _ => string.Empty
    };

    /// <summary>
    ///     <para>
    ///         审批卡正文的类型行：持久规则变更不是命令执行，外部 MCP 调用也不是本机执行，两者如实标注各自的类型，
    ///         不套用宿主进程执行后端措辞。
    ///     </para>
    ///     <para>
    ///         The type line of the approval card: a persistent rule change is not a command execution and an external
    ///         MCP call is not local execution either, so each is labeled with its own type instead of host-process
    ///         execution wording.
    ///     </para>
    /// </summary>
    private static string ApprovalBackendIdentity(DesktopApproval approval) =>
        approval.IsRuleChange
            ? "类型：持久命令规则变更（批准即写入规则，不是一次命令授权）"
            : approval.IsExternalCall
                ? "类型：外部 MCP 调用（请求发往外部 server，不在本机执行；仅单次，没有可保存的规则）"
                : approval.ToolName == McpStdioLaunchApprovalRequest.Capability
                    ? "类型：本次运行启动本地 MCP 服务，后续工具调用需单独审批"
                    : BackendIdentity(approval.Level);

    /// <summary>
    ///     <para>更新会话侧栏置顶状态；未建立会话不参与置顶。</para>
    ///     <para>Updates sidebar pin state; an unestablished draft cannot be pinned.</para>
    /// </summary>
    internal void SetPinned(bool isPinned)
    {
        IsPinned = isPinned && CanPin;
    }

    /// <summary>
    ///     <para>更新侧栏归档投影；归档状态由会话存储的独立元数据保存。</para>
    ///     <para>Updates the sidebar archive projection; archive state is stored as separate session-store metadata.</para>
    /// </summary>
    internal void SetArchived(bool isArchived) => IsArchived = isArchived && CanPin;

    /// <summary>
    ///     <para>为侧栏归档操作保留会话状态，使其不能与运行启动交错。</para>
    ///     <para>Reserves the session state for a sidebar archive operation so it cannot race with run startup.</para>
    /// </summary>
    internal bool TryBeginArchiveMutation()
    {
        if (!CanArchive) return false;
        _archiveMutationPending = true;
        OnPropertyChanged(nameof(CanArchive));
        OnPropertyChanged(nameof(CanDeleteArchived));
        return true;
    }

    /// <summary>
    ///     <para>释放侧栏归档操作保留的会话状态。</para>
    ///     <para>Releases the session-state reservation held by a sidebar archive operation.</para>
    /// </summary>
    internal void EndArchiveMutation()
    {
        if (!_archiveMutationPending) return;
        _archiveMutationPending = false;
        OnPropertyChanged(nameof(CanArchive));
        OnPropertyChanged(nameof(CanDeleteArchived));
    }

    /// <summary>
    ///     <para>在无运行、打开、切换或归档写入时同步占用会话，阻止删除期间启动新的 runtime 操作。</para>
    ///     <para>Synchronously reserves an idle session so no runtime operation can start during deletion.</para>
    /// </summary>
    internal bool TryBeginDeleteMutation()
    {
        if (!CanDeleteArchived) return false;
        _deleteMutationPending = true;
        IsActionsMenuOpen = false;
        OnPropertyChanged(nameof(CanPin));
        OnPropertyChanged(nameof(CanArchive));
        OnPropertyChanged(nameof(CanDeleteArchived));
        OnPropertyChanged(nameof(CanConfigure));
        OnPropertyChanged(nameof(CanChangeModel));
        return true;
    }

    /// <summary>
    ///     <para>释放删除期间占用的会话状态。</para>
    ///     <para>Releases the session reservation held during deletion.</para>
    /// </summary>
    internal void EndDeleteMutation()
    {
        if (!_deleteMutationPending) return;
        _deleteMutationPending = false;
        OnPropertyChanged(nameof(CanPin));
        OnPropertyChanged(nameof(CanArchive));
        OnPropertyChanged(nameof(CanDeleteArchived));
        OnPropertyChanged(nameof(CanConfigure));
        OnPropertyChanged(nameof(CanChangeModel));
    }

    /// <summary>
    ///     <para>释放此会话的本地 runtime 与 writer；无论释放是否报告错误，都不保留已移出 manager 的对象引用。</para>
    ///     <para>Releases this session's local runtime and writer without retaining a manager-removed runtime reference.</para>
    /// </summary>
    internal async Task ReleaseRuntimeForDeletionAsync()
    {
        CancelViewportLoads();
        ClearModelRequestProgress();
        if (_runtime is not { } runtime) return;
        try
        {
            await _manager.RemoveAsync(runtime.Id);
        }
        finally
        {
            if (ReferenceEquals(_runtime, runtime)) _runtime = null;
            OnPropertyChanged(nameof(CanConfigure));
            OnPropertyChanged(nameof(CanChangeModel));
            NotifyWorkspaceRepairState();
            OnPropertyChanged(nameof(InspectionPending));
            OnPropertyChanged(nameof(PermissionMigrationPending));
            NotifyModelSelection();
        }
    }

    /// <summary>
    ///     <para>首次取得真实 SessionId 与宿主（首发进入发送流程）时触发一次；主窗口据此把页面登记为正式会话行。</para>
    ///     <para>
    ///         Fires once when the page first gains a real SessionId and host (the first send enters its flow); the main
    ///         window registers the formal row here.
    ///     </para>
    /// </summary>
    public event Action<SessionViewModel>? Established;

    /// <summary>
    ///     <para>首发在取得真实 SessionId 前失败时触发；页面保持草稿并保留文字与预选，主窗口决定是否回收或保留恢复入口。</para>
    ///     <para>
    ///         Fires when the first send fails before a real SessionId exists; the page stays a draft with its text and
    ///         preselections, and the main window decides reclamation or recovery.
    ///     </para>
    /// </summary>
    public event Action<SessionViewModel>? FirstSendFailed;

    /// <summary>
    ///     <para>登记一次新的目标意图并返回其代际；意图的异步解析在应用前须确认代际未前进，过时解析不得改归属。</para>
    ///     <para>
    ///         Registers a new target intent and returns its revision; the intent's async resolution must confirm the
    ///         revision has not advanced before applying, so stale resolutions never rewrite ownership.
    ///     </para>
    /// </summary>
    internal int CaptureTargetIntent() => ++TargetIntentRevision;

    /// <summary>
    ///     <para>开始显式目标选择并保留用户预选事实；返回用于异步结果校验的代际。</para>
    ///     <para>Begins an explicit target choice and retains the user-preselection fact, returning its async-result revision.</para>
    /// </summary>
    internal int BeginTargetIntent()
    {
        TargetIntentPending = true;
        HasUserPreselection = true;
        return CaptureTargetIntent();
    }

    /// <summary>
    ///     <para>仅结束同一代显式解析；旧操作的 finally 不清除更新意图的在途状态。</para>
    ///     <para>Ends only the same explicit resolution; an older finally never clears a newer pending intent.</para>
    /// </summary>
    internal void CompleteTargetIntent(int revision)
    {
        if (revision == TargetIntentRevision) TargetIntentPending = false;
    }

    /// <summary>
    ///     <para>把未发送草稿切到指定绑定；项目为空时仅绑定当前存储目录，归属留待首次发送解析。正式会话与正在打开的草稿拒绝切换。</para>
    ///     <para>
    ///         Moves an unsent draft to the given binding; a null project binds only the store directory and leaves
    ///         ownership to the first send. Established or opening sessions reject changes.
    ///     </para>
    /// </summary>
    public async Task SelectProjectAsync(string? projectId, string root, string directory, bool userSelected = true)
    {
        if (!CanChooseWorkspace) throw new InvalidOperationException("会话执行目录已固定。");
        _workspaceRoot = root;
        ProjectId      = projectId;
        ProjectAssignmentState = projectId is null
            ? SessionProjectAssignmentState.NoProject
            : SessionProjectAssignmentState.Project;
        StoreDirectory = directory;
        if (userSelected) HasUserPreselection = true;
        OnPropertyChanged(nameof(WorkspaceRoot));
        OnPropertyChanged(nameof(WorkspaceLabel));
        OnPropertyChanged(nameof(ProjectId));
        RefreshProjectMenuSelection();
        OnPropertyChanged(nameof(HasSelectedProject));
        OnPropertyChanged(nameof(IsNoProjectSelection));
        OnPropertyChanged(nameof(ProjectAssignmentState));
        OnPropertyChanged(nameof(WorkspaceTargetLabel));
        await RefreshDefaultModelAsync();
    }

    /// <summary>
    ///     <para>
    ///         确保首屏就绪并按当前需求补齐历史：首屏失败直接抛出以允许重试；之后的预取由同一在途读取合并，
    ///         取消与切换代次不进入提示，读取失败只写入历史警告。
    ///     </para>
    ///     <para>
    ///         Ensures the first screen and fills history for the current demand: a first-screen failure throws so a
    ///         retry is possible; later prefetch joins the single in-flight read, cancellation and selection generations
    ///         never surface, and read failures only write the history notice.
    ///     </para>
    /// </summary>
    public async Task LoadHistoryAsync()
    {
        if (Id is null || StoreDirectory is null) return;
        if (!_historyLoaded) await EnsureHistoryLoadedAsync();
        var task = _pumpDriver = PumpViewportAsync();
        await task;
    }

    /// <summary>
    ///     <para>
    ///         确保元数据就绪并加载首屏：共享任务只运行一次，后续调用方等待同一任务；首屏从目录尾部呈现最新
    ///         内容并在预算内后台补齐，后台运行时独立于此读取。
    ///     </para>
    ///     <para>
    ///         Ensures metadata readiness and the first screen: the shared task runs once and later callers await the
    ///         same task; the first screen shows the latest content from the catalog tail and fills in the background
    ///         within budget, while a background runtime runs independently of this read.
    ///     </para>
    /// </summary>
    public async Task EnsureHistoryLoadedAsync()
    {
        var task = _historyLoad ??= LoadFirstHistoryAsync();
        try
        {
            await task;
        }
        catch
        {
            if (ReferenceEquals(_historyLoad, task)) _historyLoad = null;
            throw;
        }
    }

    internal async Task EnsureMetadataLoadedAsync()
    {
        if (Id is null || StoreDirectory is null) return;
        var task = _metadataLoad ??= LoadMetadataAsync();
        try { await task; }
        catch
        {
            if (ReferenceEquals(_metadataLoad, task)) _metadataLoad = null;
            throw;
        }
    }

    internal SessionContentDatabase? IsolatedDatabase { get; init; }
    internal bool UseLegacyCatalogForTests { get; init; }
    private SessionContentDatabase? _productionDatabase;
    internal void SetProductionDatabase(SessionContentDatabase? database) => _productionDatabase = database;
    private SessionContentDatabase? ActiveContentDatabase => IsolatedDatabase ?? _productionDatabase;

    internal Func<Func<DesktopEvent, ValueTask>, Func<DesktopApproval?, ValueTask>, CancellationToken, Task<DesktopSession>>?
        IsolatedRuntimeFactory { get; init; }

    private async Task<SessionHistoryCatalog?> OpenCatalogAsync(string directory, string sessionId)
    {
        if (UseLegacyCatalogForTests)
            return await SessionHistoryCatalog.LoadAsync(directory, sessionId, CancellationToken.None);

        if (ActiveContentDatabase is { } existing)
            return await SessionHistoryCatalog.OpenContentAsync(existing, sessionId, CancellationToken.None);

        var runtime = await SessionStoreRuntime.OpenExistingAsync(directory, CancellationToken.None, sessionId);
        _productionDatabase = runtime.Database;
        return await SessionHistoryCatalog.OpenContentAsync(runtime.Database, sessionId, CancellationToken.None);
    }

    private async Task LoadMetadataAsync()
    {
        if (Id is null || StoreDirectory is null) return;
        var traceStart = HistoryTrace.Start();
        var traceSelection = TraceSelection;
        var catalog = await OpenCatalogAsync(StoreDirectory, Id);
        if (HistoryTrace.Enabled)
            HistoryTrace.Record(new TraceEvent(TraceKind.Catalog, Session: TraceSession, Selection: traceSelection,
                                               DurationMs: HistoryTrace.Elapsed(traceStart), Count: catalog?.EntryCount ?? 0));
        if (catalog is null) throw new SessionStoreException($"Session log for '{Id}' does not exist.");
        _catalog = catalog;
        ApplyCatalogMetadata(catalog.Metadata);
    }

    /// <summary>
    ///     <para>
    ///         把轻量元数据投影到页面状态：标题沿用缓存回退规则，模型选择、权限判定、Run 标签、图片观察与
    ///         末次运行错误来自目录快照。控制元数据随记录数量增长。
    ///     </para>
    ///     <para>
    ///         Projects lightweight metadata onto page state: the title keeps its cached-fallback rule, while model
    ///         selections, the permission verdict, run labels, image observations, and the last run error all come
    ///         from the catalog snapshot. Control metadata grows with the number of records.
    ///     </para>
    /// </summary>
    private void ApplyCatalogMetadata(SessionCatalogMetadata metadata)
    {
        _savedSelection     = metadata.ModelSelection;
        _historicalIdentity = metadata.Model;
        _permissionMigrationPending = metadata.PermissionMigration is null &&
                                      PermissionSelectionMigration
                                         .Evaluate(metadata.PermissionSelection is not null,
                                                   metadata.PermissionSelectionV2 is not null,
                                                   metadata.HasHistoricalRuns) ==
                                      PermissionSelectionMigrationStatus.MigrationPending;
        OnPropertyChanged(nameof(PermissionMigrationPending));
        var needsMigrationSummary = _permissionMigrationPending && PermissionMigrationSummary.Length == 0;
        if (needsMigrationSummary || (_savedSelection?.Model ?? _historicalIdentity) is not null)
            _metadataConfigTask = ApplyMetadataConfigAsync(needsMigrationSummary);

        if (metadata.PermissionSelectionV2 is { } selectionV2)
        {
            SetPermissionMode(selectionV2.ApprovalMode, false);
        }
        else if (metadata.PermissionSelection is { } legacy)
        {
            SetPermissionMode(SessionApprovalMode.HumanApproval, false);
            _storedPermissionLabel = null;
            OnPropertyChanged(nameof(PermissionPickerLabel));
        }

        _runError = _factory.Redact(metadata.LastRunError ?? string.Empty);
        foreach (var observation in metadata.ImageObservations)
        foreach (var group in observation.Images.GroupBy(image => image.InputId))
            ApplyImageObservation(new ImageObservationUpdate(group.Key, observation.Status, string.Empty,
                                                             group.Select(image => image.ImageId).ToArray()));
        ApplyCatalogRunLabels(metadata);

        SyncWorkItems(metadata.WorkItems);
        NotifyModelSelection();
    }

    private void ApplyCatalogRunLabels(SessionCatalogMetadata metadata)
    {
        foreach (var run in metadata.RunRevisions)
        {
            var selection =
                metadata.ModelSelections.FirstOrDefault(item => item.Revision == run.ModelSelectionRevision);
            _runLabels[run.RunId] =
                selection is null ? $"{metadata.Model?.ModelId} · 强度未记录" : SelectionLabel(selection);
        }
    }

    /// <summary>
    ///     <para>按元数据就绪后的需要刷新图片配置与迁移摘要；过时的刷新结果按配置引用校验丢弃。</para>
    ///     <para>
    ///         Refreshes the image config and migration summary once metadata is ready; stale refresh results are
    ///         discarded by config-reference checks.
    ///     </para>
    /// </summary>
    private async Task ApplyMetadataConfigAsync(bool needsMigrationSummary)
    {
        try
        {
            var imageConfig = _imageConfig;
            var config = await _factory.LoadUserConfigAsync(CancellationToken.None);
            if (ReferenceEquals(imageConfig, _imageConfig)) ApplyImageConfig(config);
            if (needsMigrationSummary && _permissionMigrationPending)
                PermissionMigrationSummary = PermissionSettingsViewModel.BuildMigrationSummary(config);
        }
        catch (Exception exception)
        {
            if (needsMigrationSummary && _permissionMigrationPending)
                PermissionMigrationError = _factory.Redact(exception.Message);
        }
        finally
        {
            _metadataConfigTask = null;
        }
    }

    /// <summary>
    ///     <para>元数据刷新任务的观察缝；未触发时返回已完成任务，供测试等待迁移摘要就绪。</para>
    ///     <para>
    ///         Observation seam for the metadata refresh task; a completed task when idle so tests can await
    ///         migration-summary readiness.
    ///     </para>
    /// </summary>
    internal Task MetadataConfigCompletion => _metadataConfigTask ?? Task.CompletedTask;

    /// <summary>
    ///     <para>目录的内部测试注入点；生产不读取。</para>
    ///     <para>Internal test seam for the history catalog; production never reads it.</para>
    /// </summary>
    internal SessionHistoryCatalog? CatalogForTests => _catalog;

    /// <summary>
    ///     <para>用目录刷新结果更新归属与活动时间；不替换实例、宿主、草稿或历史投影，活动只前进不回退。</para>
    ///     <para>
    ///         Applies catalog-refresh ownership and activity without replacing the instance, host, draft or history
    ///         projection; activity only moves forward.
    ///     </para>
    /// </summary>
    public void ApplyStoredMetadata(
        string?        projectId, SessionProjectAssignmentState projectAssignmentState,
        DateTimeOffset lastActivityUtc)
    {
        if (ProjectAssignmentState != projectAssignmentState)
        {
            ProjectAssignmentState = projectAssignmentState;
            OnPropertyChanged(nameof(ProjectAssignmentState));
            OnPropertyChanged(nameof(IsNoProjectSelection));
        }

        if (ProjectId != projectId)
        {
            ProjectId = projectId;
            OnPropertyChanged(nameof(ProjectId));
            RefreshProjectMenuSelection();
            OnPropertyChanged(nameof(HasSelectedProject));
            OnPropertyChanged(nameof(IsNoProjectSelection));
            OnPropertyChanged(nameof(WorkspaceTargetLabel));
        }

        // 运行中的行是本地活动权威；目录快照只允许推进排序，不允许回退。
        if (lastActivityUtc > LastActivityUtc)
        {
            LastActivityUtc = lastActivityUtc;
            OnPropertyChanged(nameof(LastActivityUtc));
        }
    }

    /// <summary>
    ///     <para>通过当前宿主解除项目归属，并同步侧栏投影；未打开宿主的会话由目录级维护流程处理。</para>
    ///     <para>
    ///         Removes project ownership through the current host and updates the sidebar projection; store-level
    ///         maintenance handles sessions without an open host.
    ///     </para>
    /// </summary>
    internal async Task UnassignProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        if (_runtime is null || ProjectId != projectId) return;

        await _runtime.UnassignProjectAsync(projectId, cancellationToken);
        ApplyStoredMetadata(null, SessionProjectAssignmentState.NoProject, LastActivityUtc);
    }

    public void ApplyStoredMetadata(string? projectId, DateTimeOffset lastActivityUtc) =>
        ApplyStoredMetadata(projectId,
                            projectId is null
                                ? SessionProjectAssignmentState.PendingInitialization
                                : SessionProjectAssignmentState.Project,
                            lastActivityUtc);

    /// <summary>
    ///     <para>校验后立即清空草稿并插入待确认气泡；运行中输入走 Core 补充入口，未落盘失败时仅在未改写草稿前提下无损回填。</para>
    ///     <para>
    ///         Clears the draft and shows an unconfirmed bubble right after validation; active input uses Core
    ///         amendments, and unpersisted failures restore the snapshot only while the composer stays unedited.
    ///     </para>
    /// </summary>
    public async Task SendAsync()
    {
        if (_factory.AdmissionsClosed) throw new InvalidOperationException("存储维护中。");
        if (_deleteMutationPending) throw new InvalidOperationException("正在删除会话，请稍后重试。");
        if (_changing) throw new InvalidOperationException("正在切换模型，请稍后发送。");
        if (_archiveMutationPending) throw new InvalidOperationException("正在保存会话归档状态，请稍后发送。");
        var images = ImageDraft.Freeze();
        var text = Draft;
        if (string.IsNullOrWhiteSpace(text)) return;
        CloseComposerMenus();
        if (IsRunning)
        {
            if (_runtime is null) throw new InvalidOperationException("会话正在打开，请稍后发送补充。");
            if (images is not null)
            {
                var availability = _runtime.Host.GetImageInputAvailability(isAmendment: true);
                if (!availability.IsAvailable)
                    throw new InvalidOperationException(_factory.Redact(availability.Message));
            }

            // 补充立即以“已排队”气泡上屏并清空草稿；排队失败则移除气泡并在未输入新内容时回填，成功后由实时用户历史原地替换。
            // The amendment shows as a queued bubble and clears the draft at once; a failed enqueue removes it and
            // restores the draft if unedited, while a successful one is replaced in place by the live user history.
            var amendmentSnapshot = ImageDraft.CaptureSnapshot();
            Draft = string.Empty;
            var amendmentClearedRevision = _draftRevision;
            var amendment = ShowPendingUserMessage(text, images, AmendmentQueuedHint);
            try
            {
                if (images is null) await _runtime.Host.QueueAmendmentAsync(text, CancellationToken.None);
                else await _runtime.Host.QueueAmendmentAsync(images, CancellationToken.None);
            }
            catch
            {
                DiscardPendingUserMessage(amendment);
                RestoreDraftSnapshotIfUnedited(amendmentSnapshot, amendmentClearedRevision);
                throw;
            }

            RecordActivity();
            Status = "补充已保存，等待安全边界生效";
            return;
        }

        // 已保存选择在目录中缺失：不打开宿主、不创建运行，与目标失效的发送失败同样走提示；
        // 仅凭据失效的未绑定宿主不拦截，由发送时按原目标刷新绑定，修复凭据后可直接重试。
        if (_runtime is null && IsSavedSelectionMissing)
        {
            ShowError(new InvalidOperationException("会话原模型已不在配置中，请重新选择模型后再发送。"));
            return;
        }

        _cancellationError           = null;
        _cancelRequestedForActiveRun = false;
        _pauseRequestedForActiveRun  = false;
        ClearModelRequestProgress();
        RecordActivity();
        // 前置校验已通过：先捕获快照并立即清空草稿，同时上屏待确认气泡与等待态，不等待打开宿主、校验配置或首个历史落盘。
        // Local validation passed: snapshot and clear the draft immediately while showing the unconfirmed bubble and
        // waiting state before the host opens, configuration is validated or the first history record lands.
        var snapshot = ImageDraft.CaptureSnapshot();
        Draft = string.Empty;
        var clearedRevision = _draftRevision;
        var sending = ShowPendingUserMessage(text, images, SendingHint);
        _pendingSendPlaceholder = sending;
        _pendingDraftRestore    = new PendingDraftRestore(sending, snapshot, clearedRevision);
        OnPropertyChanged(nameof(ShowWaitingText));
        IsRunning          = true;
        IsAwaitingResponse = true;
        Status             = _runtime is null ? "正在打开会话…" : "正在发送…";
        try
        {
            if (_runtime is null)
            {
                _opening             = true;
                _openingCancellation = new CancellationTokenSource();
                OnPropertyChanged(nameof(CanConfigure));
                OnPropertyChanged(nameof(CanChooseWorkspace));
                await EnsureMetadataLoadedAsync();
                if (IsSavedSelectionMissing)
                {
                    IsRunning = false;
                    DiscardPendingUserMessage(sending);
                    RestorePendingDraft(sending);
                    IsAwaitingResponse = false;
                    ShowError(new InvalidOperationException("会话原模型已不在配置中，请重新选择模型后再发送。"));
                    return;
                }
                if (images is not null)
                    await EnsureUnopenedImageRouteAsync(_openingCancellation.Token);
                await OpenRuntimeAsync(false);
            }

            Status = "正在发送…";
            _runError = null;
            // 外部 MCP 诊断只保留最近一次发送的运行：新运行开始时清空，旧运行被跳过的原因不再提示。
            _mcpDiagnostics.Clear();
            _imageObservationNotice = null;
            UpdateNotices();
            _completion = CompleteRunAsync(images is null ? _runtime!.SubmitAsync(text) : _runtime!.SubmitAsync(images));
        }
        catch
        {
            IsRunning        = false;
            _activeRunAnchor = null;
            ClearActiveRunTracking();
            ClearModelRequestProgress();
            // 打开、校验、取消或提交失败：移除未确认的气泡与等待提示，并在触发 FirstSendFailed 前按未编辑条件回填草稿。
            // Opening, validation, cancellation or submission failed: remove the unconfirmed bubble and waiting hint,
            // and restore the draft if unedited before raising FirstSendFailed.
            DiscardPendingUserMessage(sending);
            RestorePendingDraft(sending);
            IsAwaitingResponse = false;
            // 尚无真实 ID：页面仍是草稿并保留文字与预选；通知主窗口回收空白槽或登记恢复入口。
            if (!_established) FirstSendFailed?.Invoke(this);
            throw;
        }
        finally
        {
            _opening = false;
            _openingCancellation?.Dispose();
            _openingCancellation = null;
            OnPropertyChanged(nameof(CanConfigure));
            OnPropertyChanged(nameof(CanChooseWorkspace));
            OnPropertyChanged(nameof(CanChangeModel));
        }
    }

    private void CancelRun()
    {
        DesktopLifecycleDiagnostics.Record("turn-cancel-requested");
        List<Exception> errors = [];
        try
        {
            _openingCancellation?.Cancel();
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            if (_runtime?.Cancel() == true)
            {
                _cancelRequestedForActiveRun = true;
                ClearModelRequestProgress();
                Status = "取消中，等待清理和保存";
            }
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        if (errors.Count == 0) return;

        var failure = new AggregateException(errors).Flatten();
        _cancellationError = "取消请求发生错误：" +
                             _factory.Redact(string.Join("；", failure.InnerExceptions.Select(item => item.Message)));
        Notice = _cancellationError + "\n仍在等待清理和保存。";
        Status = "取消请求异常，等待清理和保存";
    }

    private async Task CompleteRunAsync(Task<SessionRun> execution)
    {
        SessionRun? completedRun = null;
        try
        {
            try
            {
                completedRun = await execution;
                // 若本轮在 AgentLoop 启动前即结束（尚未收到 RunStarted），在冲刷剩余实时用户历史前
                // 锁定其 RunId，避免宿主清空 _activeControl 后冲刷中的合法事件被误判为旧 Run。
                if (_activeRunId is null) BindActiveRun(completedRun.Id);
            }
            finally
            {
                await _streamingEvents.FlushAsync();
            }

            _runError = completedRun.Result?.Error is { } error ? _factory.Redact(error) : null;
            DesktopLifecycleDiagnostics.Record("turn-completed-" + completedRun.Result?.Status);
            RecordActivity();
            Status = completedRun.Result?.Status.ToString() ?? "运行结束";
            SyncWorkItems(_runtime!.Host.Session.WorkItems);
            UpdateNotices();
        }
        catch (Exception exception)
        {
            DesktopLifecycleDiagnostics.Record("turn-completion-failed", exception);
            ClearModelRequestProgress();
            Notice = _factory.Redact(exception.Message);
            Status = "操作失败";
        }
        finally
        {
            _streamingEvents.ResetAfterCompletion();
            _cancelRequestedForActiveRun = false;
            _pauseRequestedForActiveRun  = false;
            ClearModelRequestProgress();
            if (!IsSelected) HasUnreadCompletion = true;
            StopStream();
            // 未收到结果记录的运行中工具按终态收敛，不永久停留在“运行中…”；随后才收起过程组。
            // Running tools that never received a result record converge to a terminal state instead of staying
            // "running" forever; only then does the process group collapse.
            SettleAbandonedRunningTools();
            var endedRunId = _activeRunId ?? completedRun?.Id ?? _activeRunAnchor?.RunId;
            if (endedRunId is not null)
            {
                if (_processGroups.TryGetValue(endedRunId, out var group))
                {
                    EnsureUnpersistedGroupAnchored(group);
                    group.Complete();
                }

                RememberFinishedRun(endedRunId);
            }
            _activeRunAnchor = null;
            ClearActiveRunTracking();
            var unconfirmedSend = _pendingSendPlaceholder;
            // 运行已结束而仍未被实时用户历史确认的占位不会被补写：移除占位与等待提示，不伪造已保存消息。
            // Placeholders still unconfirmed by live user history when the run ends will not be written later:
            // remove them and the waiting hint instead of faking saved messages.
            DiscardPendingUserMessages();
            if (unconfirmedSend is not null) RestorePendingDraft(unconfirmedSend);
            IsAwaitingResponse = false;
            IsRunning    = false;
            NotifyModelSelection();
            await SettleHistoryBudgetAsync();
        }
    }

    /// <summary>
    ///     <para>记录用户活动时间且不回退；即使时钟未推进，也通知侧栏提升该会话。</para>
    ///     <para>
    ///         Records user activity without moving time backwards and notifies the sidebar even if the clock has not
    ///         advanced.
    ///     </para>
    /// </summary>
    private void RecordActivity()
    {
        var activityUtc                                    = DateTimeOffset.UtcNow;
        if (activityUtc > LastActivityUtc) LastActivityUtc = activityUtc;
        OnPropertyChanged(nameof(LastActivityUtc));
    }

    internal Task FlushStreamingAsync() => _streamingEvents.FlushAsync();

    /// <summary>
    ///     <para>直接应用一条实时事件，供回归测试在既定调度外验证历史与实时路径的隔离。</para>
    ///     <para>
    ///         Applies one live event directly so regression tests can verify isolation of the history and live paths
    ///         outside the normal dispatcher schedule.
    ///     </para>
    /// </summary>
    internal void ApplyLiveEvent(DesktopEvent update) => ApplyEvent(update);

    private ValueTask OnEventAsync(DesktopEvent update) => _streamingEvents.PublishAsync(update);

    private async ValueTask OnApprovalAsync(DesktopApproval? approval)
    {
        await _streamingEvents.FlushAsync().ConfigureAwait(false);
        await _dispatch(() =>
        {
            var previousApproval = _approval;
            if (previousApproval?.CallId is { } previousCallId)
            {
                var previous = _receivingTools.Find(entry => entry.Id == previousCallId);
                previous.Row?.SetPendingStatus("等待执行");
            }
            _approval = approval;
            OnPropertyChanged(nameof(HasApproval));
            OnPropertyChanged(nameof(CanSavePersistentRule));
            OnPropertyChanged(nameof(IsRuleChangePrompt));
            OnPropertyChanged(nameof(IsNotRuleChange));
            OnPropertyChanged(nameof(IsExternalCallPrompt));
            OnPropertyChanged(nameof(ApprovalHeader));
            OnPropertyChanged(nameof(CanAllowTurn));
            OnPropertyChanged(nameof(CanAllowSession));
            OnPropertyChanged(nameof(ApprovalId));
            OnPropertyChanged(nameof(IsImageObservationApproval));
            OnPropertyChanged(nameof(ApprovalImages));
            OnPropertyChanged(nameof(ApprovalText));
            // 等待审批已由审批卡表达，时间线尾部不再叠加“等待响应”提示。
            // The approval card already expresses the wait, so the timeline tail stops showing its waiting hint.
            if (approval is not null)
            {
                ClearModelRequestProgress();
                Status = "等待审批";
                IsAwaitingResponse = false;
                if (approval.CallId is { } callId)
                {
                    var pending = _receivingTools.Find(entry => entry.Id == callId);
                    pending.Row?.SetPendingStatus("等待审批");
                }
            }
            else if (previousApproval is not null && !_cancelRequestedForActiveRun && !_pauseRequestedForActiveRun)
                Status = "运行中";
        }).ConfigureAwait(false);
    }

    private void ApplyEvent(DesktopEvent update)
    {
        switch (update.Kind)
        {
            case "title" when !string.IsNullOrWhiteSpace(update.Text) :
                Title                = update.Text;
                _titleFromFallback   = false;
                _titleSourcePosition = null;
                break;
            case "text" when !string.IsNullOrEmpty(update.Text) :
                if (IsStaleLiveRun(update.RunId)) break;
                if (update.RunId is not null && _activeRunId is null) BindActiveRun(update.RunId);
                EnsureStream(update.RunId).AppendText(update.Text);
                NoteModelStreamDelta(update.RunId, ModelRequestPhase.ReceivingText);
                IsAwaitingResponse = false;
                break;
            case "reasoning" when !string.IsNullOrEmpty(update.Text) :
                if (IsStaleLiveRun(update.RunId)) break;
                if (update.RunId is not null && _activeRunId is null) BindActiveRun(update.RunId);
                EnsureStream(update.RunId).AppendReasoning(update.Text);
                NoteModelStreamDelta(update.RunId, ModelRequestPhase.ReceivingReasoning);
                IsAwaitingResponse = false;
                break;
            case "tool-preview" when update.ModelRequest is { SummaryRequest: false } preview :
                if (!IsStaleLiveRun(update.RunId) && _activeModelRequest?.RequestNumber == preview.RequestNumber)
                    ShowReceivingTools(update.RunId ?? _activeRunId ?? "unidentified-run", preview);
                break;
            case "model-request" when update.ModelRequest is { } modelRequest :
                ApplyModelRequestState(update.RunId, modelRequest);
                break;
            case "state" when update.RunId is { } runId :
                ApplyRunState(runId, update.Text);
                break;
            // 工具开始执行即上屏“运行中…”条目；它是边界事件，到达前流式正文已由批处理器冲刷上屏。
            // A started tool shows its running row at once; it is a boundary event, so the batcher has already
            // flushed the streamed text before it arrives.
            case "tool-started" when update.ToolStart is { } start :
                if (IsStaleLiveRun(update.RunId)) break;
                ClearModelRequestProgress();
                if (update.RunId is { } toolRunId) ApplyRunState(toolRunId, update.Text ?? "工具执行中");
                else Status = update.Text ?? "工具执行中";
                IsAwaitingResponse = false;
                ShowRunningTool(update.RunId, start);
                break;
            case "state" or "tool-started" :
                if (IsStaleLiveRun(update.RunId)) break;
                ClearModelRequestProgress();
                Status = update.Text ?? "运行中";
                break;
            case "error" :
                if (IsStaleLiveRun(update.RunId)) break;
                ClearModelRequestProgress();
                _runError = update.Text ?? "运行失败";
                Notice    = _runError;
                break;
            // 外部 MCP 诊断（配置条目、发现失败、未发送或结果未知的调用）并入会话提示，保留到下一次发送。
            case "mcp-diagnostic" when !string.IsNullOrWhiteSpace(update.Text) :
                _mcpDiagnostics.Add(update.Text);
                UpdateNotices();
                break;
            case "workspace-repair" when update.WorkspaceRepair is { } repair : ApplyWorkspaceRepair(repair); break;
            case "history" when update.History is { } history :
                ApplyLiveHistory(history, update.RunId);
                break;
            case "image-observation" when update.ImageObservation is { } observation :
                ApplyImageObservation(observation);
                if (!IsStaleLiveRun(update.RunId) && !string.IsNullOrWhiteSpace(observation.Message))
                {
                    _imageObservationNotice = observation.Message;
                    UpdateNotices();
                }
                break;
        }
    }

    /// <summary>
    ///     <para>登记带 Run 的运行状态：同步活动 Run、运行标签与底栏状态。</para>
    ///     <para>Applies a run-bound state: synchronizes the active run, run label and bottom status.</para>
    /// </summary>
    private void ApplyRunState(string runId, string? text)
    {
        if (IsStaleLiveRun(runId)) return;
        if (text is "运行中" or "resumed") _pauseRequestedForActiveRun = false;
        ClearModelRequestProgress();
        BindActiveRun(runId);
        if (!_runLabels.ContainsKey(runId) && _runtime?.Host.Session.ModelSelection is { } selection)
        {
            _runLabels[runId] = SelectionLabel(selection);
            NotifyModelSelection();
        }

        if (!_cancelRequestedForActiveRun || text == "正在保存") Status = text ?? "运行中";
        OnPropertyChanged(nameof(ImageSendHint));
    }

    /// <summary>
    ///     <para>
    ///         工具开始执行时在所属过程组尾部追加“运行中…”条目：组保持运行态，条目以负序号占位并按 Run 与
    ///         模型 CallId 登记，正式历史到达后原地落定。
    ///     </para>
    ///     <para>
    ///         Appends a running row at the tail of the owning process group when a tool starts: the group stays in
    ///         the running state, the row holds a negative placeholder sequence and is keyed by run and model call id,
    ///         and it settles in place once the recorded history arrives.
    ///     </para>
    /// </summary>
    private void ShowRunningTool(string? runId, DesktopToolStart start)
    {
        var ownerRunId = runId ?? _activeRunId ?? "unidentified-run";
        var key        = $"{ownerRunId}:{start.CallId}";
        if (_runningTools.ContainsKey(key)) return;
        var existing = _tools.Values.FirstOrDefault(tool => tool.ContentRow is { } row &&
            row.RunId == ownerRunId && row.CallId == start.CallId);
        if (existing is not null)
        {
            if (existing.ContentRow!.ToolOutcome == SessionContentToolOutcome.Pending) _runningTools[key] = existing;
            return;
        }
        var group = EnsureProcessGroup(ownerRunId, -1, 0);
        group.MarkRunning();
        var activity = new ToolActivity(-1, key, start.ToolName, start.ArgumentsJson, ToolActivityStatus.Running, null,
                                        null, DateTimeOffset.Now)
        {
            McpSourceTitle = McpSourceTitle(start.McpServerId, start.McpOriginalToolName, start.Capability, start.Summary)
        };
        var pending = TakeReceivingTool(ownerRunId, start.CallId, start.ToolName);
        if (pending is not null)
        {
            pending.BindToHistory(key);
            pending.SetReceivingArguments(false);
            pending.SettleCore(activity);
            _runningTools.Add(key, pending);
            return;
        }

        var tool = new ToolActivityItemViewModel(activity);
        tool.MarkInProcessGroup();
        _runningTools.Add(key, tool);
        group.Items.Add(tool);
    }

    /// <summary>
    ///     <para>
    ///         把同一 Run、同一模型 CallId 的运行中占位绑定到正式历史键并原地落定：登记真实位置、事实与正文字节，
    ///         不新增第二条工具行；没有匹配占位时返回 false。
    ///     </para>
    ///     <para>
    ///         Binds the running placeholder of the same run and model call id to the formal history key and settles it
    ///         in place: records the real position, facts and body bytes without adding a second tool row; returns false
    ///         when no placeholder matches.
    ///     </para>
    /// </summary>
    private bool BindRunningTool(SessionHistoryItem item, string key, int recordIndex, ProcessGroupItemViewModel group)
    {
        if (!_runningTools.Remove($"{group.RunId}:{item.CallId}", out var running))
        {
            running = TakeReceivingTool(group.RunId, item.CallId, item.ToolName);
            if (running is null) return false;
            running.SetReceivingArguments(false);
        }
        running.BindToHistory(key);
        _tools.Add(key, running);
        RememberToolFact(running, item.Id);
        RememberGroupFact(group, item.Id);
        BeginGroupBatch(group);
        running.ContentRow = item.ContentRow;
        running.SetLogPosition(item.ContentRow?.FirstPosition.CommitPosition ?? item.Sequence, recordIndex);
        running.Settle(NewToolActivity(item, key), recordIndex);
        if (item.ContentRow?.ToolOutcome == SessionContentToolOutcome.Pending)
            _runningTools[$"{group.RunId}:{item.CallId}"] = running;
        UpdateToolBytes(group, running, item);
        return true;
    }

    /// <summary>
    ///     <para>
    ///         运行收尾时把仍未收到结果记录的运行中占位收敛为“结果未知”，说明未收到记录的原因，并清空占位索引。
    ///     </para>
    ///     <para>
    ///         At run end, converges running placeholders that never received a result record to "unknown", states why
    ///         no record arrived, and clears the placeholder index.
    ///     </para>
    /// </summary>
    private void SettleAbandonedRunningTools()
    {
        InterruptReceivingTools();
        if (_runningTools.Count == 0) return;
        foreach (var tool in _runningTools.Values)
            tool.SettleCore(new ToolActivity(-1, tool.CallId, tool.Name, tool.ArgumentsText, ToolActivityStatus.Unknown, null,
                                             "运行已结束，未收到此调用的结果记录。", DateTimeOffset.Now));
        _runningTools.Clear();
    }

    /// <summary>
    ///     <para>未分类的流式内容先放入过程组，正式历史到达后再决定正文归属。</para>
    ///     <para>Keeps unclassified streaming content in the process group until recorded history determines its placement.</para>
    /// </summary>
    private MessageItemViewModel EnsureStream(string? runId)
    {
        if (_stream is null)
        {
            var group = EnsureProcessGroup(runId ?? _activeRunId ?? "unidentified-run", -1, 0);
            _stream = MessageItemViewModel.CreateStreaming();
            _stream.MarkInProcessGroup();
            group.Items.Add(_stream);
        }

        return _stream;
    }

    /// <summary>
    ///     <para>
    ///         把一次历史读取作为批次提交：归组、摘要与计数只通知一次，展开组的分段在批末各重建至多一次。
    ///     </para>
    ///     <para>
    ///         Commits one history read as a batch: grouping, summaries and counts notify once, and expanded groups
    ///         rebuild their segments at most once at the end of the batch.
    ///     </para>
    /// </summary>
    internal void ApplyHistoryBatch(IReadOnlyList<SessionHistoryItem> items, bool isPrepend = false)
    {
        if (_historyBatchOpen)
        {
            foreach (var item in items) ApplyHistory(item, isPrepend);
            return;
        }

        _historyBatchOpen = true;
        if (isPrepend) _timelineNeedsSort = true;
        try
        {
            foreach (var item in items) ApplyHistory(item, isPrepend);
        }
        finally
        {
            _historyBatchOpen = false;
            CompleteHistoryBatch();
        }
    }

    /// <summary>
    ///     <para>
    ///         批次收尾：重排可能乱序的过程组，并在需要时对受影响的顶层时间线排序一次，避免逐条排序。
    ///     </para>
    ///     <para>
    ///         Ends a history batch: reorders groups that may be out of log order and sorts the affected top-level
    ///         timeline once when needed, instead of sorting per record.
    ///     </para>
    /// </summary>
    private void CompleteHistoryBatch()
    {
        var reordered = _timelineNeedsSort;
        _timelineNeedsSort = false;
        foreach (var group in _historyTouchedGroups)
        {
            if (group.Items.Count > 0 && group.NeedsLogOrderSort && group.SortItemsInLogOrder()) reordered = true;
            group.CompleteBatch();
        }

        _historyTouchedGroups.Clear();
        if (reordered) SortTimeline();
    }

    /// <summary>
    ///     <para>
    ///         按日志原始顺序（批次序号与批内位置）归并一条历史记录，供测试和单条补全使用；历史路径从不消费实时流。
    ///         目录读取可显式给出真实批内位置，尾部或更早窗口从批次中间开始时仍保持日志书序。
    ///     </para>
    ///     <para>
    ///         Merges one history record in original log order (batch sequence and record position) for tests and
    ///         single-item backfill; the history path never consumes the live stream. Catalog reads may pass the true
    ///         in-batch position so tail or earlier windows that start mid-batch still keep log order.
    ///     </para>
    /// </summary>
    internal void ApplyHistory(SessionHistoryItem item, bool isPrepend = false, int? recordIndex = null,
                               long? displaySequence = null, long? catalogUpperSequence = null) =>
        ApplyHistoryCore(item, isPrepend, false, recordIndex, displaySequence : displaySequence,
                         catalogUpperSequence : catalogUpperSequence);

    /// <summary>
    ///     <para>实时历史事件：只有匹配当前活动 Run 的条目才允许消费临时流，其他来源按历史归并处理。</para>
    ///     <para>
    ///         A live history event: only an item matching the active run may consume the temporary stream; any
    ///         other source merges as history.
    ///     </para>
    /// </summary>
    private void ApplyLiveHistory(SessionHistoryItem item, string? eventRunId)
    {
        var targetRunId  = item.RunId ?? eventRunId ?? item.TurnId;
        var isCurrentRun = !IsStaleLiveRun(targetRunId);
        ApplyHistoryCore(item, false,
                         _activeRunId is not null && string.Equals(targetRunId, _activeRunId, StringComparison.Ordinal),
                         live: isCurrentRun);
        if (_processGroups.TryGetValue(targetRunId, out var group)) ConstrainCompletedGroups([group]);
        TrimWindowToBudget(HistoryWindowDirection.Tail);
    }

    private void ApplyHistoryCore(SessionHistoryItem item, bool isPrepend, bool consumeStream, int? recordIndex = null,
                                  bool live = false, long? displaySequence = null, long? catalogUpperSequence = null)
    {
        // 只有未绑定正式 history 的临时输入投影才需要与占位、已挂载正式消息及快照上界对账；正式 history 记录
        // （含含图恢复路径下已绑定正式历史的条目）一律按稳定展示 ID 去重，同 Run 内正文相同的多条合法输入各自保留独立 ID。
        if (!live && item.IsProjectedInput && IsDuplicateUserInputProjection(item, catalogUpperSequence)) return;

        // 在 _historyIds 去重提前返回之前登记合法实时用户历史身份：即使该条目已先由目录确认挂载，也不能遗漏身份登记。
        var isFormalUser      = item.Kind == SessionHistoryKind.User && !item.IsProjectedInput;
        var alreadyReconciled = isFormalUser && IsReconciledActiveRunUserHistory(item);
        if (live && isFormalUser)
            RememberReconciledActiveRunUserHistory(item.RunId ?? item.TurnId, item.Id);

        var effectiveSequence = displaySequence ?? item.ContentRow?.FirstPosition.CommitPosition ?? item.Sequence;
        if (recordIndex is null && item.ContentRow is { } contentRow)
            recordIndex = contentRow.FirstPosition.EventIndex;
        if (item.ContentRow is { Kind: SessionHistoryKind.Tool } incoming)
        {
            if (item.SessionId != Id || incoming.DisplayEntryId != item.Id) return;
            var key = $"{item.RunId}:{item.InvocationId ?? item.CallId}";
            if (_tools.TryGetValue(key, out var mounted))
            {
                var runningKey = $"{item.RunId ?? item.TurnId}:{item.CallId}";
                if (_runningTools.TryGetValue(runningKey, out var placeholder) && !ReferenceEquals(placeholder, mounted))
                {
                    if (_processGroups.TryGetValue(item.RunId ?? item.TurnId, out var group))
                        group.Items.Remove(placeholder);
                    _runningTools[runningKey] = mounted;
                }
                if (mounted.ContentRow is { } prior)
                {
                    var winner = SessionContentQueryStore.ReconcileEntry(prior, incoming);
                    if (ReferenceEquals(winner, prior))
                    {
                        if (prior.ToolOutcome != SessionContentToolOutcome.Pending) _runningTools.Remove(runningKey);
                        return;
                    }
                }
                else if (incoming.ToolOutcome == SessionContentToolOutcome.Pending) return;

                if (incoming.ToolOutcome != SessionContentToolOutcome.Pending) _runningTools.Remove(runningKey);
                mounted.ContentRow = incoming;
                mounted.Settle(NewToolActivity(item, key) with { Seq = incoming.LastSettledCommitPosition }, 0);
                RememberToolFact(mounted, item.Id);
                _historyIds.Add(item.Id);
                if (_processGroups.TryGetValue(item.RunId ?? item.TurnId, out var owner))
                {
                    RememberGroupFact(owner, item.Id);
                    UpdateToolBytes(owner, mounted, item);
                }
                return;
            }
        }
        if (!_historyIds.Add(item.Id))
        {
            if (!live && displaySequence is { } explicitSequence && recordIndex is { } explicitIdx)
                SyncMountedCatalogPosition(item, explicitSequence, explicitIdx);
            return;
        }

        if (recordIndex is { } explicitIndex)
        {
            // 显式位置来自目录：同步批内游标，使后续同批的实时记录延续正确位置。
            // An explicit position comes from the catalog: sync the in-batch cursor so later live records of the same batch continue correctly.
            _historySequenceCursor = Math.Max(effectiveSequence, 0);
            _historyRecordIndex    = explicitIndex + 1;
        }
        else
        {
            recordIndex = NextRecordIndex(effectiveSequence);
        }

        if (_historyBatchOpen)
        {
            ApplyHistoryRecord(item, effectiveSequence, recordIndex.Value, isPrepend, consumeStream, live,
                               alreadyReconciled);
            return;
        }

        // 批外单条归并同样进入一次微批：尾部整理乱序、分段与顶层排序，避免半途状态残留在组上。
        _historyBatchOpen = true;
        try
        {
            ApplyHistoryRecord(item, effectiveSequence, recordIndex.Value, isPrepend, consumeStream, live,
                               alreadyReconciled);
        }
        finally
        {
            _historyBatchOpen = false;
            CompleteHistoryBatch();
        }
    }

    /// <summary>
    ///     <para>
    ///         将已挂载用户消息的展示坐标对齐到目录提供的完整位置：当实时事件先按正式 <c>history</c> 批次挂载，
    ///         随后恢复目录按输入来源位置读取同一条目时，统一两者坐标系并触发重排，避免实时项与目录项排序颠倒。
    ///     </para>
    ///     <para>
    ///         Aligns an already-mounted user message's display coordinates to the catalog's complete position: when a
    ///         live event mounted under the formal <c>history</c> batch before a recovery catalog read the same item at
    ///         its input-source position, this unifies their coordinate system and marks the timeline for sorting.
    ///     </para>
    /// </summary>
    private void SyncMountedCatalogPosition(SessionHistoryItem item, long displaySequence, int recordIndex)
    {
        if (item.Kind != SessionHistoryKind.User) return;
        foreach (var existing in Items)
        {
            if (existing is not MessageItemViewModel message || !string.Equals(message.Id, item.Id, StringComparison.Ordinal))
                continue;
            if (_mountingWindow) _windowMountedItems.Add(message);
            if (message.Seq == displaySequence && message.RecordIndex == recordIndex) return;
            message.SetLogPosition(displaySequence, recordIndex);
            RecordRunAnchor(item.RunId ?? item.TurnId, displaySequence, recordIndex, live : false);
            _timelineNeedsSort = true;
            if (!_historyBatchOpen) SortTimeline();
            return;
        }
    }

    /// <summary>
    ///     <para>同批次记录按到达顺序取得批内位置，跨批次重置；缺失序号按 0 处理。</para>
    ///     <para>
    ///         Records of the same batch take consecutive positions in arrival order and reset across batches;
    ///         missing sequences use position zero.
    ///     </para>
    /// </summary>
    private int NextRecordIndex(long sequence)
    {
        // 缺失序号的记录视为同一批，批内位置按到达顺序递增。
        var cursor = Math.Max(sequence, 0);
        if (cursor != _historySequenceCursor)
        {
            _historySequenceCursor = cursor;
            _historyRecordIndex    = 0;
        }

        return _historyRecordIndex++;
    }

    private void ApplyHistoryRecord(SessionHistoryItem item, long displaySequence, int recordIndex, bool isPrepend,
                                    bool consumeStream, bool live, bool alreadyReconciled)
    {
        // 首个正文或工具实时历史即视为已有响应：时间线尾部不再显示等待提示；指令提交等非内容记录不算响应。
        // The first live body or tool history counts as a response and drops the timeline-tail waiting hint; non-content
        // records such as instruction commits do not.
        if (live && item.Kind is SessionHistoryKind.Process or SessionHistoryKind.Final or SessionHistoryKind.Tool)
            IsAwaitingResponse = false;

        if (item.Kind == SessionHistoryKind.User)
        {
            var user = NewHistoryMessage(item, MessageRole.User, displaySequence, recordIndex);
            if (item.ImageInput is { } imageInput) UpdateImageObservationHint(user, imageInput);
            RegisterMountedItem(user, item);
            ApplyHistoryFallbackTitle(item, displaySequence, recordIndex);
            RecordRunAnchor(item.RunId ?? item.TurnId, displaySequence, recordIndex, live);
            // 仅尚未完成对账的当前活动 Run 正式用户记录允许原地替换待确认占位；
            // 无论由实时事件还是目录重载完成对账，均立即登记身份，避免再次淘汰重载时误劫持后续同正文待确认占位。
            var isCurrentActiveFormalUser = !isPrepend &&
                                            !item.IsProjectedInput &&
                                            IsRunning &&
                                            IsCurrentActiveRun(item.RunId);
            var canConfirmPending = !isPrepend &&
                                    !item.IsProjectedInput &&
                                    !alreadyReconciled &&
                                    (live || isCurrentActiveFormalUser);
            if (isCurrentActiveFormalUser)
                RememberReconciledActiveRunUserHistory(item.RunId ?? item.TurnId, item.Id);
            if (canConfirmPending && TryConfirmPendingUserMessage(user, item))
                return;
            InsertTopLevel(user, isPrepend);
            return;
        }

        if (item.Kind is SessionHistoryKind.Process or SessionHistoryKind.Final)
        {
            var message = NewHistoryMessage(item, MessageRole.Assistant, displaySequence, recordIndex);
            var stream  = consumeStream ? _stream : null;
            if (stream is not null) message.PreserveReasoningExpansion(stream);
            if (item.Kind == SessionHistoryKind.Process)
            {
                message.MarkInProcessGroup();
                var group = EnsureProcessGroup(item.RunId ?? item.TurnId, displaySequence, recordIndex);
                RememberGroupFact(group, item.Id);
                // 单组上限只约束挂载：组起点已按本条对齐，未挂载的说明由组内范围追踪并可按需补读。
                // The per-group cap only bounds residency: the group start is already aligned to this record and unmounted entries stay reloadable via the group range.
                if (!GroupAcceptsHistoryItem(group, item, isPrepend)) return;
                MountGroupItem(group, message, item);
                ReplaceStream(group, message, stream);
                group.RestoreExpansion(message);
                return;
            }

            var finalGroup = EnsureProcessGroup(item.RunId ?? item.TurnId, displaySequence, recordIndex);
            RegisterMountedItem(message, item, finalGroup, projected: true);
            ReplaceStream(finalGroup, message.GetProcessReasoningProjection(), stream);
            message.TurnCopyTextSource  = () => GetTurnCopyText(message);
            message.TurnCopyTextProvider = GetTurnCopyTextAsync;
            message.ReportCopyFailure    = ShowError;
            InsertTopLevel(message, isPrepend);
            return;
        }

        if (item.Kind != SessionHistoryKind.Tool) return;
        if (live &&
            string.Equals(item.ToolName, "work_items", StringComparison.Ordinal) &&
            _runtime is not null)
        {
            SyncWorkItems(_runtime.Host.Session.WorkItems);
        }
        var key = $"{item.RunId}:{item.InvocationId ?? item.CallId}";
        if (_tools.TryGetValue(key, out var existing))
        {
            RememberToolFact(existing, item.Id);
            if (_processGroups.TryGetValue(item.RunId ?? item.TurnId, out var factOwner))
                RememberGroupFact(factOwner, item.Id);
            // 展示位置取最早调用事实，结算只接受较晚事实：二者互不覆盖。
            var moved   = existing.MoveToEarliest(displaySequence, recordIndex);
            var settled = ExistingLaterFact(item, recordIndex, existing);
            if (!moved && !settled) return;

            if (settled)
            {
                existing.Settle(NewToolActivity(item, key), recordIndex);
                if (factOwner is not null) UpdateToolBytes(factOwner, existing, item);
            }
            if (moved)
            {
                _timelineNeedsSort = true;
                if (_processGroups.TryGetValue(item.RunId ?? item.TurnId, out var owner))
                    owner.AlignStart(displaySequence, recordIndex);
                MarkGroupForSort(existing);
            }

            return;
        }

        var processGroup = EnsureProcessGroup(item.RunId ?? item.TurnId, displaySequence, recordIndex);
        // 同一 Run、同一 CallId 的运行中占位只在实时路径原地落定，不产生第二条工具行；
        // 历史重放（live == false）不得消费实时临时状态。
        // A running placeholder of the same run and call id settles here in place on the live path only without a
        // second tool row; history replay (live == false) must not consume live temporary state.
        if ((live || item.ContentRow is not null) && BindRunningTool(item, key, recordIndex, processGroup)) return;
        RememberGroupFact(processGroup, item.Id);
        if (!GroupAcceptsHistoryItem(processGroup, item, isPrepend)) return;
        var activity = NewToolActivity(item, key);
        var tool     = new ToolActivityItemViewModel(activity) { ContentRow = item.ContentRow };
        if (item.ContentRow is { HasArguments: true })
            tool.DeferArguments(() => _catalog is { } catalog ? ReadToolArgumentsAsync(catalog, item) : Task.FromResult<string?>(null));
        RememberToolFact(tool, item.Id);
        tool.SetLogPosition(displaySequence, recordIndex);
        _tools.Add(key, tool);
        tool.MarkInProcessGroup();
        MountGroupItem(processGroup, tool, item);
        BeginGroupBatch(processGroup);
        processGroup.Items.Add(tool);
        // 同步加载可能立即淘汰整个组，此时工具必须已在集合中。
        processGroup.RestoreExpansion(tool);
    }

    /// <summary>
    ///     <para>
    ///         判断候选工具事实是否晚于已有结算结果；仅较晚事实可以刷新结算状态与结果。
    ///     </para>
    ///     <para>
    ///         Decides whether a candidate tool fact is later than the settled result; only a later fact may refresh
    ///         the settlement state and result.
    ///     </para>
    /// </summary>
    private static bool ExistingLaterFact(SessionHistoryItem item, int recordIndex,
                                          ToolActivityItemViewModel existing) =>
        ToolActivityItemViewModel.IsLaterFact(item.Sequence, recordIndex, existing.SettledSequence,
                                              existing.SettledRecordIndex);

    /// <summary>
    ///     <para>
    ///         该工具条目所在的组因展示位置前移而可能乱序，登记为需要批末重排。
    ///     </para>
    ///     <para>
    ///         The group containing this tool item may be out of order because the display position moved earlier;
    ///         flags it for the batch-tail reorder.
    ///     </para>
    /// </summary>
    private void MarkGroupForSort(ToolActivityItemViewModel tool)
    {
        foreach (var group in _processGroups.Values)
            if (group.Items.Contains(tool))
            {
                BeginGroupBatch(group);
                group.MarkItemsOutOfOrder();
                return;
            }
    }

    /// <summary>
    ///     <para>在本次批处理内只对每个过程组进入一次批量模式，结束由批次收尾统一完成。</para>
    ///     <para>
    ///         Enters batch mode once per process group within the current batch; the batch tail completes it.
    ///     </para>
    /// </summary>
    private void BeginGroupBatch(ProcessGroupItemViewModel group)
    {
        // 只有历史批次才挂起逐项刷新；实时路径保持逐条增量语义。
        if (!_historyBatchOpen || _historyTouchedGroups.Contains(group)) return;

        group.BeginBatch();
        _historyTouchedGroups.Add(group);
    }

    /// <summary>
    ///     <para>
    ///         在原位置用正式历史条目替换临时流，避免移除再添加造成中间重分段；没有流时直接追加。
    ///     </para>
    ///     <para>
    ///         Replaces the temporary stream in place with its recorded history item, avoiding intermediate
    ///         regrouping; appends directly when no stream is active.
    ///     </para>
    /// </summary>
    private void ReplaceStream(ProcessGroupItemViewModel group, MessageItemViewModel? historyItem,
                               MessageItemViewModel? stream)
    {
        if (stream is not null)
        {
            _stream = null;
            var owner = FindStreamOwner(stream, out var index);
            if (owner is not null)
            {
                if (ReferenceEquals(owner, group) && historyItem is not null)
                {
                    BeginGroupBatch(owner);
                    owner.Items[index] = historyItem;
                    return;
                }

                BeginGroupBatch(owner);
                owner.Items.RemoveAt(index);
                if (owner.Items.Count == 0 && !ReferenceEquals(owner, group) && !owner.IsExpanded)
                    RemoveEmptyGroup(owner);
            }
        }

        if (historyItem is null) return;

        BeginGroupBatch(group);
        group.AlignStart(historyItem.Seq, historyItem.RecordIndex);
        group.Items.Add(historyItem);
    }

    private ProcessGroupItemViewModel? FindStreamOwner(MessageItemViewModel stream, out int index)
    {
        foreach (var existing in _processGroups.Values)
        {
            index = existing.Items.IndexOf(stream);
            if (index >= 0) return existing;
        }

        index = -1;
        return null;
    }

    private void RemoveEmptyGroup(ProcessGroupItemViewModel group)
    {
        if (_processGroups.TryGetValue(group.RunId, out var mapped) && ReferenceEquals(mapped, group))
            _processGroups.Remove(group.RunId);
        Items.Remove(group);
    }

    /// <summary>
    ///     <para>把组外消息放入时间线，历史路径不消费实时流，也不改变活动 Run。</para>
    ///     <para>
    ///         Places a top-level message in the timeline; the history path never consumes the live stream or
    ///         changes the active run.
    ///     </para>
    /// </summary>
    private void InsertTopLevel(ConversationItemViewModel item, bool isPrepend)
    {
        if (Items.Count > 0 && TimelineSortKey(Items[^1]) > TimelineSortKey(item)) _timelineNeedsSort = true;
        Items.Add(item);
        // 批内不在逐条记录排序：登记本次插入可能改变顶层顺序，由批次收尾统一整理一次。
        if (isPrepend) _timelineNeedsSort = true;
    }

    /// <summary>
    ///     <para>
    ///         立即在时间线末尾插入待确认的用户气泡：含图草稿同样展示文字与图片引用，但不提供读取尚未写入
    ///         存储的预览。占位不进入历史去重、窗口挂载集合或淘汰预算，负序号使其始终排在历史之后。
    ///     </para>
    ///     <para>
    ///         Inserts an unconfirmed user bubble at the timeline tail at once: an image draft shows its text and image
    ///         references too, without a preview that would read files not yet stored. The placeholder enters neither
    ///         history deduplication, the window-mounted set nor the eviction budget, and its negative sequence keeps
    ///         it after all history.
    ///     </para>
    /// </summary>
    private MessageItemViewModel ShowPendingUserMessage(string text, PreparedUserImageInput? images, string hint)
    {
        var pending = MessageItemViewModel.CreatePendingUser(images is { } prepared ? prepared.Input.ValidateAndGetText() : text,
                                                             images?.Input, ImageDraft, ShowError, hint);
        _pendingUserMessages.Add(pending);
        Items.Add(pending);
        OnPropertyChanged(nameof(ShowWaitingText));
        return pending;
    }

    /// <summary>
    ///     <para>
    ///         仅用于未绑定正式 <c>history</c> 的目录输入投影（<see cref="SessionHistoryItem.IsProjectedInput" />）：
    ///         判断该投影是否属于已存在的待确认占位，或已被正式用户历史覆盖（活动 Run 内存在不早于来源批次的正式记录，
    ///         或迟到旧窗口快照的上界严格早于已挂载的正式历史批次）。真实缺少正式历史的条目仍会正常展示；正式
    ///         <c>history</c> 记录不走本检查，一律按稳定展示 ID 去重。
    ///     </para>
    ///     <para>
    ///         Applies only to unbound catalog input projections (<see cref="SessionHistoryItem.IsProjectedInput" />):
    ///         checks whether the projection duplicates an active unconfirmed placeholder or has already been superseded
    ///         by formal user history (either during the active run at or after the source sequence, or when a stale
    ///         window snapshot's upper bound strictly precedes a mounted formal history sequence). Genuinely missing
    ///         historical inputs still display, and formal history records deduplicate solely by stable display id.
    ///     </para>
    /// </summary>
    private bool IsDuplicateUserInputProjection(SessionHistoryItem item, long? catalogUpperSequence)
    {
        if (item.Kind != SessionHistoryKind.User) return false;
        var isActiveRun = IsRunning && IsCurrentActiveRun(item.RunId);
        if (isActiveRun && _pendingUserMessages.Any(pending => MatchesUserHistory(pending, item)))
            return true;
        if (!isActiveRun && catalogUpperSequence is null) return false;

        foreach (var existing in Items.OfType<MessageItemViewModel>())
        {
            if (!existing.IsUserMessage ||
                existing.IsPendingConfirmation ||
                existing.FormalHistorySequence < 0 ||
                !string.Equals(existing.RunId, item.RunId, StringComparison.Ordinal) ||
                !string.Equals(existing.TurnId, item.TurnId, StringComparison.Ordinal) ||
                !MatchesUserHistory(existing, item))
                continue;

            if (isActiveRun && (item.ImageInput is not null || existing.FormalHistorySequence >= item.Sequence))
                return true;
            if (catalogUpperSequence is { } upper &&
                (item.ImageInput is not null || existing.FormalHistorySequence > upper))
                return true;
        }

        return false;
    }

    private static bool MatchesUserHistory(MessageItemViewModel message, SessionHistoryItem item) =>
        item.ImageInput is { } input
            ? message.ImageInput?.Id == input.Id
            : message.ImageInput is null && message.Content == item.Text;

    /// <summary>
    ///     <para>
    ///         用正式用户历史原地替换匹配的待确认气泡：按图片输入身份或正文匹配最早的占位，在原位置替换容器，
    ///         不产生两条相同用户消息；占位已不在时间线时返回 false，由调用方按普通条目挂载。
    ///     </para>
    ///     <para>
    ///         Replaces the matching unconfirmed bubble in place with the recorded user history: the earliest
    ///         placeholder is matched by image input identity or body text and its container is swapped at the same
    ///         position, so no duplicate user message appears; returns false when the placeholder already left the
    ///         timeline so the caller mounts an ordinary item.
    ///     </para>
    /// </summary>
    private bool TryConfirmPendingUserMessage(MessageItemViewModel user, SessionHistoryItem item)
    {
        var index = _pendingUserMessages.FindIndex(pending => MatchesUserHistory(pending, item));
        if (index < 0) return false;
        var pendingItem = _pendingUserMessages[index];
        _pendingUserMessages.RemoveAt(index);
        if (ReferenceEquals(_pendingSendPlaceholder, pendingItem)) _pendingSendPlaceholder = null;
        ConfirmPendingDraft(pendingItem);
        OnPropertyChanged(nameof(ShowWaitingText));
        var position = Items.IndexOf(pendingItem);
        if (position < 0) return false;
        Items[position] = user;
        if (position > 0 && TimelineSortKey(Items[position - 1]) > TimelineSortKey(user)) _timelineNeedsSort = true;
        return true;
    }

    /// <summary>
    ///     <para>移除一条未确认的占位气泡：发送、打开、校验或排队失败时调用，不伪造已保存消息。</para>
    ///     <para>Removes one unconfirmed placeholder bubble: called when sending, opening, validation or queueing fails, never faking a saved message.</para>
    /// </summary>
    private void DiscardPendingUserMessage(MessageItemViewModel pending)
    {
        if (!_pendingUserMessages.Remove(pending)) return;
        if (ReferenceEquals(_pendingSendPlaceholder, pending)) _pendingSendPlaceholder = null;
        OnPropertyChanged(nameof(ShowWaitingText));
        Items.Remove(pending);
    }

    /// <summary>
    ///     <para>移除全部仍未确认的占位气泡：运行收尾时调用，之后不会再有实时用户历史为它们补写。</para>
    ///     <para>Removes every still-unconfirmed placeholder bubble: called at run end, after which no live user history will confirm them.</para>
    /// </summary>
    private void DiscardPendingUserMessages()
    {
        if (_pendingUserMessages.Count == 0) return;
        foreach (var pending in _pendingUserMessages) Items.Remove(pending);
        _pendingUserMessages.Clear();
        _pendingSendPlaceholder = null;
        OnPropertyChanged(nameof(ShowWaitingText));
    }

    /// <summary>
    ///     <para>
    ///         只用首个有可见首行的用户消息确定回退标题；较晚消息不覆盖它，宿主或事件给定的标题也不被改写。
    ///     </para>
    ///     <para>
    ///         Uses only the first user message with a visible first line to derive a fallback title; later messages
    ///         never overwrite it, and host- or event-provided titles are never rewritten.
    ///     </para>
    /// </summary>
    private void ApplyHistoryFallbackTitle(SessionHistoryItem item, long displaySequence, int recordIndex)
    {
        if (string.IsNullOrWhiteSpace(item.Text)) return;
        if (!_titleFromFallback && Title != "新对话") return;
        if (_titleSourcePosition is { } known &&
            !ConversationItemViewModel.IsEarlierLogPosition(displaySequence, recordIndex, known.Sequence,
                                                             known.RecordIndex))
            return;

        var preview = SessionTitlePreview.FirstLine(item.Text);
        if (preview.Length == 0) return;

        _titleSourcePosition = (displaySequence, recordIndex);
        _titleFromFallback   = true;
        Title                = preview;
    }

    private MessageItemViewModel NewHistoryMessage(SessionHistoryItem item, MessageRole role, long displaySequence,
                                                   int recordIndex)
    {
        var message = new MessageItemViewModel(new ConversationMessage(displaySequence, item.Id, role,
                                                                       item.Text ?? string.Empty,
                                                                       DateTimeOffset.Now,
                                                                       Reasoning : item.Reasoning))
        {
            TurnId                = item.TurnId,
            RunId                 = item.RunId,
            FormalHistorySequence = item.IsProjectedInput ? -1 : item.Sequence,
            ImageInput            = item.ImageInput,
            ReadImage = item.ImageInput is not null && ActiveContentDatabase is not null
                ? (image, token) => ReadContentImageAsync(item.SessionId, image, token)
                : item.ImageInput is not null && StoreDirectory is { } directory
                    ? (image, token) => SessionImageFiles.ReadAsync(directory, item.SessionId, image, token)
                    : null,
            ImageDraft = item.ImageInput is null ? null : ImageDraft,
            ReportImageError = ShowError
        };
        if (item.ContentRow is { HasReasoning: true } && ActiveContentDatabase is not null)
            message.DeferReasoning(() => ReadReasoningAsync(item));
        message.SetLogPosition(displaySequence, recordIndex);
        return message;
    }

    private async Task<byte[]> ReadContentImageAsync(string sessionId, UserImageAttachment image, CancellationToken token)
    {
        var generation = _historyGeneration;
        var catalog = _catalog ?? await OpenCatalogAsync(StoreDirectory!, sessionId)
                      ?? throw new InvalidOperationException("图片会话目录不可用。");
        if (generation != _historyGeneration || sessionId != Id) throw new OperationCanceledException(token);
        _catalog ??= catalog;
        if (!ReferenceEquals(_catalog, catalog)) catalog = _catalog;
        var bytes = await catalog.ReadContentImageAsync(image, token);
        if (generation != _historyGeneration || sessionId != Id || !ReferenceEquals(_catalog, catalog))
            throw new OperationCanceledException(token);
        return bytes;
    }

    private async Task<string?> ReadReasoningAsync(SessionHistoryItem item)
    {
        var generation = _historyGeneration;
        var token = _viewportCancellation?.Token ?? CancellationToken.None;
        try
        {
            var catalog = _catalog;
            if (catalog is null) return null;
            var result = await catalog.ReadContentReasoningAsync(item.Id, MaxPageBytes, token);
            if (token.IsCancellationRequested || generation != _historyGeneration || item.SessionId != Id ||
                !ReferenceEquals(catalog, _catalog)) return null;
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error)
        {
            if (generation == _historyGeneration) ShowError(error);
            return null;
        }
    }

    private async Task<string?> ReadToolArgumentsAsync(SessionHistoryCatalog catalog, SessionHistoryItem item)
    {
        var generation = _historyGeneration;
        var token = _viewportCancellation?.Token ?? CancellationToken.None;
        try
        {
            var result = await catalog.ReadContentToolArgumentsAsync(item.Id, MaxPageBytes, token);
            return generation == _historyGeneration && ReferenceEquals(_catalog, catalog) && !token.IsCancellationRequested
                ? result : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error)
        {
            if (generation == _historyGeneration) ShowError(error);
            return null;
        }
    }

    private ToolActivity NewToolActivity(SessionHistoryItem item, string key)
    {
        var succeeded = item.Succeeded == true && item.State != "UnknownResult";
        var status = item.State switch
        {
            "Pending" when item.ContentRow is not null => ToolActivityStatus.Running,
            "UnknownResult" => ToolActivityStatus.Unknown,
            "KnownNotStarted" => item.Approval?.Contains("den", StringComparison.OrdinalIgnoreCase) == true
                ? ToolActivityStatus.Denied
                : ToolActivityStatus.NotStarted,
            _ => succeeded ? ToolActivityStatus.Succeeded : ToolActivityStatus.Failed
        };
        return new ToolActivity(item.Sequence, key, item.ToolName ?? "tool", item.ArgumentsJson, status,
                                item.Text ?? item.Stdout,
                                item.NotStartedReason ??
                                item.PreparationError ?? (succeeded ? null : item.State),
                                DateTimeOffset.Now)
        {
            McpSourceTitle = McpSourceTitle(item.McpServerId, item.McpOriginalToolName, item.Capability, item.Summary)
        };
    }

    /// <summary>
    ///     <para>
    ///         工具卡的 MCP 来源标题：优先用显式登记的服务与工具名，否则仅对 MCP 调用能力按准备摘要解析；
    ///         其余调用为 null。展示文本一律经诊断脱敏。
    ///     </para>
    ///     <para>
    ///         The tool card's MCP source title: explicit server and tool names win, otherwise only the MCP call
    ///         capability parses the preparation summary; other calls yield null. Display text always passes the
    ///         diagnostic redaction.
    ///     </para>
    /// </summary>
    private string? McpSourceTitle(string? server, string? toolName, string? capability, string? summary) =>
        server is not null && toolName is not null
            ? ToolCallText.FormatMcpSourceTitle(server, toolName, _factory.Redact)
            : capability == ToolCapabilities.McpCall
                ? ToolCallText.GetMcpSourceTitle(summary, _factory.Redact)
                : null;

    /// <summary>
    ///     <para>按日志书序稳定排列时间线顶层项：过程组按组起点，消息按其日志位置。</para>
    ///     <para>
    ///         Stably orders timeline top-level entries by log order: groups by their earliest item, messages by
    ///         their own log position.
    ///     </para>
    /// </summary>
    internal void SortTimeline()
    {
        var ordered = Items.Select((item, position) => (Item: item, Key: TimelineSortKey(item), Position: position))
                           .OrderBy(entry => entry.Key)
                           .ThenBy(entry => entry.Position)
                           .Select(entry => entry.Item)
                           .ToList();
        // 窗口前插或补齐只新增条目：增量插入保留既有容器，阅读锚点、展开态和订阅都不被重建。
        // Window prepends and fills only add entries: incremental insertion keeps existing containers, so reading
        // anchors, expansion state, and subscriptions are never rebuilt.
        if (InsertOnly(ordered)) return;

        ConversationProjection.Synchronize(Items, ordered);
    }

    /// <summary>
    ///     <para>
    ///         目标顺序只由在既有序列中插入新条目组成时逐项插入并返回 true；需要重排、替换或移除时返回 false，
    ///         由调用方走整表同步。
    ///     </para>
    ///     <para>
    ///         Inserts new entries one by one and returns true when the target order is a pure insertion into the
    ///         existing sequence; returns false when reordering, replacement, or removal is needed so the caller syncs
    ///         the whole list.
    ///     </para>
    /// </summary>
    private bool InsertOnly(IReadOnlyList<ConversationItemViewModel> ordered)
    {
        var existing = Items.ToArray();
        var known = new HashSet<ConversationItemViewModel>(existing);
        var inserts = new List<(int Index, ConversationItemViewModel Item)>();
        var cursor = 0;
        for (var index = 0; index < ordered.Count; index++)
        {
            var item = ordered[index];
            if (cursor < existing.Length && ReferenceEquals(existing[cursor], item))
            {
                cursor++;
                continue;
            }

            if (known.Contains(item)) return false;
            inserts.Add((index, item));
        }

        if (cursor != existing.Length) return false;
        foreach (var (index, item) in inserts) Items.Insert(index, item);
        return true;
    }

    /// <summary>
    ///     <para>
    ///         顶层项的排序键：过程组直接用维护的组起点（不再扫描组内条目），消息取自身日志位置。
    ///     </para>
    ///     <para>
    ///         The timeline sort key: a process group reads its maintained run start (no scan of its items), while a
    ///         message uses its own log position.
    ///     </para>
    /// </summary>
    private static long TimelineSortKey(ConversationItemViewModel item) =>
        item is ProcessGroupItemViewModel group
            ? group.StartKey
            : ConversationItemViewModel.LogOrderKey(item.Seq, item.RecordIndex);

    /// <summary>
    ///     <para>
    ///         点击复制时现算本条回复的整轮文本：从时间线回溯到本轮过程组，收集组内序号不晚于本条的说明段
    ///         与本组之后、本条之前的回答段，按序号排序、空行连接；思考与工具活动不参与。
    ///     </para>
    ///     <para>
    ///         Computes the turn copy text for a reply at copy time: walks the timeline back to the run's process
    ///         group, collects process notes whose sequence is not after this reply plus answer segments between the
    ///         group and this reply, ordered by sequence and joined with blank lines; reasoning and tool activity
    ///         never participate.
    ///     </para>
    /// </summary>
    internal string GetTurnCopyText(MessageItemViewModel reply)
    {
        var segments = new List<(long Seq, string Text)> { (reply.Seq, reply.Content) };
        for (var index = Items.IndexOf(reply) - 1; index >= 0; index--)
        {
            if (Items[index] is MessageItemViewModel { IsInProcessGroup: false, IsAssistantMessage: true } answer)
            {
                segments.Add((answer.Seq, answer.Content));
                continue;
            }

            // 过程组即本轮起点；说明段按本条序号截止，其后落盘的段落不得并入更早回复的复制文本。
            if (Items[index] is ProcessGroupItemViewModel group)
                foreach (var item in group.Items)
                    if (item is MessageItemViewModel { HasProcessBody: true } note && (note.Seq, note.RecordIndex).CompareTo((reply.Seq, reply.RecordIndex)) <= 0)
                        segments.Add((note.Seq, note.Content));

            break;
        }

        return string.Join("\n\n", segments.OrderBy(segment => segment.Seq).Select(segment => segment.Text));
    }

    /// <summary>
    ///     <para>
    ///         异步计算整轮复制文本：时间线段沿用同步规则；目录中尚未挂载的更早记录按需读取、按序号去重并
    ///         应用截止序号。取消返回 null，超限或读取失败抛出；仅在完整成功时由调用方更新剪贴板。
    ///     </para>
    ///     <para>
    ///         Computes the turn copy text asynchronously: timeline segments keep the synchronous rules; earlier
    ///         unloaded records are read on demand from the catalog, deduplicated by sequence with the same cutoff.
    ///         Cancellation returns null while overflow or read failures throw; only full success lets the caller
    ///         touch the clipboard.
    ///     </para>
    /// </summary>
    /// <param name="reply">
    ///     <para>本轮截止回复条目。</para>
    ///     <para>The reply bounding this turn's copy.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>取消按需读取。</para>
    ///     <para>Cancels on-demand reads.</para>
    /// </param>
    /// <returns>
    ///     <para>完整复制文本；取消时为 null。</para>
    ///     <para>The complete copy text, or null on cancellation.</para>
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     <para>合并文本超过复制预算时抛出。</para>
    ///     <para>Thrown when the merged text exceeds the copy budget.</para>
    /// </exception>
    internal async Task<string?> GetTurnCopyTextAsync(MessageItemViewModel reply, CancellationToken cancellationToken)
    {
        // 已取消的请求不读取目录也不产生文本：调用方据此保留原剪贴板且不提示。
        // An already-cancelled request reads nothing and yields no text: the caller keeps the clipboard and stays silent.
        if (cancellationToken.IsCancellationRequested) return null;
        // 时间线段按（序号，批内位置）排序：同批多条记录保持日志书序，而不是回溯顺序。
        // Timeline segments sort by (sequence, in-batch position): multiple records of one batch keep log order
        // instead of the walk-back order.
        long bytes = 0;
        var count = 0;
        void AddSegment(List<(long Seq, int RecordIndex, string Text)> target, long seq, int recordIndex, string text)
        {
            bytes += Encoding.UTF8.GetByteCount(text) + (count++ == 0 ? 0 : 2);
            if (bytes > MaxTurnCopyBytes)
                throw new InvalidOperationException($"整轮复制超过 {MaxTurnCopyBytes:N0} 字节预算，未能复制。");
            target.Add((seq, recordIndex, text));
        }

        var segments = new List<(long Seq, int RecordIndex, string Text)>();
        var pending = new List<SessionContentUnflushedReplySegment>();
        void Collect(MessageItemViewModel message)
        {
            AddSegment(segments, message.Seq, message.RecordIndex, message.Content);
            if (ActiveContentDatabase is not null)
                pending.Add(new(message.Id, new(message.Seq, message.RecordIndex), message.TurnId ?? string.Empty,
                                message.RunId, message.IsInProcessGroup ? "process" : "final", message.Content));
        }
        Collect(reply);
        var mounted   = new HashSet<string>(StringComparer.Ordinal) { reply.Id };
        ProcessGroupItemViewModel? turnGroup = null;
        for (var index = Items.IndexOf(reply) - 1; index >= 0; index--)
        {
            if (cancellationToken.IsCancellationRequested) return null;
            if (Items[index] is MessageItemViewModel { IsInProcessGroup: false, IsAssistantMessage: true } answer)
            {
                if (reply.RunId is not null && answer.RunId != reply.RunId) break;
                Collect(answer);
                mounted.Add(answer.Id);
                continue;
            }

            // 过程组即本轮起点；说明段按本条序号截止，其后落盘的段落不得并入更早回复的复制文本。
            if (Items[index] is ProcessGroupItemViewModel group)
            {
                if (reply.RunId is not null && group.RunId != reply.RunId) break;
                turnGroup = group;
                foreach (var item in group.Items)
                {
                    if (cancellationToken.IsCancellationRequested) return null;
                    if (item is not MessageItemViewModel note) continue;
                    mounted.Add(note.Id);
                    if (note.HasProcessBody && note.Seq <= reply.Seq)
                        Collect(note);
                }
            }

            break;
        }

        var owner = reply.RunId ?? turnGroup?.RunId ?? reply.TurnId;
        if (owner is not null && reply.Seq >= 0 && _catalog is { } catalog)
        {
            var generation = _historyGeneration;
            try
            {
                var through = (reply.Seq, reply.RecordIndex);
                if (ActiveContentDatabase is not null && reply.TurnId is { } turn && Id is not null)
                {
                    var text = await catalog.ReadContentTurnCopyAsync(turn, reply.RunId, through, pending, cancellationToken);
                    return generation == _historyGeneration && ReferenceEquals(catalog, _catalog) &&
                           !cancellationToken.IsCancellationRequested ? text : null;
                }
                var complete = await catalog.VisitReplySegmentsAsync(owner, through, mounted,
                    (seq, index, body) => AddSegment(segments, seq, index, body), cancellationToken);
                if (!complete || generation != _historyGeneration || !ReferenceEquals(catalog, _catalog)) return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        if (cancellationToken.IsCancellationRequested) return null;
        return string.Join("\n\n", segments.OrderBy(segment => segment.Seq).ThenBy(segment => segment.RecordIndex)
                                          .Select(segment => segment.Text));
    }

    private void StopStream()
    {
        if (_stream is null) return;

        var stream = _stream;
        stream.MarkInterrupted();
        _stream = null;
        if (FindStreamOwner(stream, out _) is { } owner) EnsureUnpersistedGroupAnchored(owner);
    }

    private ProcessGroupItemViewModel EnsureProcessGroup(string runId, long sequence, int recordIndex)
    {
        if (_processGroups.TryGetValue(runId, out var existing))
        {
            var previousKey = existing.StartKey;
            if (sequence >= 0)
            {
                existing.AlignStart(sequence, recordIndex);
                ClearRunAnchorIfMatches(runId);
            }
            if (existing.StartKey != previousKey) _timelineNeedsSort = true;
            return existing;
        }

        var group = new ProcessGroupItemViewModel(sequence, runId, _runLabels.GetValueOrDefault(runId),
                                                  IsRunning && runId == _activeRunId)
        {
            ExpansionChanged = OnGroupExpansionChanged
        };
        if (sequence >= 0)
        {
            group.AlignStart(sequence, recordIndex);
            ClearRunAnchorIfMatches(runId);
        }
        else if (TryGetRunAnchor(runId, out var runAnchor))
        {
            AnchorUnpersistedGroup(group, runAnchor.Sequence, runAnchor.RecordIndex, fromRun: true);
        }
        else if (LatestLocatedPosition() is { } fallbackAnchor)
        {
            AnchorUnpersistedGroup(group, fallbackAnchor.Sequence, fallbackAnchor.RecordIndex, fromRun: false);
        }
        // 窗口淘汰前记住的展开选择在重新挂载时沿用。
        // The expansion choice remembered before window eviction applies again when the group remounts.
        if (_expandedRuns.TryGetValue(runId, out var expanded) && expanded) group.RestoreExpansion(true);
        _processGroups.Add(runId, group);
        if (Items.Count > 0 && TimelineSortKey(Items[^1]) > group.StartKey) _timelineNeedsSort = true;
        Items.Add(group);
        return group;
    }

    /// <summary>
    ///     <para>
    ///         登记同 Run 用户消息的真实日志位置作为该 Run 未落盘过程组的显示锚点；若过程组在用户历史到达前已
    ///         创建且尚未绑定同 Run 锚点，立即同步其显示锚点以保持在所属用户消息之后。
    ///     </para>
    ///     <para>
    ///         Records the true log position of a run's user message as the display anchor for its unpersisted process
    ///         group; if the group was created before its user history arrived without a run anchor, updates its anchor
    ///         immediately so it stays after its user message.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         历史路径不为已完成轮次新建锚点，只校正同一个活动 Run 的已有锚点：实时路径仅发布 history 记录，
    ///         推导的批内位置小于目录跳过 audit 记录后的真实位置，目录重载必须把锚点校正到真实位置；较早记录、
    ///         其他 Run 的历史前插与已完成轮次都不得新建或改写当前活动锚点。
    ///     </para>
    ///     <para>
    ///         The history path never creates an anchor for finished turns and only corrects an existing anchor of the
    ///         same active run: the live path publishes history records alone, so its derived in-batch position is below
    ///         the catalog's real position that skips audit records, and a catalog reload must correct the anchor to it;
    ///         earlier records, other runs' prepends and finished turns never create or rewrite the active anchor.
    ///     </para>
    /// </remarks>
    private void RecordRunAnchor(string? runId, long sequence, int recordIndex, bool live)
    {
        if (runId is null || sequence < 0) return;

        if (_processGroups.TryGetValue(runId, out var existingGroup))
        {
            if (existingGroup.Seq >= 0) return;

            // 目录重载可能给出同一批次的真实批内位置（例如跳过前面的 audit 记录后 RecordIndex 更大）；
            // 同步更新锚点，避免未落盘过程组排到所属用户消息之前。
            var needsCatalogRecordIndexSync = existingGroup.HasRunAnchor &&
                                              existingGroup.DisplayAnchor is { } currentAnchor &&
                                              currentAnchor.Sequence == sequence &&
                                              recordIndex > currentAnchor.RecordIndex;
            if (existingGroup.HasRunAnchor && !needsCatalogRecordIndexSync) return;

            AnchorUnpersistedGroup(existingGroup, sequence, recordIndex, fromRun: true);
            _timelineNeedsSort = true;
            return;
        }

        // 历史已完成轮次不会新建锚点；目录重载只把同一活动 Run 的已有锚点校正到更晚的真实位置。
        // Finished turns never create anchors; a reload only moves the same active run's anchor to a later real position.
        if (!live)
        {
            if (_activeRunAnchor is { } reloaded &&
                string.Equals(reloaded.RunId, runId, StringComparison.Ordinal) &&
                ConversationItemViewModel.CompareLogPosition(sequence, recordIndex, reloaded.Sequence, reloaded.RecordIndex) > 0)
                _activeRunAnchor = (runId, sequence, recordIndex);
            return;
        }

        if (_activeRunAnchor is { } known && string.Equals(known.RunId, runId, StringComparison.Ordinal))
        {
            if (ConversationItemViewModel.CompareLogPosition(sequence, recordIndex, known.Sequence, known.RecordIndex) > 0)
                _activeRunAnchor = (runId, sequence, recordIndex);
        }
        else
        {
            _activeRunAnchor = (runId, sequence, recordIndex);
        }
    }

    private bool TryGetRunAnchor(string runId, out (long Sequence, int RecordIndex) position)
    {
        if (_activeRunAnchor is { } anchor && string.Equals(anchor.RunId, runId, StringComparison.Ordinal))
        {
            position = (anchor.Sequence, anchor.RecordIndex);
            return true;
        }

        position = default;
        return false;
    }

    private void ClearRunAnchorIfMatches(string? runId)
    {
        if (runId is not null &&
            _activeRunAnchor is { } anchor &&
            string.Equals(anchor.RunId, runId, StringComparison.Ordinal))
            _activeRunAnchor = null;
    }

    /// <summary>
    ///     <para>
    ///         确保结束或中断时仍无正式日志记录的过程组持有稳定显示锚点，不以负序号默认值落到后续轮次之后。
    ///     </para>
    ///     <para>
    ///         Ensures a process group finishing or interrupting without recorded history holds a stable display anchor
    ///         instead of falling behind later turns via the unlocated placeholder key.
    ///     </para>
    /// </summary>
    private void EnsureUnpersistedGroupAnchored(ProcessGroupItemViewModel group)
    {
        if (group.Seq >= 0 || group.HasDisplayAnchor) return;

        if (TryGetRunAnchor(group.RunId, out var runAnchor))
        {
            AnchorUnpersistedGroup(group, runAnchor.Sequence, runAnchor.RecordIndex, fromRun: true);
            return;
        }

        if (LatestLocatedPosition(group) is { } preceding)
        {
            AnchorUnpersistedGroup(group, preceding.Sequence, preceding.RecordIndex, fromRun: false);
            return;
        }

        // 时间线此前尚无任何正式记录：落在首批正式记录之前的预留子位，避免被后续新轮次插到前面。
        AnchorUnpersistedGroup(group, -1, 0, fromRun: false);
    }

    private void AnchorUnpersistedGroup(ProcessGroupItemViewModel group, long sequence, int recordIndex, bool fromRun)
    {
        var subOrder = NextAnchorSubOrder(sequence, recordIndex, group);
        group.SetDisplayAnchor(sequence, recordIndex, subOrder, fromRun);
    }

    private int NextAnchorSubOrder(long sequence, int recordIndex, ProcessGroupItemViewModel? exclude = null)
    {
        var maxSubOrder = 0;
        foreach (var item in Items)
            if (item is ProcessGroupItemViewModel other &&
                !ReferenceEquals(other, exclude) &&
                other.DisplayAnchor is { } anchor &&
                anchor.Sequence == sequence &&
                anchor.RecordIndex == recordIndex &&
                anchor.SubOrder > maxSubOrder)
                maxSubOrder = anchor.SubOrder;
        return maxSubOrder + 1;
    }

    private (long Sequence, int RecordIndex)? LatestLocatedPosition(ProcessGroupItemViewModel? stopBefore = null)
    {
        (long Sequence, int RecordIndex)? latest = null;
        if (stopBefore is null && _windowLast is { } windowLast) Consider(windowLast.Sequence, windowLast.RecordIndex);
        foreach (var item in Items)
        {
            if (stopBefore is not null && ReferenceEquals(item, stopBefore)) break;
            if (item is ProcessGroupItemViewModel group)
            {
                Consider(group.Seq, group.RecordIndex);
                foreach (var child in group.Items) Consider(child.Seq, child.RecordIndex);
            }
            else
            {
                Consider(item.Seq, item.RecordIndex);
            }
        }

        return latest;

        void Consider(long sequence, int recordIndex)
        {
            if (sequence < 0) return;
            if (latest is null ||
                ConversationItemViewModel.CompareLogPosition(sequence, recordIndex, latest.Value.Sequence,
                                                             latest.Value.RecordIndex) > 0)
                latest = (sequence, recordIndex);
        }
    }

    private void Respond(string? id, ApprovalResolution resolution)
    {
        if (id is null || _approval is not { } approval || approval.Id != id) return;
        if (resolution.Kind == ApprovalResolutionKind.Granted &&
            (resolution.Scope is not { } scope || !approval.AllowedScopes.Contains(scope) ||
             (approval.Level == PermissionLevel.Level3 && scope != GrantScope.SingleOperation))) return;
        _runtime?.Approvals.Respond(id, resolution);
    }

    internal void ReportPreviewFailure(string id, Exception exception)
    {
        if (_approval is { IsExternalCall: true, IsImageObservation: true } approval && approval.Id == id)
            Respond(id, ApprovalResolution.Unavailable("The MCP image preview could not be displayed."));
        else ShowError(exception);
    }

    private bool IsCurrentApproval(string? id) => id is not null && _approval?.Id == id;

    private bool IsAllowedScope(string? id, GrantScope scope) => IsCurrentApproval(id) &&
                                                                 _approval!.AllowedScopes.Contains(scope) &&
                                                                 (_approval.Level != PermissionLevel.Level3 ||
                                                                  scope           == GrantScope.SingleOperation);

    private static string BackendIdentity(PermissionLevel level) => level switch
    {
        PermissionLevel.Level1 or PermissionLevel.Level2 => "执行后端：WindowsSandbox",
        PermissionLevel.Level3                           => "执行后端：HostProcess（无 OS 隔离，仅单次）",
        _                                                => "执行后端：未知（拒绝）"
    };

    private async Task ConfirmPermissionMigrationAsync()
    {
        if (_factory.AdmissionsClosed || IsRunning || _opening || _changing || _deleteMutationPending)
            throw new InvalidOperationException("请先停止当前运行或切换，再确认权限迁移。");
        _changing = true;
        OnPropertyChanged(nameof(CanChangeModel));
        OnPropertyChanged(nameof(CanDeleteArchived));
        OnPropertyChanged(nameof(CanConfirmPermissionMigration));
        PermissionMigrationError = string.Empty;
        var displayedSummary = PermissionMigrationSummary;
        try
        {
            if (Id is null) throw new InvalidOperationException("当前没有待迁移的历史会话。");
            if (_runtime is null)
            {
                _opening             = true;
                _openingCancellation = new CancellationTokenSource();
                OnPropertyChanged(nameof(CanConfigure));
                OnPropertyChanged(nameof(CanChooseWorkspace));
                try
                {
                    await EnsureMetadataLoadedAsync();
                    await OpenRuntimeAsync(false);
                }
                finally
                {
                    _opening = false;
                    _openingCancellation?.Dispose();
                    _openingCancellation = null;
                    OnPropertyChanged(nameof(CanConfigure));
                    OnPropertyChanged(nameof(CanChooseWorkspace));
                    NotifyWorkspaceRepairState();
                }
            }

            UserConfig config;
            try
            {
                config = await _factory.LoadUserConfigAsync(CancellationToken.None);
            }
            catch
            {
                ApplyPermissionMigrationSummary(string.Empty);
                throw;
            }

            var currentSummary = PermissionSettingsViewModel.BuildMigrationSummary(config);
            ApplyPermissionMigrationSummary(currentSummary);
            if (config.Settings?.Permissions?.PendingMigration == true)
                throw new InvalidOperationException("请先在设置中确认权限配置迁移，再确认旧会话迁移。");
            if (!string.Equals(displayedSummary, currentSummary, StringComparison.Ordinal))
                throw new InvalidOperationException("可信权限配置说明已更新，请检查当前说明后再次确认。");
            var mode = await _runtime!.ConfirmPermissionMigrationAsync(PermissionMode, CancellationToken.None);
            SetPermissionMode(mode, false);
            _permissionMigrationPending = false;
            OnPropertyChanged(nameof(PermissionMigrationPending));
            Status = "会话权限迁移已确认";
            UpdateNotices();
        }
        finally
        {
            _changing = false;
            OnPropertyChanged(nameof(CanChangeModel));
            OnPropertyChanged(nameof(CanDeleteArchived));
            OnPropertyChanged(nameof(CanConfirmPermissionMigration));
        }
    }

    private void UpdateNotices()
    {
        if (_runtime is null) return;
        var host = _runtime.Host;
        Notice = string.Join('\n', new[]
        {
            host.PersistenceWarning is { } warning ? $"本次未可靠保存：{warning}" : null,
            _runError,
            _imageObservationNotice,
            host.DisplayWarning, host.InspectionPendingNote, _cancellationError,
            host.Session.PermissionMigrationPending
                ? "旧会话权限迁移待确认；确认前模型工具全部阻断，请先检查下方迁移提示。"
                : null,
            host.Session.Amendments.Any(item => item.CanonicalMessageIndex is null)
                ? "有已保存但未生效的补充；重启不会自动发送。"
                : null,
            // 诊断行数不设上限会把输入区挤出窗口：超过五行时只列前五行并注明其余数量。
            _mcpDiagnostics.Count switch
            {
                0 => null,
                <= MaximumMcpDiagnosticLines => string.Join('\n', _mcpDiagnostics),
                _ => string.Join('\n', _mcpDiagnostics.Take(MaximumMcpDiagnosticLines)) +
                     $"\n（另有 {_mcpDiagnostics.Count - MaximumMcpDiagnosticLines} 条 MCP 诊断未显示）"
            }
        }.Where(value => !string.IsNullOrEmpty(value)));
        OnPropertyChanged(nameof(InspectionPending));
        OnPropertyChanged(nameof(PermissionMigrationPending));
    }

    /// <summary>
    ///     <para>
    ///         展示界面或辅助操作的脱敏错误提示；不清除正在进行的模型请求观测与计时，运行中也不把底栏进度覆盖
    ///         为“操作失败”。
    ///     </para>
    ///     <para>
    ///         Shows a redacted notice for UI or auxiliary failures without clearing in-flight model-request tracking or
    ///         overwriting active run status with a generic failure label.
    ///     </para>
    /// </summary>
    public void ShowError(Exception exception)
    {
        Notice = _factory.Redact(exception.Message);
        if (!IsRunning && _activeModelRequest is null) Status = "操作失败";
    }
}

/// <summary>
///     <para>用户配置中已声明的模型选项；不触发在线发现。</para>
///     <para>A model declared in user configuration; selecting it never triggers online discovery.</para>
/// </summary>
public sealed record ModelChoice(
    string                               ProfileName,
    string                               ModelId,
    string?                              DisplayName   = null,
    IReadOnlyList<ModelReasoningEffort>? Efforts       = null,
    ModelReasoningEffort?                DefaultEffort = null)
{
    public string Label => DisplayName ?? ModelId;
    internal bool SupportsImageInput { get; init; }
}
