using System.Diagnostics;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         面向隔离 SQLite v3 写入端的 <see cref="IRunRecorder" /> 实现：仅支持无副作用只读增量路径，
///         硬阻断副作用授权/结算及未支持的控制记录，并在 SQLite 确认落盘后才推进内存调用状态与实时历史回调。
///     </para>
///     <para>
///         <see cref="IRunRecorder" /> implementation for the isolated SQLite v3 writer: supports only
///         side-effect-free read-only incremental paths, hard-blocks side-effect authorization/settlement and
///         unsupported control records, and advances in-memory state and live history callbacks strictly after
///         SQLite commit confirmation.
///     </para>
/// </summary>
internal sealed class SessionContentRunRecorder : IRunRecorder
{
    private readonly SessionContentStoreWriter                               _writer;
    private readonly Func<CancellationToken, Task>                           _commitInitialContext;
    private readonly SecretRedactor                                          _redactor;
    private readonly Func<SessionHistoryItem, CancellationToken, ValueTask>? _historyItemCommitted;
    private readonly Action<Exception>?                                      _historyPublishError;

    private readonly Dictionary<string, ChatToolCall>    _assistantCalls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string>          _currentInvocationIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingTool>     _pendingTools = new(StringComparer.Ordinal);
    private readonly Dictionary<ToolPreparation, string> _preparationInvocationIds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, string>          _invocationDisplayIds = new(StringComparer.Ordinal);
    private readonly HashSet<string>                     _preparedInvocations = new(StringComparer.Ordinal);
    private readonly HashSet<string>                     _completedInvocationIds = new(StringComparer.Ordinal);
    private readonly HashSet<string>                     _openRoundUnsettledCallIds = new(StringComparer.Ordinal);

    private int     _nextInvocationSequence;
    private int     _roundIndex;
    private int     _displayFailureCount;
    private string? _lastFinalMessageId;
    private string? _confirmedUserDisplayId;
    private long    _confirmedUserCommitPosition;

    internal SessionContentRunRecorder(
        SessionContentStoreWriter                               writer,
        string                                                  sessionId,
        string                                                  turnId,
        string                                                  runId,
        Func<CancellationToken, Task>                           commitInitialContext,
        IReadOnlyDictionary<string, string>?                    knownSecrets         = null,
        Func<SessionHistoryItem, CancellationToken, ValueTask>? historyItemCommitted = null,
        Action<Exception>?                                      historyPublishError  = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(commitInitialContext);

        _writer               = writer;
        SessionId             = sessionId;
        TurnId                = turnId;
        RunId                 = runId;
        _commitInitialContext = commitInitialContext;
        _redactor             = new SecretRedactor(knownSecrets);
        _historyItemCommitted = historyItemCommitted;
        _historyPublishError  = historyPublishError;
    }

    public string  SessionId      { get; }
    public string  TurnId         { get; }
    public string  RunId          { get; }
    public string? DisplayWarning { get; private set; }

    internal void NotifyInitialUserCommitted(string displayEntryId, long commitPosition)
    {
        _confirmedUserDisplayId      = displayEntryId;
        _confirmedUserCommitPosition = commitPosition;
    }

    public async Task StartAsync(string systemPrompt, string userInput, CancellationToken cancellationToken)
    {
        await _commitInitialContext(cancellationToken).ConfigureAwait(false);
        if (_confirmedUserDisplayId is null) return;

        var userItem = NewHistoryItem(SessionHistoryKind.User, userInput) with
        {
            Id       = _confirmedUserDisplayId,
            Sequence = _confirmedUserCommitPosition
        };
        await PublishHistoryItemAsync(userItem, cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordAssistantAsync(ChatMessage assistantMessage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assistantMessage);
        if (assistantMessage.Role != ChatRole.Assistant)
            throw new ArgumentException("Only completed assistant messages can be recorded as history.",
                                        nameof(assistantMessage));

        var toolCalls = assistantMessage.ToolCalls;
        if (toolCalls is not null)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var call in toolCalls)
                if (string.IsNullOrWhiteSpace(call.Id) || !ids.Add(call.Id))
                    throw new InvalidOperationException(
                        "Assistant tool call ids must be nonempty and unique within one round.");
        }

