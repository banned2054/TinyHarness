using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     内存单向管道流：写入按块排队，读取可任意部分读取；关闭写端后读取干净 EOF，Dispose 唤醒
///     所有等待中的读取。用于在测试中模拟 runner 的双管道，不触碰 OS 资源。
///     An in-memory unidirectional pipe stream: writes enqueue chunks and reads
///     may consume any partial amount; closing the write side yields a clean EOF
///     while Dispose wakes pending readers. It simulates the runner's two pipes
///     in tests without touching OS resources.
/// </summary>
internal sealed class MemoryPipeStream : Stream
{
    private readonly Queue<byte[]> _chunks  = new();
    private readonly SemaphoreSlim _signal  = new(0);
    private          byte[]        _current = [];
    private          int           _currentOffset;
    private          bool          _writeClosed;

    public override bool CanRead  => !_writeClosed;
    public override bool CanSeek  => false;
    public override bool CanWrite => !_writeClosed;
    public override long Length   => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>
    ///     模拟对端关闭连接：不再接受写入；已缓冲的数据仍可被读端读完后见到干净 EOF（与真实
    ///     管道语义一致），等待中的读取立即被唤醒。
    ///     Simulates the peer closing the connection: no further writes are
    ///     accepted; already-buffered data stays readable until the reader sees a
    ///     clean EOF (matching real pipe semantics), and pending reads wake
    ///     immediately.
    /// </summary>
    public void DropConnection()
    {
        lock (_chunks)
        {
            _writeClosed = true;
        }

        _signal.Release();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var copy = new byte[count];
        Array.Copy(buffer, offset, copy, 0, count);
        lock (_chunks)
        {
            if (_writeClosed) throw new IOException("The pipe is closed.");

            _chunks.Enqueue(copy);
        }

        _signal.Release();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.ToArray(), 0, buffer.Length);
        return ValueTask.CompletedTask;
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        while (true)
        {
            lock (_chunks)
            {
                if (TryTakeChunk(buffer.AsSpan(offset, count), out var copied)) return copied;

                if (_writeClosed) return 0;
            }

            _signal.Wait();
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            lock (_chunks)
            {
                if (TryTakeChunk(buffer.Span, out var copied)) return copied;

                if (_writeClosed) return 0;
            }

            await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private bool TryTakeChunk(Span<byte> destination, out int copied)
    {
        if (_currentOffset == _current.Length && _chunks.Count > 0)
        {
            _current       = _chunks.Dequeue();
            _currentOffset = 0;
        }

        var available = _current.Length - _currentOffset;
        if (available == 0)
        {
            copied = 0;
            return _writeClosed;
        }

        copied = Math.Min(destination.Length, available);
        _current.AsSpan(_currentOffset, copied).CopyTo(destination);
        _currentOffset += copied;
        return true;
    }

    public override void Close()
    {
        lock (_chunks)
        {
            _writeClosed = true;
        }

        _signal.Release();
        base.Close();
    }

    protected override void Dispose(bool disposing)
    {
        DropConnection();
        base.Dispose(disposing);
    }

    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
///     录制式输出捕获器：记录每个块与 Discard 调用，用于断言后端的输出推送与终态语义。
///     A recording output capture: records every chunk and Discard call so tests
///     can assert the backend's output pushing and end-state semantics.
/// </summary>
internal sealed class RecordingOutputCapture : IProcessOutputCapture
{
    private readonly StringBuilder _content = new();

    public List<string> Chunks    { get; } = [];
    public bool         Discarded { get; private set; }
    public bool         Completed { get; private set; }

    public string Content => _content.ToString();

    public ValueTask AppendAsync(ReadOnlyMemory<char> chunk, CancellationToken cancellationToken)
    {
        var text = new string(chunk.Span);
        Chunks.Add(text);
        if (!chunk.IsEmpty) _content.Append(text);

        return ValueTask.CompletedTask;
    }

    public CapturedProcessOutput Complete()
    {
        Completed = true;
        return new CapturedProcessOutput(_content.ToString(), false, _content.Length, null);
    }

    public void Discard()
    {
        Discarded = true;
    }
}

/// <summary>
///     Fake runner 启动器：用内存管道构造连接，把"runner 进程"表现为一个脚本化 body 任务；
///     Kill/Dispose 取消 body 并丢弃管道，模拟进程终止与断管道。
///     Fake runner launcher: builds connections from memory pipes and expresses
///     the "runner process" as a scripted body task; Kill/Dispose cancels the
///     body and drops the pipes, simulating process termination and pipe breaks.
/// </summary>
internal sealed class FakeSandboxRunnerLauncher : ISandboxRunnerLauncher
{
    /// <summary>
    ///     runner body：downstream 是父→runner 管道，upstream 是 runner→父管道；endToken 在
    ///     Kill/Dispose 时取消。
    ///     The runner body: downstream is the parent→runner pipe, upstream is the
    ///     runner→parent pipe; endToken cancels on Kill/Dispose.
    /// </summary>
    public required Func<Stream, Stream, CancellationToken, Task> RunnerBody { get; init; }

    /// <summary>
    ///     设置后 LaunchAsync 直接抛出该异常，用于模拟 runner 启动失败；OperationCanceledException
    ///     会被后端原样透传，其余异常被映射为 ProcessExecutionStartException。
    ///     When set, LaunchAsync throws it directly to simulate a failed launch;
    ///     OperationCanceledException passes through the backend untouched while
    ///     any other exception maps to ProcessExecutionStartException.
    /// </summary>
    public Exception? ThrowOnLaunch { get; init; }

    public RunnerLaunchRequest? LastRequest { get; private set; }

    public Task<SandboxRunnerConnection> LaunchAsync(RunnerLaunchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ThrowOnLaunch is not null) throw ThrowOnLaunch;

        LastRequest = request;

        var downstream = new MemoryPipeStream();
        var upstream   = new MemoryPipeStream();
        // 与真实 launcher 同形：非 Disabled 时创建外层 Job（空 Job = 无后代，是合法的整树退出证据）。
        var processTree = request.ProcessTreeMode == SandboxProcessTreeMode.Disabled
            ? null
            : SandboxProcessTreeJob.Create();
        var connection = new FakeRunnerConnection(downstream, upstream, processTree);
        connection.StartBody(RunnerBody);
        return Task.FromResult<SandboxRunnerConnection>(connection);
    }

    private sealed class FakeRunnerConnection(
        MemoryPipeStream downstream, MemoryPipeStream upstream, SandboxProcessTreeJob? processTree)
        : SandboxRunnerConnection(downstream, upstream)
    {
        private readonly CancellationTokenSource _endSource = new();

        private readonly TaskCompletionSource<bool> _killSignal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Task                   _body        = Task.CompletedTask;
        private SandboxProcessTreeJob? _processTree = processTree;

        /// <summary>
        ///     <para>
        ///         外层 Job 的所有权与真实连接一致：未被 <see cref="DetachProcessTree" /> 取走时归连接（由 Dispose 释放），
        ///         取走后归调用方（backend / 后台追踪器）。
        ///     </para>
        ///     <para>
        ///         Outer-job ownership matches the real connection: an untaken job belongs to the connection (released by
        ///         Dispose), and a detached job belongs to the caller (the backend or the background tracker).
        ///     </para>
        /// </summary>
        internal override SandboxProcessTreeJob? ProcessTree => _processTree;

        internal override SandboxProcessTreeJob? DetachProcessTree() =>
            Interlocked.Exchange(ref _processTree, null);

        public void StartBody(Func<Stream, Stream, CancellationToken, Task> body)
        {
            _body = Task.Run(() => body(Downstream, Upstream, _endSource.Token));
        }

        /// <summary>
        ///     body 自然结束或 Kill 发出信号都算"进程已退出"；仅当二者都未发生且超时才返回
        ///     false。Task.WhenAny 不会因 body 故障/取消而抛出，异常结果按已退出处理。
        ///     A body that finished or a Kill signal both mean "the fake process
        ///     exited"; only when neither happens before the deadline does this
        ///     return false. Task.WhenAny never throws for a faulted/cancelled
        ///     body, and such an outcome still counts as exited.
        /// </summary>
        public override async Task<bool> WaitForExitAsync(TimeSpan timeout)
        {
            try
            {
                await Task.WhenAny(_body, _killSignal.Task).WaitAsync(timeout).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public override void Kill()
        {
            _killSignal.TrySetResult(true);
            _endSource.Cancel();
            downstream.DropConnection();
            upstream.DropConnection();
        }

        public override void Dispose()
        {
            _killSignal.TrySetResult(true);
            _endSource.Cancel();
            downstream.Dispose();
            upstream.Dispose();
            // 未被 detach 取走时由连接释放外层 Job；已取走则为 null，绝不重复释放。
            Interlocked.Exchange(ref _processTree, null)?.Dispose();
            _endSource.Dispose();
        }
    }
}

/// <summary>
///     记录 refresh payload 的 fake setup 调用器。
///     A fake setup invoker that records refresh payloads.
/// </summary>
internal sealed class FakeSetupInvoker : ISandboxSetupInvoker
{
    public List<SandboxSetupPayload> RefreshPayloads { get; } = [];
    public Exception?                ThrowOnRefresh  { get; set; }

    public Task RefreshAsync(SandboxSetupPayload payload, CancellationToken cancellationToken)
    {
        RefreshPayloads.Add(payload);
        if (ThrowOnRefresh is not null) throw ThrowOnRefresh;

        return Task.CompletedTask;
    }
}

/// <summary>
///     Fake 凭据源：返回固定账户（SID 用已知格式解析）。
///     A fake credential source returning a fixed account (SID parsed from a
///     well-formed string).
/// </summary>
internal sealed class FakeCredentialSource(string username) : ISandboxCredentialSource
{
    public FakeCredentialSource() : this("TinyHarnessOffline")
    {
    }

    public WindowsSandboxAccount Account { get; } = CreateAccount(username);

    public Task<WindowsSandboxAccount> LoadOfflineAccount(CancellationToken cancellationToken = default) =>
        Task.FromResult(Account);

    public Task<WindowsSandboxAccount> LoadOnlineAccount(CancellationToken cancellationToken = default) =>
        Task.FromResult(Account);

    public Task<WindowsSandboxAccount> LoadAuthorizedOfflineAccount(CancellationToken cancellationToken = default) =>
        Task.FromResult(Account);

    public Task<WindowsSandboxAccount> LoadAuthorizedOnlineAccount(CancellationToken cancellationToken = default) =>
        Task.FromResult(Account);

    private static WindowsSandboxAccount CreateAccount(string accountUsername)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        return new WindowsSandboxAccount(accountUsername, "test-password",
                                         new SecurityIdentifier("S-1-5-21-100-200-300-404"));
    }
}

/// <summary>
///     Fake 私有桌面工厂：不创建 OS 桌面，仅提供协议所需的名称。
///     A fake private desktop factory: no OS desktop is created, only the
///     protocol-visible name.
/// </summary>
internal sealed class FakeDesktopFactory : ISandboxDesktopFactory
{
    public const string DesktopName = "TinyHarnessDesktop-0123456789abcdef0123456789abcdef";

    public List<string> GrantedSids { get; } = [];

    public PrivateDesktop CreatePrivateDesktop(SecurityIdentifier sandboxAccountSid)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        GrantedSids.Add(sandboxAccountSid.Value);
        return new PrivateDesktop(DesktopName, IntPtr.Zero);
    }
}

/// <summary>
///     <para>
///         在临时目录中布置一个"已就绪"的沙箱 home：组件占位文件、有效 marker、cap_sid 表和
///         users 文件（密码为格式合法的占位 base64，不做 DPAPI 解密）。另提供一个独立的
///         <see cref="WorkspaceRoot" />：沙箱 home 内的 runtime-tmp-v2 容器受保护，覆盖它的写根会被拒绝，
///         因此策略工作区/TEMP 不能再落在 home 本身。
///     </para>
///     <para>
///         Lays out a "ready" sandbox home inside a temp directory: placeholder component files, a valid
///         marker, a cap_sid table, and a users file (the password is structurally valid placeholder
///         base64, never DPAPI-decrypted). It also exposes an independent <see cref="WorkspaceRoot" />:
///         the runtime-tmp-v2 container under the home is protected and write roots covering it are
///         refused, so policy workspaces/temp roots must never be the home itself.
///     </para>
/// </summary>
internal sealed class SandboxTestHome : IDisposable
{
    private readonly TestTempDir _directory;
    private readonly TestTempDir _workspace = new();

