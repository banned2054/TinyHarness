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

        // User 娑堟伅澶╃劧鏋勬垚瀹屾暣鍗忚杈圭晫銆?        UpdateCompleteProtocolBoundary(connection, tx, sessionId, f.ProtocolIndex + 1, ref sessionState);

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

        // 鑻ュ墠涓€ Run 鐣欐湁鏈棴鍚堝崗璁伐鍏风粍锛屽繀椤诲厛鏄惧紡鎵ц RecoverSession锛屼弗绂佽法 Run 鐩存帴鍚姩鏂?Run銆?        var openTail = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache);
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

                    // 鐩存帴璧?(session_id, run_id, invocation_id) 涓婚敭 O(log N) 鐐规煡骞舵牳楠?call_id 涓€鑷淬€?                    var toolName = LookupToolCallByPrimaryKey(connection, tx, sessionId, f.RunId!, decl.InvocationId, decl.CallId);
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

        // 鍚屾壒鍦ㄦ仮澶嶄箣鍓嶆柊鍐欑殑鍗忚娑堟伅锛坈reated_commit_pos == pos 涓?protocol_index >= RewoundToProtocolBoundary锛?        // 涓嶄細琚?created_commit_pos < pos 鐨勬仮澶嶇獥鍙ｅ洖閫€锛屾嫆缁濊繖绉嶆涔夌粍鍚堛€?        using (var sameBatchTailCmd = connection.CreateCommand())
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

            // 鑴辩鎮┖娲诲姩 Run 浣嗙粷涓嶈ˉ閫?status 缁堟€併€?            using var detachCmd = connection.CreateCommand();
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

        // 涓嶇墿鐞嗗垹闄?protocol_message锛屼互瀹屾暣淇濈暀 batch_event_slot 1:1 涓嶅彲鍙樹簨瀹炰笌鍘嗗彶 CommitId 骞傜瓑閲嶆斁锛?        // 閫氳繃 session.recovered 鎺у埗浜嬩欢灏?created_commit_pos < pos 涓?protocol_index >= rewoundBoundary 鐨勫熬閮ㄩ€昏緫鍥為€€銆?        var evIdx = nextEventIndex++;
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

        // 鏍搁獙鍚?ObservationId 鐨勮韩浠戒笉鍙彉鎬т笌 Unknown -> Completed | NotDispatched 鍗曞悜鐘舵€佹満銆?        var existing = ReadLatestMcpObservationById(connection, tx, sessionId, obs.ObservationId);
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
}
