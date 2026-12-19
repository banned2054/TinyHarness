using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;

namespace TinyHarness.Core.Services.Session;

/// <summary>
///     <para>单次运行的有界控制邮箱；暂停只等待安全边界，取消传递给原执行栈。</para>
///     <para>
///         A bounded control mailbox for one run; pause waits at safe boundaries and cancellation reaches the existing
///         stack.
///     </para>
/// </summary>
internal sealed class SessionRunControl : IDisposable
{
    internal const int MaxAcceptedAmendments = 256;

    internal ImageInputAvailability? ImageAvailability { get; set; }
    private readonly CancellationTokenSource       _cancel;
    private readonly object                        _gate           = new();
    private readonly Queue<SessionHistoryItem>     _history        = new();
    private readonly Queue<RunAmendment>           _pending        = new();
    private readonly TaskCompletionSource          _ready          = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<CancellationTokenSource> _retiredSignals = [];
    private readonly SemaphoreSlim                 _submissionGate = new(1, 1);
    private readonly Func<string?>?                _persistenceFailure;

    private int                     _accepted;
    private CancellationTokenSource _amendmentSignal = new();
    private int                     _characters;
    private bool                    _ended;
    private long                    _minimumEncodedImageBytes;
    private long                    _pauseRevision;
    private TaskCompletionSource?   _resume;

    internal SessionRunControl(
        SessionRun run, Func<RunAmendment, CancellationToken, Task> apply, CancellationToken cancellationToken,
        bool deferAmendmentHistory = false, Func<string?>? persistenceFailure = null)
    {
        Run        = run;
        ApplyAsync = apply;
        _cancel    = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        AmendmentHistoryReady = !deferAmendmentHistory;
        _persistenceFailure = persistenceFailure;
    }

    internal SessionRun                                  Run        { get; }
    internal Func<RunAmendment, CancellationToken, Task> ApplyAsync { get; }
    internal string? PersistenceFailure => _persistenceFailure?.Invoke();
    internal IReadOnlyList<ToolDefinition> ModelTools { get; set; } = [];

    internal void CheckPersistence()
    {
        if (PersistenceFailure is { } failure) throw new RunJournalUnavailableException(failure);
    }

    internal CancellationToken Token => _cancel.Token;

    internal long PauseRevision => Interlocked.Read(ref _pauseRevision);

    internal bool InitialUserHistoryCommitted { get; set; }

    // 在补充受理锁内读写；先保存补充原话，再按初始用户消息的顺序补写展示记录。
    internal bool AmendmentHistoryReady { get; private set; }

