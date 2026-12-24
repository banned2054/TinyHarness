using Microsoft.Data.Sqlite;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal sealed partial class SessionContentIncrementalStore
{
    private static void VerifySessionCommitHeadMatchesLedger(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        long headPos;
        using (var headCmd = connection.CreateCommand())
        {
            headCmd.Transaction = tx;
            headCmd.CommandText = "SELECT last_commit_position, typeof(last_commit_position) FROM session WHERE session_id = $sid;";
            headCmd.Parameters.AddWithValue("$sid", sessionId);
            using var reader = headCmd.ExecuteReader();
            if (!reader.Read())
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       $"Session '{sessionId}' does not exist.");
            if (!string.Equals(reader.GetString(1), "integer", StringComparison.Ordinal))
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       "session.last_commit_position is not an integer.");
            headPos = reader.GetInt64(0);
        }

        long maxLedgerPos;
        long ledgerCount;
        using (var ledgerCmd = connection.CreateCommand())
        {
            ledgerCmd.Transaction = tx;
            ledgerCmd.CommandText = """
                SELECT COALESCE(MAX(commit_position), 0), COUNT(*)
                FROM commit_batch
                WHERE session_id = $sid;
                """;
            ledgerCmd.Parameters.AddWithValue("$sid", sessionId);
            using var reader = ledgerCmd.ExecuteReader();
            reader.Read();
            maxLedgerPos = reader.GetInt64(0);
            ledgerCount  = reader.GetInt64(1);
        }

        if (headPos != maxLedgerPos || maxLedgerPos != ledgerCount)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Session '{sessionId}' commit head drift: session.last_commit_position={headPos}, ledgerMax={maxLedgerPos}, ledgerCount={ledgerCount}.");
    }

    private static SessionRowState ReadSessionRow(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT workspace_root, initial_model_id, last_commit_position,
                   complete_protocol_boundary, acknowledged_through_commit_position, active_run_id
            FROM session
            WHERE session_id = $sid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Session '{sessionId}' does not exist.");

        return new SessionRowState(
            sessionId,
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetInt32(3),
            reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    private static long ReadAuthoritativeAckPosition(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COALESCE(MAX(acknowledged_through_commit_position), 0)
            FROM inspection_acknowledgement
            WHERE session_id = $sid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static ToolCallRow ReadToolCallRow(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId, string invocationId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT turn_id, call_id, tool_name, capability, side_effects, display_entry_id,
                   lifecycle, outcome, authorization_status, has_durable_intent,
                   requires_mcp_image_observation_intent, has_mcp_image_observation_intent, row_version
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
                $"Unknown tool invocation ({sessionId}, {runId}, {invocationId}).");

        return new ToolCallRow(
            invocationId,
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt32(4) == 1,
            reader.GetString(5),
            Enum.Parse<SessionContentToolLifecycle>(reader.GetString(6)),
            Enum.Parse<SessionContentToolOutcome>(reader.GetString(7)),
            Enum.Parse<SessionContentAuthorizationStatus>(reader.GetString(8)),
            reader.GetInt32(9) == 1,
            reader.GetInt32(10) == 1,
            reader.GetInt32(11) == 1,
            reader.GetInt64(12));
    }

    private static IReadOnlyList<SessionContentRunSnapshot> ReadRunSnapshots(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var list = new List<SessionContentRunSnapshot>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT turn_id, run_id, run_order, status, is_detached_by_recovery, steps, tool_executions,
                   started_commit_pos, finished_commit_pos
            FROM session_run
            WHERE session_id = $sid
            ORDER BY started_commit_pos ASC, run_order ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new SessionContentRunSnapshot(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt32(4) == 1,
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8)));
        }

        return list;
    }

    private static Dictionary<(string RunId, string InvocationId), List<SessionContentPatchFileInput>>
        ReadPatchFilesByInvocation(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var map = new Dictionary<(string, string), List<SessionContentPatchFileInput>>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT f.run_id, f.invocation_id, f.target_path, f.operation, f.patch_state, f.diff_content_id
            FROM tool_patch_file f
            WHERE f.session_id = $sid
            ORDER BY f.run_id, f.invocation_id, f.file_index ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = (reader.GetString(0), reader.GetString(1));
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            var opStr = reader.GetString(3);
            var op = opStr switch
            {
                "create" => SessionContentPatchOperation.Create,
                "modify" => SessionContentPatchOperation.Modify,
                "delete" => SessionContentPatchOperation.Delete,
                "rename" => SessionContentPatchOperation.Rename,
                _        => throw new SessionContentStoreException(
                                SessionContentErrorCategory.DataCorruption,
                                $"Unknown tool_patch_file.operation value '{opStr}'.")
            };
            var stateStr = reader.GetString(4);
            var state = stateStr switch
            {
                "confirmed" => SessionContentPatchFileState.Confirmed,
                "unknown"   => SessionContentPatchFileState.Unknown,
                _           => throw new SessionContentStoreException(
                                   SessionContentErrorCategory.DataCorruption,
                                   $"Unknown tool_patch_file.patch_state value '{stateStr}'.")
            };
            string? diffText = null;
            if (!reader.IsDBNull(5))
            {
                var diffCid = reader.GetString(5);
                var blob = SessionContentBlobStore.Read(
                    connection, tx, sessionId, new SessionContentBlobRef(sessionId, diffCid));
                if (blob is null)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Missing content_blob '{diffCid}' referenced by tool_patch_file.");
                diffText = blob.BodyText;
            }
            list.Add(new SessionContentPatchFileInput(reader.GetString(2), op, state, diffText));
        }

        return map;
    }

    private sealed record AuthoritativeToolEventSummary(
        string LatestEventKind,
        string LatestOutcomeAfter,
        bool   SawIntentCommitted,
        bool   SawPrepared,
        bool   PreparedSideEffects,
        long   LatestCommitPosition);

    private static Dictionary<(string RunId, string InvocationId), AuthoritativeToolEventSummary>
        ReadAuthoritativeToolEventSummaries(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var map = new Dictionary<(string, string), AuthoritativeToolEventSummary>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT run_id, invocation_id, event_kind, outcome_after, commit_position, payload_json
            FROM tool_call_event
            WHERE session_id = $sid
            ORDER BY commit_position ASC, event_index ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key  = (reader.GetString(0), reader.GetString(1));
            var kind = reader.GetString(2);
            var outc = reader.GetString(3);
            var cPos = reader.GetInt64(4);
            var hasPrev = map.TryGetValue(key, out var prev);
            var sawIntent = (hasPrev && prev!.SawIntentCommitted) ||
                            string.Equals(kind, "IntentCommitted", StringComparison.Ordinal);
            var sawPrepared = hasPrev && prev!.SawPrepared;
            var preparedSe  = hasPrev && prev!.PreparedSideEffects;
            if (string.Equals(kind, "Prepared", StringComparison.Ordinal))
            {
                sawPrepared = true;
                using var doc = JsonDocument.Parse(reader.GetString(5));
                if (doc.RootElement.TryGetProperty("sideEffects", out var seEl))
                    preparedSe = string.Equals(seEl.GetString(), "true", StringComparison.Ordinal);
            }

            map[key] = new AuthoritativeToolEventSummary(kind, outc, sawIntent, sawPrepared, preparedSe, cPos);
        }

        return map;
    }

    private static IReadOnlyList<SessionContentToolCallSnapshot> ReadToolCallSnapshots(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long ackThroughPos,
        Dictionary<(string RunId, string InvocationId), List<SessionContentPatchFileInput>> patches,
        Dictionary<(string RunId, string InvocationId), AuthoritativeToolEventSummary> authToolEvents)
    {
        var list = new List<SessionContentToolCallSnapshot>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT turn_id, run_id, invocation_id, call_id, declaration_ordinal, round_index,
                   tool_name, capability, side_effects, display_entry_id,
                   lifecycle, outcome, business_succeeded, authorization_status,
                   has_durable_intent, requires_mcp_image_observation_intent, has_mcp_image_observation_intent,
                   not_started_reason, preparation_error, pending_inspection_reason,
                   arguments_content_id, protocol_result_content_id, ui_result_content_id,
                   stdout_content_id, stderr_content_id, last_outcome_commit_position, row_version
            FROM tool_call
            WHERE session_id = $sid
            ORDER BY run_id ASC, declaration_ordinal ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var runId     = reader.GetString(1);
            var invId     = reader.GetString(2);
            var se        = reader.GetInt32(8) == 1;
            var lifecycle = Enum.Parse<SessionContentToolLifecycle>(reader.GetString(10));
            var outcome   = Enum.Parse<SessionContentToolOutcome>(reader.GetString(11));
            var lastPos   = reader.GetInt64(25);

            // 反洗白交叉核验：tool_call 可变投影必须与不可变 tool_call_event 权威轨迹一致（含 outcome、side_effects、last_outcome_commit_position 与意图），冲突即升级为 Corrupted。
            if (!authToolEvents.TryGetValue((runId, invId), out var auth) ||
                !string.Equals(auth.LatestOutcomeAfter, outcome.ToString(), StringComparison.Ordinal) ||
                lastPos != auth.LatestCommitPosition ||
                (auth.SawPrepared && se != auth.PreparedSideEffects) ||
                (!auth.SawPrepared && se) ||
                (se && outcome == SessionContentToolOutcome.ConfirmedResult && !auth.SawIntentCommitted))
            {
                outcome = SessionContentToolOutcome.Corrupted;
            }

            var reqInsp   = outcome == SessionContentToolOutcome.Corrupted ||
                            (se && outcome == SessionContentToolOutcome.UnknownResult && lastPos > ackThroughPos);
            var callPatch = patches.TryGetValue((runId, invId), out var pf) ? (IReadOnlyList<SessionContentPatchFileInput>)pf : [];

            list.Add(new SessionContentToolCallSnapshot(
                reader.GetString(0),
                runId,
                invId,
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                se,
                reader.GetString(9),
                lifecycle,
                outcome,
                reader.IsDBNull(12) ? null : reader.GetInt32(12) == 1,
                Enum.Parse<SessionContentAuthorizationStatus>(reader.GetString(13)),
                reader.GetInt32(14) == 1,
                reader.GetInt32(15) == 1,
                reader.GetInt32(16) == 1,
                reader.IsDBNull(17) ? null : reader.GetString(17),
                reader.IsDBNull(18) ? null : reader.GetString(18),
                reader.IsDBNull(19) ? null : reader.GetString(19),
                reader.IsDBNull(20) ? null : reader.GetString(20),
                reader.IsDBNull(21) ? null : reader.GetString(21),
                reader.IsDBNull(22) ? null : reader.GetString(22),
                reader.IsDBNull(23) ? null : reader.GetString(23),
                reader.IsDBNull(24) ? null : reader.GetString(24),
                lastPos,
                reader.GetInt64(26),
                reqInsp,
                callPatch));
        }

        return list;
    }

    private sealed record McpObservationRow(string ObservationId, string Key, string State, string? RunId, string? InvocationId, long CommitPos);

    private static McpObservationRow? ReadLatestMcpObservationById(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string observationId)
    {
        McpObservationRow? latest = null;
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
            var json = reader.GetString(1);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("observationId", out var idEl) ||
                !string.Equals(idEl.GetString(), observationId, StringComparison.Ordinal))
                continue;

            var key   = root.GetProperty("key").GetString() ?? string.Empty;
            var state = root.GetProperty("state").GetString() ?? string.Empty;
            var rId   = root.TryGetProperty("runId", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
            var iId   = root.TryGetProperty("invocationId", out var iEl) && iEl.ValueKind == JsonValueKind.String ? iEl.GetString() : null;
            latest = new McpObservationRow(observationId, key, state, rId, iId, cPos);
        }

        return latest;
    }

    private static string? FindMcpIntentObservationIdForInvocation(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId, string invocationId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT payload_json
            FROM session_control_event
            WHERE session_id = $sid AND event_kind = 'image-observation'
            ORDER BY commit_position ASC, event_index ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            using var doc = JsonDocument.Parse(reader.GetString(0));
            var root = doc.RootElement;
            var rId = root.TryGetProperty("runId", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
            var iId = root.TryGetProperty("invocationId", out var iEl) && iEl.ValueKind == JsonValueKind.String ? iEl.GetString() : null;
            if (string.Equals(rId, runId, StringComparison.Ordinal) &&
                string.Equals(iId, invocationId, StringComparison.Ordinal))
                return root.GetProperty("observationId").GetString();
        }

        return null;
    }

    private static IReadOnlyList<string> ReadUnacknowledgedHostMcpObservations(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long ackThroughPos) =>
        ReadUnacknowledgedMcpObservationsCore(connection, tx, sessionId, ackThroughPos, hostOnly : true);

    private static IReadOnlyList<string> ReadUnacknowledgedAnyMcpObservations(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long ackThroughPos) =>
        ReadUnacknowledgedMcpObservationsCore(connection, tx, sessionId, ackThroughPos, hostOnly : false);

    private static IReadOnlyList<string> ReadUnacknowledgedMcpObservationsCore(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long ackThroughPos, bool hostOnly)
    {
        var latestByObsId = new Dictionary<string, (string State, long CommitPos)>(StringComparer.Ordinal);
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
            var json = reader.GetString(1);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (hostOnly &&
                root.TryGetProperty("invocationId", out var invEl) &&
                invEl.ValueKind == JsonValueKind.String &&
                !string.IsNullOrEmpty(invEl.GetString()))
                continue;

            var obsId = root.GetProperty("observationId").GetString() ?? string.Empty;
            var state = root.GetProperty("state").GetString() ?? string.Empty;
            latestByObsId[obsId] = (state, cPos);
        }

        return latestByObsId
              .Where(kv => string.Equals(kv.Value.State, "Unknown", StringComparison.Ordinal) && kv.Value.CommitPos > ackThroughPos)
              .Select(kv => kv.Key)
              .OrderBy(k => k, StringComparer.Ordinal)
              .ToArray();
    }

    private static int CountActiveProtocolMessages(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var windows = ReadRecoveryWindows(connection, tx, sessionId);
        if (windows.Count == 0)
            return (int)CountRows(connection, tx, "protocol_message", sessionId);

        var count = 0;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT protocol_index, created_commit_pos FROM protocol_message WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (!IsRewoundByRecovery(reader.GetInt64(1), reader.GetInt32(0), windows))
                count++;
        return count;
    }

    private static SessionContentBatchRequest FreezeRequestSnapshot(SessionContentBatchRequest request)
    {
        var frozenFacts = new SessionContentFact[request.Facts.Count];
        for (var i = 0; i < request.Facts.Count; i++)
        {
            frozenFacts[i] = request.Facts[i] switch
            {
                SettleToolConfirmedResultFact f when f.PatchFiles is not null =>
                    f with { PatchFiles = f.PatchFiles.ToArray() },
                SettleToolUnknownResultFact f when f.PatchFiles is not null =>
                    f with { PatchFiles = f.PatchFiles.ToArray() },
                AppendProtocolMessageFact f =>
                    f with
                    {
                        DeclaredToolCallIds = f.DeclaredToolCallIds?.ToArray(),
                        DeclaredTools = f.DeclaredTools?.ToArray()
                    },
                var other => other
            };
        }

        return request with { Facts = frozenFacts };
    }

    private static int CountAuthoritativeSlots(IReadOnlyList<SessionContentFact> facts)
    {
        var count = 0;
        foreach (var fact in facts)
        {
            count += fact switch
            {
                StartTurnWithUserMessageFact      => 1,
                StartRunFact                      => 0,
                DeclareToolCallFact               => 1,
                PrepareToolCallFact               => 1,
                FailToolPreparationFact           => 1,
                AuthorizeToolCallFact             => 1,
                CommitExecutionIntentFact f       => f.McpImageObservationIntent is not null ? 2 : 1,
                SettleToolKnownNotStartedFact f   => f.McpObservationTerminal is not null ? 2 : 1,
                SettleToolConfirmedResultFact f   => f.McpObservationTerminal is not null ? 2 : 1,
                SettleToolUnknownResultFact f     => f.McpObservationTerminal is not null ? 2 : 1,
                AppendProtocolMessageFact         => 1,
                FinishRunFact f                   => f.CompletionAuditEventId is not null ? 1 : 0,
                RecoverSessionFact                => 1,
                AcknowledgeInspectionFact         => 1,
                RecordHostMcpImageObservationFact => 1,
                _                                 => 0
            };
        }

        return count;
    }

    private static string BuildCanonicalBatchPayload(SessionContentBatchRequest request)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(hash, CanonicalBatchDomain);
        AppendField(hash, request.SessionId);
        AppendField(hash, request.ExpectedParentPosition?.ToString(CultureInfo.InvariantCulture) ?? "<any>");
        AppendField(hash, request.Facts.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var fact in request.Facts)
        {
            AppendField(hash, fact.GetType().Name);
            switch (fact)
            {
                case StartTurnWithUserMessageFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.TurnOrder.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.UserText);
                    AppendField(hash, f.MessageId);
                    AppendField(hash, f.ProtocolIndex.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.DisplayEntryId);
                    AppendField(hash, f.EventId);
                    AppendNullableField(hash, f.InitialRunId);
                    AppendNullableField(hash, f.InitialRunOrder?.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(hash, f.InitialModelSelectionRevision?.ToString(CultureInfo.InvariantCulture));
                    break;
                case StartRunFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.RunOrder.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(hash, f.ModelSelectionRevision?.ToString(CultureInfo.InvariantCulture));
                    break;
                case DeclareToolCallFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.InvocationId);
                    AppendField(hash, f.CallId);
                    AppendField(hash, f.DeclarationOrdinal.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.RoundIndex.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.ToolName);
                    AppendField(hash, f.DisplayEntryId);
                    AppendNullableField(hash, f.ArgumentsJson);
                    AppendField(hash, f.EventId);
                    break;
                case PrepareToolCallFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.InvocationId);
                    AppendField(hash, f.CallId);
                    AppendField(hash, f.ToolName);
                    AppendField(hash, f.Capability);
                    AppendField(hash, f.Summary);
                    AppendField(hash, f.RequiresMcpImageObservationIntent ? "1" : "0");
                    AppendField(hash, f.EventId);
                    break;
                case FailToolPreparationFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.InvocationId);
                    AppendField(hash, f.PreparationError);
                    AppendNullableField(hash, f.ProtocolExplanationText);
                    AppendField(hash, f.EventId);
                    break;
                case AuthorizeToolCallFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.InvocationId);
                    AppendField(hash, f.Status.ToString());
                    AppendField(hash, f.Outcome);
                    AppendNullableField(hash, f.DeniedReason);
                    AppendNullableField(hash, f.ProtocolExplanationText);
                    AppendField(hash, f.EventId);
                    break;
                case CommitExecutionIntentFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.InvocationId);
                    AppendField(hash, f.CallId);
                    AppendField(hash, f.ToolName);
                    AppendNullableField(hash, f.Capability);
                    AppendField(hash, f.CompleteProtocolBoundary.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.PendingInspectionReason);
                    AppendField(hash, f.EventId);
                    AppendMcpObservation(hash, f.McpImageObservationIntent, f.McpObservationEventId);
                    break;
                case SettleToolKnownNotStartedFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.InvocationId);
                    AppendField(hash, f.NotStartedReason);
                    AppendNullableField(hash, f.ProtocolExplanationText);
                    AppendField(hash, f.EventId);
                    AppendMcpObservation(hash, f.McpObservationTerminal, f.McpObservationEventId);
                    break;
                case SettleToolConfirmedResultFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.InvocationId);
                    AppendField(hash, f.Succeeded ? "1" : "0");
                    AppendNullableField(hash, f.ProtocolResultText);
                    AppendNullableField(hash, f.UiResultText);
                    AppendNullableField(hash, f.StdoutText);
                    AppendNullableField(hash, f.StderrText);
                    AppendNullableField(hash, f.ExitCode?.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.TimedOut ? "1" : "0");
                    AppendField(hash, f.OutputTruncated ? "1" : "0");
                    AppendPatchFiles(hash, f.PatchFiles);
                    AppendField(hash, f.EventId);
                    AppendMcpObservation(hash, f.McpObservationTerminal, f.McpObservationEventId);
                    break;
                case SettleToolUnknownResultFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.InvocationId);
                    AppendNullableField(hash, f.Succeeded is null ? null : (f.Succeeded.Value ? "1" : "0"));
                    AppendField(hash, f.ExecutionIncomplete ? "1" : "0");
                    AppendField(hash, f.OutputIncomplete ? "1" : "0");
                    AppendNullableField(hash, f.OutputWarning);
                    AppendField(hash, f.Reason);
                    AppendNullableField(hash, f.ProtocolResultText);
                    AppendNullableField(hash, f.UiResultText);
                    AppendNullableField(hash, f.StdoutText);
                    AppendNullableField(hash, f.StderrText);
                    AppendPatchFiles(hash, f.PatchFiles);
                    AppendField(hash, f.EventId);
                    AppendMcpObservation(hash, f.McpObservationTerminal, f.McpObservationEventId);
                    break;
                case AppendProtocolMessageFact f :
                    AppendNullableField(hash, f.RunId);
                    AppendField(hash, f.MessageId);
                    AppendField(hash, f.ProtocolIndex.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.Role);
                    AppendNullableField(hash, f.TextContent);
                    AppendNullableField(hash, f.ToolCallId);
                    AppendNullableField(hash, f.ToolName);
                    AppendField(hash, f.DeclaredToolCallIds is null ? "0" : f.DeclaredToolCallIds.Count.ToString(CultureInfo.InvariantCulture));
                    if (f.DeclaredToolCallIds is not null)
                        foreach (var id in f.DeclaredToolCallIds) AppendField(hash, id);
                    AppendField(hash, f.DeclaredTools is null ? "0" : f.DeclaredTools.Count.ToString(CultureInfo.InvariantCulture));
                    if (f.DeclaredTools is not null)
                        foreach (var dt in f.DeclaredTools)
                        {
                            AppendField(hash, dt.InvocationId);
                            AppendField(hash, dt.CallId);
                        }
                    AppendNullableField(hash, f.ToolInvocationId);
                    AppendNullableField(hash, f.TurnIdForTimeline);
                    AppendNullableField(hash, f.DisplayEntryId);
                    AppendNullableField(hash, f.TimelineEntryKind);
                    AppendField(hash, f.AdvanceCompleteBoundary ? "1" : "0");
                    AppendField(hash, f.EventId);
                    break;
                case FinishRunFact f :
                    AppendField(hash, f.TurnId);
                    AppendField(hash, f.RunId);
                    AppendField(hash, f.Status);
                    AppendNullableField(hash, f.ErrorRedacted);
                    AppendNullableField(hash, f.FinalMessageId);
                    AppendField(hash, f.Steps.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.ToolExecutions.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(hash, f.CompletionAuditEventId);
                    break;
                case RecoverSessionFact f :
                    AppendField(hash, f.PreviousRunId);
                    AppendField(hash, f.RewoundToProtocolBoundary.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.Reason);
                    AppendField(hash, f.EventId);
                    break;
                case AcknowledgeInspectionFact f :
                    AppendField(hash, f.AcknowledgementId);
                    AppendField(hash, f.AcknowledgedThroughCommitPosition.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.AcknowledgedUtcMs.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, f.EventId);
                    break;
                case RecordHostMcpImageObservationFact f :
                    AppendNullableField(hash, f.RunId);
                    AppendMcpObservation(hash, f.Observation, f.EventId);
                    break;
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void AppendMcpObservation(
        IncrementalHash hash, SessionContentMcpImageObservationFact? obs, string? eventId)
    {
        AppendField(hash, obs is null ? "0" : "1");
        AppendNullableField(hash, eventId);
        if (obs is null) return;
        AppendField(hash, obs.ObservationId);
        AppendField(hash, obs.Key);
        AppendField(hash, obs.State);
        AppendNullableField(hash, obs.OutputText);
        AppendNullableField(hash, obs.InputId);
        AppendNullableField(hash, obs.AttachmentId);
        AppendNullableField(hash, obs.Sha256);
    }

    private static void AppendPatchFiles(IncrementalHash hash, IReadOnlyList<SessionContentPatchFileInput>? files)
    {
        AppendField(hash, files is null ? "0" : files.Count.ToString(CultureInfo.InvariantCulture));
        if (files is null) return;
        foreach (var pf in files)
        {
            AppendField(hash, pf.TargetPath);
            AppendField(hash, pf.Operation.ToString());
            AppendField(hash, pf.State.ToString());
            AppendNullableField(hash, pf.DiffText);
        }
    }

    private static void AppendNullableField(IncrementalHash hash, string? value)
    {
        if (value is null)
        {
            AppendField(hash, "N");
            return;
        }
        AppendField(hash, "S");
        AppendField(hash, value);
    }

    private static void AppendField(IncrementalHash hash, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, bytes.Length);
        hash.AppendData(prefix);
        hash.AppendData(bytes);
    }

    private static string BuildSimpleJson(params string[] keyValuePairs)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            for (var i = 0; i + 1 < keyValuePairs.Length; i += 2)
                writer.WriteString(keyValuePairs[i], keyValuePairs[i + 1]);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string BuildMcpObservationJson(
        SessionContentMcpImageObservationFact obs, string? runId, string? invocationId)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("observationId", obs.ObservationId);
            writer.WriteString("key", obs.Key);
            writer.WriteString("state", obs.State);
            if (runId is not null) writer.WriteString("runId", runId);
            if (invocationId is not null) writer.WriteString("invocationId", invocationId);
            if (obs.OutputText is not null) writer.WriteString("outputText", obs.OutputText);
            if (obs.InputId is not null) writer.WriteString("inputId", obs.InputId);
            if (obs.AttachmentId is not null) writer.WriteString("attachmentId", obs.AttachmentId);
            if (obs.Sha256 is not null) writer.WriteString("sha256", obs.Sha256);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static int ReadNextTurnOrder(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(turn_order) + 1, 0) FROM session_turn WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static int ReadNextProtocolIndex(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(protocol_index) + 1, 0) FROM protocol_message WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static long CountRows(SqliteConnection connection, SqliteTransaction tx, string tableName, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT COUNT(*) FROM {tableName} WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void ValidateRequestShape(SessionContentBatchRequest request)
    {
        SessionContentBatchCommitter.ValidateSessionId(request.SessionId);
        if (string.IsNullOrWhiteSpace(request.CommitId) || request.CommitId.Length > 128)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Invalid CommitId '{request.CommitId}'.");
        if (request.Facts is null || request.Facts.Count == 0)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Batch request must contain at least one fact.");
    }
}
