using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         以真实子进程（TinyHarness.IndexProbe）验证索引跨进程一致性：子进程新提交不被父进程旧快照
///         回退、提交经 data_version 跨进程可见、独占锁下写等待有界而读者与业务提交保持可用。
///     </para>
///     <para>
///         Verifies index cross-process consistency with a real child process (TinyHarness.IndexProbe): child
///         commits never regress to parent stale snapshots, commits surface through data_version, and under an
///         exclusive lock writes wait bounded while readers and business commits stay available.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         探针可执行文件先复制到隔离测试目录再启动，避免直接运行仓库内构建产物；
///         夹具仅位于 %TEMP%，不触碰真实用户数据。
///     </para>
///     <para>
///         The probe executable is copied into an isolated test directory before launch rather than run from the
///         repository build output; fixtures live only under %TEMP% and never touch real user data.
///     </para>
/// </remarks>
public class SessionIndexCrossProcessTests
{
    private static readonly SessionModelIdentity Identity =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    /// <summary>
    ///     <para>子进程以更大序号条件提交后，父进程旧快照的推进与重建写入均被拒绝，且经 data_version 可见。</para>
    ///     <para>
    ///         After the child conditionally commits a larger sequence, both the parent's stale advance and
    ///         rebuild writes are rejected, and the commit surfaces through data_version.
    ///     </para>
    /// </summary>
    [Test]
    public async Task CrossProcess_ChildFresherCommit_IsNotOverwrittenByStaleParentWrites()
    {
        using var dir   = new TestTempDir();
        var       store = Path.Combine(dir.Root, "store");
        Directory.CreateDirectory(store);
        var sessionId = await SeedPendingSessionAsync(store, Path.Combine(dir.Root, "workspace"));
        var index     = new SessionIndexStore(store);
        await new SessionIndexReconciler(index).ReconcileAsync(CancellationToken.None);
        var committed = await index.GetRowAsync(sessionId, CancellationToken.None);
        Assert.That(committed!.State, Is.EqualTo(SessionIndexEntryState.Current));
        Assert.That(committed.Summary, Is.Not.Null);

        await using var watcher = await index.OpenVersionWatcherAsync(CancellationToken.None);
        var             before  = await watcher.ReadAsync(CancellationToken.None);

        var (exit, output) = await IndexProbeProcess.RunAsync(dir.Root, "write-summary", store, sessionId,
                                                 (committed.Summary!.CommitSequence + 5).ToString(),
                                                 (committed.Summary.IndexedBytes    + 64).ToString(),
                                                 "child fresher commit");
        Assert.That(exit, Is.EqualTo(0), output);
        Assert.That(output, Does.Contain("applied=1"));

        Assert.That(await watcher.ReadAsync(CancellationToken.None), Is.Not.EqualTo(before),
                    "跨进程提交必须通过 data_version 可见。");

        // 父进程以子进程写入前的旧快照重放提交推进与重建写入，均不得回退新快照。
        Assert.That(await index.TryAdvanceFromCommitAsync(committed.Summary, committed.SourceLength,
                                                          committed.SourceModifiedUtc, CancellationToken.None),
                    Is.False, "旧序号的提交推进必须被拒绝。");
        await index.WriteSummaryAsync(committed.Summary, committed.SourceLength, committed.SourceModifiedUtc,
                                      CancellationToken.None);
        var row = await index.GetRowAsync(sessionId, CancellationToken.None);
        Assert.That(row!.Summary!.Title, Is.EqualTo("child fresher commit"));
        Assert.That(row.Summary.CommitSequence, Is.EqualTo(committed.Summary.CommitSequence + 5));
        Assert.That(row.State, Is.EqualTo(SessionIndexEntryState.Current));
    }

    /// <summary>
    ///     <para>
    ///         子进程独占锁住索引期间：索引写等待有界并以异常收场，writer 业务提交不受阻塞且失败留痕，
    ///         子进程退出后对账追平。
    ///     </para>
    ///     <para>
    ///         While the child holds an exclusive index lock: index writes wait bounded and end in an exception,
    ///         writer business commits stay unblocked with the failure recorded, and reconciliation catches up
    ///         after the child exits.
    ///     </para>
    /// </summary>
    [Test]
    public Task CrossProcess_ExclusiveChildLock_BoundsIndexWrites_WhileBusinessCommitStaysHealthy() =>
        AssertLockAndRecoveryAsync("store");

