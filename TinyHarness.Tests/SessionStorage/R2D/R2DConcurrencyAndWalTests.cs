using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2D;

[TestFixture]
[NonParallelizable]
public sealed class R2DConcurrencyAndWalTests
{
    internal sealed class ChildHandle(Process process, Task<string> stdout, Task<string> stderr)
    {
        public Process Process { get; } = process;
        public Task<string> StdOut { get; } = stdout;
        public Task<string> StdErr { get; } = stderr;

        public async Task<(int ExitCode, string StdOut, string StdErr)> WaitAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cts.Token, TestContext.CurrentContext.CancellationToken);
            try
            {
                await Process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await IndexProbeProcess.StopIfRunningAsync(Process).ConfigureAwait(false);
                throw new TimeoutException($"Child process {Process.Id} timed out after {timeout.TotalSeconds:F0}s.");
            }

            var outText = await StdOut.ConfigureAwait(false);
            var errText = await StdErr.ConfigureAwait(false);
            return (Process.ExitCode, outText, errText);
        }

        public void Dispose() => IndexProbeProcess.StopIfRunningAsync(Process).GetAwaiter().GetResult();
    }

    internal static ChildHandle Launch(R2DIsolatedRoot ws, params string[] args)
    {
        var p = R2DProbeRunner.Start(ws, args, out _);
        return new ChildHandle(p, p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
    }

    internal static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".wtmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite : true);
    }

    internal static async Task WaitForFileAsync(string path, TimeSpan timeout, params ChildHandle[] monitoredChildren)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0) return;
            foreach (var child in monitoredChildren)
            {
                if (child.Process.HasExited)
                {
                    var (exit, stdout, stderr) = await child.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    throw new InvalidOperationException($"Child {child.Process.Id} exited early with code {exit} while waiting for '{path}':\n{stdout}\n{stderr}");
                }
            }

            var dir = Path.GetDirectoryName(path)!;
            if (Directory.Exists(dir))
            {
                var errFiles = Directory.GetFiles(dir, "error-*.txt");
                if (errFiles.Length > 0)
                    throw new InvalidOperationException($"Worker error file '{errFiles[0]}':\n{await File.ReadAllTextAsync(errFiles[0])}");
            }

            await Task.Delay(15).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out waiting for handshake file '{path}'.");
    }

    internal static JsonElement ReadJsonFile(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    internal static double QpcToMs(long deltaTicks) => deltaTicks * (1000.0 / Stopwatch.Frequency);

    internal static async Task SeedContendSessionAsync(
        string storeDir, string sessionId, string turnId, string runId)
    {
        var db = new SessionContentDatabase(storeDir);
        await using var store = new SessionContentIncrementalStore(db);
        await store.CreateSessionAsync(sessionId, @"C:\work\contend", "offline-model", 1_700_000_000_000, CancellationToken.None);
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                sessionId, $"seed-init-{sessionId[..8]}", 0, 1_700_000_000_001,
                [new StartTurnWithUserMessageFact(turnId, 0, "seed prompt", $"m-u-{sessionId[..8]}", 0, $"d-u-{sessionId[..8]}", $"ev-u-{sessionId[..8]}", runId, 0)]),
            CancellationToken.None).ConfigureAwait(false);
        await store.CheckpointTruncateAsync(CancellationToken.None).ConfigureAwait(false);
    }

    internal static async Task VerifyAllBatchesSlotsAsync(string storeDir, string sessionId, long expectedLastPosition)
    {
        var db = new SessionContentDatabase(storeDir);
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        using (var tx = conn.BeginTransaction(deferred : true))
        {
            using (var head = conn.CreateCommand())
            {
                head.Transaction = tx;
                head.CommandText = "SELECT last_commit_position FROM session WHERE session_id = $sid;";
                head.Parameters.AddWithValue("$sid", sessionId);
                Assert.That(Convert.ToInt64(head.ExecuteScalar()), Is.EqualTo(expectedLastPosition),
                            "session.last_commit_position mismatch after two-process writes.");

                head.CommandText = "SELECT COUNT(*), MIN(commit_position), MAX(commit_position) FROM commit_batch WHERE session_id = $sid;";
                using var reader = head.ExecuteReader();
                Assert.That(reader.Read(), Is.True);
                Assert.That(reader.GetInt64(0), Is.EqualTo(expectedLastPosition), "commit_batch row count must be contiguous.");
                Assert.That(reader.GetInt64(1), Is.EqualTo(1));
                Assert.That(reader.GetInt64(2), Is.EqualTo(expectedLastPosition));
            }

            for (var pos = 1L; pos <= expectedLastPosition; pos++)
                SessionContentBatchCommitter.VerifyBatchSlotsAndFacts(conn, tx, sessionId, pos);

            tx.Rollback();
        }

        await R2DDbAssertions.AssertHealthyFullAsync(storeDir);
    }

    [Test]
    public async Task StrictResume_StoreBuiltDeclarationsAndNotStarted_ReturnsPairsAndNullUiResult()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "sqlite-strict");
        var sessionId = R2DDatasets.NewHex32();
        var turnId = "t1";
        var runId = "r1";
        var group = new List<R2DGroupItem>
        {
            new(1, "process", "", "", false, "", "", "", "d-p1", "assistant process text", "assistant process text", "{}", null, null),
            new(2, "tool", "read_file", "filesystem.read", false, "ConfirmedResult", "inv-1", "call-1", "d-t2",
                "read ok body", "read ok body", "{\"path\":\"a.cs\"}", null, null),
            new(3, "tool", "apply_patch", "filesystem.write", true, "ConfirmedResult", "inv-2", "call-2", "d-t3",
                "patched ok", "patched ok", "{\"path\":\"b.cs\"}", null, null),
            new(4, "process", "", "", false, "", "", "", "d-p4", "second process body", "second process body", "{}", null, null),
            new(5, "tool", "run_shell", "process.execute", true, "KnownNotStarted", "inv-3", "call-3", "d-t5",
                null, "protocol explanation for not-started shell", "{\"command\":\"echo hi\"}", "cancelled before dispatch", null)
        };
        var manifest = new R2DManifest(sessionId, turnId, runId, group, "user prompt body");
        await R2DDatasets.BuildSqliteFromManifestAsync(storeDir, manifest);
        await R2DDbAssertions.AssertHealthyFullAsync(storeDir);

        var db = new SessionContentDatabase(storeDir);
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        var resume = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, sessionId);
        Assert.That(resume.CompleteProtocolBoundary, Is.EqualTo(resume.EffectiveMessages.Count));
        // user(1) + process(1) + 只读工具对(2) + 副作用工具对(2) + process(1) + 未启动工具对(2) = 9。
        Assert.That(resume.EffectiveMessages.Count, Is.EqualTo(9));

        var declParts = resume.EffectiveMessages
                              .SelectMany(m => m.Parts)
                              .Where(p => p.PartKind == "tool_call_declaration")
                              .ToArray();
        Assert.That(declParts, Is.Not.Empty);
        Assert.That(declParts.All(p => p.SourceScope == "tool_arguments" && p.BodyText is not null &&
                                      p.BodyText.StartsWith('{')), Is.True,
                    "Store-built declaration parts must resolve tool_arguments body for strict resume.");

        await using var store = new SessionContentIncrementalStore(db);
        var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        Assert.That(snap.RequiresInspection, Is.False, "Settled KnownNotStarted and ConfirmedResult must not block inspection.");
        var notStarted = snap.ToolCalls.Single(t => t.Outcome == SessionContentToolOutcome.KnownNotStarted);
        Assert.That(notStarted.UiResultContentId, Is.Null);
        Assert.That(notStarted.ProtocolResultContentId, Is.Not.Null);
        var protoBlob = SessionContentBlobStore.Read(
            conn, null, sessionId, new SessionContentBlobRef(sessionId, notStarted.ProtocolResultContentId!));
        Assert.That(protoBlob!.BodyText, Is.EqualTo("protocol explanation for not-started shell"));

        // 同进程双连接确定性乐观父位置冲突复核。
        await using var writerA = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
        await using var writerB = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
        var snapA = await writerA.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        var snapB = await writerB.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        Assert.That(snapA.LastCommitPosition, Is.EqualTo(snapB.LastCommitPosition));
        // 同一父位置只能有一个新提交成功，另一写者收到乐观并发冲突且不被毒化。
        var reqA = new SessionContentBatchRequest(
            sessionId, "optimistic-a", snapA.LastCommitPosition, 1_700_000_009_001,
            [new AppendProtocolMessageFact(runId, "m-opt-a", resume.CompleteProtocolBoundary, "Assistant", "reply a",
                TurnIdForTimeline : turnId, DisplayEntryId : "d-opt-a", TimelineEntryKind : "final",
                AdvanceCompleteBoundary : true, EventId : "ev-opt-a")]);
        var reqB = new SessionContentBatchRequest(
            sessionId, "optimistic-b", snapB.LastCommitPosition, 1_700_000_009_002,
            [new AppendProtocolMessageFact(runId, "m-opt-b", resume.CompleteProtocolBoundary, "Assistant", "reply b",
                TurnIdForTimeline : turnId, DisplayEntryId : "d-opt-b", TimelineEntryKind : "final",
                AdvanceCompleteBoundary : true, EventId : "ev-opt-b")]);
        var rA = await writerA.CommitBatchAsync(reqA, CancellationToken.None);
        Assert.That(rA.CommitPosition, Is.EqualTo(snapA.LastCommitPosition + 1));
        var ex = await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
            await writerB.CommitBatchAsync(reqB, CancellationToken.None));
        Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        Assert.That(writerB.IsWritePoisoned, Is.False);
    }

    [Test]
    public async Task TwoProcessCrossSession_BarrierHandshakeForcesOverlap_MeasuresQueueAndReaders()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "store");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);

        var sid1 = R2DDatasets.NewHex32();
        var sid2 = R2DDatasets.NewHex32();
        await SeedContendSessionAsync(storeDir, sid1, "t1", "r1");
        await SeedContendSessionAsync(storeDir, sid2, "t2", "r2");

        var signalDir = Path.Combine(ws.Root, "signals");
        Directory.CreateDirectory(signalDir);
        var children = new List<ChildHandle>();
        try
        {
            children.Add(Launch(ws, "content-contend-worker", storeDir, "cross-writer", sid1, "t1", "r1", "w0", "150", signalDir, "0"));
            children.Add(Launch(ws, "content-contend-worker", storeDir, "cross-writer", sid2, "t2", "r2", "w1", "150", signalDir, "0"));
            children.Add(Launch(ws, "content-contend-worker", storeDir, "reader", sid1, "t1", "r1", "r0", "300", signalDir, "0"));

            for (var i = 0; i < 3; i++)
                await WaitForFileAsync(Path.Combine(signalDir, $"ready-{new[] { "w0", "w1", "r0" }[i]}.json"),
                                       TimeSpan.FromSeconds(45), children.ToArray());

            var targetQpc = Stopwatch.GetTimestamp() + (long)(0.3 * Stopwatch.Frequency);
            WriteAtomic(Path.Combine(signalDir, "go"), targetQpc.ToString(CultureInfo.InvariantCulture));

            foreach (var c in children)
            {
                var (exit, stdout, stderr) = await c.WaitAsync(TimeSpan.FromSeconds(120));
                Assert.That(exit, Is.EqualTo(0), $"Contend worker failed:\n{stdout}\n{stderr}");
            }
        }
        finally
        {
            foreach (var c in children) c.Dispose();
        }

        var w0 = ReadJsonFile(Path.Combine(signalDir, "result-w0.json"));
        var w1 = ReadJsonFile(Path.Combine(signalDir, "result-w1.json"));
        var r0 = ReadJsonFile(Path.Combine(signalDir, "result-r0.json"));
        var all = new[] { w0, w1, r0 };
        Assert.That(all.Select(j => j.GetProperty("pid").GetInt32()).Distinct().Count(), Is.EqualTo(3));
        Assert.That(all.Select(j => j.GetProperty("pid").GetInt32()), Does.Not.Contain(Environment.ProcessId));

        // 握手屏障实际同时释放 + 活跃写入窗口强制重叠断言。
        var overlapWriterMs = QpcToMs(Math.Min(w0.GetProperty("lastCommitEndQpc").GetInt64(), w1.GetProperty("lastCommitEndQpc").GetInt64()) -
                                      Math.Max(w0.GetProperty("firstCommitStartQpc").GetInt64(), w1.GetProperty("firstCommitStartQpc").GetInt64()));
        Assert.That(overlapWriterMs, Is.GreaterThanOrEqualTo(100), "Two writer processes must have overlapping write windows.");
        var readerOverlapMs = QpcToMs(Math.Min(r0.GetProperty("endQpc").GetInt64(), w0.GetProperty("endQpc").GetInt64()) -
                                      Math.Max(r0.GetProperty("startQpc").GetInt64(), w0.GetProperty("startQpc").GetInt64()));
        Assert.That(readerOverlapMs, Is.GreaterThan(0), "Reader and writer windows must overlap.");

        foreach (var w in new[] { w0, w1 })
        {
            Assert.That(w.GetProperty("parentConflicts").GetInt32(), Is.EqualTo(0));
            Assert.That(w.GetProperty("busyErrors").GetInt32(), Is.EqualTo(0));
            Assert.That(w.GetProperty("successCount").GetInt32(), Is.EqualTo(150));
        }

        // 每会话独立提交位置：初始 1 + 2 次预热 + 150 次测量提交 = 153。
        await VerifyAllBatchesSlotsAsync(storeDir, sid1, 1 + 2 + 150);
        await VerifyAllBatchesSlotsAsync(storeDir, sid2, 1 + 2 + 150);

        TestContext.Out.WriteLine(
            string.Create(CultureInfo.InvariantCulture,
                          $"R2D cross-session contention: overlapWriterMs={overlapWriterMs:F1}, readerOverlapMs={readerOverlapMs:F1}, " +
                          $"w0 median={w0.GetProperty("medianMs").GetDouble():F3} p95={w0.GetProperty("p95Ms").GetDouble():F3} max={w0.GetProperty("maxMs").GetDouble():F3}, " +
                          $"w1 median={w1.GetProperty("medianMs").GetDouble():F3} p95={w1.GetProperty("p95Ms").GetDouble():F3} max={w1.GetProperty("maxMs").GetDouble():F3}, " +
                          $"reader median={r0.GetProperty("medianMs").GetDouble():F3} p95={r0.GetProperty("p95Ms").GetDouble():F3} max={r0.GetProperty("maxMs").GetDouble():F3}"));
    }

    [Test]
    public async Task TwoProcessForcedLockQueue_BeginImmediateWaitsInsideHolderWindow()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "store");
        await new SessionContentDatabase(storeDir).CreateNewAsync(CancellationToken.None);
        var sid = R2DDatasets.NewHex32();
        await SeedContendSessionAsync(storeDir, sid, "t1", "r1");

        var signalDir = Path.Combine(ws.Root, "signals-q");
        var children = new List<ChildHandle>();
        try
        {
            var holder = Launch(ws, "content-lock-holder", storeDir, sid, signalDir, "8000");
            children.Add(holder);
            await WaitForFileAsync(Path.Combine(signalDir, "lock-acquired.json"), TimeSpan.FromSeconds(30));
            var acquired = ReadJsonFile(Path.Combine(signalDir, "lock-acquired.json"));
            Assert.That(acquired.GetProperty("synchronous").GetInt64(), Is.EqualTo(2));
            Assert.That(acquired.GetProperty("busyTimeout").GetInt64(), Is.EqualTo(5000));

            var waiter = Launch(ws, "content-lock-waiter", storeDir, sid, "t1", "r1", "begin",
                                "unused", "0", signalDir, "b0");
            children.Add(waiter);
            await WaitForFileAsync(Path.Combine(signalDir, "waiter-ready-b0.json"), TimeSpan.FromSeconds(30));
            WriteAtomic(Path.Combine(signalDir, "start-waiter-b0"), "go");

            await Task.Delay(600).ConfigureAwait(false);
            Assert.That(waiter.Process.HasExited, Is.False, "Waiter must still be queued while holder owns BEGIN IMMEDIATE lock.");

            WriteAtomic(Path.Combine(signalDir, "release-lock"), "release");
            var (hExit, hOut, hErr) = await holder.WaitAsync(TimeSpan.FromSeconds(30));
            var (wExit, wOut, wErr) = await waiter.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(hExit, Is.EqualTo(0), hErr + hOut);
            Assert.That(wExit, Is.EqualTo(0), wErr + wOut);
        }
        finally
        {
            foreach (var c in children) c.Dispose();
        }

        var acquiredEnd = ReadJsonFile(Path.Combine(signalDir, "lock-acquired.json")).GetProperty("acquiredQpc").GetInt64();
        var released = ReadJsonFile(Path.Combine(signalDir, "lock-released.json"));
        var result = ReadJsonFile(Path.Combine(signalDir, "waiter-result-b0.json"));
        var releasedQpc = released.GetProperty("releasedQpc").GetInt64();
        var startQpc = result.GetProperty("startQpc").GetInt64();
        var endQpc = result.GetProperty("endQpc").GetInt64();

        Assert.That(released.GetProperty("reason").GetString(), Is.EqualTo("signal"));
        Assert.That(acquiredEnd, Is.LessThan(startQpc));
        Assert.That(startQpc, Is.LessThan(releasedQpc));
        Assert.That(releasedQpc, Is.LessThanOrEqualTo(endQpc));
        Assert.That(result.GetProperty("outcome").GetString(), Is.EqualTo("begin-completed"));
        var elapsedMs = result.GetProperty("elapsedMs").GetDouble();
        Assert.That(elapsedMs, Is.GreaterThanOrEqualTo(300));

        TestContext.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"R2D forced lock queue: beginImmediateQueueMs={elapsedMs:F2} (holder held and released by handshake, causal window verified)."));
    }

    [Test]
    public async Task TwoProcessBusyTimeout_ThrowsLockConflictOrBusy_ThenIdempotentRetryCommitsOnce()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "store");
        await new SessionContentDatabase(storeDir).CreateNewAsync(CancellationToken.None);
        var sid = R2DDatasets.NewHex32();
        await SeedContendSessionAsync(storeDir, sid, "t1", "r1");

        long expectedParent;
        await using (var conn = await new SessionContentDatabase(storeDir).OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT last_commit_position FROM session WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", sid);
            expectedParent = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        var signalDir = Path.Combine(ws.Root, "signals-busy");
        var children = new List<ChildHandle>();
        const string commitId = "busy-retry-commit-1";
        var sameArgs = new[] { "content-lock-waiter", storeDir, sid, "t1", "r1", "commit", commitId, expectedParent.ToString(CultureInfo.InvariantCulture) };

        try
        {
            var holder = Launch(ws, "content-lock-holder", storeDir, sid, signalDir, "20000");
            children.Add(holder);
            await WaitForFileAsync(Path.Combine(signalDir, "lock-acquired.json"), TimeSpan.FromSeconds(30));

            var waiter1 = Launch(ws, [.. sameArgs, signalDir, "b1"]);
            children.Add(waiter1);
            await WaitForFileAsync(Path.Combine(signalDir, "waiter-ready-b1.json"), TimeSpan.FromSeconds(30));
            WriteAtomic(Path.Combine(signalDir, "start-waiter-b1"), "go");
            var (w1Exit, w1Out, w1Err) = await waiter1.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.That(w1Exit, Is.EqualTo(0), w1Out + w1Err);

            WriteAtomic(Path.Combine(signalDir, "release-lock"), "release");
            var (hExit, hOut, hErr) = await holder.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(hExit, Is.EqualTo(0), hOut + hErr);
        }
        finally
        {
            foreach (var c in children) c.Dispose();
        }

        var r1 = ReadJsonFile(Path.Combine(signalDir, "waiter-result-b1.json"));
        var releasedQpc = ReadJsonFile(Path.Combine(signalDir, "lock-released.json")).GetProperty("releasedQpc").GetInt64();
        Assert.That(r1.GetProperty("outcome").GetString(), Is.EqualTo("error"), r1.GetProperty("message").GetString());
        Assert.That(r1.GetProperty("category").GetString(), Is.EqualTo("LockConflictOrBusy"));
        Assert.That(r1.GetProperty("isWritePoisoned").GetBoolean(), Is.False);
        Assert.That(r1.GetProperty("commitFoundOnDiskPosition").GetInt64(), Is.EqualTo(-1));
        Assert.That(r1.GetProperty("receiptCommitPosition").GetInt64(), Is.EqualTo(-1));
        Assert.That(r1.GetProperty("busyTimeoutMs").GetInt64(), Is.EqualTo(5000));
        Assert.That(r1.GetProperty("synchronous").GetInt64(), Is.EqualTo(2));
        Assert.That(r1.GetProperty("endQpc").GetInt64(), Is.LessThanOrEqualTo(releasedQpc));
        var busyElapsedMs = r1.GetProperty("elapsedMs").GetDouble();
        Assert.That(busyElapsedMs, Is.GreaterThan(3_500).And.LessThan(12_000));

        // 释放后同 CommitId 同参数重试成功一次，第三次重放命中幂等返回原位置。
        async Task<JsonElement> RunRetryAsync(string workerId)
        {
            var child = Launch(ws, "content-lock-waiter", storeDir, sid, "t1", "r1", "commit",
                               commitId, expectedParent.ToString(CultureInfo.InvariantCulture), signalDir, workerId);
            try
            {
                await WaitForFileAsync(Path.Combine(signalDir, $"waiter-ready-{workerId}.json"), TimeSpan.FromSeconds(30));
                WriteAtomic(Path.Combine(signalDir, $"start-waiter-{workerId}"), "go");
                var (exit, stdout, stderr) = await child.WaitAsync(TimeSpan.FromSeconds(45));
                Assert.That(exit, Is.EqualTo(0), stdout + stderr);
            }
            finally
            {
                child.Dispose();
            }

            return ReadJsonFile(Path.Combine(signalDir, $"waiter-result-{workerId}.json"));
        }

        var retry1 = await RunRetryAsync("b2");
        Assert.That(retry1.GetProperty("outcome").GetString(), Is.EqualTo("committed"), retry1.GetProperty("message").GetString());
        Assert.That(retry1.GetProperty("wasIdempotentReplay").GetBoolean(), Is.False);
        Assert.That(retry1.GetProperty("receiptCommitPosition").GetInt64(), Is.EqualTo(expectedParent + 1));

        var retry2 = await RunRetryAsync("b3");
        Assert.That(retry2.GetProperty("outcome").GetString(), Is.EqualTo("committed"));
        Assert.That(retry2.GetProperty("wasIdempotentReplay").GetBoolean(), Is.True);
        Assert.That(retry2.GetProperty("receiptCommitPosition").GetInt64(), Is.EqualTo(expectedParent + 1));

        await using (var verifyConn = await new SessionContentDatabase(storeDir).OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = verifyConn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM commit_batch WHERE session_id = $sid AND commit_id = $cid;";
            cmd.Parameters.AddWithValue("$sid", sid);
            cmd.Parameters.AddWithValue("$cid", commitId);
            Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync()), Is.EqualTo(1), "Idempotent retry must not duplicate commit_batch row.");
        }

        TestContext.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"R2D busy timeout: firstAttemptMs={busyElapsedMs:F2}, category=LockConflictOrBusy, poisoned=false, retryPosition={expectedParent + 1}, replaySamePosition=true."));
    }

    [Test]
    public async Task SameSessionTwoProcess_ExecutionLockMutualExclusion_AndOptimisticContention()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "store");
        await new SessionContentDatabase(storeDir).CreateNewAsync(CancellationToken.None);
        var sidLock = R2DDatasets.NewHex32();
        var sidOpt = R2DDatasets.NewHex32();
        await SeedContendSessionAsync(storeDir, sidLock, "tl", "rl");
        await SeedContendSessionAsync(storeDir, sidOpt, "to", "ro");

        async Task RunPairAsync(string mode, string sid, string tid, string rid, string tag)
        {
            var signalDir = Path.Combine(ws.Root, "sig-" + tag);
            var children = new List<ChildHandle>();
            try
            {
                children.Add(Launch(ws, "content-contend-worker", storeDir, mode, sid, tid, rid, tag + "-0", "50", signalDir, "4"));
                children.Add(Launch(ws, "content-contend-worker", storeDir, mode, sid, tid, rid, tag + "-1", "50", signalDir, "4"));
                await WaitForFileAsync(Path.Combine(signalDir, $"ready-{tag}-0.json"), TimeSpan.FromSeconds(45), children.ToArray());
                await WaitForFileAsync(Path.Combine(signalDir, $"ready-{tag}-1.json"), TimeSpan.FromSeconds(45), children.ToArray());
                WriteAtomic(Path.Combine(signalDir, "go"), (Stopwatch.GetTimestamp() + (long)(0.2 * Stopwatch.Frequency)).ToString(CultureInfo.InvariantCulture));

                foreach (var c in children)
                {
                    var (exit, stdout, stderr) = await c.WaitAsync(TimeSpan.FromSeconds(90));
                    Assert.That(exit, Is.EqualTo(0), stdout + stderr);
                }
            }
            finally
            {
                foreach (var c in children) c.Dispose();
            }
        }

        await RunPairAsync("session-lock", sidLock, "tl", "rl", "lk");
        var a0 = ReadJsonFile(Path.Combine(ws.Root, "sig-lk", "result-lk-0.json"));
        var a1 = ReadJsonFile(Path.Combine(ws.Root, "sig-lk", "result-lk-1.json"));
        Assert.That(a0.GetProperty("parentConflicts").GetInt32(), Is.EqualTo(0));
        Assert.That(a1.GetProperty("parentConflicts").GetInt32(), Is.EqualTo(0));

        var intervals = new List<(long S, long E, int Worker)>();
        foreach (var (elem, idx) in new[] { (a0, 0), (a1, 1) })
        {
            foreach (var pair in elem.GetProperty("criticalIntervals").EnumerateArray())
                intervals.Add((pair[0].GetInt64(), pair[1].GetInt64(), idx));
        }
        var sortedIntervals = intervals.OrderBy(x => x.S).ToArray();
        for (var i = 1; i < sortedIntervals.Length; i++)
            Assert.That(sortedIntervals[i].S >= sortedIntervals[i - 1].E, Is.True,
                        "Critical sections of two processes under execution file lock must not overlap.");

        // 同会话 1 初始 + 每进程 2 预热（2*2=4）+ 50*2 测量提交 = 105。
        await VerifyAllBatchesSlotsAsync(storeDir, sidLock, 105);

        await RunPairAsync("optimistic", sidOpt, "to", "ro", "op");
        var b0 = ReadJsonFile(Path.Combine(ws.Root, "sig-op", "result-op-0.json"));
        var b1 = ReadJsonFile(Path.Combine(ws.Root, "sig-op", "result-op-1.json"));
        Assert.That(b0.GetProperty("successCount").GetInt32(), Is.EqualTo(50));
        Assert.That(b1.GetProperty("successCount").GetInt32(), Is.EqualTo(50));
        // 预热各 2 次 + 成功 100 次 = 总成功提交 104；全部位置连续且与 session 头一致。
        await VerifyAllBatchesSlotsAsync(storeDir, sidOpt, 1 + 4 + 100);

        var optEvents = new List<(long EndQpc, int Worker)>(100);
        foreach (var (elem, idx) in new[] { (b0, 0), (b1, 1) })
        {
            foreach (var tick in elem.GetProperty("commitSuccessEndQpc").EnumerateArray())
                optEvents.Add((tick.GetInt64(), idx));
        }
        optEvents.Sort((x, y) => x.EndQpc.CompareTo(y.EndQpc));
        var optAlternations = 0;
        var optMaxConsec    = 1;
        var curConsec       = 1;
        for (var i = 1; i < optEvents.Count; i++)
        {
            if (optEvents[i].Worker != optEvents[i - 1].Worker)
            {
                optAlternations++;
                curConsec = 1;
            }
            else
            {
                curConsec++;
                if (curConsec > optMaxConsec) optMaxConsec = curConsec;
            }
        }

        TestContext.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"R2D same-session: executionLock parentConflicts=0 & intervalsDisjoint=true; " +
            $"optimistic(backoff-on-conflict,40-cap) op0(conflicts={b0.GetProperty("parentConflicts").GetInt32()},maxAttempts={b0.GetProperty("maxAttemptsPerOp").GetInt32()}) " +
            $"op1(conflicts={b1.GetProperty("parentConflicts").GetInt32()},maxAttempts={b1.GetProperty("maxAttemptsPerOp").GetInt32()}), " +
            $"busyErrors={b0.GetProperty("busyErrors").GetInt32() + b1.GetProperty("busyErrors").GetInt32()}, " +
            $"interleaving(alternations={optAlternations}/{Math.Max(0, optEvents.Count - 1)},maxConsecutive={optMaxConsec})."));
    }

    [Test]
    [Explicit("Zero-backoff 40-retry optimistic CAS stress comparison: preserves original zero-backoff probe to reproduce phase-lock under fair cross-process write alternation.")]
    public async Task SameSessionTwoProcess_OptimisticZeroBackoff_40Retry_StressComparison()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "store");
        await new SessionContentDatabase(storeDir).CreateNewAsync(CancellationToken.None);
        var sidOpt = R2DDatasets.NewHex32();
        await SeedContendSessionAsync(storeDir, sidOpt, "to", "ro");

        var signalDir = Path.Combine(ws.Root, "sig-op-zb");
        var children  = new List<ChildHandle>();
        try
        {
            children.Add(Launch(ws, "content-contend-worker", storeDir, "optimistic-zero-backoff", sidOpt, "to", "ro", "opzb-0", "50", signalDir, "4"));
            children.Add(Launch(ws, "content-contend-worker", storeDir, "optimistic-zero-backoff", sidOpt, "to", "ro", "opzb-1", "50", signalDir, "4"));
            await WaitForFileAsync(Path.Combine(signalDir, "ready-opzb-0.json"), TimeSpan.FromSeconds(45), children.ToArray());
            await WaitForFileAsync(Path.Combine(signalDir, "ready-opzb-1.json"), TimeSpan.FromSeconds(45), children.ToArray());
            WriteAtomic(Path.Combine(signalDir, "go"), (Stopwatch.GetTimestamp() + (long)(0.2 * Stopwatch.Frequency)).ToString(CultureInfo.InvariantCulture));

            foreach (var c in children)
            {
                var (exit, stdout, stderr) = await c.WaitAsync(TimeSpan.FromSeconds(90));
                Assert.That(exit, Is.EqualTo(0), stdout + stderr);
            }
        }
        finally
        {
            foreach (var c in children) c.Dispose();
        }

        await VerifyAllBatchesSlotsAsync(storeDir, sidOpt, 1 + 4 + 100);
    }

    [Test]
    public async Task WalPeakAndCheckpoint_LongReaderPinningAndRelease_Measured()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "wal-store");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        var sid = R2DDatasets.NewHex32();
        await SeedContendSessionAsync(storeDir, sid, "t1", "r1");

        var summary = new string('w', 200);
        long walPeakWithoutReader = 0;
        long walBeforeExplicit = 0;

        await using (var store = new SessionContentIncrementalStore(db))
        {
            var parent = 1L;
            for (var i = 0; i < 350; i++)
            {
                var r = await store.CommitBatchAsync(BuildWalBatch(sid, "t1", "r1", i, ref parent, summary), CancellationToken.None);
                parent = r.CommitPosition;
            }
            var walPath = db.DatabasePath + "-wal";
            walPeakWithoutReader = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            walBeforeExplicit = walPeakWithoutReader;

            // 读取连接建立固定快照（长读事务不释放）。
            await using var readerConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            var readerTx = readerConn.BeginTransaction(deferred : true);
            using (var pin = readerConn.CreateCommand())
            {
                pin.Transaction = readerTx;
                pin.CommandText = "SELECT COUNT(*) FROM timeline_entry;";
                _ = pin.ExecuteScalar();
            }

            // 先记录读者固定点附近的 WAL 尾部，再在读者保持打开期间追加新提交，验证新帧不能越过读者快照被检查点。
            var (busyR, logR, ckptR, msR) = await RunPassiveCheckpointAsync(store.ActiveConnectionForDiagnostics!);

            for (var i = 350; i < 550; i++)
            {
                var r = await store.CommitBatchAsync(BuildWalBatch(sid, "t1", "r1", i, ref parent, summary), CancellationToken.None);
                parent = r.CommitPosition;
                var walNow = new FileInfo(walPath).Length;
                if (walNow > walPeakWithoutReader) walPeakWithoutReader = walNow;
            }

            var (busyR2, logR2, ckptR2, msR2) = await RunPassiveCheckpointAsync(store.ActiveConnectionForDiagnostics!);
            var walWithLongReader = new FileInfo(walPath).Length;
            Assert.That(logR2, Is.GreaterThan(logR), "WAL should grow with new commits while reader holds snapshot.");
            Assert.That(ckptR2, Is.LessThan(logR2), "Pinned long reader must prevent checkpointing frames after its snapshot mark.");

            readerTx.Rollback();
            readerTx.Dispose();

            var sw = Stopwatch.StartNew();
            await store.CheckpointTruncateAsync(CancellationToken.None);
            sw.Stop();
            var walAfter = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
            Assert.That(walAfter, Is.EqualTo(0), "TRUNCATE checkpoint after reader release must zero WAL.");

            TestContext.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"R2D WAL/checkpoint: initialWal={walBeforeExplicit}, peakWalWithLongReader={walWithLongReader}, peakObserved={walPeakWithoutReader}, " +
                $"passive1(busy/log/ckpt/ms)={busyR}/{logR}/{ckptR}/{msR:F2}, passive2={busyR2}/{logR2}/{ckptR2}/{msR2:F2}, " +
                $"truncateAfterReleaseMs={sw.Elapsed.TotalMilliseconds:F2}, walAfterTruncate={walAfter}"));
        }

        await R2DDbAssertions.AssertHealthyFullAsync(storeDir);
    }

    private static SessionContentBatchRequest BuildWalBatch(
        string sid, string tid, string rid, int i, ref long parent, string summary)
    {
        // parent 参数保留调用点更新语义；当前批次为单条 Assistant 消息。
        return new SessionContentBatchRequest(
            sid, $"wal-b-{i}", parent, 1_700_000_300_000 + i,
            [
                new AppendProtocolMessageFact(rid, $"m-wal-{i}", i + 1, "Assistant",
                                              summary + i, AdvanceCompleteBoundary : true, EventId : $"ev-wal-{i}")
            ]);
    }

    private static async Task<(long Busy, long Log, long Checkpointed, double Ms)> RunPassiveCheckpointAsync(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
        var sw = Stopwatch.StartNew();
        using var reader = await cmd.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True);
        var busy = reader.GetInt64(0);
        var log = reader.GetInt64(1);
        var ckpt = reader.GetInt64(2);
        sw.Stop();
        return (busy, log, ckpt, sw.Elapsed.TotalMilliseconds);
    }

    [Test]
    public async Task ListCacheDecision_V3KeysetListVsIndependentSessionIndexDb_MeasuresCost()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "list-store");
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);

        const int sessionCount = 2_000;
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        using (var tx = conn.BeginTransaction(deferred : false))
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO session (session_id, workspace_root, initial_model_id, title, title_pending_generation,
                                         last_commit_position, complete_protocol_boundary, acknowledged_through_commit_position,
                                         created_utc, updated_utc, last_activity_utc)
                    VALUES ($sid, 'C:\work', 'gpt', $title, 0, 1, 1, 0, $utc, $utc, $act);
                    """;
                var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
                var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
                var pUtc = cmd.Parameters.Add("$utc", SqliteType.Integer);
                var pAct = cmd.Parameters.Add("$act", SqliteType.Integer);
                for (var i = 0; i < sessionCount; i++)
                {
                    pSid.Value = i.ToString("D32");
                    pTitle.Value = $"Session {i}";
                    pUtc.Value = 1_700_000_000_000L + i;
                    pAct.Value = 1_700_000_000_000L + (i / 4); // 4 条同值并列检验键集决胜键
                    cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }

        // v3 主库键集列表查询（热 30 次）与 EXPLAIN 计划核验。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            var plan = SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.ListSessionsFirstPageSql, ("$upperActivity", long.MaxValue), ("$limit", 51L));
            var planText = string.Join(" | ", plan);
            Assert.That(planText, Does.Contain("ix_session_activity_keyset"));
            Assert.That(planText, Does.Not.Contain("SCAN session "));
            TestContext.Out.WriteLine("ListSessions plan: " + planText);

            var page1Lat = new List<double>();
            var page2Lat = new List<double>();
            for (var i = 0; i < 35; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                var p1 = SessionContentQueryStore.ListSessions(conn, null, 50);
                var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (i >= 5) page1Lat.Add(ms);

                Assert.That(p1.Items, Has.Count.EqualTo(50));
                Assert.That(p1.NextCursor, Is.Not.Null);
                var t1 = Stopwatch.GetTimestamp();
                var p2 = SessionContentQueryStore.ListSessions(conn, null, 50, p1.NextCursor);
                var ms2 = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
                if (i >= 5) page2Lat.Add(ms2);
                Assert.That(p2.Items, Has.Count.EqualTo(50));
            }

            TestContext.Out.WriteLine($"v3 ListSessions warm page1: {SampleStats.From(page1Lat).FormatMs()}, page2: {SampleStats.From(page2Lat).FormatMs()}");
        }

        // 独立可重建列表缓存 session-index.db：写入维护成本与查询成本。
        var index = new SessionIndexStore(storeDir);
        await index.InitializeAsync(CancellationToken.None);
        var writeLat = new List<double>();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 200; i++)
        {
            var summary = new SessionSummary
            {
                Id = i.ToString("D32"),
                WorkspaceRoot = @"C:\work",
                ProjectAssignmentState = SessionProjectAssignmentState.NoProject,
                Title = $"Session {i}",
                CreatedUtc = now,
                UpdatedUtc = now,
                LastActivityUtc = now.AddMilliseconds(i / 4),
                TurnCount = 1,
                CommitSequence = 1,
                IndexedBytes = 100
            };
            var t0 = Stopwatch.GetTimestamp();
            await index.TryAdvanceFromCommitAsync(summary, 100, now, CancellationToken.None);
            writeLat.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        }

        var indexQueryLat = new List<double>();
        for (var i = 0; i < 30; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var rows = await index.ListSummariesAsync(new SessionSummaryQuery { Limit = 50, Archived = false }, CancellationToken.None);
            indexQueryLat.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            Assert.That(rows.Count, Is.EqualTo(50));
        }

        var space = StoreSpaceUsage.Measure(storeDir);
        TestContext.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"List cache comparison: session-index upsert avg/median={writeLat.Average():F3}/{SampleStats.From(writeLat).Median:F3} ms, " +
            $"session-index warm query={SampleStats.From(indexQueryLat).FormatMs()}, " +
            $"session-index.db bytes={space.ListIndexDbBytes}, wal={space.ListIndexWalBytes}, v3 main db already includes session rows and keyset index (no extra DB)."));
    }
}
