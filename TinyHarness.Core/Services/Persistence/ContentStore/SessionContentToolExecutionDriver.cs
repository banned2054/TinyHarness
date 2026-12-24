using Microsoft.Data.Sqlite;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>事务外模拟工具执行的返回结果（区分明确成功/失败与不完整/未知结果）。</para>
///     <para>Outcome of an out-of-transaction tool execution distinguishing confirmed success/failure from unknown/incomplete results.</para>
/// </summary>
internal sealed record SessionContentToolExecutionResult(
    bool                                          IsUnknownOutcome,
    bool?                                         Succeeded,
    string?                                       ProtocolResultText,
    string?                                       UiResultText,
    string?                                       StdoutText          = null,
    string?                                       StderrText          = null,
    int?                                          ExitCode            = null,
    bool                                          TimedOut            = false,
    bool                                          OutputTruncated     = false,
    bool                                          ExecutionIncomplete = false,
    bool                                          OutputIncomplete    = false,
    string?                                       OutputWarning       = null,
    string?                                       UnknownReason       = null,
    IReadOnlyList<SessionContentPatchFileInput>?  PatchFiles          = null,
    SessionContentMcpImageObservationFact?        McpObservation      = null);

/// <summary>
///     <para>单次受控工具派发编排结果。</para>
///     <para>Result of a single orchestrated tool execution cycle.</para>
/// </summary>
internal sealed record SessionContentToolDispatchOutcome(
    bool                           Dispatched,
    bool                           ShouldStopSubsequentCalls,
    SessionContentToolOutcome      FinalOutcome,
    SessionContentCommitReceipt?   TxAReceipt,
    SessionContentCommitReceipt?   TxBReceipt,
    Exception?                     PersistenceError = null);

/// <summary>
///     <para>多工具轮次中单次副作用调用的编排规格。</para>
///     <para>Specification of a single side-effecting tool call within a multi-tool round.</para>
/// </summary>
internal sealed record SessionContentRoundCallSpec(
    string                                                           TurnId,
    string                                                           RunId,
    string                                                           InvocationId,
    string                                                           CallId,
    string                                                           ToolName,
    string?                                                          Capability,
    int                                                              CompleteProtocolBoundary,
    string                                                           PendingInspectionReason,
    string                                                           TxACommitId,
    string                                                           TxAEventId,
    string                                                           TxBCommitId,
    string                                                           TxBEventId,
    long                                                             UtcMs,
    Func<CancellationToken, Task<SessionContentToolExecutionResult>> ExecuteToolOutOfTransaction,
    SessionContentMcpImageObservationFact?                           McpIntent                = null,
    string?                                                          McpIntentEventId         = null,
    string?                                                          McpTerminalEventId       = null,
    Action<SqliteConnection, SqliteTransaction>?                     TxABeforeCommitFault     = null,
    Action?                                                          TxAAfterCommitUncertain  = null,
    Action<SqliteConnection, SqliteTransaction>?                     TxBBeforeCommitFault     = null,
    Action?                                                          TxBAfterCommitUncertain  = null,
    Func<bool>?                                                      CancelAfterTxABeforeDispatch = null);