    /// <summary>
    ///     <para>索引路径超出默认 Windows VFS 字节预算时，父子进程仍须竞争同一把写锁并在释放后追平。</para>
    ///     <para>Beyond the default Windows VFS byte limit, both processes must still contend for one lock and catch up after release.</para>
    /// </summary>
    [Test]
    [Platform("Win")]
    public Task CrossProcess_LongPath_ExclusiveChildLock_RecoversOnFirstReconciliation() =>
        AssertLockAndRecoveryAsync(Path.Combine(new string('会', 180), new string('话', 180)));

    private static async Task AssertLockAndRecoveryAsync(string relativeStore)
    {
        using var dir       = new TestTempDir();
        var       store     = dir.CreateDirectory(relativeStore);
        var       sessionId = await SeedPendingSessionAsync(store, Path.Combine(dir.Root, "workspace"));
        var       index     = new SessionIndexStore(store);
        var       token     = TestContext.CurrentContext.CancellationToken;
        await new SessionIndexReconciler(index).ReconcileAsync(token);
        var row         = TestAssert.NotNull(await index.GetRowAsync(sessionId, token));
        var stale       = TestAssert.NotNull(row.Summary);
        var log         = Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix);
        var bytesBefore = new FileInfo(log).Length;
        var updater     = new SessionIndexUpdater(index);

