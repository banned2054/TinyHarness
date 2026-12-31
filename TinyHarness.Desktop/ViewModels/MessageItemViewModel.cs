using Avalonia.Media;
using LiveMarkdown.Avalonia;
using System.Text;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Utils;

namespace TinyHarness.Desktop.ViewModels;

public sealed class MessageItemViewModel : ConversationItemViewModel
{
    internal UserImageInput? ImageInput { get; init; }
    internal Func<UserImageAttachment, CancellationToken, Task<byte[]>>? ReadImage { get; init; }
    internal ComposerImageDraft? ImageDraft { get; init; }
    internal Action<Exception>? ReportImageError { get; init; }

    /// <summary>
    ///     <para>历史条目所属的 Turn 与 Run；供窗口淘汰后整轮复制在时间线缺少过程组时仍能按 Run 回溯目录。</para>
    ///     <para>The history item's turn and run; after window eviction, turn copy can still walk the catalog by run when the timeline lacks the process group.</para>
    /// </summary>
    internal string? TurnId { get; init; }
    internal string? RunId { get; init; }

    /// <summary>
    ///     <para>正式 <c>history</c> 记录的真实日志批次序号；未绑定输入投影或临时占位为负值。</para>
    ///     <para>The true log batch sequence of a formal <c>history</c> record; negative for unbound input projections or temporary placeholders.</para>
    /// </summary>
    internal long FormalHistorySequence { get; init; } = -1;

    private string _imageObservationHint = string.Empty;

    public string ImageObservationHint
    {
        get => _imageObservationHint;
        internal set
        {
            if (SetProperty(ref _imageObservationHint, value)) OnPropertyChanged(nameof(HasImageObservationHint));
        }
    }

    public bool HasImageObservationHint => ImageObservationHint.Length > 0;

    private readonly ReasoningSummaryBuilder _reasoningSummary = new();

    private string?        _content;
    private StringBuilder? _contentBuffer;
    private bool           _isInterrupted;
    private bool           _isReasoningExpanded;
    private bool           _isReasoningProjected;
    private bool           _isStreaming;

    private ObservableStringBuilder? _markdownBuilder;
    private MessageItemViewModel?   _processReasoningProjection;
    private WeakReference<MessageItemViewModel>? _reasoningSource;
    private string?                 _reasoning;
    private StringBuilder?          _reasoningBuffer;
    private bool                    _reasoningLoaded;

    public MessageItemViewModel(ConversationMessage message) : base(message.Seq)
    {
        Id         = message.Id;
        Role       = message.Role;
        _content   = message.Content;
        _reasoning = message.Reasoning;
        _reasoningLoaded = message.Reasoning is not null;
        _reasoningSummary.Append(message.Reasoning ?? string.Empty);
        HasReasoning           = !string.IsNullOrWhiteSpace(message.Reasoning);
        HasProcessBody         = !string.IsNullOrWhiteSpace(message.Content);
        _isInterrupted         = message.IsInterrupted;
        CreatedAtText          = message.CreatedAt.ToLocalTime().ToString("HH:mm");
        ToggleReasoningCommand = new RelayCommand(() => IsReasoningExpanded = !IsReasoningExpanded);
    }

    private MessageItemViewModel(string id, string content) : base(-1)
    {
        Id                     = id;
        Role                   = MessageRole.Assistant;
        _content               = content;
        _reasoning             = null;
        CreatedAtText          = string.Empty;
        _isStreaming           = true;
        ToggleReasoningCommand = new RelayCommand(() => IsReasoningExpanded = !IsReasoningExpanded);
    }

