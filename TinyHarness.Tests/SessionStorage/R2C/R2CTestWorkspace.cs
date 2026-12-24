using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2C;

internal sealed class R2CTestWorkspace : IAsyncDisposable
{
    private readonly string _rootDirectory;
    private readonly SessionContentDatabase _database;

    private R2CTestWorkspace(string rootDirectory, SessionContentDatabase database)
    {
        _rootDirectory = rootDirectory;
        _database      = database;
    }

    internal string RootDirectory => _rootDirectory;
    internal SessionContentDatabase Database => _database;

    internal static async Task<R2CTestWorkspace> CreateAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tinyharness-r2c-ws-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var db = new SessionContentDatabase(dir);
        await db.CreateNewAsync(CancellationToken.None);
        return new R2CTestWorkspace(dir, db);
    }

    internal Task<SqliteConnection> OpenAsync() => _database.OpenVerifiedV3ConnectionAsync(CancellationToken.None);

    internal static string NewHex32() => Guid.NewGuid().ToString("N");

    internal static void SeedSessionWithTurnAndEntries(
        SqliteConnection connection,
        string           sessionId,
        string           turnId,
        string           runId,
        int              entryCount,
        string           bodyPrefix = "entry-body-",
        Func<int, string>? bodyFactory = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var tx = connection.BeginTransaction(deferred: false);

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session (session_id, workspace_root, initial_model_id, title, title_pending_generation,
                                     last_commit_position, complete_protocol_boundary, acknowledged_through_commit_position,
                                     created_utc, updated_utc, last_activity_utc)
                VALUES ($sid, 'C:\\work', 'gpt-test', 'R2-C Session', 0, 0, 0, 0, $now, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }

        // Batch 1: turn + user message + run
        long pos = 1;
        InsertCommitBatch(connection, tx, sessionId, pos, $"commit-{pos}", 1, now);
        InsertEventSlot(connection, tx, sessionId, pos, 0, $"ev-{pos}-0", "protocol_message");
        var userBlob = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.UserInput, $"turn:{turnId}", "hello user", now)!.Value;

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                VALUES ($sid, $tid, 0, $cid, $pos, $now);
                INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
                VALUES ($sid, $tid, $rid, 0, $pos, $now);
                INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                VALUES ($sid, $mid, 0, NULL, 'User', $pos, 0, $eid);
                INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id)
                VALUES ($sid, $mid, 0, 'text', $cid);
                INSERT INTO timeline_entry (session_id, display_entry_id, first_commit_position, first_event_index,
                                            last_settled_commit_position, row_version, turn_id, run_id, invocation_id,
                                            entry_kind, summary_text, primary_content_id)
                VALUES ($sid, $did, $pos, 0, $pos, 1, $tid, NULL, NULL, 'user', 'user', $cid);
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$tid", turnId);
            cmd.Parameters.AddWithValue("$rid", runId);
            cmd.Parameters.AddWithValue("$cid", userBlob.ContentId);
            cmd.Parameters.AddWithValue("$mid", $"{sessionId}:msg:0000000000");
            cmd.Parameters.AddWithValue("$eid", $"ev-{pos}-0");
            cmd.Parameters.AddWithValue("$did", $"entry-0");
            cmd.Parameters.AddWithValue("$pos", pos);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }

        for (var i = 1; i <= entryCount; i++)
        {
            pos++;
            var kind = i == entryCount ? "final" : "process";
            InsertCommitBatch(connection, tx, sessionId, pos, $"commit-{pos}", 1, now + i);
            InsertEventSlot(connection, tx, sessionId, pos, 0, $"ev-{pos}-0", "protocol_message");
            var msgId = $"{sessionId}:msg:{i:D10}";
            var blob = SessionContentBlobStore.PutOrShare(
                connection, tx, sessionId, SessionContentSourceScope.AssistantText,
                $"msg:{msgId}:part:0", bodyFactory?.Invoke(i) ?? $"{bodyPrefix}{i}", now + i)!.Value;

            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                VALUES ($sid, $mid, $pidx, $rid, 'Assistant', $pos, 0, $eid);
                INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id, phase)
                VALUES ($sid, $mid, 0, 'assistant_text_item', $cid, $kind);
                INSERT INTO timeline_entry (session_id, display_entry_id, first_commit_position, first_event_index,
                                            last_settled_commit_position, row_version, turn_id, run_id, invocation_id,
                                            entry_kind, summary_text, primary_content_id)
                VALUES ($sid, $did, $pos, 0, $pos, 1, $tid, $rid, NULL, $kind, $summary, $cid);
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$mid", msgId);
            cmd.Parameters.AddWithValue("$pidx", i);
            cmd.Parameters.AddWithValue("$rid", runId);
            cmd.Parameters.AddWithValue("$tid", turnId);
            cmd.Parameters.AddWithValue("$pos", pos);
            cmd.Parameters.AddWithValue("$eid", $"ev-{pos}-0");
            cmd.Parameters.AddWithValue("$cid", blob.ContentId);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$summary", $"{kind}-{i}");
            cmd.Parameters.AddWithValue("$did", $"entry-{i}");
            cmd.ExecuteNonQuery();
        }

        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE session
                SET last_commit_position = $pos,
                    complete_protocol_boundary = $bound,
                    last_activity_utc = $now
                WHERE session_id = $sid;
                """;
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.Parameters.AddWithValue("$pos", pos);
            upd.Parameters.AddWithValue("$bound", entryCount + 1);
            upd.Parameters.AddWithValue("$now", now + entryCount);
            upd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    internal static void InsertCommitBatch(
        SqliteConnection connection, SqliteTransaction tx, string sessionId,
        long commitPosition, string commitId, int eventCount, long writtenUtc)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO commit_batch (session_id, commit_position, commit_id, event_count, payload_sha256, written_utc)
            VALUES ($sid, $pos, $cid, $cnt, $sha, $utc);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$pos", commitPosition);
        cmd.Parameters.AddWithValue("$cid", commitId);
        cmd.Parameters.AddWithValue("$cnt", eventCount);
        cmd.Parameters.AddWithValue("$sha", new string('a', 64));
        cmd.Parameters.AddWithValue("$utc", writtenUtc);
        cmd.ExecuteNonQuery();
    }

    internal static void InsertEventSlot(
        SqliteConnection connection, SqliteTransaction tx, string sessionId,
        long commitPosition, int eventIndex, string eventId, string eventTable)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO batch_event_slot (session_id, commit_position, event_index, event_id, event_table)
            VALUES ($sid, $pos, $eidx, $eid, $tbl);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$pos", commitPosition);
        cmd.Parameters.AddWithValue("$eidx", eventIndex);
        cmd.Parameters.AddWithValue("$eid", eventId);
        cmd.Parameters.AddWithValue("$tbl", eventTable);
        cmd.ExecuteNonQuery();
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        var fullPath = Path.GetFullPath(_rootDirectory);
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        if (!fullPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(fullPath).StartsWith("tinyharness-r2c-ws-", StringComparison.Ordinal))
            throw new InvalidOperationException($"Refusing to delete non-workspace directory '{fullPath}'.");

        try
        {
            if (Directory.Exists(fullPath))
                Directory.Delete(fullPath, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Failed to clean R2-C workspace directory '{fullPath}'.", ex);
        }
        return ValueTask.CompletedTask;
    }
}