    public SandboxTestHome(string? parentDirectory = null)
    {
        _directory = new TestTempDir(parentDirectory);
        var home      = _directory.Root;
        var setupExe  = _directory.WriteBytes("setup.exe", [0x4d, 0x5a]);
        var runnerExe = _directory.WriteBytes("runner.exe", [0x4d, 0x5a]);
        _directory.WriteFile(".sandbox/setup_marker.json",
                             """{"version":5,"offline_username":"TinyHarnessOffline","online_username":"TinyHarnessOnline","created_at":"2026-10-09T00:00:00Z","proxy_ports":[],"allow_local_binding":false,"read_roots":[],"write_roots":[]}""");
        _directory.WriteFile("cap_sid",
                             """{"workspace":"S-1-5-21-11-11-11-11","readonly":"S-1-5-21-22-22-22-22","workspace_by_cwd":{},"writable_root_by_path":{}}""");
        _directory.WriteFile(".sandbox-secrets/sandbox_users.json",
                             """{"version":5,"offline":{"username":"TinyHarnessOffline","password":"QUJDRA=="},"online":{"username":"TinyHarnessOnline","password":"QUJDRA=="}}""");
        Components = new WindowsSandboxComponents
        {
            SetupExecutablePath  = setupExe,
            RunnerExecutablePath = runnerExe,
            SandboxHome          = home
        };
    }