    private MessageItemViewModel(MessageItemViewModel source) : base(source.Seq)
    {
        // 投影副本沿用原条目的批内位置，避免在按日志位置排序时被排到批首。
        CopyLogPositionFrom(source);
        Id                     = source.Id;
        Role                   = source.Role;
        _content               = string.Empty;
        _reasoning             = source._reasoning;
        _reasoningBuffer       = source._reasoningBuffer;
        _reasoningLoaded       = source._reasoningLoaded;
        _reasoningSource       = new WeakReference<MessageItemViewModel>(source);
        HasReasoning           = source.HasReasoning;
        ReasoningLoaded = text =>
        {
            if (source.IsCurrentReasoningProjection(this) &&
                (source.ReasoningLoadCurrent?.Invoke() ?? true))
                source.ReasoningLoaded?.Invoke(text);
        };
        ReasoningLoadCurrent = () => source.IsCurrentReasoningProjection(this) &&
                                     (source.ReasoningLoadCurrent?.Invoke() ?? true);
        _reasoningSummary      = source._reasoningSummary;
        _isReasoningExpanded   = source.IsReasoningExpanded;
        CreatedAtText          = source.CreatedAtText;
        ToggleReasoningCommand = new RelayCommand(() => IsReasoningExpanded = !IsReasoningExpanded);
        IsInProcessGroup       = true;
        IsProcessReasoningProjection = true;
    }

    internal bool ProcessReasoningExpanded => (_processReasoningProjection ?? this).IsReasoningExpanded;

    internal void RestoreProcessReasoningExpansion() =>
        (_processReasoningProjection ?? this).IsReasoningExpanded = true;

    public string Id { get; }

    public MessageRole Role { get; }

    /// <summary>
    ///     <para>思考（reasoning）全文；不算回复正文，以独立可折叠行展示；流式期间逐段追加。</para>
    ///     <para>
    ///         Full reasoning text; shown in its own collapsible row rather than the body, and appended live while
    ///         streaming.
    ///     </para>
    /// </summary>
    public string? Reasoning => _reasoning ??= _reasoningBuffer?.ToString();

    public bool HasReasoning { get; private set; }
    private Func<Task<string?>>? _loadReasoning;
    private bool _reasoningLoadInFlight;
    private bool _retryReasoningLoad;
    private int _reasoningRequestVersion;
    internal Action<string>? ReasoningLoaded { get; set; }
    internal Func<bool>? ReasoningLoadCurrent { get; set; }
    internal bool IsProcessReasoningProjection { get; }
    internal MessageItemViewModel? ProcessReasoningProjection => _processReasoningProjection;
    private bool IsCurrentReasoningProjection(MessageItemViewModel projection) =>
        ReferenceEquals(_processReasoningProjection, projection);
    internal MessageItemViewModel? ReasoningSource =>
        _reasoningSource?.TryGetTarget(out var source) == true ? source : null;

    internal void DeferReasoning(Func<Task<string?>> load)
    {
        _reasoningRequestVersion++;
        _reasoningLoadInFlight = false;
        _retryReasoningLoad = false;
        HasReasoning = true;
        _loadReasoning = load;
        _reasoningLoaded = false;
    }

    /// <summary>
    ///     <para>由源消息统一发起思考读取；投影重建期间复用同一个在途请求。</para>
    ///     <para>Starts reasoning reads through the source message so recreated projections reuse the same in-flight request.</para>
    /// </summary>
    private void RequestReasoningLoad()
    {
        if (_reasoningSource?.TryGetTarget(out var source) == true)
        {
            source.RequestReasoningLoad();
            return;
        }

        if (_loadReasoning is not { } load || _reasoningLoaded || !IsReasoningLoadRequested ||
            ReasoningLoadCurrent is not null && !ReasoningLoadCurrent())
            return;

        if (_reasoningLoadInFlight)
        {
            _retryReasoningLoad = true;
            return;
        }

        var requestVersion = ++_reasoningRequestVersion;
        _reasoningLoadInFlight = true;
        _ = CompleteReasoningLoadAsync(load, requestVersion);
    }

    private bool IsReasoningLoadRequested => _processReasoningProjection?.IsReasoningExpanded ?? _isReasoningExpanded;