        var hasTools      = toolCalls is { Count: > 0 };
        var currentRound  = _roundIndex;
        var nextSeq       = _nextInvocationSequence;
        var facts         = new List<SessionContentFact>((toolCalls?.Count ?? 0) + 1);
        var stagedCalls   = new List<(ChatToolCall Call, string InvocationId, string DisplayEntryId)>(toolCalls?.Count ?? 0);
        var declaredParts = new List<SessionContentDeclaredToolPart>(toolCalls?.Count ?? 0);

        if (hasTools)
        {
            for (var i = 0; i < toolCalls!.Count; i++)
            {
                var call         = toolCalls[i];
                var invocationId = $"call-{checked(++nextSeq):D8}";
                var displayId    = _writer.FormatToolDisplayEntryId(RunId, invocationId);
                stagedCalls.Add((call, invocationId, displayId));
                declaredParts.Add(new SessionContentDeclaredToolPart(invocationId, call.Id));
                facts.Add(new DeclareToolCallFact(
                    TurnId : TurnId,
                    RunId : RunId,
                    InvocationId : invocationId,
                    CallId : call.Id,
                    DeclarationOrdinal : nextSeq - 1,
                    RoundIndex : currentRound,
                    ToolName : call.FunctionName,
                    DisplayEntryId : displayId,
                    ArgumentsJson : call.ArgumentsJson,
                    EventId : _writer.NextEventId()));
            }
        }

        var protocolIndex = _writer.PersistedProtocolIndex;
        var messageId     = _writer.FormatMessageId(protocolIndex);
        var texts         = assistantMessage.DisplayTextItems;
        var primaryKind   = texts.Count > 0 && texts[0].IsAnswer(hasTools)
            ? SessionHistoryKind.Final
            : SessionHistoryKind.Process;
        var assistantDisplayId = texts.Count > 0
            ? _writer.FormatAssistantDisplayEntryId(RunId, protocolIndex, 0)
            : null;

        facts.Add(new AppendProtocolMessageFact(
            RunId : RunId,
            MessageId : messageId,
            ProtocolIndex : protocolIndex,
            Role : "Assistant",
            TextContent : assistantMessage.Content,
            TurnIdForTimeline : assistantDisplayId is null ? null : TurnId,
            DisplayEntryId : assistantDisplayId,
            TimelineEntryKind : assistantDisplayId is null ? null : primaryKind,
            AdvanceCompleteBoundary : !hasTools,
            EventId : _writer.NextEventId(),
            DeclaredTools : declaredParts.Count > 0 ? declaredParts : null));

        var receipt = await _writer.CommitRecorderBatchAsync(facts, protocolMessagesAppended : 1, finishedRunId : null,
                                                             cancellationToken).ConfigureAwait(false);

        // 仅在 SQLite 提交确认后推进调用表、轮次计数与实时历史展示。
        _nextInvocationSequence = nextSeq;
        if (hasTools) _roundIndex++;
        else _lastFinalMessageId = messageId;

        _currentInvocationIds.Clear();
        _openRoundUnsettledCallIds.Clear();
        foreach (var (call, invocationId, displayId) in stagedCalls)
        {
            _currentInvocationIds[call.Id]      = invocationId;
            _assistantCalls[invocationId]       = call;
            _invocationDisplayIds[invocationId] = displayId;
            _openRoundUnsettledCallIds.Add(call.Id);
        }

