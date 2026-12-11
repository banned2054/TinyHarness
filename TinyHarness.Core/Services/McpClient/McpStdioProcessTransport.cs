using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>持有一棵本地 MCP 进程树，并将已连接的管道交给 SDK 的逐行传输。</para>
///     <para>Owns one local MCP process tree and supplies the connected pipes to the SDK's line transport.</para>
/// </summary>
internal sealed class McpStdioProcessTransport : IClientTransport, IAsyncDisposable
{
    private const int MaxPendingFrames = 8;

    private readonly WindowsJobProcess.StdioProcess _process;
    private readonly IMcpDiagnosticSink _diagnostics;
    private readonly StreamClientTransport _transport;
    private readonly Task _stderrDrain;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _frameCredits = new(MaxPendingFrames, MaxPendingFrames);
    private Task<ITransport>? _connection;
    private Task? _shutdown;
    private bool  _stopping;

    private McpStdioProcessTransport(
        WindowsJobProcess.StdioProcess process, string serverId, int maxResponseBytes, IMcpDiagnosticSink diagnostics)
    {
        _process     = process;
        _diagnostics = diagnostics;
        Name         = serverId;
        _transport   = new StreamClientTransport(process.StandardInput, new ProcessOutput(this, maxResponseBytes),
                                                 NullLoggerFactory.Instance);
        _stderrDrain = DrainStderrAsync();
    }

    public string Name { get; }
    internal int ProcessId => _process.ProcessId;
    internal bool IsAtPendingFrameLimit => _frameCredits.CurrentCount == 0;

    /// <summary>
    ///     <para>仅启动已批准的冻结 HostProcess 计划。成功后调用方拥有传输，负责握手失败及 Run 收尾的释放。</para>
    ///     <para>Starts an approved, frozen HostProcess plan. The caller owns the transport and disposes it on handshake failure and Run completion.</para>
    /// </summary>
    internal static async Task<McpStdioProcessTransport> StartAsync(
        PreparedMcpStdioLaunch launch, string serverId, int maxResponseBytes, IMcpDiagnosticSink diagnostics,
        CancellationToken cancellationToken, Action<Action>? commitResume = null, Action<int>? onSuspended = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxResponseBytes, 1);
        ArgumentOutOfRangeException.ThrowIfEqual(maxResponseBytes, int.MaxValue);
        var process = await WindowsJobProcess.StartStdioAsync(launch.Executable, launch.Arguments, launch.WorkingDirectory,
                                                              launch.Environment, cancellationToken, onSuspended, commitResume)
                                            .ConfigureAwait(false);
        McpStdioProcessTransport? transport = null;
        try
        {
            using (cancellationToken.UnsafeRegister(static state => ((WindowsJobProcess.StdioProcess)state!).Abort(), process))
            {
                cancellationToken.ThrowIfCancellationRequested();
                transport = new McpStdioProcessTransport(process, serverId, maxResponseBytes, diagnostics);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return transport;
        }
        catch (Exception launchError)
        {
            process.Abort();
            try
            {
                await (transport?.DisposeAsync() ?? process.DisposeAsync()).ConfigureAwait(false);
            }
            catch (Exception cleanupError)
            {
                throw new WindowsJobProcess.StdioStartCleanupException(launchError, cleanupError);
            }

            throw;
        }
    }

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
    {
        Task<ITransport> connection;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (_connection is not null) throw new InvalidOperationException("The local MCP transport permits only one connection.");
            connection = _connection = _transport.ConnectAsync(cancellationToken);
        }