    /// <summary>
    ///     <para>按请求版本接收一次延迟思考结果，并在结束时处理合并后的重试请求。</para>
    ///     <para>Consumes one delayed reasoning result by request version, then handles any coalesced retry.</para>
    /// </summary>
    private async Task CompleteReasoningLoadAsync(Func<Task<string?>> load, int requestVersion)
    {
        try
        {
            if (await load() is { } text)
                AcceptLoadedReasoning(text, requestVersion);
        }
        finally
        {
            if (requestVersion == _reasoningRequestVersion)
            {
                _reasoningLoadInFlight = false;
                var retry = _retryReasoningLoad;
                _retryReasoningLoad = false;
                if (retry && !_reasoningLoaded && _loadReasoning is not null && IsReasoningLoadRequested)
                    RequestReasoningLoad();
            }
        }
    }

    /// <summary>
    ///     <para>重新检查当前展开的思考读取；源消息与投影共用请求状态。</para>
    ///     <para>Retries the current expanded reasoning read through shared source-owned request state.</para>
    /// </summary>
    internal void RetryReasoning()
    {
        if (_reasoningSource?.TryGetTarget(out var source) == true)
            source.RequestReasoningLoad();
        else
            RequestReasoningLoad();
    }

    /// <summary>
    ///     <para>仅消费当前请求尚未接收的完整思考正文。</para>
    ///     <para>Consumes the full reasoning text only when the request is current and not already accepted.</para>
    /// </summary>
    private void AcceptLoadedReasoning(string text, int requestVersion)
    {
        if (requestVersion != _reasoningRequestVersion || _reasoningLoaded ||
            ReasoningLoadCurrent is not null && !ReasoningLoadCurrent())
            return;

        _loadReasoning = null;
        _reasoningLoaded = true;
        _retryReasoningLoad = false;
        ReasoningLoaded?.Invoke(text);
        if (string.IsNullOrWhiteSpace(text))
        {
            CollapseEmptyReasoning();
            return;
        }
        AppendReasoning(text);
        OnPropertyChanged(nameof(ReasoningDisplayText));
    }

    /// <summary>
    ///     <para>延迟加载确认思考为空白时清除思考状态并收起展开态，避免残留空白思考行。</para>
    ///     <para>Clears reasoning state and collapses expansion when deferred loading confirms blank reasoning.</para>
    /// </summary>
    private void CollapseEmptyReasoning()
    {
        if (ReasoningSource is { } source && !ReferenceEquals(source, this))
            source.CollapseEmptyReasoning();
        else
            ClearEmptyReasoningCore();
    }

    private void ClearEmptyReasoningCore()
    {
        var hadReasoning = HasReasoning;
        _reasoning = null;
        _reasoningBuffer = null;
        _reasoningSummary.Clear();
        HasReasoning = false;
        IsReasoningExpanded = false;
        if (IsReasoningProjected)
        {
            IsReasoningProjected = false;
            _processReasoningProjection?.ClearEmptyReasoningCore();
        }
        OnPropertyChanged(nameof(Reasoning));
        if (hadReasoning)
        {
            OnPropertyChanged(nameof(HasReasoning));
            OnPropertyChanged(nameof(HasVisibleReasoning));
        }
        OnPropertyChanged(nameof(ReasoningSummary));
        OnPropertyChanged(nameof(ReasoningBodyContent));
        OnPropertyChanged(nameof(ReasoningDisplayText));
    }

    /// <summary>
    ///     <para>思考行展开时提供正文快照；折叠行不因流式增量反复生成完整字符串。</para>
    ///     <para>Provides a body snapshot only when expanded, avoiding full-string copies for collapsed streaming rows.</para>
    /// </summary>
    public string? ReasoningDisplayText => IsReasoningExpanded ? Reasoning : null;

    /// <summary>
    ///     已收束轮次的最终回复把 reasoning 投影进过程组后置位；
    ///     <see cref="Reasoning" /> 仍保留原始消息数据，仅控制本条目是否重复展示思考行。
    /// </summary>
    public bool IsReasoningProjected
    {
        get => _isReasoningProjected;
        private set
        {
            if (!SetProperty(ref _isReasoningProjected, value)) return;

            OnPropertyChanged(nameof(HasVisibleReasoning));
            OnPropertyChanged(nameof(ReasoningBodyContent));
        }
    }

