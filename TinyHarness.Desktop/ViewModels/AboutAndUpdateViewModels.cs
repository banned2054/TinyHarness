using TinyHarness.Desktop.Services;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>
///         关于弹窗的展示模型：从运行环境读取应用名、版本、.NET 运行时、操作系统、架构与许可，并生成复制文本。
///     </para>
///     <para>
///         Presentation model for the About dialog: reads the application name, version, .NET runtime, operating
///         system, architecture and license from the runtime and builds the copyable text.
///     </para>
/// </summary>
public sealed class AboutViewModel : ObservableObject
{
    private string _copyFeedback = string.Empty;

    public string AppName         => "TinyHarness";
    public string Version         => AppEnvironmentInfo.DisplayVersion;
    public string Runtime         => AppEnvironmentInfo.DotNetRuntimeVersion;
    public string OperatingSystem => AppEnvironmentInfo.OperatingSystemDescription;
    public string Architecture    => AppEnvironmentInfo.ProcessArchitecture;
    public string LicenseName     => AppEnvironmentInfo.LicenseName;
    public string RepositoryText  => ExternalLinkLauncher.RepositoryUrl;
    public string VersionText     => AppEnvironmentInfo.BuildVersionText();

    /// <summary>
    ///     <para>复制后的短暂反馈文本，由视图在复制动作后写入；空字符串表示未提示。</para>
    ///     <para>
    ///         Transient copy feedback text written by the view after copying; an empty string means no feedback is
    ///         shown.
    ///     </para>
    /// </summary>
    public string CopyFeedback
    {
        get => _copyFeedback;
        set
        {
            if (SetProperty(ref _copyFeedback, value)) OnPropertyChanged(nameof(HasCopyFeedback));
        }
    }

    public bool HasCopyFeedback => _copyFeedback.Length > 0;
}

/// <summary>
///     <para>
///         检查更新弹窗的展示模型：初始为空闲，只有用户触发才请求网络；关闭弹窗后取消在途请求，
///         迟到结果不得覆盖新状态。
///     </para>
///     <para>
///         Presentation model for the Check for Updates dialog: idle initially and only requests the network when the
///         user triggers it; closing the dialog cancels in-flight requests so late results cannot overwrite new state.
///     </para>
/// </summary>
public sealed class UpdateDialogViewModel : ObservableObject, IDisposable
{
    private readonly Func<bool, CancellationToken, Task<UpdateCheckResult>> _check;
    private readonly Action<string>                                         _openUrl;
    private readonly TimeProvider                                           _timeProvider;
    private readonly Action<Action>?                                        _dispatch;
    private CancellationTokenSource? _activeCheck;
    private ITimer?                  _cooldownTimer;
    private int                      _cooldownVersion;
    private bool                     _disposed;
    private string                   _message = "点击“检查更新”查询最新发布信息。";
    private string?                  _releasePageUrl;
    private DateTimeOffset?          _cooldownUntilUtc;
    private UpdateCheckStatus        _status = UpdateCheckStatus.Idle;

    public UpdateDialogViewModel(
        Func<CancellationToken, Task<UpdateCheckResult>> check, Action<string> openUrl,
        TimeProvider? timeProvider = null, Action<Action>? dispatch = null)
        : this((_, token) => check(token), openUrl, timeProvider, dispatch)
    {
    }

    public UpdateDialogViewModel(
        Func<bool, CancellationToken, Task<UpdateCheckResult>> check, Action<string> openUrl,
        TimeProvider? timeProvider = null, Action<Action>? dispatch = null)
    {
        _check        = check;
        _openUrl      = openUrl;
        _timeProvider = timeProvider ?? TimeProvider.System;
        var capturedContext = SynchronizationContext.Current;
        _dispatch = dispatch ?? (capturedContext is not null
            ? action => capturedContext.Post(_ => action(), null)
            : null);
        // 按钮主动重新检查或重试必须绕过普通成功缓存，但仍受来源限流规则约束。
        RetryCommand        = new AsyncCommand(() => CheckAsync(forceRefresh: true), _ => { });
        OpenPageCommand     = new RelayCommand(OpenReleasePage, () => CanOpenReleasePage);
        OpenReleasesCommand = new RelayCommand(OpenReleasesFallback);
    }

    public string LocalVersion => $"当前版本：{AppEnvironmentInfo.DisplayVersion}";

