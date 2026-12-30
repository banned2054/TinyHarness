using Microsoft.Data.Sqlite;
using System.Text;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R6;

/// <summary>
///     <para>
///         面向 Core 行为测试的隔离 SQLite v3 会话存储夹具：统一经 <see cref="SessionStoreRuntime" /> 初始化 S7
///         权威库，提供加锁写入器、重开恢复、只读快照、历史时间线读取与零旧文件断言。
///     </para>
///     <para>
///         Isolated SQLite v3 session-store fixture for Core behavior tests: initializes an authoritative S7 store
///         through <see cref="SessionStoreRuntime" /> and exposes locked writers, reopen/resume, snapshot reads,
///         history timeline reads, and zero-legacy-file assertions.
///     </para>
/// </summary>
internal sealed class V3TestSessionStore : IDisposable
{
    private readonly TestTempDir _directory;

    private V3TestSessionStore(TestTempDir directory, SessionContentDatabase database)
    {
        _directory = directory;
        Database   = database;
    }

    internal string Root => _directory.Root;

    internal SessionContentDatabase Database { get; }

    /// <summary>
    ///     <para>测试用单次放行审批器：配合真实 <see cref="PermissionEngine" /> 完成 v3 T6 (TxA) 授权流转。</para>
    ///     <para>Test single-operation approval provider paired with a real <see cref="PermissionEngine" /> for v3 T6 (TxA) transitions.</para>
    /// </summary>
    internal static IApprovalProvider AllowAllApprover { get; } = new AllowAllTestApprover();

