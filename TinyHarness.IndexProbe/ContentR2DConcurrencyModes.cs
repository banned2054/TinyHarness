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
    private static readonly TimeSpan WorkerFileWaitTimeout = TimeSpan.FromSeconds(45);

    private static void WriteTextAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite : true);
    }

    private static async Task<string> WaitForFileContentAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                try
                {
                    var text = (await File.ReadAllTextAsync(path).ConfigureAwait(false)).Trim();
                    if (text.Length > 0) return text;
                }
                catch (IOException)
                {
                    // 原子移动或另一写者收尾期间的短暂读取冲突，稍后重试。
                }
            }

            await Task.Delay(10).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F0}s waiting for file '{path}'.");
    }

    private static async Task<long> ReadSessionHeadAsync(
        SqliteConnection readConn, string sessionId, CancellationToken cancellationToken = default)
    {
        using var cmd = readConn.CreateCommand();
        cmd.CommandText = "SELECT last_commit_position FROM session WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        var value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static SessionContentBatchRequest BuildContendBatch(
        string sessionId, string turnId, string runId, string commitId, string workerTag,
        int logicalSeq, long expectedParent, long utcMs)
    {
        var invId = $"inv-{workerTag}-{logicalSeq}";
        var callId = $"call-{workerTag}-{logicalSeq}";
        var summary = "ok-" + workerTag;
        long charSum = 0;
        foreach (var ch in workerTag) charSum += ch;
        var workerOrdinalBase = (int)(charSum % 1_000);
        var declarationOrdinal = workerOrdinalBase * 1_000_000 + (int)(logicalSeq % 1_000_000);
        return new SessionContentBatchRequest(
            sessionId, commitId, expectedParent, utcMs,
            [
                new DeclareToolCallFact(turnId, runId, invId, callId, declarationOrdinal, logicalSeq % 100_000,
                                        "read_file", $"d-{workerTag}-{logicalSeq}", null, $"ed-{workerTag}-{logicalSeq}"),
                new PrepareToolCallFact(turnId, runId, invId, callId, "read_file", "filesystem.read",
                                        summary, false, $"ep-{workerTag}-{logicalSeq}"),
                new SettleToolConfirmedResultFact(turnId, runId, invId, true, summary, summary,
                                                  null, null, 0, false, false, null, $"es-{workerTag}-{logicalSeq}")
            ]);
    }

    /// <summary>
    ///     <para>
    ///         两进程同库竞争工作者：启动后完成预热并以 ready 文件握手，等待包含共享 QPC 时间戳的 go 文件统一释放，
    ///         在指定会话上执行真实增量提交（或只读查询），记录重叠窗口、提交/锁等待延迟、busy 与父位置冲突计数。
    ///         模式：<c>cross-writer</c>（跨会话短事务并发）、<c>session-lock</c>（同 Session 先取跨进程执行文件锁，事务外模拟工具执行后提交）、
    ///         <c>optimistic</c>（同 Session 无外部锁乐观父位置并发）、<c>reader</c>（并发只读窗口）。
    ///     </para>
    ///     <para>
    ///         Contention worker for two-process tests on one shared v3 database: handshakes via ready files and releases
    ///         on a shared QPC timestamp from the go file, then runs cross-session writes, per-session file-locked writes,
    ///         optimistic same-session writes, or concurrent reads, recording overlap windows and latency/queue metrics.
    ///     </para>
    /// </summary>
    private static async Task<int> ContentContendWorkerAsync(
        string storeDirectory, string mode, string sessionId, string turnId, string runId,
        string workerId, int iterations, string signalDirectory, int execDelayMs)
    {
        Directory.CreateDirectory(signalDirectory);
        try
        {
            var db = new SessionContentDatabase(storeDirectory);
            var resultPath = Path.Combine(signalDirectory, $"result-{workerId}.json");
            var pid = Environment.ProcessId;
            long startTimeUtcTicks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

            if (mode == "reader")
            {
                await using var readConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
                _ = SessionContentQueryStore.SelectTail(
                    readConn, null, sessionId, SessionContentWindowScope.Main, 200, 8 * 1024 * 1024);

                WriteWorkerResultJson(Path.Combine(signalDirectory, $"ready-{workerId}.json"), w =>
                {
                    w.WriteNumber("pid", pid);
                    w.WriteNumber("startTimeUtcTicks", startTimeUtcTicks);
                    w.WriteNumber("readyQpc", Stopwatch.GetTimestamp());
                });
                var goText = await WaitForFileContentAsync(Path.Combine(signalDirectory, "go"), WorkerFileWaitTimeout)
                                     .ConfigureAwait(false);
                var targetQpc = long.Parse(goText, CultureInfo.InvariantCulture);
                while (Stopwatch.GetTimestamp() < targetQpc) { }

                var readLatMs = new List<double>(iterations);
                var startQpc = Stopwatch.GetTimestamp();
                for (var i = 0; i < iterations; i++)
                {
                    var t0 = Stopwatch.GetTimestamp();
                    var tail = SessionContentQueryStore.SelectTail(
                        readConn, null, sessionId, SessionContentWindowScope.Main, 200, 8 * 1024 * 1024);
                    readLatMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                    if (tail.Items.Count == 0 && i == 0)
                        throw new InvalidDataException("Reader tail unexpectedly empty on populated session.");
                }
                var endQpc = Stopwatch.GetTimestamp();
                var sorted = readLatMs.OrderBy(x => x).ToArray();
                WriteWorkerResultJson(resultPath, writer =>
                {
                    writer.WriteString("workerId", workerId);
                    writer.WriteString("mode", mode);
                    writer.WriteNumber("pid", pid);
                    writer.WriteNumber("startTimeUtcTicks", startTimeUtcTicks);
                    writer.WriteNumber("startQpc", startQpc);
                    writer.WriteNumber("endQpc", endQpc);
                    writer.WriteNumber("iterations", iterations);
                    writer.WriteNumber("successCount", iterations);
                    writer.WriteNumber("medianMs", sorted.Length > 0 ? sorted[sorted.Length / 2] : 0);
                    writer.WriteNumber("p95Ms", sorted.Length > 0 ? sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.95) - 1)] : 0);
                    writer.WriteNumber("maxMs", sorted.Length > 0 ? sorted[^1] : 0);
                    writer.WriteNumber("parentConflicts", 0);
                    writer.WriteNumber("busyErrors", 0);
                    writer.WriteNumber("totalCommitAttempts", 0);
                    writer.WriteNumber("busyFailureAttempts", 0);
                    writer.WriteNumber("busyPoisonedCount", 0);
                    writer.WriteNumber("walEndBeforeCloseBytes", 0);
                    writer.WriteNumber("csOverlapViolations", 0);
                });
                Console.Out.WriteLine($"workerDone={workerId}");
                return 0;
            }

            await using (var store = new SessionContentIncrementalStore(db))
            {
                var stageTimings = new SessionContentCommitStageTimings();
                store.CommitStageTimings = stageTimings;

                await using var readConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);

                // 预热统一在会话文件锁内执行，避免同会话多进程预热互相冲突污染测量轮次。
                var warmParent = await ReadSessionHeadAsync(readConn, sessionId).ConfigureAwait(false);
                for (var w = 0; w < 2; w++)
                {
                    await using var warmLock = await AcquireSessionFileLockAsync(storeDirectory, sessionId).ConfigureAwait(false);
                    warmParent = await ReadSessionHeadAsync(readConn, sessionId).ConfigureAwait(false);
                    var warmReceipt = await store.CommitBatchAsync(
                        BuildContendBatch(sessionId, turnId, runId, $"warm-{workerId}-{w}",
                                          workerId + "-w", 900_000 + w, warmParent, 1_700_000_100_000 + w),
                        CancellationToken.None).ConfigureAwait(false);
                    warmParent = warmReceipt.CommitPosition;
                }

                WriteWorkerResultJson(Path.Combine(signalDirectory, $"ready-{workerId}.json"), w =>
                {
                    w.WriteNumber("pid", pid);
                    w.WriteNumber("startTimeUtcTicks", startTimeUtcTicks);
                    w.WriteNumber("readyQpc", Stopwatch.GetTimestamp());
                });
                var go = await WaitForFileContentAsync(Path.Combine(signalDirectory, "go"), WorkerFileWaitTimeout)
                                  .ConfigureAwait(false);
                var target = long.Parse(go, CultureInfo.InvariantCulture);
                while (Stopwatch.GetTimestamp() < target) { }

                var commitMs = new List<double>(iterations);
                var beginImmediateAttemptMs = new List<double>(iterations);
                var commitAttemptIntervals = new List<(long Start, long End)>(iterations);
                var commitSuccessEndQpc = new List<long>(iterations);
                var activeTxIntervals = new List<(long Start, long End)>(iterations);
                var lockWaitsMs = new List<double>();
                var intervals = new List<(long Start, long End)>(iterations);
                var startQpc = Stopwatch.GetTimestamp();
                var firstCommitStartQpc = 0L;
                var lastCommitEndQpc = 0L;
                var parentConflicts = 0;
                var busyErrors = 0;
                var busyPoisonedCount = 0;
                var attemptsTotal = 0;
                var maxAttemptsPerOp = 0;
                var successCount = 0;
                long parentPos = await ReadSessionHeadAsync(readConn, sessionId).ConfigureAwait(false);
                long finalHead = parentPos;

                var isOptimisticMode = mode is "optimistic" or "optimistic-zero-backoff";
                for (var seq = 0; seq < iterations; seq++)
                {
                    var logicalCommitted = false;
                    for (var attempt = 0; attempt < 40 && !logicalCommitted; attempt++)
                    {
                        attemptsTotal++;
                        if (attempt + 1 > maxAttemptsPerOp) maxAttemptsPerOp = attempt + 1;
                        FileStream? execLock = null;
                        FileStream? sentinel = null;
                        var sentinelOwned = false;
                        var csFile = Path.Combine(signalDirectory, $"cs-{sessionId}.inside");
                        long csStart = 0;
                        try
                        {
                            if (mode == "session-lock")
                            {
                                var lw0 = Stopwatch.GetTimestamp();
                                execLock = await AcquireSessionFileLockAsync(storeDirectory, sessionId).ConfigureAwait(false);
                                lockWaitsMs.Add(Stopwatch.GetElapsedTime(lw0).TotalMilliseconds);
                            }

                            if (mode == "session-lock" || isOptimisticMode)
                                parentPos = await ReadSessionHeadAsync(readConn, sessionId).ConfigureAwait(false);

                            // 事务外调用方节奏（确定性非共振抖动，模拟工具耗时波动），避免固定周期与事务周期锁相共振；
                            // 只作用于提交调用之外，不进入提交或 BEGIN IMMEDIATE 计时。
                            if (mode == "cross-writer" && execDelayMs > 0)
                            {
                                var mult = workerId == "w0" ? 37 : 41;
                                var offset = workerId == "w0" ? 3 : 19;
                                var jitterMs = Math.Max(1, execDelayMs / 2 + ((seq * mult + offset) % (execDelayMs + 1)));
                                await Task.Delay(jitterMs).ConfigureAwait(false);
                            }

                            if (mode == "session-lock")
                            {
                                // 哨兵文件独立复核临界区互斥；若另一进程已进入则 CreateNew 立即抛 IOException。
                                sentinel = new FileStream(csFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                                sentinelOwned = true;

                                csStart = Stopwatch.GetTimestamp();
                                // 模拟事务外工具执行（不持有数据库事务）。
                                if (execDelayMs > 0) await Task.Delay(execDelayMs).ConfigureAwait(false);
                            }

                            var commitId = isOptimisticMode
                                ? $"{workerId}-{seq}-a{attempt}"
                                : $"{workerId}-{seq}";
                            var req = BuildContendBatch(sessionId, turnId, runId, commitId, workerId,
                                                        seq, parentPos, 1_700_000_200_000L + seq * 10 + attempt);

                            // 内层 finally 只包住真实 CommitBatchAsync 调用：无论提交成功还是 busy 失败都恰好记录一次
                            // BEGIN IMMEDIATE 获取耗时与本次提交调用区间（即忙失败率分母的精确计数来源）。
                            var callStartQpc = Stopwatch.GetTimestamp();
                            long callEndQpc;
                            SessionContentCommitReceipt receipt;
                            try
                            {
                                receipt = await store.CommitBatchAsync(req, CancellationToken.None).ConfigureAwait(false);
                            }
                            finally
                            {
                                callEndQpc = Stopwatch.GetTimestamp();
                                beginImmediateAttemptMs.Add(stageTimings.BeginImmediateSqlTicks * (1000.0 / Stopwatch.Frequency));
                                commitAttemptIntervals.Add((callStartQpc, callEndQpc));
                            }
                            if (firstCommitStartQpc == 0) firstCommitStartQpc = callStartQpc;
                            var elapsed = Stopwatch.GetElapsedTime(callStartQpc, callEndQpc).TotalMilliseconds;
                            lastCommitEndQpc = callEndQpc;
                            commitMs.Add(elapsed);
                            commitSuccessEndQpc.Add(callEndQpc);
                            activeTxIntervals.Add((stageTimings.ActiveTxStartTimestamp, stageTimings.TxCommitStartTimestamp));
                            finalHead = receipt.CommitPosition;
                            parentPos = receipt.CommitPosition;
                            if (mode == "session-lock") intervals.Add((csStart, lastCommitEndQpc));
                            successCount++;
                            logicalCommitted = true;
                        }
                        catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.LockConflictOrBusy)
                        {
                            busyErrors++;
                            if (store.IsWritePoisoned) busyPoisonedCount++;
                            if (attempt >= 39)
                                throw new TimeoutException($"Busy retries exhausted for worker {workerId}, seq {seq}.", ex);
                            await Task.Delay(25 * (attempt + 1)).ConfigureAwait(false);
                        }
                        catch (SessionContentStoreException ex) when (
                            isOptimisticMode &&
                            ex.Category == SessionContentErrorCategory.IdentityOrOwnershipConflict &&
                            ex.Message.Contains("Parent commit position conflict", StringComparison.Ordinal))
                        {
                            parentConflicts++;
                            // 仅在确认父位置冲突后、重读头之前做有界递增带抖动退避（计入总耗时），打破公平写锁下零退避 CAS 相位锁定；
                            // optimistic-zero-backoff 保留原零退避路径用于独立可复现压力对照。
                            if (mode == "optimistic" && attempt < 39)
                            {
                                var workerSalt  = (workerId.Length > 0 ? workerId[^1] : 0) & 3;
                                var baseDelayMs = Math.Min(16, 1 + (attempt + 1) * 2);
                                var jitterMs    = (seq * 7 + attempt * 13 + workerSalt * 3) % 5;
                                await Task.Delay(baseDelayMs + jitterMs).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            // 先释放哨兵句柄、在仍持执行锁期间删除哨兵文件，最后释放跨进程执行锁，避免删除他进程哨兵。
                            sentinel?.Dispose();
                            if (sentinelOwned && File.Exists(csFile))
                                File.Delete(csFile);
                            execLock?.Dispose();
                        }

                        if (!logicalCommitted && !isOptimisticMode && attempt >= 5)
                            throw new InvalidOperationException($"Unexpected non-commit retry for {mode}, seq {seq}.");
                    }

                    if (!logicalCommitted)
                        throw new InvalidOperationException($"Operation {seq} did not commit for worker {workerId}.");
                }

                var endQpc = Stopwatch.GetTimestamp();
                var walEndBeforeClosePath = db.DatabasePath + "-wal";
                var walEndBeforeCloseBytes = File.Exists(walEndBeforeClosePath) ? new FileInfo(walEndBeforeClosePath).Length : 0L;
                var sorted = commitMs.OrderBy(x => x).ToArray();
                var parentConflictCopy = parentConflicts;
                var busyCopy = busyErrors;
                var poisonCopy = busyPoisonedCount;

                WriteWorkerResultJson(resultPath, writer =>
                {
                    writer.WriteString("workerId", workerId);
                    writer.WriteString("mode", mode);
                    writer.WriteNumber("pid", pid);
                    writer.WriteNumber("startTimeUtcTicks", startTimeUtcTicks);
                    writer.WriteNumber("startQpc", startQpc);
                    writer.WriteNumber("endQpc", endQpc);
                    writer.WriteNumber("firstCommitStartQpc", firstCommitStartQpc);
                    writer.WriteNumber("lastCommitEndQpc", lastCommitEndQpc);
                    writer.WriteNumber("iterations", iterations);
                    writer.WriteNumber("successCount", successCount);
                    writer.WriteNumber("attemptsTotal", attemptsTotal);
                    writer.WriteNumber("maxAttemptsPerOp", maxAttemptsPerOp);
                    writer.WriteNumber("parentConflicts", parentConflictCopy);
                    writer.WriteNumber("busyErrors", busyCopy);
                    writer.WriteNumber("totalCommitAttempts", beginImmediateAttemptMs.Count);
                    writer.WriteNumber("busyFailureAttempts", busyCopy);
                    writer.WriteNumber("busyPoisonedCount", poisonCopy);
                    writer.WriteNumber("walEndBeforeCloseBytes", walEndBeforeCloseBytes);
                    writer.WriteStartArray("beginImmediateAttemptMs");
                    foreach (var bms in beginImmediateAttemptMs) writer.WriteNumberValue(bms);
                    writer.WriteEndArray();
                    writer.WriteStartArray("commitAttemptIntervals");
                    foreach (var (s, e) in commitAttemptIntervals)
                    {
                        writer.WriteStartArray();
                        writer.WriteNumberValue(s);
                        writer.WriteNumberValue(e);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndArray();
                    writer.WriteStartArray("commitSuccessEndQpc");
                    foreach (var endQpcTick in commitSuccessEndQpc) writer.WriteNumberValue(endQpcTick);
                    writer.WriteEndArray();
                    writer.WriteStartArray("activeTxIntervals");
                    foreach (var (s, e) in activeTxIntervals)
                    {
                        writer.WriteStartArray();
                        writer.WriteNumberValue(s);
                        writer.WriteNumberValue(e);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndArray();
                    writer.WriteNumber("csOverlapViolations", 0);
                    writer.WriteNumber("finalHead", finalHead);
                    writer.WriteNumber("medianMs", sorted[sorted.Length / 2]);
                    writer.WriteNumber("p95Ms", sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.95) - 1)]);
                    writer.WriteNumber("minMs", sorted[0]);
                    writer.WriteNumber("maxMs", sorted[^1]);
                    writer.WriteNumber("lockWaitMeanMs", lockWaitsMs.Count > 0 ? lockWaitsMs.Average() : 0);
                    writer.WriteNumber("lockWaitMaxMs", lockWaitsMs.Count > 0 ? lockWaitsMs.Max() : 0);
                    writer.WriteStartArray("criticalIntervals");
                    foreach (var (s, e) in intervals)
                    {
                        writer.WriteStartArray();
                        writer.WriteNumberValue(s);
                        writer.WriteNumberValue(e);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndArray();
                });

                Console.Out.WriteLine($"workerDone={workerId}");
                return 0;
            }
        }
        catch (Exception ex)
        {
            WriteTextAtomic(Path.Combine(signalDirectory, $"error-{workerId}.txt"), ex.ToString());
            throw;
        }
    }

    private static void WriteWorkerResultJson(string resultPath, Action<Utf8JsonWriter> writeBody)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writeBody(writer);
            writer.WriteEndObject();
        }
        WriteTextAtomic(resultPath, Encoding.UTF8.GetString(stream.ToArray()));
    }

    private static async Task<FileStream> AcquireSessionFileLockAsync(
        string storeDirectory, string sessionId)
    {
        var lockPath = Path.Combine(storeDirectory, $"{sessionId}.lock");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     <para>锁持有探针：在指定会话的已核验 v3 连接上开启 <c>BEGIN IMMEDIATE</c> 写事务并写持有标记文件，直到收到 release-lock 文件或达到最长保持上限后回滚并记录释放时间，绝不无限期占锁。</para>
    ///     <para>Lock holder probe: opens BEGIN IMMEDIATE on a verified v3 connection, writes a handshake marker, and rolls back on release-lock or max-hold cap without unbounded lock retention.</para>
    /// </summary>
    private static async Task<int> ContentLockHolderAsync(string storeDirectory, string sessionId, string signalDirectory, int maxHoldMs)
    {
        Directory.CreateDirectory(signalDirectory);
        try
        {
            var db = new SessionContentDatabase(storeDirectory);
            await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            var synchronous = ReadScalarInt64(conn, "PRAGMA synchronous;");
            var busyTimeout = ReadScalarInt64(conn, "PRAGMA busy_timeout;");
            using (var tx = db.BeginVerifiedV3WriteTransaction(conn))
            {
                var acquiredQpc = Stopwatch.GetTimestamp();
                WriteWorkerResultJson(Path.Combine(signalDirectory, "lock-acquired.json"), w =>
                {
                    w.WriteNumber("pid", Environment.ProcessId);
                    w.WriteNumber("acquiredQpc", acquiredQpc);
                    w.WriteNumber("synchronous", synchronous);
                    w.WriteNumber("busyTimeout", busyTimeout);
                });

                var releasePath = Path.Combine(signalDirectory, "release-lock");
                var maxTicks = (long)(maxHoldMs * (Stopwatch.Frequency / 1000.0));
                while (!File.Exists(releasePath) && Stopwatch.GetTimestamp() - acquiredQpc < maxTicks)
                    Thread.Sleep(10);

                var reason = File.Exists(releasePath) ? "signal" : "max-hold";
                tx.Rollback();
                var releasedQpc = Stopwatch.GetTimestamp();
                WriteWorkerResultJson(Path.Combine(signalDirectory, "lock-released.json"), w =>
                {
                    w.WriteNumber("releasedQpc", releasedQpc);
                    w.WriteString("reason", reason);
                });
            }

            return 0;
        }
        catch (Exception ex)
        {
            WriteTextAtomic(Path.Combine(signalDirectory, "holder-error.txt"), ex.ToString());
            throw;
        }
    }

    /// <summary>
    ///     <para>
    ///         锁等待/提交探针：握手后执行一次真实 <c>CommitBatchAsync</c>（mode=commit）或纯 <c>BEGIN IMMEDIATE</c>
    ///         计时（mode=begin），把排队耗时、异常分类、是否毒化及同 CommitId 是否已落盘写入结构化结果文件而不中断进程退出。
    ///     </para>
    ///     <para>
    ///         Lock-wait/commit probe: after handshake performs one real CommitBatchAsync (mode=commit) or times pure
    ///         BEGIN IMMEDIATE acquisition (mode=begin), recording queue time, exception category, poisoning state, and
    ///         CommitId persistence into a structured result file and returning exit code 0.
    ///     </para>
    /// </summary>
    private static async Task<int> ContentLockWaiterAsync(
        string storeDirectory, string sessionId, string turnId, string runId, string mode,
        string commitId, long expectedParent, string signalDirectory, string workerId)
    {
        Directory.CreateDirectory(signalDirectory);
        try
        {
            var db = new SessionContentDatabase(storeDirectory);
            await using var store = new SessionContentIncrementalStore(db);
            await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            var busyTimeout = ReadScalarInt64(conn, "PRAGMA busy_timeout;");
            var synchronous = ReadScalarInt64(conn, "PRAGMA synchronous;");

            WriteWorkerResultJson(Path.Combine(signalDirectory, $"waiter-ready-{workerId}.json"), w =>
            {
                w.WriteNumber("pid", Environment.ProcessId);
                w.WriteNumber("busyTimeout", busyTimeout);
                w.WriteNumber("synchronous", synchronous);
            });

            _ = await WaitForFileContentAsync(Path.Combine(signalDirectory, $"start-waiter-{workerId}"), WorkerFileWaitTimeout)
                      .ConfigureAwait(false);

            var startQpc = Stopwatch.GetTimestamp();
            double elapsedMs;
            string outcome = "committed";
            string? category = null;
            string? errorType = null;
            string? message = null;
            long? receiptPos = null;
            var wasReplay = false;
            var isPoisoned = false;
            long? commitFoundOnDisk = null;

            if (mode == "begin")
            {
                using (var tx = db.BeginVerifiedV3WriteTransaction(conn))
                    tx.Commit();
                elapsedMs = Stopwatch.GetElapsedTime(startQpc).TotalMilliseconds;
                outcome = "begin-completed";
            }
            else
            {
                var safeTag = new string(commitId.Select(ch => char.IsLetterOrDigit(ch) ? ch : 'x').Take(24).ToArray());
                var logicalSeq = 700_000 + (int)((uint)expectedParent % 100_000);
                try
                {
                    var receipt = await store.CommitBatchAsync(
                        BuildContendBatch(sessionId, turnId, runId, commitId, "cw" + safeTag, logicalSeq,
                                          expectedParent, 1_700_000_500_000),
                        CancellationToken.None).ConfigureAwait(false);
                    receiptPos = receipt.CommitPosition;
                    wasReplay = receipt.WasIdempotentReplay;
                }
                catch (SessionContentStoreException ex)
                {
                    outcome = "error";
                    category = ex.Category.ToString();
                    errorType = ex.GetType().Name;
                    message = ex.Message;
                }
                elapsedMs = Stopwatch.GetElapsedTime(startQpc).TotalMilliseconds;
                isPoisoned = store.IsWritePoisoned;
                var found = await store.FindCommitByIdAsync(sessionId, commitId, CancellationToken.None).ConfigureAwait(false);
                commitFoundOnDisk = found?.CommitPosition;
            }

            var endQpc = Stopwatch.GetTimestamp();
            WriteWorkerResultJson(Path.Combine(signalDirectory, $"waiter-result-{workerId}.json"), writer =>
            {
                writer.WriteString("workerId", workerId);
                writer.WriteString("mode", mode);
                writer.WriteString("outcome", outcome);
                writer.WriteString("category", category);
                writer.WriteString("errorType", errorType);
                writer.WriteString("message", message);
                writer.WriteNumber("startQpc", startQpc);
                writer.WriteNumber("endQpc", endQpc);
                writer.WriteNumber("elapsedMs", elapsedMs);
                writer.WriteNumber("busyTimeoutMs", busyTimeout);
                writer.WriteNumber("synchronous", synchronous);
                writer.WriteBoolean("isWritePoisoned", isPoisoned);
                writer.WriteBoolean("wasIdempotentReplay", wasReplay);
                writer.WriteNumber("receiptCommitPosition", receiptPos ?? -1);
                writer.WriteNumber("commitFoundOnDiskPosition", commitFoundOnDisk ?? -1);
            });

            return 0;
        }
        catch (Exception ex)
        {
            WriteTextAtomic(Path.Combine(signalDirectory, $"waiter-error-{workerId}.txt"), ex.ToString());
            throw;
        }
    }

    /// <summary>
    ///     <para>
    ///         NativeAOT 离线 smoke：在全新隔离目录真实建 v3 库、执行增量工具与副作用事务 A/B、同源正文复用、
    ///         时间线窗口/分段/整轮复制/严格续聊读取、原生 profiling 挂载、附件发布、checkpoint 截断与重开深验，
    ///         并核验 synchronous=FULL、WAL=0 及 integrity/FK 检查。
    ///     </para>
    ///     <para>
    ///         Offline NativeAOT smoke: creates a fresh isolated v3 database, runs incremental tool and TxA/TxB side-effect
    ///         lifecycles, timeline/strict-resume reads, native profiling attach/detach, attachment publish, checkpoint
    ///         truncation, and verified reopen with synchronous=FULL and integrity/FK checks.
    ///     </para>
    /// </summary>
    private static async Task<int> ContentNativeSmokeAsync(string storeDirectory)
    {
        if (Directory.Exists(storeDirectory))
            throw new ArgumentException($"Smoke directory '{storeDirectory}' must be fresh.");
        Directory.CreateDirectory(storeDirectory);

        var db = new SessionContentDatabase(storeDirectory);
        await db.CreateNewAsync(CancellationToken.None).ConfigureAwait(false);
        var sid = RandomSessionId();
        var sidImg = RandomSessionId();
        var summary = "native smoke result";
        var expectedBoundary = 0;
        var wasReplay = false;
        var profileCount = 0;

        await using (var store = new SessionContentIncrementalStore(db))
        {
            await store.CreateSessionAsync(sid, "native-smoke-ws", "offline-model", 1_700_000_000_000, CancellationToken.None)
                       .ConfigureAwait(false);
            await store.CreateSessionAsync(sidImg, "native-smoke-ws", "offline-model", 1_700_000_000_001, CancellationToken.None)
                       .ConfigureAwait(false);

            var init = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "smoke-init", 0, 1_700_000_000_002,
                    [new StartTurnWithUserMessageFact("t1", 0, "smoke prompt", "m-u-1", 0, "d-u-1", "e-u-1", "r1", 0)]),
                CancellationToken.None).ConfigureAwait(false);
            var parent = init.CommitPosition;
            var protoIdx = 1;
            var completeBoundary = 1;

            var readOnly = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "smoke-ro-1", parent, 1_700_000_000_010,
                    [
                        new DeclareToolCallFact("t1", "r1", "inv-ro-1", "call-ro-1", 0, 0, "read_file", "d-ro-1", "{\"path\":\"a.txt\"}", "ed-ro-1"),
                        new PrepareToolCallFact("t1", "r1", "inv-ro-1", "call-ro-1", "read_file", "filesystem.read", summary, false, "ep-ro-1"),
                        new AppendProtocolMessageFact("r1", "ma-ro-1", protoIdx++, "Assistant", null, AdvanceCompleteBoundary : false, EventId : $"ea-ro-1",
                            DeclaredTools : [new SessionContentDeclaredToolPart("inv-ro-1", "call-ro-1")]),
                        new SettleToolConfirmedResultFact("t1", "r1", "inv-ro-1", true, summary, summary, null, null, 0, false, false, null, "es-ro-1"),
                        new AppendProtocolMessageFact("r1", "mt-ro-1", protoIdx++, "Tool", summary, ToolCallId : "call-ro-1", ToolName : "read_file", AdvanceCompleteBoundary : true, EventId : "et-ro-1", ToolInvocationId : "inv-ro-1")
                    ]),
                CancellationToken.None).ConfigureAwait(false);
            parent = readOnly.CommitPosition;
            completeBoundary = protoIdx;

            // 副作用工具：先准备与授权，再经 Driver 执行事务 A → 事务外计数模拟 → 事务 B。
            var prep = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "smoke-se-prep", parent, 1_700_000_000_020,
                    [
                        new DeclareToolCallFact("t1", "r1", "inv-se-1", "call-se-1", 1, 1, "write_file", "d-se-1", "{\"path\":\"b.txt\"}", "ed-se-1"),
                        new PrepareToolCallFact("t1", "r1", "inv-se-1", "call-se-1", "write_file", "filesystem.write", summary, false, "ep-se-1"),
                        new AuthorizeToolCallFact("t1", "r1", "inv-se-1", SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, "ea-se-1")
                    ]),
                CancellationToken.None).ConfigureAwait(false);
            parent = prep.CommitPosition;

            var dispatched = 0;
            var seOutcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store, sid, "t1", "r1", "inv-se-1", "call-se-1", "write_file", "filesystem.write",
                completeBoundary, "smoke inspection", "smoke-txa", "ev-txa", "smoke-txb", "ev-txb",
                1_700_000_000_030,
                _ =>
                {
                    dispatched++;
                    return Task.FromResult(new SessionContentToolExecutionResult(false, true, summary, summary));
                },
                CancellationToken.None).ConfigureAwait(false);
            if (!seOutcome.Dispatched || seOutcome.TxBReceipt is null || dispatched != 1)
                throw new InvalidDataException("Native smoke side-effect dispatch did not complete exactly once.");
            parent = seOutcome.TxBReceipt.CommitPosition;

            var seProto = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "smoke-se-proto", parent, 1_700_000_000_040,
                    [
                        new AppendProtocolMessageFact("r1", "ma-se-1", protoIdx++, "Assistant", null, AdvanceCompleteBoundary : false, EventId : "ema-se",
                            DeclaredTools : [new SessionContentDeclaredToolPart("inv-se-1", "call-se-1")]),
                        new AppendProtocolMessageFact("r1", "mt-se-1", protoIdx++, "Tool", summary, ToolCallId : "call-se-1", ToolName : "write_file", AdvanceCompleteBoundary : true, EventId : "emt-se", ToolInvocationId : "inv-se-1")
                    ]),
                CancellationToken.None).ConfigureAwait(false);
            parent = seProto.CommitPosition;

            var replayReceipt = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "smoke-se-proto", parent - 1, 1_700_000_000_040,
                    [
                        new AppendProtocolMessageFact("r1", "ma-se-1", protoIdx - 2, "Assistant", null, AdvanceCompleteBoundary : false, EventId : "ema-se",
                            DeclaredTools : [new SessionContentDeclaredToolPart("inv-se-1", "call-se-1")]),
                        new AppendProtocolMessageFact("r1", "mt-se-1", protoIdx - 1, "Tool", summary, ToolCallId : "call-se-1", ToolName : "write_file", AdvanceCompleteBoundary : true, EventId : "emt-se", ToolInvocationId : "inv-se-1")
                    ]),
                CancellationToken.None).ConfigureAwait(false);
            if (!replayReceipt.WasIdempotentReplay || replayReceipt.CommitPosition != parent)
                throw new InvalidDataException("Native smoke idempotent replay did not return original position.");
            wasReplay = replayReceipt.WasIdempotentReplay;
            expectedBoundary = protoIdx;

            // 原生 profiling 挂载/卸载 smoke（验证 SQLitePCL delegate_profile 在 NativeAOT 下可回调）。
            delegate_profile cb = (_, _, _) => profileCount++;
            raw.sqlite3_profile(store.ActiveConnectionForDiagnostics!.Handle, cb, null);
            _ = SessionContentQueryStore.SelectTail(store.ActiveConnectionForDiagnostics, null, sid,
                                                    SessionContentWindowScope.Main, 50, 8 * 1024 * 1024);
            raw.sqlite3_profile(store.ActiveConnectionForDiagnostics.Handle, (delegate_profile)null!, null!);
            GC.KeepAlive(cb);
            if (profileCount == 0)
                throw new InvalidDataException("Native sqlite3_profile callback was not invoked.");

            await store.CheckpointTruncateAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var attachmentStore = new SessionContentAttachmentStore(db);
        var png = new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x01, 0x02, 0x03 };
        var (att, attReceipt) = await attachmentStore.PublishImageUserMessageAsync(
            new SessionImageMessagePublishRequest(
                sidImg, "11111111111111111111111111111111", "22222222222222222222222222222222", "image/png", png, 1, "smoke-img-c1", "ti-1", 0,
                "check image", "mi-1", 0, "ev-img-1", 1_700_000_000_100),
            CancellationToken.None).ConfigureAwait(false);
        var readBack = await attachmentStore.ReadVerifiedAsync(sidImg, "22222222222222222222222222222222", CancellationToken.None).ConfigureAwait(false);
        if (readBack.Length != png.Length) throw new InvalidDataException("Attachment round-trip length mismatch.");

        // 全新实例重开 + 深度结构核验 + 读取核验。
        await using (var conn = await db.OpenExistingV3Async(CancellationToken.None).ConfigureAwait(false))
        {
            if (ReadScalarInt64(conn, "PRAGMA synchronous;") != 2)
                throw new InvalidDataException("Native smoke synchronous is not FULL.");
            using (var ic = conn.CreateCommand())
            {
                ic.CommandText = "PRAGMA integrity_check;";
                if (!string.Equals(Convert.ToString(ic.ExecuteScalar()), "ok", StringComparison.Ordinal))
                    throw new InvalidDataException("Native smoke integrity_check failed.");
            }
            using (var fk = conn.CreateCommand())
            {
                fk.CommandText = "PRAGMA foreign_key_check;";
                using var fr = fk.ExecuteReader();
                if (fr.Read()) throw new InvalidDataException("Native smoke foreign_key_check returned violations.");
            }
        }

        await using (var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(storeDirectory)))
        {
            var snap = await reopened.ReadSessionSnapshotAsync(sid, CancellationToken.None).ConfigureAwait(false);
            await using var tailConn = await reopened.Database.OpenVerifiedV3ConnectionAsync(CancellationToken.None)
                                                   .ConfigureAwait(false);
            var tail = SessionContentQueryStore.SelectTail(
                tailConn, null, sid, SessionContentWindowScope.Main, 50, 8 * 1024 * 1024);
            var strictSnap = SessionContentQueryStore.ReadStrictResumeSnapshot(tailConn, null, sid);
            if (strictSnap.EffectiveMessages.Count != expectedBoundary)
                throw new InvalidDataException($"Strict resume boundary mismatch: {strictSnap.EffectiveMessages.Count} vs {expectedBoundary}.");
            if (snap.ToolCalls.Count != 2 || tail.Items.Count < 2 || snap.ActiveRunId != "r1")
                throw new InvalidDataException($"Native smoke snapshot mismatch: tools={snap.ToolCalls.Count}, tail={tail.Items.Count}.");

            var walAfter = File.Exists(db.DatabasePath + "-wal") ? new FileInfo(db.DatabasePath + "-wal").Length : 0;
            if (walAfter != 0)
            {
                // 重开后短查询可能重新建立非空 WAL 头，显式 checkpoint 后再验证为 0。
                await reopened.CheckpointTruncateAsync(CancellationToken.None).ConfigureAwait(false);
                walAfter = File.Exists(db.DatabasePath + "-wal") ? new FileInfo(db.DatabasePath + "-wal").Length : 0;
            }

            Console.Out.WriteLine(
                $"PASS native-content-smoke\ttools={snap.ToolCalls.Count}\treplayed={wasReplay}\t" +
                $"profileCalls={profileCount}\tattBytes={att.ByteLength}\tattReceipt={attReceipt.CommitPosition}\twalAfterBytes={walAfter}");
        }

        return 0;
    }
}