    public bool HasVisibleReasoning => HasReasoning && !IsReasoningProjected;

    /// <summary>思考行图标（官方 ReasoningRow 的 IconThinkOutlineRegular，弧线+中心点）。</summary>
    public StreamGeometry ThinkingIconStroke => ToolCallText.ThinkingIconStroke;

    public StreamGeometry ThinkingIconFill => ToolCallText.ThinkingIconFill;

    public RelayCommand ToggleReasoningCommand { get; }

    public bool IsReasoningExpanded
    {
        get => _isReasoningExpanded;
        private set
        {
            if (!SetProperty(ref _isReasoningExpanded, value)) return;
            if (value) RequestReasoningLoad();
            HistoryTrace.Item(TraceKind.Reasoning, this, value);

            OnPropertyChanged(nameof(ReasoningDisplayText));
            OnPropertyChanged(nameof(ReasoningBodyContent));
        }
    }

    /// <summary>
    ///     <para>已展开思考行时返回自身，供视图按需实例化思考正文模板；折叠时为 null。</para>
    ///     <para>
    ///         Returns the item itself while the reasoning row is expanded so the view instantiates the reasoning body
    ///         template on demand; null while collapsed.
    ///     </para>
    /// </summary>
    public MessageItemViewModel? ReasoningBodyContent => HasVisibleReasoning && IsReasoningExpanded ? this : null;

    /// <summary>思考行收起时的首行摘要；去掉 Markdown 强调标记并截断。</summary>
    public string? ReasoningSummary => HasReasoning ? _reasoningSummary.Text : null;

    /// <summary>这条消息是被取消的部分回复（或流式尝试被放弃且无正式消息）。</summary>
    public bool IsInterrupted
    {
        get => _isInterrupted;
        private set
        {
            if (SetProperty(ref _isInterrupted, value)) OnPropertyChanged(nameof(HasStatusHint));
        }
    }

    public string Content => _content ??= _contentBuffer?.ToString() ?? string.Empty;

    public bool    HasContent        => (_contentBuffer?.Length ?? _content?.Length ?? 0) > 0;
    public string? UserDisplayText   => IsUserMessage ? Content : null;
    public string? SystemDisplayText => IsSystemMessage ? Content : null;

    /// <summary>
    ///     <para>仅助手正文需要 Markdown 渲染：用户、系统与纯思考条目返回 null，视图据此不实例化渲染器。</para>
    ///     <para>
    ///         Only assistant bodies need Markdown rendering: user, system and reasoning-only items return null so the
    ///         view instantiates no renderer for them.
    ///     </para>
    /// </summary>
    public MessageItemViewModel? MarkdownBodyContent => IsAssistantMessage && HasContent ? this : null;

    /// <summary>
    ///     <para>
    ///         用户消息的展示载体；非用户消息返回 null，视图据此跳过用户气泡模板与图片内联构建。
    ///     </para>
    ///     <para>
    ///         Display carrier for user messages; null for other roles so the view skips the user bubble template and
    ///         inline image construction.
    ///     </para>
    /// </summary>
    public MessageItemViewModel? UserContent => IsUserMessage ? this : null;

    /// <summary>
    ///     <para>助手分支的展示载体；非助手消息返回 null，视图据此跳过助手模板。</para>
    ///     <para>Display carrier for assistant messages; null for other roles so the view skips the assistant template.</para>
    /// </summary>
    public MessageItemViewModel? AssistantContent => IsAssistantMessage ? this : null;

    /// <summary>
    ///     <para>系统消息分支的展示载体；非系统消息返回 null，视图据此跳过系统模板。</para>
    ///     <para>Display carrier for system messages; null for other roles so the view skips that template.</para>
    /// </summary>
    public MessageItemViewModel? SystemContent => IsSystemMessage ? this : null;

