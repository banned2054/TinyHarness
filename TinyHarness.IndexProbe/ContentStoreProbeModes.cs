using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.IndexProbe;

internal static partial class Program
{
    /// <summary>
    ///     <para>
    ///         在独立子进程内对隔离 v3 正文库执行真实事务 A/B 与协议边界切点并在指定位置以非零退出码异常终止，
    ///         用于验证进程异常退出后重开的磁盘事实、外部副作用计数与检查阻断。
    ///     </para>
    ///     <para>
    ///         Runs real TxA/TxB and protocol-boundary cutpoints on an isolated v3 content store in an independent
    ///         child process and terminates abnormally at the requested cutpoint to verify disk state and reopen recovery.
    ///     </para>
    /// </summary>
    private static async Task<int> ContentCrashProbeAsync(
        string storeDirectory, string sessionId, string cutpoint, string markerFile)
    {
        var db = new SessionContentDatabase(storeDirectory);
        await using var store = new SessionContentIncrementalStore(db);

        if (cutpoint == "before-protocol-commit")
        {
            var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                store,
                sessionId,
                turnId : "t1",
                runId : "r1",
                invocationId : "inv-crash",
                callId : "call-crash",
                toolName : "write_file",
                capability : "filesystem.write",
                completeProtocolBoundary : 1,
                pendingInspectionReason : "Side-effect write_file intent committed.",
                txACommitId : "c-txa-crash",
                txAEventId : "ev-txa-crash",
                txBCommitId : "c-txb-crash",
                txBEventId : "ev-txb-crash",
                utcMs : 2000,
                executeToolOutOfTransaction : async _ =>
                {
                    await File.AppendAllTextAsync(markerFile, "dispatched\n").ConfigureAwait(false);
                    return new SessionContentToolExecutionResult(
                        IsUnknownOutcome : false,
                        Succeeded : true,
                        ProtocolResultText : "file written",
                        UiResultText : "file written");
                },
                runCancellationToken : CancellationToken.None).ConfigureAwait(false);

            if (outcome.TxBReceipt is null)
                throw new InvalidOperationException("Expected TxB to commit before protocol-boundary crash cutpoint.");

            // 在协议边界提交前异常终止：工具终态已落盘，协议边界尚未推进。
            await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sessionId,
                    "c-proto-crash",
                    ExpectedParentPosition : outcome.TxBReceipt.CommitPosition,
                    WrittenUtcMs : 2002,
                    [
                        new AppendProtocolMessageFact(
                            RunId : "r1",
                            MessageId : "m-tool-crash",
                            ProtocolIndex : 2,
                            Role : "Tool",
                            TextContent : "file written",
                            ToolCallId : "call-crash",
                            ToolName : "write_file",
                            AdvanceCompleteBoundary : true,
                            EventId : "ev-proto-crash",
                            ToolInvocationId : "inv-crash")
                    ]),
                CancellationToken.None,
                beforeCommitFaultHook : (_, _) => Environment.Exit(137)).ConfigureAwait(false);

            return 0;
        }

        await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
            store,
            sessionId,
            turnId : "t1",
            runId : "r1",
            invocationId : "inv-crash",
            callId : "call-crash",
            toolName : "write_file",
            capability : "filesystem.write",
            completeProtocolBoundary : 1,
            pendingInspectionReason : "Side-effect write_file intent committed.",
            txACommitId : "c-txa-crash",
            txAEventId : "ev-txa-crash",
            txBCommitId : "c-txb-crash",
            txBEventId : "ev-txb-crash",
            utcMs : 2000,
            executeToolOutOfTransaction : async _ =>
            {
                await File.AppendAllTextAsync(markerFile, "dispatched\n").ConfigureAwait(false);
                if (cutpoint == "after-tool-before-txb")
                    Environment.Exit(137);

                return new SessionContentToolExecutionResult(
                    IsUnknownOutcome : false,
                    Succeeded : true,
                    ProtocolResultText : "file written",
                    UiResultText : "file written");
            },
            runCancellationToken : CancellationToken.None,
            txABeforeCommitFault : cutpoint == "before-txa-commit"
                ? (_, _) => Environment.Exit(137)
                : null,
            txAAfterCommitUncertain : cutpoint == "after-txa-before-dispatch"
                ? () => Environment.Exit(137)
                : null,
            txBAfterCommitUncertain : cutpoint == "after-txb-before-response"
                ? () => Environment.Exit(137)
                : null).ConfigureAwait(false);

        return 0;
    }

    /// <summary>
    ///     <para>
    ///         复用 R0 250/500/1000/2000 与 Multi(5x50, 10x50) 样本参数执行真实 Release 增量写放大基准：
    ///         每轮写入完整工具生命周期与协议消息（Assistant 声明 + Tool 结果），持有长寿命连接观测真实
    ///         checkpoint 前 WAL 峰值，再执行 <c>PRAGMA wal_checkpoint(TRUNCATE)</c>，并输出 P50/P95 及前/后 10% 提交延迟。
    ///     </para>
    ///     <para>
    ///         Runs the real Release incremental write-amplification benchmark matching R0 Single and Multi topologies
    ///         with full protocol messages, measuring real pre-checkpoint WAL size, post-checkpoint DB size, managed
    ///         allocations, and commit latency percentiles (P50, P95, first/last 10% averages).
    ///     </para>
    /// </summary>
    private static async Task<int> ContentWriteAmpBenchmarkAsync(string storeDirectory, int totalCalls, int runs)
    {
        if (Directory.Exists(storeDirectory))
            throw new ArgumentException($"Benchmark store directory '{storeDirectory}' must be a fresh path.");
        if (runs <= 0 || totalCalls % runs != 0)
            throw new ArgumentException($"totalCalls ({totalCalls}) must be evenly divisible by runs ({runs}).");

        Directory.CreateDirectory(storeDirectory);
        var db = new SessionContentDatabase(storeDirectory);
        await db.CreateNewAsync(CancellationToken.None).ConfigureAwait(false);

        var sessionId = RandomSessionId();
        var summary   = new string('x', 64);
        var callsPerRun = totalCalls / runs;
        long actualPayloadBytes = 0;
        var commitLatenciesMs = new List<double>(totalCalls);
        var prefixSampleCount = Math.Min(10, totalCalls);
        var prefixSnapshots   = new List<(long Pos, string CommitId, string PayloadSha, int EventCount)>(prefixSampleCount);

        long dbBefore;
        long walBefore;
        long shmBefore;
        long dbAfter;
        long walAfter;
        long shmAfter;
        double elapsedMs;
        long allocDelta;
        long loopCommits = 0;
        long loopEvents  = 0;
        long? processWriteBytesDelta = null;
        long? processWriteOpsDelta   = null;

        await using (var store = new SessionContentIncrementalStore(db))
        {
            await store.CreateSessionAsync(sessionId, "benchmark-workspace", "baseline-model", 1_700_000_000_000, CancellationToken.None)
                       .ConfigureAwait(false);

            long parentPos = 0;
            var nextProtoIdx = 0;
            var globalCallIdx = 0;

            var ioBefore    = TryGetProcessIoCounters();
            var allocBefore = GC.GetTotalAllocatedBytes(precise : true);
            var startTs     = Stopwatch.GetTimestamp();

            for (var r = 0; r < runs; r++)
            {
                var turnId = $"t{r}";
                var runId  = $"r{r}";
                var initPrompt = $"benchmark prompt {r}";
                var initCommitId = $"bench-turn-{r}";
                var initReq = new SessionContentBatchRequest(
                    sessionId,
                    initCommitId,
                    ExpectedParentPosition : parentPos,
                    WrittenUtcMs : 1_700_000_000_001 + loopCommits,
                    [
                        new StartTurnWithUserMessageFact(
                            turnId, r, initPrompt, $"m-u-{r}", nextProtoIdx++, $"disp-u-{r}", $"ev-u-{r}",
                            InitialRunId : runId, InitialRunOrder : 0)
                    ]);
                actualPayloadBytes += EstimateRequestPayloadUtf8Bytes(initReq);
                var initReceipt = await store.CommitBatchAsync(initReq, CancellationToken.None).ConfigureAwait(false);
                parentPos = initReceipt.CommitPosition;
                loopCommits++;
                loopEvents++;

                for (var c = 0; c < callsPerRun; c++)
                {
                    var idx    = globalCallIdx++;
                    var callId = $"call-{idx}";
                    var invId  = $"inv-{idx}";
                    var dispId = $"disp-tool-{idx}";
                    var asstId = $"m-a-{idx}";
                    var toolId = $"m-t-{idx}";
                    var req = new SessionContentBatchRequest(
                        sessionId,
                        $"bench-call-{idx}",
                        ExpectedParentPosition : parentPos,
                        WrittenUtcMs : 1_700_000_000_002 + loopCommits,
                        [
                            new DeclareToolCallFact(turnId, runId, invId, callId, c, c, "read_file", dispId, null, $"ev-decl-{idx}"),
                            new PrepareToolCallFact(turnId, runId, invId, callId, "read_file", "filesystem.read", summary, false, $"ev-prep-{idx}"),
                            new AppendProtocolMessageFact(
                                runId, asstId, nextProtoIdx++, "Assistant", null,
                                AdvanceCompleteBoundary : false, EventId : $"ev-asst-{idx}",
                                DeclaredTools : [new SessionContentDeclaredToolPart(invId, callId)]),
                            new SettleToolConfirmedResultFact(
                                turnId, runId, invId, Succeeded : true,
                                ProtocolResultText : summary, UiResultText : summary,
                                StdoutText : null, StderrText : null, ExitCode : 0,
                                TimedOut : false, OutputTruncated : false, PatchFiles : null,
                                EventId : $"ev-settle-{idx}"),
                            new AppendProtocolMessageFact(
                                runId, toolId, nextProtoIdx++, "Tool", summary,
                                ToolCallId : callId, ToolName : "read_file",
                                AdvanceCompleteBoundary : true, EventId : $"ev-tool-{idx}",
                                ToolInvocationId : invId)
                        ]);
                    actualPayloadBytes += EstimateRequestPayloadUtf8Bytes(req);

                    var c0 = Stopwatch.GetTimestamp();
                    var receipt = await store.CommitBatchAsync(req, CancellationToken.None).ConfigureAwait(false);
                    commitLatenciesMs.Add(Stopwatch.GetElapsedTime(c0).TotalMilliseconds);
                    parentPos = receipt.CommitPosition;
                    loopCommits++;
                    loopEvents += 5;

                    if (idx == prefixSampleCount - 1)
                    {
                        prefixSnapshots.AddRange(await ReadCommitPrefixAsync(db, sessionId, parentPos, CancellationToken.None)
                                                     .ConfigureAwait(false));
                    }
                }

                var finReq = new SessionContentBatchRequest(
                    sessionId,
                    $"bench-fin-{r}",
                    ExpectedParentPosition : parentPos,
                    WrittenUtcMs : 1_700_000_000_002 + loopCommits,
                    [
                        new AppendProtocolMessageFact(
                            runId, $"m-fin-{r}", nextProtoIdx++, "Assistant", "done",
                            TurnIdForTimeline : turnId, DisplayEntryId : $"disp-fin-{r}", TimelineEntryKind : "final",
                            AdvanceCompleteBoundary : true, EventId : $"ev-fin-msg-{r}"),
                        new FinishRunFact(turnId, runId, "Completed", null, $"m-fin-{r}", callsPerRun, callsPerRun, $"ev-fin-audit-{r}")
                    ]);
                actualPayloadBytes += EstimateRequestPayloadUtf8Bytes(finReq);
                var finReceipt = await store.CommitBatchAsync(finReq, CancellationToken.None).ConfigureAwait(false);
                parentPos = finReceipt.CommitPosition;
                loopCommits++;
                loopEvents += 2;
            }

            elapsedMs  = Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
            allocDelta = GC.GetTotalAllocatedBytes(precise : true) - allocBefore;
            var ioAfter = TryGetProcessIoCounters();
            if (ioBefore is not null && ioAfter is not null)
            {
                processWriteBytesDelta = ioAfter.Value.WriteTransferCount - ioBefore.Value.WriteTransferCount;
                processWriteOpsDelta   = ioAfter.Value.WriteOperationCount - ioBefore.Value.WriteOperationCount;
            }

            // 在长寿命连接仍打开时读取真实 checkpoint 前 DB / WAL / SHM 体积（未触发关闭自动 checkpoint）。
            var dbPath  = db.DatabasePath;
            var walPath = dbPath + "-wal";
            var shmPath = dbPath + "-shm";
            dbBefore  = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
            walBefore = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            shmBefore = File.Exists(shmPath) ? new FileInfo(shmPath).Length : 0;

            await store.CheckpointTruncateAsync(CancellationToken.None).ConfigureAwait(false);
            dbAfter  = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
            walAfter = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            shmAfter = File.Exists(shmPath) ? new FileInfo(shmPath).Length : 0;
        }

        // 关闭并重新打开独立实例，通过真实 SQL 查询核对提交数、事件数与历史前缀不可变性。
        await using var reopened = new SessionContentIncrementalStore(new SessionContentDatabase(storeDirectory));
        var snap = await reopened.ReadSessionSnapshotAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        var (reopenedCommits, reopenedEvents, reopenedToolCallEvents) =
            await ReadReopenedLedgerCountsAsync(db, sessionId, CancellationToken.None).ConfigureAwait(false);

        if (reopenedCommits != loopCommits || reopenedEvents != loopEvents)
            throw new InvalidOperationException(
                $"Reopened SQL count mismatch: commits {reopenedCommits} vs {loopCommits}, events {reopenedEvents} vs {loopEvents}.");

        var currentPrefix = await ReadCommitPrefixAsync(
            db, sessionId, prefixSnapshots.Count > 0 ? prefixSnapshots[^1].Pos : 0, CancellationToken.None).ConfigureAwait(false);
        var prefixValueMismatchCount = CountPrefixMismatches(prefixSnapshots, currentPrefix);

        var sorted = commitLatenciesMs.OrderBy(x => x).ToArray();
        var p50    = sorted[sorted.Length / 2];
        var p95    = sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(sorted.Length * 0.95) - 1)];
        var slice  = Math.Max(1, commitLatenciesMs.Count / 10);
        var first10Avg = commitLatenciesMs.Take(slice).Average();
        var last10Avg  = commitLatenciesMs.TakeLast(slice).Average();

        var dbBytesPerCallAfter = (double)(dbAfter + walAfter) / totalCalls;
        var payloadBytesPerCall = (double)actualPayloadBytes / totalCalls;
        var allocPerCall        = (double)allocDelta / totalCalls;
        var writeBytesText      = processWriteBytesDelta?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
        var writeOpsText        = processWriteOpsDelta?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
        var writePerCallText    = processWriteBytesDelta is null
            ? "n/a"
            : (processWriteBytesDelta.Value / (double)totalCalls).ToString("F1", CultureInfo.InvariantCulture);

        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"mode={(runs == 1 ? "Single" : "Multi")}\truns={runs}\tcalls={totalCalls}\t" +
            $"reopenedCommits={reopenedCommits}\treopenedEvents={reopenedEvents}\treopenedToolCallEvents={reopenedToolCallEvents}\t" +
            $"elapsedMs={elapsedMs:F2}\tp50Ms={p50:F3}\tp95Ms={p95:F3}\tfirst10AvgMs={first10Avg:F3}\tlast10AvgMs={last10Avg:F3}\t" +
            $"actualPayloadBytes={actualPayloadBytes}\tpayloadBytesPerCall={payloadBytesPerCall:F1}\t" +
            $"processWriteBytesDelta={writeBytesText}\tprocessWriteOpsDelta={writeOpsText}\tprocessWriteBytesPerCall={writePerCallText}\t" +
            $"prefixCheckedCount={prefixSnapshots.Count}\tprefixValueMismatchCount={prefixValueMismatchCount}\t" +
            $"dbBefore={dbBefore}\twalBefore={walBefore}\tshmBefore={shmBefore}\ttotalBefore={dbBefore + walBefore}\t" +
            $"dbAfter={dbAfter}\twalAfter={walAfter}\tshmAfter={shmAfter}\ttotalAfter={dbAfter + walAfter}\t" +
            $"dbBytesPerCallAfter={dbBytesPerCallAfter:F1}\tallocBytes={allocDelta}\tallocPerCall={allocPerCall:F1}\t" +
            $"reopenedToolCalls={snap.ToolCalls.Count}\treopenedProtoMsgs={snap.ProtocolMessageCount}\treopenedLastCommitPos={snap.LastCommitPosition}"));
        return 0;
    }

    private static async Task<List<(long Pos, string CommitId, string PayloadSha, int EventCount)>> ReadCommitPrefixAsync(
        SessionContentDatabase db, string sessionId, long maxCommitPos, CancellationToken cancellationToken)
    {
        var rows = new List<(long, string, string, int)>();
        if (maxCommitPos <= 0) return rows;

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT commit_position, commit_id, payload_sha256, event_count
            FROM commit_batch
            WHERE session_id = $sid AND commit_position <= $maxPos
            ORDER BY commit_position ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$maxPos", maxCommitPos);
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
        }

        return rows;
    }

    private static async Task<(long Commits, long Events, long ToolCallEvents)> ReadReopenedLedgerCountsAsync(
        SessionContentDatabase db, string sessionId, CancellationToken cancellationToken)
    {
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM commit_batch WHERE session_id = $sid),
                (SELECT COUNT(*) FROM batch_event_slot WHERE session_id = $sid),
                (SELECT COUNT(*) FROM tool_call_event WHERE session_id = $sid);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static int CountPrefixMismatches(
        List<(long Pos, string CommitId, string PayloadSha, int EventCount)> before,
        List<(long Pos, string CommitId, string PayloadSha, int EventCount)> after)
    {
        var count = Math.Max(0, Math.Abs(before.Count - after.Count));
        var limit = Math.Min(before.Count, after.Count);
        for (var i = 0; i < limit; i++)
        {
            if (before[i] != after[i]) count++;
        }

        return count;
    }

    private static long EstimateRequestPayloadUtf8Bytes(SessionContentBatchRequest req)
    {
        long total = Encoding.UTF8.GetByteCount(req.SessionId) + Encoding.UTF8.GetByteCount(req.CommitId);
        foreach (var fact in req.Facts)
        {
            switch (fact)
            {
                case StartTurnWithUserMessageFact f :
                    total += Utf8Len(f.TurnId) + Utf8Len(f.UserText) + Utf8Len(f.MessageId)
                           + Utf8Len(f.DisplayEntryId) + Utf8Len(f.EventId) + Utf8Len(f.InitialRunId);
                    break;
                case DeclareToolCallFact f :
                    total += Utf8Len(f.TurnId) + Utf8Len(f.RunId) + Utf8Len(f.InvocationId)
                           + Utf8Len(f.CallId) + Utf8Len(f.ToolName) + Utf8Len(f.DisplayEntryId)
                           + Utf8Len(f.ArgumentsJson) + Utf8Len(f.EventId);
                    break;
                case PrepareToolCallFact f :
                    total += Utf8Len(f.TurnId) + Utf8Len(f.RunId) + Utf8Len(f.InvocationId)
                           + Utf8Len(f.CallId) + Utf8Len(f.ToolName) + Utf8Len(f.Capability)
                           + Utf8Len(f.Summary) + Utf8Len(f.EventId);
                    break;
                case SettleToolConfirmedResultFact f :
                    total += Utf8Len(f.TurnId) + Utf8Len(f.RunId) + Utf8Len(f.InvocationId)
                           + Utf8Len(f.ProtocolResultText) + Utf8Len(f.UiResultText)
                           + Utf8Len(f.StdoutText) + Utf8Len(f.StderrText) + Utf8Len(f.EventId);
                    break;
                case AppendProtocolMessageFact f :
                    total += Utf8Len(f.RunId) + Utf8Len(f.MessageId) + Utf8Len(f.Role)
                           + Utf8Len(f.TextContent) + Utf8Len(f.ToolCallId) + Utf8Len(f.ToolName)
                           + Utf8Len(f.TurnIdForTimeline) + Utf8Len(f.DisplayEntryId)
                           + Utf8Len(f.TimelineEntryKind) + Utf8Len(f.EventId) + Utf8Len(f.ToolInvocationId);
                    if (f.DeclaredTools is not null)
                        foreach (var dt in f.DeclaredTools)
                            total += Utf8Len(dt.InvocationId) + Utf8Len(dt.CallId);
                    break;
                case FinishRunFact f :
                    total += Utf8Len(f.TurnId) + Utf8Len(f.RunId) + Utf8Len(f.Status)
                           + Utf8Len(f.ErrorRedacted) + Utf8Len(f.FinalMessageId)
                           + Utf8Len(f.CompletionAuditEventId);
                    break;
            }
        }

        return total;
    }

    private static long Utf8Len(string? value) => value is null ? 0 : Encoding.UTF8.GetByteCount(value);

    private readonly record struct ProcessIoSample(long WriteOperationCount, long WriteTransferCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out NativeIoCounters lpIoCounters);

    private static ProcessIoSample? TryGetProcessIoCounters()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return GetProcessIoCounters(GetCurrentProcess(), out var counters)
            ? new ProcessIoSample((long)counters.WriteOperationCount, (long)counters.WriteTransferCount)
            : null;
    }

    /// <summary>
    ///     <para>
    ///         真实副作用多 Run Release 基准：分开执行 Declare/Prepare/Authorize → 事务 A → 事务外计数假工具 → 事务 B
    ///         → 协议消息与 FinishRun，独立观测提交数、事件数、外部派发次数、WAL 前后体积与延迟分位数。
    ///     </para>
    ///     <para>
    ///         Real side-effect multi-Run Release benchmark separating Declare/Prepare/Authorize, TxA, out-of-transaction
    ///         counting fake tool execution, TxB, protocol messages, and FinishRun.
    ///     </para>
    /// </summary>
    private static async Task<int> ContentSideEffectAmpBenchmarkAsync(string storeDirectory, int totalCalls, int runs)
    {
        if (Directory.Exists(storeDirectory))
            throw new ArgumentException($"Benchmark store directory '{storeDirectory}' must be a fresh path.");
        if (runs <= 0 || totalCalls % runs != 0)
            throw new ArgumentException($"totalCalls ({totalCalls}) must be evenly divisible by runs ({runs}).");

        Directory.CreateDirectory(storeDirectory);
        var db = new SessionContentDatabase(storeDirectory);
        await db.CreateNewAsync(CancellationToken.None).ConfigureAwait(false);

        var sessionId   = RandomSessionId();
        var summary     = new string('w', 64);
        var callsPerRun = totalCalls / runs;
        var latenciesMs = new List<double>(totalCalls);
        var dispatched  = 0;

        long dbBefore, walBefore, dbAfter, walAfter, allocDelta;
        double elapsedMs;
        long? processWriteBytesDelta = null;

        await using (var store = new SessionContentIncrementalStore(db))
        {
            await store.CreateSessionAsync(sessionId, "bench-se-ws", "baseline-model", 1_700_000_000_000, CancellationToken.None)
                       .ConfigureAwait(false);

            long parentPos    = 0;
            var nextProtoIdx  = 0;
            var globalCallIdx = 0;

            var ioBefore    = TryGetProcessIoCounters();
            var allocBefore = GC.GetTotalAllocatedBytes(precise : true);
            var startTs     = Stopwatch.GetTimestamp();

            for (var r = 0; r < runs; r++)
            {
                var turnId = $"t{r}";
                var runId  = $"r{r}";
                var initReceipt = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        sessionId, $"se-turn-{r}", parentPos, 1_700_000_000_001 + r,
                        [
                            new StartTurnWithUserMessageFact(
                                turnId, r, $"se prompt {r}", $"m-u-{r}", nextProtoIdx++, $"disp-u-{r}", $"ev-u-{r}",
                                InitialRunId : runId, InitialRunOrder : 0)
                        ]),
                    CancellationToken.None).ConfigureAwait(false);
                parentPos = initReceipt.CommitPosition;
                var completeBoundary = nextProtoIdx;

                for (var c = 0; c < callsPerRun; c++)
                {
                    var idx    = globalCallIdx++;
                    var callId = $"call-{idx}";
                    var invId  = $"inv-{idx}";
                    var c0     = Stopwatch.GetTimestamp();

                    var prep = await store.CommitBatchAsync(
                        new SessionContentBatchRequest(
                            sessionId, $"se-prep-{idx}", parentPos, 1_700_000_001_000 + idx * 10,
                            [
                                new DeclareToolCallFact(turnId, runId, invId, callId, c, c, "write_file", $"disp-{idx}", null, $"ev-d-{idx}"),
                                new PrepareToolCallFact(turnId, runId, invId, callId, "write_file", "filesystem.write", summary, false, $"ev-p-{idx}"),
                                new AuthorizeToolCallFact(turnId, runId, invId, SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, $"ev-a-{idx}")
                            ]),
                        CancellationToken.None).ConfigureAwait(false);
                    parentPos = prep.CommitPosition;

                    var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                        store, sessionId, turnId, runId, invId, callId, "write_file", "filesystem.write",
                        completeBoundary, $"se-{idx}",
                        $"se-txa-{idx}", $"ev-txa-{idx}",
                        $"se-txb-{idx}", $"ev-txb-{idx}",
                        1_700_000_001_001 + idx * 10,
                        _ =>
                        {
                            dispatched++;
                            return Task.FromResult(new SessionContentToolExecutionResult(false, true, summary, summary));
                        },
                        CancellationToken.None).ConfigureAwait(false);
                    if (!outcome.Dispatched || outcome.TxBReceipt is null)
                        throw new InvalidOperationException($"Side-effect benchmark call {idx} failed: {outcome.FinalOutcome} / {outcome.PersistenceError?.Message}");

                    parentPos = outcome.TxBReceipt.CommitPosition;

                    var proto = await store.CommitBatchAsync(
                        new SessionContentBatchRequest(
                            sessionId, $"se-proto-{idx}", parentPos, 1_700_000_001_005 + idx * 10,
                            [
                                new AppendProtocolMessageFact(
                                    runId, $"m-a-{idx}", nextProtoIdx++, "Assistant", null,
                                    AdvanceCompleteBoundary : false, EventId : $"ev-ma-{idx}",
                                    DeclaredTools : [new SessionContentDeclaredToolPart(invId, callId)]),
                                new AppendProtocolMessageFact(
                                    runId, $"m-t-{idx}", nextProtoIdx++, "Tool", summary,
                                    ToolCallId : callId, ToolName : "write_file",
                                    AdvanceCompleteBoundary : true, EventId : $"ev-mt-{idx}",
                                    ToolInvocationId : invId)
                            ]),
                        CancellationToken.None).ConfigureAwait(false);
                    parentPos = proto.CommitPosition;
                    completeBoundary = nextProtoIdx;
                    latenciesMs.Add(Stopwatch.GetElapsedTime(c0).TotalMilliseconds);
                }

                var fin = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        sessionId, $"se-fin-{r}", parentPos, 1_700_000_050_000 + r,
                        [
                            new AppendProtocolMessageFact(
                                runId, $"m-fin-{r}", nextProtoIdx++, "Assistant", "done",
                                TurnIdForTimeline : turnId, DisplayEntryId : $"disp-fin-{r}", TimelineEntryKind : "final",
                                AdvanceCompleteBoundary : true, EventId : $"ev-fin-m-{r}"),
                            new FinishRunFact(turnId, runId, "Completed", null, $"m-fin-{r}", callsPerRun, callsPerRun, $"ev-fin-a-{r}")
                        ]),
                    CancellationToken.None).ConfigureAwait(false);
                parentPos = fin.CommitPosition;
            }

            elapsedMs  = Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
            allocDelta = GC.GetTotalAllocatedBytes(precise : true) - allocBefore;
            var ioAfter = TryGetProcessIoCounters();
            if (ioBefore is not null && ioAfter is not null)
                processWriteBytesDelta = ioAfter.Value.WriteTransferCount - ioBefore.Value.WriteTransferCount;

            var dbPath  = db.DatabasePath;
            var walPath = dbPath + "-wal";
            dbBefore  = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
            walBefore = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            await store.CheckpointTruncateAsync(CancellationToken.None).ConfigureAwait(false);
            dbAfter  = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
            walAfter = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
        }

        var (reopenedCommits, reopenedEvents, reopenedToolCallEvents) =
            await ReadReopenedLedgerCountsAsync(db, sessionId, CancellationToken.None).ConfigureAwait(false);

        var sorted     = latenciesMs.OrderBy(x => x).ToArray();
        var p50        = sorted[sorted.Length / 2];
        var p95        = sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(sorted.Length * 0.95) - 1)];
        var slice      = Math.Max(1, latenciesMs.Count / 10);
        var first10Avg = latenciesMs.Take(slice).Average();
        var last10Avg  = latenciesMs.TakeLast(slice).Average();
        var writeText  = processWriteBytesDelta?.ToString(CultureInfo.InvariantCulture) ?? "n/a";

        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"se-mode={(runs == 1 ? "Single" : "Multi")}\truns={runs}\tcalls={totalCalls}\tdispatched={dispatched}\t" +
            $"reopenedCommits={reopenedCommits}\treopenedEvents={reopenedEvents}\treopenedToolCallEvents={reopenedToolCallEvents}\t" +
            $"elapsedMs={elapsedMs:F2}\tp50Ms={p50:F3}\tp95Ms={p95:F3}\tfirst10AvgMs={first10Avg:F3}\tlast10AvgMs={last10Avg:F3}\t" +
            $"processWriteBytesDelta={writeText}\tdbBefore={dbBefore}\twalBefore={walBefore}\tdbAfter={dbAfter}\twalAfter={walAfter}\t" +
            $"allocBytes={allocDelta}\tallocPerCall={(double)allocDelta / totalCalls:F1}"));
        return 0;
    }
}