    internal bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _resume is not null;
            }
        }
    }

    internal bool HasAmendments
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count > 0;
            }
        }
    }

    internal CancellationToken AmendmentToken
    {
        get
        {
            lock (_gate)
            {
                return _amendmentSignal.Token;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _ended = true;
            _ready.TrySetCanceled();
            _resume?.TrySetCanceled();
            _cancel.Dispose();
            _amendmentSignal.Dispose();
            foreach (var signal in _retiredSignals) signal.Dispose();
        }
    }

    internal void Ready() => _ready.TrySetResult();

    /// <summary>
    ///     <para>补写首个模型前已受理的补充展示记录，并恢复受理时同步写入展示记录。</para>
    ///     <para>Writes display history for early amendments and lets later acceptances write it inline.</para>
    /// </summary>
    internal async Task OpenAmendmentHistoryAsync(
        Func<IReadOnlyList<RunAmendment>, Task> persist, CancellationToken cancellationToken)
    {
        await _submissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckPersistence();
            if (AmendmentHistoryReady) return;
            RunAmendment[] accepted;
            lock (_gate)
            {
                accepted = _pending.ToArray();
            }

            await persist(accepted).ConfigureAwait(false);
            AmendmentHistoryReady = true;
        }
        finally
        {
            _submissionGate.Release();
        }
    }

    internal void RecordHistory(SessionHistoryItem item)
    {
        lock (_gate)
        {
            _history.Enqueue(item);
        }
    }

    internal IReadOnlyList<SessionHistoryItem> DrainHistory()
    {
        lock (_gate)
        {
            var result = _history.ToArray();
            _history.Clear();
            return result;
        }
    }

    internal bool Pause()
    {
        lock (_gate)
        {
            if (_ended) return false;
            if (_resume is null)
            {
                _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Interlocked.Increment(ref _pauseRevision);
            }
            return true;
        }
    }

    internal bool Resume()
    {
        lock (_gate)
        {
            if (_ended) return false;
            _resume?.TrySetResult();
            _resume = null;
            return true;
        }
    }

    internal bool Cancel()
    {
        lock (_gate)
        {
            if (_ended) return false;
            _cancel.Cancel();
            return true;
        }
    }

    internal async Task WaitAsync(Func<string, ValueTask> publish, CancellationToken cancellationToken)
    {
        await _submissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckPersistence();
        }
        finally
        {
            _submissionGate.Release();
        }
        var announced = false;
        while (true)
        {
            Task? wait;
            lock (_gate)
            {
                wait = _resume?.Task;
            }

            if (wait is null) break;
            if (!announced)
            {
                await publish("paused").ConfigureAwait(false);
                announced = true;
            }

            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (announced) await publish("running").ConfigureAwait(false);
    }

    internal async Task<bool> TryFinishAsync(CancellationToken cancellationToken)
    {
        await _submissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckPersistence();
            lock (_gate)
            {
                if (_pending.Count > 0 || _resume is not null) return false;
                _ended = true;
                return true;
            }
        }
        finally
        {
            _submissionGate.Release();
        }
    }

    internal async Task EnqueueAsync(RunAmendment amendment, Func<Task> persist, CancellationToken cancellationToken)
    {
        await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _submissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckPersistence();
            lock (_gate)
            {
                if (_ended)
                    throw new InvalidOperationException("The run no longer accepts amendments; submit a new turn.");
                if (_pending.Count >= 32 || _accepted >= MaxAcceptedAmendments || _characters + amendment.Text.Length > 65_536)
                    throw new InvalidOperationException("The run amendment queue is full; wait for a safe boundary.");
                if (amendment.ImageInput is { } fact)
                    UserImageRequestProjection.ValidateImageBytes(_pending.Where(item => item.ImageInput is not null)
                        .Select(item => item.ImageInput!.Input).Append(fact.Input), _minimumEncodedImageBytes);
            }

            await persist().ConfigureAwait(false);
            lock (_gate)
            {
                _pending.Enqueue(amendment);
                _characters += amendment.Text.Length;
                _accepted++;
                _amendmentSignal.Cancel();
            }
        }
        finally
        {
            _submissionGate.Release();
        }
    }

    internal void SetImageAdmissionFloor(long encodedBytes)
    {
        lock (_gate) _minimumEncodedImageBytes = encodedBytes;
    }

    internal (long Pause, int Accepted) CaptureModelRequestVersion()
    {
        lock (_gate) return (_pauseRevision, _accepted);
    }

    /// <summary>
    ///     <para>图片读取后在补充受理边界复核暂停、输入版本和持久化健康，确认本次模型派发。</para>
    ///     <para>After image reads, commits model dispatch at the amendment boundary if pause, input version and journal health allow it.</para>
    /// </summary>
    internal async Task<bool> TryCommitModelRequestAsync((long Pause, int Accepted) version, CancellationToken cancellationToken)
    {
        await _submissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckPersistence();
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_ended || _resume is not null || _pending.Count != 0 || version != (_pauseRevision, _accepted))
                    return false;

                _minimumEncodedImageBytes = 0;
                return true;
            }
        }
        finally
        {
            _submissionGate.Release();
        }
    }

    /// <summary>
    ///     <para>与补充输入的持久化和受理串行提交；已有待处理补充时拒绝提交。</para>
    ///     <para>Serializes a commit with durable amendment acceptance; rejects it when an amendment is pending.</para>
    /// </summary>
    internal async Task<bool> TryCommitBeforeAmendmentAsync(
        Action commit, CancellationToken cancellationToken, Func<CancellationToken, Task>? validateTarget = null)
    {
        await _submissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckPersistence();
            if (HasAmendments) return false;

            if (validateTarget is not null)
            {
                await validateTarget(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                CheckPersistence();
                if (HasAmendments) return false;
            }
            commit();
            return true;
        }
        finally
        {
            _submissionGate.Release();
        }
    }

    /// <summary>
    ///     <para>等待恢复，并在暂停、取消及补充受理的同步边界启动读图请求。</para>
    ///     <para>Waits for resume and starts image observation at the synchronized pause, cancel and amendment boundary.</para>
    /// </summary>
    internal async Task<bool> TryCommitImageObservationAsync(
        bool onDemand, Action commit, Func<string, ValueTask> publish, CancellationToken cancellationToken)
    {
        while (true)
        {
            var pauseRevision = PauseRevision;
            await WaitAsync(publish, cancellationToken).ConfigureAwait(false);
            await _submissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                CheckPersistence();
                lock (_gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_ended || (onDemand && _pending.Count != 0)) return false;
                    if (_resume is not null || pauseRevision != _pauseRevision) continue;
                    commit();
                    return true;
                }
            }
            finally
            {
                _submissionGate.Release();
            }
        }
    }

    /// <summary>
    ///     <para>将挂起进程的恢复与暂停、取消及补充受理串行化；提交动作必须同步。</para>
    ///     <para>Serializes resuming the suspended process with pause, cancellation and amendment acceptance; the commit must be synchronous.</para>
    /// </summary>
    internal void CommitStdioStart(long pauseRevision, Action resume, CancellationToken cancellationToken)
    {
        // 不能等待正在持久化的补充：调用方仍持有 Windows 启动所需的资源。
        if (!_submissionGate.Wait(0, cancellationToken))
            throw new InvalidOperationException("Run input is being saved; the suspended MCP process was not resumed.");

        try
        {
            CheckPersistence();
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_ended || _pending.Count != 0)
                    throw new InvalidOperationException("Run input changed; the suspended MCP process was not resumed.");
                if (_resume is not null || _pauseRevision != pauseRevision) throw new StdioStartPausedException();
                resume();
            }
        }
        finally
        {
            _submissionGate.Release();
        }
    }

    internal async Task<IReadOnlyList<RunAmendment>> DrainAsync(CancellationToken cancellationToken)
    {
        await _submissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckPersistence();
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_resume is not null || _pending.Count == 0) return [];
                var batch = _pending.ToArray();
                _pending.Clear();
                _characters = 0;

                _retiredSignals.Add(_amendmentSignal);
                _amendmentSignal = new CancellationTokenSource();
                return batch;
            }
        }
        finally
        {
            _submissionGate.Release();
        }
    }

    internal async Task SealAsync()
    {
        await _submissionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                _ended = true;
            }

            _ready.TrySetCanceled();
        }
        finally
        {
            _submissionGate.Release();
        }
    }
}

internal sealed class StdioStartPausedException() : Exception("The run paused before the MCP process was resumed.");

internal sealed class RunJournalUnavailableException(string failure)
    : InvalidOperationException("The session journal is unhealthy; reopen it before continuing.")
{
    internal string Failure { get; } = failure;
}