    /// <summary>
    ///     <para>正文非空时作为相邻思考与工具段之间的独立边界。</para>
    ///     <para>Indicates whether a non-empty body separates adjacent reasoning and tool segments.</para>
    /// </summary>
    public bool HasProcessBody { get; private set; }

    /// <summary>
    ///     <para>仅组外、正文非空的助手消息显示时间；过程条目与思考行不显示。</para>
    ///     <para>
    ///         Shows time only beside non-empty assistant bodies outside process groups; process entries and reasoning rows
    ///         never do.
    ///     </para>
    /// </summary>
    public bool HasResponseMetadata =>
        IsAssistantMessage && !IsInProcessGroup && HasProcessBody;

    public string CreatedAtText { get; }

    /// <summary>
    ///     <para>助手正文的 Markdown 渲染源；仅在助手正文需要渲染时按需初始化，其他条目返回 null。</para>
    ///     <para>
    ///         Markdown rendering source for assistant bodies; initialized on demand only when an assistant body needs
    ///         rendering, and null for other items.
    ///     </para>
    /// </summary>
    public ObservableStringBuilder? MarkdownBuilder
    {
        get
        {
            if (!IsAssistantMessage || !HasContent) return null;
            return _markdownBuilder ??= new ObservableStringBuilder(Content);
        }
    }

    /// <summary>
    ///     <para>是否已经为助手正文创建 Markdown 渲染源。</para>
    ///     <para>Indicates whether the Markdown rendering source for the assistant body has been created.</para>
    /// </summary>
    internal bool HasMarkdownBuilder => _markdownBuilder is not null;

    private int _rendererCount;

    internal ObservableStringBuilder? AcquireMarkdown()
    {
        _rendererCount++;
        return MarkdownBuilder;
    }

    internal void ReleaseMarkdown()
    {
        if (--_rendererCount == 0) _markdownBuilder = null;
    }

    public bool IsStreaming
    {
        get => _isStreaming;
        private set
        {
            if (SetProperty(ref _isStreaming, value)) OnPropertyChanged(nameof(HasStatusHint));
        }
    }

    /// <summary>角色标签已从助手消息移除（思考行与工具行并列）；本行仅在流式或中断时保留。</summary>
    public bool HasStatusHint => IsStreaming || IsInterrupted;

    /// <summary>条目已折叠进过程组：组内中间消息不再显示各自时间戳。</summary>
    public bool IsInProcessGroup { get; private set; }

    public bool IsUserMessage => Role == MessageRole.User;

    public bool IsAssistantMessage => Role == MessageRole.Assistant;

    public bool IsSystemMessage => Role == MessageRole.System;

    /// <summary>
    ///     <para>整轮复制文本：点击复制时由所属会话现算本轮截至本条的可见正文；未关联会话时退回本条正文。</para>
    ///     <para>
    ///         Turn copy text: computed by the owning session at copy time for the run's visible body up to this
    ///         reply; falls back to this item's own body when no session is attached.
    ///     </para>
    /// </summary>
    public string TurnCopyText => TurnCopyTextSource?.Invoke() ?? Content;

    /// <summary>
    ///     <para>会话在条目创建时注入的提取器；视图点击复制时经 <see cref="TurnCopyText" /> 触发现算，不落快照。</para>
    ///     <para>
    ///         Extractor injected by the session at item creation; invoked through <see cref="TurnCopyText" /> when
    ///         the view's copy button is clicked, so no snapshot is stored.
    ///     </para>
    /// </summary>
    internal Func<string>? TurnCopyTextSource { get; set; }

    /// <summary>
    ///     <para>
    ///         会话注入的异步整轮复制入口：按需从目录读取缺失正文；为 null 时视图回退同步
    ///         <see cref="TurnCopyText" />。取消返回 null，超限或失败抛出。
    ///     </para>
    ///     <para>
    ///         The session-injected async turn-copy entry reading missing bodies from the catalog on demand; when
    ///         null the view falls back to the synchronous <see cref="TurnCopyText" />. Cancellation returns null;
    ///         overflow or failures throw.
    ///     </para>
    /// </summary>
    internal Func<MessageItemViewModel, CancellationToken, Task<string?>>? TurnCopyTextProvider { get; set; }

