using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.IndexProbe;

internal static partial class Program
{
    private sealed class ProfileStats
    {
        public double TotalMs;
        public double MaxMs;
        public double BeginMs;
        public double CommitMs;
        public readonly Dictionary<string, (long Count, double TotalMs, double MaxMs)> BySql =
            new(StringComparer.Ordinal);
    }

    /// <summary>
    ///     <para>
    ///         使用原生 <c>sqlite3_profile</c> 在真实增量提交路径上按 SQL 模板统计次数与耗时（含 BEGIN IMMEDIATE 锁等待与 COMMIT fsync），
    ///         并记录提交延迟分布、WAL 峰值与 checkpoint 前后空间；只访问调用方给定的全新隔离目录，保持 synchronous=FULL。
    ///     </para>
    ///     <para>
    ///         Profiles the real incremental commit path via native sqlite3_profile grouped by SQL template (including
    ///         BEGIN IMMEDIATE lock wait and COMMIT fsync), reporting commit latency distribution, WAL peak, and
    ///         pre/post-checkpoint footprint in a fresh isolated directory with synchronous=FULL unchanged.
    ///     </para>
    /// </summary>
    private static async Task<int> ContentProfileAsync(
        string storeDirectory, int totalCalls, int runs, bool attachSqlProfile = false)
    {
        if (Directory.Exists(storeDirectory))
            throw new ArgumentException($"Benchmark store directory '{storeDirectory}' must be a fresh path.");
        if (runs <= 0 || totalCalls % runs != 0)
            throw new ArgumentException($"totalCalls ({totalCalls}) must be evenly divisible by runs ({runs}).");

        Directory.CreateDirectory(storeDirectory);
        var db = new SessionContentDatabase(storeDirectory);
        var schemaStart = Stopwatch.GetTimestamp();
        await db.CreateNewAsync(CancellationToken.None).ConfigureAwait(false);
        var schemaCreateMs = Stopwatch.GetElapsedTime(schemaStart).TotalMilliseconds;

        var sessionId      = RandomSessionId();
        var summary        = new string('x', 64);
        var callsPerRun    = totalCalls / runs;
        var commitLatMs    = new List<double>(totalCalls);
        var commitBeginMs  = new List<double>(totalCalls);
        var commitSqlExecMs = new List<double>(totalCalls);

        var stats = new ProfileStats();
        long walPeakBytes = 0;
        var walResetCount = 0;
        long prevWalBytes = 0;

        long dbBefore, walBefore, dbAfter, walAfter;
        long pageCount, freelistCount, pageSize, synchronous;
        double elapsedMs, checkpointMs;
        long allocDelta, processWriteDelta = -1;
        long walAutoCheckpoint;

        var stageTimings = new SessionContentCommitStageTimings();
        var stageSamples = new List<SessionContentCommitStageSample>(totalCalls);

        await using (var store = new SessionContentIncrementalStore(db))
        {
            store.CommitStageTimings = stageTimings;
            await store.CreateSessionAsync(sessionId, "profile-ws", "baseline-model", 1_700_000_000_000, CancellationToken.None)
                       .ConfigureAwait(false);
            var initReceipt = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sessionId, "profile-init", 0, 1_700_000_000_001,
                    [new StartTurnWithUserMessageFact("t0", 0, "profile prompt", "m-u-0", 0, "d-u-0", "e-u-0", "r0", 0)]),
                CancellationToken.None).ConfigureAwait(false);

            var parentPos = initReceipt.CommitPosition;
            var nextProtoIdx = 1;

            var activeConn = store.ActiveConnectionForDiagnostics
                             ?? throw new InvalidOperationException("Store active connection is not open.");

            delegate_profile callback = OnProfileStatement;
            if (attachSqlProfile) raw.sqlite3_profile(activeConn.Handle, callback, stats);

            var dbPath  = db.DatabasePath;
            var walPath = dbPath + "-wal";
            var ioBefore = TryGetProcessIoCounters();
            var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            var startTs = Stopwatch.GetTimestamp();

