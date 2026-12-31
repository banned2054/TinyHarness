using Avalonia.Media;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Utils;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     工具调用条目：折叠态为「口语化标题 + 参数摘要 + 状态」单行（文案对齐
///     官方 DSH 客户端推导规则），展开态显示参数与结果文本；运行中条目在
///     结果事件到达后原地落定。
/// </summary>
public sealed class ToolActivityItemViewModel : ConversationItemViewModel
{
    internal TinyHarness.Core.Services.Persistence.ContentStore.SessionContentTimelineEntry? ContentRow { get; set; }
    private Func<Task<string?>>? _loadArguments;
    private bool _loadingArguments;
    private bool _retryArguments;

    /// <summary>结果文本的截断上限；完整文本不再重复保存，避免长会话双份大字符串。</summary>
    private const int ResultPreviewLimit = 2000;

    /// <summary>todo_write 的 diff 摘要段（新增/更新/移除），发起时由组装器定格；其余工具为 null。</summary>
    private readonly string? _todoDiffSummary;

    private readonly string? _persistedSummary;

    private string? _errorReason;
    private bool    _isExpanded;
    private string? _mcpSourceTitle;
    private string? _resultText;

    private ToolActivityStatus _status;

    /// <summary>
    ///     <para>
    ///         最近一次结算事实的日志位置；早于它的事实不得覆盖当前展示。与继承的展示位置（最早调用事实）分离。
    ///     </para>
    ///     <para>
    ///         The log position of the latest settlement fact; earlier facts never overwrite the display. It is
    ///         kept apart from the inherited display position, which tracks the earliest invocation fact.
    ///     </para>
    /// </summary>
    private (long Sequence, int RecordIndex) _settledPosition;

    public ToolActivityItemViewModel(ToolActivity activity, string? todoDiffSummary = null) : base(activity.Seq)
    {
        CallId               = activity.CallId;
        Name                 = activity.Name;
        ArgumentsText        = activity.ArgumentsJson;
        _status              = activity.Status;
        _resultText          = activity.ResultText;
        _errorReason         = activity.ErrorReason;
        _mcpSourceTitle      = activity.McpSourceTitle;
        _persistedSummary    = activity.Summary;
        _todoDiffSummary     = todoDiffSummary;
        CreatedAtText        = activity.CreatedAt.ToLocalTime().ToString("HH:mm");
        ToggleDetailsCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        _settledPosition     = (activity.Seq, 0);
    }

    /// <summary>
    ///     <para>最近一次结算事实的日志批次序号；较早事实不得覆盖它。</para>
    ///     <para>The log batch sequence of the latest settlement fact; earlier facts never overwrite it.</para>
    /// </summary>
    internal long SettledSequence => _settledPosition.Sequence;

    /// <summary>
    ///     <para>最近结算事实在批次内的记录位置。</para>
    ///     <para>The record position of the latest settlement fact inside its batch.</para>
    /// </summary>
    internal int SettledRecordIndex => _settledPosition.RecordIndex;

    /// <summary>
    ///     <para>
    ///         条目的关联键：运行中占位按 Run 与模型 CallId 登记，正式历史到达后迁移为 Run 与 InvocationId 的键；
    ///         窗口淘汰与去重都按该键查找。
    ///     </para>
    ///     <para>
    ///         The item's correlation key: a running placeholder is keyed by run and model call id and migrates to the
    ///         run and invocation-id key once recorded history arrives; eviction and deduplication look it up by this key.
    ///     </para>
    /// </summary>
    public string CallId { get; private set; }

    /// <summary>
    ///     <para>把运行中占位绑定到正式历史键，之后窗口淘汰、事实登记与去重都按正式键进行。</para>
    ///     <para>Binds the running placeholder to its recorded history key so eviction, fact registration and deduplication use the formal key afterwards.</para>
    /// </summary>
    internal void BindToHistory(string key)
    {
        if (CallId == key) return;
        CallId = key;
        OnPropertyChanged(nameof(CallId));
    }

    public string Name { get; private set; }

    public string? ArgumentsText { get; private set; }

    public string CreatedAtText { get; }

