using System.Threading.Channels;
using TinyHarness.Cli.Models;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Cli.Services;

/// <summary>
///     <para>run 和 chat 的宿主事件展示：等待耗时、可选思考内容、流式回答与工具生命周期；同时作为 MCP 可见诊断的出口。</para>
///     <para>
///         Host-event display for run and chat: elapsed waiting time, optional reasoning, streamed answers and tool
///         lifecycle; it is also the exit for visible MCP diagnostics.
///     </para>
/// </summary>
/// <remarks>
///     <para>本地正文保留原文并转义控制字符；诊断继续脱敏。受控出口可显式启用正文脱敏。</para>
///     <para>
///         Local text is preserved with controls escaped, while diagnostics remain redacted.
///         Controlled output surfaces can explicitly enable content redaction.
///     </para>
///     <para>
///         MCP 诊断在下一个宿主事件前或释放时输出。stderr 重定向时默认使用宿主事件输出，避免诊断管道停读
///         阻塞宿主。写出前先结束正在显示的行。
///     </para>
///     <para>
///         MCP diagnostics are written before the next host event or on disposal. With stderr redirected, they default
///         to the host event output so a stalled diagnostics pipe cannot block the host. Any open line is closed first.
///     </para>
/// </remarks>
internal sealed partial class ConsoleHostEventSink(
    IReadOnlyDictionary<string, string>? knownSecrets     = null,
    TextWriter?                          output           = null,
    ReasoningDisplayMode                 reasoningDisplay = ReasoningDisplayMode.Status,
    bool?                                animateThinking  = null,
    TimeProvider?                        timeProvider     = null,
    bool                                 redactContent    = false,
    TextWriter?                          diagnostics      = null) : IHostEventSink, IMcpDiagnosticSink, IAsyncDisposable
{
    private readonly TextWriter             _output          = output ?? Console.Out;
    private readonly TextWriter             _diagnostics     = diagnostics ??
                                                               (Console.IsErrorRedirected ? output ?? Console.Out : Console.Error);
    private readonly DisplaySecretRedactor  _redactor        = new(knownSecrets);
    private readonly DisplaySecretRedactor? _contentRedactor = redactContent ? new(knownSecrets) : null;
    private readonly Channel<string>        _notes           = Channel.CreateUnbounded<string>(
                                                                  new UnboundedChannelOptions { SingleReader = true });

    private bool _lineOpen;

    private bool _toolLineOpen;

    /// <summary>
    ///     <para>串行输出宿主事件和动画；仅在显式选择时对正文进行跨片段脱敏。</para>
    ///     <para>Serializes host events and animation, redacting content across fragments only when explicitly selected.</para>
    /// </summary>
    public async ValueTask PublishAsync(HostEvent @event, CancellationToken cancellationToken)
    {
        await _displayGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_animationTask is { IsFaulted: true }) await _animationTask.ConfigureAwait(false);
            await WriteQueuedNotesAsync(cancellationToken).ConfigureAwait(false);
            await PublishCoreAsync(@event, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _displayGate.Release();
        }
    }

    /// <summary>
    ///     <para>
    ///         接收一条 MCP 可见诊断：需要让用户看到的才排成一行，派发与单纯成功不上屏。诊断出口必须同步返回
    ///         且不得抛出，所以这里只排队；出口自身的故障不得改变任何工具调用的结局，该诊断随之丢弃。
    ///     </para>
    ///     <para>
    ///         Receives one visible MCP diagnostic: only what the user needs to see is queued as one line, while a
    ///         dispatch and a plain success stay off screen. A diagnostic sink must return synchronously and never
    ///         throw, so this only queues; a failure of the sink itself must not change any tool call outcome and the
    ///         diagnostic is dropped.
    ///     </para>
    /// </summary>
    public void Report(McpDiagnostic diagnostic)
    {
        try
        {
            if (McpDiagnosticDisplay.Describe(diagnostic) is { } text) _notes.Writer.TryWrite(text);
        }
        catch (Exception)
        {
            // 诊断不得影响工具调用的结局：无法成行的诊断直接丢弃。
        }
    }

    /// <summary>
    ///     <para>把排队的诊断逐行写到诊断流并脱敏转义；每行都从行首开始，不接在流式正文、等待动画或工具行之后。</para>
    ///     <para>
    ///         Writes queued diagnostics line by line to the diagnostics stream with redaction and escaping; each line
    ///         starts at column zero instead of trailing streamed text, the waiting animation or a tool line.
    ///     </para>
    /// </summary>
    private async Task WriteQueuedNotesAsync(CancellationToken cancellationToken)
    {
        while (_notes.Reader.TryRead(out var note))
        {
            await StopThinkingAsync(cancellationToken).ConfigureAwait(false);
            await CloseOpenLineAsync(cancellationToken).ConfigureAwait(false);
            var line = TerminalDisplay.Format(note, _redactor);
            try
            {
                await _diagnostics.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // 诊断流断开时只丢弃该诊断；当前事件、标准输出和取消仍走原有路径。
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private async ValueTask PublishCoreAsync(HostEvent @event, CancellationToken cancellationToken)
    {
        if (@event.Kind == HostEventKind.ModelRequestStarted && @event.Payload is ModelRequestProgress startedRequest)
        {
            await StopThinkingAsync(cancellationToken).ConfigureAwait(false);
            await CloseReasoningAsync(cancellationToken).ConfigureAwait(false);
            _hadReasoningContent = false;
            _answerLabelWritten  = false;
            _requestTextStarted  = false;
            await ShowRequestStatusAsync("等待中", startedRequest.ElapsedMilliseconds, cancellationToken)
               .ConfigureAwait(false);
            return;
        }

        if (@event.Kind is HostEventKind.ModelRequestActivity or HostEventKind.ModelRequestWaiting &&
            @event.Payload is ModelRequestProgress progress)
        {
            if (progress.Phase == ModelRequestPhase.ReceivingText)
                await StopThinkingAsync(cancellationToken).ConfigureAwait(false);
            else if (!_reasoningContentOpen && !_requestTextStarted)
                await ShowRequestStatusAsync(progress.Phase == ModelRequestPhase.ReceivingReasoning ? "思考中" : "等待中",
                                             progress.ElapsedMilliseconds, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (@event.Kind is HostEventKind.ModelUsage or HostEventKind.HistoryItemCompleted) return;

        if (@event.Kind == HostEventKind.AssistantReasoningDelta)
        {
            if (IncludeReasoningText && @event.Payload is string { Length: > 0 } reasoning)
            {
                await StopThinkingAsync(cancellationToken).ConfigureAwait(false);
                if (!_reasoningContentOpen)
                {
                    await WriteLineAsync("思考：", cancellationToken).ConfigureAwait(false);
                    _reasoningContentOpen = true;
                    _hadReasoningContent  = true;
                }

                await WriteDeltaAsync(reasoning, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await StopThinkingAsync(cancellationToken).ConfigureAwait(false);
        await CloseReasoningAsync(cancellationToken).ConfigureAwait(false);

        switch (@event.Kind)
        {
            case HostEventKind.ImageObservationChanged when @event.Payload is ImageObservationUpdate image :
                await WriteLineAsync(TerminalDisplay.Format(image.Message, _redactor), cancellationToken)
                   .ConfigureAwait(false);
                break;

            case HostEventKind.ModelRequestFinished when @event.Payload is ModelRequestProgress finishedRequest :
                if (finishedRequest.PartialText)
                    await WriteLineAsync("回答未完成。", cancellationToken).ConfigureAwait(false);
                break;

            case HostEventKind.AssistantTextDelta when @event.Payload is string delta :
                _requestTextStarted = true;
                if (_hadReasoningContent && !_answerLabelWritten)
                {
                    await WriteLineAsync("回答：", cancellationToken).ConfigureAwait(false);
                    _answerLabelWritten = true;
                }

                await WriteDeltaAsync(delta, cancellationToken).ConfigureAwait(false);
                break;

            case HostEventKind.ToolStarted when @event.Payload is ToolPreparation started :
                await CloseOpenLineAsync(cancellationToken).ConfigureAwait(false);
                await _output.WriteAsync(ToolSummary(started).AsMemory(),
                                         cancellationToken).ConfigureAwait(false);
                _lineOpen     = true;
                _toolLineOpen = true;
                break;

            case HostEventKind.ToolFinished when @event.Payload is ToolExecutionOutcome outcome :
                await WriteToolFinishedAsync(outcome, cancellationToken).ConfigureAwait(false);
                break;

            case HostEventKind.ApprovalRequested :
                // The approval provider draws its own prompt; retire the streamed line
                // first so the prompt never merges into the answer text.
                await CloseOpenLineAsync(cancellationToken).ConfigureAwait(false);
                break;

            case HostEventKind.ApprovalResolved when @event.Payload is ApprovalResolution resolution :
                // 规则自动放行（无授权范围）保持安静；交互批准与一切拒绝/不可用如实打印。
                if (resolution.Kind == ApprovalResolutionKind.Granted && resolution.Scope is null) break;
                await WriteLineAsync(
                    resolution.Kind switch
                    {
                        ApprovalResolutionKind.Granted => $"approval: granted ({resolution.Scope})",
                        ApprovalResolutionKind.Denied  => $"approval: denied ({resolution.Reason})",
                        _                              => $"approval: unavailable ({resolution.Reason})"
                    }, cancellationToken).ConfigureAwait(false);
                break;

            case HostEventKind.CompactionApplied when @event.Payload is ContextChange change :
                await WriteLineAsync($"Context: {change.BeforeTokens:N0} -> " +
                                     $"{change.AfterTokens:N0} tokens after compaction",
                                     cancellationToken).ConfigureAwait(false);
                break;

            case HostEventKind.CompactionFailed when @event.Payload is CompactionFailureReason reason :
                await WriteLineAsync($"Context compaction not applied: {reason}", cancellationToken)
                   .ConfigureAwait(false);
                break;

            case HostEventKind.ProjectInstructionsChanged when @event.Payload is ProjectInstructionsChanged rules :
                await WriteLineAsync($"project instructions: {rules.DocumentCount} document(s), " +
                                     $"revision {rules.Revision} ({rules.Reason})", cancellationToken)
                   .ConfigureAwait(false);
                foreach (var source in rules.Sources ?? [])
                    await WriteLineAsync($"  source: {source}", cancellationToken).ConfigureAwait(false);
                break;

            case HostEventKind.RunError when @event.Payload is string error :
                await WriteLineAsync($"error: {error}", cancellationToken).ConfigureAwait(false);
                break;

            case HostEventKind.RunControlChanged when @event.Payload is string control :
                await WriteLineAsync($"run control: {control}", cancellationToken).ConfigureAwait(false);
                break;

            case HostEventKind.RunFinished :
                // The command prints the final summary itself; the sink only closes a
                // trailing streamed line so that summary starts at column zero. The
                // stream is over: flush everything, including a held-back prefix.
                await CloseOpenLineAsync(cancellationToken, true).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    ///     <para>打印正文增量并转义控制字符；只有受控出口显式要求时才脱敏。</para>
    ///     <para>Prints a content delta with controls escaped, redacting only when a controlled output explicitly requests it.</para>
    /// </summary>
    private async Task WriteDeltaAsync(string delta, CancellationToken cancellationToken)
    {
        var text = TerminalDisplay.Format(_contentRedactor?.Push(delta) ?? delta);
        if (text.Length == 0) return;

        await _output.WriteAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
        _lineOpen = true;
    }

    /// <summary>
    ///     以终态后缀完成工具行；行已被其他事件关闭时整行重写。Finishes the tool line with its terminal suffix; rewrites the whole line when
    ///     another event closed it.
    /// </summary>
    private async Task WriteToolFinishedAsync(ToolExecutionOutcome outcome, CancellationToken cancellationToken)
    {
        var status = outcome.Result.TimedOut ? "timed out" : outcome.Result.Succeeded ? "ok" : "failed";
        var suffix = $" -> {status}";
        if (outcome.Result.ExitCode is { } exitCode) suffix += $" (exit {exitCode})";

        if (outcome.Result.OutputTruncated) suffix += " (output truncated)";

        if (_toolLineOpen)
        {
            await _output.WriteLineAsync(suffix.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await CloseOpenLineAsync(cancellationToken).ConfigureAwait(false);
            await _output.WriteLineAsync((ToolSummary(outcome.Preparation) + suffix).AsMemory(), cancellationToken)
                         .ConfigureAwait(false);
        }

        _lineOpen     = false;
        _toolLineOpen = false;
    }

    /// <summary>
    ///     <para>仅对命令摘要、外部 MCP 调用摘要或显式脱敏出口隐藏密钥，普通本地工具摘要保留原文。</para>
    ///     <para>
    ///         Hides keys in command summaries, external MCP call summaries or explicitly redacted output, preserving
    ///         ordinary local tool summaries.
    ///     </para>
    /// </summary>
    private string ToolSummary(ToolPreparation preparation) =>
        TerminalDisplay.Format($"tool: {preparation.Summary}",
                               preparation.Capability is "process.execute" or ToolCapabilities.McpCall
                                   ? _redactor
                                   : _contentRedactor);

    /// <summary>
    ///     输出一行前补换行关闭流式文本行，然后写入事件行。
    ///     Closes an open streamed line with a newline, then writes the event line.
    /// </summary>
    private async Task WriteLineAsync(string text, CancellationToken cancellationToken)
    {
        await CloseOpenLineAsync(cancellationToken).ConfigureAwait(false);
        await _output.WriteLineAsync(TerminalDisplay.Format(text, _redactor).AsMemory(), cancellationToken)
                     .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>关闭流式行；显式脱敏时，中途保留可能的密钥前缀，终态冲刷全部缓冲。</para>
    ///     <para>Closes a streamed line; explicit redaction retains possible key prefixes mid-stream and drains all buffered text at completion.</para>
    /// </summary>
    private async Task CloseOpenLineAsync(CancellationToken cancellationToken, bool endOfStream = false)
    {
        _toolLineOpen = false;
        var tail = (endOfStream ? _contentRedactor?.Flush() : _contentRedactor?.FlushSafe()) ?? string.Empty;
        if (tail.Length > 0)
        {
            await _output.WriteAsync(tail.AsMemory(), cancellationToken).ConfigureAwait(false);
            _lineOpen = true;
        }

        if (!_lineOpen) return;

        await _output.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
        _lineOpen = false;
    }
}