        return new SessionTransport(await connection.ConfigureAwait(false), this);
    }

    /// <summary>
    ///     <para>请求终止被持有的 Job，可从取消回调调用。释放时将等待并核实整树退出。</para>
    ///     <para>Requests termination of the owned Job, including from cancellation callbacks. Disposal waits for verified whole-tree exit.</para>
    /// </summary>
    internal void Abort() => _process.Abort();

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            Volatile.Write(ref _stopping, true);
            return new ValueTask(_shutdown ??= StopAsync(_connection));
        }
    }

    private async Task StopAsync(Task<ITransport>? connection)
    {
        // 先请求取消 SDK 的 stdout 读取（含额度等待），再关闭进程管道。等待两条读路径和 Job 收尾。
        var sdkShutdown = StopSdkSessionAsync(connection);
        var cleanup = Task.WhenAll(sdkShutdown, _process.DisposeAsync().AsTask(), _stderrDrain);
        try
        {
            await cleanup.ConfigureAwait(false);
        }
        catch when (cleanup.Exception is { InnerExceptions.Count: > 1 } combined)
        {
            throw combined;
        }
    }

    private static async Task StopSdkSessionAsync(Task<ITransport>? connection)
    {
        if (connection is null) return;
        var session = await connection.ConfigureAwait(false);
        await session.DisposeAsync().ConfigureAwait(false);
    }

    private async Task DrainStderrAsync()
    {
        var buffer = new byte[1024];
        var reported = false;
        try
        {
            while (await _process.StandardError.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) != 0)
            {
                if (reported) continue;
                reported = true;
                // 子进程可输出任何未知凭据和异常原文；诊断只记录 stderr 活动，不保存原文。
                Report("The local MCP server wrote to stderr (content withheld).");
            }
        }
        catch (Exception ex) when (Volatile.Read(ref _stopping) &&
                                   ex is ObjectDisposedException or IOException or OperationCanceledException)
        {
        }
        catch (IOException)
        {
            Report("The local MCP stderr pipe could not be drained.");
            Abort();
        }
    }

    private void Report(string message) =>
        _diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery, Name, null, message));

    private sealed class ProcessOutput(McpStdioProcessTransport owner, int maxResponseBytes)
        : BoundedMcpStdioOutput(owner._process.StandardOutput, maxResponseBytes)
    {
        protected override async ValueTask OnFrameReadyAsync(CancellationToken cancellationToken)
        {
            // SDK 的消息 channel 无界。短暂积压通过读端反压，停读或连续无效消息则关闭连接。
            if (!await owner._frameCredits.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("The local MCP server exceeded the pending message limit.");
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                var read = await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0 && !buffer.IsEmpty && !Volatile.Read(ref owner._stopping)) owner.Abort();
                return read;
            }
            catch (InvalidDataException ex)
            {
                if (!Volatile.Read(ref owner._stopping))
                {
                    owner.Abort();
                    owner.Report(ex.Message);
                }
                throw;
            }
            catch (IOException)
            {
                if (!Volatile.Read(ref owner._stopping)) owner.Abort();
                throw;
            }
        }
    }

    private sealed class SessionTransport(ITransport session, McpStdioProcessTransport owner) : ITransport
    {
        public string? SessionId => session.SessionId;
        public ChannelReader<JsonRpcMessage> MessageReader { get; } = new PendingFrameReader(session.MessageReader, owner);

        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var abort = cancellationToken.UnsafeRegister(static state => ((McpStdioProcessTransport)state!).Abort(), owner);
            try
            {
                await session.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is IOException or ObjectDisposedException)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        public ValueTask DisposeAsync() => owner.DisposeAsync();
    }

    private sealed class PendingFrameReader(ChannelReader<JsonRpcMessage> reader, McpStdioProcessTransport owner)
        : ChannelReader<JsonRpcMessage>
    {
        public override Task Completion => reader.Completion;
        public override bool CanCount => reader.CanCount;
        public override int Count => reader.Count;

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
            reader.WaitToReadAsync(cancellationToken);

        public override bool TryRead([MaybeNullWhen(false)] out JsonRpcMessage item)
        {
            if (!reader.TryRead(out item)) return false;
            owner._frameCredits.Release();
            return true;
        }
    }
}