/// <summary>
///     <para>
///         事务 A → 事务外工具执行 → 事务 B（独立取消语义）编排器：
///         副作用或未知能力调用在事务 A 未获可靠确认前严禁派发；事务外执行期间绝不持有 SQLite 事务；
///         工具返回结果后事务 B 使用 <see cref="CancellationToken.None" /> 提交；
///         出现 <c>UnknownResult</c> 或事务 B 失败时立即通知停止同轮后续派发，绝不自动重放已执行工具。
///     </para>
///     <para>
///         Orchestrator enforcing Transaction A → out-of-transaction execution → Transaction B (cancellation-independent):
///         never dispatches side-effect calls before TxA commits, holds no SQLite transaction during tool execution,
///         commits TxB with <see cref="CancellationToken.None" />, and stops subsequent dispatches on UnknownResult or
///         TxB failure without replaying the tool.
///     </para>
/// </summary>
internal static class SessionContentToolExecutionDriver
{
    /// <summary>
    ///     <para>执行单次副作用工具调用的完整事务 A → 事务外执行 → 事务 B 生命周期。</para>
    ///     <para>Executes one side-effecting tool call through TxA → out-of-transaction execution → TxB.</para>
    /// </summary>
    internal static async Task<SessionContentToolDispatchOutcome> ExecuteSideEffectCallAsync(
        SessionContentIncrementalStore                                       store,
        string                                                               sessionId,
        string                                                               turnId,
        string                                                               runId,
        string                                                               invocationId,
        string                                                               callId,
        string                                                               toolName,
        string?                                                              capability,
        int                                                                  completeProtocolBoundary,
        string                                                               pendingInspectionReason,
        string                                                               txACommitId,
        string                                                               txAEventId,
        string                                                               txBCommitId,
        string                                                               txBEventId,
        long                                                                 utcMs,
        Func<CancellationToken, Task<SessionContentToolExecutionResult>>     executeToolOutOfTransaction,
        CancellationToken                                                    runCancellationToken,
        SessionContentMcpImageObservationFact?                               mcpIntent = null,
        string?                                                              mcpIntentEventId = null,
        string?                                                              mcpTerminalEventId = null,
        Action<SqliteConnection, SqliteTransaction>?                         txABeforeCommitFault = null,
        Action?                                                              txAAfterCommitUncertain = null,
        Action<SqliteConnection, SqliteTransaction>?                         txBBeforeCommitFault = null,
        Action?                                                              txBAfterCommitUncertain = null,
        Func<bool>?                                                          cancelAfterTxABeforeDispatch = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(executeToolOutOfTransaction);

        // 1. 事务 A（派发前门禁）：失败、门禁阻断或响应丢失时严禁派发外部工具。
        SessionContentCommitReceipt txAReceipt;
        var cancelledAfterTxACommit = false;
        try
        {
            txAReceipt = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sessionId,
                    txACommitId,
                    ExpectedParentPosition : null,
                    utcMs,
                    [
                        new CommitExecutionIntentFact(
                            turnId, runId, invocationId, callId, toolName, capability,
                            completeProtocolBoundary, pendingInspectionReason, txAEventId,
                            mcpIntent, mcpIntentEventId)
                    ]),
                runCancellationToken,
                txABeforeCommitFault,
                txAAfterCommitUncertain).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // TxA 已确定完成本次新提交但随后观察到取消（CancelledAfterCommit 且未毒化）：
            // 按 F6 确认本次新提交收据后进入派发前取消路径，以独立 TxB 收敛为 KnownNotStarted；
            // 不误处理幂等重放或不确定提交。
            if (!store.IsWritePoisoned &&
                ex is SessionContentStoreException
                {
                    Category         : SessionContentErrorCategory.CancelledAfterCommit,
                    CommittedReceipt : { WasIdempotentReplay: false } committedTxAReceipt
                })
            {
                txAReceipt              = committedTxAReceipt;
                cancelledAfterTxACommit = true;
            }
            else
            {
                // 区分 TxA 提交前确定性拒绝（未落意图 -> Pending）与提交边界结果未知（UncertainCommitOutcome -> UnknownResult）。
                var isUncertain = store.IsWritePoisoned ||
                                  (ex is SessionContentStoreException typed &&
                                   typed.Category is SessionContentErrorCategory.UncertainCommitOutcome or
                                       SessionContentErrorCategory.CancelledDuringExecution or
                                       SessionContentErrorCategory.CancelledAfterCommit);
                return new SessionContentToolDispatchOutcome(
                    Dispatched : false,
                    ShouldStopSubsequentCalls : true,
                    FinalOutcome : isUncertain ? SessionContentToolOutcome.UnknownResult : SessionContentToolOutcome.Pending,
                    TxAReceipt : null,
                    TxBReceipt : null,
                    PersistenceError : ex);
            }
        }

        // 幂等重放命中已有 TxA 时绝不重复派发外部工具；按磁盘实际终态返回。
        if (txAReceipt.WasIdempotentReplay)
        {
            var actualOutcome = await store.ReadToolCallOutcomeAsync(sessionId, runId, invocationId, CancellationToken.None)
                                           .ConfigureAwait(false);
            return new SessionContentToolDispatchOutcome(
                Dispatched : false,
                ShouldStopSubsequentCalls : true,
                FinalOutcome : actualOutcome ?? SessionContentToolOutcome.UnknownResult,
                TxAReceipt : txAReceipt,
                TxBReceipt : null);
        }

        // 2. 派发前取消复核（F6：意图已提交但确定未派发 -> 事务 B 结算为 KnownNotStarted）。
        if (cancelledAfterTxACommit ||
            runCancellationToken.IsCancellationRequested ||
            (cancelAfterTxABeforeDispatch?.Invoke() ?? false))
        {
            var mcpNotDispatched = mcpIntent is null
                ? null
                : mcpIntent with { State = "NotDispatched" };
            try
            {
                var notStartedReceipt = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        sessionId,
                        txBCommitId,
                        ExpectedParentPosition : txAReceipt.CommitPosition,
                        utcMs + 1,
                        [
                            new SettleToolKnownNotStartedFact(
                                turnId, runId, invocationId,
                                NotStartedReason : "Cancelled after intent commit before dispatch.",
                                ProtocolExplanationText : "Tool call was cancelled before execution started.",
                                txBEventId,
                                mcpNotDispatched,
                                mcpTerminalEventId)
                        ]),
                    CancellationToken.None,
                    txBBeforeCommitFault,
                    txBAfterCommitUncertain).ConfigureAwait(false);

                return new SessionContentToolDispatchOutcome(
                    Dispatched : false,
                    ShouldStopSubsequentCalls : true,
                    FinalOutcome : SessionContentToolOutcome.KnownNotStarted,
                    TxAReceipt : txAReceipt,
                    TxBReceipt : notStartedReceipt);
            }
            catch (Exception ex)
            {
                return new SessionContentToolDispatchOutcome(
                    Dispatched : false,
                    ShouldStopSubsequentCalls : true,
                    FinalOutcome : SessionContentToolOutcome.UnknownResult,
                    TxAReceipt : txAReceipt,
                    TxBReceipt : null,
                    PersistenceError : ex);
            }
        }

        // 3. 事务外执行外部工具（此时不持有任何 SQLite 事务）。
        SessionContentToolExecutionResult execResult;
        try
        {
            execResult = await executeToolOutOfTransaction(runCancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 工具执行中中断/异常 -> 事务 B（使用 CancellationToken.None）保守落盘为 UnknownResult。
            // TxA 已写入该调用的 Unknown image-observation，这里不再重复提交相同的 Unknown 观察事件，
            // 保留原 Unknown 观察阻断并让 T11 可靠结算。
            execResult = new SessionContentToolExecutionResult(
                IsUnknownOutcome : true,
                Succeeded : null,
                ProtocolResultText : null,
                UiResultText : null,
                ExecutionIncomplete : true,
                UnknownReason : $"Tool execution interrupted: {ex.Message}",
                McpObservation : null);
        }

        // 4. 事务 B（独立于 runCancellationToken，使用 CancellationToken.None 提交）。
        // 明确结果要求 Succeeded 为 true/false；Succeeded 为 null 时禁止补成明确失败，按 UnknownResult 处理。
        var hasUnknownPatch = execResult.PatchFiles?.Any(p => p.State == SessionContentPatchFileState.Unknown) ?? false;
        var isUnknown = execResult.IsUnknownOutcome || execResult.ExecutionIncomplete || execResult.OutputIncomplete ||
                        hasUnknownPatch || execResult.Succeeded is null;

        // UnknownResult 严禁记录业务成功：将 true 规范为 null，保留明确业务失败（false）与未知（null）。
        bool? unknownBusinessSucceeded = execResult.Succeeded == true ? null : execResult.Succeeded;

        var txBMcpObs = execResult.McpObservation;
        // 仅当工具直接返回与 TxA 意图完全同身份（ObservationId/Key 一致）的 Unknown 观察时，
        // 保留原 TxA Unknown 观察阻断而不重复插入；严禁吞掉串号或不同身份的观察。
        if (isUnknown &&
            mcpIntent is not null &&
            txBMcpObs is not null &&
            string.Equals(txBMcpObs.State, "Unknown", StringComparison.Ordinal) &&
            string.Equals(txBMcpObs.ObservationId, mcpIntent.ObservationId, StringComparison.Ordinal) &&
            string.Equals(txBMcpObs.Key, mcpIntent.Key, StringComparison.Ordinal))
        {
            txBMcpObs = null;
        }
        var txBMcpEventId = txBMcpObs is null ? null : mcpTerminalEventId;

        SessionContentFact txBFact = isUnknown
            ? new SettleToolUnknownResultFact(
                turnId, runId, invocationId,
                unknownBusinessSucceeded,
                execResult.ExecutionIncomplete,
                execResult.OutputIncomplete,
                execResult.OutputWarning,
                execResult.UnknownReason ?? "Tool execution outcome is unknown or incomplete.",
                execResult.ProtocolResultText,
                execResult.UiResultText,
                execResult.StdoutText,
                execResult.StderrText,
                execResult.PatchFiles,
                txBEventId,
                txBMcpObs,
                txBMcpEventId)
            : new SettleToolConfirmedResultFact(
                turnId, runId, invocationId,
                execResult.Succeeded!.Value,
                execResult.ProtocolResultText,
                execResult.UiResultText,
                execResult.StdoutText,
                execResult.StderrText,
                execResult.ExitCode,
                execResult.TimedOut,
                execResult.OutputTruncated,
                execResult.PatchFiles,
                txBEventId,
                txBMcpObs,
                txBMcpEventId);

        try
        {
            var txBReceipt = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sessionId,
                    txBCommitId,
                    ExpectedParentPosition : txAReceipt.CommitPosition,
                    utcMs + 1,
                    [txBFact]),
                CancellationToken.None,
                txBBeforeCommitFault,
                txBAfterCommitUncertain).ConfigureAwait(false);

            return new SessionContentToolDispatchOutcome(
                Dispatched : true,
                ShouldStopSubsequentCalls : isUnknown,
                FinalOutcome : isUnknown ? SessionContentToolOutcome.UnknownResult : SessionContentToolOutcome.ConfirmedResult,
                TxAReceipt : txAReceipt,
                TxBReceipt : txBReceipt);
        }
        catch (Exception ex)
        {
            return new SessionContentToolDispatchOutcome(
                Dispatched : true,
                ShouldStopSubsequentCalls : true,
                FinalOutcome : SessionContentToolOutcome.UnknownResult,
                TxAReceipt : txAReceipt,
                TxBReceipt : null,
                PersistenceError : ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         顺序编排同一轮次的多工具副作用调用：任一调用产生 <c>UnknownResult</c>、持久化失败或取消时，
    ///         立即停止后续调用的外部派发；若写入器未毒化，将剩余未派发调用收敛为 <c>KnownNotStarted</c>。
    ///     </para>
    ///     <para>
    ///         Sequentially orchestrates multiple side-effecting tool calls in one round: stops dispatching
    ///         subsequent calls immediately on UnknownResult, persistence failure, or cancellation, and settles
    ///         remaining undispatched calls as <c>KnownNotStarted</c> when the writer is not poisoned.
    ///     </para>
    /// </summary>
    internal static async Task<IReadOnlyList<SessionContentToolDispatchOutcome>> ExecuteMultiToolRoundAsync(
        SessionContentIncrementalStore             store,
        string                                     sessionId,
        IReadOnlyList<SessionContentRoundCallSpec> calls,
        CancellationToken                          runCancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(calls);

        var outcomes = new List<SessionContentToolDispatchOutcome>(calls.Count);
        var stopped  = false;
        var stoppedByReplay = false;
        string? stopReason = null;

        foreach (var call in calls)
        {
            if (stopped)
            {
                if (!store.IsWritePoisoned && !stoppedByReplay)
                {
                    var mcpNotDispatched = call.McpIntent is null
                        ? null
                        : call.McpIntent with { State = "NotDispatched" };
                    var receipt = await store.CommitBatchAsync(
                        new SessionContentBatchRequest(
                            sessionId,
                            $"{call.TxBCommitId}-skipped",
                            ExpectedParentPosition : null,
                            call.UtcMs + 1,
                            [
                                new SettleToolKnownNotStartedFact(
                                    call.TurnId, call.RunId, call.InvocationId,
                                    NotStartedReason : stopReason ?? "Stopped after earlier tool failure in the same round.",
                                    ProtocolExplanationText : "Tool call was not started because an earlier call in the same round stopped execution.",
                                    $"{call.TxBEventId}-skipped",
                                    mcpNotDispatched,
                                    call.McpTerminalEventId)
                            ]),
                        CancellationToken.None).ConfigureAwait(false);

                    outcomes.Add(new SessionContentToolDispatchOutcome(
                        Dispatched : false,
                        ShouldStopSubsequentCalls : true,
                        FinalOutcome : SessionContentToolOutcome.KnownNotStarted,
                        TxAReceipt : null,
                        TxBReceipt : receipt));
                }
                else
                {
                    outcomes.Add(new SessionContentToolDispatchOutcome(
                        Dispatched : false,
                        ShouldStopSubsequentCalls : true,
                        FinalOutcome : SessionContentToolOutcome.Pending,
                        TxAReceipt : null,
                        TxBReceipt : null));
                }

                continue;
            }

            var outcome = await ExecuteSideEffectCallAsync(
                store, sessionId,
                call.TurnId, call.RunId, call.InvocationId, call.CallId, call.ToolName, call.Capability,
                call.CompleteProtocolBoundary, call.PendingInspectionReason,
                call.TxACommitId, call.TxAEventId, call.TxBCommitId, call.TxBEventId,
                call.UtcMs, call.ExecuteToolOutOfTransaction, runCancellationToken,
                call.McpIntent, call.McpIntentEventId, call.McpTerminalEventId,
                call.TxABeforeCommitFault, call.TxAAfterCommitUncertain,
                call.TxBBeforeCommitFault, call.TxBAfterCommitUncertain,
                call.CancelAfterTxABeforeDispatch).ConfigureAwait(false);

            outcomes.Add(outcome);
            if (outcome.ShouldStopSubsequentCalls)
            {
                stopped         = true;
                stoppedByReplay = outcome.TxAReceipt?.WasIdempotentReplay == true;
                stopReason      = $"Stopped after invocation '{call.InvocationId}' ended with {outcome.FinalOutcome}.";
            }
        }

        return outcomes;
    }
}
