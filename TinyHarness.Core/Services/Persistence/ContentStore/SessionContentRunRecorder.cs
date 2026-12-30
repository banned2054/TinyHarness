using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         面向隔离 SQLite v3 写入端的 <see cref="IRunRecorder" /> 实现：覆盖普通只读与副作用工具完整五维生命周期、
///         事务 B 可靠结算（含逐文件补丁与未知结果阻断）、脱敏授权审计与宿主 MCP 图片预读原子意图/终态，
///         并在 SQLite 确认落盘后才推进内存调用状态与实时历史回调。
///     </para>
///     <para>
///         <see cref="IRunRecorder" /> implementation for the isolated SQLite v3 writer covering the full five-dimensional
///         lifecycle for read-only and side-effect tools, reliable Transaction B settlement (including per-file patches
///         and unknown-result blocking), redacted grant-event audits, and atomic host MCP image pre-read intent/terminal
///         transitions with confirm-before-advance projections.
///     </para>
/// </summary>
internal sealed partial class SessionContentRunRecorder : IStructuredAuthorizationRunRecorder, IHostImageRunRecorder
{
    private const int MaxArtifactBytes  = 2 * 1024 * 1024;
    private const int MaxArtifactsBytes = 4 * 1024 * 1024;

    private readonly SessionContentStoreWriter                               _writer;
    private readonly Func<CancellationToken, Task>                           _commitInitialContext;
    private readonly SecretRedactor                                          _redactor;
    private readonly Func<SessionHistoryItem, CancellationToken, ValueTask>? _historyItemCommitted;
    private readonly Action<Exception>?                                      _historyPublishError;

    private readonly Dictionary<string, ChatToolCall>                          _assistantCalls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string>                                _currentInvocationIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingTool>                           _pendingTools = new(StringComparer.Ordinal);
    private readonly Dictionary<ToolPreparation, string>                       _preparationInvocationIds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, string>                                _invocationDisplayIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionContentMcpImageObservationFact> _mcpIntentObservations = new(StringComparer.Ordinal);
    private readonly HashSet<string>                                           _preparedInvocations = new(StringComparer.Ordinal);
    private readonly HashSet<string>                                           _intentCommittedInvocations = new(StringComparer.Ordinal);
    private readonly HashSet<string>                                           _hostImageInvocations = new(StringComparer.Ordinal);
    private readonly HashSet<string>                                           _completedInvocationIds = new(StringComparer.Ordinal);
    private readonly HashSet<string>                                           _openRoundUnsettledCallIds = new(StringComparer.Ordinal);

    private int     _nextInvocationSequence;
    private int     _nextDeclarationOrdinal;
    private int     _roundIndex;
    private int     _displayFailureCount;
    private string? _lastFinalMessageId;
    private string?              _confirmedUserDisplayId;
    private long                 _confirmedUserCommitPosition;
    private ChatSession?         _session;
    private ConversationContext? _context;
    private UserImageInput?      _initialImageInput;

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

    internal void AttachRuntimeContext(
        ChatSession session, ConversationContext context, UserImageInput? initialImageInput = null)
    {
        _session           = session;
        _context           = context;
        _initialImageInput = initialImageInput;
    }

    internal void NotifyInitialUserCommitted(string displayEntryId, long commitPosition)
    {
        _confirmedUserDisplayId      = displayEntryId;
        _confirmedUserCommitPosition = commitPosition;
    }

    internal void MarkIntentCommitted(string invocationId, SessionContentMcpImageObservationFact? mcpIntent)
    {
        _intentCommittedInvocations.Add(invocationId);
        if (mcpIntent is not null)
            _mcpIntentObservations[invocationId] = mcpIntent;
    }