    public ToolActivityStatus Status
    {
        get => _status;
        private set
        {
            if (!SetProperty(ref _status, value)) return;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(IsSucceeded));
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(SummaryText));
            OnPropertyChanged(nameof(ShowStatusText));
        }
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "工具调用" : Name;

    /// <summary>
    ///     <para>折叠行标题优先展示 MCP 来源，其他工具使用本地名称映射。</para>
    ///     <para>The collapsed title shows the MCP source when present, or uses the local tool-name mapping.</para>
    /// </summary>
    public string Title => _mcpSourceTitle ?? ToolCallLabels.GetTitle(Name);

    /// <summary>
    ///     折叠行摘要：失败时显示错误首行，否则参数未加载时用持久化摘要、加载后优先专用格式并回退持久化摘要；
    ///     todo_write 在其后拼 diff 段（对齐官方 summarySuffix 的拼接位）。
    /// </summary>
    public string SummaryText => IsFailed && !string.IsNullOrWhiteSpace(ErrorReason)
        ? ToolCallText.FirstLine(ErrorReason)
        : JoinWithDiff(ArgumentsSummary, _todoDiffSummary);

    private string ArgumentsSummary =>
        string.IsNullOrWhiteSpace(ArgumentsText)
            ? _persistedSummary ?? string.Empty
            : ToolCallText.GetSummary(Name, ArgumentsText) is { Length: > 0 } derived
                ? derived
                : _persistedSummary ?? string.Empty;

    internal bool IsReceivingArguments { get; private set; }
    internal bool InterruptedBeforeStart { get; private set; }
    private string? _pendingStatus;

    public string StatusText => IsReceivingArguments ? "正在接收参数" :
        InterruptedBeforeStart ? "已中断" : _pendingStatus ?? ToolCallLabels.GetStatusText(Name, Status);

    /// <summary>
    ///     <para>更新参数接收状态，不把未完成的参数作为执行事实。</para>
    ///     <para>Updates argument reception without treating partial arguments as execution facts.</para>
    /// </summary>
    internal void SetReceivingArguments(bool receiving, bool interrupted = false)
    {
        IsReceivingArguments = receiving;
        InterruptedBeforeStart = interrupted;
        _pendingStatus = null;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsReceivingArguments));
        if (interrupted) OnPropertyChanged(nameof(InterruptedBeforeStart));
    }

    /// <summary>
    ///     <para>显示执行前等待阶段，正式工具事实到达时清除。</para>
    ///     <para>Displays a pre-execution wait, cleared when a formal tool fact arrives.</para>
    /// </summary>
    internal void SetPendingStatus(string status)
    {
        IsReceivingArguments = false;
        InterruptedBeforeStart = false;
        _pendingStatus = status;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsReceivingArguments));
    }

    public bool IsRunning => !IsReceivingArguments && Status == ToolActivityStatus.Running;

    public bool IsFailed => Status == ToolActivityStatus.Failed;

    public bool IsSucceeded => Status == ToolActivityStatus.Succeeded;

    public string? ResultText
    {
        get => _resultText;
        private set => SetProperty(ref _resultText, value);
    }

    public string? ErrorReason
    {
        get => _errorReason;
        private set
        {
            if (!SetProperty(ref _errorReason, value)) return;
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(SummaryText));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorReason) || IsFailed;

    /// <summary>条目已折叠进过程组：组内隐藏成功状态尾注，异常与未定状态保留可见。</summary>
    public bool IsInProcessGroup { get; private set; }

    /// <summary>
    ///     <para>折叠行是否显示状态尾注：顶层恒显示；过程组内仅成功收口后隐藏，异常与未定状态保留。</para>
    ///     <para>
    ///         Whether the collapsed row keeps its status tail: always at top level; inside a process group only settled
    ///         successes hide it, so uncertain or blocked results stay visible.
    ///     </para>
    /// </summary>
    public bool ShowStatusText => !IsInProcessGroup || Status is not ToolActivityStatus.Succeeded;

    /// <summary>结果文本的截断展示，仅在展开时渲染。</summary>
    public string ResultPreview => Truncate(ResultText);

    public string ArgumentsPreview => Truncate(ArgumentsText);

    public bool HasDetails =>
        _loadArguments is not null ||
        !string.IsNullOrWhiteSpace(ArgumentsText) ||
        !string.IsNullOrWhiteSpace(ResultText)    ||
        HasError;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value)) return;
            if (value && _loadArguments is not null) _ = LoadArgumentsAsync();
            HistoryTrace.Item(TraceKind.Tool, this, value);
            OnPropertyChanged(nameof(ExpandedContent));
        }
    }

    /// <summary>
    ///     <para>展开时返回自身，供视图按需实例化参数、结果与错误详情模板；折叠时为 null。</para>
    ///     <para>
    ///         Returns the item itself while expanded so the view instantiates the details template on demand;
    ///         null while collapsed.
    ///     </para>
    /// </summary>
    public ToolActivityItemViewModel? ExpandedContent => IsExpanded ? this : null;

    public RelayCommand ToggleDetailsCommand { get; }

    internal void DeferArguments(Func<Task<string?>> load)
    {
        _loadArguments = load;
        OnPropertyChanged(nameof(HasDetails));
    }

    internal Action<string>? ArgumentsLoaded { get; set; }
    internal Func<bool>? ArgumentsLoadCurrent { get; set; }

    private async Task LoadArgumentsAsync()
    {
        var load = _loadArguments;
        if (load is null) return;
        if (_loadingArguments)
        {
            _retryArguments = true;
            return;
        }
        _loadingArguments = true;
        try
        {
            var arguments = await load();
            if (arguments is null || !ReferenceEquals(_loadArguments, load) ||
                ArgumentsLoadCurrent is not null && !ArgumentsLoadCurrent())
                return;
            _loadArguments = null;
            if (string.IsNullOrEmpty(ArgumentsText))
            {
                ArgumentsText = arguments;
                ArgumentsLoaded?.Invoke(arguments);
            }
            OnPropertyChanged(nameof(ArgumentsText));
            OnPropertyChanged(nameof(ArgumentsPreview));
            OnPropertyChanged(nameof(SummaryText));
            OnPropertyChanged(nameof(HasDetails));
        }
        finally
        {
            _loadingArguments = false;
            if (_retryArguments)
            {
                _retryArguments = false;
                if (IsExpanded && _loadArguments is not null) _ = LoadArgumentsAsync();
            }
        }
    }

    internal void RetryArguments() { if (IsExpanded && _loadArguments is not null) _ = LoadArgumentsAsync(); }

    /// <summary>折叠行图标描边部件（对齐官方 VARIANT_ICONS，未知工具回退四角星）。</summary>
    public StreamGeometry IconStroke => ToolCallText.GetIconStroke(Name);

    /// <summary>折叠行图标填充部件；纯描边图标为 null（Data 空即不渲染）。</summary>
    public StreamGeometry? IconFill => ToolCallText.GetIconFill(Name);

    /// <summary>过程组收纳条目时置位；运行中的顶层工具卡片不受影响。</summary>
    public void MarkInProcessGroup()
    {
        if (IsInProcessGroup) return;

        IsInProcessGroup = true;
        OnPropertyChanged(nameof(IsInProcessGroup));
        OnPropertyChanged(nameof(ShowStatusText));
    }

    private static string JoinWithDiff(string summary, string? diffSummary)
    {
        if (string.IsNullOrEmpty(diffSummary)) return summary;
        return string.IsNullOrEmpty(summary) ? diffSummary : $"{summary} · {diffSummary}";
    }

    /// <summary>
    ///     <para>
    ///         结果事件到达：保持发起位置与参数，落定状态与结果；日志合并时拒绝让较早事实覆盖较晚结算。
    ///     </para>
    ///     <para>
    ///         Applies a result event in place while keeping the invocation position and arguments; during log merging
    ///         an earlier fact never overwrites a later settlement.
    ///     </para>
    /// </summary>
    /// <param name="settled">
    ///     <para>本次落定事实；其 <c>Seq</c> 是日志批次序号。</para>
    ///     <para>The settlement fact; its <c>Seq</c> is the log batch sequence.</para>
    /// </param>
    /// <param name="recordIndex">
    ///     <para>该事实在其批次中的记录位置。</para>
    ///     <para>The fact's record position inside its batch.</para>
    /// </param>
    public void Settle(ToolActivity settled) => Settle(settled, 0);

    /// <summary>
    ///     <para>按日志位置落定：拒绝早于最近结算的事实，避免历史合并时用较早事实覆盖较晚结果。</para>
    ///     <para>
    ///         Settles at a log position, rejecting facts earlier than the latest settlement so history merging never
    ///         overwrites a later result with an earlier fact.
    ///     </para>
    /// </summary>
    internal void Settle(ToolActivity settled, int recordIndex)
    {
        if (!IsLaterFact(settled.Seq, recordIndex)) return;
        _settledPosition = (settled.Seq, recordIndex);
        SettleCore(settled);
    }

    /// <summary>
    ///     <para>比较两个日志位置，判断候选事实是否不早于当前结算结果。</para>
    ///     <para>
    ///         Compares two log positions to decide whether a candidate fact is not earlier than the current
    ///         settlement.
    ///     </para>
    /// </summary>
    internal static bool IsLaterFact(long sequence, int recordIndex, long currentSequence, int currentRecordIndex)
    {
        var sequenceComparison = sequence.CompareTo(currentSequence);
        return sequenceComparison != 0 ? sequenceComparison > 0 : recordIndex >= currentRecordIndex;
    }

    private bool IsLaterFact(long sequence, int recordIndex) =>
        IsLaterFact(sequence, recordIndex, _settledPosition.Sequence, _settledPosition.RecordIndex);

    /// <summary>
    ///     <para>应用已确认更新的落定事实，不重复做顺序校验。</para>
    ///     <para>Applies an already validated settlement fact without repeating the order check.</para>
    /// </summary>
    internal void SettleCore(ToolActivity settled)
    {
        if (settled.McpSourceTitle is { } source && source != _mcpSourceTitle)
        {
            _mcpSourceTitle = source;
            OnPropertyChanged(nameof(Title));
        }

        if (!string.IsNullOrWhiteSpace(settled.Name))
        {
            Name = settled.Name;
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(IconStroke));
            OnPropertyChanged(nameof(IconFill));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(SummaryText));
        }

        if (!string.IsNullOrWhiteSpace(settled.ArgumentsJson))
        {
            _loadArguments = null;
            ArgumentsText = settled.ArgumentsJson;
            OnPropertyChanged(nameof(ArgumentsText));
            OnPropertyChanged(nameof(SummaryText));
        }

        Status      = settled.Status;
        ResultText  = settled.ResultText;
        ErrorReason = settled.ErrorReason;
        OnPropertyChanged(nameof(ResultPreview));
        OnPropertyChanged(nameof(ArgumentsPreview));
        OnPropertyChanged(nameof(HasDetails));
    }

    private static string Truncate(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= ResultPreviewLimit) return text ?? string.Empty;

        return $"{text[..ResultPreviewLimit]}…（已截断）";
    }
}
