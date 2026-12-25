using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.Agent;

public sealed partial class AgentLoop
{
    private readonly SessionRunControl? _control;

    internal RunBudget? SharedRunBudget { get; init; }

    /// <summary>
    ///     <para>在运行补充受理边界内执行同步提交；补充已经入队时延后本次派发。</para>
    ///     <para>Commits synchronously at the amendment acceptance boundary, deferring dispatch if an amendment is queued.</para>
    /// </summary>
    private Task CommitBeforeAmendmentAsync(Action commit, CancellationToken cancellationToken) =>
        CommitBeforeAmendmentAsync(commit, cancellationToken, null);

    private async Task CommitBeforeAmendmentAsync(
        Action commit, CancellationToken cancellationToken, Func<CancellationToken, Task>? validateTarget)
    {
        if (_control is null)
        {
            if (validateTarget is not null) await validateTarget(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            commit();
            return;
        }

        try
        {
            if (!await _control.TryCommitBeforeAmendmentAsync(commit, cancellationToken, validateTarget).ConfigureAwait(false))
                throw FinalDispatchBlockedException.ForAmendment();
        }
        catch (RunJournalUnavailableException ex)
        {
            throw new FinalDispatchBlockedException(ex.Message, innerException: ex);
        }
    }

    private async Task WaitForControlAsync(CancellationToken cancellationToken)
    {
        if (_control is null) return;
        await PublishControlHistoryAsync(cancellationToken).ConfigureAwait(false);
        await _control.WaitAsync(state => PublishEventAsync(HostEventKind.RunControlChanged, state, cancellationToken),
                                 cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishControlHistoryAsync(CancellationToken cancellationToken)
    {
        if (_control is null) return;
        foreach (var item in _control.DrainHistory())
            await PublishEventAsync(HostEventKind.HistoryItemCompleted, item, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ApplyAmendmentsAsync(CancellationToken cancellationToken)
    {
        if (_control is null) return false;
        var pending = await _control.DrainAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Any(amendment => amendment.ImageInput is not null) && ImageProjection is { } images)
            ValidateInitialImageBeforeAmendments(_control, images);

        foreach (var amendment in pending)
        {
            await _control.ApplyAsync(amendment, cancellationToken).ConfigureAwait(false);
            await PublishEventAsync(HostEventKind.RunControlChanged, "amendment-applied", cancellationToken)
               .ConfigureAwait(false);
            if (amendment.ImageInput is { } imageInput)
                await RegisterImageAsync(imageInput, cancellationToken).ConfigureAwait(false);
        }

        return pending.Count > 0;
    }

    private void ValidateInitialImageBeforeAmendments(SessionRunControl control, UserImageRequestProjection images)
    {
        var initial = _context.Messages.FirstOrDefault(message =>
            message.ImageInput is { AmendmentId: null } fact && fact.TurnId == control.Run.TurnId);
        if (initial?.ImageInput is not { } input || _dispatchedImageInputs.Contains(input.Input.Id)) return;

        try
        {
            _context.ValidateCanonicalInitialImageAdmission(initial, images, control.ModelTools, BuildPermissionNotice());
        }
        catch (InvalidDataException)
        {
            MarkUndispatchedImageBudgetRejection([initial]);
            throw;
        }
    }

    private void RefreshImageAdmissionFloor()
    {
        if (_control is not null && ImageProjection is { } images)
            _control.SetImageAdmissionFloor(_context.MinimumEncodedImageBytes(images, _context.Messages[0].Content));
    }

    private async Task DeferForAmendmentAsync(
        IReadOnlyList<RoundCall> calls, Dictionary<string, ToolCallRecord> records, CancellationToken cancellationToken,
        int roundAssistantIndex, HashSet<string> recorded, Dictionary<string, string> refusals)
    {
        await SettleDeferredCallsAsync(calls, records,
                                       "Not started because a user amendment invalidated this plan; replan and request approval again.",
                                       roundAssistantIndex, recorded, refusals, cancellationToken,
                                       swallowPersistenceErrors : false).ConfigureAwait(false);
        await ApplyAmendmentsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         统一收尾本轮未执行的工具调用：先同步补齐上下文配对与已知未启动状态，再逐项持久化，
    ///         保留已拒绝调用的原始原因并跳过已落盘的拒绝记录。
    ///     </para>
    ///     <para>
    ///         Settles unexecuted tool calls for the current round uniformly: synchronously pairs missing context
    ///         messages and sets known-not-started state before persisting each record, preserving original denial
    ///         reasons and skipping invocations already persisted by permission recording.
    ///     </para>
    /// </summary>
    private async Task<string?> SettleDeferredCallsAsync(
        IReadOnlyList<RoundCall> calls, Dictionary<string, ToolCallRecord> records, string deferredReason,
        int roundAssistantIndex, HashSet<string> recorded, Dictionary<string, string> refusals,
        CancellationToken persistenceToken, bool swallowPersistenceErrors)
    {
        var deferUntilConfirmed = _recorder is SessionContentRunRecorder;
        var pendingPersistence  = new List<(RoundCall Item, ToolCallRecord Record, string Reason)>(calls.Count);
        foreach (var item in calls)
        {
            var record  = records[item.Call.Id];
            var refused = refusals.TryGetValue(item.Call.Id, out var refusalReason) ? refusalReason : null;
            var reason  = refused ?? deferredReason;

            if (!deferUntilConfirmed)
            {
                if (!HasRoundToolResultInContext(item.Call.Id, roundAssistantIndex))
                    _context.Append(ChatMessage.Tool(item.Call.FunctionName, item.Call.Id, reason));

                if (recorded.Contains(item.Call.Id)) continue;

                record.State              =   ToolCallExecutionState.KnownNotStarted;
                record.NotStartedReason ??= reason;
                if (_recorder is not null) pendingPersistence.Add((item, record, reason));
                continue;
            }

            if (recorded.Contains(item.Call.Id))
            {
                if (!HasRoundToolResultInContext(item.Call.Id, roundAssistantIndex))
                    _context.Append(ChatMessage.Tool(item.Call.FunctionName, item.Call.Id, reason));
                continue;
            }

            pendingPersistence.Add((item, record, reason));
        }

        string? persistenceWarning = null;
        foreach (var (item, record, reason) in pendingPersistence)
        {
            var snapshot = record.Snapshot();
            if (deferUntilConfirmed)
            {
                snapshot.State              =   ToolCallExecutionState.KnownNotStarted;
                snapshot.NotStartedReason ??= reason;
            }

            if (!swallowPersistenceErrors)
            {
                await _recorder!.RecordNotStartedAsync(snapshot, persistenceToken).ConfigureAwait(false);
                if (deferUntilConfirmed)
                {
                    record.State              =   ToolCallExecutionState.KnownNotStarted;
                    record.NotStartedReason ??= reason;
                    if (!HasRoundToolResultInContext(item.Call.Id, roundAssistantIndex))
                        _context.Append(ChatMessage.Tool(item.Call.FunctionName, item.Call.Id, reason));
                }

                NotifyConfirmedToolDelta(record);
                recorded.Add(record.CallId);
                continue;
            }

            try
            {
                await _recorder!.RecordNotStartedAsync(snapshot, persistenceToken).ConfigureAwait(false);
                if (deferUntilConfirmed)
                {
                    record.State              =   ToolCallExecutionState.KnownNotStarted;
                    record.NotStartedReason ??= reason;
                    if (!HasRoundToolResultInContext(item.Call.Id, roundAssistantIndex))
                        _context.Append(ChatMessage.Tool(item.Call.FunctionName, item.Call.Id, reason));
                }

                NotifyConfirmedToolDelta(record);
                recorded.Add(record.CallId);
            }
            catch (Exception ex)
            {
                persistenceWarning ??= ex.Message;
            }
        }

        return persistenceWarning;
    }

    private bool HasRoundToolResultInContext(string callId, int roundAssistantIndex)
    {
        for (var index = roundAssistantIndex + 1; index < _context.Messages.Count; index++)
        {
            var message = _context.Messages[index];
            if (message.Role == ChatRole.Tool && string.Equals(message.ToolCallId, callId, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
