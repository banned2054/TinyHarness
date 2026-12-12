using Microsoft.Data.Sqlite;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>统一会话数据库的 SQLite 文件名和 VFS 选择，保留存储层的原始路径。</para>
///     <para>Uses consistent SQLite filenames and VFS selection without changing session storage paths.</para>
/// </summary>
internal static class SessionSqlite
{
    /// <summary>
    ///     <para>从规范化绝对路径构造不使用连接池的文件连接字符串，路径校验仍由调用方负责。</para>
    ///     <para>Builds a non-pooled file connection string from a validated, normalized absolute path.</para>
    /// </summary>
    internal static string ConnectionString(
        string databasePath, SqliteOpenMode mode, int? defaultTimeout = null,
        SqliteCacheMode cache = SqliteCacheMode.Default)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode       = mode,
            Pooling    = false
        };
        if (defaultTimeout is { } timeout) builder.DefaultTimeout = timeout;
        if (cache != SqliteCacheMode.Default) builder.Cache = cache;

        // 为最长的 -journal 预留空间，含终止符最多 260 个 UTF-16 代码单元。
        // 每个 UTF-16 代码单元最多对应 3 个 UTF-8 字节，短路径不会超过默认 VFS 的 1040 字节预算。
        const int maxPath = 260;
        if (OperatingSystem.IsWindows() &&
            databasePath.Length >= maxPath - "-journal".Length &&
            Path.IsPathFullyQualified(databasePath))
        {
            // 长路径 VFS 增大 SQLite 的字节预算，Win32 文件调用仍需要扩展前缀。
            builder.Vfs = "win32-longpath";
            if (!databasePath.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                !databasePath.StartsWith(@"\\.\", StringComparison.Ordinal) &&
                !databasePath.StartsWith(@"\??\", StringComparison.Ordinal))
                builder.DataSource = databasePath.StartsWith(@"\\", StringComparison.Ordinal)
                    ? @"\\?\UNC\" + databasePath[2..]
                    : @"\\?\" + databasePath;
        }

        return builder.ToString();
    }
}