    public UpdateCheckStatus Status
    {
        get => _status;
        private set
        {
            if (!SetProperty(ref _status, value)) return;
            OnPropertyChanged(nameof(IsChecking));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(CanTriggerCheck));
            OnPropertyChanged(nameof(CanOpenReleasePage));
            OnPropertyChanged(nameof(ShowReleasesFallback));
            OnPropertyChanged(nameof(ActionLabel));
        }
    }

    public string Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    public bool IsChecking => _status == UpdateCheckStatus.Checking;

    public bool IsInCooldown => _cooldownUntilUtc is { } until && until > _timeProvider.GetUtcNow();

    public bool HasCooldownNotice => IsInCooldown;

    public string CooldownNotice => _cooldownUntilUtc is { } until && until > _timeProvider.GetUtcNow()
        ? $"冷却中，预计于 {until.ToLocalTime():HH:mm:ss} 后可重试。"
        : string.Empty;

    public bool CanRetry => _status is UpdateCheckStatus.Failed or UpdateCheckStatus.NoReleases;

    public bool CanTriggerCheck => !IsChecking && !IsInCooldown;

    public bool CanOpenReleasePage => _status == UpdateCheckStatus.UpdateAvailable && _releasePageUrl is not null;

    public bool ShowReleasesFallback => _status == UpdateCheckStatus.Failed;

    public string ActionLabel => _status switch
    {
        UpdateCheckStatus.Checking => "正在检查…",
        UpdateCheckStatus.Failed or UpdateCheckStatus.NoReleases => "重试",
        _ => "检查更新"
    };

    public AsyncCommand RetryCommand { get; }

    public RelayCommand OpenPageCommand { get; }

    public RelayCommand OpenReleasesCommand { get; }

    /// <summary>
    ///     <para>触发一次检查；检查中忽略重复触发，取消后不再更新状态。</para>
    ///     <para>Starts one check; duplicate triggers are ignored while checking, and cancelled checks do not update state.</para>
    /// </summary>
    public Task CheckAsync() => CheckAsync(forceRefresh: false);

    /// <summary>
    ///     <para>触发一次检查；<paramref name="forceRefresh" /> 为 true 时绕过普通成功缓存但仍遵守限流冷却。</para>
    ///     <para>
    ///         Starts one check; when <paramref name="forceRefresh" /> is true it bypasses the ordinary success cache
    ///         while still respecting rate-limit cooldown.
    ///     </para>
    /// </summary>
    public async Task CheckAsync(bool forceRefresh)
    {
        if (_disposed || _status == UpdateCheckStatus.Checking) return;
        _activeCheck?.Cancel();
        var source = new CancellationTokenSource();
        _activeCheck    = source;
        _releasePageUrl = null;
        Status  = UpdateCheckStatus.Checking;
        Message = "正在检查更新…";
        try
        {
            var result = await _check(forceRefresh, source.Token).ConfigureAwait(true);
            if (source.IsCancellationRequested || !ReferenceEquals(_activeCheck, source)) return;
            Apply(result);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // 弹窗关闭或重新触发：不把取消写为失败状态。
        }
        catch (Exception exception)
        {
            if (source.IsCancellationRequested || !ReferenceEquals(_activeCheck, source)) return;
            Apply(UpdateCheckResult.Failed($"检查更新失败：{exception.Message}"));
        }
        finally
        {
            if (ReferenceEquals(_activeCheck, source))
            {
                source.Dispose();
                _activeCheck = null;
            }
        }
    }

    /// <summary>
    ///     <para>写入一次检查结果并安排冷却到期自动恢复通知（不自动发起网络请求）。</para>
    ///     <para>Writes one check result and schedules cooldown expiry notification without issuing a network request.</para>
    /// </summary>
    internal void Apply(UpdateCheckResult result)
    {
        _releasePageUrl = result.ReleasePageUrl is { } url && GitHubReleaseUpdateChecker.IsTrustedReleasePageUrl(url)
            ? url
            : null;
        _cooldownUntilUtc = result.IsRateLimited ? result.RetryAfterUtc : null;
        ScheduleCooldownTimer(_cooldownUntilUtc);
        Status  = result.Status;
        Message = result.Message;
        NotifyCooldownChanged();
        OnPropertyChanged(nameof(CanOpenReleasePage));
        OnPropertyChanged(nameof(ShowReleasesFallback));
    }

    private void ScheduleCooldownTimer(DateTimeOffset? untilUtc)
    {
        CancelCooldownTimer();
        if (_disposed || untilUtc is not { } until) return;

        var delay = until - _timeProvider.GetUtcNow();
        if (delay <= TimeSpan.Zero)
        {
            _cooldownUntilUtc = null;
            return;
        }

        var version = _cooldownVersion;
        _cooldownTimer = _timeProvider.CreateTimer(_ =>
        {
            void RefreshOnExpiry()
            {
                if (_disposed || version != _cooldownVersion) return;
                CancelCooldownTimer();
                if (_cooldownUntilUtc is { } current && current <= _timeProvider.GetUtcNow())
                    _cooldownUntilUtc = null;
                NotifyCooldownChanged();
            }

            if (_dispatch is not null)
                _dispatch(RefreshOnExpiry);
            else
                RefreshOnExpiry();
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    private void CancelCooldownTimer()
    {
        _cooldownVersion++;
        var timer = Interlocked.Exchange(ref _cooldownTimer, null);
        timer?.Dispose();
    }

    private void NotifyCooldownChanged()
    {
        OnPropertyChanged(nameof(IsInCooldown));
        OnPropertyChanged(nameof(HasCooldownNotice));
        OnPropertyChanged(nameof(CooldownNotice));
        OnPropertyChanged(nameof(CanTriggerCheck));
    }

    private void OpenReleasesFallback()
    {
        try
        {
            _openUrl(ExternalLinkLauncher.ReleasesUrl);
        }
        catch (Exception exception)
        {
            Message = $"无法打开浏览器：{exception.Message}";
        }
    }

    /// <summary>
    ///     <para>打开经验证的发布页；地址不可信或启动失败时只更新提示文本，不抛出。</para>
    ///     <para>
    ///         Opens the validated release page; an untrusted address or launch failure only updates the message text
    ///         and never throws.
    ///     </para>
    /// </summary>
    internal void OpenReleasePage()
    {
        if (!CanOpenReleasePage || _releasePageUrl is not { } url) return;
        if (!GitHubReleaseUpdateChecker.IsTrustedReleasePageUrl(url)) return;
        try
        {
            _openUrl(url);
            Message = $"已在浏览器中打开发布页：{url}";
        }
        catch (Exception exception)
        {
            Message = $"无法打开浏览器：{exception.Message}";
        }
    }

    /// <summary>
    ///     <para>关闭时取消在途检查、释放冷却定时器并阻止迟到结果；重复调用安全。</para>
    ///     <para>Cancels any in-flight check, disposes the cooldown timer, and blocks late results; repeated calls are safe.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelCooldownTimer();
        _activeCheck?.Cancel();
        _activeCheck?.Dispose();
        _activeCheck = null;
    }
}

/// <summary>
///     <para>
///         第三方开源声明查看器的展示模型：三个文档标签、只读正文、全文查找、匹配导航、复制全文与打开本地文件。
///     </para>
///     <para>
///         Presentation model for the third-party notices viewer: three document tabs, read-only body, full-text
///         search, match navigation, copy-all and opening the local file.
///     </para>
/// </summary>
public sealed class LicenseViewerViewModel : ObservableObject
{
    private readonly Func<LicenseDocument, Task<string>> _openFile;
    private readonly Func<string, Task>                  _copyText;
    private readonly Func<CancellationToken, Task<LicenseLoadResult>> _loadDocuments;
    private readonly LicenseSearch                       _search = new();
    private readonly List<LicenseDocument>               _documents = [];
    private          int                                 _selectedIndex;
    private          string                              _query = string.Empty;
    private          string                              _status = "正在读取许可文档…";
    private          bool                                _isLoading = true;
    private          string?                             _error;
    private          int                                 _matchNumber;
    private          int                                 _matchCount;
    private          int?                                _selectionStart;
    private          int?                                _selectionEnd;
    private          int                                 _loadVersion;
    private          CancellationTokenSource?            _loadSource;

    public LicenseViewerViewModel(
        Func<LicenseDocument, Task<string>> openFile, Func<string, Task> copyText,
        Func<CancellationToken, Task<LicenseLoadResult>>? loadDocuments = null)
    {
        _openFile      = openFile;
        _copyText      = copyText;
        _loadDocuments = loadDocuments ??
                         (token => LicenseDocumentLoader.LoadAsync(AppContext.BaseDirectory, token));
        NextMatchCommand     = new RelayCommand(() => MoveMatch(forward: true), () => MatchCount > 0);
        PreviousMatchCommand = new RelayCommand(() => MoveMatch(forward: false), () => MatchCount > 0);
        CopyAllCommand       = new AsyncCommand(CopyAllAsync, exception => Error = $"复制失败：{exception.Message}");
        OpenFileCommand      = new AsyncCommand(OpenCurrentFileAsync, exception => Error = $"无法打开文件：{exception.Message}");
    }

    public IReadOnlyList<LicenseDocument> Documents => _documents;

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public string? Error
    {
        get => _error;
        private set
        {
            if (!SetProperty(ref _error, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _error is not null;

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (value < 0 || value >= _documents.Count) return;
            if (!SetProperty(ref _selectedIndex, value)) return;
            OnPropertyChanged(nameof(CurrentDocument));
            OnPropertyChanged(nameof(CurrentTitle));
            OnPropertyChanged(nameof(CurrentFileName));
            OnPropertyChanged(nameof(CurrentContent));
            RecomputeSearch();
        }
    }

    public LicenseDocument? CurrentDocument =>
        _documents.Count == 0 ? null : _documents[Math.Clamp(_selectedIndex, 0, _documents.Count - 1)];

    public string CurrentTitle => CurrentDocument?.Title ?? string.Empty;
    public string CurrentFileName => CurrentDocument?.FileName ?? string.Empty;
    public string CurrentContent => CurrentDocument?.Content ?? string.Empty;

    public string Query
    {
        get => _query;
        set
        {
            if (!SetProperty(ref _query, value ?? string.Empty)) return;
            RecomputeSearch();
        }
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public int MatchNumber
    {
        get => _matchNumber;
        private set
        {
            if (!SetProperty(ref _matchNumber, value)) return;
            OnPropertyChanged(nameof(MatchSummary));
        }
    }

    public int MatchCount
    {
        get => _matchCount;
        private set
        {
            if (!SetProperty(ref _matchCount, value)) return;
            NextMatchCommand.RaiseCanExecuteChanged();
            PreviousMatchCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(HasMatches));
            OnPropertyChanged(nameof(MatchSummary));
        }
    }

    public bool HasMatches => _matchCount > 0;

    /// <summary>
    ///     <para>搜索匹配摘要：无查询时为空；有查询无匹配为“0 / 0”；否则显示“当前 / 总数”，截断时附加说明。</para>
    ///     <para>
    ///         Search summary: empty without a query; "0 / 0" with a query and no matches; otherwise "current / total"
    ///         with a truncation note when applicable.
    ///     </para>
    /// </summary>
    public string MatchSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_query)) return string.Empty;
            if (_matchCount == 0) return "0 / 0";
            var text = $"{MatchNumber} / {_matchCount}";
            return _search.IsTruncated ? $"{text}（仅显示前 {_matchCount} 个）" : text;
        }
    }

    /// <summary>
    ///     <para>当前匹配的选区起止（供视图设置 TextBox 选区并滚动到可见位置）；无匹配时为 null。</para>
    ///     <para>
    ///         Selection start/end of the current match for the view to select and scroll into view; null without a
    ///         match.
    ///     </para>
    /// </summary>
    public int? SelectionStart
    {
        get => _selectionStart;
        private set => SetProperty(ref _selectionStart, value);
    }

    public int? SelectionEnd
    {
        get => _selectionEnd;
        private set => SetProperty(ref _selectionEnd, value);
    }

    /// <summary>
    ///     <para>当前文档在本机磁盘上的绝对路径；未加载文档时为 null。</para>
    ///     <para>The absolute local disk path of the current document; null before documents load.</para>
    /// </summary>
    internal string? CurrentFilePath =>
        CurrentDocument is { } document ? Path.Combine(AppContext.BaseDirectory, document.FileName) : null;

    public RelayCommand NextMatchCommand { get; }
    public RelayCommand PreviousMatchCommand { get; }
    public AsyncCommand CopyAllCommand { get; }
    public AsyncCommand OpenFileCommand { get; }

    /// <summary>
    ///     <para>异步加载随发布复制的三个许可文本；失败时显示含文件名的原因，不显示残缺集合。</para>
    ///     <para>
    ///         Asynchronously loads the three license texts copied with the release; failures show a reason with the
    ///         file name and never a partial collection.
    ///     </para>
    /// </summary>
    public Task LoadAsync() => LoadAsync(CancellationToken.None);

    /// <summary>
    ///     <para>异步加载随发布复制的三个许可文本；重复触发或取消时忽略迟到结果，失败时显示含文件名的原因。</para>
    ///     <para>
    ///         Asynchronously loads the three license texts copied with the release; superseded or cancelled loads ignore
    ///         late results, and failures show a reason with the file name.
    ///     </para>
    /// </summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        var version = Interlocked.Increment(ref _loadVersion);
        _loadSource?.Cancel();
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loadSource = source;
        IsLoading   = true;
        Error       = null;
        Status      = "正在读取许可文档…";
        try
        {
            var result = await _loadDocuments(source.Token).ConfigureAwait(true);
            if (source.IsCancellationRequested || version != _loadVersion) return;
            if (!result.Succeeded)
            {
                Error  = result.Error;
                Status = "许可文档读取失败";
                return;
            }

            _documents.Clear();
            _documents.AddRange(result.Documents);
            _selectedIndex = 0;
            OnPropertyChanged(nameof(Documents));
            OnPropertyChanged(nameof(SelectedIndex));
            OnPropertyChanged(nameof(CurrentDocument));
            OnPropertyChanged(nameof(CurrentTitle));
            OnPropertyChanged(nameof(CurrentFileName));
            OnPropertyChanged(nameof(CurrentContent));
            RecomputeSearch();
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // 关闭窗口或被新的重试覆盖：不将取消显示为读取失败。
        }
        catch (Exception exception)
        {
            if (source.IsCancellationRequested || version != _loadVersion) return;
            Error  = $"无法读取许可文档：{exception.Message}";
            Status = "许可文档读取失败";
        }
        finally
        {
            if (ReferenceEquals(_loadSource, source))
            {
                source.Dispose();
                _loadSource = null;
                IsLoading   = false;
            }
        }
    }

    /// <summary>
    ///     <para>取消当前正在进行的许可文档加载；供视图卸载时调用。</para>
    ///     <para>Cancels any in-flight license document load; called when the view unloads.</para>
    /// </summary>
    internal void CancelLoad()
    {
        Interlocked.Increment(ref _loadVersion);
        _loadSource?.Cancel();
    }

    private void RecomputeSearch()
    {
        if (_documents.Count == 0)
        {
            _search.Clear();
            MatchCount    = 0;
            MatchNumber   = 0;
            SelectionStart = null;
            SelectionEnd   = null;
            if (!IsLoading && Error is null) Status = "尚无许可文档。";
            return;
        }

        _search.Search(CurrentContent, _query);
        MatchCount    = _search.Count;
        MatchNumber   = _search.CurrentNumber;
        ApplySelection();
    }

    private void MoveMatch(bool forward)
    {
        if (_search.Count == 0) return;
        if (forward) _search.MoveNext();
        else _search.MovePrevious();
        MatchNumber = _search.CurrentNumber;
        ApplySelection();
    }

    private void ApplySelection()
    {
        var offset = _search.CurrentOffset;
        if (offset is null || _search.Count == 0)
        {
            SelectionStart = null;
            SelectionEnd   = null;
        }
        else
        {
            SelectionStart = offset.Value;
            SelectionEnd   = offset.Value + _search.CurrentLength;
        }

        Status = string.IsNullOrWhiteSpace(_query)
            ? $"共 {_documents.Count} 份文档；正文只读，Ctrl+F 搜索。"
            : MatchCount == 0
                ? "未找到匹配项。"
                : $"找到 {MatchCount} 个匹配{(MatchNumber > 0 ? $"（第 {MatchNumber} 个）" : string.Empty)}。";
    }

    private async Task CopyAllAsync()
    {
        if (CurrentDocument is not { } document) return;
        await _copyText(document.Content);
        Status = $"已复制“{document.Title}”全文。";
    }

    private async Task OpenCurrentFileAsync()
    {
        if (CurrentDocument is not { } document) return;
        var path = await _openFile(document);
        Status = path.Length > 0 ? $"已打开 {path}" : "无法在文件夹中定位该文件。";
    }

    /// <summary>
    ///     <para>切换到指定索引的文档标签；供视图同步标签选中与正文。</para>
    ///     <para>Selects the document tab at the given index; lets the view sync tab selection and body.</para>
    /// </summary>
    internal void SelectDocument(int index) => SelectedIndex = index;
}
