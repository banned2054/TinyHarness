using Avalonia.Threading;
using System.Collections.ObjectModel;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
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
    /// <summary>
    ///     <para>会话提示里最多并列的外部 MCP 诊断行数；超出部分只注明数量。</para>
    ///     <para>
    ///         The maximum number of external MCP diagnostic lines listed side by side in the session notice; the rest
    ///         are only counted.
    ///     </para>
    /// </summary>
    private const int MaximumMcpDiagnosticLines = 5;

    private readonly Func<Action, ValueTask>                       _dispatch;
    private readonly DesktopSessionFactory                         _factory;
    private readonly HashSet<string>                               _historyIds = new(StringComparer.Ordinal);
    private readonly DesktopSessionManager                         _manager;
    private readonly Dictionary<string, ProcessGroupItemViewModel> _processGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string>                    _runLabels     = new(StringComparer.Ordinal);
    private readonly StreamingEventBatcher                         _streamingEvents;
    private readonly Dictionary<string, ToolActivityItemViewModel> _tools = new(StringComparer.Ordinal);
    private readonly List<string>                                  _mcpDiagnostics = new();
    private          string?                                       _activeRunId;
    private          DesktopApproval?                              _approval;
    private          bool                                          _archiveMutationPending;
    private          bool                                          _deleteMutationPending;
    private          string?                                       _cancellationError;
    private          bool                                          _changing;
    private          Task?                                         _completion;
    private          bool                                          _consumeDraftWhenPasteSettles;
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
    private          SessionHistoryCursor?                         _historyCursor;
    private          Task?                                         _historyLoad;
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
    private          long?                                         _submittedDraftRevision;
    private          (Guid Id, long Revision)?                     _submittedImageDraft;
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
        SendCommand            = new AsyncCommand(SendAsync, ShowError) { Enabled = () => ImageDraft.CanSend };
        ImageDraft.Changed += OnImageDraftChanged;
        LoadHistoryCommand     = new AsyncCommand(LoadHistoryAsync, ShowError);
        CancelCommand          = new RelayCommand(CancelRun);
        PauseCommand = new RelayCommand(() =>
        {
            if (_runtime?.Host.RequestPause() == true) Status = "已请求暂停";
        });
        ResumeCommand = new RelayCommand(() => _runtime?.Host.ResumeRun());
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
    }

    public string? Id { get; private set; }

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value)) return;
            if (value) HasUnreadCompletion = false;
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
    public ObservableCollection<string>                    WorkItems { get; } = [];
    public Task                                            Completion => _completion ?? Task.CompletedTask;
    public IReadOnlyList<ModelChoice>                      ModelOptions { get; init; } = [];
    public AsyncCommand                                    SendCommand { get; }
    public AsyncCommand                                    LoadHistoryCommand { get; }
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
            _consumeDraftWhenPasteSettles = false;
            OnPropertyChanged(nameof(Draft));
        }
        else if (_consumeDraftWhenPasteSettles && !ImageDraft.HasPendingPaste)
        {
            ConfirmDraftConsumption(_draftRevision);
            return;
        }
        SendCommand.RefreshCanExecute();
        OnPropertyChanged(nameof(ImageSendHint));
    }

    /// <summary>
    ///     <para>消费已确认的草稿版本，等待进行中的粘贴完成以保留原选区。</para>
    ///     <para>Consumes the confirmed draft revision after in-flight pastes settle, keeping their selection valid.</para>
    /// </summary>
    private void ConfirmDraftConsumption(long revision)
    {
        if (_draftRevision != revision) return;
        _consumeDraftWhenPasteSettles = ImageDraft.HasPendingPaste;
        if (!_consumeDraftWhenPasteSettles) Draft = string.Empty;
    }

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

    public bool HasMoreHistory    => _historyCursor is not null;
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
    ///     <para>只读加载一个有界历史页；不创建宿主或取得 writer 锁。</para>
    ///     <para>Reads one bounded history page without creating a host or acquiring a writer lock.</para>
    /// </summary>
    public async Task LoadHistoryAsync()
    {
        if (Id is null || StoreDirectory is null || (_historyLoaded && _historyCursor is null)) return;
        if (!_historyLoaded)
        {
            var stored = await SessionStoreReader.ReadAsync(StoreDirectory, Id, CancellationToken.None);
            if (stored is not null)
            {
                _savedSelection = stored.ModelSelection;
                _historicalIdentity = stored.Model;
                _permissionMigrationPending = stored.PermissionMigration is null &&
                                              PermissionSelectionMigration
                                                 .Evaluate(stored.PermissionSelection is not null,
                                                           stored.PermissionSelectionV2 is not null,
                                                           stored.Turns.Any(turn => turn.Runs.Count > 0)) ==
                                              PermissionSelectionMigrationStatus.MigrationPending;
                OnPropertyChanged(nameof(PermissionMigrationPending));
                var needsMigrationSummary = _permissionMigrationPending && PermissionMigrationSummary.Length == 0;
                if (needsMigrationSummary || (_savedSelection?.Model ?? _historicalIdentity) is not null)
                    try
                    {
                        var imageConfig = _imageConfig;
                        var config = await _factory.LoadUserConfigAsync(CancellationToken.None);
                        if (ReferenceEquals(imageConfig, _imageConfig)) ApplyImageConfig(config);
                        if (needsMigrationSummary)
                            PermissionMigrationSummary = PermissionSettingsViewModel.BuildMigrationSummary(config);
                    }
                    catch (Exception exception)
                    {
                        if (needsMigrationSummary)
                            PermissionMigrationError = _factory.Redact(exception.Message);
                    }

                if (stored.PermissionSelectionV2 is { } selectionV2)
                {
                    SetPermissionMode(selectionV2.ApprovalMode, false);
                }
                else if (stored.PermissionSelection is { } legacy)
                {
                    SetPermissionMode(SessionApprovalMode.HumanApproval, false);
                    _storedPermissionLabel = null;
                    OnPropertyChanged(nameof(PermissionPickerLabel));
                }

                _runError = _factory.Redact(stored.Turns.LastOrDefault()?.Runs.LastOrDefault()?.Error ?? string.Empty);
                foreach (var observation in stored.ImageObservations)
                foreach (var group in observation.Images.GroupBy(image => image.InputId))
                    ApplyImageObservation(new ImageObservationUpdate(group.Key, observation.Status, string.Empty,
                                                                      group.Select(image => image.ImageId).ToArray()));
                foreach (var run in stored.Turns.SelectMany(turn => turn.Runs))
                {
                    var selection =
                        stored.ModelSelections.FirstOrDefault(item => item.Revision == run.ModelSelectionRevision);
                    _runLabels[run.Id] =
                        selection is null ? $"{stored.Model?.ModelId} · 强度未记录" : SelectionLabel(selection);
                }

                NotifyModelSelection();
            }
        }

        var page = await new SessionHistoryReader().ReadPageAsync(StoreDirectory, Id, 200, _historyCursor,
                                                                  CancellationToken.None);
        // 正序向后分页：后续页是追加，不是向前补入，不需要按逆序 prepend 重排。
        ApplyHistoryBatch(page.Items);
        _historyCursor = page.NextCursor;
        _historyLoaded = true;
        if (!string.IsNullOrEmpty(_runError) || page.Warning is not null)
            Notice = string.Join('\n', new[] { _runError, page.Warning }.Where(value => !string.IsNullOrEmpty(value)));
        OnPropertyChanged(nameof(HasMoreHistory));
    }

    public Task EnsureHistoryLoadedAsync() => _historyLoad ??= LoadHistoryAsync();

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
    ///     <para>捕获本页草稿和版本后发送；运行中输入走 Core 补充入口，完成只消费原始草稿。</para>
    ///     <para>
    ///         Captures this page's draft and revision before sending; active input uses Core amendments and consumes only
    ///         that draft.
    ///     </para>
    /// </summary>
    public async Task SendAsync()
    {
        if (_deleteMutationPending) throw new InvalidOperationException("正在删除会话，请稍后重试。");
        if (_changing) throw new InvalidOperationException("正在切换模型，请稍后发送。");
        if (_archiveMutationPending) throw new InvalidOperationException("正在保存会话归档状态，请稍后发送。");
        var images = ImageDraft.Freeze();
        var text = Draft;
        if (string.IsNullOrWhiteSpace(text)) return;
        var revision = _draftRevision;
        CloseComposerMenus();
        if (IsRunning)
        {
            if (_runtime is null) throw new InvalidOperationException("会话正在打开，请稍后发送补充。");
            if (images is null)
                await _runtime.Host.QueueAmendmentAsync(text, CancellationToken.None);
            else
            {
                var availability = _runtime.Host.GetImageInputAvailability(isAmendment: true);
                if (!availability.IsAvailable)
                    throw new InvalidOperationException(_factory.Redact(availability.Message));
                await _runtime.Host.QueueAmendmentAsync(images, CancellationToken.None);
            }
            RecordActivity();
            ConfirmDraftConsumption(revision);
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

        _cancellationError = null;
        RecordActivity();
        IsRunning = true;
        try
        {
            if (_runtime is null)
            {
                _opening             = true;
                _openingCancellation = new CancellationTokenSource();
                OnPropertyChanged(nameof(CanConfigure));
                OnPropertyChanged(nameof(CanChooseWorkspace));
                // 必须先完成历史读取，避免实时条目插在未加载的旧记录之前。
                await EnsureHistoryLoadedAsync();
                if (images is not null)
                    await EnsureUnopenedImageRouteAsync(_openingCancellation.Token);
                while (HasMoreHistory) await LoadHistoryAsync();
                await OpenRuntimeAsync(false);
            }

            // 恢复目标失效时宿主未绑定：拒绝发送，保留草稿等待显式选择。
            _submittedDraftRevision = images is null ? revision : null;
            _submittedImageDraft = images is null ? null : (images.Input.Id, revision);
            _runError               = null;
            // 外部 MCP 诊断只保留最近一次发送的运行：新运行开始时清空，旧运行被跳过的原因不再提示。
            _mcpDiagnostics.Clear();
            _imageObservationNotice = null;
            UpdateNotices();
            _completion = CompleteRunAsync(images is null ? _runtime!.SubmitAsync(text) : _runtime!.SubmitAsync(images));
        }
        catch
        {
            IsRunning = false;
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
            if (_runtime?.Cancel() == true) Status = "取消中，等待清理和保存";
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
        try
        {
            SessionRun run;
            try
            {
                run = await execution;
            }
            finally
            {
                await _streamingEvents.FlushAsync();
            }

            if (_submittedImageDraft is { } submitted &&
                _runtime?.Host.Session.Turns.LastOrDefault()?.ImageInput?.Input.Id == submitted.Id)
                ConfirmDraftConsumption(submitted.Revision);
            _runError = run.Result?.Error is { } error ? _factory.Redact(error) : null;
            DesktopLifecycleDiagnostics.Record("turn-completed-" + run.Result?.Status);
            RecordActivity();
            Status = run.Result?.Status.ToString() ?? "运行结束";
            WorkItems.Clear();
            foreach (var item in _runtime!.Host.Session.WorkItems)
                WorkItems.Add($"[{item.Status}] {item.DisplayTitle}");
            UpdateNotices();
        }
        catch (Exception exception)
        {
            DesktopLifecycleDiagnostics.Record("turn-completion-failed", exception);
            ShowError(exception);
        }
        finally
        {
            _streamingEvents.ResetAfterCompletion();
            if (!IsSelected) HasUnreadCompletion = true;
            StopStream();
            if (_activeRunId is { } runId && _processGroups.TryGetValue(runId, out var group)) group.Complete();
            _activeRunId = null;
            _submittedImageDraft = null;
            IsRunning    = false;
            NotifyModelSelection();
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
            if (approval is not null) Status = "等待审批";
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
                EnsureStream(update.RunId).AppendText(update.Text);
                break;
            case "reasoning" when !string.IsNullOrEmpty(update.Text) :
                EnsureStream(update.RunId).AppendReasoning(update.Text);
                break;
            case "state" when update.RunId is { } runId :
                _activeRunId = runId;
                var submittedRevision = _submittedDraftRevision;
                _submittedDraftRevision = null;
                if (submittedRevision is { } submitted) ConfirmDraftConsumption(submitted);
                if (!_runLabels.ContainsKey(runId) && _runtime?.Host.Session.ModelSelection is { } selection)
                {
                    _runLabels[runId] = SelectionLabel(selection);
                    NotifyModelSelection();
                }

                Status = update.Text ?? "运行中";
                OnPropertyChanged(nameof(ImageSendHint));
                break;
            case "state" : Status = update.Text ?? "运行中"; break;
            case "error" :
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
                if (!string.IsNullOrWhiteSpace(observation.Message))
                {
                    _imageObservationNotice = observation.Message;
                    UpdateNotices();
                }
                break;
        }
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
    ///     </para>
    ///     <para>
    ///         Merges one history record in original log order (batch sequence and record position) for tests and
    ///         single-item backfill; the history path never consumes the live stream.
    ///     </para>
    /// </summary>
    internal void ApplyHistory(SessionHistoryItem item, bool isPrepend = false) =>
        ApplyHistoryCore(item, isPrepend, false);

    /// <summary>
    ///     <para>实时历史事件：只有匹配当前活动 Run 的条目才允许消费临时流，其他来源按历史归并处理。</para>
    ///     <para>
    ///         A live history event: only an item matching the active run may consume the temporary stream; any
    ///         other source merges as history.
    ///     </para>
    /// </summary>
    private void ApplyLiveHistory(SessionHistoryItem item, string? eventRunId)
    {
        var targetRunId = item.RunId ?? eventRunId ?? item.TurnId;
        ApplyHistoryCore(item, false, _activeRunId is not null && targetRunId == _activeRunId);
    }

    private void ApplyHistoryCore(SessionHistoryItem item, bool isPrepend, bool consumeStream)
    {
        if (!_historyIds.Add(item.Id)) return;
        var recordIndex = NextRecordIndex(item.Sequence);
        if (_historyBatchOpen)
        {
            ApplyHistoryRecord(item, recordIndex, isPrepend, consumeStream);
            return;
        }

        // 批外单条归并同样进入一次微批：尾部整理乱序、分段与顶层排序，避免半途状态残留在组上。
        _historyBatchOpen = true;
        try
        {
            ApplyHistoryRecord(item, recordIndex, isPrepend, consumeStream);
        }
        finally
        {
            _historyBatchOpen = false;
            CompleteHistoryBatch();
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

    private void ApplyHistoryRecord(SessionHistoryItem item, int recordIndex, bool isPrepend, bool consumeStream)
    {
        // 只有匹配当前活动请求的实时事件才可消费待确认的图片草稿；历史重放不得清空或消费当前草稿。
        if (consumeStream &&
            item.ImageInput is { } input &&
            _submittedImageDraft is { } submitted &&
            submitted.Id == input.Id)
        {
            _submittedImageDraft = null;
            ConfirmDraftConsumption(submitted.Revision);
        }

        if (item.Kind == SessionHistoryKind.User)
        {
            var user = NewHistoryMessage(item, MessageRole.User, recordIndex);
            if (item.ImageInput is { } imageInput) UpdateImageObservationHint(user, imageInput);
            ApplyHistoryFallbackTitle(item, recordIndex);
            InsertTopLevel(user, isPrepend);
            return;
        }

        if (item.Kind is SessionHistoryKind.Process or SessionHistoryKind.Final)
        {
            var message = NewHistoryMessage(item, MessageRole.Assistant, recordIndex);
            var stream  = consumeStream ? _stream : null;
            if (stream is not null) message.PreserveReasoningExpansion(stream);
            if (item.Kind == SessionHistoryKind.Process)
            {
                message.MarkInProcessGroup();
                var group = EnsureProcessGroup(item.RunId ?? item.TurnId, item.Sequence, recordIndex);
                ReplaceStream(group, message, stream);
                return;
            }

            var finalGroup = EnsureProcessGroup(item.RunId ?? item.TurnId, item.Sequence, recordIndex);
            ReplaceStream(finalGroup, message.GetProcessReasoningProjection(), stream);
            message.TurnCopyTextSource = () => GetTurnCopyText(message);
            InsertTopLevel(message, isPrepend);
            return;
        }

        if (item.Kind != SessionHistoryKind.Tool) return;
        var key = $"{item.RunId}:{item.InvocationId ?? item.CallId}";
        if (_tools.TryGetValue(key, out var existing))
        {
            // 展示位置取最早调用事实，结算只接受较晚事实：二者互不覆盖。
            var moved   = existing.MoveToEarliest(item.Sequence, recordIndex);
            var settled = ExistingLaterFact(item, recordIndex, existing);
            if (!moved && !settled) return;

            if (settled) existing.Settle(NewToolActivity(item, key), recordIndex);
            if (moved)
            {
                _timelineNeedsSort = true;
                if (_processGroups.TryGetValue(item.RunId ?? item.TurnId, out var owner))
                    owner.AlignStart(item.Sequence, recordIndex);
                MarkGroupForSort(existing);
            }

            return;
        }

        var activity = NewToolActivity(item, key);
        var tool     = new ToolActivityItemViewModel(activity);
        tool.SetLogPosition(item.Sequence, recordIndex);
        _tools.Add(key, tool);
        tool.MarkInProcessGroup();
        var processGroup = EnsureProcessGroup(item.RunId ?? item.TurnId, item.Sequence, recordIndex);
        BeginGroupBatch(processGroup);
        processGroup.Items.Add(tool);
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
        Items.Add(item);
        // 批内不在逐条记录排序：登记本次插入可能改变顶层顺序，由批次收尾统一整理一次。
        if (isPrepend) _timelineNeedsSort = true;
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
    private void ApplyHistoryFallbackTitle(SessionHistoryItem item, int recordIndex)
    {
        if (string.IsNullOrWhiteSpace(item.Text)) return;
        if (!_titleFromFallback && Title != "新对话") return;
        if (_titleSourcePosition is { } known &&
            !ConversationItemViewModel.IsEarlierLogPosition(item.Sequence, recordIndex, known.Sequence,
                                                             known.RecordIndex))
            return;

        var preview = SessionTitlePreview.FirstLine(item.Text);
        if (preview.Length == 0) return;

        _titleSourcePosition = (item.Sequence, recordIndex);
        _titleFromFallback   = true;
        Title                = preview;
    }

    private MessageItemViewModel NewHistoryMessage(SessionHistoryItem item, MessageRole role, int recordIndex)
    {
        var message = new MessageItemViewModel(new ConversationMessage(item.Sequence, item.Id, role,
                                                                       item.Text ?? string.Empty,
                                                                       DateTimeOffset.Now,
                                                                       Reasoning : item.Reasoning))
        {
            ImageInput = item.ImageInput,
            ReadImage = item.ImageInput is not null && StoreDirectory is { } directory
                ? (image, token) => SessionImageFiles.ReadAsync(directory, item.SessionId, image, token)
                : null,
            ImageDraft = item.ImageInput is null ? null : ImageDraft,
            ReportImageError = ShowError
        };
        message.SetLogPosition(item.Sequence, recordIndex);
        return message;
    }

    private ToolActivity NewToolActivity(SessionHistoryItem item, string key)
    {
        var succeeded = item.Succeeded == true && item.State != "UnknownResult";
        var status = item.State switch
        {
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
            McpSourceTitle = item is { McpServerId: { } server, McpOriginalToolName: { } toolName }
                ? ToolCallText.FormatMcpSourceTitle(server, toolName, _factory.Redact)
                : item.Capability == ToolCapabilities.McpCall
                    ? ToolCallText.GetMcpSourceTitle(item.Summary, _factory.Redact)
                    : null
        };
    }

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
        ConversationProjection.Synchronize(Items, ordered);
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
                    if (item is MessageItemViewModel { HasProcessBody: true } note && note.Seq <= reply.Seq)
                        segments.Add((note.Seq, note.Content));

            break;
        }

        return string.Join("\n\n", segments.OrderBy(segment => segment.Seq).Select(segment => segment.Text));
    }

    private void StopStream()
    {
        if (_stream is null) return;

        _stream.MarkInterrupted();
        _stream = null;
    }

    private ProcessGroupItemViewModel EnsureProcessGroup(string runId, long sequence, int recordIndex)
    {
        if (_processGroups.TryGetValue(runId, out var existing))
        {
            var previousKey = existing.StartKey;
            if (sequence >= 0) existing.AlignStart(sequence, recordIndex);
            if (existing.StartKey != previousKey) _timelineNeedsSort = true;
            return existing;
        }

        var group = new ProcessGroupItemViewModel(sequence, runId, _runLabels.GetValueOrDefault(runId),
                                                  IsRunning && runId == _activeRunId);
        group.AlignStart(sequence, recordIndex);
        _processGroups.Add(runId, group);
        if (Items.Count > 0 && TimelineSortKey(Items[^1]) > group.StartKey) _timelineNeedsSort = true;
        Items.Add(group);
        return group;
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
        if (IsRunning || _opening || _changing || _deleteMutationPending)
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
                    await EnsureHistoryLoadedAsync();
                    while (HasMoreHistory) await LoadHistoryAsync();
                    await OpenRuntimeAsync(true);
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

    public void ShowError(Exception exception)
    {
        Notice = _factory.Redact(exception.Message);
        Status = "操作失败";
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