    /// <summary>
    ///     <para>复制计算失败时的会话提示通道；保留原剪贴板，由会话决定如何展示。</para>
    ///     <para>
    ///         The session's notice channel for copy-computation failures; the original clipboard is kept and the
    ///         session decides how to present it.
    ///     </para>
    /// </summary>
    internal Action<Exception>? ReportCopyFailure { get; set; }

    /// <summary>过程组收纳条目时置位；最终回复留在组外，不受影响。</summary>
    public void MarkInProcessGroup()
    {
        if (IsInProcessGroup) return;

        IsInProcessGroup = true;
        OnPropertyChanged(nameof(IsInProcessGroup));
        OnPropertyChanged(nameof(HasResponseMetadata));
    }

    /// <summary>
    ///     <para>创建临时流式条目；正式消息到达后替换。</para>
    ///     <para>Creates a temporary streaming item, replaced once the recorded message arrives.</para>
    /// </summary>
    public static MessageItemViewModel CreateStreaming() =>
        new($"streaming-{Guid.NewGuid():N}", string.Empty);

    /// <summary>
    ///     <para>待确认的用户消息占位是否仍在时间线中：尚未落盘，不进入历史去重与淘汰预算。</para>
    ///     <para>Whether an unconfirmed user placeholder is still in the timeline: not recorded yet, so it stays out of history deduplication and eviction budgets.</para>
    /// </summary>
    internal bool IsPendingConfirmation { get; private set; }

    /// <summary>
    ///     <para>待确认占位的提示文字（发送中或补充已排队）；正式历史替换占位后随之消失。</para>
    ///     <para>The placeholder's pending hint (sending or amendment queued); it disappears once recorded history replaces the placeholder.</para>
    /// </summary>
    public string? PendingHint
    {
        get => _pendingHint;
        private set
        {
            if (!SetProperty(ref _pendingHint, value)) return;
            OnPropertyChanged(nameof(HasPendingHint));
        }
    }

    private string? _pendingHint;

    /// <summary>
    ///     <para>是否显示待确认提示。</para>
    ///     <para>Whether the pending hint is shown.</para>
    /// </summary>
    public bool HasPendingHint => !string.IsNullOrEmpty(PendingHint);

    /// <summary>
    ///     <para>
    ///         创建待确认的用户消息占位：按发送时的文字与图片引用立即上屏，不含可预览的图片读取
    ///         （文件尚未写入存储）；正式历史到达后由会话原地替换。
    ///     </para>
    ///     <para>
    ///         Creates an unconfirmed user message placeholder: it shows the submitted text and image references at
    ///         once without a previewable image reader (the files are not stored yet); the session replaces it in
    ///         place once the recorded history arrives.
    ///     </para>
    /// </summary>
    internal static MessageItemViewModel CreatePendingUser(
        string text, UserImageInput? imageInput, ComposerImageDraft? draft, Action<Exception> reportImageError,
        string pendingHint) =>
        new(new ConversationMessage(-1, $"pending-{Guid.NewGuid():N}", MessageRole.User, text, DateTimeOffset.Now))
        {
            IsPendingConfirmation = true,
            PendingHint           = pendingHint,
            ImageInput            = imageInput,
            ImageDraft            = imageInput is null ? null : draft,
            ReadImage             = null,
            ReportImageError     = reportImageError
        };

    /// <summary>
    ///     供过程投影使用的稳定 reasoning-only 条目。正文消息仍保留独立展示，
    ///     原消息隐藏重复 reasoning；缓存副本使段折叠在重建投影时保持身份稳定。
    /// </summary>
    public MessageItemViewModel? GetProcessReasoningProjection()
    {
        if (!HasReasoning) return null;

        IsReasoningProjected = true;
        var projection = _processReasoningProjection ??= new MessageItemViewModel(this);
        if (projection.IsReasoningExpanded) RequestReasoningLoad();
        return projection;
    }

