#if DEBUG
namespace TinyHarness.Core.Services;

/// <summary>
///     <para>维护一个 Debug 日志文件的序号、有界队列和排空任务。写盘失败仅停用当前实例。</para>
///     <para>Owns the sequence, bounded queue and drain task for one Debug log file. Write failures disable only this instance.</para>
/// </summary>
internal sealed class QueuedDiagnosticLog
{
    private const int MaximumQueuedLines = 4_096;

    private readonly object                                  _gate = new();
    private readonly int                                     _maximumLineLength;
    private readonly Func<QueuedDiagnosticLog, string, Task> _startDrain;
    private Queue<string>? _pendingLines;
    private Task?          _drainTask;
    private string?        _logFilePath;
    private bool           _disabled;
    private long           _sequence;

    private QueuedDiagnosticLog(int maximumLineLength, Func<QueuedDiagnosticLog, string, Task> startDrain)
    {
        _maximumLineLength = maximumLineLength;
        _startDrain        = startDrain;
    }

    internal static QueuedDiagnosticLog CreateBatched(int maximumLineLength) =>
        new(maximumLineLength, static (log, path) => Task.Run(() => log.DrainBatchesAsync(path)));

    internal static QueuedDiagnosticLog CreateSingleLine(int maximumLineLength) =>
        new(maximumLineLength, static (log, path) => log.DrainLinesAsync(path));

    internal bool IsEnabled => Volatile.Read(ref _logFilePath) is not null && !Volatile.Read(ref _disabled);

    internal string? LogDirectoryOverrideForTests { get; set; }

    /// <summary>
    ///     <para>仅向首次成功初始化的调用方返回路径，由该调用方写入启动事件。</para>
    ///     <para>Returns the path only to the caller that initializes the log so it can emit the startup events.</para>
    /// </summary>
    internal string? TryInitialize(string filePrefix)
    {
        lock (_gate)
        {
            if (_logFilePath is not null || _disabled) return null;
            try
            {
                var directory = LogDirectoryOverrideForTests ??
                                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                             "tinyharness", "logs");
                if (string.IsNullOrWhiteSpace(directory))
                {
                    _disabled = true;
                    return null;
                }

                Directory.CreateDirectory(directory);
                _logFilePath = Path.Combine(directory,
                                            $"{filePrefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-p{Environment.ProcessId}.log");
                return _logFilePath;
            }
            catch
            {
                _disabled = true;
                return null;
            }
        }
    }

    internal void Enqueue(string category, string message, AsyncLocal<string?>? runId = null)
    {
        lock (_gate)
        {
            if (_disabled || _logFilePath is null) return;
            try
            {
                var run = runId?.Value;
                var line =
                    $"{DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}|{Environment.ProcessId}|{_sequence++}|{category}" +
                    $"{(run is null ? string.Empty : $"|run={run}")}|{Sanitize(message)}";
                _pendingLines ??= new Queue<string>(64);
                if (_pendingLines.Count >= MaximumQueuedLines) return;
                _pendingLines.Enqueue(line);
                if (_drainTask is null || _drainTask.IsCompleted) _drainTask = _startDrain(this, _logFilePath);
            }
            catch
            {
                _disabled = true;
            }
        }
    }

    private string Sanitize(string message)
    {
        var flat = message.Replace("\r", string.Empty, StringComparison.Ordinal)
                          .Replace("\n", "\\n", StringComparison.Ordinal);
        return flat.Length <= _maximumLineLength ? flat : flat[.._maximumLineLength] + "...<truncated>";
    }

    private async Task DrainBatchesAsync(string path)
    {
        while (true)
        {
            List<string> batch;
            lock (_gate)
            {
                if (_disabled || _pendingLines is not { Count: > 0 })
                {
                    _drainTask = null;
                    return;
                }

                batch = new List<string>(_pendingLines.Count);
                while (_pendingLines.Count > 0) batch.Add(_pendingLines.Dequeue());
            }

            try
            {
                await File.AppendAllLinesAsync(path, batch).ConfigureAwait(false);
            }
            catch
            {
                DisableAfterWriteFailure();
                return;
            }
        }
    }

    private async Task DrainLinesAsync(string path)
    {
        try
        {
            while (true)
            {
                string line;
                lock (_gate)
                {
                    if (_pendingLines is not { Count: > 0 })
                    {
                        _drainTask = null;
                        return;
                    }

                    line = _pendingLines.Dequeue();
                }

                await File.AppendAllTextAsync(path, line + Environment.NewLine, CancellationToken.None)
                          .ConfigureAwait(false);
            }
        }
        catch
        {
            DisableAfterWriteFailure();
        }
    }

    private void DisableAfterWriteFailure()
    {
        lock (_gate)
        {
            _disabled = true;
            _pendingLines?.Clear();
            _drainTask = null;
        }
    }

    /// <summary>
    ///     <para>等待当前排空任务结束；此后入队的事件仍可能待写。</para>
    ///     <para>Waits for the current drain to finish. Events queued later may still be pending.</para>
    /// </summary>
    internal async Task FlushForTestsAsync()
    {
        while (true)
        {
            Task? drain;
            lock (_gate)
            {
                drain = _drainTask;
                if (drain is null) return;
            }

            await drain.ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     <para>重置队列与文件状态；测试应先等待排空，避免旧任务跨越重置边界。</para>
    ///     <para>Resets queue and file state. Tests should flush first to keep old drain tasks from crossing the reset.</para>
    /// </summary>
    internal void ResetForTests()
    {
        lock (_gate)
        {
            _pendingLines = null;
            _drainTask    = null;
            _logFilePath  = null;
            _disabled     = false;
            _sequence     = 0;
        }
    }
}
#endif