    public async Task StartAsync(string systemPrompt, string userInput, CancellationToken cancellationToken)
    {
        await _commitInitialContext(cancellationToken).ConfigureAwait(false);
        if (_confirmedUserDisplayId is null) return;

        var userItem = NewHistoryItem(SessionHistoryKind.User, userInput) with
        {
            Id         = _confirmedUserDisplayId,
            Sequence   = _confirmedUserCommitPosition,
            ImageInput = _initialImageInput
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
        var nextDeclOrd   = _nextDeclarationOrdinal;
        var facts         = new List<SessionContentFact>((toolCalls?.Count ?? 0) + 1);
        var stagedCalls   = new List<(ChatToolCall Call, string InvocationId, string DisplayEntryId)>(toolCalls?.Count ?? 0);
        var declaredParts = new List<SessionContentDeclaredToolPart>(toolCalls?.Count ?? 0);

        if (hasTools)
        {
            for (var i = 0; i < toolCalls!.Count; i++)
            {
                var call         = toolCalls[i];
                var invocationId = $"call-{checked(++nextSeq):D8}";
                var declOrdinal  = checked(nextDeclOrd++);
                var displayId    = _writer.FormatToolDisplayEntryId(RunId, invocationId);
                stagedCalls.Add((call, invocationId, displayId));
                declaredParts.Add(new SessionContentDeclaredToolPart(invocationId, call.Id));
                facts.Add(new DeclareToolCallFact(
                    TurnId : TurnId,
                    RunId : RunId,
                    InvocationId : invocationId,
                    CallId : call.Id,
                    DeclarationOrdinal : declOrdinal,
                    RoundIndex : currentRound,
                    ToolName : call.FunctionName,
                    DisplayEntryId : displayId,
                    ArgumentsJson : call.ArgumentsJson,
                    EventId : _writer.NextEventId()));
            }
        }

        var protocolIndex = _writer.PersistedProtocolIndex;
        var messageId     = _writer.FormatMessageId(protocolIndex);
        // 空集合没有协议分片，单独记录与默认投影不同的可选字段状态。
        if (toolCalls is null || assistantMessage.Reasoning is { Count: 0 })
        {
            var metadata = new System.Text.Json.Nodes.JsonObject
            {
                ["event"] = "assistant.collections", ["protocolIndex"] = protocolIndex,
                ["nullToolCalls"] = toolCalls is null, ["emptyReasoning"] = assistantMessage.Reasoning is { Count: 0 }
            };
            facts.Add(new RecordControlEventFact("audit", metadata.ToJsonString(), _writer.NextEventId()));
        }
        var texts         = assistantMessage.DisplayTextItems;
        var primaryKind   = texts.Count > 0 && texts[0].IsAnswer(hasTools)
            ? SessionHistoryKind.Final
            : SessionHistoryKind.Process;
        var assistantDisplayId = texts.Count > 0
            ? _writer.FormatAssistantDisplayEntryId(RunId, protocolIndex, 0)
            : null;
        var textItemParts = assistantMessage.TextItems is { Count: > 0 } rawTextItems
            ? rawTextItems.Select(t => new SessionContentAssistantTextItemPart(t.Text, t.MessageId, t.Phase)).ToArray()
            : null;
        var reasoningParts = assistantMessage.Reasoning is { Count: > 0 } rawReasoning
            ? rawReasoning.Select(r => new SessionContentReasoningPart(
                                      r.Text,
                                      r.ProtectedData,
                                      r.ItemId,
                                      r.ProtectedData is not null || r.ItemId is not null
                                          ? PersistedReasoning.ComputeOpaqueHash(r.ProtectedData, r.ItemId).ToLowerInvariant()
                                          : null)).ToArray()
            : null;
        var visibleReasoning = ReasoningText(assistantMessage.Reasoning);
        List<SessionContentDisplayEntryPart>? additionalDisplayEntries = null;
        if (texts.Count > 1)
        {
            additionalDisplayEntries = new List<SessionContentDisplayEntryPart>(texts.Count - 1);
            for (var i = 1; i < texts.Count; i++)
            {
                var itemKind = texts[i].IsAnswer(hasTools) ? SessionHistoryKind.Final : SessionHistoryKind.Process;
                additionalDisplayEntries.Add(new SessionContentDisplayEntryPart(
                    _writer.FormatAssistantDisplayEntryId(RunId, protocolIndex, i),
                    itemKind,
                    i));
            }
        }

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
            DeclaredTools : declaredParts.Count > 0 ? declaredParts : null,
            TextItems : textItemParts,
            ReasoningParts : reasoningParts,
            VisibleReasoningText : visibleReasoning,
            AdditionalDisplayEntries : additionalDisplayEntries));

        SessionContentCommitReceipt receipt;
        try
        {
            receipt = await _writer.CommitRecorderBatchAsync(facts, protocolMessagesAppended : 1, finishedRunId : null,
                                                             cancellationToken).ConfigureAwait(false);
        }
        catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
        {
            ApplyConfirmedAssistantDeclarations(nextSeq, nextDeclOrd, hasTools, messageId, stagedCalls);
            throw;
        }

        // 仅在 SQLite 提交确认后推进调用表、声明序号、轮次计数与实时历史展示。
        ApplyConfirmedAssistantDeclarations(nextSeq, nextDeclOrd, hasTools, messageId, stagedCalls);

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

    private PrepareToolCallFact PrepareFact(ToolPreparation preparation, string invocationId)
    {
        var requiresMcpIntent = preparation.McpImageApproval is not null &&
                                string.Equals(preparation.Capability, ToolCapabilities.McpCall, StringComparison.Ordinal);
        return new PrepareToolCallFact(
            TurnId : TurnId,
            RunId : RunId,
            InvocationId : invocationId,
            CallId : preparation.CallId,
            ToolName : preparation.ToolName,
            Capability : preparation.Capability,
            Summary : _redactor.Redact(preparation.Summary),
            RequiresMcpImageObservationIntent : requiresMcpIntent,
            ExecutionPolicy : _redactor.RedactNullable(preparation.ExecutionPolicy),
            TargetPathsJson : preparation.TargetPaths is null ? null :
                new System.Text.Json.Nodes.JsonArray(preparation.TargetPaths.Select(path =>
                    System.Text.Json.Nodes.JsonValue.Create(_redactor.Redact(path))).ToArray()).ToJsonString(),
            EventId : _writer.NextEventId());
    }

    public async Task RecordPreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        var invocationId = GetCurrentInvocationId(preparation.CallId);
        EnsureNotCompleted(invocationId);

        var fact = PrepareFact(preparation, invocationId);

        await _writer.CommitRecorderBatchAsync([fact], protocolMessagesAppended : 0, finishedRunId : null,
                                               cancellationToken).ConfigureAwait(false);

