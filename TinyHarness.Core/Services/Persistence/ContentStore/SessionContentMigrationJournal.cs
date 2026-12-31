using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBatchCommitter;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentSchema;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentIncrementalStore;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>在源批事务内维护来源映射和可复核的提交前缀。</para>
///     <para>Maintains source mappings and a verifiable committed prefix in the source transaction.</para>
/// </summary>
internal sealed class SessionContentMigrationJournal(string id, MigrationSource source)
{
    internal const string Prefix = "content_migration_v1.";
    internal const string FingerprintKey = Prefix + "source";
    private readonly string _progress = Prefix + "progress." + id;
    private readonly string _mapping = Prefix + "mapping." + id;
    private static readonly SessionContentMigrationJsonContext Json = SessionContentMigrationJsonContext.Default;

    private MemoryStream? _prefixBytes;
    private long _tail;
    private long _sequence;

    internal void Initialize(SqliteConnection db, SqliteTransaction tx)
    {
        Require(ReadMetaString(db, tx, _progress) == null && ReadMetaString(db, tx, _mapping) == null);
        UpsertMeta(db, tx, _mapping, "[]");
        UpsertMeta(db, tx, _progress, JsonSerializer.Serialize(Progress([]), Json.MigrationProgress));
    }

    private MigrationProgress Progress(MigrationMap[] maps)
    {
        var last = maps.LastOrDefault();
        var tail = 0L;
        for (var i = maps.Length - 1; i >= 0 && tail == 0; i--)
            tail = maps[i].Parts.LastOrDefault()?.Position ?? 0;
        return new(source, last?.Sequence ?? 0, last?.BatchId ?? "", last?.Digest ?? "", tail, 1);
    }

    internal MigrationMap[] Load(SqliteConnection db, SqliteTransaction tx)
    {
        var progress = ReadMetaString(db, tx, _progress) ?? throw new InvalidDataException("Missing migration progress.");
        var mapping = ReadMetaString(db, tx, _mapping) ?? throw new InvalidDataException("Missing migration mapping.");
        var maps = JsonSerializer.Deserialize(mapping, Json.MigrationMapArray) ?? throw new InvalidDataException();
        _ = JsonSerializer.Deserialize(progress, Json.MigrationProgress);
        var current = Progress(maps);
        Require(progress == JsonSerializer.Serialize(current, Json.MigrationProgress) &&
                mapping == JsonSerializer.Serialize(maps, Json.MigrationMapArray));
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT last_commit_position, (SELECT COUNT(*) FROM commit_batch WHERE session_id=$id),
                   legacy_source_fingerprint FROM session WHERE session_id=$id
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        Require(reader.Read() == (maps.Length > 0));
        if (maps.Length > 0)
            Require(reader.GetInt64(0) == current.Tail && reader.GetInt64(1) == reader.GetInt64(0) &&
                    reader.GetString(2) == source.Files[id + SessionLogFormat.LogFileSuffix]);
        _sequence = current.Sequence;
        _tail = current.Tail;
        _prefixBytes = new MemoryStream();
        _prefixBytes.Write(Encoding.UTF8.GetBytes(mapping));
        return maps;
    }

    internal static string Encode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static MigrationPart Describe(SessionContentBatchRequest request, long sequence, string batchId, int i, int count)
    {
        var key = FormattableString.Invariant($"v1.{request.SessionId}.{sequence}.{Encode(batchId)}.{i}.{count}");
        return new(request.ExpectedParentPosition!.Value + 1, key, ComputeSha256Hex(BuildCanonicalBatchPayload(request)),
                   CountAuthoritativeSlots(request.Facts));
    }

    internal void Verify(SqliteConnection db, SqliteTransaction tx, MigrationMap saved, LegacyPlan plan)
    {
        Require(JsonSerializer.Serialize([saved], Json.MigrationMapArray) ==
                JsonSerializer.Serialize([plan.Map], Json.MigrationMapArray));
        foreach (var (i, part) in saved.Parts.Index())
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT 1 FROM commit_batch WHERE session_id=$id AND commit_position=$p AND legacy_batch_id=$legacy
                    AND payload_sha256=$sha AND event_count=$count AND commit_id=$cid AND written_utc=$utc
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$p", part.Position);
            cmd.Parameters.AddWithValue("$legacy", part.LegacyId);
            cmd.Parameters.AddWithValue("$sha", part.Digest);
            cmd.Parameters.AddWithValue("$count", part.Count);
            cmd.Parameters.AddWithValue("$cid", plan.Requests[i].CommitId);
            cmd.Parameters.AddWithValue("$utc", plan.Requests[i].WrittenUtcMs);
            Require(cmd.ExecuteScalar() != null);
            VerifyBatchSlotsAndFacts(db, tx, id, part.Position, part.Count);
        }
        foreach (var (run, invocation, tool) in plan.LateArguments)
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                SELECT arguments_content_id FROM tool_call
                WHERE session_id=$sid AND run_id=$run AND invocation_id=$inv AND call_id=$call AND tool_name=$name
                """;
            command.Parameters.AddWithValue("$sid", id);
            command.Parameters.AddWithValue("$run", run);
            command.Parameters.AddWithValue("$inv", invocation);
            command.Parameters.AddWithValue("$call", tool.Id);
            command.Parameters.AddWithValue("$name", tool.Name);
            var contentId = command.ExecuteScalar() as string ?? throw new InvalidDataException("Missing protocol arguments.");
            var blob = SessionContentBlobStore.Read(db, tx, id, new(id, contentId));
            Require(blob?.Scope == SessionContentSourceScope.ToolArguments &&
                    blob.SourceOwnerId == SessionContentBlobStore.FormatToolInvocationOwner(run, invocation) &&
                    blob.BodyText == tool.Arguments);
        }
    }

    internal void Advance(SqliteConnection db, SqliteTransaction tx, MigrationMap map)
    {
        var prefix = _prefixBytes ?? throw new InvalidOperationException("Load migration journal before appending.");
        Require(map.Sequence == _sequence + 1);
        // 复用已核验的规范数组，只替换末尾的 ]。事务失败后导入器退出，续作从数据库重新加载。
        var single = JsonSerializer.SerializeToUtf8Bytes([map], Json.MigrationMapArray);
        prefix.Position--;
        if (_sequence != 0) prefix.WriteByte((byte)',');
        prefix.Write(single.AsSpan(1));
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "UPDATE store_meta SET value=CAST($json AS TEXT) WHERE key=$key";
        command.Parameters.AddWithValue("$key", _mapping);
        command.Parameters.AddWithValue("$json", prefix.GetBuffer()).Size = checked((int)prefix.Length);
        Require(command.ExecuteNonQuery() == 1);
        _tail = map.Parts.LastOrDefault()?.Position ?? _tail;
        _sequence = map.Sequence;
        var progress = new MigrationProgress(source, map.Sequence, map.BatchId, map.Digest, _tail, 1);
        UpsertMeta(db, tx, _progress, JsonSerializer.Serialize(progress, Json.MigrationProgress));
    }
}
