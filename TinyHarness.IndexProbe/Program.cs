using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.IndexProbe;

/// <summary>
///     <para>
///         会话索引探针：以独立进程操作单个 store 的列表索引，供跨进程竞争测试与仓库外原生产物
///         smoke 使用。全部模式只触碰调用方给定的隔离目录，不读取或改写真实用户数据。
///     </para>
///     <para>
///         The session index probe: a separate process operating one store's list index for cross-process
///         contention tests and out-of-repo native-artifact smokes. Every mode touches only the isolated
///         directory supplied by the caller and never reads or rewrites real user data.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         模式契约（输出均为单行，进程退出码 0 表示成功）：
///         <c>create-log &lt;store&gt; &lt;count&gt;</c> 写入 count 份仅含会话身份批次的最小合法日志；
///         <c>append-log &lt;store&gt; &lt;sessionId&gt;</c> 向尚未归属的既有日志追加一条无项目归属记录；
///         <c>reconcile &lt;store&gt; [--diagnostics]</c> 执行一轮对账并打印计数，可附加同轮脱敏诊断；
///         <c>list &lt;store&gt;</c> 打印可用性、行数与默认视图摘要数；
///         <c>write-summary &lt;store&gt; &lt;sessionId&gt; &lt;sequence&gt; &lt;bytes&gt; &lt;title&gt;</c>
///         条件提交一条更新并打印是否应用；
///         <c>hold-lock &lt;store&gt; &lt;ms&gt;</c> 独占锁住索引数据库指定时长；
///         <c>hold-lock-until-release &lt;store&gt; &lt;ms&gt;</c> 等待标准输入的 release 行，超时失败；
///         <c>corrupt-index &lt;store&gt;</c> 把索引数据库文件覆写为垃圾字节；
///         <c>catalog-create &lt;store&gt; &lt;workspaceRoot&gt;</c> 经 SessionStoreRuntimeOrganization 创建或复用项目并打印项目 ID 与修订号；
///         <c>catalog-rename &lt;store&gt; &lt;projectId&gt; &lt;newName&gt;</c> 读取目录册当前修订号后改名并打印新修订号。
///     </para>
///     <para>
///         Mode contract (single-line output, exit code 0 on success):
///         <c>create-log &lt;store&gt; &lt;count&gt;</c> writes count minimal valid logs holding only the
///         session-identity batch; <c>append-log &lt;store&gt; &lt;sessionId&gt;</c> appends one no-project
///         assignment record to an unassigned existing log; <c>reconcile &lt;store&gt; [--diagnostics]</c> runs one
///         reconciliation round and prints counts with optional redacted diagnostics from that round;
///         <c>list &lt;store&gt;</c> prints availability, row count, and default-view summary count;
///         <c>write-summary &lt;store&gt; &lt;sessionId&gt; &lt;sequence&gt; &lt;bytes&gt; &lt;title&gt;</c>
///         conditionally commits one update and prints whether it applied;
///         <c>hold-lock &lt;store&gt; &lt;ms&gt;</c> holds an exclusive lock on the index database for the given
///         duration; <c>hold-lock-until-release &lt;store&gt; &lt;ms&gt;</c> waits for a release line on stdin
///         and fails on timeout; <c>corrupt-index &lt;store&gt;</c> overwrites the index database file with garbage bytes;
///         <c>catalog-create &lt;store&gt; &lt;workspaceRoot&gt;</c> creates or reuses a project through SessionStoreRuntimeOrganization and
///         prints the project ID and revision;
///         <c>catalog-rename &lt;store&gt; &lt;projectId&gt; &lt;newName&gt;</c> renames after reading the catalog's
///         current revision and prints the new revision.
///     </para>
/// </remarks>
internal static partial class Program
{
    /// <summary>
    ///     <para>按模式分发执行；未知模式与非法参数以非零退出码失败并写 stderr。</para>
    ///     <para>
    ///         Dispatches by mode; unknown modes and invalid arguments fail with a non-zero exit code and a
    ///         stderr message.
    ///     </para>
    /// </summary>
    /// <param name="args">
    ///     <para>模式名及其参数；首个参数为模式名。</para>
    ///     <para>The mode name followed by its arguments; the first argument selects the mode.</para>
    /// </param>
    /// <returns>
    ///     <para>成功返回 0；任何失败返回 1。</para>
    ///     <para>Zero on success; one on any failure.</para>
    /// </returns>
    private static async Task<int> Main(string[] args)
    {
        var entryTimestamp = Stopwatch.GetTimestamp();
        var diagnostics = args is ["reconcile", _, "--diagnostics"];
        try
        {
            if (args.Length == 0) throw new ArgumentException("A probe mode is required.");
            // 各模式参数个数固定；缺失时报用法错误而非 IndexOutOfRangeException。未知模式仍由下方分发报错。
            var requiredArgCount = args[0] switch
            {
                "create-log" or "append-log" or "hold-lock" or "catalog-create" => 3,
                "hold-lock-until-release"                                       => 3,
                "write-summary"                                                 => 6,
                "sandbox-provision-timeout"                                     => 6,
                "reconcile" or "list" or "corrupt-index" or "sleep"             => 2,
                "catalog-rename"                                                => 4,
                "cold-read"                                                     => 5,
                "content-crash-probe"                                           => 5,
                "core-crash-probe"                                              => 5,
                "content-write-amp"                                             => 3,
                "content-side-effect-amp"                                       => 3,
                "content-profile"                                               => 4,
                "content-natural-write-total"                                    => 4,
                "content-read-cold"                                             => 5,
                "content-read-warm"                                             => 5,
                "content-contend-worker"                                        => 9,
                "content-lock-holder"                                           => 5,
                "content-lock-waiter"                                           => 10,
                "content-native-smoke"                                          => 2,
                _                                                               => 1
            };
            if (args.Length < requiredArgCount)
                throw new ArgumentException($"Mode '{args[0]}' requires {requiredArgCount} arguments.");
            return args[0] switch
            {
                "create-log" => await CreateLogAsync(args[1], ParsePositive(args, 2, "count")),
                "append-log" => await AppendLogAsync(args[1], args[2]),
                "reconcile"  => await ReconcileAsync(args[1], diagnostics),
                "list"       => await ListAsync(args[1]),
                "write-summary" => await WriteSummaryAsync(args[1], args[2], args[3], args[4],
                                                           string.Join(' ', args.Skip(5))),
                "hold-lock" or "hold-lock-until-release" =>
                    await HoldLockAsync(args[1], ParsePositive(args, 2, "milliseconds"),
                                        args[0] == "hold-lock-until-release"),
                "corrupt-index"             => CorruptIndex(args[1]),
                "catalog-create"            => await CatalogCreateAsync(args[1], args[2]),
                "catalog-rename"            => await CatalogRenameAsync(args[1], args[2], string.Join(' ', args.Skip(3))),
                "sleep"                     => await SleepAsync(ParsePositive(args, 1, "milliseconds")),
                "cold-read"                 => await ColdReadAsync(args[1], args[2], args[3], args[4], entryTimestamp),
                "content-crash-probe"       => await ContentCrashProbeAsync(args[1], args[2], args[3], args[4]),
                "core-crash-probe"          => await CoreCrashProbeAsync(args[1], args[2], args[3], args[4]),
                "content-write-amp"         => await ContentWriteAmpBenchmarkAsync(
                    args[1], ParsePositive(args, 2, "calls"), args.Length >= 4 ? ParsePositive(args, 3, "runs") : 1),
                "content-side-effect-amp"   => await ContentSideEffectAmpBenchmarkAsync(
                    args[1], ParsePositive(args, 2, "calls"), args.Length >= 4 ? ParsePositive(args, 3, "runs") : 1),
                "content-natural-write-total" => await ContentNaturalWriteTotalAsync(
                    args[1], ParsePositive(args, 2, "calls"), ParsePositive(args, 3, "runs")),
                "content-profile"           => await ContentProfileAsync(
                    args[1], ParsePositive(args, 2, "calls"), ParsePositive(args, 3, "runs"),
                    args.Length >= 5 && args[4] == "1"),
                "content-read-cold"         => await ContentReadColdAsync(
                    args[1], args[2], args[3], args[4], entryTimestamp),
                "content-read-warm"         => await ContentReadWarmAsync(
                    args[1], args[2], args[3], ParsePositive(args, 4, "repeats")),
                "content-contend-worker"    => await ContentContendWorkerAsync(
                    args[1], args[2], args[3], args[4], args[5], args[6],
                    ParsePositive(args, 7, "iterations"), args[8],
                    args.Length >= 10 && int.TryParse(args[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var delayMs)
                        ? delayMs : 5),
                "content-lock-holder"       => await ContentLockHolderAsync(
                    args[1], args[2], args[3], ParsePositive(args, 4, "maxHoldMs")),
                "content-lock-waiter"       => await ContentLockWaiterAsync(
                    args[1], args[2], args[3], args[4], args[5], args[6],
                    long.Parse(args[7], CultureInfo.InvariantCulture), args[8], args[9]),
                "content-native-smoke"      => await ContentNativeSmokeAsync(args[1]),
                "sandbox-provision-timeout" => await SandboxProvisionTimeoutAsync(args[1], args[2], args[3],
                                                                                  ParsePositive(args, 4, "milliseconds"),
                                                                                  args[5]),
                _                           => throw new ArgumentException($"Unknown probe mode '{args[0]}'.")
            };
        }
        catch (Exception ex) when (diagnostics)
        {
            // 尚未形成报告时保留异常链和栈帧，省略可能含路径或用户内容的消息与源文件信息。
            for (Exception? error = ex; error is not null; error = error.InnerException)
            {
                var codes = error is SqliteException sqlite
                    ? $" SQLite {sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode}"
                    : "";
                Console.Error.WriteLine($"{error.GetType().Name}{codes}");
                Console.Error.WriteLine(new StackTrace(error, false));
            }

            return 1;
        }
        catch (Exception ex)
        {
            // 只写完整异常一次，供测试断言输出诊断；不再附加单行摘要。
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    private static int ParsePositive(string[] args, int index, string name)
    {
        if (args.Length <= index || !int.TryParse(args[index], out var value) || value <= 0)
            throw new ArgumentException($"A positive integer {name} is required at position {index}.");
        return value;
    }

    /// <summary>
    ///     <para>写入 count 份仅含会话身份批次的最小合法日志，不含对话与运行事实，不调用任何模型。</para>
    ///     <para>
    ///         Writes count minimal valid logs holding only the session-identity batch — no conversation or run
    ///         facts, and no model invocation.
    ///     </para>
    /// </summary>
    private static async Task<int> CreateLogAsync(string store, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var sessionId = RandomSessionId();
            var session = new ChatSession(sessionId, "probe-workspace",
                                          new SessionModelIdentity("offline", "https://offline.invalid/v1",
                                                                   ChatApiKind.ChatCompletions));
            using var writer = new SessionStoreWriter(store, sessionId);
            await writer.CommitAsync(session, new ConversationContext(new ContextOptions()), CancellationToken.None)
                        .ConfigureAwait(false);
        }

        Console.Out.WriteLine($"created={count}");
        return 0;
    }

    /// <summary>
    ///     <para>
    ///         向尚未归属的既有日志追加一条无项目归属记录，使来源长度与修改时间变化，触发索引重建判断。
    ///     </para>
    ///     <para>
    ///         Appends one no-project assignment record to an unassigned existing log, changing the source length
    ///         and modification time to trigger the index rebuild decision.
    ///     </para>
    /// </summary>
    private static async Task<int> AppendLogAsync(string store, string sessionId)
    {
        using var writer =
            await SessionStoreWriter.OpenExistingAsync(store, sessionId, null, CancellationToken.None)
                                    .ConfigureAwait(false);
        await writer.AppendRecordsAsync([AssignmentRecord()], CancellationToken.None).ConfigureAwait(false);
        Console.Out.WriteLine("appended=1");
        return 0;
    }

    /// <summary>
    ///     <para>执行一轮对账并打印可用性与计数报告。</para>
    ///     <para>Runs one reconciliation round and prints availability plus the count report.</para>
    /// </summary>
    private static async Task<int> ReconcileAsync(string store, bool diagnostics)
    {
        var projection = new SessionListProjection(store);
        var report = await projection.ReconcileAsync(SessionIndexReconcileOptions.Default,
                                                     CancellationToken.None).ConfigureAwait(false);
        var output = $"availability={report.Availability.Status} sources={report.SourceCount} " +
                     $"rebuilt={report.Rebuilt} removed={report.Removed} "                      +
                     $"markedFailed={report.MarkedFailed} archiveSynced={report.ArchiveSynced}";
        if (diagnostics)
        {
            var detail = report.Availability.Detail is { } reason ? DescribeFailure(reason) : "none";
            var notes  = string.Join(", ", report.Notes.Select(DescribeNote));
            output += $" unchanged={report.Unchanged} detail={detail} notes=[{notes}]";
        }

        Console.Out.WriteLine(output);
        return 0;
    }

    private static string DescribeNote(string note)
    {
        var stage = note switch
        {
            _ when note.StartsWith("Reconciliation for session ", StringComparison.Ordinal) => "reconcile",
            _ when note.StartsWith("Failed to mark session ", StringComparison.Ordinal)     => "mark",
            _ when note.StartsWith("Failed to remove orphan ", StringComparison.Ordinal)    => "remove",
            _ when note.StartsWith("Skipped invalid session ", StringComparison.Ordinal)    => "filename",
            _ when note.StartsWith("Archive projection ", StringComparison.Ordinal)         => "archive",
            _ when note.StartsWith("Placement ", StringComparison.Ordinal)                  => "placement",
            _                                                                               => "other"
        };
        return $"{stage}:{DescribeFailure(note)}";
    }

    private static string DescribeFailure(string message)
    {
        // 报告仅保留字符串。优先取可用性检查附加的双码，否则只取 provider 主码，不回显路径或异常正文。
        var codes = AvailabilityCodes().Match(message);
        if (codes.Success) return codes.Groups[1].Value;
        var primary = ProviderCode().Match(message);
        if (primary.Success) return $"SQLite {primary.Groups[1].Value}";
        return message.StartsWith("Session index schema version ", StringComparison.Ordinal) ||
               message.StartsWith("Index schema version ", StringComparison.Ordinal)
            ? "schema"
            : "redacted";
    }

    [GeneratedRegex(@"\((SQLite [0-9]{1,3}/[0-9]{1,5})\)\z")]
    private static partial Regex AvailabilityCodes();

    [GeneratedRegex(@"(?:operation failed|could not be opened|schema version could not be read): SQLite Error ([0-9]{1,3}):")]
    private static partial Regex ProviderCode();

    /// <summary>
    ///     <para>打印索引可用性、总行数与默认视图健康摘要数。</para>
    ///     <para>Prints index availability, total row count, and default-view healthy summary count.</para>
    /// </summary>
    private static async Task<int> ListAsync(string store)
    {
        var projection       = new SessionListProjection(store);
        var availability     = await projection.GetAvailabilityAsync(CancellationToken.None).ConfigureAwait(false);
        var rows             = 0;
        var defaultSummaries = 0;
        if (availability.Status == SessionIndexAvailabilityStatus.Available)
        {
            rows = (await projection.ListRowsAsync(CancellationToken.None).ConfigureAwait(false)).Count;
            defaultSummaries = (await projection
                                     .ListSummariesAsync(new SessionSummaryQuery { Archived = false },
                                                         CancellationToken.None)
                                     .ConfigureAwait(false)).Count;
        }

        Console.Out.WriteLine($"availability={availability.Status} "                         +
                              (availability.Detail is { } detail ? $"detail={detail} " : "") +
                              $"rows={rows} defaultSummaries={defaultSummaries}");
        return 0;
    }

    /// <summary>
    ///     <para>按给定序号与字节条件提交一条更新；健康行只接受更新快照，被拒时不报错。</para>
    ///     <para>
    ///         Conditionally commits one update with the given sequence and bytes; healthy rows accept only fresher
    ///         snapshots, and rejection is not an error.
    ///     </para>
    /// </summary>
    private static async Task<int> WriteSummaryAsync(
        string store, string sessionId, string sequenceText, string bytesText, string title)
    {
        if (!long.TryParse(sequenceText, out var sequence) || sequence < 1)
            throw new ArgumentException("A positive commit sequence is required.");
        if (!long.TryParse(bytesText, out var bytes) || bytes < 0)
            throw new ArgumentException("A non-negative byte count is required.");

        var logPath    = Path.Combine(store, sessionId.ToLowerInvariant() + SessionStoreWriter.LogFileSuffix);
        var sourceInfo = new FileInfo(logPath);
        var summary = new SessionSummary
        {
            Id                     = sessionId.ToLowerInvariant(),
            WorkspaceRoot          = "probe-workspace",
            ProjectAssignmentState = SessionProjectAssignmentState.NoProject,
            Title                  = title,
            CreatedUtc             = TruncateToMilliseconds(DateTimeOffset.UtcNow),
            UpdatedUtc             = TruncateToMilliseconds(DateTimeOffset.UtcNow),
            LastActivityUtc        = TruncateToMilliseconds(DateTimeOffset.UtcNow),
            TurnCount              = 1,
            CommitSequence         = sequence,
            IndexedBytes           = bytes
        };
        var index = new SessionIndexStore(store);
        var source = sourceInfo.Exists
            ? (sourceInfo.Length, (DateTimeOffset?)new DateTimeOffset(sourceInfo.LastWriteTimeUtc))
            : (0L, null);
        var applied = await index.TryAdvanceFromCommitAsync(summary, source.Item1, source.Item2,
                                                            CancellationToken.None)
                                 .ConfigureAwait(false);
        Console.Out.WriteLine($"applied={(applied ? 1 : 0)}");
        return 0;
    }

    /// <summary>
    ///     <para>定时或按请求释放独占锁。仅在回滚并关闭连接后报告 released。</para>
    ///     <para>Releases the exclusive lock on a timer or on request. Reports released only after rollback and close.</para>
    /// </summary>
    private static async Task<int> HoldLockAsync(string store, int milliseconds, bool waitForRelease)
    {
        var databasePath = SessionIndexStore.PathFor(store);
        if (OperatingSystem.IsWindows() && Path.IsPathFullyQualified(databasePath))
            databasePath = Path.GetFullPath(databasePath);
        var connectionString = SessionSqlite.ConnectionString(databasePath, SqliteOpenMode.ReadWriteCreate);
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout=500; BEGIN EXCLUSIVE";
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            Console.Out.WriteLine("locked");
            Console.Out.Flush();
            if (waitForRelease)
            {
                // Console.In 的读取可能同步阻塞，不能让父进程失联时的超时也被阻塞。
                var input = await Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromMilliseconds(milliseconds))
                                      .ConfigureAwait(false);
                if (input != "release") throw new InvalidDataException("Expected release on stdin.");
            }
            else
            {
                await Task.Delay(milliseconds).ConfigureAwait(false);
            }

            command.CommandText = "ROLLBACK";
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        Console.Out.WriteLine("released");
        return 0;
    }

    /// <summary>
    ///     <para>把索引数据库覆写为垃圾字节，制造损坏索引供降级与恢复路径验证。</para>
    ///     <para>
    ///         Overwrites the index database with garbage bytes, producing a damaged index for degraded-path and
    ///         recovery verification.
    ///     </para>
    /// </summary>
    private static int CorruptIndex(string store)
    {
        var databasePath = SessionIndexStore.PathFor(store);
        File.WriteAllText(databasePath, "this is not a sqlite database");
        Console.Out.WriteLine("corrupted=1");
        return 0;
    }

    /// <summary>
    ///     <para>经 SessionStoreRuntimeOrganization 公开 API 为给定执行目录创建或复用项目，只写调用方给定的目录册。</para>
    ///     <para>
    ///         Creates or reuses the project for the given execution root through the public SessionStoreRuntimeOrganization API,
    ///         writing only the caller-supplied catalog.
    ///     </para>
    /// </summary>
    private static async Task<int> CatalogCreateAsync(string store, string workspaceRoot)
    {
        var database = (await SessionStoreRuntime.OpenOrInitializeAsync(store, CancellationToken.None)).Database;
        var project = await SessionStoreRuntimeOrganization
                           .GetOrCreateProjectAsync(database, workspaceRoot, null, CancellationToken.None)
                           .ConfigureAwait(false);
        Console.Out.WriteLine($"created={project.Id} revision={project.Revision}");
        return 0;
    }

    /// <summary>
    ///     <para>按当前目录册修订号改名项目；项目不存在或目录册损坏时以非零退出码失败。</para>
    ///     <para>
    ///         Renames a project against the catalog's current revision; a missing project or a damaged catalog
    ///         fails with a non-zero exit code.
    ///     </para>
    /// </summary>
    private static async Task<int> CatalogRenameAsync(string store, string projectId, string newName)
    {
        var database = (await SessionStoreRuntime.OpenExistingAsync(store, CancellationToken.None)).Database;
        var catalog     = await SessionStoreRuntimeOrganization.LoadProjectsAsync(database, CancellationToken.None).ConfigureAwait(false);
        var project = catalog.Projects.FirstOrDefault(item => item.Id == projectId) ??
                      throw new
                          ArgumentException($"Project '{projectId}' was not found in the catalog '{store}'.");
        var renamed = await SessionStoreRuntimeOrganization.RenameProjectAsync(database, projectId, newName, project.Revision, null,
                                                     CancellationToken.None).ConfigureAwait(false);
        Console.Out.WriteLine($"renamed={renamed.Id} revision={renamed.Revision}");
        return 0;
    }

    private static SessionLogRecord AssignmentRecord() =>
        new(string.Empty, "project-assignment",
            JsonSerializer.SerializeToElement(new SessionLogProjectAssignment(
                                                                              SessionLogProjectAssignment.SchemaName,
                                                                              SessionLogProjectAssignment.NoProject),
                                              SessionLogJsonContext.Default.SessionLogProjectAssignment));

    private static string RandomSessionId() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static DateTimeOffset TruncateToMilliseconds(DateTimeOffset value) =>
        new(value.UtcDateTime.Ticks - value.UtcDateTime.Ticks % TimeSpan.TicksPerMillisecond,
            TimeSpan.Zero);

    private static async Task<int> SleepAsync(int milliseconds)
    {
        await Task.Delay(milliseconds).ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    ///     <para>
    ///         在独立进程中执行一次只读会话冷开测量：区分进程启动、目录构建、真实尾窗与完整会话读取，
    ///         并输出 PID、耗时、峰值工作集、GC 次数增量与分配字节增量。
    ///     </para>
    ///     <para>
    ///         Runs one read-only session cold-start measurement in a separate process, separating process startup,
    ///         catalog load, real tail window, and full session read while reporting PID, timings, peak working set,
    ///         GC collection deltas, and allocated-byte delta.
    ///     </para>
    /// </summary>
    private static async Task<int> ColdReadAsync(
        string store, string sessionId, string operation, string parentStartTimestampText, long entryTimestamp)
    {
        if (!long.TryParse(parentStartTimestampText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                           out var parentStartTimestamp))
            throw new ArgumentException("A valid Stopwatch timestamp is required.", nameof(parentStartTimestampText));

        var startupMs   = Math.Max(0, Stopwatch.GetElapsedTime(parentStartTimestamp, entryTimestamp).TotalMilliseconds);
        var gc0Before   = GC.CollectionCount(0);
        var gc1Before   = GC.CollectionCount(1);
        var gc2Before   = GC.CollectionCount(2);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);

        double catalogMs = 0;
        double tailMs    = 0;
        double readMs    = 0;

        SessionHistoryCatalog? catalog  = null;
        HistoryWindow?         tail     = null;
        PersistedSession?      restored = null;

        // 核心计时与分配/GC 采样区间仅覆盖目标生产读取调用，不包含后续校验与摘要计算。
        switch (operation)
        {
            case "catalog-only":
            {
                var t0 = Stopwatch.GetTimestamp();
                catalog = await SessionHistoryCatalog.LoadAsync(store, sessionId, CancellationToken.None)
                                                     .ConfigureAwait(false)
                          ?? throw new InvalidDataException($"Session '{sessionId}' catalog returned null.");
                catalogMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                break;
            }
            case "catalog-tail":
            {
                var t0 = Stopwatch.GetTimestamp();
                catalog = await SessionHistoryCatalog.LoadAsync(store, sessionId, CancellationToken.None)
                                                     .ConfigureAwait(false)
                          ?? throw new InvalidDataException($"Session '{sessionId}' catalog returned null.");
                catalogMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

                var t1 = Stopwatch.GetTimestamp();
                tail = await catalog.ReadWindowAsync(
                    new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                             SessionHistoryReader.MaxPageItems, SessionHistoryReader.MaxPageBytes),
                    CancellationToken.None).ConfigureAwait(false);
                tailMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
                break;
            }
            case "reader-full":
            {
                var t0 = Stopwatch.GetTimestamp();
                restored = await SessionStoreReader.ReadAsync(store, sessionId, CancellationToken.None)
                                                   .ConfigureAwait(false)
                           ?? throw new InvalidDataException($"Session '{sessionId}' reader returned null.");
                readMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                break;
            }
            default:
                throw new ArgumentException($"Unknown cold-read operation '{operation}'.");
        }

        // 在任何后置校验与输出格式化之前立即捕获目标操作的分配量与 GC 增量。
        var allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        var gc0Delta   = GC.CollectionCount(0) - gc0Before;
        var gc1Delta   = GC.CollectionCount(1) - gc1Before;
        var gc2Delta   = GC.CollectionCount(2) - gc2Before;

        // 以下后置完整性信息在计时与分配采样之后提取，不污染核心指标。
        var metaSessionId     = catalog?.Metadata.SessionId ?? restored?.Id ?? "-";
        var commitSeq         = catalog?.ReliableUpperSequence ?? restored?.CommitSequence ?? 0;
        var hasHistoricalRuns = catalog?.Metadata.HasHistoricalRuns ?? (restored is { Turns.Count: > 0 });
        var warningPresent    = catalog?.Warning is not null;
        var entryCount        = catalog?.EntryCount ?? 0;
        var tailCount         = tail?.Items.Count ?? 0;
        var firstTailId       = tail is { Items.Count: > 0 } ? tail.Items[0].Id : "-";
        var lastTailId        = tail is { Items.Count: > 0 } ? tail.Items[^1].Id : "-";
        var tailHasEarlier    = tail?.HasEarlier ?? false;
        var tailHasLater      = tail?.HasLater ?? false;
        var tailOverflow      = tail?.Overflow.Count ?? 0;
        var tailIdsSha256     = tail is { Items.Count: > 0 }
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                  string.Join('\n', tail.Items.Select(i => $"{i.Id}|{i.RunId}|{i.Kind}")))))
            : "-";
        var restoredTurns = restored?.Turns.Count ?? 0;
        var restoredRuns  = restored?.Turns.Sum(turn => turn.Runs.Count) ?? 0;
        var restoredCalls = restored?.Turns.Sum(turn => turn.Runs.Sum(run => run.ToolCalls?.Count ?? 0)) ?? 0;
        var distinctInvocations = restored is null
            ? 0
            : restored.Turns
                      .SelectMany(turn => turn.Runs)
                      .SelectMany(run => run.ToolCalls ?? [])
                      .Select(call => call.InvocationId)
                      .Where(id => !string.IsNullOrEmpty(id))
                      .Distinct(StringComparer.Ordinal)
                      .Count();

        // PeakWorkingSet64 为进程全生命周期指标（含启动、JIT、读取及后置校验）。
        using var proc = Process.GetCurrentProcess();
        var peakWsBytes = proc.PeakWorkingSet64;

        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"pid={Environment.ProcessId}\tstartupMs={startupMs:F3}\tcatalogMs={catalogMs:F3}\ttailMs={tailMs:F3}\t" +
            $"readMs={readMs:F3}\tmetaSessionId={metaSessionId}\tcommitSeq={commitSeq}\t" +
            $"hasHistoricalRuns={(hasHistoricalRuns ? 1 : 0)}\twarningPresent={(warningPresent ? 1 : 0)}\t" +
            $"entryCount={entryCount}\ttailCount={tailCount}\tfirstTailId={firstTailId}\tlastTailId={lastTailId}\t" +
            $"tailHasEarlier={(tailHasEarlier ? 1 : 0)}\ttailHasLater={(tailHasLater ? 1 : 0)}\t" +
            $"tailOverflow={tailOverflow}\ttailIdsSha256={tailIdsSha256}\t" +
            $"restoredTurns={restoredTurns}\trestoredRuns={restoredRuns}\trestoredCalls={restoredCalls}\t" +
            $"distinctInvocations={distinctInvocations}\tpeakWsBytes={peakWsBytes}\tallocBytes={allocDelta}\t" +
            $"gc0={gc0Delta}\tgc1={gc1Delta}\tgc2={gc2Delta}\t" +
            $"framework={RuntimeInformation.FrameworkDescription}\tos={RuntimeInformation.OSDescription.Trim()}\t" +
            $"arch={RuntimeInformation.ProcessArchitecture}\tlogicalCpu={Environment.ProcessorCount}"));
        return 0;
    }

    /// <summary>
    ///     <para>
    ///         在独立子进程中执行一次会超时返回 NotFinished 的 <see cref="WindowsSandboxProvisioner.ProvisionAsync" />：
    ///         启动真实子进程模拟仍在写 ACL 的提权 helper，超时后不杀除该写入者，打印其 PID 并立刻退出（退出码 1），
    ///         用于验证子进程退出并放弃互斥体后跨进程保护仍持续到实际写入者确认退出。
    ///     </para>
    ///     <para>
    ///         Runs a <see cref="WindowsSandboxProvisioner.ProvisionAsync" /> call that times out with
    ///         NotFinished inside a separate child process: spawns a real sleeping child process simulating
    ///         a still-running elevated helper, leaves it alive on timeout, prints its PID, and exits
    ///         immediately (exit code 1) to verify cross-process protection survives CLI exit until the
    ///         actual writer exits.
    ///     </para>
    /// </summary>
    private static async Task<int> SandboxProvisionTimeoutAsync(
        string sandboxHome, string workspaceRoot, string packageDir, int helperDurationMs, string leaseDirectory)
    {
        var leaseRoot = ValidateTestLeaseDirectory(leaseDirectory);
        using var pinnedLeaseRoot = WorkspaceDirectoryAcl.Pin(leaseRoot);
        SandboxProvisionLeaseStore.DefaultLeaseDirectoryOverrideForTests = leaseRoot.Path;
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = Path.GetDirectoryName(leaseRoot.Path)!;

        var probeDll = Path.Combine(AppContext.BaseDirectory, "TinyHarness.IndexProbe.dll");
        var elevator = new SpawningTimeoutElevator(probeDll, helperDurationMs);
        var provisioner = new WindowsSandboxProvisioner(elevator, new GlobalDenyReadRefreshGate(),
                                                        TimeSpan.FromSeconds(5));
        var plan = provisioner.BuildPlan(new WindowsSandboxSettings { SandboxHome = sandboxHome },
                                         workspaceRoot, Environment.UserName, packageDir);
        var result = await provisioner.ProvisionAsync(plan, CancellationToken.None).ConfigureAwait(false);
        if (result.Outcome != SandboxProvisionOutcome.NotFinished || elevator.SpawnedProcessId is not { } helperPid)
            throw new InvalidOperationException($"Expected NotFinished with a spawned writer PID, got {result.Outcome}.");

        Console.Out.WriteLine($"HELPER_PID={helperPid}");
        Console.Out.Flush();
        return 1;
    }

    private static WorkspaceDirectoryIdentity ValidateTestLeaseDirectory(string directory)
    {
        const string diagnostic = "The probe requires an existing isolated provision-leases directory under the test temp root.";
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException(diagnostic, nameof(directory));

        var full     = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var parent   = Path.GetDirectoryName(full);
        if (parent is null ||
            !string.Equals(Path.GetDirectoryName(parent), tempRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(parent).StartsWith("tinyharness-scratch-owner-", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(full), "provision-leases", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(full))
            throw new ArgumentException(diagnostic, nameof(directory));

        return WorkspaceDirectoryIdentity.Capture(full);
    }

    private sealed class SpawningTimeoutElevator(string probeDllPath, int helperDurationMs) : ISandboxSetupElevator
    {
        public int? SpawnedProcessId { get; private set; }

        public Task<SandboxSetupElevationResult> ElevateAsync(
            WindowsSandboxComponents components, string base64Payload, CancellationToken cancellationToken) =>
            ElevateCoreAsync(null);

        public Task<SandboxSetupElevationResult> ElevateAsync(
            WindowsSandboxComponents               components,
            string                                 base64Payload,
            Action<SandboxElevatedProcessIdentity> onProcessStarted,
            CancellationToken                      cancellationToken) =>
            ElevateCoreAsync(onProcessStarted);

        private async Task<SandboxSetupElevationResult> ElevateCoreAsync(
            Action<SandboxElevatedProcessIdentity>? onProcessStarted)
        {
            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute        = false,
                CreateNoWindow         = true,
                // 隔离标准流，避免模拟写入子进程继承父 CLI 子进程的 stdout/stderr 管道，
                // 否则调用方 ReadToEndAsync 会一直阻塞到写入子进程结束。
                RedirectStandardInput  = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true
            };
            startInfo.ArgumentList.Add("exec");
            startInfo.ArgumentList.Add(probeDllPath);
            startInfo.ArgumentList.Add("sleep");
            startInfo.ArgumentList.Add(helperDurationMs.ToString());

            var process = Process.Start(startInfo)
                          ?? throw new InvalidOperationException("Failed to start simulated helper writer process.");
            SpawnedProcessId = process.Id;
            var identity = SandboxElevatedProcessIdentity.TryCapture(process)
                           ?? throw new InvalidOperationException("Failed to capture simulated writer process identity.");
            onProcessStarted?.Invoke(identity);

            // 短暂等待后按超时返回 NotFinished，不终止子进程，让其在当前 CLI 进程退出后继续存活。
            await Task.Delay(50).ConfigureAwait(false);
            var exitConfirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    exitConfirmation.TrySetResult(true);
                }
                catch
                {
                    exitConfirmation.TrySetResult(false);
                }
                finally
                {
                    process.Dispose();
                }
            });
            return SandboxSetupElevationResult.DidNotFinish(exitConfirmation.Task, identity);
        }
    }
}