        var rawCall = _assistantCalls.GetValueOrDefault(invocationId);
        _pendingTools[invocationId]            = new PendingTool(rawCall, preparation, null, null);
        _preparationInvocationIds[preparation] = invocationId;
        _preparedInvocations.Add(invocationId);
    }

    public async Task RecordHostImagePreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        if (preparation.McpImageApproval is null ||
            !string.Equals(preparation.Capability, ToolCapabilities.McpCall, StringComparison.Ordinal) ||
            !preparation.CallId.StartsWith("host-image-", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid host image operation.");

        var invocationId = preparation.CallId;
        EnsureNotCompleted(invocationId);
        var displayId   = _writer.FormatToolDisplayEntryId(RunId, invocationId);
        var declOrdinal = _nextDeclarationOrdinal;

        var facts = new SessionContentFact[]
        {
            new DeclareToolCallFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                CallId : preparation.CallId,
                DeclarationOrdinal : declOrdinal,
                RoundIndex : _roundIndex,
                ToolName : preparation.ToolName,
                DisplayEntryId : displayId,
                ArgumentsJson : preparation.Arguments.ToJsonString(),
                EventId : _writer.NextEventId()),
            PrepareFact(preparation, invocationId)
        };

        try
        {
            await _writer.CommitRecorderBatchAsync(facts, protocolMessagesAppended : 0, finishedRunId : null,
                                                   cancellationToken).ConfigureAwait(false);
        }
        catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
        {
            ApplyConfirmedHostImagePrepared(invocationId, displayId, declOrdinal + 1, preparation);
            throw;
        }

        ApplyConfirmedHostImagePrepared(invocationId, displayId, declOrdinal + 1, preparation);
    }

    private void ApplyConfirmedAssistantDeclarations(
        int                                                                  nextSeq,
        int                                                                  nextDeclOrd,
        bool                                                                 hasTools,
        string                                                               messageId,
        List<(ChatToolCall Call, string InvocationId, string DisplayEntryId)> stagedCalls)
    {
        _nextInvocationSequence = nextSeq;
        _nextDeclarationOrdinal = nextDeclOrd;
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
    }

    private void ApplyConfirmedHostImagePrepared(
        string invocationId, string displayId, int nextDeclOrd, ToolPreparation preparation)
    {
        _nextDeclarationOrdinal = nextDeclOrd;
        _hostImageInvocations.Add(invocationId);
        _invocationDisplayIds[invocationId]    = displayId;
        _pendingTools[invocationId]            = new PendingTool(null, preparation, null, null);
        _preparationInvocationIds[preparation] = invocationId;
        _preparedInvocations.Add(invocationId);
    }

    public Task RecordPermissionAsync(
        ToolPreparation preparation, PermissionDecision decision, string outcome, CancellationToken cancellationToken)
    {
        // 非结构化接口严禁凭 outcome 字符串推断 Ask 结论；仅接受明确 Allow（只读/策略）与 Deny。
        var status = decision switch
        {
            PermissionDecision.Deny  => SessionContentAuthorizationStatus.ExplicitlyDenied,
            PermissionDecision.Allow => ToolCapabilities.IsReadOnly(preparation.Capability)
                ? SessionContentAuthorizationStatus.NotRequired
                : SessionContentAuthorizationStatus.PolicyAutoAllowed,
            _ => throw new NotSupportedException(
                     $"Unstructured PermissionDecision.{decision} requires RecordStructuredPermissionAsync.")
        };
        var deniedReason = status == SessionContentAuthorizationStatus.ExplicitlyDenied ? outcome : null;
        return RecordStructuredPermissionAsync(preparation, decision, status, outcome, deniedReason, cancellationToken);
    }

    public async Task RecordStructuredPermissionAsync(
        ToolPreparation                    preparation,
        PermissionDecision                 decision,
        SessionContentAuthorizationStatus? status,
        string                             outcome,
        string?                            deniedReason,
        CancellationToken                  cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        var invocationId = GetInvocationId(preparation);
        EnsureNotCompleted(invocationId);

        // 审批通道不可用（status == null）：只记录审计事实，留待后续 RecordNotStartedAsync 统一结算为 KnownNotStarted。
        if (status is null)
        {
            var audit = new AuditRecord
            {
                RunId        = RunId,
                Kind         = "tool.permission",
                ExecutionPolicy = _redactor.RedactNullable(preparation.ExecutionPolicy),
                InvocationId = invocationId,
                ToolName     = _redactor.Redact(preparation.ToolName),
                CallId       = _redactor.Redact(preparation.CallId),
                Capability   = _redactor.Redact(preparation.Capability),
                Decision     = decision.ToString(),
                Outcome      = _redactor.Redact(outcome)
            };
            var auditJson = JsonSerializer.Serialize(audit, PersistenceJsonContext.Default.AuditRecord);
            await _writer.CommitRecorderBatchAsync(
                [new RecordControlEventFact("audit", auditJson, _writer.NextEventId())],
                protocolMessagesAppended : 0, finishedRunId : null, cancellationToken).ConfigureAwait(false);
            return;
        }

        var isDenied = status.Value == SessionContentAuthorizationStatus.ExplicitlyDenied;
        var explanation = isDenied ? deniedReason ?? outcome : null;
        var diagnosticOutcome = _redactor.Redact(outcome);
        var isHostImage = _hostImageInvocations.Contains(invocationId);
        var facts = new List<SessionContentFact>(2)
        {
            new AuthorizeToolCallFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                Status : status.Value,
                Outcome : diagnosticOutcome,
                DeniedReason : _redactor.RedactNullable(explanation),
                ProtocolExplanationText : explanation,
                ExecutionPolicy : _redactor.RedactNullable(preparation.ExecutionPolicy),
                EventId : _writer.NextEventId())
        };

        var protocolAppended = 0;
        if (isDenied && !isHostImage)
        {
            var protocolIndex = _writer.PersistedProtocolIndex;
            var isLastInRound = _openRoundUnsettledCallIds.Count == 1 &&
                                _openRoundUnsettledCallIds.Contains(preparation.CallId);
            facts.Add(new AppendProtocolMessageFact(
                RunId : RunId,
                MessageId : _writer.FormatMessageId(protocolIndex),
                ProtocolIndex : protocolIndex,
                Role : "Tool",
                TextContent : explanation,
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
            pending = existingPending with { Decision = decision, Outcome = diagnosticOutcome };
            _pendingTools[invocationId] = pending;
        }

        if (!isDenied) return;

        MarkInvocationSettled(invocationId, preparation.CallId);
        if (pending is not null)
        {
            var item = CreateToolHistoryItem(pending, invocationId, result : null,
                                             nameof(ToolCallExecutionState.KnownNotStarted),
                                             outputIncomplete : false, receipt.CommitPosition) with
            {
                NotStartedReason = _redactor.RedactNullable(explanation)
            };
            await PublishHistoryItemAsync(item, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task RecordResultAsync(
        ToolPreparation preparation, ToolResult result, CancellationToken cancellationToken) =>
        RecordResultWithMcpTerminalAsync(preparation, result, mcpTerminalOverride : null, cancellationToken);

    internal async Task RecordResultWithMcpTerminalAsync(
        ToolPreparation                        preparation,
        ToolResult                             result,
        SessionContentMcpImageObservationFact? mcpTerminalOverride,
        CancellationToken                      cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(result);

        var invocationId = GetInvocationId(preparation);
        EnsureNotCompleted(invocationId);

        var pending = _pendingTools.GetValueOrDefault(invocationId)
                   ?? new PendingTool(_assistantCalls.GetValueOrDefault(invocationId), preparation, null, null);
        var hasUnknownPatch = result.PatchChanges?.Any(change => change.State == PatchChange.UnknownState) == true;
        var executionUnknown = result.ExecutionIncomplete || hasUnknownPatch;
        var patchFiles = ConvertPatchFiles(result.PatchChanges);
        var isHostImage = _hostImageInvocations.Contains(invocationId);

        var remainingBytes = MaxArtifactsBytes;
        var stdout         = result.Stdout;
        var stderr         = result.Stderr;
        var outputWarnings = new List<string>();
        if (result.ExecutionIncomplete)
            outputWarnings.Add("tool execution is incomplete; retained output does not confirm overall completion");
        else if (hasUnknownPatch)
            outputWarnings.Add("patch execution left one or more file outcomes unknown");

        if (result.StdoutArtifactPath is { } stdoutPath)
        {
            var artifact = await ReadArtifactAsync(stdoutPath, remainingBytes, cancellationToken).ConfigureAwait(false);
            remainingBytes -= artifact.BytesRead;
            if (artifact.Text is not null) stdout = artifact.Text;
            if (artifact.Warning is not null) outputWarnings.Add("stdout: " + artifact.Warning);
        }

        if (result.StderrArtifactPath is { } stderrPath)
        {
            var artifact = await ReadArtifactAsync(stderrPath, remainingBytes, cancellationToken).ConfigureAwait(false);
            if (artifact.Text is not null) stderr = artifact.Text;
            if (artifact.Warning is not null) outputWarnings.Add("stderr: " + artifact.Warning);
        }

        var outputWarning = outputWarnings.Count == 0 ? null : string.Join("; ", outputWarnings);
        var outputIncomplete = executionUnknown || outputWarning is not null;

        SessionContentMcpImageObservationFact? mcpTerminal = null;
        string? mcpTerminalEventId = null;
        if (!executionUnknown && _mcpIntentObservations.TryGetValue(invocationId, out var mcpIntent))
        {
            if (mcpTerminalOverride is not null)
            {
                mcpTerminal = mcpTerminalOverride;
            }
            else
            {
                var rawOutput = result.Content;
                var isUnsafeOrEmpty = string.IsNullOrWhiteSpace(rawOutput) ||
                                      ImageObservationText.IsUnsafeToolResult(rawOutput, _redactor.ContainsKnownSecret);
                var safeOutput = isUnsafeOrEmpty
                    ? "The MCP image response was empty or contained protected content."
                    : ImageObservationSelection.Bound(_redactor.Redact(rawOutput), SessionImageObservation.MaxOutput);
                var state = isUnsafeOrEmpty || !result.Succeeded
                    ? "Failed"
                    : result.OutputTruncated || rawOutput.Length > SessionImageObservation.MaxOutput
                        ? "Partial"
                        : "Completed";
                mcpTerminal = mcpIntent with { State = state, OutputText = safeOutput };
            }

            mcpTerminalEventId = _writer.NextEventId();
        }

        var facts = new List<SessionContentFact>(2);
        if (executionUnknown && _intentCommittedInvocations.Contains(invocationId))
        {
            facts.Add(new SettleToolUnknownResultFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                Succeeded : result.Succeeded ? null : false,
                ExecutionIncomplete : result.ExecutionIncomplete,
                OutputIncomplete : result.ExecutionIncomplete || hasUnknownPatch,
                OutputWarning : outputWarning,
                Reason : "tool execution is incomplete or left file outcomes unknown",
                ProtocolResultText : result.Content,
                UiResultText : result.Content,
                StdoutText : stdout,
                StderrText : stderr,
                PatchFiles : patchFiles,
                EventId : _writer.NextEventId()));
        }
        else
        {
            facts.Add(new SettleToolConfirmedResultFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                Succeeded : result.Succeeded,
                ProtocolResultText : result.Content,
                UiResultText : result.Content,
                StdoutText : stdout,
                StderrText : stderr,
                ExitCode : result.ExitCode,
                TimedOut : result.TimedOut,
                OutputTruncated : result.OutputTruncated,
                PatchFiles : patchFiles,
                ExecutionPolicy : _redactor.RedactNullable(preparation.ExecutionPolicy),
                EventId : _writer.NextEventId(),
                McpObservationTerminal : mcpTerminal,
                McpObservationEventId : mcpTerminalEventId,
                OutputWarning : outputWarning,
                OutputIncomplete : outputIncomplete));
        }

        var protocolAppended = 0;
        if (!isHostImage)
        {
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
            protocolAppended = 1;
        }

        SessionContentCommitReceipt receipt;
        try
        {
            receipt = await _writer.CommitRecorderBatchAsync(facts, protocolAppended, finishedRunId : null,
                                                             cancellationToken).ConfigureAwait(false);
        }
        catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
        {
            MarkInvocationSettled(invocationId, preparation.CallId);
            throw;
        }

        MarkInvocationSettled(invocationId, preparation.CallId);
        var executionState = executionUnknown
            ? nameof(ToolCallExecutionState.UnknownResult)
            : nameof(ToolCallExecutionState.ConfirmedResult);
        var item = CreateToolHistoryItem(pending, invocationId, result, executionState,
                                         outputIncomplete : outputIncomplete, receipt.CommitPosition,
                                         stdout : stdout, stderr : stderr, outputWarning : outputWarning);
        await PublishHistoryItemAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public Task RecordNotStartedAsync(ToolCallRecord record, CancellationToken cancellationToken) =>
        RecordNotStartedWithMcpTerminalAsync(record, mcpTerminalOverride : null, cancellationToken);

    internal async Task RecordNotStartedWithMcpTerminalAsync(
        ToolCallRecord                         record,
        SessionContentMcpImageObservationFact? mcpTerminalOverride,
        CancellationToken                      cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.State != ToolCallExecutionState.KnownNotStarted)
            throw new ArgumentException("Only known-not-started invocations can be recorded through this callback.",
                                        nameof(record));

        var invocationId = record.InvocationId ?? GetCurrentInvocationId(record.CallId);
        EnsureNotCompleted(invocationId);

        var isHostImage = _hostImageInvocations.Contains(invocationId);
        var pending     = _pendingTools.GetValueOrDefault(invocationId);
        if (pending is null)
        {
            if (!_assistantCalls.TryGetValue(invocationId, out var call))
                throw new InvalidOperationException("The invocation has no recorded assistant tool call.");
            pending = new PendingTool(call, null, null, record.Approval);
        }

        var reason = record.NotStartedReason ?? record.PreparationError ?? record.Approval ?? "Tool was not started.";
        var facts  = new List<SessionContentFact>(2);

        SessionContentMcpImageObservationFact? mcpNotDispatched = null;
        string? mcpEventId = null;
        if (_mcpIntentObservations.TryGetValue(invocationId, out var mcpIntent))
        {
            mcpNotDispatched = mcpTerminalOverride ?? mcpIntent with
            {
                State      = "NotDispatched",
                OutputText = ImageObservationSelection.Bound(_redactor.Redact(reason), SessionImageObservation.MaxOutput)
            };
            mcpEventId = _writer.NextEventId();
        }

        if (!_preparedInvocations.Contains(invocationId) && !string.IsNullOrWhiteSpace(record.PreparationError))
        {
            facts.Add(new FailToolPreparationFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                PreparationError : _redactor.Redact(record.PreparationError),
                ProtocolExplanationText : reason,
                EventId : _writer.NextEventId(),
                McpServerId : _redactor.RedactNullable(record.ExternalCallTarget?.ServerId),
                McpOriginalToolName : _redactor.RedactNullable(record.ExternalCallTarget?.OriginalToolName)));
        }
        else
        {
            facts.Add(new SettleToolKnownNotStartedFact(
                TurnId : TurnId,
                RunId : RunId,
                InvocationId : invocationId,
                NotStartedReason : _redactor.Redact(reason),
                ProtocolExplanationText : reason,
                EventId : _writer.NextEventId(),
                McpObservationTerminal : mcpNotDispatched,
                McpObservationEventId : mcpEventId));
        }

        var protocolAppended = 0;
        if (!isHostImage)
        {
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
            protocolAppended = 1;
        }

        SessionContentCommitReceipt receipt;
        try
        {
            receipt = await _writer.CommitRecorderBatchAsync(facts, protocolAppended, finishedRunId : null,
                                                             cancellationToken).ConfigureAwait(false);
        }
        catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
        {
            MarkInvocationSettled(invocationId, record.CallId);
            throw;
        }

        MarkInvocationSettled(invocationId, record.CallId);
        var item = CreateToolHistoryItem(pending, invocationId, result : null,
                                         nameof(ToolCallExecutionState.KnownNotStarted),
                                         outputIncomplete : false, receipt.CommitPosition, record);
        await PublishHistoryItemAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordGrantEventsAsync(
        IReadOnlyList<PermissionGrantEventRecord> events, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0) return;

        var facts = new List<SessionContentFact>(events.Count);
        foreach (var grantEvent in events)
        {
            var redacted = grantEvent with
            {
                Targets = grantEvent.Targets.Select(_redactor.Redact).ToArray(),
                Reason  = _redactor.RedactNullable(grantEvent.Reason)
            };
            var json = JsonSerializer.Serialize(redacted,
                                                PermissionPersistenceJsonContext.Default.PermissionGrantEventRecord);
            facts.Add(new RecordControlEventFact("permission-grant-event", json, _writer.NextEventId()));
        }

        await _writer.CommitRecorderBatchAsync(facts, protocolMessagesAppended : 0, finishedRunId : null,
                                               cancellationToken).ConfigureAwait(false);
    }

    public Task RecordCompactionAsync(ContextChange change, CancellationToken cancellationToken)
    {
        if (_context is null)
            throw new InvalidOperationException(
                "Compaction persistence requires an attached ConversationContext on SessionContentRunRecorder.");
        return _writer.CommitCompactionCheckpointAsync(_context, change, cancellationToken);
    }

    public async Task RecordCompactionFailedAsync(CompactionFailureReason reason, CancellationToken cancellationToken)
    {
        // 仅记录脱敏固定原因，绝不包含模型正文或凭据。
        var audit = new AuditRecord
        {
            RunId   = RunId,
            Kind    = "context.compaction-failed",
            Outcome = reason.ToString()
        };
        var json = JsonSerializer.Serialize(audit, PersistenceJsonContext.Default.AuditRecord);
        await _writer.CommitRecorderBatchAsync(
            [new RecordControlEventFact("audit", json, _writer.NextEventId())],
            protocolMessagesAppended : 0, finishedRunId : null, cancellationToken).ConfigureAwait(false);
    }

    public Task RecordModelUsageAsync(
        int? inputTokens, int? outputTokens, string? finishReason, CancellationToken cancellationToken) =>
        // 按 (session_id, request_id) 在 RecordModelRequestAsync 单次落库，不与 model_usage 重复计费。
        Task.CompletedTask;

    public async Task RecordModelRequestAsync(ModelRequestProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var outcome      = string.IsNullOrWhiteSpace(progress.Outcome) ? "failed" : progress.Outcome;
        var requestKind  = progress.SummaryRequest ? "compaction" : progress.IsRetry ? "retry" : "primary";
        var modelInfo    = _session?.ModelSelection?.Model ?? _session?.InitialModel;
        var modelId      = modelInfo?.ModelId ?? "unknown";
        var protocol     = modelInfo?.ChatApi == ChatApiKind.Responses ? "responses" : "chat-completions";
        var endedUtcMs   = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var startedUtcMs = Math.Max(0, endedUtcMs - Math.Max(0, progress.ElapsedMilliseconds));
        var trust        = ClassifyUsageTrustLevel(outcome, progress.InputTokens, progress.CachedInputTokens,
                                                   progress.OutputTokens, progress.ReasoningTokens);

        var fact = new RecordModelRequestFact(
            RequestId : $"{RunId}:req:{progress.RequestNumber:D6}",
            RunId : RunId,
            RequestKind : requestKind,
            ModelId : modelId,
            Protocol : protocol,
            Outcome : outcome,
            StartedUtcMs : startedUtcMs,
            EndedUtcMs : endedUtcMs,
            RawInputTokens : progress.InputTokens,
            RawCachedInputTokens : progress.CachedInputTokens,
            RawOutputTokens : progress.OutputTokens,
            RawReasoningTokens : progress.ReasoningTokens,
            UsageTrustLevel : trust,
            EstimatedBudgetTokens : progress.EstimatedInputTokens > 0 ? progress.EstimatedInputTokens : null,
            AuditEventId : _writer.NextEventId(),
            Progress : progress);

        await _writer.CommitRecorderBatchAsync(
            [fact], protocolMessagesAppended : 0, finishedRunId : null, cancellationToken).ConfigureAwait(false);
    }

    internal static string ClassifyUsageTrustLevel(
        string outcome, int? inputTokens, int? cachedInputTokens, int? outputTokens, int? reasoningTokens)
    {
        // 异常或负值/超界（如 output=308, reasoning=309 或 cached > input）保留原始值并标记 inconsistent。
        if (inputTokens is < 0 ||
            cachedInputTokens is < 0 ||
            outputTokens is < 0 ||
            reasoningTokens is < 0 ||
            (cachedInputTokens is not null && (inputTokens is null || cachedInputTokens > inputTokens)) ||
            (reasoningTokens is not null && (outputTokens is null || reasoningTokens > outputTokens)))
            return "inconsistent";

        if (inputTokens is null && cachedInputTokens is null && outputTokens is null && reasoningTokens is null)
            return "missing";

        if (!string.Equals(outcome, "completed", StringComparison.Ordinal))
            return "partial";

        return inputTokens is not null && outputTokens is not null ? "verified" : "partial";
    }

    public async Task CompleteAsync(
        AgentResult result, IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_writer.IsRunFinished(RunId) || !_writer.IsHealthy) return;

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
                CompletionAuditEventId : _writer.NextEventId(),
                InputTokens : result.InputTokens,
                OutputTokens : result.OutputTokens,
                BudgetJson : result.Budget is null
                    ? null
                    : JsonSerializer.Serialize(result.Budget, SessionLogJsonContext.Default.RunBudgetSnapshot))
        };

        await _writer.CommitRecorderBatchAsync(facts, protocolMessagesAppended : 0, finishedRunId : RunId,
                                               cancellationToken).ConfigureAwait(false);

        _pendingTools.Clear();
        _assistantCalls.Clear();
        _currentInvocationIds.Clear();
        _openRoundUnsettledCallIds.Clear();
        _mcpIntentObservations.Clear();
    }

    private void MarkInvocationSettled(string invocationId, string callId)
    {
        _completedInvocationIds.Add(invocationId);
        _pendingTools.Remove(invocationId);
        _assistantCalls.Remove(invocationId);
        _mcpIntentObservations.Remove(invocationId);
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

    private static IReadOnlyList<SessionContentPatchFileInput>? ConvertPatchFiles(IReadOnlyList<PatchChange>? changes)
    {
        if (changes is not { Count: > 0 }) return null;

        var converted = new SessionContentPatchFileInput[changes.Count];
        for (var i = 0; i < changes.Count; i++)
        {
            var change = changes[i];
            var op = change.Operation.ToLowerInvariant() switch
            {
                "add" or "create"    => SessionContentPatchOperation.Create,
                "delete" or "remove" => SessionContentPatchOperation.Delete,
                "rename" or "move"   => SessionContentPatchOperation.Rename,
                _                    => SessionContentPatchOperation.Modify
            };
            var state = string.Equals(change.State, PatchChange.UnknownState, StringComparison.Ordinal)
                ? SessionContentPatchFileState.Unknown
                : SessionContentPatchFileState.Confirmed;
            converted[i] = new SessionContentPatchFileInput(change.Path, op, state, change.Diff);
        }

        return converted;
    }

    internal async Task PublishHistoryItemAsync(SessionHistoryItem item, CancellationToken cancellationToken)
    {
        if (_historyItemCommitted is null) return;
        try
        {
            if (item.Kind == SessionHistoryKind.Tool)
            {
                await using var connection = await _writer.Database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                          .ConfigureAwait(false);
                using var tx = connection.BeginTransaction(deferred: true);
                SessionContentQueryStore.EnsureSessionReadable(connection, tx, SessionId);
                using var command = connection.CreateCommand();
                command.Transaction = tx;
                command.CommandText = """
                    SELECT t.first_commit_position, t.first_event_index, t.last_settled_commit_position,
                           t.row_version, t.summary_text, c.outcome, c.business_succeeded,
                           CASE WHEN c.outcome IN ('Pending','KnownNotStarted') THEN NULL
                                WHEN b.byte_length <= 65536 THEN b.body_text ELSE NULL END,
                           CASE WHEN c.outcome IN ('Pending','KnownNotStarted') THEN NULL ELSE b.byte_length END
                    FROM timeline_entry t JOIN tool_call c ON c.session_id=t.session_id AND c.run_id=t.run_id
                         AND c.invocation_id=t.invocation_id
                    LEFT JOIN content_blob b ON b.session_id=t.session_id AND b.content_id=t.primary_content_id
                    WHERE t.session_id=$sid AND t.display_entry_id=$id AND t.turn_id=$turn
                          AND t.run_id=$run AND t.invocation_id=$inv
                    """;
                command.Parameters.AddWithValue("$sid", SessionId);
                command.Parameters.AddWithValue("$id", item.Id);
                command.Parameters.AddWithValue("$turn", TurnId);
                command.Parameters.AddWithValue("$run", RunId);
                command.Parameters.AddWithValue("$inv", item.InvocationId!);
                using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    throw new InvalidOperationException("Committed tool display entry was not found.");
                var row = new SessionContentTimelineEntry(item.Id, new(reader.GetInt64(0), reader.GetInt32(1)),
                    reader.GetInt64(2), reader.GetInt64(3), TurnId, RunId, item.InvocationId, item.Kind,
                    reader.IsDBNull(4) ? string.Empty : reader.GetString(4), reader.IsDBNull(7) ? null : reader.GetString(7),
                    ToolOutcome: Enum.Parse<SessionContentToolOutcome>(reader.GetString(5)),
                    IsBodyOmittedDueToBudget: !reader.IsDBNull(8) && reader.GetInt64(8) > 65536)
                {
                    BusinessSucceeded = reader.IsDBNull(6) ? null : reader.GetBoolean(6),
                    CallId = item.CallId,
                    ToolName = item.ToolName
                };
                item = item with { ContentRow = row, Sequence = row.FirstPosition.CommitPosition };
            }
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
        ToolCallRecord? execution = null,
        string?         stdout = null,
        string?         stderr = null,
        string?         outputWarning = null)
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
                              summary : _redactor.Redact(preparation?.Summary ?? execution?.PreparationError ?? execution?.Summary ?? string.Empty),
                              targetPaths : preparation?.TargetPaths?.Select(_redactor.Redact).ToArray(),
                              executionPolicy : _redactor.RedactNullable(preparation?.ExecutionPolicy),
                              approval : _redactor.RedactNullable(pending.Outcome ?? execution?.Approval),
                              state : state,
                              preparationError : _redactor.RedactNullable(execution?.PreparationError),
                              notStartedReason : _redactor.RedactNullable(execution?.NotStartedReason ?? execution?.PreparationError),
                              succeeded : result?.Succeeded,
                              exitCode : result?.ExitCode,
                              timedOut : result?.TimedOut               ?? false,
                              outputTruncated : result?.OutputTruncated ?? false,
                              stdout : stdout ?? result?.Stdout,
                              stderr : stderr ?? result?.Stderr,
                              patchChanges : result?.PatchChanges,
                              outputIncomplete : outputIncomplete,
                              outputWarning : outputWarning) with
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
        string? preparationError = null, string? invocationId = null, string? notStartedReason = null,
        string? outputWarning = null) => new()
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
        OutputIncomplete = outputIncomplete,
        OutputWarning    = outputWarning
    };

    internal static async Task<ArtifactReadResult> ReadArtifactAsync(
        string path, int remainingBytes, CancellationToken cancellationToken)
    {
        var limit = Math.Min(MaxArtifactBytes, remainingBytes);
        if (limit <= 0) return new ArtifactReadResult(null, "aggregate 4 MiB artifact budget exceeded", 0);

        FileStream? stream = null;
        List<SafeFileHandle>? ancestorPins = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            (stream, ancestorPins) = OpenArtifactStream(path);
            using (stream)
            {
                using var buffer = new MemoryStream(Math.Min(limit, (int)Math.Min(stream.Length, limit)));
                var chunk = new byte[16 * 1024];
                while (buffer.Length <= limit)
                {
                    var requested = (int)Math.Min(chunk.Length, limit + 1L - buffer.Length);
                    if (requested <= 0) break;
                    var read = await stream.ReadAsync(chunk.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    buffer.Write(chunk, 0, read);
                }

                if (buffer.Length > limit)
                    return new ArtifactReadResult(null,
                                                  stream.Length > MaxArtifactBytes
                                                      ? "artifact exceeds 2 MiB limit"
                                                      : "aggregate 4 MiB artifact budget exceeded",
                                                  limit);

                return new ArtifactReadResult(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), null,
                                              (int)buffer.Length);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                         NotSupportedException)
        {
            return new ArtifactReadResult(null, ex is FileNotFoundException or DirectoryNotFoundException
                                              ? "artifact is missing"
                                              : "artifact could not be read", 0);
        }
        finally
        {
            if (ancestorPins is not null)
                foreach (var pin in ancestorPins) pin.Dispose();
        }
    }

    // Windows 逐级固定全部祖先目录（禁止删除共享并校验非重解析点），末级以 OPEN_REPARSE_POINT 打开后从同一句柄校验并读取。
    internal static (FileStream Stream, List<SafeFileHandle>? Pins) OpenArtifactStream(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            // 非 Windows 尚无等价的同句柄无跟踪安全打开保护，保守拒绝回读并由上层保留预览。
            // Non-Windows lacks equivalent handle-bound no-follow protection; conservatively reject readback and keep preview.
            throw new IOException("Handle-bound artifact readback is only verified on Windows.");
        }

        const uint fileListDirectory = 0x00000001;
        const uint genericRead = 0x80000000;
        const uint openReparsePoint = 0x00200000;
        const uint backupSemantics = 0x02000000;
        const uint overlapped = 0x40000000;

        var fullPath = Path.GetFullPath(path);
        var chain = new Stack<string>();
        for (var current = Path.GetDirectoryName(fullPath); !string.IsNullOrEmpty(current);
             current = Path.GetDirectoryName(current))
            chain.Push(current);

        var pins = new List<SafeFileHandle>(chain.Count);
        SafeFileHandle? leafHandle = null;
        try
        {
            while (chain.TryPop(out var directoryPath))
            {
                // FILE_LIST_DIRECTORY 参与内核共享访问冲突检查，配合排除 FILE_SHARE_DELETE 阻止祖先改名/替换。
                var dirHandle = CreateFileW(directoryPath, fileListDirectory, 3, nint.Zero, 3,
                                            backupSemantics | openReparsePoint, nint.Zero);
                if (dirHandle.IsInvalid)
                {
                    var error = Marshal.GetLastPInvokeError();
                    dirHandle.Dispose();
                    throw CreateArtifactOpenException(error, directoryPath);
                }

                pins.Add(dirHandle);
                VerifyArtifactHandle(dirHandle, isDirectory : true, directoryPath);
            }

            leafHandle = CreateFileW(fullPath, genericRead, 1, nint.Zero, 3, overlapped | openReparsePoint, nint.Zero);
            if (leafHandle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                leafHandle.Dispose();
                leafHandle = null;
                throw CreateArtifactOpenException(error, fullPath);
            }

            VerifyArtifactHandle(leafHandle, isDirectory : false, fullPath);
            var stream = new FileStream(leafHandle, FileAccess.Read, 16 * 1024, isAsync : true);
            leafHandle = null;
            return (stream, pins);
        }
        catch
        {
            leafHandle?.Dispose();
            foreach (var pin in pins) pin.Dispose();
            throw;
        }
    }

    private static void VerifyArtifactHandle(SafeFileHandle handle, bool isDirectory, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException($"Cannot inspect artifact handle for '{path}'.");
        var attributes = (FileAttributes)info.Attributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            attributes.HasFlag(FileAttributes.Directory) != isDirectory)
            throw new IOException($"Artifact handle failed file-type or reparse-point verification: '{path}'.");
    }

    private static Exception CreateArtifactOpenException(int error, string path) => error switch
    {
        2 => new FileNotFoundException("Artifact file was not found.", path),
        3 => new DirectoryNotFoundException($"Artifact directory was not found: '{path}'."),
        5 => new UnauthorizedAccessException($"Access to artifact was denied: '{path}'."),
        _ => new IOException($"Cannot open artifact '{path}' (Win32 error {error}).")
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct ArtifactFileInformation
    {
        internal uint Attributes;
        internal uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        internal uint Volume, SizeHigh, SizeLow, Links, High, Low;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16,
                   SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(
        string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return : MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out ArtifactFileInformation info);

    internal sealed record ArtifactReadResult(string? Text, string? Warning, int BytesRead);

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