            var globalCallIdx = 0;
            for (var r = 0; r < runs; r++)
            {
                var turnId = r == 0 ? "t0" : $"t{r}";
                var runId  = r == 0 ? "r0" : $"r{r}";
                if (r > 0)
                {
                    var rInit = await store.CommitBatchAsync(
                        new SessionContentBatchRequest(
                            sessionId, $"profile-turn-{r}", parentPos, 1_700_000_000_001 + r * 10_000_000,
                            [new StartTurnWithUserMessageFact(turnId, r, $"prompt {r}", $"m-u-{r}", nextProtoIdx++, $"d-u-{r}", $"e-u-{r}", runId, 0)]),
                        CancellationToken.None).ConfigureAwait(false);
                    parentPos = rInit.CommitPosition;
                }

                for (var c = 0; c < callsPerRun; c++)
                {
                    var idx = globalCallIdx++;
                    var b0 = stats.BeginMs;
                    var c0 = stats.CommitMs;
                    var req = new SessionContentBatchRequest(
                        sessionId,
                        $"prof-call-{idx}",
                        ExpectedParentPosition : parentPos,
                        WrittenUtcMs : 1_700_000_000_002 + idx,
                        [
                            new DeclareToolCallFact(turnId, runId, $"inv-{idx}", $"call-{idx}", c, c, "read_file", $"d-{idx}", null, $"ed-{idx}"),
                            new PrepareToolCallFact(turnId, runId, $"inv-{idx}", $"call-{idx}", "read_file", "filesystem.read", summary, false, $"ep-{idx}"),
                            new AppendProtocolMessageFact(runId, $"ma-{idx}", nextProtoIdx++, "Assistant", null,
                                                          AdvanceCompleteBoundary : false, EventId : $"ea-{idx}",
                                                          DeclaredTools : [new SessionContentDeclaredToolPart($"inv-{idx}", $"call-{idx}")]),
                            new SettleToolConfirmedResultFact(turnId, runId, $"inv-{idx}", true, summary, summary, null, null, 0, false, false, null, $"es-{idx}"),
                            new AppendProtocolMessageFact(runId, $"mt-{idx}", nextProtoIdx++, "Tool", summary, $"call-{idx}", "read_file",
                                                          AdvanceCompleteBoundary : true, EventId : $"et-{idx}", ToolInvocationId : $"inv-{idx}")
                        ]);
                    var t0 = Stopwatch.GetTimestamp();
                    var receipt = await store.CommitBatchAsync(req, CancellationToken.None).ConfigureAwait(false);
                    commitLatMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                    stageSamples.Add(stageTimings.Snapshot());
                    commitBeginMs.Add(stats.BeginMs - b0);
                    commitSqlExecMs.Add(stats.TotalMs - stats.BeginMs - stats.CommitMs);
                    parentPos = receipt.CommitPosition;

                    var walLen = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
                    if (walLen > walPeakBytes) walPeakBytes = walLen;
                    if (prevWalBytes - walLen > 1_048_576) walResetCount++;
                    prevWalBytes = walLen;
                }

                if (r < runs - 1)
                {
                    var fin = await store.CommitBatchAsync(
                        new SessionContentBatchRequest(
                            sessionId, $"prof-fin-{r}", parentPos, 1_700_000_000_003 + r * 10_000_000,
                            [
                                new AppendProtocolMessageFact(runId, $"m-fin-{r}", nextProtoIdx++, "Assistant", "done",
                                    TurnIdForTimeline : turnId, DisplayEntryId : $"disp-fin-{r}", TimelineEntryKind : "final",
                                    AdvanceCompleteBoundary : true, EventId : $"ef-m-{r}"),
                                new FinishRunFact(turnId, runId, "Completed", null, $"m-fin-{r}", callsPerRun, callsPerRun, $"ef-a-{r}")
                            ]),
                        CancellationToken.None).ConfigureAwait(false);
                    parentPos = fin.CommitPosition;
                }
            }

            var loopEndTs = Stopwatch.GetTimestamp();
            elapsedMs = Stopwatch.GetElapsedTime(startTs, loopEndTs).TotalMilliseconds;
            allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
            var ioAfter = TryGetProcessIoCounters();
            if (ioBefore is not null && ioAfter is not null)
                processWriteDelta = ioAfter.Value.WriteTransferCount - ioBefore.Value.WriteTransferCount;

            dbBefore  = new FileInfo(dbPath).Length;
            walBefore = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            var ck0 = Stopwatch.GetTimestamp();
            await store.CheckpointTruncateAsync(CancellationToken.None).ConfigureAwait(false);
            checkpointMs = Stopwatch.GetElapsedTime(ck0).TotalMilliseconds;
            dbAfter  = new FileInfo(dbPath).Length;
            walAfter = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;

