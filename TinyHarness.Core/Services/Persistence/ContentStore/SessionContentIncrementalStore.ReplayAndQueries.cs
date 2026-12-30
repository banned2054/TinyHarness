using Microsoft.Data.Sqlite;
using System.Buffers;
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
        var cmd = SessionContentCommandCache.Rent(connection, tx, """
            SELECT workspace_root, initial_model_id, last_commit_position,
                   complete_protocol_boundary, acknowledged_through_commit_position, active_run_id
            FROM session
            WHERE session_id = $sid;
            """, "$sid");
        cmd[0] = sessionId;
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
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId, string invocationId,
        InTransactionWriteState? txState = null)
    {
        if (txState is not null && txState.TryGetToolCall(runId, invocationId, out var cached))
            return cached;

        var cmd = SessionContentCommandCache.Rent(connection, tx, """
            SELECT turn_id, call_id, tool_name, capability, side_effects, display_entry_id,
                   lifecycle, outcome, authorization_status, has_durable_intent,
                   requires_mcp_image_observation_intent, has_mcp_image_observation_intent, row_version
            FROM tool_call
            WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
            """, "$sid", "$rid", "$iid");
        cmd[0] = sessionId;
        cmd[1] = runId;
        cmd[2] = invocationId;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Unknown tool invocation ({sessionId}, {runId}, {invocationId}).");

        var row = new ToolCallRow(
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
        txState?.SetToolCall(runId, row);
        return row;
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

    internal sealed record AuthoritativeToolEventSummary(
        string LatestEventKind,
        string LatestOutcomeAfter,
        bool   SawIntentCommitted,
        bool   SawPrepared,
        bool   PreparedSideEffects,
        long   LatestCommitPosition);

    internal static Dictionary<(string RunId, string InvocationId), AuthoritativeToolEventSummary>
        ReadAuthoritativeToolEventSummaries(SqliteConnection connection, SqliteTransaction? tx, string sessionId)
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

    private sealed record McpObservationRow(
        string                                              ObservationId,
        string                                              Key,
        string                                              State,
        string?                                             RunId,
        string?                                             InvocationId,
        long                                                CommitPos,
        string?                                             InputId,
        string?                                             AttachmentId,
        string?                                             Sha256,
        IReadOnlyList<SessionContentMcpImageReferenceFact>? Images,
        string?                                             ToolCallId      = null,
        string?                                             McpInvocationId = null,
        string?                                             McpMapping      = null,
        string?                                             Profile         = null,
        string?                                             Model           = null,
        string?                                             Endpoint        = null,
        string?                                             Protocol        = null);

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
            var inId  = root.TryGetProperty("inputId", out var inEl) && inEl.ValueKind == JsonValueKind.String ? inEl.GetString() : null;
            var attId = root.TryGetProperty("attachmentId", out var attEl) && attEl.ValueKind == JsonValueKind.String ? attEl.GetString() : null;
            var sha   = root.TryGetProperty("sha256", out var shaEl) && shaEl.ValueKind == JsonValueKind.String ? shaEl.GetString() : null;
            IReadOnlyList<SessionContentMcpImageReferenceFact>? imgs = null;
            if (root.TryGetProperty("images", out var imgsEl) && imgsEl.ValueKind == JsonValueKind.Array)
            {
                var parsed = new List<SessionContentMcpImageReferenceFact>(imgsEl.GetArrayLength());
                foreach (var imgEl in imgsEl.EnumerateArray())
                {
                    var imgIn  = imgEl.TryGetProperty("inputId", out var e1) ? e1.GetString() ?? string.Empty : string.Empty;
                    var imgAtt = imgEl.TryGetProperty("attachmentId", out var e2) ? e2.GetString() ?? string.Empty : string.Empty;
                    var imgNum = imgEl.TryGetProperty("number", out var e3) && e3.TryGetInt32(out var n) ? n : 0;
                    var imgSha = imgEl.TryGetProperty("sha256", out var e4) ? e4.GetString() ?? string.Empty : string.Empty;
                    parsed.Add(new SessionContentMcpImageReferenceFact(imgIn, imgAtt, imgNum, imgSha));
                }

                imgs = parsed;
            }

            var toolCallId      = root.TryGetProperty("toolCallId", out var tcEl) && tcEl.ValueKind == JsonValueKind.String ? tcEl.GetString() : null;
            var mcpInvocationId = root.TryGetProperty("mcpInvocationId", out var miEl) && miEl.ValueKind == JsonValueKind.String ? miEl.GetString() : null;
            var mcpMapping      = root.TryGetProperty("mcpMapping", out var mmEl) && mmEl.ValueKind == JsonValueKind.String ? mmEl.GetString() : null;
            var profile         = root.TryGetProperty("profile", out var pfEl) && pfEl.ValueKind == JsonValueKind.String ? pfEl.GetString() : null;
            var model           = root.TryGetProperty("model", out var mdEl) && mdEl.ValueKind == JsonValueKind.String ? mdEl.GetString() : null;
            var endpoint        = root.TryGetProperty("endpoint", out var epEl) && epEl.ValueKind == JsonValueKind.String ? epEl.GetString() : null;
            var protocol        = root.TryGetProperty("protocol", out var ptEl) && ptEl.ValueKind == JsonValueKind.String ? ptEl.GetString() : null;

            latest = new McpObservationRow(
                observationId, key, state, rId, iId, cPos, inId, attId, sha, imgs,
                toolCallId, mcpInvocationId, mcpMapping, profile, model, endpoint, protocol);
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

    internal static IReadOnlyList<string> ReadUnacknowledgedHostMcpObservations(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, long ackThroughPos) =>
        ReadUnacknowledgedMcpObservationsCore(connection, tx, sessionId, ackThroughPos, hostOnly : true);

    private static IReadOnlyList<string> ReadUnacknowledgedAnyMcpObservations(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, long ackThroughPos) =>
        ReadUnacknowledgedMcpObservationsCore(connection, tx, sessionId, ackThroughPos, hostOnly : false);

    private static IReadOnlyList<string> ReadUnacknowledgedMcpObservationsCore(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, long ackThroughPos, bool hostOnly)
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
                CommitExecutionIntentFact f when f.McpImageObservationIntent?.Images is not null =>
                    f with { McpImageObservationIntent = FreezeMcpObservation(f.McpImageObservationIntent) },
                SettleToolKnownNotStartedFact f when f.McpObservationTerminal?.Images is not null =>
                    f with { McpObservationTerminal = FreezeMcpObservation(f.McpObservationTerminal) },
                SettleToolConfirmedResultFact f when f.PatchFiles is not null || f.McpObservationTerminal?.Images is not null =>
                    f with
                    {
                        PatchFiles             = f.PatchFiles?.ToArray(),
                        McpObservationTerminal = FreezeMcpObservation(f.McpObservationTerminal)
                    },
                SettleToolUnknownResultFact f when f.PatchFiles is not null || f.McpObservationTerminal?.Images is not null =>
                    f with
                    {
                        PatchFiles             = f.PatchFiles?.ToArray(),
                        McpObservationTerminal = FreezeMcpObservation(f.McpObservationTerminal)
                    },
                RecordHostMcpImageObservationFact f when f.Observation.Images is not null =>
                    f with { Observation = FreezeMcpObservation(f.Observation)! },
                AppendProtocolMessageFact f =>
                    f with
                    {
                        DeclaredToolCallIds = f.DeclaredToolCallIds?.ToArray(),
                        DeclaredTools       = f.DeclaredTools?.ToArray(),
                        TextItems           = f.TextItems?.ToArray(),
                        ReasoningParts      = f.ReasoningParts?.ToArray()
                    },
                StartTurnWithUserMessageFact f when f.ImageInput is not null =>
                    f with { ImageInput = f.ImageInput with { Attachments = f.ImageInput.Attachments.ToArray() } },
                RecordImageInputFact f =>
                    f with { ImageInput = f.ImageInput with { Attachments = f.ImageInput.Attachments.ToArray() } },
                RecordCompactionCheckpointFact f =>
                    f with { RetainedSpans = f.RetainedSpans.ToArray() },
                var other => other
            };
        }

        return request with { Facts = frozenFacts };
    }

    private static SessionContentMcpImageObservationFact? FreezeMcpObservation(
        SessionContentMcpImageObservationFact? obs) =>
        obs?.Images is null ? obs : obs with { Images = obs.Images.ToArray() };

    internal static int CountAuthoritativeSlots(IReadOnlyList<SessionContentFact> facts)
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
                RecordControlEventFact            => 1,
                RecordImageInputFact              => 0,
                RecordCompactionCheckpointFact f  => f.AuditEventId is not null ? 2 : 1,
                RecordModelRequestFact            => 1,
                _                                 => 0
            };
        }

        return count;
    }

    internal static string BuildCanonicalBatchPayload(SessionContentBatchRequest request)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        AppendField(buffer, CanonicalBatchDomain);
        AppendField(buffer, request.SessionId);
        AppendField(buffer, request.ExpectedParentPosition?.ToString(CultureInfo.InvariantCulture) ?? "<any>");
        AppendField(buffer, request.Facts.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var fact in request.Facts)
        {
            AppendField(buffer, fact.GetType().Name);
            switch (fact)
            {
                case StartTurnWithUserMessageFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.TurnOrder.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.UserText);
                    AppendField(buffer, f.MessageId);
                    AppendField(buffer, f.ProtocolIndex.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.DisplayEntryId);
                    AppendField(buffer, f.EventId);
                    AppendNullableField(buffer, f.InitialRunId);
                    AppendNullableField(buffer, f.InitialRunOrder?.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.InitialModelSelectionRevision?.ToString(CultureInfo.InvariantCulture));
                    AppendImageInput(buffer, f.ImageInput);
                    if (f.DeferProtocol) AppendField(buffer, "defer-image-protocol");
                    break;
                case StartRunFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.RunOrder.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.ModelSelectionRevision?.ToString(CultureInfo.InvariantCulture));
                    break;
                case DeclareToolCallFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.InvocationId);
                    AppendField(buffer, f.CallId);
                    AppendField(buffer, f.DeclarationOrdinal.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.RoundIndex.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.ToolName);
                    AppendField(buffer, f.DisplayEntryId);
                    AppendNullableField(buffer, f.ArgumentsJson);
                    AppendField(buffer, f.EventId);
                    if (f.Synthetic) AppendField(buffer, "synthetic");
                    break;
                case PrepareToolCallFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.InvocationId);
                    AppendField(buffer, f.CallId);
                    AppendField(buffer, f.ToolName);
                    AppendField(buffer, f.Capability);
                    AppendField(buffer, f.Summary);
                    AppendField(buffer, f.RequiresMcpImageObservationIntent ? "1" : "0");
                    AppendField(buffer, f.EventId);
                    if (f.ExecutionPolicy is not null) AppendField(buffer, f.ExecutionPolicy);
                    if (f.TargetPathsJson is not null)
                    {
                        AppendField(buffer, "targetPaths");
                        AppendField(buffer, f.TargetPathsJson);
                    }
                    break;
                case FailToolPreparationFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.InvocationId);
                    AppendField(buffer, f.PreparationError);
                    AppendNullableField(buffer, f.ProtocolExplanationText);
                    AppendField(buffer, f.EventId);
                    if (f.McpServerId is not null || f.McpOriginalToolName is not null)
                    {
                        AppendNullableField(buffer, f.McpServerId);
                        AppendNullableField(buffer, f.McpOriginalToolName);
                    }
                    break;
                case AuthorizeToolCallFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.InvocationId);
                    AppendField(buffer, f.Status.ToString());
                    AppendField(buffer, f.Outcome);
                    AppendNullableField(buffer, f.DeniedReason);
                    AppendNullableField(buffer, f.ProtocolExplanationText);
                    AppendField(buffer, f.EventId);
                    if (f.ExecutionPolicy is not null) AppendField(buffer, f.ExecutionPolicy);
                    break;
                case CommitExecutionIntentFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.InvocationId);
                    AppendField(buffer, f.CallId);
                    AppendField(buffer, f.ToolName);
                    AppendNullableField(buffer, f.Capability);
                    AppendField(buffer, f.CompleteProtocolBoundary.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.PendingInspectionReason);
                    AppendField(buffer, f.EventId);
                    AppendMcpObservation(buffer, f.McpImageObservationIntent, f.McpObservationEventId);
                    break;
                case SettleToolKnownNotStartedFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.InvocationId);
                    AppendField(buffer, f.NotStartedReason);
                    AppendNullableField(buffer, f.ProtocolExplanationText);
                    AppendField(buffer, f.EventId);
                    AppendMcpObservation(buffer, f.McpObservationTerminal, f.McpObservationEventId);
                    break;
                case SettleToolConfirmedResultFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.InvocationId);
                    AppendField(buffer, f.Succeeded ? "1" : "0");
                    AppendNullableField(buffer, f.ProtocolResultText);
                    AppendNullableField(buffer, f.UiResultText);
                    AppendNullableField(buffer, f.StdoutText);
                    AppendNullableField(buffer, f.StderrText);
                    AppendNullableField(buffer, f.ExitCode?.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.TimedOut ? "1" : "0");
                    AppendField(buffer, f.OutputTruncated ? "1" : "0");
                    AppendPatchFiles(buffer, f.PatchFiles);
                    AppendField(buffer, f.EventId);
                    AppendMcpObservation(buffer, f.McpObservationTerminal, f.McpObservationEventId);
                    if (f.ExecutionPolicy is not null) AppendField(buffer, f.ExecutionPolicy);
                    // 默认组合不追加任何字段以保持历史摘要；扩展组合写入固定标记槽位与固定顺序双槽位消除歧义。
                    if (f.OutputWarning is not null || f.OutputIncomplete)
                    {
                        AppendField(buffer, "settle-ext-v1");
                        AppendNullableField(buffer, f.OutputWarning);
                        AppendField(buffer, f.OutputIncomplete ? "1" : "0");
                    }
                    break;
                case SettleToolUnknownResultFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.InvocationId);
                    AppendNullableField(buffer, f.Succeeded is null ? null : (f.Succeeded.Value ? "1" : "0"));
                    AppendField(buffer, f.ExecutionIncomplete ? "1" : "0");
                    AppendField(buffer, f.OutputIncomplete ? "1" : "0");
                    AppendNullableField(buffer, f.OutputWarning);
                    AppendField(buffer, f.Reason);
                    AppendNullableField(buffer, f.ProtocolResultText);
                    AppendNullableField(buffer, f.UiResultText);
                    AppendNullableField(buffer, f.StdoutText);
                    AppendNullableField(buffer, f.StderrText);
                    AppendPatchFiles(buffer, f.PatchFiles);
                    AppendField(buffer, f.EventId);
                    AppendMcpObservation(buffer, f.McpObservationTerminal, f.McpObservationEventId);
                    break;
                case AppendProtocolMessageFact f :
                    AppendNullableField(buffer, f.RunId);
                    AppendField(buffer, f.MessageId);
                    AppendField(buffer, f.ProtocolIndex.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.Role);
                    AppendNullableField(buffer, f.TextContent);
                    AppendNullableField(buffer, f.ToolCallId);
                    AppendNullableField(buffer, f.ToolName);
                    AppendField(buffer, f.DeclaredToolCallIds is null ? "0" : f.DeclaredToolCallIds.Count.ToString(CultureInfo.InvariantCulture));
                    if (f.DeclaredToolCallIds is not null)
                        foreach (var id in f.DeclaredToolCallIds) AppendField(buffer, id);
                    AppendField(buffer, f.DeclaredTools is null ? "0" : f.DeclaredTools.Count.ToString(CultureInfo.InvariantCulture));
                    if (f.DeclaredTools is not null)
                        foreach (var dt in f.DeclaredTools)
                        {
                            AppendField(buffer, dt.InvocationId);
                            AppendField(buffer, dt.CallId);
                        }
                    AppendNullableField(buffer, f.ToolInvocationId);
                    AppendNullableField(buffer, f.TurnIdForTimeline);
                    AppendNullableField(buffer, f.DisplayEntryId);
                    AppendNullableField(buffer, f.TimelineEntryKind);
                    AppendField(buffer, f.AdvanceCompleteBoundary ? "1" : "0");
                    AppendField(buffer, f.EventId);
                    AppendField(buffer, f.TextItems is null ? "0" : f.TextItems.Count.ToString(CultureInfo.InvariantCulture));
                    if (f.TextItems is not null)
                        foreach (var ti in f.TextItems)
                        {
                            AppendField(buffer, ti.Text);
                            AppendNullableField(buffer, ti.ProtocolMessageId);
                            AppendNullableField(buffer, ti.Phase);
                        }
                    AppendField(buffer, f.ReasoningParts is null ? "0" : f.ReasoningParts.Count.ToString(CultureInfo.InvariantCulture));
                    if (f.ReasoningParts is not null)
                        foreach (var rp in f.ReasoningParts)
                        {
                            AppendNullableField(buffer, rp.Text);
                            AppendNullableField(buffer, rp.ProtectedData);
                            AppendNullableField(buffer, rp.ItemId);
                            AppendNullableField(buffer, rp.OpaqueSha256);
                        }
                    AppendNullableField(buffer, f.VisibleReasoningText);
                    AppendNullableField(buffer, f.ImageInputId);
                    AppendField(buffer, f.AdditionalDisplayEntries is null ? "0" : f.AdditionalDisplayEntries.Count.ToString(CultureInfo.InvariantCulture));
                    if (f.AdditionalDisplayEntries is not null)
                        foreach (var ade in f.AdditionalDisplayEntries)
                        {
                            AppendField(buffer, ade.DisplayEntryId);
                            AppendField(buffer, ade.TimelineEntryKind);
                            AppendField(buffer, ade.TextItemIndex.ToString(CultureInfo.InvariantCulture));
                        }
                    break;
                case FinishRunFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.RunId);
                    AppendField(buffer, f.Status);
                    AppendNullableField(buffer, f.ErrorRedacted);
                    AppendNullableField(buffer, f.FinalMessageId);
                    AppendField(buffer, f.Steps.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.ToolExecutions.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.CompletionAuditEventId);
                    AppendNullableField(buffer, f.InputTokens?.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.OutputTokens?.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.BudgetJson);
                    break;
                case RecoverSessionFact f :
                    AppendField(buffer, f.PreviousRunId);
                    AppendField(buffer, f.RewoundToProtocolBoundary.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.Reason);
                    AppendField(buffer, f.EventId);
                    break;
                case AcknowledgeInspectionFact f :
                    AppendField(buffer, f.AcknowledgementId);
                    AppendField(buffer, f.AcknowledgedThroughCommitPosition.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.AcknowledgedUtcMs.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.EventId);
                    break;
                case RecordHostMcpImageObservationFact f :
                    AppendNullableField(buffer, f.RunId);
                    AppendMcpObservation(buffer, f.Observation, f.EventId);
                    break;
                case RecordControlEventFact f :
                    AppendField(buffer, f.EventKind);
                    AppendField(buffer, f.PayloadJson);
                    AppendField(buffer, f.EventId);
                    AppendNullableField(buffer, f.Revision?.ToString(CultureInfo.InvariantCulture));
                    break;
                case RecordImageInputFact f :
                    AppendImageInput(buffer, f.ImageInput);
                    break;
                case RecordCompactionCheckpointFact f :
                    AppendField(buffer, f.CheckpointId);
                    AppendField(buffer, f.FoldStartMessageIndex.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.FoldEndMessageIndex.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.ModelSelectionRevision?.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.SummaryText);
                    AppendField(buffer, f.RetainedSpans.Count.ToString(CultureInfo.InvariantCulture));
                    foreach (var sp in f.RetainedSpans)
                    {
                        AppendField(buffer, sp.MessageId);
                        AppendField(buffer, sp.ProtocolIndex.ToString(CultureInfo.InvariantCulture));
                        AppendField(buffer, sp.OffsetUnit);
                        AppendField(buffer, sp.StartOffset.ToString(CultureInfo.InvariantCulture));
                        AppendField(buffer, sp.EndOffset.ToString(CultureInfo.InvariantCulture));
                        AppendField(buffer, sp.ExcerptSha256);
                    }
                    AppendField(buffer, f.EventId);
                    AppendNullableField(buffer, f.AuditEventId);
                    AppendNullableField(buffer, f.BeforeTokens?.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.AfterTokens?.ToString(CultureInfo.InvariantCulture));
                    break;
                case RecordModelRequestFact f :
                    AppendField(buffer, f.RequestId);
                    AppendNullableField(buffer, f.RunId);
                    AppendField(buffer, f.RequestKind);
                    AppendField(buffer, f.ModelId);
                    AppendField(buffer, f.Protocol);
                    AppendField(buffer, f.Outcome);
                    AppendField(buffer, f.StartedUtcMs.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.EndedUtcMs.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.RawInputTokens?.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.RawCachedInputTokens?.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.RawOutputTokens?.ToString(CultureInfo.InvariantCulture));
                    AppendNullableField(buffer, f.RawReasoningTokens?.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.UsageTrustLevel);
                    AppendNullableField(buffer, f.EstimatedBudgetTokens?.ToString(CultureInfo.InvariantCulture));
                    AppendField(buffer, f.AuditEventId);
                    // 无观测的既有事实保持原摘要。
                    if (f.Progress is not null)
                        AppendField(buffer, JsonSerializer.Serialize(f.Progress, PersistenceJsonContext.Default.ModelRequestProgress));
                    break;
                case RecordAmendmentTimelineEntryFact f :
                    AppendField(buffer, f.TurnId);
                    AppendField(buffer, f.DisplayEntryId);
                    AppendField(buffer, f.UserText);
                    AppendNullableField(buffer, f.ImageInputId);
                    break;
                case RecordImportedTimelineEntryFact f :
                    AppendField(buffer, f.TurnId);
                    AppendNullableField(buffer, f.RunId);
                    AppendField(buffer, f.DisplayEntryId);
                    AppendField(buffer, f.EntryKind);
                    AppendNullableField(buffer, f.Text);
                    AppendNullableField(buffer, f.Reasoning);
                    AppendNullableField(buffer, f.ImageInputId);
                    break;
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void AppendMcpObservation(
        ArrayBufferWriter<byte> buffer, SessionContentMcpImageObservationFact? obs, string? eventId)
    {
        AppendField(buffer, obs is null ? "0" : "1");
        AppendNullableField(buffer, eventId);
        if (obs is null) return;
        AppendField(buffer, obs.ObservationId);
        AppendField(buffer, obs.Key);
        AppendField(buffer, obs.State);
        AppendNullableField(buffer, obs.OutputText);
        AppendNullableField(buffer, obs.InputId);
        AppendNullableField(buffer, obs.AttachmentId);
        AppendNullableField(buffer, obs.Sha256);
        if (obs.Images is { Count: > 0 } images)
        {
            AppendField(buffer, images.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var img in images)
            {
                AppendField(buffer, img.InputId);
                AppendField(buffer, img.AttachmentId);
                AppendField(buffer, img.Number.ToString(CultureInfo.InvariantCulture));
                AppendField(buffer, img.Sha256);
            }
        }
        else
        {
            AppendField(buffer, "0");
        }
        AppendNullableField(buffer, obs.Profile);
        AppendNullableField(buffer, obs.Model);
        AppendNullableField(buffer, obs.Endpoint);
        AppendNullableField(buffer, obs.Protocol);
        AppendNullableField(buffer, obs.ToolCallId);
        AppendNullableField(buffer, obs.McpInvocationId);
        AppendNullableField(buffer, obs.McpMapping);
        AppendNullableField(buffer, obs.Question);
        AppendNullableField(buffer, obs.Background);
        AppendNullableField(buffer, obs.SourceText);
        AppendNullableField(buffer, obs.CreatedUtc);
    }

    private static void AppendPatchFiles(ArrayBufferWriter<byte> buffer, IReadOnlyList<SessionContentPatchFileInput>? files)
    {
        AppendField(buffer, files is null ? "0" : files.Count.ToString(CultureInfo.InvariantCulture));
        if (files is null) return;
        foreach (var pf in files)
        {
            AppendField(buffer, pf.TargetPath);
            AppendField(buffer, pf.Operation.ToString());
            AppendField(buffer, pf.State.ToString());
            AppendNullableField(buffer, pf.DiffText);
        }
    }

    private static void AppendNullableField(ArrayBufferWriter<byte> buffer, string? value)
    {
        if (value is null)
        {
            AppendField(buffer, "N");
            return;
        }
        AppendField(buffer, "S");
        AppendField(buffer, value);
    }

    private static void AppendField(ArrayBufferWriter<byte> buffer, string value)
    {
        var byteCount = StrictUtf8.GetByteCount(value);
        var span = buffer.GetSpan(byteCount + 4);
        BinaryPrimitives.WriteInt32BigEndian(span[..4], byteCount);
        StrictUtf8.GetBytes(value.AsSpan(), span.Slice(4, byteCount));
        buffer.Advance(byteCount + 4);
    }

    private static string BuildSimpleJson(string key1, string value1) => BuildSimpleJsonCore(key1, value1, null, null);

    private static string BuildSimpleJson(string key1, string value1, string key2, string value2) =>
        BuildSimpleJsonCore(key1, value1, key2, value2);

    private static string BuildSimpleJson(params string[] keyValuePairs) =>
        BuildSimpleJsonCore(keyValuePairs);

    private static string BuildSimpleJsonCore(string key1, string value1, string? key2, string? value2)
    {
        var writerBuffer = new ArrayBufferWriter<byte>(160);
        using (var writer = new Utf8JsonWriter(writerBuffer))
        {
            writer.WriteStartObject();
            writer.WriteString(key1, value1);
            if (key2 is not null) writer.WriteString(key2, value2);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(writerBuffer.WrittenSpan);
    }

    private static string BuildSimpleJsonCore(string[] keyValuePairs)
    {
        var writerBuffer = new ArrayBufferWriter<byte>(160);
        using (var writer = new Utf8JsonWriter(writerBuffer))
        {
            writer.WriteStartObject();
            for (var i = 0; i + 1 < keyValuePairs.Length; i += 2)
                writer.WriteString(keyValuePairs[i], keyValuePairs[i + 1]);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(writerBuffer.WrittenSpan);
    }

    private static void AppendImageInput(ArrayBufferWriter<byte> buffer, SessionContentImageInputFact? img)
    {
        AppendField(buffer, img is null ? "0" : "1");
        if (img is null) return;
        AppendField(buffer, img.InputId);
        AppendField(buffer, img.ModelEpoch.ToString(CultureInfo.InvariantCulture));
        AppendField(buffer, img.MetadataJson);
        AppendField(buffer, img.Attachments.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var att in img.Attachments)
        {
            AppendField(buffer, att.AttachmentId);
            AppendField(buffer, att.RelativePath);
            AppendField(buffer, att.MimeType);
            AppendField(buffer, att.ByteLength.ToString(CultureInfo.InvariantCulture));
            AppendField(buffer, att.Sha256);
        }
    }

    private static string BuildRunFinishedAuditJson(FinishRunFact f)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("event", "run.finished");
            writer.WriteString("runId", f.RunId);
            writer.WriteString("status", f.Status);
            writer.WriteString("steps", f.Steps.ToString(CultureInfo.InvariantCulture));
            writer.WriteString("toolExecutions", f.ToolExecutions.ToString(CultureInfo.InvariantCulture));
            if (f.InputTokens is { } inTok) writer.WriteNumber("inputTokens", inTok);
            if (f.OutputTokens is { } outTok) writer.WriteNumber("outputTokens", outTok);
            if (f.BudgetJson is not null) writer.WriteString("budgetJson", f.BudgetJson);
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
            if (obs.Profile is not null) writer.WriteString("profile", obs.Profile);
            if (obs.Model is not null) writer.WriteString("model", obs.Model);
            if (obs.Endpoint is not null) writer.WriteString("endpoint", obs.Endpoint);
            if (obs.Protocol is not null) writer.WriteString("protocol", obs.Protocol);
            if (obs.ToolCallId is not null) writer.WriteString("toolCallId", obs.ToolCallId);
            if (obs.McpInvocationId is not null) writer.WriteString("mcpInvocationId", obs.McpInvocationId);
            if (obs.McpMapping is not null) writer.WriteString("mcpMapping", obs.McpMapping);
            if (obs.Question is not null) writer.WriteString("question", obs.Question);
            if (obs.Background is not null) writer.WriteString("background", obs.Background);
            if (obs.SourceText is not null) writer.WriteString("sourceText", obs.SourceText);
            if (obs.CreatedUtc is not null) writer.WriteString("createdUtc", obs.CreatedUtc);
            if (obs.Images is { Count: > 0 } images)
            {
                writer.WriteStartArray("images");
                foreach (var img in images)
                {
                    writer.WriteStartObject();
                    writer.WriteString("inputId", img.InputId);
                    writer.WriteString("attachmentId", img.AttachmentId);
                    writer.WriteNumber("number", img.Number);
                    writer.WriteString("sha256", img.Sha256);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static int ReadNextTurnOrder(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var cmd = SessionContentCommandCache.Rent(
            connection, tx, "SELECT COALESCE(MAX(turn_order) + 1, 0) FROM session_turn WHERE session_id = $sid;", "$sid");
        cmd[0] = sessionId;
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static int ReadNextProtocolIndex(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, InTransactionWriteState? txState = null)
    {
        if (txState?.NextProtocolIndex is { } cached)
            return cached;

        var cmd = SessionContentCommandCache.Rent(
            connection, tx, "SELECT COALESCE(MAX(protocol_index) + 1, 0) FROM protocol_message WHERE session_id = $sid;", "$sid");
        cmd[0] = sessionId;
        var next = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (txState is not null) txState.NextProtocolIndex = next;
        return next;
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