    /// <summary>
    ///     <para>创建并初始化一个可写 S7 权威 SQLite v3 测试存储目录。</para>
    ///     <para>Creates and bootstraps a writable authoritative S7 SQLite v3 test store directory.</para>
    /// </summary>
    internal static async Task<V3TestSessionStore> CreateAsync(CancellationToken cancellationToken = default)
    {
        var dir = new TestTempDir();
        try
        {
            var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, cancellationToken)
                                                   .ConfigureAwait(false);
            Assert.That(runtime.IsReadOnly, Is.False, "Expected writable S7 v3 store.");
            return new V3TestSessionStore(dir, runtime.Database);
        }
        catch
        {
            dir.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>为新会话创建带进程间独占文件锁的 SQLite v3 增量写入器。</para>
    ///     <para>Creates a process-locked SQLite v3 incremental writer for a new session.</para>
    /// </summary>
    internal SessionContentLockedWriter CreateWriter(
        string sessionId, IReadOnlyDictionary<string, string>? knownSecrets = null) =>
        SessionContentIsolatedRuntime.CreateLockedWriter(
            new SessionContentIncrementalStore(Database), sessionId, knownSecrets, ownsStore : true);

    /// <summary>
    ///     <para>创建未包装文件锁的 v3 增量写入器，供需要故障注入钩子（如 <c>BeforeCommitFaultHook</c>）的测试使用。</para>
    ///     <para>Creates an unwrapped v3 incremental writer for tests that attach fault hooks such as <c>BeforeCommitFaultHook</c>.</para>
    /// </summary>
    internal SessionContentStoreWriter CreateRawWriter(
        string sessionId, IReadOnlyDictionary<string, string>? knownSecrets = null) =>
        new(new SessionContentIncrementalStore(Database), sessionId, knownSecrets, ownsStore : true);

    /// <summary>
    ///     <para>经 <see cref="SessionStoreRuntime.OpenExistingAsync" /> 重新打开并读取已提交的完整会话快照。</para>
    ///     <para>Reopens the store through <see cref="SessionStoreRuntime.OpenExistingAsync" /> and reads a persisted session snapshot.</para>
    /// </summary>
    internal async Task<PersistedSession> ReadAsync(
        string sessionId, CancellationToken cancellationToken = default)
    {
        var runtime = await SessionStoreRuntime.OpenExistingAsync(Root, cancellationToken, sessionId)
                                               .ConfigureAwait(false);
        return await SessionContentIsolatedRuntime
                    .ReadPersistedSessionAsync(runtime.Database, sessionId, cancellationToken)
                    .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>重开既有会话并获取带文件锁的 SQLite v3 写入器；失败时依次释放存储连接与锁句柄。</para>
    ///     <para>Reopens an existing session with a locked SQLite v3 writer, releasing store and lock handles on failure.</para>
    /// </summary>
    internal async Task<SessionContentLockedWriter> ResumeAsync(
        string sessionId, IReadOnlyDictionary<string, string>? knownSecrets = null,
        CancellationToken cancellationToken = default)
    {
        var runtime = await SessionStoreRuntime.OpenExistingAsync(Root, cancellationToken, sessionId)
                                               .ConfigureAwait(false);
        Assert.That(runtime.IsReadOnly, Is.False, "Expected writable S7 v3 store on resume.");
        var lease = SessionContentIsolatedRuntime.AcquireSessionLock(Root, sessionId);
        try
        {
            var store = new SessionContentIncrementalStore(runtime.Database);
            try
            {
                var writer = await SessionContentStoreWriter
                                  .OpenExistingAsync(store, sessionId, knownSecrets, ownsStore : true,
                                                     cancellationToken)
                                  .ConfigureAwait(false);
                return new SessionContentLockedWriter(writer, lease);
            }
            catch
            {
                await store.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    ///     <para>经 <see cref="SessionHistoryCatalog.OpenContentAsync" /> 读取指定会话的全部历史时间线条目。</para>
    ///     <para>Reads all history timeline items for a session through <see cref="SessionHistoryCatalog.OpenContentAsync" />.</para>
    /// </summary>
    internal async Task<IReadOnlyList<SessionHistoryItem>> ReadHistoryItemsAsync(
        string sessionId, CancellationToken cancellationToken = default)
    {
        var runtime = await SessionStoreRuntime.OpenExistingAsync(Root, cancellationToken, sessionId)
                                               .ConfigureAwait(false);
        var catalog = await SessionHistoryCatalog.OpenContentAsync(runtime.Database, sessionId, cancellationToken)
                                                 .ConfigureAwait(false);
        var request = new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                               SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes);
        var window = await catalog.ReadWindowAsync(request, cancellationToken).ConfigureAwait(false);
        Assert.That(window.HasEarlier, Is.False);
        Assert.That(window.Overflow, Is.Empty);
        var hydrated = new List<SessionHistoryItem>(window.Items.Count);
        foreach (var item in window.Items)
        {
            var current = item;
            if (current.Kind == SessionHistoryKind.Tool && current.ArgumentsJson is null)
            {
                var args = await catalog
                                .ReadContentToolArgumentsAsync(current.Id, SessionHistoryPagingLimits.MaxPageBytes,
                                                               cancellationToken)
                                .ConfigureAwait(false);
                if (args is not null) current = current with { ArgumentsJson = args };
            }

            if (current.ContentRow is { HasReasoning: true } && current.Reasoning is null)
            {
                var reasoning = await catalog
                                     .ReadContentReasoningAsync(current.Id, SessionHistoryPagingLimits.MaxPageBytes,
                                                                cancellationToken)
                                     .ConfigureAwait(false);
                if (reasoning is not null) current = current with { Reasoning = reasoning };
            }

            hydrated.Add(current);
        }

        return hydrated;
    }

    /// <summary>
    ///     <para>打开已校验的 v3 只读/查询连接，供测试核验持久化表不变量。</para>
    ///     <para>Opens a verified v3 SQLite connection for tests asserting persisted table invariants.</para>
    /// </summary>
    internal Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
        Database.OpenVerifiedV3ConnectionAsync(cancellationToken);

    /// <summary>
    ///     <para>读取会话各表的原始字段，供泄露检查与续聊前后逐行比较。</para>
    ///     <para>Reads raw session fields across tables for leak checks and row comparisons after resume.</para>
    /// </summary>
    internal async Task<List<string>> ReadRowsAsync(string sessionId, CancellationToken cancellationToken)
    {
        AssertNoLegacyArtifacts();
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.name FROM sqlite_schema m
            WHERE m.type = 'table' AND EXISTS (
                SELECT 1 FROM pragma_table_info(m.name) WHERE name = 'session_id')
            """;
        var tables = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) tables.Add(reader.GetString(0));

        var rows = new List<string>();
        command.Parameters.AddWithValue("$id", sessionId);
        foreach (var table in tables)
        {
            command.CommandText = $"SELECT * FROM \"{table.Replace("\"", "\"\"")}\" WHERE session_id = $id";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var fields = new object[reader.FieldCount];
            while (await reader.ReadAsync(cancellationToken))
            {
                reader.GetValues(fields);
                for (var i = 0; i < fields.Length; i++)
                    if (fields[i] is byte[] bytes)
                        fields[i] = $"blob:{Convert.ToHexString(bytes)}:{Encoding.UTF8.GetString(bytes)}";
                rows.Add(table + "|" + string.Join("|", fields));
            }
        }

        Assert.That(rows, Has.Some.StartsWith("session|"));
        return rows;
    }

    /// <summary>
    ///     <para>断言测试存储目录树中不存在任何旧 JSONL、旧快照或独立索引文件。</para>
    ///     <para>Asserts that no legacy JSONL, snapshot, or standalone index files exist under the store directory.</para>
    /// </summary>
    internal void AssertNoLegacyArtifacts()
    {
        foreach (var path in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(path);
            Assert.That(path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase), Is.False,
                        $"Unexpected legacy JSONL artifact: {path}");
            Assert.That(path.EndsWith(".session.json", StringComparison.OrdinalIgnoreCase), Is.False,
                        $"Unexpected legacy snapshot artifact: {path}");
            Assert.That(name.StartsWith("session-index.db", StringComparison.OrdinalIgnoreCase), Is.False,
                        $"Unexpected legacy index artifact: {path}");
        }
    }

    public void Dispose() => _directory.Dispose();

    private sealed class AllowAllTestApprover : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation));
    }
}
