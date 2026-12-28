using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Runtime.InteropServices;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>隔离库缺省代次为一，仅在 v3 恢复副本中推进。</para>
///     <para>Defaults isolated stores to epoch one and advances only restored v3 copies.</para>
/// </summary>
internal static partial class SessionContentStoreEpoch
{
    [LibraryImport("e_sqlite3", EntryPoint = "sqlite3_file_control", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int FileControl(IntPtr database, string name, int operation, ref int value);

    internal static long Read(SqliteConnection db, SqliteTransaction? transaction = null, long fallback = 1)
    {
        var version = SessionContentSchema.ReadMetaString(db, transaction, "schema_version");
        Require(version is "2" or "3", Error.UnsupportedVersion);
        var value = SessionContentSchema.ReadMetaString(db, transaction, "store_epoch");
        if (value == null) return fallback;
        Require(version == "3", Error.InconsistentMigrationState);
        Require(long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) &&
                epoch > 0 && value == epoch.ToString(CultureInfo.InvariantCulture), Error.InconsistentMigrationState);
        return epoch;
    }

    /// <summary>
    ///     <para>读取 v3 库内必须显式持久化的正整数 <c>store_epoch</c>；缺失或非法时拒绝放行。</para>
    ///     <para>Reads the explicitly persisted positive integer <c>store_epoch</c> from a v3 database; rejects missing or invalid values.</para>
    /// </summary>
    internal static long ReadRequired(SqliteConnection db, SqliteTransaction? transaction = null)
    {
        var version = SessionContentSchema.ReadMetaString(db, transaction, "schema_version");
        Require(version == "3", Error.UnsupportedVersion);
        var value = SessionContentSchema.ReadMetaString(db, transaction, "store_epoch");
        Require(value is not null &&
                long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) &&
                epoch > 0 && value == epoch.ToString(CultureInfo.InvariantCulture), Error.InconsistentMigrationState);
        return long.Parse(value!, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    internal static long AdvanceInTransaction(SqliteConnection db, SqliteTransaction transaction, long current)
    {
        Require(current > 0);
        Require(SessionContentSchema.ReadMetaString(db, transaction, "schema_version") == "3");
        var next = checked(Math.Max(current, Read(db, transaction)) + 1);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO store_meta(key,value) VALUES ('store_epoch',$epoch)";
        command.Parameters.AddWithValue("$epoch", next.ToString(CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        return next;
    }

    internal static long Advance(string path, SessionMigrationReadHandles pin, long current, CancellationToken token)
    {
        Require(current > 0);
        long next;
        using (var db = OpenRestored(path, pin))
        {
            using var transaction = db.BeginTransaction();
            next = AdvanceInTransaction(db, transaction, current);
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            using var checkpoint = db.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            using var status = checkpoint.ExecuteReader();
            Require(status.Read() && status.GetInt64(0) == 0 && status.GetInt64(1) == 0 && status.GetInt64(2) == 0);
        }
        using var reopened = OpenRestored(path, pin);
        Require(Read(reopened) == next);
        return next;
    }

    internal static SqliteConnection OpenRestored(
        string path, SessionMigrationReadHandles pin, bool initialize = false, Action<string>? beforeSqliteWrite = null)
    {
        pin.CheckDatabase(path, requireReservation: true);
        var db = Open(path, SqliteOpenMode.ReadWrite);
        try
        {
            pin.CheckDatabase(path, requireReservation: true);
            beforeSqliteWrite?.Invoke(path);
            // 保留受保护的 WAL 和 SHM，避免最后一个连接关闭时尝试删除。
            const int persistWal = 10;
            var enabled = 1;
            Require(FileControl(db.Handle!.DangerousGetHandle(), "main", persistWal, ref enabled) == 0);
            using var command = db.CreateCommand();
            // 仅在未发布副本切换 WAL 时使用内存回滚日志，避免 SQLite 删除已固定的回滚日志。
            command.CommandText = (initialize ? "PRAGMA journal_mode=MEMORY; PRAGMA journal_mode=WAL;" : "") +
                                  "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA journal_mode";
            Require(command.ExecuteScalar() as string == "wal");
            Check("synchronous", 2);
            Check("foreign_keys", 1);
            Check("busy_timeout", 5000);
            if (SessionContentSchema.ReadMetaString(db, null, "schema_version") == "3")
                Check("wal_autocheckpoint=8192", 8192);
            return db;

            void Check(string pragma, long expected)
            {
                command.CommandText = "PRAGMA " + pragma;
                Require(command.ExecuteScalar() is long value && value == expected);
            }
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadOnly, bool live = false)
    {
        var builder = new SqliteConnectionStringBuilder(SessionSqlite.ConnectionString(path, mode, 2));
        if (SessionContentBackupFiles.NeedsLongVfs(path))
        {
            builder.Vfs = "win32-longpath";
            builder.DataSource = @"\\?\" + path;
        }
        if (!live && mode == SqliteOpenMode.ReadOnly)
            // SQLite win32-longpath 同样解析 file URI，需保留 Vfs 设置并附加 immutable=1 避免创建边车。
            builder.DataSource = new Uri(path).AbsoluteUri + "?immutable=1";
        var db = new SqliteConnection(builder.ToString());
        try
        {
            db.Open();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }
}