        try
        {
            await RunWithLockAsync(dir.Root, store, "15000", async () =>
            {
                var commitWatch = Stopwatch.StartNew();
                using (var writer = await SessionStoreWriter.OpenExistingAsync(store, sessionId, null, token,
                                                                               updater.HandleBatchCommittedAsync))
                {
                    await writer.AppendRecordsAsync([NoProjectAssignmentRecord()], token);
                }

                commitWatch.Stop();
                TestContext.Out.WriteLine($"commit={commitWatch.Elapsed} LastFailure={updater.LastFailure}");
                Assert.That(new FileInfo(log).Length, Is.GreaterThan(bytesBefore), "业务提交不得因索引锁失败或长期阻塞。");
                Assert.That(updater.LastFailure, Is.Not.Null, "持锁窗口内的索引推进失败必须留痕。");
                Assert.That(commitWatch.Elapsed.TotalSeconds, Is.LessThan(30), "业务提交的索引等待必须有界。");

                var writeWatch = Stopwatch.StartNew();
                var error = await TestAssert.ThrowsAsync<SessionIndexException>(() =>
                    index.WriteSummaryAsync(stale, row.SourceLength, row.SourceModifiedUtc, token));
                writeWatch.Stop();
                var sqlite = TestAssert.TypeOf<SqliteException>(error.InnerException);
                TestContext.Out.WriteLine($"write={writeWatch.Elapsed} " +
                                          $"SQLite={sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode}");
                Assert.That(sqlite.SqliteErrorCode, Is.EqualTo(5), "应因其他进程持锁返回 SQLITE_BUSY。");
                Assert.That(writeWatch.Elapsed.TotalSeconds, Is.LessThan(20), "索引写锁等待必须有界。");
            }, token);

            var report = await new SessionIndexReconciler(index).ReconcileAsync(token);
            TestContext.Out.WriteLine($"{report} Notes=[{string.Join(", ", report.Notes)}]");
            Assert.That(report.Rebuilt, Is.EqualTo(1), "锁释放后对账追平持锁期间的变化。");
            Assert.That(report.Availability.Status, Is.EqualTo(SessionIndexAvailabilityStatus.Available));
            Assert.That(report.Notes, Is.Empty);
            await AssertCaughtUpAsync(index, sessionId, token);
        }
        catch (Exception ex)
        {
            await RecordFailureAsync(store, ex);
            throw;
        }
    }

    /// <summary>
    ///     <para>持锁进程被强制终止后，新进程首次对账必须从业务日志恢复索引。</para>
    ///     <para>After a lock holder is killed, a fresh process must catch up from the log on its first reconciliation.</para>
    /// </summary>
    [Test]
    public async Task CrossProcess_TerminatedLockHolder_FreshProcessReconcilesCommittedLog()
    {
        using var dir       = new TestTempDir();
        var       store     = dir.CreateDirectory("store");
        var       sessionId = await SeedPendingSessionAsync(store, Path.Combine(dir.Root, "workspace"));
        var       index     = new SessionIndexStore(store);
        var       token     = TestContext.CurrentContext.CancellationToken;
        var initial = await new SessionIndexReconciler(index).ReconcileAsync(token);
        Assert.That(initial.Rebuilt, Is.EqualTo(1));
        try
        {
            await RunWithLockAsync(dir.Root, store, "15000", async () =>
            {
                var updater = new SessionIndexUpdater(index);
                using var writer = await SessionStoreWriter.OpenExistingAsync(store, sessionId, null, token,
                                                                             updater.HandleBatchCommittedAsync);
                await writer.AppendRecordsAsync([NoProjectAssignmentRecord()], token);
                Assert.That(updater.LastFailure, Is.Not.Null);
            }, token, terminate: true);

            var (exit, output) = await IndexProbeProcess.RunAsync(dir.Root, "reconcile", store, "--diagnostics");
            TestContext.Out.WriteLine(output);
            Assert.That(exit, Is.Zero, output);
            Assert.That(output, Does.Contain("availability=Available sources=1 rebuilt=1 "));
            Assert.That(output.TrimEnd(), Does.EndWith(" unchanged=0 detail=none notes=[]"));
            await AssertCaughtUpAsync(index, sessionId, token);
        }
        catch (Exception ex)
        {
            await RecordFailureAsync(store, ex);
            throw;
        }
    }

    /// <summary>
    ///     <para>索引不可用时保留同轮的 SQLite 主码与扩展码，不输出数据库路径。</para>
    ///     <para>Preserves both SQLite codes from an unavailable index without printing the database path.</para>
    /// </summary>
    [Test]
    public async Task CrossProcess_ReconcileDamagedIndex_ReportsAvailabilityCodes()
    {
        using var dir   = new TestTempDir();
        var       store = dir.CreateDirectory("store");
        await File.WriteAllTextAsync(SessionIndexStore.PathFor(store), "invalid sqlite database",
                                     TestContext.CurrentContext.CancellationToken);

        var (exit, output) = await IndexProbeProcess.RunAsync(dir.Root, "reconcile", store, "--diagnostics");
        Assert.That(exit, Is.Zero, output);
        Assert.That(output.TrimEnd(), Is.EqualTo("availability=Damaged sources=0 rebuilt=0 removed=0 " +
                                                 "markedFailed=0 archiveSynced=False unchanged=0 " +
                                                 "detail=SQLite 26/26 notes=[]"));
    }

    /// <summary>
    ///     <para>验证默认输出不变，诊断输出保留跳过数和写入错误码，不回显会话、路径或触发器消息。</para>
    ///     <para>Checks legacy output and reports skips and write codes without session, path, or trigger text.</para>
    /// </summary>
    [Test]
    public async Task CrossProcess_ReconcileRejectedWrite_ReportsUnchangedAndRedactedNote()
    {
        using var dir   = new TestTempDir();
        var       store = dir.CreateDirectory("store");
        await SeedPendingSessionAsync(store, Path.Combine(dir.Root, "workspace"));
        var (initialExit, initialOutput) = await IndexProbeProcess.RunAsync(dir.Root, "reconcile", store);
        Assert.That(initialExit, Is.Zero, initialOutput);
        Assert.That(initialOutput.TrimEnd(), Is.EqualTo("availability=Available sources=1 rebuilt=1 removed=0 " +
                                                        "markedFailed=0 archiveSynced=True"));

        await SeedPendingSessionAsync(store, Path.Combine(dir.Root, "workspace"));
        await ExecuteIndexSqlAsync(store, """
            CREATE TRIGGER reject_summary BEFORE INSERT ON session_summary
            BEGIN
                SELECT RAISE(ABORT, 'private trigger message');
            END;
            """);

        var (exit, output) = await IndexProbeProcess.RunAsync(dir.Root, "reconcile", store, "--diagnostics");
        Assert.That(exit, Is.Zero, output);
        Assert.That(output.TrimEnd(), Is.EqualTo("availability=Available sources=2 rebuilt=0 removed=0 " +
                                                 "markedFailed=0 archiveSynced=True unchanged=1 " +
                                                 "detail=none notes=[reconcile:SQLite 19]"));
    }

    /// <summary>
    ///     <para>列举索引行时抛出的异常没有对账报告，仍应保留异常类型和双码并隐藏路径。</para>
    ///     <para>When listing rows throws before a report exists, retain exception types and codes without paths.</para>
    /// </summary>
    [Test]
    public async Task CrossProcess_ReconcileMissingSummaryTable_ReportsRedactedExceptionChain()
    {
        using var dir   = new TestTempDir();
        var       store = dir.CreateDirectory("store");
        await new SessionIndexStore(store).InitializeAsync(TestContext.CurrentContext.CancellationToken);
        await ExecuteIndexSqlAsync(store, "ALTER TABLE session_summary RENAME TO private_summary");

        var (exit, output) = await IndexProbeProcess.RunAsync(dir.Root, "reconcile", store, "--diagnostics");
        Assert.That(exit, Is.EqualTo(1), output);
        Assert.That(output, Does.Contain("SessionIndexException").And.Contain("SqliteException SQLite 1/1"));
        Assert.That(output, Does.Not.Contain(store).And.Not.Contain("no such table"));
    }

    /// <summary>
    ///     <para>子进程独占写锁期间索引读者保持可用：可用性报告正常、行与健康摘要查询有界返回。</para>
    ///     <para>
    ///         While the child holds an exclusive write lock, index readers stay available: availability reports
    ///         healthy and row and healthy-summary queries return bounded.
    ///     </para>
    /// </summary>
    [Test]
    public async Task CrossProcess_ExclusiveChildLock_KeepsReaderAvailableAndQueriesServing()
    {
        using var dir   = new TestTempDir();
        var       store = Path.Combine(dir.Root, "store");
        Directory.CreateDirectory(store);
        await SeedPendingSessionAsync(store, Path.Combine(dir.Root, "workspace"));
        await SeedPendingSessionAsync(store, Path.Combine(dir.Root, "workspace"));
        var index = new SessionIndexStore(store);
        await new SessionIndexReconciler(index).ReconcileAsync(CancellationToken.None);

        var token = TestContext.CurrentContext.CancellationToken;
        await RunWithLockAsync(dir.Root, store, "8000", async () =>
        {
            var readWatch    = Stopwatch.StartNew();
            var availability = await index.GetAvailabilityAsync(token);
            Assert.That(availability.Status, Is.EqualTo(SessionIndexAvailabilityStatus.Available),
                        "WAL 读取不得因独占写锁受阻。");
            var rows      = await index.ListRowsAsync(token);
            var summaries = await index.ListSummariesAsync(new SessionSummaryQuery(), token);
            readWatch.Stop();
            Assert.That(rows, Has.Count.EqualTo(2));
            Assert.That(summaries, Has.Count.EqualTo(2));
            Assert.That(readWatch.Elapsed.TotalSeconds, Is.LessThan(15), "持锁期间的读者等待必须有界。");
        }, token);
    }

    /// <summary>
    ///     <para>向 store 提交一份仅有会话身份批次的合法日志；归属保持待初始化。</para>
    ///     <para>
    ///         Commits one valid log holding only the session-identity batch into the store; ownership stays
    ///         pending initialization.
    ///     </para>
    /// </summary>
    private static async Task<string> SeedPendingSessionAsync(string store, string workspaceRoot)
    {
        var       sessionId = Guid.NewGuid().ToString("N");
        var       session   = new ChatSession(sessionId, workspaceRoot, Identity);
        using var writer    = new SessionStoreWriter(store, sessionId);
        await writer.CommitAsync(session, new ConversationContext(new ContextOptions()), CancellationToken.None);
        return sessionId;
    }

    /// <summary>
    ///     <para>构造一条显式无项目归属记录，模拟归属整理对待初始化会话的业务写入。</para>
    ///     <para>
    ///         Builds one explicit no-project assignment record, mimicking organize's business write to a
    ///         pending-initialization session.
    ///     </para>
    /// </summary>
    private static SessionLogRecord NoProjectAssignmentRecord() =>
        new(string.Empty, "project-assignment",
            JsonSerializer.SerializeToElement(new SessionLogProjectAssignment(
                SessionLogProjectAssignment.SchemaName, SessionLogProjectAssignment.NoProject),
                SessionLogJsonContext.Default.SessionLogProjectAssignment));

    private static async Task ExecuteIndexSqlAsync(string store, string sql)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = SessionIndexStore.PathFor(store),
            Pooling    = false
        };
        await using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task AssertCaughtUpAsync(SessionIndexStore index, string sessionId, CancellationToken token)
    {
        var stored = TestAssert.NotNull(await SessionStoreReader.ReadAsync(index.StoreDirectory, sessionId, token));
        var row    = TestAssert.NotNull(await index.GetRowAsync(sessionId, token));
        var log    = Path.Combine(index.StoreDirectory, sessionId + SessionStoreWriter.LogFileSuffix);
        var length = new FileInfo(log).Length;
        Assert.That(row.State, Is.EqualTo(SessionIndexEntryState.Current));
        var summary = TestAssert.NotNull(row.Summary);
        Assert.That(summary.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.NoProject));
        Assert.That(summary.CommitSequence, Is.EqualTo(stored.CommitSequence));
        Assert.That(row.SourceLength, Is.EqualTo(length));
        Assert.That(summary.IndexedBytes, Is.EqualTo(length));
    }

    /// <summary>
    ///     <para>在真实独占锁下执行断言。仅崩溃测试或异常收尾时强制终止探针。</para>
    ///     <para>Runs assertions under a real exclusive lock. Kills the probe only for crash tests or exceptional cleanup.</para>
    /// </summary>
    private static async Task RunWithLockAsync(
        string root, string store, string milliseconds, Func<Task> whileLocked,
        CancellationToken token, bool terminate = false)
    {
        var mode = terminate ? "hold-lock" : "hold-lock-until-release";
        using var process = IndexProbeProcess.Start(root, [mode, store, milliseconds], redirectInput: !terminate);
        var error = process.StandardError.ReadToEndAsync();
        var ready = process.StandardOutput.ReadLineAsync();
        string output;
        try
        {
            Assert.That(await ready.WaitAsync(TimeSpan.FromSeconds(10), token), Is.EqualTo("locked"));
            await whileLocked();
            Assert.That(process.HasExited, Is.False, "探针提前退出。");
            if (terminate)
                process.Kill(true);
            else
                await process.StandardInput.WriteLineAsync("release".AsMemory(), token);

            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally
        {
            await IndexProbeProcess.StopIfRunningAsync(process);
            var firstLine = await ready;
            output        = await process.StandardOutput.ReadToEndAsync();
            TestContext.Out.WriteLine($"probe={process.Id} exit={process.ExitCode} at={process.ExitTime:O} " +
                                      $"stdout=[{firstLine}, {output.Trim()}] stderr=[{await error}]");
        }

        if (terminate)
        {
            Assert.That(process.ExitCode, Is.Not.Zero);
            Assert.That(output, Is.Empty);
        }
        else
        {
            Assert.That(process.ExitCode, Is.Zero);
            Assert.That(output.Trim(), Is.EqualTo("released"));
        }
    }

    private static async Task RecordFailureAsync(string store, Exception error)
    {
        if (error.GetBaseException() is SqliteException sqlite)
            TestContext.Out.WriteLine($"SQLite={sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode}");

        try
        {
            // 仅包含本次生成的单会话测试数据，随失败结果保留，不在临时目录外散建文件。
            using var snapshot = new MemoryStream();
            await ZipFile.CreateFromDirectoryAsync(store, snapshot, CancellationToken.None);
            TestContext.Out.WriteLine($"store.zip (base64)={Convert.ToBase64String(snapshot.ToArray())}");
        }
        catch (Exception ex)
        {
            TestContext.Out.WriteLine($"Failed to capture store: {ex}");
        }
    }
}