    public WindowsSandboxComponents Components { get; }

    internal static void WriteCompletedMarker(string home, bool allowTcpLoopback = false)
    {
        var components = new WindowsSandboxComponents
        {
            SandboxHome = home, AllowTcpLoopback = allowTcpLoopback, SetupExecutablePath = "", RunnerExecutablePath = ""
        };
        Directory.CreateDirectory(components.SandboxDirectory);
        File.WriteAllText(components.MarkerPath, JsonSerializer.Serialize(new SandboxSetupMarker
        {
            Version          = components.RequiredSetupVersion,
            AllowTcpLoopback = allowTcpLoopback,
            OfflineUsername = components.OfflineUsername,
            OnlineUsername  = components.OnlineUsername
        }, WindowsSandboxJsonContext.Default.SandboxSetupMarker));
    }

    /// <summary>
    ///     <para>独立于沙箱 home 的工作区/临时根目录，供策略工作区与 TEMP 使用。</para>
    ///     <para>The workspace/temp root independent of the sandbox home, used for policy workspaces and TEMP.</para>
    /// </summary>
    public string WorkspaceRoot => _workspace.Root;

    public void Dispose()
    {
        SandboxProvisionLeaseStore.TryDeleteLeaseForHome(Components.SandboxHome);
        _directory.Dispose();
        _workspace.Dispose();
    }
}

/// <summary>
///     <para>
///         录制式槽位租约：记录终结实参、移交与安全网 Dispose，并按"恰好终结一次"的真实契约收敛重复调用。
///     </para>
///     <para>
///         A recording slot lease: it records finalization arguments, hand-off, and safety-net Dispose, and converges
///         repeated calls on the real "exactly one finalization" contract.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeRuntimeTempSlotLease(
    int                                  slotIndex,
    SandboxRuntimeTempSlot               slot,
    SecurityIdentifier                   capabilitySid,
    IReadOnlyList<SecurityIdentifier>?   foreignCapabilitySids = null) : ISandboxRuntimeTempSlotLease
{
    private readonly Lock                                 _gate = new();
    private readonly List<(bool WholeTreeExitConfirmed, int SlotIndex)> _retireArguments = [];

    private bool                          _concluded;
    private int                           _disposeCalls;
    private int                           _handOffCalls;
    private int                           _localHandleReleaseCalls;
    private int                           _retireCalls;
    private SandboxRuntimeTempSlotState   _state = SandboxRuntimeTempSlotState.Running;

    /// <summary>
    ///     <para>终结抛出的异常（模拟回收失败）；记录实参后抛出。</para>
    ///     <para>The exception thrown by finalization (simulated reclamation failure), thrown after recording arguments.</para>
    /// </summary>
    public Exception? ThrowOnRetire { get; init; }

    /// <summary>
    ///     <para>移交抛出的异常（模拟落盘失败）。</para>
    ///     <para>The exception thrown by the hand-off (simulated persistence failure).</para>
    /// </summary>
    public Exception? ThrowOnHandOff { get; init; }

    /// <summary>
    ///     <para>最近一次移交的外层 Job；移交后所有权归追踪器，测试自行收尾。</para>
    ///     <para>The latest handed-off outer job; the tracker owns it after the hand-off and tests clean it up.</para>
    /// </summary>
    public SandboxProcessTreeJob? HandedOffTree { get; private set; }

    public int SlotIndex => slotIndex;

    public SandboxRuntimeTempSlot Slot => slot;

    public SecurityIdentifier CapabilitySid => capabilitySid;

    public SandboxRuntimeTempSlotState State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    public IReadOnlyList<SecurityIdentifier> ForeignCapabilitySids => foreignCapabilitySids ?? [];

    /// <summary>
    ///     <para>RetireAsync 调用次数（含重复调用）。</para>
    ///     <para>The number of RetireAsync calls, repeated calls included.</para>
    /// </summary>
    public int RetireCalls
    {
        get
        {
            lock (_gate) return _retireCalls;
        }
    }

    /// <summary>
    ///     <para>HandOffToBackgroundAsync 调用次数。</para>
    ///     <para>The number of HandOffToBackgroundAsync calls.</para>
    /// </summary>
    public int HandOffCalls
    {
        get
        {
            lock (_gate) return _handOffCalls;
        }
    }

    /// <summary>
    ///     <para>DisposeAsync 调用次数。</para>
    ///     <para>The number of DisposeAsync calls.</para>
    /// </summary>
    public int DisposeCalls
    {
        get
        {
            lock (_gate) return _disposeCalls;
        }
    }

    /// <summary>
    ///     <para>成功交接后本地句柄释放的有效调用次数（重复调用不累加、不写盘）。</para>
    ///     <para>
    ///         The number of effective local-handle release calls after a successful hand-off (repeated calls are not
    ///         counted and write no lease state).
    ///     </para>
    /// </summary>
    public int LocalHandleReleaseCalls
    {
        get
        {
            lock (_gate) return _localHandleReleaseCalls;
        }
    }

    /// <summary>
    ///     <para>是否已按真实契约终结。</para>
    ///     <para>Whether the lease was finalized under the real contract.</para>
    /// </summary>
    public bool Concluded
    {
        get
        {
            lock (_gate) return _concluded;
        }
    }

    /// <summary>
    ///     <para>按调用顺序记录的终结实参。</para>
    ///     <para>The finalization arguments recorded in call order.</para>
    /// </summary>
    public IReadOnlyList<(bool WholeTreeExitConfirmed, int SlotIndex)> RetireArguments
    {
        get
        {
            lock (_gate) return [.. _retireArguments];
        }
    }

    public Task HandOffToBackgroundAsync(SandboxProcessTreeJob processTree, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(processTree);
        lock (_gate)
        {
            _handOffCalls++;
            if (ThrowOnHandOff is not null) throw ThrowOnHandOff;
            if (_concluded) return Task.CompletedTask;

            _concluded    = true;
            HandedOffTree = processTree;
            _state        = SandboxRuntimeTempSlotState.BackgroundOccupied;
        }

        return Task.CompletedTask;
    }

    public Task RetireAsync(bool wholeTreeExitConfirmed, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _retireCalls++;
            _retireArguments.Add((wholeTreeExitConfirmed, slotIndex));
            if (ThrowOnRetire is not null) throw ThrowOnRetire;
            if (_concluded) return Task.CompletedTask;

            _concluded = true;
            _state     = wholeTreeExitConfirmed ? SandboxRuntimeTempSlotState.Free : SandboxRuntimeTempSlotState.Retained;
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposeCalls++;
            if (!_concluded)
            {
                _concluded = true;
                _state     = SandboxRuntimeTempSlotState.Retained;
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ReleaseLocalHandlesAfterHandoffAsync()
    {
        lock (_gate)
        {
            // 只记录一次有效清理：本地释放不写磁盘状态，也不改变终结录制。
            if (_localHandleReleaseCalls == 0) _localHandleReleaseCalls = 1;
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
///     <para>
///         录制式槽位池：记录获取次数、等待期限与主体，返回预置租约；可注入获取异常（含真实池耗尽异常）。
///     </para>
///     <para>
///         A recording slot pool: records acquisition count, wait deadline, and principals, and returns a preset
///         lease; acquisition exceptions (including the real pool-exhaustion exception) can be injected.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FakeRuntimeTempSlotPool(
    string                 sandboxHome,
    SandboxRuntimeTempSlot? slot                  = null,
    string?                leaseCapabilitySid     = null,
    IReadOnlyList<string>? foreignCapabilitySids  = null) : ISandboxRuntimeTempSlotPool
{
    private readonly Lock           _gate         = new();
    private readonly List<TimeSpan> _waitTimeouts = [];
    private          int            _acquireCalls;

    /// <summary>
    ///     <para>延迟建槽（首次获取时）：让既有测试只在真正执行时才初始化真实槽位。</para>
    ///     <para>Lazily builds the slot on first acquisition so existing tests initialize a real slot only when they actually execute.</para>
    /// </summary>
    public Func<string, SandboxRuntimeTempSlot>? SlotFactory { get; init; }

    /// <summary>
    ///     <para>获取时抛出的异常（模拟池耗尽或内部失败）。</para>
    ///     <para>The exception thrown on acquisition (simulated pool exhaustion or internal failure).</para>
    /// </summary>
    public Exception? ThrowOnAcquire { get; set; }

    /// <summary>
    ///     <para>返回租约的终结失败注入（模拟回收失败）。</para>
    ///     <para>The retire-failure injection of the returned lease (simulated reclamation failure).</para>
    /// </summary>
    public Exception? LeaseThrowOnRetire { get; set; }

    /// <summary>
    ///     <para>返回租约的移交失败注入（模拟落盘失败）。</para>
    ///     <para>The hand-off failure injection of the returned lease (simulated persistence failure).</para>
    /// </summary>
    public Exception? LeaseThrowOnHandOff { get; set; }

    public string SandboxHome => sandboxHome;

    public int Capacity { get; init; } = SandboxRuntimeTempSlotPool.DefaultCapacity;

    public int AcquireCalls
    {
        get
        {
            lock (_gate) return _acquireCalls;
        }
    }

    /// <summary>
    ///     <para>最近一次返回的租约。</para>
    ///     <para>The latest returned lease.</para>
    /// </summary>
    public FakeRuntimeTempSlotLease? Lease { get; private set; }

    /// <summary>
    ///     <para>按调用顺序记录的等待期限。</para>
    ///     <para>The wait deadlines recorded in call order.</para>
    /// </summary>
    public IReadOnlyList<TimeSpan> WaitTimeouts
    {
        get
        {
            lock (_gate) return [.. _waitTimeouts];
        }
    }

    public TimeSpan? LastWaitTimeout
    {
        get
        {
            lock (_gate) return _waitTimeouts.Count == 0 ? null : _waitTimeouts[^1];
        }
    }

    /// <summary>
    ///     <para>最近一次收到的槽位主体。</para>
    ///     <para>The latest slot principals received.</para>
    /// </summary>
    public SandboxRuntimeTempSlotPrincipals? LastPrincipals { get; private set; }

    public Task<ISandboxRuntimeTempSlotLease> AcquireAsync(
        SandboxRuntimeTempSlotPrincipals principals, TimeSpan waitTimeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principals);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _acquireCalls++;
            _waitTimeouts.Add(waitTimeout);
            LastPrincipals = principals;
        }

        if (ThrowOnAcquire is not null) throw ThrowOnAcquire;

        var resolvedSlot = slot ?? SlotFactory?.Invoke(sandboxHome) ??
                           throw new InvalidOperationException("The fake slot pool has neither a slot nor a slot factory.");
        var lease = new FakeRuntimeTempSlotLease(
            0, resolvedSlot,
            new SecurityIdentifier(leaseCapabilitySid ?? SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid),
            (foreignCapabilitySids ?? []).Select(sid => new SecurityIdentifier(sid)).ToArray())
        {
            ThrowOnRetire  = LeaseThrowOnRetire,
            ThrowOnHandOff = LeaseThrowOnHandOff
        };
        lock (_gate) Lease = lease;
        return Task.FromResult<ISandboxRuntimeTempSlotLease>(lease);
    }

}

/// <summary>
///     <para>
///         既有测试使用的槽位接线：按需（首次真正获取时）在测试 home 里初始化<b>真实</b>槽位并按 home 缓存，
///         使真实 <c>SandboxRuntimeTempSlotContract.ValidateSlot</c> 能通过，而不是注入空操作校验器绕过契约。
///     </para>
///     <para>
///         The slot wiring used by existing tests: initialize a real slot in the test home on demand (at the first
///         actual acquisition) and cache it per home so the real
///         <c>SandboxRuntimeTempSlotContract.ValidateSlot</c> passes instead of injecting a no-op validator that
///         bypasses the contract.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SandboxSlotTestWiring
{
    private static readonly ConcurrentDictionary<string, Lazy<SandboxRuntimeTempSlot>> Slots =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     <para>为给定 home 建真实槽位池：首次获取时才在测试 home 里初始化真实槽位。</para>
    ///     <para>Creates the real-slot pool for a home, initializing the real slot on the first acquisition.</para>
    /// </summary>
    internal static ISandboxRuntimeTempSlotPool CreatePool(string sandboxHome) =>
        new FakeRuntimeTempSlotPool(
            sandboxHome, leaseCapabilitySid : SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid,
            foreignCapabilitySids : [SandboxRuntimeTempSlotTestSupport.SecondSlotCapabilitySid])
        {
            SlotFactory = home => Slots.GetOrAdd(
                home,
                path => new Lazy<SandboxRuntimeTempSlot>(
                    () => SandboxRuntimeTempSlotInitializer.Initialize(
                        path, 0, SandboxRuntimeTempSlotTestSupport.CreateSpec()))).Value
        };

    /// <summary>
    ///     <para>离线单元测试使用的合成共享组 SID（两组并集，与阶段 1 槽位夹具的合成主体一致）。</para>
    ///     <para>
    ///         The synthetic shared-group SIDs used by offline unit tests (the union of both groups, matching the phase-1
    ///         slot fixture's synthetic principals).
    ///     </para>
    /// </summary>
    internal static readonly IReadOnlyList<SecurityIdentifier> SharedSids =
    [
        new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid),
        new SecurityIdentifier("S-1-5-21-1-2-3-1002")
    ];

    /// <summary>
    ///     <para>
    ///         离线的槽位主体解析替身：共享组用合成 SID、账户集合只含本次执行的账户 SID，使单元测试不隐式要求机器
    ///         已 provisioning；生产与真机验收走 backend 默认的真实
    ///         <c>SandboxRuntimeTempSlotPrincipalsResolver</c>。
    ///     </para>
    ///     <para>
    ///         The offline slot principal resolver double: synthetic shared-group SIDs plus the execution's own account
    ///         SID, so unit tests never implicitly require a provisioned machine; production and real-machine acceptance
    ///         use the backend's default real <c>SandboxRuntimeTempSlotPrincipalsResolver</c>.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempSlotPrincipals ResolveSyntheticPrincipals(SecurityIdentifier sandboxAccountSid) =>
        new(SharedSids, [sandboxAccountSid]);
}

/// <summary>
///     <para>
///         带外层 Job 的 fake runner 启动器：与既有 fake 启动器同形，但把预置的 <see cref="SandboxProcessTreeJob" />
///         交给连接，供槽位终结的普通/严格进程树路径使用。
///     </para>
///     <para>
///         A fake runner launcher carrying an outer job: shaped like the existing fake launcher but handing the preset
///         <see cref="SandboxProcessTreeJob" /> to the connection for the ordinary/strict process-tree slot finalization.
///     </para>
/// </summary>
internal sealed class ProcessTreeFakeRunnerLauncher : ISandboxRunnerLauncher
{
    /// <summary>
    ///     <para>runner body，语义与既有 fake 启动器一致。</para>
    ///     <para>The runner body, with the same semantics as the existing fake launcher.</para>
    /// </summary>
    public required Func<Stream, Stream, CancellationToken, Task> RunnerBody { get; init; }

    /// <summary>
    ///     <para>外层 Job 工厂；为 null 时连接没有整树证据，每次启动调用一次（与真实 launcher 一致）。</para>
    ///     <para>
    ///         The outer-job factory; null means the connection carries no whole-tree evidence. It is invoked once per
    ///         launch, matching the real launcher.
    ///     </para>
    /// </summary>
    public Func<SandboxProcessTreeJob?>? ProcessTreeFactory { get; init; }

    /// <summary>
    ///     <para>历次启动创建的外层 Job，供测试收尾（已 detach/已释放时 Dispose 幂等）。</para>
    ///     <para>The outer jobs created by launches, for test cleanup (Dispose is idempotent after detach/dispose).</para>
    /// </summary>
    public List<SandboxProcessTreeJob> CreatedTrees { get; } = [];

    /// <summary>
    ///     <para>设置后 LaunchAsync 直接抛出该异常。</para>
    ///     <para>When set, LaunchAsync throws it directly.</para>
    /// </summary>
    public Exception? ThrowOnLaunch { get; init; }

    /// <summary>
    ///     <para>最近一次启动请求。</para>
    ///     <para>The latest launch request.</para>
    /// </summary>
    public RunnerLaunchRequest? LastRequest { get; private set; }

    public Task<SandboxRunnerConnection> LaunchAsync(RunnerLaunchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ThrowOnLaunch is not null) throw ThrowOnLaunch;

        LastRequest = request;

        var downstream = new MemoryPipeStream();
        var upstream   = new MemoryPipeStream();
        var processTree = ProcessTreeFactory?.Invoke();
        if (processTree is not null) CreatedTrees.Add(processTree);
        var connection = new TreeRunnerConnection(downstream, upstream, processTree);
        connection.StartBody(RunnerBody);
        return Task.FromResult<SandboxRunnerConnection>(connection);
    }

    private sealed class TreeRunnerConnection(
        MemoryPipeStream downstream, MemoryPipeStream upstream, SandboxProcessTreeJob? processTree)
        : SandboxRunnerConnection(downstream, upstream)
    {
        private readonly CancellationTokenSource _endSource = new();

        private readonly TaskCompletionSource<bool> _killSignal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Task                   _body = Task.CompletedTask;
        private SandboxProcessTreeJob? _processTree = processTree;

        public void StartBody(Func<Stream, Stream, CancellationToken, Task> body) =>
            _body = Task.Run(() => body(Downstream, Upstream, _endSource.Token));

        internal override SandboxProcessTreeJob? ProcessTree => _processTree;

        internal override SandboxProcessTreeJob? DetachProcessTree()
        {
            var tree     = _processTree;
            _processTree = null;
            return tree;
        }

        public override async Task<bool> WaitForExitAsync(TimeSpan timeout)
        {
            try
            {
                await Task.WhenAny(_body, _killSignal.Task).WaitAsync(timeout).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public override void Kill()
        {
            _killSignal.TrySetResult(true);
            _endSource.Cancel();
            downstream.DropConnection();
            upstream.DropConnection();
        }

        public override void Dispose()
        {
            _killSignal.TrySetResult(true);
            _endSource.Cancel();
            downstream.Dispose();
            upstream.Dispose();
            _processTree?.Dispose();
            _processTree = null;
            _endSource.Dispose();
        }
    }
}
