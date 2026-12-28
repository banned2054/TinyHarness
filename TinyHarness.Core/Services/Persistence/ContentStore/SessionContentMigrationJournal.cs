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

    internal void Initialize(SqliteConnection db, SqliteTransaction tx)
    {
        Require(ReadMetaString(db, tx, _progress) == null && ReadMetaString(db, tx, _mapping) == null);
        Advance(db, tx, []);
    }

    private MigrationProgress Progress(MigrationMap[] maps)
    {
        var last = maps.LastOrDefault();
        var tail = maps.SelectMany(x => x.Parts).LastOrDefault()?.Position ?? 0;
        return new(source, last?.Sequence ?? 0, last?.BatchId ?? "", last?.Digest ?? "", tail, 1);
    }

    internal MigrationMap[] Load(SqliteConnection db, SqliteTransaction tx)
    {
        var progress = ReadMetaString(db, tx, _progress) ?? throw new InvalidDataException("Missing migration progress.");
        var mapping = ReadMetaString(db, tx, _mapping) ?? throw new InvalidDataException("Missing migration mapping.");
        var maps = JsonSerializer.Deserialize(mapping, Json.MigrationMapArray) ?? throw new InvalidDataException();
        _ = JsonSerializer.Deserialize(progress, Json.MigrationProgress);
        Require(progress == JsonSerializer.Serialize(Progress(maps), Json.MigrationProgress) &&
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
            Require(reader.GetInt64(0) == Progress(maps).Tail && reader.GetInt64(1) == reader.GetInt64(0) &&
                    reader.GetString(2) == source.Files[id + SessionStoreWriter.LogFileSuffix]);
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
    }

    internal void Advance(SqliteConnection db, SqliteTransaction tx, MigrationMap[] maps)
    {
        UpsertMeta(db, tx, _mapping, JsonSerializer.Serialize(maps, Json.MigrationMapArray));
        UpsertMeta(db, tx, _progress, JsonSerializer.Serialize(Progress(maps), Json.MigrationProgress));
    }
}