            if (attachSqlProfile) raw.sqlite3_profile(activeConn.Handle, (delegate_profile)null!, null!);

            pageCount     = ReadPragmaInt64(activeConn, "PRAGMA page_count;");
            freelistCount = ReadPragmaInt64(activeConn, "PRAGMA freelist_count;");
            pageSize      = ReadPragmaInt64(activeConn, "PRAGMA page_size;");
            synchronous   = ReadPragmaInt64(activeConn, "PRAGMA synchronous;");
            walAutoCheckpoint = ReadPragmaInt64(activeConn, "PRAGMA wal_autocheckpoint;");

        }

        var sorted = commitLatMs.OrderBy(x => x).ToArray();
        var catTotals = new Dictionary<string, (long Count, double TotalMs)>(StringComparer.Ordinal);
        foreach (var (sql, v) in stats.BySql)
        {
            var cat = CategorizeProfileSql(sql);
            catTotals.TryGetValue(cat, out var acc);
            catTotals[cat] = (acc.Count + v.Count, acc.TotalMs + v.TotalMs);
        }


        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "content-profile");
            writer.WriteNumber("runs", runs);
            writer.WriteNumber("calls", totalCalls);
            writer.WriteNumber("elapsedMs", Math.Round(elapsedMs, 2));
            writer.WriteNumber("schemaCreateMs", Math.Round(schemaCreateMs, 2));
            writer.WriteNumber("p50Ms", Math.Round(PercentileNearestRank(sorted, 0.50), 3));
            writer.WriteNumber("p95Ms", Math.Round(PercentileNearestRank(sorted, 0.95), 3));
            writer.WriteNumber("profiledBeginMs", Math.Round(stats.BeginMs, 2));
            writer.WriteNumber("profiledCommitMs", Math.Round(stats.CommitMs, 2));
            writer.WriteNumber("profiledSqlTotalMs", Math.Round(stats.TotalMs, 2));
            writer.WriteNumber("avgCommitBeginMs", Math.Round(commitBeginMs.Average(), 4));
            writer.WriteNumber("avgCommitNonBeginNonCommitSqlMs", Math.Round(commitSqlExecMs.Average(), 4));
            writer.WriteNumber("walPeakBytes", walPeakBytes);
            writer.WriteNumber("walBeforeBytes", walBefore);
            writer.WriteNumber("walAfterBytes", walAfter);
            writer.WriteNumber("dbBeforeBytes", dbBefore);
            writer.WriteNumber("dbAfterBytes", dbAfter);
            writer.WriteNumber("walResetCount", walResetCount);
            writer.WriteNumber("checkpointMs", Math.Round(checkpointMs, 3));
            writer.WriteNumber("processWriteBytesDelta", processWriteDelta);
            writer.WriteNumber("allocBytes", allocDelta);
            writer.WriteNumber("pageCount", pageCount);
            writer.WriteNumber("freelistCount", freelistCount);
            writer.WriteNumber("pageSize", pageSize);
            writer.WriteNumber("synchronous", synchronous);
            writer.WriteNumber("walAutoCheckpoint", walAutoCheckpoint);
            writer.WriteStartObject("stagesMs");
            WriteStageSummary(writer, "prepare", stageSamples.Select(s => s.PrepareTicks * TicksToMsFactor()));
            WriteStageSummary(writer, "gateWait", stageSamples.Select(s => s.GateWaitTicks * TicksToMsFactor()));
            WriteStageSummary(writer, "openAndBegin", stageSamples.Select(s => s.OpenAndBeginTicks * TicksToMsFactor()));
            WriteStageSummary(writer, "beginImmediateSql", stageSamples.Select(s => s.BeginImmediateSqlTicks * TicksToMsFactor()));
            WriteStageSummary(writer, "beginTxMetaVerify", stageSamples.Select(s => s.BeginTxMetaVerifyTicks * TicksToMsFactor()));
            WriteStageSummary(writer, "dataVersion", stageSamples.Select(s => s.DataVersionTicks * TicksToMsFactor()));
            WriteStageSummary(writer, "replayPrecheck", stageSamples.Select(s => s.ReplayPrecheckTicks * TicksToMsFactor()));
            WriteStageSummary(writer, "sessionAndParent", stageSamples.Select(s => s.SessionAndParentTicks * TicksToMsFactor()));
            WriteStageSummary(writer, "bodyOverheadAndSlotVerify", stageSamples.Select(s => s.BodyOverheadMs()));
            WriteStageSummary(writer, "writeFacts", stageSamples.Select(s => s.WriteFactsMs()));
            WriteStageSummary(writer, "beforeCommitHook", stageSamples.Select(s => s.BeforeCommitHookTicks * TicksToMsFactor()));
            WriteStageSummary(writer, "txCommit", stageSamples.Select(s => s.TxCommitMs()));
            WriteStageSummary(writer, "stageSumTotal", stageSamples.Select(s => s.TotalMs()));
            writer.WriteEndObject();
            writer.WriteStartObject("byCategory");
            foreach (var kv in catTotals.OrderByDescending(kv => kv.Value.TotalMs))
            {
                writer.WriteStartObject(kv.Key);
                writer.WriteNumber("count", kv.Value.Count);
                writer.WriteNumber("totalMs", Math.Round(kv.Value.TotalMs, 3));
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WritePropertyName("topSql");
            writer.WriteStartArray();
            foreach (var kv in stats.BySql.OrderByDescending(x => x.Value.TotalMs).Take(20))
            {
                writer.WriteStartObject();
                writer.WriteString("sql", kv.Key.Length > 160 ? kv.Key[..160] : kv.Key);
                writer.WriteNumber("count", kv.Value.Count);
                writer.WriteNumber("totalMs", Math.Round(kv.Value.TotalMs, 3));
                writer.WriteNumber("avgMs", Math.Round(kv.Value.TotalMs / Math.Max(1, kv.Value.Count), 4));
                writer.WriteNumber("maxMs", Math.Round(kv.Value.MaxMs, 3));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        Console.Out.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
        return 0;
    }

    private static double TicksToMsFactor() => 1000.0 / Stopwatch.Frequency;

    private static void WriteStageSummary(Utf8JsonWriter writer, string name, IEnumerable<double> values)
    {
        var arr = values.ToArray();
        var sorted = arr.OrderBy(x => x).ToArray();
        writer.WriteStartObject(name);
        writer.WriteNumber("mean", Math.Round(arr.Average(), 4));
        writer.WriteNumber("p50", Math.Round(PercentileNearestRank(sorted, 0.50), 4));
        writer.WriteNumber("p95", Math.Round(PercentileNearestRank(sorted, 0.95), 4));
        writer.WriteNumber("sum", Math.Round(arr.Sum(), 2));
        writer.WriteEndObject();
    }

    private static void OnProfileStatement(object? userData, utf8z statement, long ns)
    {
        if (userData is not ProfileStats s) return;
        var sql = statement.utf8_to_string();
        var ms = ns / 1_000_000.0;
        if (sql.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase))
            s.BeginMs += ms;
        else if (sql.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
                 sql.StartsWith("COMMIT ", StringComparison.OrdinalIgnoreCase))
            s.CommitMs += ms;

        s.TotalMs += ms;
        if (ms > s.MaxMs) s.MaxMs = ms;
        var normalized = NormalizeSqlForGroup(sql);
        s.BySql.TryGetValue(normalized, out var cur);
        s.BySql[normalized] = (cur.Count + 1, cur.TotalMs + ms, Math.Max(cur.MaxMs, ms));
    }

    private static string NormalizeSqlForGroup(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        var inSpace = false;
        foreach (var ch in sql)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inSpace) sb.Append(' ');
                inSpace = true;
            }
            else
            {
                sb.Append(ch);
                inSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static string CategorizeProfileSql(string sql)
    {
        var u = sql.ToUpperInvariant();
        if (u.StartsWith("BEGIN", StringComparison.Ordinal)) return "begin";
        if (u.StartsWith("COMMIT", StringComparison.Ordinal)) return "commit";
        if (sql.Contains("store_meta", StringComparison.Ordinal)) return "metaVerify";
        if (u.StartsWith("PRAGMA DATA_VERSION", StringComparison.Ordinal)) return "dataVersion";
        if (sql.Contains("session_tombstone", StringComparison.Ordinal)) return "tombstone";
        if (sql.Contains("FROM batch_event_slot", StringComparison.Ordinal) ||
            sql.Contains("COUNT(*)", StringComparison.Ordinal) && sql.Contains("commit_position", StringComparison.Ordinal))
            return "slotAndFactVerify";
        if (sql.Contains("content_blob", StringComparison.Ordinal))
            return u.StartsWith("INSERT", StringComparison.Ordinal) ? "blobWrite" : "blobRead";
        if (u.StartsWith("INSERT", StringComparison.Ordinal) || u.StartsWith("UPDATE", StringComparison.Ordinal))
            return "factWrites";
        if (sql.Contains("protocol_message", StringComparison.Ordinal)) return "protocolReads";
        if (u.StartsWith("SELECT", StringComparison.Ordinal)) return "otherReads";
        return "other";
    }

    private static double PercentileNearestRank(double[] sortedValues, double p)
    {
        if (sortedValues.Length == 0) return 0;
        var rank = (int)Math.Ceiling(p * sortedValues.Length) - 1;
        return sortedValues[Math.Clamp(rank, 0, sortedValues.Length - 1)];
    }

    private static long ReadPragmaInt64(SqliteConnection connection, string pragmaSql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = pragmaSql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     <para>
    ///         自然关闭 R0 WriteTotal 测量：外层单一连续 Stopwatch 从 store 构造（schema 已建好且在建库计时外）与 CreateSessionAsync 起，
    ///         覆盖与原 R2-B content-write-amp 完全相同的写入 loop，直至自然 DisposeAsync（含最后连接自然 checkpoint）结束；
    ///         计时内无显式 checkpoint、文件大小读取或 PRAGMA 诊断。外层计时结束后才测磁盘体积与重开账本，另单独显式 checkpoint 仅作收尾验证。
    ///     </para>
    ///     <para>
    ///         Natural-close R0 WriteTotal benchmark: one contiguous Stopwatch spans store creation and CreateSessionAsync,
    ///         the exact R2-B write loop, and natural DisposeAsync (including last-connection checkpoint), with no explicit
    ///         checkpoint, file-size, or PRAGMA calls inside the timed interval. File and reopen checks run after it stops.
    ///     </para>
    /// </summary>
    private static async Task<int> ContentNaturalWriteTotalAsync(string storeDirectory, int totalCalls, int runs)
    {
        if (Directory.Exists(storeDirectory))
            throw new ArgumentException($"Benchmark store directory '{storeDirectory}' must be a fresh path.");
        if (runs <= 0 || totalCalls % runs != 0)
            throw new ArgumentException($"totalCalls ({totalCalls}) must be evenly divisible by runs ({runs}).");

        Directory.CreateDirectory(storeDirectory);
        var db = new SessionContentDatabase(storeDirectory);
        var schemaStart = Stopwatch.GetTimestamp();
        await db.CreateNewAsync(CancellationToken.None).ConfigureAwait(false);
        var schemaCreateMs = Stopwatch.GetElapsedTime(schemaStart).TotalMilliseconds;

        var sessionId = RandomSessionId();
        var summary = new string('x', 64);
        var callsPerRun = totalCalls / runs;
        var commitLatMs = new List<double>(totalCalls);
        var prefixSampleCount = Math.Min(10, totalCalls);
        var prefixSnapshots = new List<(long Pos, string CommitId, string PayloadSha, int EventCount)>(prefixSampleCount);
        long loopCommits = 0;

        long ioBefore = TryGetProcessIoCounters()?.WriteTransferCount ?? -1;
        double writeTotalMs, loopElapsedMs, naturalDisposeMs;

        var writeTotalStart = Stopwatch.GetTimestamp();
        var store = new SessionContentIncrementalStore(db);
        var disposeAttempted = false;
        try
        {
            await store.CreateSessionAsync(sessionId, "benchmark-workspace", "baseline-model", 1_700_000_000_000, CancellationToken.None)
                       .ConfigureAwait(false);

            long parentPos = 0;
            var nextProtoIdx = 0;
            var globalCallIdx = 0;
            var loopStart = Stopwatch.GetTimestamp();

            for (var r = 0; r < runs; r++)
            {
                var turnId = $"t{r}";
                var runId = $"r{r}";
                var initPrompt = $"benchmark prompt {r}";
                var initCommitId = $"bench-turn-{r}";
                var initReceipt = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        sessionId, initCommitId, parentPos, 1_700_000_000_001 + loopCommits,
                        [new StartTurnWithUserMessageFact(turnId, r, initPrompt, $"m-u-{r}", nextProtoIdx++,
                            $"disp-u-{r}", $"ev-u-{r}", InitialRunId : runId, InitialRunOrder : 0)]),
                    CancellationToken.None).ConfigureAwait(false);
                parentPos = initReceipt.CommitPosition;
                loopCommits++;

                for (var c = 0; c < callsPerRun; c++)
                {
                    var idx = globalCallIdx++;
                    var callId = $"call-{idx}";
                    var invId = $"inv-{idx}";
                    var req = new SessionContentBatchRequest(
                        sessionId, $"bench-call-{idx}", parentPos, 1_700_000_000_002 + loopCommits,
                        [
                            new DeclareToolCallFact(turnId, runId, invId, callId, c, c, "read_file", $"disp-tool-{idx}", null, $"ev-decl-{idx}"),
                            new PrepareToolCallFact(turnId, runId, invId, callId, "read_file", "filesystem.read", summary, false, $"ev-prep-{idx}"),
                            new AppendProtocolMessageFact(runId, $"m-a-{idx}", nextProtoIdx++, "Assistant", null,
                                AdvanceCompleteBoundary : false, EventId : $"ev-asst-{idx}",
                                DeclaredTools : [new SessionContentDeclaredToolPart(invId, callId)]),
                            new SettleToolConfirmedResultFact(turnId, runId, invId, true, summary, summary, null, null, 0, false, false, null, $"ev-settle-{idx}"),
                            new AppendProtocolMessageFact(runId, $"m-t-{idx}", nextProtoIdx++, "Tool", summary,
                                ToolCallId : callId, ToolName : "read_file", AdvanceCompleteBoundary : true,
                                EventId : $"ev-tool-{idx}", ToolInvocationId : invId)
                        ]);

                    var c0 = Stopwatch.GetTimestamp();
                    var receipt = await store.CommitBatchAsync(req, CancellationToken.None).ConfigureAwait(false);
                    commitLatMs.Add(Stopwatch.GetElapsedTime(c0).TotalMilliseconds);
                    parentPos = receipt.CommitPosition;
                    loopCommits++;

                    if (idx == prefixSampleCount - 1)
                        prefixSnapshots.AddRange(await ReadCommitPrefixAsync(db, sessionId, parentPos, CancellationToken.None).ConfigureAwait(false));
                }

                var finReceipt = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        sessionId, $"bench-fin-{r}", parentPos, 1_700_000_000_002 + loopCommits,
                        [
                            new AppendProtocolMessageFact(runId, $"m-fin-{r}", nextProtoIdx++, "Assistant", "done",
                                TurnIdForTimeline : turnId, DisplayEntryId : $"disp-fin-{r}", TimelineEntryKind : "final",
                                AdvanceCompleteBoundary : true, EventId : $"ev-fin-msg-{r}"),
                            new FinishRunFact(turnId, runId, "Completed", null, $"m-fin-{r}", callsPerRun, callsPerRun, $"ev-fin-audit-{r}")
                        ]),
                    CancellationToken.None).ConfigureAwait(false);
                parentPos = finReceipt.CommitPosition;
                loopCommits++;
            }

            loopElapsedMs = Stopwatch.GetElapsedTime(loopStart).TotalMilliseconds;

            // loop 结束后立即自然关闭（不先显式 checkpoint），关闭段包含 SQLite 最后连接自然 checkpoint；
            // 调用前先标记已尝试释放，避免 DisposeAsync 自身抛异常时在异常路径二次调用。
            disposeAttempted = true;
            var closeStart = Stopwatch.GetTimestamp();
            await store.DisposeAsync().ConfigureAwait(false);
            var closeEnd = Stopwatch.GetTimestamp();
            naturalDisposeMs = Stopwatch.GetElapsedTime(closeStart, closeEnd).TotalMilliseconds;
            writeTotalMs = Stopwatch.GetElapsedTime(writeTotalStart, closeEnd).TotalMilliseconds;
        }
        catch (Exception primaryEx) when (!disposeAttempted)
        {
            // 仅在进入正常关闭前已抛异常时兜底释放一次；双失败时保留原异常在首位并附带清理阶段、库路径与原因。
            disposeAttempted = true;
            try
            {
                await store.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupEx)
            {
                var wrappedCleanup = new IOException(
                    $"Cleanup DisposeAsync failed for natural-close benchmark database '{db.DatabasePath}': {cleanupEx.Message}",
                    cleanupEx);
                throw new AggregateException(
                    $"Natural-close benchmark failed on '{db.DatabasePath}' and subsequent DisposeAsync cleanup also failed.",
                    primaryEx,
                    wrappedCleanup);
            }

            throw;
        }

        // 以下全部在 writeTotalMs 停止之后执行：先量自然关闭后的磁盘文件，再做重开核对与显式 checkpoint。
        long ioAfter = TryGetProcessIoCounters()?.WriteTransferCount ?? -1;
        var dbPath = db.DatabasePath;
        var walPath = dbPath + "-wal";
        var dbAfterNaturalCloseBytes = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0L;
        var walFileExistsAfterClose = File.Exists(walPath);
        var walAfterNaturalCloseBytes = walFileExistsAfterClose ? new FileInfo(walPath).Length : 0L;
        var processWriteDelta = ioBefore >= 0 && ioAfter >= 0 ? (ioAfter - ioBefore).ToString(CultureInfo.InvariantCulture) : "n/a";

        await using (var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(storeDirectory)))
        {
            var snap = await reopened.ReadSessionSnapshotAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            var (reopenedCommits, reopenedEvents, reopenedToolCallEvents) =
                await ReadReopenedLedgerCountsAsync(db, sessionId, CancellationToken.None).ConfigureAwait(false);
            if (reopenedCommits != loopCommits || snap.ToolCalls.Count != totalCalls)
                throw new InvalidOperationException("Natural close reopened ledger/tool count mismatch.");

            var currentPrefix = await ReadCommitPrefixAsync(db, sessionId, prefixSnapshots.Count > 0 ? prefixSnapshots[^1].Pos : 0, CancellationToken.None).ConfigureAwait(false);
            var prefixMismatch = CountPrefixMismatches(prefixSnapshots, currentPrefix);

            long synchronous;
            long dbAfterCheckpointBytes, walAfterCheckpointBytes;
            using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false))
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA synchronous;";
                    synchronous = Convert.ToInt64(await cmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
                }
                // 独立收尾 checkpoint（在外层计时完全结束之后），只用于核验收尾状态，绝不计入 writeTotalMs。
                using (var ck = conn.CreateCommand())
                {
                    ck.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    using var reader = await ck.ExecuteReaderAsync().ConfigureAwait(false);
                    await reader.ReadAsync().ConfigureAwait(false);
                }
                dbAfterCheckpointBytes = new FileInfo(dbPath).Length;
                walAfterCheckpointBytes = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
            }

            var sorted = commitLatMs.OrderBy(x => x).ToArray();
            var p50 = sorted[sorted.Length / 2];
            var p95 = sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(sorted.Length * 0.95) - 1)];
            var slice = Math.Max(1, commitLatMs.Count / 10);
            var first10 = commitLatMs.Take(slice).Average();
            var last10 = commitLatMs.TakeLast(slice).Average();

            Console.Out.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"writeTotalMs={writeTotalMs:F2}\tloopElapsedMs={loopElapsedMs:F2}\tnaturalDisposeMs={naturalDisposeMs:F2}\t" +
                $"schemaCreateMs={schemaCreateMs:F2}\tp50Ms={p50:F3}\tp95Ms={p95:F3}\tfirst10AvgMs={first10:F3}\tlast10AvgMs={last10:F3}\t" +
                $"processWriteBytesDelta={processWriteDelta}\tdbAfterNaturalCloseBytes={dbAfterNaturalCloseBytes}\t" +
                $"walAfterNaturalCloseBytes={walAfterNaturalCloseBytes}\twalFileExistsAfterNaturalClose={(walFileExistsAfterClose ? 1 : 0)}\t" +
                $"dbAfterCheckpointBytes={dbAfterCheckpointBytes}\twalAfterCheckpointBytes={walAfterCheckpointBytes}\t" +
                $"reopenedCommits={reopenedCommits}\treopenedEvents={reopenedEvents}\treopenedToolCallEvents={reopenedToolCallEvents}\t" +
                $"reopenedToolCalls={snap.ToolCalls.Count}\treopenedLastCommitPos={snap.LastCommitPosition}\t" +
                $"prefixValueMismatchCount={prefixMismatch}\tsynchronous={synchronous}"));
        }

        return 0;
    }

}
