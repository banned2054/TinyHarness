using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal sealed partial class SessionContentIncrementalStore
{
    private const int MaxMcpObservationOutputLength = 4096;

    private static void ApplyStartTurnWithUserMessage(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, StartTurnWithUserMessageFact f, ref SessionRowState sessionState, SessionGateCache gateCache)
    {
        var expectedTurnOrder = ReadNextTurnOrder(connection, tx, sessionId);
        if (f.TurnOrder != expectedTurnOrder)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Non-contiguous turn_order: expected {expectedTurnOrder}, got {f.TurnOrder}.");

        var expectedProtoIdx = ReadNextProtocolIndex(connection, tx, sessionId);
        if (f.ProtocolIndex != expectedProtoIdx)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Non-contiguous protocol_index: expected {expectedProtoIdx}, got {f.ProtocolIndex}.");

        var openTail = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache);
        if (openTail.RemainingOpenCallIds.Count > 0)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                "Cannot start a new user turn while previous declared tool calls remain unpaired.");

        var userBlob = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.UserInput, $"turn:{f.TurnId}", f.UserText, writtenUtcMs)!.Value;

        using (var turnCmd = connection.CreateCommand())
        {
            turnCmd.Transaction = tx;
            turnCmd.CommandText = """
                INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                VALUES ($sid, $tid, $ord, $cid, $pos, $utc);
                """;
            turnCmd.Parameters.AddWithValue("$sid", sessionId);
            turnCmd.Parameters.AddWithValue("$tid", f.TurnId);
            turnCmd.Parameters.AddWithValue("$ord", f.TurnOrder);
            turnCmd.Parameters.AddWithValue("$cid", userBlob.ContentId);
            turnCmd.Parameters.AddWithValue("$pos", pos);
            turnCmd.Parameters.AddWithValue("$utc", writtenUtcMs);
            turnCmd.ExecuteNonQuery();
        }

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "protocol_message");

        using (var msgCmd = connection.CreateCommand())
        {
            msgCmd.Transaction = tx;
            msgCmd.CommandText = """
                INSERT INTO protocol_message (
                    session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id
                ) VALUES ($sid, $mid, $pidx, NULL, 'User', $pos, $eidx, $eid);
                """;
            msgCmd.Parameters.AddWithValue("$sid", sessionId);
            msgCmd.Parameters.AddWithValue("$mid", f.MessageId);
            msgCmd.Parameters.AddWithValue("$pidx", f.ProtocolIndex);
            msgCmd.Parameters.AddWithValue("$pos", pos);
            msgCmd.Parameters.AddWithValue("$eidx", evIdx);
            msgCmd.Parameters.AddWithValue("$eid", f.EventId);
            msgCmd.ExecuteNonQuery();
        }

        using (var partCmd = connection.CreateCommand())
        {
            partCmd.Transaction = tx;
            partCmd.CommandText = """
                INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id)
                VALUES ($sid, $mid, 0, 'text', $cid);
                """;
            partCmd.Parameters.AddWithValue("$sid", sessionId);
            partCmd.Parameters.AddWithValue("$mid", f.MessageId);
            partCmd.Parameters.AddWithValue("$cid", userBlob.ContentId);
            partCmd.ExecuteNonQuery();
        }

        using (var tlCmd = connection.CreateCommand())
        {
            tlCmd.Transaction = tx;
            tlCmd.CommandText = """
                INSERT INTO timeline_entry (
                    session_id, display_entry_id, first_commit_position, first_event_index,
                    last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind, primary_content_id
                ) VALUES ($sid, $did, $pos, $eidx, $pos, 1, $tid, NULL, NULL, 'user', $cid);
                """;
            tlCmd.Parameters.AddWithValue("$sid", sessionId);
            tlCmd.Parameters.AddWithValue("$did", f.DisplayEntryId);
            tlCmd.Parameters.AddWithValue("$pos", pos);
            tlCmd.Parameters.AddWithValue("$eidx", evIdx);
            tlCmd.Parameters.AddWithValue("$tid", f.TurnId);
            tlCmd.Parameters.AddWithValue("$cid", userBlob.ContentId);
            tlCmd.ExecuteNonQuery();
        }

        // User 消息天然构成完整协议边界。
        UpdateCompleteProtocolBoundary(connection, tx, sessionId, f.ProtocolIndex + 1, ref sessionState);

        if (f.InitialRunId is not null)
        {
            ApplyStartRun(connection, tx, sessionId, pos, writtenUtcMs,
                          new StartRunFact(f.TurnId, f.InitialRunId, f.InitialRunOrder ?? 0, f.InitialModelSelectionRevision),
                          ref sessionState, gateCache);
        }
    }

    private static void ApplyStartRun(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos,
        long writtenUtcMs, StartRunFact f, ref SessionRowState sessionState, SessionGateCache gateCache)
    {
        if (sessionState.ActiveRunId is not null)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot start run '{f.RunId}' while run '{sessionState.ActiveRunId}' is still active (single active run invariant).");

        // 若前一 Run 留有未闭合协议工具组，必须先显式执行 RecoverSession，严禁跨 Run 直接启动新 Run。
        var openTail = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache);
        if (openTail.RemainingOpenCallIds.Count > 0)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot start run '{f.RunId}' while {openTail.RemainingOpenCallIds.Count} declared tool call(s) remain unpaired; explicit RecoverSession is required first.");

        if (!TurnExists(connection, tx, sessionId, f.TurnId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot start run '{f.RunId}': turn '{f.TurnId}' does not exist in session '{sessionId}'.");

        var expectedRunOrder = ReadNextRunOrder(connection, tx, sessionId, f.TurnId);
        if (f.RunOrder != expectedRunOrder)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Non-contiguous run_order for turn '{f.TurnId}': expected {expectedRunOrder}, got {f.RunOrder}.");

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session_run (
                    session_id, turn_id, run_id, run_order, model_selection_revision,
                    started_commit_pos, started_utc
                ) VALUES ($sid, $tid, $rid, $ord, $mrev, $pos, $utc);
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$tid", f.TurnId);
            cmd.Parameters.AddWithValue("$rid", f.RunId);
            cmd.Parameters.AddWithValue("$ord", f.RunOrder);
            cmd.Parameters.AddWithValue("$mrev", (object?)f.ModelSelectionRevision ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pos", pos);
            cmd.Parameters.AddWithValue("$utc", writtenUtcMs);
            cmd.ExecuteNonQuery();
        }

        SetActiveRunId(connection, tx, sessionId, f.RunId, ref sessionState);
    }

    private static void ApplyAppendProtocolMessage(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, AppendProtocolMessageFact f, ref SessionRowState sessionState, int? activeRunUnsettledCount,
        SessionGateCache gateCache)
    {
        if (f.Role is "Assistant" or "Tool")
        {
            if (string.IsNullOrWhiteSpace(f.RunId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Protocol message with role '{f.Role}' requires a non-null active RunId.");

            if (!string.Equals(sessionState.ActiveRunId, f.RunId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Cannot append '{f.Role}' protocol message for non-active run '{f.RunId}' (active='{sessionState.ActiveRunId ?? "(none)"}').");
        }
        else if (f.RunId is not null && !string.Equals(sessionState.ActiveRunId, f.RunId, StringComparison.Ordinal))
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot append protocol message for non-active run '{f.RunId}' (active='{sessionState.ActiveRunId ?? "(none)"}').");
        }

        var expectedIdx = ReadNextProtocolIndex(connection, tx, sessionId);
        if (f.ProtocolIndex != expectedIdx)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Non-contiguous protocol_index: expected {expectedIdx}, got {f.ProtocolIndex}.");

        var openTail = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache);
        if (f.Role == "Tool")
        {
            if (string.IsNullOrWhiteSpace(f.ToolCallId))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       "Tool protocol message requires non-empty ToolCallId.");

            if (openTail.OpenGroupRunId is null ||
                !string.Equals(openTail.OpenGroupRunId, f.RunId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Tool protocol message in run '{f.RunId}' cannot pair across runs (open group run='{openTail.OpenGroupRunId ?? "(none)"}').");

            if (!openTail.OpenDeclaredCallIds.Contains(f.ToolCallId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Tool protocol message references undeclared or already closed call_id '{f.ToolCallId}'.");

            if (openTail.AnsweredCallIds.Contains(f.ToolCallId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Duplicate Tool protocol message for call_id '{f.ToolCallId}' in the open tool group.");

            if (f.ToolInvocationId is not null &&
                openTail.CallIdToInvocationId.TryGetValue(f.ToolCallId, out var declaredInvId) &&
                !string.Equals(declaredInvId, f.ToolInvocationId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Tool protocol message invocation '{f.ToolInvocationId}' does not match open group invocation '{declaredInvId}' for call_id '{f.ToolCallId}'.");
        }
        else if (openTail.RemainingOpenCallIds.Count > 0)
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot append '{f.Role}' protocol message while {openTail.RemainingOpenCallIds.Count} declared tool call(s) remain unpaired.");
        }

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "protocol_message");

        using (var msgCmd = connection.CreateCommand())
        {
            msgCmd.Transaction = tx;
            msgCmd.CommandText = """
                INSERT INTO protocol_message (
                    session_id, message_id, protocol_index, run_id, role, tool_call_id, tool_name,
                    created_commit_pos, created_event_index, event_id
                ) VALUES ($sid, $mid, $pidx, $rid, $role, $tcid, $tname, $pos, $eidx, $eid);
                """;
            msgCmd.Parameters.AddWithValue("$sid", sessionId);
            msgCmd.Parameters.AddWithValue("$mid", f.MessageId);
            msgCmd.Parameters.AddWithValue("$pidx", f.ProtocolIndex);
            msgCmd.Parameters.AddWithValue("$rid", (object?)f.RunId ?? DBNull.Value);
            msgCmd.Parameters.AddWithValue("$role", f.Role);
            msgCmd.Parameters.AddWithValue("$tcid", (object?)f.ToolCallId ?? DBNull.Value);
            msgCmd.Parameters.AddWithValue("$tname", (object?)f.ToolName ?? DBNull.Value);
            msgCmd.Parameters.AddWithValue("$pos", pos);
            msgCmd.Parameters.AddWithValue("$eidx", evIdx);
            msgCmd.Parameters.AddWithValue("$eid", f.EventId);
            msgCmd.ExecuteNonQuery();
        }

        var nextPartIndex = 0;
        SessionContentBlobRef? textBlob = null;
        if (f.TextContent is not null)
        {
            var scope = f.Role switch
            {
                "User"      => SessionContentSourceScope.UserInput,
                "Assistant" => SessionContentSourceScope.AssistantText,
                "Tool"      => SessionContentSourceScope.ToolProtocolResult,
                _           => SessionContentSourceScope.ProjectInstructions
            };
            var owner = $"msg:{f.MessageId}:part:0";
            textBlob = SessionContentBlobStore.PutOrShare(connection, tx, sessionId, scope, owner, f.TextContent, writtenUtcMs);

            using var partCmd = connection.CreateCommand();
            partCmd.Transaction = tx;
            partCmd.CommandText = """
                INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id)
                VALUES ($sid, $mid, $pidx, 'text', $cid);
                """;
            partCmd.Parameters.AddWithValue("$sid", sessionId);
            partCmd.Parameters.AddWithValue("$mid", f.MessageId);
            partCmd.Parameters.AddWithValue("$pidx", nextPartIndex++);
            partCmd.Parameters.AddWithValue("$cid", textBlob!.Value.ContentId);
            partCmd.ExecuteNonQuery();
        }

        var hasDeclaredTools = f.Role == "Assistant" &&
                               ((f.DeclaredTools is { Count: > 0 }) || (f.DeclaredToolCallIds is { Count: > 0 }));
        if (hasDeclaredTools)
        {
            var seenDecl = new HashSet<string>(StringComparer.Ordinal);
            if (f.DeclaredTools is { Count: > 0 })
            {
                foreach (var decl in f.DeclaredTools)
                {
                    if (string.IsNullOrWhiteSpace(decl.InvocationId) ||
                        string.IsNullOrWhiteSpace(decl.CallId) ||
                        !seenDecl.Add(decl.CallId))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.IdentityOrOwnershipConflict,
                            $"Duplicate or invalid declared tool ({decl.InvocationId}, {decl.CallId}) in Assistant message '{f.MessageId}'.");

                    // 直接走 (session_id, run_id, invocation_id) 主键 O(log N) 点查并核验 call_id 一致。
                    var toolName = LookupToolCallByPrimaryKey(connection, tx, sessionId, f.RunId!, decl.InvocationId, decl.CallId);
                    InsertToolDeclarationPart(connection, tx, sessionId, f.MessageId, nextPartIndex++,
                                              f.RunId!, decl.InvocationId, decl.CallId, toolName);
                }
            }
            else
            {
                foreach (var callId in f.DeclaredToolCallIds!)
                {
                    if (string.IsNullOrWhiteSpace(callId) || !seenDecl.Add(callId))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.IdentityOrOwnershipConflict,
                            $"Duplicate or empty declared tool call_id '{callId}' in Assistant message '{f.MessageId}'.");

                    var (invId, toolName) = LookupUniqueToolCallByCallId(connection, tx, sessionId, f.RunId!, callId);
                    InsertToolDeclarationPart(connection, tx, sessionId, f.MessageId, nextPartIndex++,
                                              f.RunId!, invId, callId, toolName);
                }
            }
        }

        if (f.DisplayEntryId is not null && f.TurnIdForTimeline is not null && f.TimelineEntryKind is not null)
        {
            using var tlCmd = connection.CreateCommand();
            tlCmd.Transaction = tx;
            tlCmd.CommandText = """
                INSERT INTO timeline_entry (
                    session_id, display_entry_id, first_commit_position, first_event_index,
                    last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind, primary_content_id
                ) VALUES ($sid, $did, $pos, $eidx, $pos, 1, $tid, $rid, NULL, $kind, $cid);
                """;
            tlCmd.Parameters.AddWithValue("$sid", sessionId);
            tlCmd.Parameters.AddWithValue("$did", f.DisplayEntryId);
            tlCmd.Parameters.AddWithValue("$pos", pos);
            tlCmd.Parameters.AddWithValue("$eidx", evIdx);
            tlCmd.Parameters.AddWithValue("$tid", f.TurnIdForTimeline);
            tlCmd.Parameters.AddWithValue("$rid", (object?)f.RunId ?? DBNull.Value);
            tlCmd.Parameters.AddWithValue("$kind", f.TimelineEntryKind);
            tlCmd.Parameters.AddWithValue("$cid", (object?)textBlob?.ContentId ?? DBNull.Value);
            tlCmd.ExecuteNonQuery();
        }

        if (f.AdvanceCompleteBoundary)
        {
            if (hasDeclaredTools)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    "Cannot advance CompleteProtocolBoundary on an Assistant message with unpaired tool calls.");

            VerifyAndOptionallyAdvanceCompleteBoundary(connection, tx, sessionId, f.ProtocolIndex + 1,
                                                       requireAllRunToolsSettled : true, activeRunUnsettledCount, ref sessionState, gateCache);
        }
    }

    private static void ApplyFinishRun(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, FinishRunFact f, ref SessionRowState sessionState)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState);
        if (string.IsNullOrWhiteSpace(f.Status))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Run finish Status cannot be empty.");

        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE session_run
                SET status = $status, error_redacted = $err, final_message_id = $fmid,
                    steps = $steps, tool_executions = $tools,
                    finished_commit_pos = $pos, finished_utc = $utc
                WHERE session_id = $sid AND run_id = $rid AND status IS NULL AND is_detached_by_recovery = 0;
                """;
            upd.Parameters.AddWithValue("$status", f.Status);
            upd.Parameters.AddWithValue("$err", (object?)f.ErrorRedacted ?? DBNull.Value);
            upd.Parameters.AddWithValue("$fmid", (object?)f.FinalMessageId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$steps", f.Steps);
            upd.Parameters.AddWithValue("$tools", f.ToolExecutions);
            upd.Parameters.AddWithValue("$pos", pos);
            upd.Parameters.AddWithValue("$utc", writtenUtcMs);
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.Parameters.AddWithValue("$rid", f.RunId);
            if (upd.ExecuteNonQuery() != 1)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Run '{f.RunId}' is already finished or detached and cannot be finished again.");
        }

        SetActiveRunId(connection, tx, sessionId, activeRunId : null, ref sessionState);

        if (f.CompletionAuditEventId is not null)
        {
            var evIdx = nextEventIndex++;
            SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx,
                                                          f.CompletionAuditEventId, "session_control_event");
            InsertControlEvent(connection, tx, sessionId, pos, evIdx, f.CompletionAuditEventId, "audit",
                               BuildSimpleJson("event", "run.finished", "runId", f.RunId, "status", f.Status,
                                               "steps", f.Steps.ToString(CultureInfo.InvariantCulture),
                                               "toolExecutions", f.ToolExecutions.ToString(CultureInfo.InvariantCulture)));
        }
    }

    private static void ApplyRecoverSession(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        RecoverSessionFact f, ref SessionRowState sessionState, SessionGateCache gateCache)
    {
        if (string.IsNullOrWhiteSpace(f.Reason))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Recovery reason cannot be empty.");

        if (string.IsNullOrWhiteSpace(f.PreviousRunId) || !RunExists(connection, tx, sessionId, f.PreviousRunId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Recovery PreviousRunId '{f.PreviousRunId}' does not exist in session '{sessionId}'.");

        if (f.RewoundToProtocolBoundary != sessionState.CompleteProtocolBoundary)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Recovery boundary mismatch: expected verified CompleteProtocolBoundary {sessionState.CompleteProtocolBoundary}, got {f.RewoundToProtocolBoundary}.");

        // 同批在恢复之前新写的协议消息（created_commit_pos == pos 且 protocol_index >= RewoundToProtocolBoundary）
        // 不会被 created_commit_pos < pos 的恢复窗口回退，拒绝这种歧义组合。
        using (var sameBatchTailCmd = connection.CreateCommand())
        {
            sameBatchTailCmd.Transaction = tx;
            sameBatchTailCmd.CommandText = """
                SELECT 1 FROM protocol_message
                WHERE session_id = $sid
                  AND created_commit_pos = $pos
                  AND protocol_index >= $bound
                LIMIT 1;
                """;
            sameBatchTailCmd.Parameters.AddWithValue("$sid", sessionId);
            sameBatchTailCmd.Parameters.AddWithValue("$pos", pos);
            sameBatchTailCmd.Parameters.AddWithValue("$bound", f.RewoundToProtocolBoundary);
            if (sameBatchTailCmd.ExecuteScalar() is not null)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Cannot combine RecoverSession with protocol message(s) written at or after boundary {f.RewoundToProtocolBoundary} in the same batch (commit position {pos}).");
        }

        var openTail = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache);
        if (sessionState.ActiveRunId is not null)
        {
            if (!string.Equals(sessionState.ActiveRunId, f.PreviousRunId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Recovery PreviousRunId '{f.PreviousRunId}' does not match active run '{sessionState.ActiveRunId}'.");

            // 脱离悬空活动 Run 但绝不补造 status 终态。
            using var detachCmd = connection.CreateCommand();
            detachCmd.Transaction = tx;
            detachCmd.CommandText = """
                UPDATE session_run
                SET is_detached_by_recovery = 1
                WHERE session_id = $sid AND run_id = $rid AND status IS NULL;
                """;
            detachCmd.Parameters.AddWithValue("$sid", sessionId);
            detachCmd.Parameters.AddWithValue("$rid", f.PreviousRunId);
            detachCmd.ExecuteNonQuery();

            SetActiveRunId(connection, tx, sessionId, activeRunId : null, ref sessionState);
        }
        else if (openTail.ActiveTailMessageCount == 0)
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Session '{sessionId}' has no dangling active run and no unpaired protocol tail to recover.");
        }
        else if (openTail.OpenGroupRunId is not null &&
                 !string.Equals(openTail.OpenGroupRunId, f.PreviousRunId, StringComparison.Ordinal))
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Recovery PreviousRunId '{f.PreviousRunId}' does not match unpaired tail run '{openTail.OpenGroupRunId}'.");
        }

        // 不物理删除 protocol_message，以完整保留 batch_event_slot 1:1 不可变事实与历史 CommitId 幂等重放；
        // 通过 session.recovered 控制事件将 created_commit_pos < pos 且 protocol_index >= rewoundBoundary 的尾部逻辑回退。
        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "session_control_event");
        InsertControlEvent(connection, tx, sessionId, pos, evIdx, f.EventId, "audit",
                           BuildSimpleJson("event", "session.recovered", "previousRunId", f.PreviousRunId,
                                           "rewoundBoundary", f.RewoundToProtocolBoundary.ToString(CultureInfo.InvariantCulture),
                                           "reason", f.Reason));
        gateCache.RecoveryWindows?.Add((pos, f.RewoundToProtocolBoundary));
    }

    private static void ApplyAcknowledgeInspection(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        AcknowledgeInspectionFact f, ref SessionRowState sessionState)
    {
        if (string.IsNullOrWhiteSpace(f.AcknowledgementId))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "AcknowledgementId cannot be empty.");

        if (f.AcknowledgedThroughCommitPosition < 1 || f.AcknowledgedThroughCommitPosition >= pos)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invalid AcknowledgedThroughCommitPosition {f.AcknowledgedThroughCommitPosition} for commit position {pos}.");

        if (f.AcknowledgedThroughCommitPosition < sessionState.AcknowledgedThroughCommitPosition)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Inspection acknowledgement position cannot move backward ({f.AcknowledgedThroughCommitPosition} < {sessionState.AcknowledgedThroughCommitPosition}).");

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "inspection_acknowledgement");

        using (var ins = connection.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO inspection_acknowledgement (
                    session_id, acknowledgement_id, commit_position, event_index, event_id,
                    acknowledged_through_commit_position, acknowledged_utc
                ) VALUES ($sid, $aid, $pos, $eidx, $eid, $through, $utc);
                """;
            ins.Parameters.AddWithValue("$sid", sessionId);
            ins.Parameters.AddWithValue("$aid", f.AcknowledgementId);
            ins.Parameters.AddWithValue("$pos", pos);
            ins.Parameters.AddWithValue("$eidx", evIdx);
            ins.Parameters.AddWithValue("$eid", f.EventId);
            ins.Parameters.AddWithValue("$through", f.AcknowledgedThroughCommitPosition);
            ins.Parameters.AddWithValue("$utc", f.AcknowledgedUtcMs);
            ins.ExecuteNonQuery();
        }

        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE session
                SET acknowledged_through_commit_position = $through
                WHERE session_id = $sid;
                """;
            upd.Parameters.AddWithValue("$through", f.AcknowledgedThroughCommitPosition);
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.ExecuteNonQuery();
        }

        sessionState = sessionState with { AcknowledgedThroughCommitPosition = f.AcknowledgedThroughCommitPosition };
    }

    private static void ApplyHostMcpObservation(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        RecordHostMcpImageObservationFact f, SessionGateCache gateCache)
    {
        var evIdx = nextEventIndex++;
        InsertMcpObservationControlEvent(connection, tx, sessionId, pos, evIdx, f.EventId,
                                         f.RunId, invocationId : null, f.Observation, gateCache);
    }

    private static void InsertMcpObservationControlEvent(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, int evIdx, string eventId,
        string? runId, string? invocationId, SessionContentMcpImageObservationFact obs, SessionGateCache gateCache)
    {
        if (string.IsNullOrWhiteSpace(obs.ObservationId) || string.IsNullOrWhiteSpace(obs.Key) || string.IsNullOrWhiteSpace(obs.State))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "MCP image observation requires non-empty ObservationId, Key, and State.");

        if (obs.State is not ("Unknown" or "Completed" or "NotDispatched"))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invalid MCP image observation state '{obs.State}'; expected 'Unknown', 'Completed', or 'NotDispatched'.");

        if (obs.OutputText is not null && obs.OutputText.Length > MaxMcpObservationOutputLength)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.BudgetExceeded,
                $"MCP image observation OutputText length ({obs.OutputText.Length}) exceeds maximum {MaxMcpObservationOutputLength}.");

        if (runId is not null && !RunExists(connection, tx, sessionId, runId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"MCP image observation references non-existent run '{runId}'.");

        // 核验同 ObservationId 的身份不可变性与 Unknown -> Completed | NotDispatched 单向状态机。
        var existing = ReadLatestMcpObservationById(connection, tx, sessionId, obs.ObservationId);
        if (existing is not null)
        {
            if (!string.Equals(existing.Key, obs.Key, StringComparison.Ordinal) ||
                !string.Equals(existing.RunId, runId, StringComparison.Ordinal) ||
                !string.Equals(existing.InvocationId, invocationId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"MCP image observation '{obs.ObservationId}' immutable identity (Key/RunId/InvocationId) cannot be changed.");

            if (existing.State is "Completed" or "NotDispatched")
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"MCP image observation '{obs.ObservationId}' is already terminal ('{existing.State}') and cannot transition to '{obs.State}'.");

            if (obs.State == "Unknown")
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"MCP image observation '{obs.ObservationId}' is already 'Unknown' and cannot repeat non-terminal transition.");
        }

        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, eventId, "session_control_event");
        var payload = BuildMcpObservationJson(obs, runId, invocationId);
        InsertControlEvent(connection, tx, sessionId, pos, evIdx, eventId, "image-observation", payload);
        if (gateCache.OpenUnknownMcpObservations is not null)
        {
            if (string.Equals(obs.State, "Unknown", StringComparison.Ordinal))
                gateCache.OpenUnknownMcpObservations[obs.ObservationId] = pos;
            else
                gateCache.OpenUnknownMcpObservations.Remove(obs.ObservationId);
        }
    }

    private static void VerifyMcpTerminalMatchesInvocationIntent(
        SqliteConnection connection, SqliteTransaction tx, string sessionId,
        string runId, string invocationId, string observationId)
    {
        var intentObsId = FindMcpIntentObservationIdForInvocation(connection, tx, sessionId, runId, invocationId);
        if (intentObsId is null || !string.Equals(intentObsId, observationId, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Terminal MCP observationId '{observationId}' does not match TxA intent observationId '{intentObsId ?? "(none)"}' for ({runId}, {invocationId}).");
    }

    private static void VerifySideEffectDispatchGateInTransaction(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, SessionRowState sessionState,
        SessionGateCache gateCache)
    {
        var authAckPos = ReadAuthoritativeAckPosition(connection, tx, sessionId);
        if (sessionState.AcknowledgedThroughCommitPosition != authAckPos)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Session '{sessionId}' acknowledged_through_commit_position ({sessionState.AcknowledgedThroughCommitPosition}) " +
                $"diverged from authoritative inspection_acknowledgement ({authAckPos}).");

        // 1. 首次进入或外部连接修改数据库（PRAGMA data_version 变化）时，交叉核验权威 tool_call_event 与可变 tool_call 投影。
        if (!gateCache.ToolProjectionVerified)
        {
            VerifyToolCallProjectionsMatchEvents(connection, tx, sessionId);
            gateCache.ToolProjectionVerified = true;
        }

        // 2. 利用部分索引 ix_tool_call_unsettled_unknown 检查是否存在未确认的 UnknownResult 副作用工具。
        using (var unknownCmd = connection.CreateCommand())
        {
            unknownCmd.Transaction = tx;
            unknownCmd.CommandText = """
                SELECT invocation_id FROM tool_call
                WHERE session_id = $sid
                  AND side_effects = 1
                  AND outcome = 'UnknownResult'
                  AND last_outcome_commit_position > $ackPos
                LIMIT 1;
                """;
            unknownCmd.Parameters.AddWithValue("$sid", sessionId);
            unknownCmd.Parameters.AddWithValue("$ackPos", authAckPos);
            if (unknownCmd.ExecuteScalar() is string blockingInv)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Side-effect dispatch blocked: unacknowledged UnknownResult invocation '{blockingInv}' requires inspection.");
        }

        // 3. 检查是否存在未确认的 Unknown 态 MCP 图片观察（仅维护活跃 Unknown 集合，不遍历历史已完成观察）。
        gateCache.OpenUnknownMcpObservations ??= LoadOpenUnknownMcpObservationsMap(connection, tx, sessionId);

        foreach (var (obsId, commitPos) in gateCache.OpenUnknownMcpObservations)
        {
            if (commitPos > authAckPos)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Side-effect dispatch blocked: unacknowledged Unknown MCP image-observation '{obsId}' requires inspection.");
        }
    }

    private static void VerifyToolCallProjectionsMatchEvents(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var authToolEvents = ReadAuthoritativeToolEventSummaries(connection, tx, sessionId);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT run_id, invocation_id, side_effects, outcome, last_outcome_commit_position
            FROM tool_call
            WHERE session_id = $sid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var runId   = reader.GetString(0);
            var invId   = reader.GetString(1);
            var se      = reader.GetInt32(2) == 1;
            var outcome = reader.GetString(3);
            var lastPos = reader.GetInt64(4);

            if (string.Equals(outcome, "Corrupted", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Side-effect dispatch blocked: session '{sessionId}' contains a Corrupted tool call '{invId}'.");

            if (!authToolEvents.TryGetValue((runId, invId), out var auth) ||
                !string.Equals(auth.LatestOutcomeAfter, outcome, StringComparison.Ordinal) ||
                lastPos != auth.LatestCommitPosition ||
                (auth.SawPrepared && se != auth.PreparedSideEffects) ||
                (!auth.SawPrepared && se) ||
                (se && string.Equals(outcome, "ConfirmedResult", StringComparison.Ordinal) && !auth.SawIntentCommitted))
            {
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Side-effect dispatch blocked: tool_call projection for ({runId}, {invId}) diverged from authoritative tool_call_event history.");
            }
        }
    }

    private static Dictionary<string, long> LoadOpenUnknownMcpObservationsMap(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var openUnknown = new Dictionary<string, long>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT commit_position, payload_json
            FROM session_control_event
            WHERE session_id = $sid AND event_kind = 'image-observation'
            ORDER BY commit_position ASC, event_index ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var cPos = reader.GetInt64(0);
            using var doc = JsonDocument.Parse(reader.GetString(1));
            var root = doc.RootElement;
            var obsId = root.GetProperty("observationId").GetString() ?? string.Empty;
            var state = root.GetProperty("state").GetString() ?? string.Empty;
            if (string.Equals(state, "Unknown", StringComparison.Ordinal))
                openUnknown[obsId] = cPos;
            else
                openUnknown.Remove(obsId);
        }
        return openUnknown;
    }

    private static void VerifyAndOptionallyAdvanceCompleteBoundary(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, int proposedBoundary,
        bool requireAllRunToolsSettled, int? activeRunUnsettledCount, ref SessionRowState sessionState,
        SessionGateCache gateCache)
    {
        var nextProtoIdx = ReadNextProtocolIndex(connection, tx, sessionId);
        if (proposedBoundary < sessionState.CompleteProtocolBoundary || proposedBoundary > nextProtoIdx)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invalid CompleteProtocolBoundary {proposedBoundary}: must lie within [{sessionState.CompleteProtocolBoundary}, {nextProtoIdx}].");

        if (proposedBoundary > sessionState.CompleteProtocolBoundary)
        {
            var tailAtProposed = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary,
                                                         gateCache, exclusiveUpperProtocolIndex : proposedBoundary);
            if (tailAtProposed.RemainingOpenCallIds.Count > 0)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"CompleteProtocolBoundary {proposedBoundary} falls inside an unpaired tool call group ({tailAtProposed.RemainingOpenCallIds.Count} call(s) still open).");

            if (requireAllRunToolsSettled && sessionState.ActiveRunId is not null)
            {
                var unsettled = activeRunUnsettledCount ?? 0;
                if (unsettled > 0)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.IdentityOrOwnershipConflict,
                        $"Cannot advance CompleteProtocolBoundary to {proposedBoundary} while {unsettled} tool invocation(s) in run '{sessionState.ActiveRunId}' are not Settled.");
            }

            UpdateCompleteProtocolBoundary(connection, tx, sessionId, proposedBoundary, ref sessionState);
        }
    }

    private static void InsertControlEvent(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, int evIdx,
        string eventId, string eventKind, string payloadJson)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO session_control_event (
                session_id, commit_position, event_index, event_id, event_kind, revision, payload_json
            ) VALUES ($sid, $pos, $eidx, $eid, $kind, NULL, $payload);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$pos", pos);
        cmd.Parameters.AddWithValue("$eidx", evIdx);
        cmd.Parameters.AddWithValue("$eid", eventId);
        cmd.Parameters.AddWithValue("$kind", eventKind);
        cmd.Parameters.AddWithValue("$payload", payloadJson);
        cmd.ExecuteNonQuery();
    }

    private static void InsertToolDeclarationPart(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string messageId,
        int partIndex, string runId, string invocationId, string callId, string toolName)
    {
        using var declCmd = connection.CreateCommand();
        declCmd.Transaction = tx;
        declCmd.CommandText = """
            INSERT INTO protocol_message_part (
                session_id, message_id, part_index, part_kind, run_id, invocation_id, tool_call_id, tool_name
            ) VALUES ($sid, $mid, $pidx, 'tool_call_declaration', $rid, $iid, $cid, $tname);
            """;
        declCmd.Parameters.AddWithValue("$sid", sessionId);
        declCmd.Parameters.AddWithValue("$mid", messageId);
        declCmd.Parameters.AddWithValue("$pidx", partIndex);
        declCmd.Parameters.AddWithValue("$rid", runId);
        declCmd.Parameters.AddWithValue("$iid", invocationId);
        declCmd.Parameters.AddWithValue("$cid", callId);
        declCmd.Parameters.AddWithValue("$tname", toolName);
        declCmd.ExecuteNonQuery();
    }

    private static void UpdateCompleteProtocolBoundary(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, int newBoundary, ref SessionRowState sessionState)
    {
        if (newBoundary < sessionState.CompleteProtocolBoundary)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"CompleteProtocolBoundary cannot move backward ({newBoundary} < {sessionState.CompleteProtocolBoundary}).");

        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE session SET complete_protocol_boundary = $bound WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$bound", newBoundary);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
        sessionState = sessionState with { CompleteProtocolBoundary = newBoundary };
    }

    private static void SetActiveRunId(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string? activeRunId, ref SessionRowState sessionState)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE session SET active_run_id = $rid WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$rid", (object?)activeRunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
        sessionState = sessionState with { ActiveRunId = activeRunId };
    }

    private static void RequireActiveRunBelongsToTurn(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string turnId, string runId,
        SessionRowState sessionState)
    {
        if (!string.Equals(sessionState.ActiveRunId, runId, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Run '{runId}' is not the active run of session '{sessionId}' (active='{sessionState.ActiveRunId ?? "(none)"}').");

        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM session_run
            WHERE session_id = $sid AND turn_id = $tid AND run_id = $rid
              AND status IS NULL AND is_detached_by_recovery = 0
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$tid", turnId);
        cmd.Parameters.AddWithValue("$rid", runId);
        if (cmd.ExecuteScalar() is null)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Run '{runId}' does not belong to turn '{turnId}' or is no longer open.");
    }

    private static void VerifyToolOwnership(ToolCallRow tc, string turnId, string callId, string toolName)
    {
        VerifyToolTurn(tc, turnId);
        if (!string.Equals(tc.CallId, callId, StringComparison.Ordinal) ||
            !string.Equals(tc.ToolName, toolName, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Conflicting tool identity for invocation '{tc.InvocationId}': expected ({tc.CallId}, {tc.ToolName}), got ({callId}, {toolName}).");
    }

    private static void VerifyToolTurn(ToolCallRow tc, string turnId)
    {
        if (!string.Equals(tc.TurnId, turnId, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invocation '{tc.InvocationId}' belongs to turn '{tc.TurnId}', not '{turnId}'.");
    }

    private static string LookupToolCallByPrimaryKey(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId,
        string invocationId, string expectedCallId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT call_id, tool_name
            FROM tool_call
            WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$rid", runId);
        cmd.Parameters.AddWithValue("$iid", invocationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Protocol message declares invocation '{invocationId}' which does not exist in tool_call for run '{runId}'.");

        var actualCallId = reader.GetString(0);
        if (!string.Equals(actualCallId, expectedCallId, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invocation '{invocationId}' has call_id '{actualCallId}', not '{expectedCallId}'.");

        return reader.GetString(1);
    }

    private static (string InvocationId, string ToolName) LookupUniqueToolCallByCallId(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId, string callId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT invocation_id, tool_name
            FROM tool_call
            WHERE session_id = $sid AND run_id = $rid AND call_id = $cid
            LIMIT 2;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$rid", runId);
        cmd.Parameters.AddWithValue("$cid", callId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Protocol message declares tool call_id '{callId}' which has not been declared in tool_call for run '{runId}'.");

        var invId    = reader.GetString(0);
        var toolName = reader.GetString(1);
        if (reader.Read())
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Ambiguous call_id '{callId}' appears multiple times in run '{runId}'; pass explicit DeclaredTools with InvocationId.");

        return (invId, toolName);
    }

    private static bool TurnExists(SqliteConnection connection, SqliteTransaction tx, string sessionId, string turnId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM session_turn WHERE session_id = $sid AND turn_id = $tid LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$tid", turnId);
        return cmd.ExecuteScalar() is not null;
    }

    private static bool RunExists(SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM session_run WHERE session_id = $sid AND run_id = $rid LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$rid", runId);
        return cmd.ExecuteScalar() is not null;
    }

    private static int ReadNextRunOrder(SqliteConnection connection, SqliteTransaction tx, string sessionId, string turnId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(run_order) + 1, 0) FROM session_run WHERE session_id = $sid AND turn_id = $tid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$tid", turnId);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static OpenProtocolTail InspectOpenProtocolTail(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, int completeBoundary,
        SessionGateCache? gateCache = null, int? exclusiveUpperProtocolIndex = null)
    {
        List<(long RecoveryCommitPos, int RewoundBoundary)> recoveryWindows;
        if (gateCache is not null)
        {
            gateCache.RecoveryWindows ??= ReadRecoveryWindows(connection, tx, sessionId);
            recoveryWindows = gateCache.RecoveryWindows;
        }
        else
        {
            recoveryWindows = ReadRecoveryWindows(connection, tx, sessionId);
        }
        var openDeclared    = new HashSet<string>(StringComparer.Ordinal);
        var answered        = new HashSet<string>(StringComparer.Ordinal);
        var callToInv       = new Dictionary<string, string>(StringComparer.Ordinal);
        string? openRunId   = null;
        var activeMsgCount  = 0;

        using (var msgCmd = connection.CreateCommand())
        {
            msgCmd.Transaction = tx;
            msgCmd.CommandText = exclusiveUpperProtocolIndex is null
                ? """
                  SELECT message_id, protocol_index, run_id, role, tool_call_id, created_commit_pos
                  FROM protocol_message
                  WHERE session_id = $sid AND protocol_index >= $bound
                  ORDER BY protocol_index ASC;
                  """
                : """
                  SELECT message_id, protocol_index, run_id, role, tool_call_id, created_commit_pos
                  FROM protocol_message
                  WHERE session_id = $sid AND protocol_index >= $bound AND protocol_index < $upper
                  ORDER BY protocol_index ASC;
                  """;
            msgCmd.Parameters.AddWithValue("$sid", sessionId);
            msgCmd.Parameters.AddWithValue("$bound", completeBoundary);
            if (exclusiveUpperProtocolIndex is not null)
                msgCmd.Parameters.AddWithValue("$upper", exclusiveUpperProtocolIndex.Value);

            var activeAssistants = new List<string>();
            using (var reader = msgCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var mid       = reader.GetString(0);
                    var pIdx      = reader.GetInt32(1);
                    var rId       = reader.IsDBNull(2) ? null : reader.GetString(2);
                    var role      = reader.GetString(3);
                    var tcid      = reader.IsDBNull(4) ? null : reader.GetString(4);
                    var commitPos = reader.GetInt64(5);

                    if (IsRewoundByRecovery(commitPos, pIdx, recoveryWindows)) continue;
                    activeMsgCount++;

                    if (role == "Assistant")
                    {
                        activeAssistants.Add(mid);
                        openRunId = rId;
                    }
                    else if (role == "Tool" && tcid is not null)
                    {
                        answered.Add(tcid);
                    }
                }
            }

            foreach (var mid in activeAssistants)
            {
                using var partCmd = connection.CreateCommand();
                partCmd.Transaction = tx;
                partCmd.CommandText = """
                    SELECT tool_call_id, invocation_id
                    FROM protocol_message_part
                    WHERE session_id = $sid AND message_id = $mid
                      AND part_kind = 'tool_call_declaration'
                      AND tool_call_id IS NOT NULL;
                    """;
                partCmd.Parameters.AddWithValue("$sid", sessionId);
                partCmd.Parameters.AddWithValue("$mid", mid);
                using var partReader = partCmd.ExecuteReader();
                while (partReader.Read())
                {
                    var cid = partReader.GetString(0);
                    openDeclared.Add(cid);
                    if (!partReader.IsDBNull(1))
                        callToInv[cid] = partReader.GetString(1);
                }
            }
        }

        var remaining = new HashSet<string>(openDeclared, StringComparer.Ordinal);
        remaining.ExceptWith(answered);
        return new OpenProtocolTail(openDeclared, answered, remaining, callToInv, openRunId, activeMsgCount);
    }

    private static List<(long RecoveryCommitPos, int RewoundBoundary)> ReadRecoveryWindows(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var list = new List<(long, int)>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT commit_position, payload_json
            FROM session_control_event
            WHERE session_id = $sid AND event_kind = 'audit'
            ORDER BY commit_position ASC, event_index ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var cPos = reader.GetInt64(0);
            var json = reader.GetString(1);
            if (!json.Contains("session.recovered", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("event", out var ev) && ev.GetString() == "session.recovered" &&
                root.TryGetProperty("rewoundBoundary", out var rb) &&
                int.TryParse(rb.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bound))
            {
                list.Add((cPos, bound));
            }
        }

        return list;
    }

    private static bool IsRewoundByRecovery(
        long createdCommitPos, int protocolIndex, List<(long RecoveryCommitPos, int RewoundBoundary)> windows)
    {
        foreach (var (recPos, bound) in windows)
            if (recPos > createdCommitPos && protocolIndex >= bound)
                return true;
        return false;
    }

    private sealed record OpenProtocolTail(
        HashSet<string>            OpenDeclaredCallIds,
        HashSet<string>            AnsweredCallIds,
        HashSet<string>            RemainingOpenCallIds,
        Dictionary<string, string> CallIdToInvocationId,
        string?                    OpenGroupRunId,
        int                        ActiveTailMessageCount);
}