    internal void DetachProcessReasoningProjection()
    {
        if (_processReasoningProjection is not { } projection) return;
        if (_isReasoningExpanded != projection.IsReasoningExpanded)
        {
            _isReasoningExpanded = projection.IsReasoningExpanded;
            OnPropertyChanged(nameof(IsReasoningExpanded));
            OnPropertyChanged(nameof(ReasoningDisplayText));
            OnPropertyChanged(nameof(ReasoningBodyContent));
        }
        IsReasoningProjected = false;
        _processReasoningProjection = null;
    }

    /// <summary>
    ///     <para>沿用临时条目当前可见思考行的展开选择。</para>
    ///     <para>Inherits the expansion choice of the temporary item's currently displayed reasoning row.</para>
    /// </summary>
    internal void PreserveReasoningExpansion(MessageItemViewModel source)
    {
        IsReasoningExpanded = (source._processReasoningProjection ?? source).IsReasoningExpanded;
    }

    public void AppendText(string text)
    {
        if (text.Length <= 0) return;
        var hadContent  = HasContent;
        var hadBuilder  = _markdownBuilder;
        _contentBuffer ??= new StringBuilder(_content);
        _contentBuffer.Append(text);
        _content = null;
        var bodyChanged = !HasProcessBody && !string.IsNullOrWhiteSpace(text);
        HasProcessBody |= bodyChanged;
        OnPropertyChanged(nameof(Content));
        if (!hadContent)
        {
            OnPropertyChanged(nameof(HasContent));
            OnPropertyChanged(nameof(MarkdownBodyContent));
            OnPropertyChanged(nameof(MarkdownBuilder));
        }

        if (IsUserMessage) OnPropertyChanged(nameof(UserDisplayText));
        if (IsSystemMessage) OnPropertyChanged(nameof(SystemDisplayText));
        if (bodyChanged)
        {
            OnPropertyChanged(nameof(HasResponseMetadata));
            OnPropertyChanged(nameof(HasProcessBody));
        }

        // 只有增量前已有的 Builder 才能接收追加；首次创建由属性通知触发，构造时已含完整正文。
        hadBuilder?.Append(text);
    }

    /// <summary>
    ///     <para>向思考行追加一段流式推理文本；已投影进过程组的条目不再重复展示。</para>
    ///     <para>
    ///         Appends one live reasoning fragment to the thinking row; projected entries keep it hidden to avoid
    ///         duplication.
    ///     </para>
    /// </summary>
    public void AppendReasoning(string text)
    {
        if (text.Length <= 0) return;
        _reasoningBuffer ??= new StringBuilder(_reasoning);
        _reasoningBuffer.Append(text);
        var previousSummary = ReasoningSummary;
        _reasoningSummary.Append(text);
        InvalidateReasoning(text, previousSummary);
        if (_processReasoningProjection is { } projection)
        {
            projection._reasoningBuffer = _reasoningBuffer;
            projection.InvalidateReasoning(text, previousSummary);
        }
    }

    private void InvalidateReasoning(string text, string? previousSummary)
    {
        _reasoning = null;
        var reasoningChanged = !HasReasoning && !string.IsNullOrWhiteSpace(text);
        HasReasoning |= reasoningChanged;
        OnPropertyChanged(nameof(Reasoning));
        if (reasoningChanged)
        {
            OnPropertyChanged(nameof(HasReasoning));
            OnPropertyChanged(nameof(HasVisibleReasoning));
            OnPropertyChanged(nameof(ReasoningBodyContent));
        }

        if (previousSummary != ReasoningSummary) OnPropertyChanged(nameof(ReasoningSummary));
        if (IsReasoningExpanded) OnPropertyChanged(nameof(ReasoningDisplayText));
    }

    /// <summary>流式尝试被放弃（取消/失败）且不会有正式消息：保留已生成内容并标注中断。</summary>
    public void MarkInterrupted()
    {
        IsStreaming   = false;
        IsInterrupted = true;
    }
}
