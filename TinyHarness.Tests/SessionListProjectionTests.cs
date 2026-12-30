using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         验证 v3 会话列表投影：按活动时间降序与 ID 次键键集分页取全，墓碑会话跨页排除，
///         不创建独立索引文件，并拒绝非法分页参数与越界游标。
///     </para>
///     <para>
///         Verifies the v3 session-list projection: keyset pagination ordered by activity time descending with an id
///         tie-break fetches every row, tombstoned sessions stay excluded across pages without creating a standalone
///         index file, and invalid limits or out-of-bound cursors are rejected.
///     </para>
/// </summary>
public class SessionListKeysetTests
{
    [Test]
    public async Task ListSessions_KeysetPagesThroughEveryEntryInActivityOrder()
    {
        using var dir      = new TestTempDir();
        var       storeDir = Path.Combine(dir.Root, "store");
        var       database = new SessionContentDatabase(storeDir);
        await database.CreateNewAsync(CancellationToken.None);

        long[] activities = [300, 300, 300, 200, 200, 100, 100];
        var expected = activities.Select((activity, index) => (Id: index.ToString("D32"), Activity: activity))
                                 .OrderByDescending(item => item.Activity)
                                 .ThenBy(item => item.Id, StringComparer.Ordinal)
                                 .Select(item => item.Id)
                                 .ToArray();

        await using var conn = await database.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        await SeedSessionsAsync(conn, storeDir, activities);

        var ids = new List<string>();
        SessionContentSessionListCursor? cursor = null;
        var pageCount = 0;
        while (true)
        {
            var page = SessionContentQueryStore.ListSessions(conn, null, 2, cursor);
            pageCount++;
            Assert.That(page.Items.Count, Is.LessThanOrEqualTo(2));
            ids.AddRange(page.Items.Select(item => item.SessionId));
            cursor = page.NextCursor;
            if (cursor is null)
            {
                Assert.That(page.HasMore, Is.False);
                break;
            }
        }

        Assert.That(pageCount, Is.GreaterThan(1));
        Assert.That(ids, Is.EqualTo(expected));
        Assert.That(File.Exists(Path.Combine(storeDir, SessionStorePaths.LegacyIndexDatabaseFileName)), Is.False,
                    "v3 列表查询不得创建独立 session-index.db。");
    }

    [Test]
    public async Task ListSessions_ExcludesPendingAndDeletedTombstonesAcrossPages()
    {
        using var dir      = new TestTempDir();
        var       storeDir = Path.Combine(dir.Root, "store");
        var       database = new SessionContentDatabase(storeDir);
        await database.CreateNewAsync(CancellationToken.None);

        await using var conn = await database.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        await SeedSessionsAsync(conn, storeDir, [500, 400, 300, 200, 100]);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc) VALUES
                    ($pending, 'pending', 1, 1),
                    ($deleted, 'deleted', 2, 2);
                """;
            cmd.Parameters.AddWithValue("$pending", 1.ToString("D32"));
            cmd.Parameters.AddWithValue("$deleted", 3.ToString("D32"));
            cmd.ExecuteNonQuery();
        }

        var ids = new List<string>();
        SessionContentSessionListCursor? cursor = null;
        do
        {
            var page = SessionContentQueryStore.ListSessions(conn, null, 1, cursor);
            ids.AddRange(page.Items.Select(item => item.SessionId));
            cursor = page.NextCursor;
        } while (cursor is not null);

        Assert.That(ids, Is.EqualTo(new[] { 0.ToString("D32"), 2.ToString("D32"), 4.ToString("D32") }));
        Assert.That(File.Exists(Path.Combine(storeDir, SessionStorePaths.LegacyIndexDatabaseFileName)), Is.False);
    }

    [Test]
    public async Task ListSessions_RejectsInvalidLimitsAndOutOfBoundsCursor()
    {
        using var dir      = new TestTempDir();
        var       storeDir = Path.Combine(dir.Root, "store");
        var       database = new SessionContentDatabase(storeDir);
        await database.CreateNewAsync(CancellationToken.None);

        await using var conn = await database.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        Assert.Throws<ArgumentOutOfRangeException>(() => SessionContentQueryStore.ListSessions(conn, null, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SessionContentQueryStore.ListSessions(conn, null, 10_001));
        var error = Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ListSessions(
            conn, null, 50, new SessionContentSessionListCursor(200, 0.ToString("D32"), 100)));
        Assert.That(error!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
    }

    private static async Task SeedSessionsAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn, string workspaceRoot, IReadOnlyList<long> activities)
    {
        for (var i = 0; i < activities.Count; i++)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO session (session_id, workspace_root, initial_model_id, title, title_pending_generation,
                                     last_commit_position, complete_protocol_boundary, acknowledged_through_commit_position,
                                     created_utc, updated_utc, last_activity_utc)
                VALUES ($sid, $root, 'test-model', $title, 0, 1, 1, 0, $utc, $utc, $act);
                """;
            cmd.Parameters.AddWithValue("$sid", i.ToString("D32"));
            cmd.Parameters.AddWithValue("$root", workspaceRoot);
            cmd.Parameters.AddWithValue("$title", $"Session {i}");
            cmd.Parameters.AddWithValue("$utc", activities[i]);
            cmd.Parameters.AddWithValue("$act", activities[i]);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
