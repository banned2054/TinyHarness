using Microsoft.Data.Sqlite;
using System.Globalization;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal sealed partial class SessionContentIncrementalStore
{
    private static void ApplyDeclareToolCall(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, DeclareToolCallFact f, ref SessionRowState sessionState)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState);

        var owner = SessionContentBlobStore.FormatToolInvocationOwner(f.RunId, f.InvocationId);
        var argsRef = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.ToolArguments, owner, f.ArgumentsJson, writtenUtcMs);

        using (var tcCmd = connection.CreateCommand())
        {
            tcCmd.Transaction = tx;
            tcCmd.CommandText = """
                INSERT INTO tool_call (
                    session_id, turn_id, run_id, invocation_id, call_id, declaration_ordinal, round_index,
                    tool_name, capability, side_effects, display_entry_id, arguments_content_id,
                    lifecycle, outcome, business_succeeded, authorization_status,
                    last_outcome_commit_position, row_version
                ) VALUES (
                    $sid, $tid, $rid, $iid, $cid, $ord, $rnd,
                    $tname, NULL, 0, $did, $argCid,
                    'Declared', 'Pending', NULL, 'None',
                    $pos, 1
                );
                """;
            tcCmd.Parameters.AddWithValue("$sid", sessionId);
            tcCmd.Parameters.AddWithValue("$tid", f.TurnId);
            tcCmd.Parameters.AddWithValue("$rid", f.RunId);
            tcCmd.Parameters.AddWithValue("$iid", f.InvocationId);
            tcCmd.Parameters.AddWithValue("$cid", f.CallId);
            tcCmd.Parameters.AddWithValue("$ord", f.DeclarationOrdinal);
            tcCmd.Parameters.AddWithValue("$rnd", f.RoundIndex);
            tcCmd.Parameters.AddWithValue("$tname", f.ToolName);
            tcCmd.Parameters.AddWithValue("$did", f.DisplayEntryId);
            tcCmd.Parameters.AddWithValue("$argCid", (object?)argsRef?.ContentId ?? DBNull.Value);
            tcCmd.Parameters.AddWithValue("$pos", pos);
            tcCmd.ExecuteNonQuery();
        }

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "tool_call_event");
        InsertToolCallEvent(connection, tx, sessionId, pos, evIdx, f.EventId, f.RunId, f.InvocationId,
                            "Declared", "Pending", BuildSimpleJson("callId", f.CallId, "toolName", f.ToolName));

        using (var tlCmd = connection.CreateCommand())
        {
            tlCmd.Transaction = tx;
            tlCmd.CommandText = """
                INSERT INTO timeline_entry (
                    session_id, display_entry_id, first_commit_position, first_event_index,
                    last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind, primary_content_id
                ) VALUES ($sid, $did, $pos, $eidx, $pos, 1, $tid, $rid, $iid, 'tool', $argCid);
                """;
            tlCmd.Parameters.AddWithValue("$sid", sessionId);
            tlCmd.Parameters.AddWithValue("$did", f.DisplayEntryId);
            tlCmd.Parameters.AddWithValue("$pos", pos);
            tlCmd.Parameters.AddWithValue("$eidx", evIdx);
            tlCmd.Parameters.AddWithValue("$tid", f.TurnId);
            tlCmd.Parameters.AddWithValue("$rid", f.RunId);
            tlCmd.Parameters.AddWithValue("$iid", f.InvocationId);
            tlCmd.Parameters.AddWithValue("$argCid", (object?)argsRef?.ContentId ?? DBNull.Value);
            tlCmd.ExecuteNonQuery();
        }
    }

    private static void ApplyPrepareToolCall(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        PrepareToolCallFact f, ref SessionRowState sessionState)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState);
        var tc = ReadToolCallRow(connection, tx, sessionId, f.RunId, f.InvocationId);
        VerifyToolOwnership(tc, f.TurnId, f.CallId, f.ToolName);

        if (tc.Lifecycle != SessionContentToolLifecycle.Declared || tc.Outcome != SessionContentToolOutcome.Pending)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T2 illegal transition: invocation '{f.InvocationId}' is ({tc.Lifecycle}, {tc.Outcome}), expected (Declared, Pending).");

        if (string.IsNullOrWhiteSpace(f.Capability))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Capability cannot be empty in ToolPrepared.");

        if (f.RequiresMcpImageObservationIntent &&
            !string.Equals(f.Capability, "mcp.call", StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"RequiresMcpImageObservationIntent is only permitted for capability 'mcp.call' (got '{f.Capability}').");

        // 副作用严格依据 ToolCapabilities.IsReadOnly（未知能力按非只读处理）。
        var sideEffects = !ToolCapabilities.IsReadOnly(f.Capability);
        var nextVersion = tc.RowVersion + 1;

        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE tool_call
                SET capability = $cap, side_effects = $se, lifecycle = 'Prepared',
                    requires_mcp_image_observation_intent = $reqMcp,
                    last_outcome_commit_position = $pos, row_version = $ver
                WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
                """;
            upd.Parameters.AddWithValue("$cap", f.Capability);
            upd.Parameters.AddWithValue("$se", sideEffects ? 1 : 0);
            upd.Parameters.AddWithValue("$reqMcp", f.RequiresMcpImageObservationIntent ? 1 : 0);
            upd.Parameters.AddWithValue("$pos", pos);
            upd.Parameters.AddWithValue("$ver", nextVersion);
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.Parameters.AddWithValue("$rid", f.RunId);
            upd.Parameters.AddWithValue("$iid", f.InvocationId);
            upd.ExecuteNonQuery();
        }

        UpdateTimelineEntry(connection, tx, sessionId, tc.DisplayEntryId, pos, nextVersion, f.Summary, primaryContentId : null);

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "tool_call_event");
        InsertToolCallEvent(connection, tx, sessionId, pos, evIdx, f.EventId, f.RunId, f.InvocationId,
                            "Prepared", "Pending", BuildSimpleJson("capability", f.Capability, "sideEffects", sideEffects ? "true" : "false"));
    }

    private static void ApplyFailToolPreparation(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, FailToolPreparationFact f, ref SessionRowState sessionState)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState);
        var tc = ReadToolCallRow(connection, tx, sessionId, f.RunId, f.InvocationId);
        VerifyToolTurn(tc, f.TurnId);

        if (tc.Lifecycle != SessionContentToolLifecycle.Declared || tc.Outcome != SessionContentToolOutcome.Pending)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T3 illegal transition: invocation '{f.InvocationId}' is ({tc.Lifecycle}, {tc.Outcome}), expected (Declared, Pending).");

        if (string.IsNullOrWhiteSpace(f.PreparationError))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "PreparationError cannot be empty.");

        var owner    = SessionContentBlobStore.FormatToolInvocationOwner(f.RunId, f.InvocationId);
        var protoRef = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.ToolProtocolResult, owner, f.ProtocolExplanationText, writtenUtcMs);
        var nextVersion = tc.RowVersion + 1;

        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE tool_call
                SET lifecycle = 'Settled', outcome = 'KnownNotStarted', business_succeeded = NULL,
                    preparation_error = $err, not_started_reason = $err,
                    protocol_result_content_id = $protoCid, ui_result_content_id = NULL,
                    last_outcome_commit_position = $pos, row_version = $ver
                WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
                """;
            upd.Parameters.AddWithValue("$err", f.PreparationError);
            upd.Parameters.AddWithValue("$protoCid", (object?)protoRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$pos", pos);
            upd.Parameters.AddWithValue("$ver", nextVersion);
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.Parameters.AddWithValue("$rid", f.RunId);
            upd.Parameters.AddWithValue("$iid", f.InvocationId);
            upd.ExecuteNonQuery();
        }

        UpdateTimelineEntry(connection, tx, sessionId, tc.DisplayEntryId, pos, nextVersion, f.PreparationError, primaryContentId : null);

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "tool_call_event");
        InsertToolCallEvent(connection, tx, sessionId, pos, evIdx, f.EventId, f.RunId, f.InvocationId,
                            "KnownNotStarted", "KnownNotStarted", BuildSimpleJson("preparationError", f.PreparationError));
    }

    private static void ApplyAuthorizeToolCall(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, AuthorizeToolCallFact f, ref SessionRowState sessionState)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState);
        var tc = ReadToolCallRow(connection, tx, sessionId, f.RunId, f.InvocationId);
        VerifyToolTurn(tc, f.TurnId);

        if (tc.Lifecycle != SessionContentToolLifecycle.Prepared || tc.Outcome != SessionContentToolOutcome.Pending)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T4/T5 illegal transition: invocation '{f.InvocationId}' is ({tc.Lifecycle}, {tc.Outcome}), expected (Prepared, Pending).");

        if (f.Status == SessionContentAuthorizationStatus.None)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Structured authorization status cannot be None.");

        if (string.IsNullOrWhiteSpace(f.Outcome))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Authorization Outcome cannot be empty.");

        if (tc.SideEffects && f.Status == SessionContentAuthorizationStatus.NotRequired)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Side-effect or unknown-capability invocation '{f.InvocationId}' requires structured allow/deny authorization, not NotRequired.");

        var nextVersion = tc.RowVersion + 1;
        if (f.Status == SessionContentAuthorizationStatus.ExplicitlyDenied)
        {
            if (string.IsNullOrWhiteSpace(f.DeniedReason))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       "DeniedReason is required when authorization is ExplicitlyDenied.");

            var owner    = SessionContentBlobStore.FormatToolInvocationOwner(f.RunId, f.InvocationId);
            var protoRef = SessionContentBlobStore.PutOrShare(
                connection, tx, sessionId, SessionContentSourceScope.ToolProtocolResult, owner, f.ProtocolExplanationText, writtenUtcMs);

            using (var upd = connection.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE tool_call
                    SET lifecycle = 'Settled', outcome = 'KnownNotStarted', business_succeeded = NULL,
                        authorization_status = 'ExplicitlyDenied', approval_outcome = $out,
                        not_started_reason = $reason, protocol_result_content_id = $protoCid, ui_result_content_id = NULL,
                        last_outcome_commit_position = $pos, row_version = $ver
                    WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
                    """;
                upd.Parameters.AddWithValue("$out", f.Outcome);
                upd.Parameters.AddWithValue("$reason", f.DeniedReason);
                upd.Parameters.AddWithValue("$protoCid", (object?)protoRef?.ContentId ?? DBNull.Value);
                upd.Parameters.AddWithValue("$pos", pos);
                upd.Parameters.AddWithValue("$ver", nextVersion);
                upd.Parameters.AddWithValue("$sid", sessionId);
                upd.Parameters.AddWithValue("$rid", f.RunId);
                upd.Parameters.AddWithValue("$iid", f.InvocationId);
                upd.ExecuteNonQuery();
            }

            UpdateTimelineEntry(connection, tx, sessionId, tc.DisplayEntryId, pos, nextVersion, f.DeniedReason, primaryContentId : null);

            var evIdx = nextEventIndex++;
            SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "tool_call_event");
            InsertToolCallEvent(connection, tx, sessionId, pos, evIdx, f.EventId, f.RunId, f.InvocationId,
                                "KnownNotStarted", "KnownNotStarted", BuildSimpleJson("deniedReason", f.DeniedReason));
        }
        else
        {
            using (var upd = connection.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE tool_call
                    SET lifecycle = 'Authorized', authorization_status = $status, approval_outcome = $out,
                        last_outcome_commit_position = $pos, row_version = $ver
                    WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
                    """;
                upd.Parameters.AddWithValue("$status", f.Status.ToString());
                upd.Parameters.AddWithValue("$out", f.Outcome);
                upd.Parameters.AddWithValue("$pos", pos);
                upd.Parameters.AddWithValue("$ver", nextVersion);
                upd.Parameters.AddWithValue("$sid", sessionId);
                upd.Parameters.AddWithValue("$rid", f.RunId);
                upd.Parameters.AddWithValue("$iid", f.InvocationId);
                upd.ExecuteNonQuery();
            }

            UpdateTimelineEntry(connection, tx, sessionId, tc.DisplayEntryId, pos, nextVersion, summary : null, primaryContentId : null);

            var evIdx = nextEventIndex++;
            SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "tool_call_event");
            InsertToolCallEvent(connection, tx, sessionId, pos, evIdx, f.EventId, f.RunId, f.InvocationId,
                                "Authorized", "Pending", BuildSimpleJson("authorizationStatus", f.Status.ToString()));
        }
    }

    private static void ApplyCommitExecutionIntent(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, CommitExecutionIntentFact f, ref SessionRowState sessionState, SessionGateCache gateCache)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState);
        var tc = ReadToolCallRow(connection, tx, sessionId, f.RunId, f.InvocationId);
        VerifyToolOwnership(tc, f.TurnId, f.CallId, f.ToolName);

        if (f.Capability is not null && !string.Equals(f.Capability, tc.Capability, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T6 (TxA) capability mismatch for invocation '{f.InvocationId}': authorized '{tc.Capability ?? "(null)"}', got '{f.Capability}'.");

        var effectiveCap = f.Capability ?? tc.Capability;
        var sideEffects  = effectiveCap is null || !ToolCapabilities.IsReadOnly(effectiveCap);
        if (!sideEffects || !tc.SideEffects)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T6 (TxA) requires a side-effecting or unknown capability for invocation '{f.InvocationId}'.");

        if (tc.Lifecycle != SessionContentToolLifecycle.Authorized ||
            tc.Outcome != SessionContentToolOutcome.Pending)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T6 (TxA) illegal transition: side-effect or unknown-capability invocation '{f.InvocationId}' must be (Authorized, Pending), found ({tc.Lifecycle}, {tc.Outcome}).");

        if (tc.AuthorizationStatus is not (SessionContentAuthorizationStatus.PolicyAutoAllowed or SessionContentAuthorizationStatus.ExplicitlyAllowed))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T6 (TxA) rejected: invocation '{f.InvocationId}' requires structured allow authorization (PolicyAutoAllowed or ExplicitlyAllowed), found {tc.AuthorizationStatus}.");

        if (string.IsNullOrWhiteSpace(f.PendingInspectionReason))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "PendingInspectionReason is required for Transaction A.");

        // 事务内副作用派发门禁：存在任何 Corrupted 记录、未确认 UnknownResult 工具或未确认 Unknown MCP 观察时，严禁提交 TxA。
        VerifySideEffectDispatchGateInTransaction(connection, tx, sessionId, sessionState, gateCache);

        // 与普通边界推进共用已验证完整协议切点校验（支持同 Run 多轮推进，拒绝负数、回退、越界或未配对工具组内部切点）。
        VerifyAndOptionallyAdvanceCompleteBoundary(connection, tx, sessionId, f.CompleteProtocolBoundary,
                                                   requireAllRunToolsSettled : false, activeRunUnsettledCount : null, ref sessionState, gateCache);

        var hasMcpIntent = false;
        if (tc.RequiresMcpImageObservationIntent)
        {
            if (f.McpImageObservationIntent is null ||
                string.IsNullOrWhiteSpace(f.McpObservationEventId) ||
                !string.Equals(f.McpImageObservationIntent.State, "Unknown", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Invocation '{f.InvocationId}' requires an atomic MCP image-observation(Unknown) intent in Transaction A.");
            hasMcpIntent = true;
        }
        else if (f.McpImageObservationIntent is not null)
        {
            if (string.IsNullOrWhiteSpace(f.McpObservationEventId) ||
                !string.Equals(f.McpImageObservationIntent.State, "Unknown", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    "McpImageObservationIntent in Transaction A must have State='Unknown' and a non-empty event ID.");
            hasMcpIntent = true;
        }

        var nextVersion = tc.RowVersion + 1;
        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE tool_call
                SET lifecycle = 'IntentCommitted', outcome = 'UnknownResult', business_succeeded = NULL,
                    has_durable_intent = 1, has_mcp_image_observation_intent = $hasMcp,
                    pending_inspection_reason = $reason,
                    last_outcome_commit_position = $pos, row_version = $ver
                WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
                """;
            upd.Parameters.AddWithValue("$hasMcp", hasMcpIntent ? 1 : 0);
            upd.Parameters.AddWithValue("$reason", f.PendingInspectionReason);
            upd.Parameters.AddWithValue("$pos", pos);
            upd.Parameters.AddWithValue("$ver", nextVersion);
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.Parameters.AddWithValue("$rid", f.RunId);
            upd.Parameters.AddWithValue("$iid", f.InvocationId);
            upd.ExecuteNonQuery();
        }

        UpdateTimelineEntry(connection, tx, sessionId, tc.DisplayEntryId, pos, nextVersion, f.PendingInspectionReason, primaryContentId : null);

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "tool_call_event");
        InsertToolCallEvent(connection, tx, sessionId, pos, evIdx, f.EventId, f.RunId, f.InvocationId,
                            "IntentCommitted", "UnknownResult",
                            BuildSimpleJson("completeProtocolBoundary", f.CompleteProtocolBoundary.ToString(CultureInfo.InvariantCulture),
                                            "pendingInspectionReason", f.PendingInspectionReason));

        if (hasMcpIntent)
        {
            var obsIdx = nextEventIndex++;
            InsertMcpObservationControlEvent(connection, tx, sessionId, pos, obsIdx, f.McpObservationEventId!,
                                             f.RunId, f.InvocationId, f.McpImageObservationIntent!, gateCache);
        }
    }

    private static void ApplySettleKnownNotStarted(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, SettleToolKnownNotStartedFact f, ref SessionRowState sessionState, SessionGateCache gateCache)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState);
        var tc = ReadToolCallRow(connection, tx, sessionId, f.RunId, f.InvocationId);
        VerifyToolTurn(tc, f.TurnId);

        var allowed =
            (tc.Lifecycle is SessionContentToolLifecycle.Declared or SessionContentToolLifecycle.Prepared or SessionContentToolLifecycle.Authorized &&
             tc.Outcome == SessionContentToolOutcome.Pending) ||
            (tc.Lifecycle == SessionContentToolLifecycle.IntentCommitted && tc.Outcome == SessionContentToolOutcome.UnknownResult);

        if (!allowed)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T7/T8 illegal transition: invocation '{f.InvocationId}' is ({tc.Lifecycle}, {tc.Outcome}).");

        if (string.IsNullOrWhiteSpace(f.NotStartedReason))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "NotStartedReason is required for KnownNotStarted settlement.");

        var owner    = SessionContentBlobStore.FormatToolInvocationOwner(f.RunId, f.InvocationId);
        var protoRef = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.ToolProtocolResult, owner, f.ProtocolExplanationText, writtenUtcMs);
        var nextVersion = tc.RowVersion + 1;

        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE tool_call
                SET lifecycle = 'Settled', outcome = 'KnownNotStarted', business_succeeded = NULL,
                    not_started_reason = $reason, pending_inspection_reason = NULL,
                    protocol_result_content_id = $protoCid, ui_result_content_id = NULL,
                    last_outcome_commit_position = $pos, row_version = $ver
                WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
                """;
            upd.Parameters.AddWithValue("$reason", f.NotStartedReason);
            upd.Parameters.AddWithValue("$protoCid", (object?)protoRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$pos", pos);
            upd.Parameters.AddWithValue("$ver", nextVersion);
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.Parameters.AddWithValue("$rid", f.RunId);
            upd.Parameters.AddWithValue("$iid", f.InvocationId);
            upd.ExecuteNonQuery();
        }

        UpdateTimelineEntry(connection, tx, sessionId, tc.DisplayEntryId, pos, nextVersion, f.NotStartedReason, primaryContentId : null);

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "tool_call_event");
        InsertToolCallEvent(connection, tx, sessionId, pos, evIdx, f.EventId, f.RunId, f.InvocationId,
                            "KnownNotStarted", "KnownNotStarted", BuildSimpleJson("reason", f.NotStartedReason));

        if (tc.HasMcpImageObservationIntent)
        {
            if (f.McpObservationTerminal is null || string.IsNullOrWhiteSpace(f.McpObservationEventId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Invocation '{f.InvocationId}' requires a terminal MCP image-observation ('NotDispatched') when settling KnownNotStarted after TxA.");

            if (!string.Equals(f.McpObservationTerminal.State, "NotDispatched", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"KnownNotStarted MCP observation state must be 'NotDispatched' (got '{f.McpObservationTerminal.State}').");

            VerifyMcpTerminalMatchesInvocationIntent(connection, tx, sessionId, f.RunId, f.InvocationId, f.McpObservationTerminal.ObservationId);
            var obsIdx = nextEventIndex++;
            InsertMcpObservationControlEvent(connection, tx, sessionId, pos, obsIdx, f.McpObservationEventId,
                                             f.RunId, f.InvocationId, f.McpObservationTerminal, gateCache);
        }
        else if (f.McpObservationTerminal is not null)
        {
            if (string.IsNullOrWhiteSpace(f.McpObservationEventId))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       "McpObservationEventId is required when settling MCP observation.");

            if (!string.Equals(f.McpObservationTerminal.State, "NotDispatched", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"KnownNotStarted MCP observation state must be 'NotDispatched' (got '{f.McpObservationTerminal.State}').");

            var obsIdx = nextEventIndex++;
            InsertMcpObservationControlEvent(connection, tx, sessionId, pos, obsIdx, f.McpObservationEventId,
                                             f.RunId, f.InvocationId, f.McpObservationTerminal, gateCache);
        }
    }

    private static void ApplySettleConfirmedResult(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, SettleToolConfirmedResultFact f, ref SessionRowState sessionState, SessionGateCache gateCache)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState);
        var tc = ReadToolCallRow(connection, tx, sessionId, f.RunId, f.InvocationId);
        VerifyToolTurn(tc, f.TurnId);

        if (tc.Lifecycle == SessionContentToolLifecycle.Settled)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T13 conflict: invocation '{f.InvocationId}' is already settled as {tc.Outcome}.");

        if (tc.SideEffects)
        {
            if (!tc.HasDurableIntent || tc.Lifecycle != SessionContentToolLifecycle.IntentCommitted)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"T9/T10 missing execution intent: side-effect invocation '{f.InvocationId}' cannot settle without Transaction A.");

            if (tc.RequiresMcpImageObservationIntent && !tc.HasMcpImageObservationIntent)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Invocation '{f.InvocationId}' is missing required MCP image-observation intent.");
        }
        else if (tc.Lifecycle is not (SessionContentToolLifecycle.Prepared or SessionContentToolLifecycle.Authorized))
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T9/T10 illegal transition for read-only invocation '{f.InvocationId}' from {tc.Lifecycle}.");
        }

        if (f.PatchFiles is { Count: > 0 } &&
            f.PatchFiles.Any(p => p.State != SessionContentPatchFileState.Confirmed))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invocation '{f.InvocationId}' has non-confirmed patch file state and cannot settle as ConfirmedResult.");

        var owner = SessionContentBlobStore.FormatToolInvocationOwner(f.RunId, f.InvocationId);
        var (protoRef, uiRef) = SessionContentBlobStore.PutToolResults(
            connection, tx, sessionId, f.RunId, f.InvocationId, f.ProtocolResultText, f.UiResultText, writtenUtcMs);
        var stdoutRef = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.ToolStdout, owner, f.StdoutText, writtenUtcMs);
        var stderrRef = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.ToolStderr, owner, f.StderrText, writtenUtcMs);

        InsertPatchFiles(connection, tx, sessionId, f.RunId, f.InvocationId, f.PatchFiles, writtenUtcMs);

        var nextVersion = tc.RowVersion + 1;
        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE tool_call
                SET lifecycle = 'Settled', outcome = 'ConfirmedResult', business_succeeded = $ok,
                    pending_inspection_reason = NULL,
                    protocol_result_content_id = $protoCid, ui_result_content_id = $uiCid,
                    stdout_content_id = $outCid, stderr_content_id = $errCid,
                    exit_code = $exitCode, timed_out = $timedOut, output_truncated = $trunc,
                    last_outcome_commit_position = $pos, row_version = $ver
                WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
                """;
            upd.Parameters.AddWithValue("$ok", f.Succeeded ? 1 : 0);
            upd.Parameters.AddWithValue("$protoCid", (object?)protoRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$uiCid", (object?)uiRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$outCid", (object?)stdoutRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$errCid", (object?)stderrRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$exitCode", (object?)f.ExitCode ?? DBNull.Value);
            upd.Parameters.AddWithValue("$timedOut", f.TimedOut ? 1 : 0);
            upd.Parameters.AddWithValue("$trunc", f.OutputTruncated ? 1 : 0);
            upd.Parameters.AddWithValue("$pos", pos);
            upd.Parameters.AddWithValue("$ver", nextVersion);
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.Parameters.AddWithValue("$rid", f.RunId);
            upd.Parameters.AddWithValue("$iid", f.InvocationId);
            upd.ExecuteNonQuery();
        }

        UpdateTimelineEntry(connection, tx, sessionId, tc.DisplayEntryId, pos, nextVersion,
                            summary : null, primaryContentId : uiRef?.ContentId);

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "tool_call_event");
        InsertToolCallEvent(connection, tx, sessionId, pos, evIdx, f.EventId, f.RunId, f.InvocationId,
                            "ConfirmedResult", "ConfirmedResult", BuildSimpleJson("succeeded", f.Succeeded ? "true" : "false"));

            if (tc.RequiresMcpImageObservationIntent || tc.HasMcpImageObservationIntent)
        {
            if (f.McpObservationTerminal is null || string.IsNullOrWhiteSpace(f.McpObservationEventId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Invocation '{f.InvocationId}' requires a terminal MCP image-observation ('Completed') when settling ConfirmedResult.");

            if (!string.Equals(f.McpObservationTerminal.State, "Completed", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"ConfirmedResult MCP observation state must be 'Completed' (got '{f.McpObservationTerminal.State}').");

            VerifyMcpTerminalMatchesInvocationIntent(connection, tx, sessionId, f.RunId, f.InvocationId, f.McpObservationTerminal.ObservationId);
            var obsIdx = nextEventIndex++;
            InsertMcpObservationControlEvent(connection, tx, sessionId, pos, obsIdx, f.McpObservationEventId,
                                             f.RunId, f.InvocationId, f.McpObservationTerminal, gateCache);
        }
        else if (f.McpObservationTerminal is not null)
        {
            if (string.IsNullOrWhiteSpace(f.McpObservationEventId))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       "McpObservationEventId is required when settling MCP observation.");

            if (!string.Equals(f.McpObservationTerminal.State, "Completed", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"ConfirmedResult MCP observation state must be 'Completed' (got '{f.McpObservationTerminal.State}').");

            var obsIdx = nextEventIndex++;
            InsertMcpObservationControlEvent(connection, tx, sessionId, pos, obsIdx, f.McpObservationEventId,
                                             f.RunId, f.InvocationId, f.McpObservationTerminal, gateCache);
        }
    }

    private static void ApplySettleUnknownResult(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, SettleToolUnknownResultFact f, ref SessionRowState sessionState, SessionGateCache gateCache)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState);
        var tc = ReadToolCallRow(connection, tx, sessionId, f.RunId, f.InvocationId);
        VerifyToolTurn(tc, f.TurnId);

        if (tc.Lifecycle != SessionContentToolLifecycle.IntentCommitted || !tc.HasDurableIntent)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T11 illegal transition: invocation '{f.InvocationId}' must be in IntentCommitted with durable intent.");

        if (string.IsNullOrWhiteSpace(f.Reason))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Reason is required for UnknownResult settlement.");

        if (f.Succeeded == true)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"T11 illegal transition: UnknownResult invocation '{f.InvocationId}' cannot record business_succeeded=true (allowed: false or null).");

        var owner = SessionContentBlobStore.FormatToolInvocationOwner(f.RunId, f.InvocationId);
        var (protoRef, uiRef) = SessionContentBlobStore.PutToolResults(
            connection, tx, sessionId, f.RunId, f.InvocationId, f.ProtocolResultText, f.UiResultText, writtenUtcMs);
        var stdoutRef = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.ToolStdout, owner, f.StdoutText, writtenUtcMs);
        var stderrRef = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.ToolStderr, owner, f.StderrText, writtenUtcMs);

        InsertPatchFiles(connection, tx, sessionId, f.RunId, f.InvocationId, f.PatchFiles, writtenUtcMs);

        var nextVersion = tc.RowVersion + 1;
        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE tool_call
                SET lifecycle = 'Settled', outcome = 'UnknownResult', business_succeeded = $ok,
                    pending_inspection_reason = $reason,
                    protocol_result_content_id = $protoCid, ui_result_content_id = $uiCid,
                    stdout_content_id = $outCid, stderr_content_id = $errCid,
                    output_incomplete = $outInc, output_warning = $warn,
                    last_outcome_commit_position = $pos, row_version = $ver
                WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
                """;
            upd.Parameters.AddWithValue("$ok", f.Succeeded is null ? DBNull.Value : (f.Succeeded.Value ? 1 : 0));
            upd.Parameters.AddWithValue("$reason", f.Reason);
            upd.Parameters.AddWithValue("$protoCid", (object?)protoRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$uiCid", (object?)uiRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$outCid", (object?)stdoutRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$errCid", (object?)stderrRef?.ContentId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$outInc", (f.ExecutionIncomplete || f.OutputIncomplete) ? 1 : 0);
            upd.Parameters.AddWithValue("$warn", (object?)f.OutputWarning ?? DBNull.Value);
            upd.Parameters.AddWithValue("$pos", pos);
            upd.Parameters.AddWithValue("$ver", nextVersion);
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.Parameters.AddWithValue("$rid", f.RunId);
            upd.Parameters.AddWithValue("$iid", f.InvocationId);
            upd.ExecuteNonQuery();
        }

        UpdateTimelineEntry(connection, tx, sessionId, tc.DisplayEntryId, pos, nextVersion, f.Reason, uiRef?.ContentId);

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "tool_call_event");
        InsertToolCallEvent(connection, tx, sessionId, pos, evIdx, f.EventId, f.RunId, f.InvocationId,
                            "UnknownResult", "UnknownResult", BuildSimpleJson("reason", f.Reason));

        if (f.McpObservationTerminal is not null)
        {
            if (string.IsNullOrWhiteSpace(f.McpObservationEventId))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       "McpObservationEventId is required when settling MCP observation.");

            if (!tc.HasMcpImageObservationIntent)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"UnknownResult invocation '{f.InvocationId}' has no TxA MCP image-observation intent and cannot attach an MCP observation.");

            VerifyMcpTerminalMatchesInvocationIntent(connection, tx, sessionId, f.RunId, f.InvocationId, f.McpObservationTerminal.ObservationId);
            var obsIdx = nextEventIndex++;
            InsertMcpObservationControlEvent(connection, tx, sessionId, pos, obsIdx, f.McpObservationEventId,
                                             f.RunId, f.InvocationId, f.McpObservationTerminal, gateCache);
        }
    }

    private static void InsertToolCallEvent(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, int evIdx,
        string eventId, string runId, string invocationId, string eventKind, string outcomeAfter, string payloadJson)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO tool_call_event (
                session_id, commit_position, event_index, event_id, run_id, invocation_id,
                event_kind, outcome_after, payload_json
            ) VALUES ($sid, $pos, $eidx, $eid, $rid, $iid, $kind, $out, $payload);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$pos", pos);
        cmd.Parameters.AddWithValue("$eidx", evIdx);
        cmd.Parameters.AddWithValue("$eid", eventId);
        cmd.Parameters.AddWithValue("$rid", runId);
        cmd.Parameters.AddWithValue("$iid", invocationId);
        cmd.Parameters.AddWithValue("$kind", eventKind);
        cmd.Parameters.AddWithValue("$out", outcomeAfter);
        cmd.Parameters.AddWithValue("$payload", payloadJson);
        cmd.ExecuteNonQuery();
    }

    private static void InsertPatchFiles(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId, string invocationId,
        IReadOnlyList<SessionContentPatchFileInput>? patchFiles, long writtenUtcMs)
    {
        if (patchFiles is null || patchFiles.Count == 0) return;

        for (var i = 0; i < patchFiles.Count; i++)
        {
            var pf = patchFiles[i];
            if (string.IsNullOrWhiteSpace(pf.TargetPath))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       $"Patch file at index {i} has empty TargetPath.");
            var diffOwner = $"{SessionContentBlobStore.FormatToolInvocationOwner(runId, invocationId)}:file:{i}";
            var diffRef   = SessionContentBlobStore.PutOrShare(
                connection, tx, sessionId, SessionContentSourceScope.ToolPatchDiff, diffOwner, pf.DiffText, writtenUtcMs);

            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO tool_patch_file (
                    session_id, run_id, invocation_id, file_index, target_path, operation, patch_state, diff_content_id
                ) VALUES ($sid, $rid, $iid, $idx, $path, $op, $state, $diffCid);
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$rid", runId);
            cmd.Parameters.AddWithValue("$iid", invocationId);
            cmd.Parameters.AddWithValue("$idx", i);
            cmd.Parameters.AddWithValue("$path", pf.TargetPath);
            cmd.Parameters.AddWithValue("$op", pf.Operation switch
            {
                SessionContentPatchOperation.Create => "create",
                SessionContentPatchOperation.Modify => "modify",
                SessionContentPatchOperation.Delete => "delete",
                SessionContentPatchOperation.Rename => "rename",
                _ => throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict, "Invalid patch operation.")
            });
            var stateStr = pf.State switch
            {
                SessionContentPatchFileState.Confirmed => "confirmed",
                SessionContentPatchFileState.Unknown   => "unknown",
                _ => throw new SessionContentStoreException(
                         SessionContentErrorCategory.IdentityOrOwnershipConflict,
                         $"Patch file at index {i} has invalid state '{pf.State}'.")
            };
            cmd.Parameters.AddWithValue("$state", stateStr);
            cmd.Parameters.AddWithValue("$diffCid", (object?)diffRef?.ContentId ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    private static void UpdateTimelineEntry(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string displayEntryId,
        long settledPos, long rowVersion, string? summary, string? primaryContentId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE timeline_entry
            SET last_settled_commit_position = $pos,
                row_version = $ver,
                summary_text = COALESCE($sum, summary_text),
                primary_content_id = COALESCE($cid, primary_content_id)
            WHERE session_id = $sid AND display_entry_id = $did;
            """;
        cmd.Parameters.AddWithValue("$pos", settledPos);
        cmd.Parameters.AddWithValue("$ver", rowVersion);
        cmd.Parameters.AddWithValue("$sum", (object?)summary ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cid", (object?)primaryContentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$did", displayEntryId);
        cmd.ExecuteNonQuery();
    }

}