        var reasoning = ReasoningText(assistantMessage.Reasoning);
        for (var i = 0; i < texts.Count; i++)
        {
            var text = texts[i];
            var kind = text.IsAnswer(hasTools) ? SessionHistoryKind.Final : SessionHistoryKind.Process;
            var item = NewHistoryItem(kind, text.Text, reasoning) with
            {
                Id       = i == 0 && assistantDisplayId is not null
                    ? assistantDisplayId
                    : _writer.FormatAssistantDisplayEntryId(RunId, protocolIndex, i),
                Sequence = receipt.CommitPosition
            };
            reasoning = null;
            await PublishHistoryItemAsync(item, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RecordPreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        var invocationId = GetCurrentInvocationId(preparation.CallId);
        EnsureNotCompleted(invocationId);

        var fact = new PrepareToolCallFact(
            TurnId : TurnId,
            RunId : RunId,
            InvocationId : invocationId,
            CallId : preparation.CallId,
            ToolName : preparation.ToolName,
            Capability : preparation.Capability,
            Summary : preparation.Summary,
            RequiresMcpImageObservationIntent : false,
            EventId : _writer.NextEventId());

        await _writer.CommitRecorderBatchAsync([fact], protocolMessagesAppended : 0, finishedRunId : null,
                                               cancellationToken).ConfigureAwait(false);

        var rawCall = _assistantCalls.GetValueOrDefault(invocationId);
        _pendingTools[invocationId]            = new PendingTool(rawCall, preparation, null, null);
        _preparationInvocationIds[preparation] = invocationId;
        _preparedInvocations.Add(invocationId);
    }

    public async Task RecordPermissionAsync(
        ToolPreparation preparation, PermissionDecision decision, string outcome, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        var invocationId = GetInvocationId(preparation);
        EnsureNotCompleted(invocationId);

        var isReadOnly = ToolCapabilities.IsReadOnly(preparation.Capability);
        if (decision != PermissionDecision.Deny && !isReadOnly)
            throw new NotSupportedException(SessionContentStoreWriter.SideEffectBlockedMessage);

        // 严禁凭 outcome 字符串推断授权结论：严格依据结构化 PermissionDecision 与只读能力分类。
        var status = decision switch
        {
            PermissionDecision.Deny  => SessionContentAuthorizationStatus.ExplicitlyDenied,
            PermissionDecision.Allow => SessionContentAuthorizationStatus.NotRequired,
            _ => throw new NotSupportedException(
                     $"Permission decision '{decision}' is not supported on the isolated incremental store seam.")
        };

        var isDenied = status == SessionContentAuthorizationStatus.ExplicitlyDenied;
        var facts = new List<SessionContentFact>(2)
        {
            new AuthorizeToolCallFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                Status : status,
                Outcome : outcome,
                DeniedReason : isDenied ? outcome : null,
                ProtocolExplanationText : isDenied ? outcome : null,
                EventId : _writer.NextEventId())
        };

        var protocolAppended = 0;
        if (isDenied)
        {
            var protocolIndex = _writer.PersistedProtocolIndex;
            var isLastInRound = _openRoundUnsettledCallIds.Count == 1 &&
                                _openRoundUnsettledCallIds.Contains(preparation.CallId);
            facts.Add(new AppendProtocolMessageFact(
                RunId : RunId,
                MessageId : _writer.FormatMessageId(protocolIndex),
                ProtocolIndex : protocolIndex,
                Role : "Tool",
                TextContent : outcome,
                ToolCallId : preparation.CallId,
                ToolName : preparation.ToolName,
                AdvanceCompleteBoundary : isLastInRound,
                EventId : _writer.NextEventId(),
                ToolInvocationId : invocationId));
            protocolAppended = 1;
        }

        var receipt = await _writer.CommitRecorderBatchAsync(facts, protocolAppended, finishedRunId : null,
                                                             cancellationToken).ConfigureAwait(false);

        PendingTool? pending = null;
        if (_pendingTools.TryGetValue(invocationId, out var existingPending))
        {
            pending = existingPending with { Decision = decision, Outcome = outcome };
            _pendingTools[invocationId] = pending;
        }

        if (!isDenied) return;

        MarkInvocationSettled(invocationId, preparation.CallId);
        if (pending is not null)
        {
            var item = CreateToolHistoryItem(pending, invocationId, result : null,
                                             nameof(ToolCallExecutionState.KnownNotStarted),
                                             outputIncomplete : false, receipt.CommitPosition);
            await PublishHistoryItemAsync(item, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RecordResultAsync(
        ToolPreparation preparation, ToolResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(result);

        // 硬阻断副作用工具、不完整执行及补丁结算。
        if (!ToolCapabilities.IsReadOnly(preparation.Capability) ||
            result.ExecutionIncomplete ||
            result.PatchChanges is { Count: > 0 })
            throw new NotSupportedException(SessionContentStoreWriter.SideEffectBlockedMessage);

        var invocationId = GetInvocationId(preparation);
        EnsureNotCompleted(invocationId);

        var pending = _pendingTools.GetValueOrDefault(invocationId)
                   ?? new PendingTool(_assistantCalls.GetValueOrDefault(invocationId), preparation, null, null);

        var facts = new List<SessionContentFact>(2)
        {
            new SettleToolConfirmedResultFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                Succeeded : result.Succeeded,
                ProtocolResultText : result.Content,
                UiResultText : result.Content,
                StdoutText : result.Stdout,
                StderrText : result.Stderr,
                ExitCode : result.ExitCode,
                TimedOut : result.TimedOut,
                OutputTruncated : result.OutputTruncated,
                PatchFiles : null,
                EventId : _writer.NextEventId())
        };

        var protocolIndex = _writer.PersistedProtocolIndex;
        var isLastInRound = _openRoundUnsettledCallIds.Count == 1 &&
                            _openRoundUnsettledCallIds.Contains(preparation.CallId);
        facts.Add(new AppendProtocolMessageFact(
            RunId : RunId,
            MessageId : _writer.FormatMessageId(protocolIndex),
            ProtocolIndex : protocolIndex,
            Role : "Tool",
            TextContent : result.Content,
            ToolCallId : preparation.CallId,
            ToolName : preparation.ToolName,
            AdvanceCompleteBoundary : isLastInRound,
            EventId : _writer.NextEventId(),
            ToolInvocationId : invocationId));

        var receipt = await _writer.CommitRecorderBatchAsync(facts, protocolMessagesAppended : 1, finishedRunId : null,
                                                             cancellationToken).ConfigureAwait(false);

        MarkInvocationSettled(invocationId, preparation.CallId);
        var item = CreateToolHistoryItem(pending, invocationId, result,
                                         nameof(ToolCallExecutionState.ConfirmedResult),
                                         outputIncomplete : false, receipt.CommitPosition);
        await PublishHistoryItemAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordNotStartedAsync(ToolCallRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.State != ToolCallExecutionState.KnownNotStarted)
            throw new ArgumentException("Only known-not-started invocations can be recorded through this callback.",
                                        nameof(record));

        var invocationId = record.InvocationId ?? GetCurrentInvocationId(record.CallId);
        EnsureNotCompleted(invocationId);

        var pending = _pendingTools.GetValueOrDefault(invocationId);
        if (pending is null)
        {
            if (!_assistantCalls.TryGetValue(invocationId, out var call))
                throw new InvalidOperationException("The invocation has no recorded assistant tool call.");
            pending = new PendingTool(call, null, null, record.Approval);
        }

        var reason = record.NotStartedReason ?? record.PreparationError ?? record.Approval ?? "Tool was not started.";
        var facts  = new List<SessionContentFact>(2);

        if (!_preparedInvocations.Contains(invocationId) && !string.IsNullOrWhiteSpace(record.PreparationError))
        {
            facts.Add(new FailToolPreparationFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                PreparationError : record.PreparationError,
                ProtocolExplanationText : reason,
                EventId : _writer.NextEventId()));
        }
        else
        {
            facts.Add(new SettleToolKnownNotStartedFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                NotStartedReason : reason,
                ProtocolExplanationText : reason,
                EventId : _writer.NextEventId()));
        }

        var protocolIndex = _writer.PersistedProtocolIndex;
        var isLastInRound = _openRoundUnsettledCallIds.Count == 1 &&
                            _openRoundUnsettledCallIds.Contains(record.CallId);
        facts.Add(new AppendProtocolMessageFact(
            RunId : RunId,
            MessageId : _writer.FormatMessageId(protocolIndex),
            ProtocolIndex : protocolIndex,
            Role : "Tool",
            TextContent : reason,
            ToolCallId : record.CallId,
            ToolName : record.ToolName,
            AdvanceCompleteBoundary : isLastInRound,
            EventId : _writer.NextEventId(),
            ToolInvocationId : invocationId));

        var receipt = await _writer.CommitRecorderBatchAsync(facts, protocolMessagesAppended : 1, finishedRunId : null,
                                                             cancellationToken).ConfigureAwait(false);

        MarkInvocationSettled(invocationId, record.CallId);
        var item = CreateToolHistoryItem(pending, invocationId, result : null,
                                         nameof(ToolCallExecutionState.KnownNotStarted),
                                         outputIncomplete : false, receipt.CommitPosition, record);
        await PublishHistoryItemAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public Task RecordCompactionAsync(ContextChange change, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Compaction persistence is not supported on the isolated incremental store seam.");

    public Task RecordCompactionFailedAsync(CompactionFailureReason reason, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Compaction failure persistence is not supported on the isolated incremental store seam.");

    public Task RecordGrantEventsAsync(
        IReadOnlyList<PermissionGrantEventRecord> events, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Grant-event audit persistence is not supported on the isolated incremental store seam.");

    public Task RecordModelUsageAsync(
        int? inputTokens, int? outputTokens, string? finishReason, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public async Task CompleteAsync(
        AgentResult result, IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_writer.IsRunFinished(RunId)) return;

        var facts = new List<SessionContentFact>
        {
            new FinishRunFact(
                TurnId : TurnId,
                RunId : RunId,
                Status : result.Status.ToString(),
                ErrorRedacted : _redactor.RedactNullable(result.Error),
                FinalMessageId : _lastFinalMessageId,
                Steps : result.Steps,
                ToolExecutions : result.ToolExecutions,
                CompletionAuditEventId : _writer.NextEventId())
        };

        await _writer.CommitRecorderBatchAsync(facts, protocolMessagesAppended : 0, finishedRunId : RunId,
                                               cancellationToken).ConfigureAwait(false);

        _pendingTools.Clear();
        _assistantCalls.Clear();
        _currentInvocationIds.Clear();
        _openRoundUnsettledCallIds.Clear();
    }

    private void MarkInvocationSettled(string invocationId, string callId)
    {
        _completedInvocationIds.Add(invocationId);
        _pendingTools.Remove(invocationId);
        _assistantCalls.Remove(invocationId);
        _openRoundUnsettledCallIds.Remove(callId);
        if (_currentInvocationIds.GetValueOrDefault(callId) == invocationId)
            _currentInvocationIds.Remove(callId);
    }

    private string GetCurrentInvocationId(string callId) =>
        _currentInvocationIds.TryGetValue(callId, out var invocationId)
            ? invocationId
            : throw new InvalidOperationException("The tool call does not belong to the current assistant round.");

    private string GetInvocationId(ToolPreparation preparation) =>
        _preparationInvocationIds.TryGetValue(preparation, out var invocationId)
            ? invocationId
            : GetCurrentInvocationId(preparation.CallId);

    private void EnsureNotCompleted(string invocationId)
    {
        if (_completedInvocationIds.Contains(invocationId))
            throw new InvalidOperationException($"Tool invocation '{invocationId}' already has a persisted result.");
    }

    private async Task PublishHistoryItemAsync(SessionHistoryItem item, CancellationToken cancellationToken)
    {
        if (_historyItemCommitted is null) return;
        try
        {
            await _historyItemCommitted(item, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReportHistoryPublishError(ex);
        }
    }

    private void ReportHistoryPublishError(Exception exception)
    {
        var safeMessage = _redactor.Redact(exception.Message);
        if (safeMessage.Length > 512) safeMessage = safeMessage[..512];
        _displayFailureCount++;
        DisplayWarning = $"Live history display failed for {_displayFailureCount} item(s): {safeMessage}";
        var safeException = new InvalidOperationException(safeMessage);
        try
        {
            if (_historyPublishError is not null) _historyPublishError(safeException);
            else Trace.TraceError("Session history display callback failed: {0}", safeMessage);
        }
        catch (Exception reportError)
        {
            Trace.TraceError("Session history display error reporter failed: {0}",
                             _redactor.Redact(reportError.Message));
        }
    }

    private SessionHistoryItem CreateToolHistoryItem(
        PendingTool     pending,
        string          invocationId,
        ToolResult?     result,
        string          state,
        bool            outputIncomplete,
        long            commitPosition,
        ToolCallRecord? execution = null)
    {
        var preparation = pending.Preparation;
        var displayId   = _invocationDisplayIds.GetValueOrDefault(invocationId)
                       ?? _writer.FormatToolDisplayEntryId(RunId, invocationId);
        var source = preparation?.ExternalCallTarget ?? execution?.ExternalCallTarget;
        return NewHistoryItem(SessionHistoryKind.Tool,
                              result?.Content,
                              callId : preparation?.CallId ?? pending.Call?.Id ?? execution?.CallId ?? string.Empty,
                              invocationId : invocationId,
                              toolName : preparation?.ToolName ?? pending.Call?.FunctionName ?? string.Empty,
                              argumentsJson : pending.Call?.ArgumentsJson,
                              capability : preparation?.Capability ?? execution?.Capability,
                              summary : preparation?.Summary       ?? execution?.Summary ?? string.Empty,
                              targetPaths : preparation?.TargetPaths,
                              executionPolicy : preparation?.ExecutionPolicy,
                              approval : pending.Outcome ?? execution?.Approval,
                              state : state,
                              preparationError : _redactor.RedactNullable(execution?.PreparationError),
                              notStartedReason : _redactor.RedactNullable(execution?.NotStartedReason),
                              succeeded : result?.Succeeded,
                              exitCode : result?.ExitCode,
                              timedOut : result?.TimedOut               ?? false,
                              outputTruncated : result?.OutputTruncated ?? false,
                              stdout : result?.Stdout,
                              stderr : result?.Stderr,
                              patchChanges : result?.PatchChanges,
                              outputIncomplete : outputIncomplete) with
        {
            Id                  = displayId,
            Sequence            = commitPosition,
            McpServerId         = _redactor.RedactNullable(source?.ServerId),
            McpOriginalToolName = _redactor.RedactNullable(source?.OriginalToolName)
        };
    }

    private SessionHistoryItem NewHistoryItem(
        string kind, string? text = null, string? reasoning = null, string? callId = null,
        string? toolName = null, string? argumentsJson = null, string? capability = null,
        string? summary = null, IReadOnlyList<string>? targetPaths = null, string? executionPolicy = null,
        string? approval = null, string? state = null, bool? succeeded = null, int? exitCode = null,
        bool timedOut = false, bool outputTruncated = false, string? stdout = null, string? stderr = null,
        IReadOnlyList<PatchChange>? patchChanges = null, bool outputIncomplete = false,
        string? preparationError = null, string? invocationId = null, string? notStartedReason = null) => new()
    {
        Id               = string.Empty,
        Sequence         = 0,
        SessionId        = SessionId,
        TurnId           = TurnId,
        RunId            = RunId,
        Kind             = kind,
        Text             = text,
        Reasoning        = reasoning,
        CallId           = callId,
        InvocationId     = invocationId,
        ToolName         = toolName,
        ArgumentsJson    = argumentsJson,
        Capability       = capability,
        Summary          = summary,
        TargetPaths      = targetPaths,
        ExecutionPolicy  = executionPolicy,
        Approval         = approval,
        PreparationError = preparationError,
        NotStartedReason = notStartedReason,
        State            = state,
        Succeeded        = succeeded,
        ExitCode         = exitCode,
        TimedOut         = timedOut,
        OutputTruncated  = outputTruncated,
        Stdout           = stdout,
        Stderr           = stderr,
        PatchChanges     = patchChanges,
        OutputIncomplete = outputIncomplete
    };

    private static string? ReasoningText(IReadOnlyList<ReasoningContent>? entries)
    {
        if (entries is not { Count: > 0 }) return null;

        string? joined = null;
        foreach (var entry in entries)
        {
            var text = entry.Text;
            if (string.IsNullOrEmpty(text)) continue;
            joined = joined is null ? text : $"{joined}\n{text}";
        }

        return joined;
    }

    private sealed record PendingTool(
        ChatToolCall?       Call,
        ToolPreparation?    Preparation,
        PermissionDecision? Decision,
        string?             Outcome);
}
