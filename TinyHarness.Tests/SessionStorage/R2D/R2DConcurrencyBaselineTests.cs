using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2D;

/// <summary>
///     <para>R0“跨会话并发竞争”补测：按写者统计 BEGIN IMMEDIATE 获取耗时、带明确分母的忙失败率、WAL 增长/峰值与真实提交交错。</para>
///     <para>Cross-session contention baseline: per-writer BEGIN IMMEDIATE timings, busy failure rate with explicit denominator, WAL growth/peak, and commit-level interleaving.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class R2DConcurrencyBaselineTests
{
    private sealed record WorkerRoundData(
        string WorkerId, int Pid, long SuccessCount, long TotalCommitAttempts, long BusyFailureAttempts,
        long BusyPoisonedCount, long ParentConflicts, double[] BeginMs, List<(long S, long E)> CallIntervals,
        long[] SuccessEndQpc, List<(long S, long E)> ActiveTxIntervals);

    private sealed record ScenarioRound(
        string Scenario, int Round, int ExecDelayMs, Dictionary<string, WorkerRoundData> Writers,
        int ReaderPid, double EnvelopeOverlapMs, double SimultaneousInCommitCallMs,
        long ActiveTxOverlapPairs, double MaxActiveTxOverlapMs, long CompletionAlternations, int MaxConsecutiveCommitsByOneWriter,
        string CompletionOrderPrefix, long WalAtGoBytes, long WalPeakExternalBytes, long WalPeakBytes,
        long WalEndBeforeCloseBytes, long PostCheckpointWalBytes, double WindowSpanMs, int ExternalWalSamples);

    [Test]
    public async Task CrossSession2W1R_BeginImmediateBusyRateWalAndInterleaving_WithExploratoryThresholds()
    {
        using var ws = new R2DIsolatedRoot();
        const int commitsPerWriter = 400;
        const int roundsCount = 3;

        var idleBeginMs = MeasureIdleBeginImmediateBaseline(ws);

        var scenarios = new (string Name, int ExecDelayMs)[]
        {
            ("tight-unthrottled", 0),
            ("paced-jitter-out-of-tx", 5)
        };

        var scenarioResults = new List<ScenarioRound>();
        foreach (var (scenarioName, delayMs) in scenarios)
            for (var r = 0; r < roundsCount; r++)
                scenarioResults.Add(await RunOneRoundAsync(ws, scenarioName, r, commitsPerWriter, delayMs));

        var scenarioSummaries = new List<object>();
        var perScenarioComputed = new Dictionary<string, ScenarioComputed>(StringComparer.Ordinal);

        foreach (var (scenarioName, delayMs) in scenarios)
        {
            var rounds = scenarioResults.Where(r => r.Scenario == scenarioName).OrderBy(r => r.Round).ToArray();
            var comp = ComputeScenarioStats(rounds, idleBeginMs);
            perScenarioComputed[scenarioName] = comp;

            scenarioSummaries.Add(new
            {
                scenario = scenarioName,
                execDelayMsOutsideTransaction = delayMs,
                rounds = rounds.Length,
                commitsPerWriterPerRound = commitsPerWriter,
                perWriterBeginImmediate = new[]
                {
                    BuildWriterBeginSummary("w0", comp.BeginByWriter["w0"]),
                    BuildWriterBeginSummary("w1", comp.BeginByWriter["w1"])
                },
                busyFailure = new
                {
                    formula = "busyFailureRate = busyFailureAttempts / totalCommitAttempts（totalCommitAttempts 为实际调用 CommitBatchAsync 的次数，内层 finally 对每次调用恰好计数一次）",
                    perRound = rounds.Select(rr =>
                    {
                        var d = rr.Writers.Values.Sum(w => w.TotalCommitAttempts);
                        var n = rr.Writers.Values.Sum(w => w.BusyFailureAttempts);
                        return new
                        {
                            rr.Round, denominatorTotalAttempts = d, numeratorBusyAttempts = n,
                            rate = d > 0 ? (double)n / d : 0,
                            writers = rr.Writers.Values.Select(w => new { w.WorkerId, w.TotalCommitAttempts, w.BusyFailureAttempts, w.SuccessCount, w.BusyPoisonedCount }).ToArray()
                        };
                    }).ToArray(),
                    pooledDenominatorTotalAttempts = comp.TotalAttempts,
                    pooledNumeratorBusyAttempts = comp.BusyAttempts,
                    pooledCommittedAttempts = comp.CommittedAttempts,
                    pooledBusyFailureRate = comp.PooledBusyRate,
                    busyPoisonedCountTotal = comp.BusyPoisonedTotal
                },
                walGrowth = comp.WalSummaries,
                interleaving = new
                {
                    definition = "completionAlternations/maxConsecutiveCommitsByOneWriter 由两写者成功提交完成 QPC 时间戳合并排序计算（不受 BEGIN 排队等待区间虚增）；lockHeldGuaranteedIntervalOverlapPairs 由 [BEGIN IMMEDIATE 成功返回, 调用 tx.Commit 前] 的写锁必持子区间计算（避免提交后 OS 抢占导致锁已释放但托管时间戳未采样）",
                    perRound = rounds.Select(rr => new
                    {
                        rr.Round,
                        envelopeWindowOverlapMs = rr.EnvelopeOverlapMs,
                        simultaneousInCommitCallMsIncludingLockWait = rr.SimultaneousInCommitCallMs,
                        lockHeldGuaranteedIntervalOverlapPairs = rr.ActiveTxOverlapPairs,
                        maxLockHeldGuaranteedIntervalOverlapMs = rr.MaxActiveTxOverlapMs,
                        commitCompletionAlternations = rr.CompletionAlternations,
                        totalCompletionTransitions = commitsPerWriter * 2 - 1,
                        commitCompletionAlternationRate = (double)rr.CompletionAlternations / (commitsPerWriter * 2 - 1),
                        maxConsecutiveCommitsByOneWriter = rr.MaxConsecutiveCommitsByOneWriter,
                        completionOrderFirst40 = rr.CompletionOrderPrefix,
                        w0Pid = rr.Writers["w0"].Pid, w1Pid = rr.Writers["w1"].Pid, readerPid = rr.ReaderPid
                    }).ToArray()
                }
            });
        }

        // 探索性回归门槛（非 R0 冻结阈值，不追认冻结项达标、不覆盖冻结阈值）：
        // 固定上限基于 paced 基线实测分布设定明确参考值（基线参考值写入证据，避免动态 2× 公式把高基线放大成宽松上限）：
        // - 排队 P95 上限固定 50 ms；长尾护栏固定为单次 max ≤300 ms 且 >100ms 尝试占比 ≤0.5%。
        // 上述固定目标上限先于本轮测量确定，不随当前样本结果上调；基线实测参考值另存 baselineReferences。
        // - 忙失败率 ≤0.5% 且 busyPoisonedCount==0（分母=全部 CommitBatchAsync 尝试次数）。
        // - WAL 每批净增长 ≤1.5×paced 最坏轮基线、WAL 峰值 ≤64MiB（checkpoint 后 WAL=0 为硬不变量单列）。
        var paced = perScenarioComputed["paced-jitter-out-of-tx"];
        const double beginP95Limit = 50.0;
        const double beginMaxLimitMs = 300.0;
        const double beginOver100msRateLimit = 0.005;
        const double busyRateLimit = 0.005;
        var walPerBatchLimit = 1.5 * paced.WorstRoundWalBytesPerBatch;
        const long walPeakLimitBytes = 64L * 1024 * 1024;

        var over100ByScenario = new Dictionary<string, double[]>(StringComparer.Ordinal);
        var pooledByScenario = new Dictionary<string, Dictionary<string, double[]>>(StringComparer.Ordinal);
        foreach (var scenarioName in new[] { "tight-unthrottled", "paced-jitter-out-of-tx" })
        {
            pooledByScenario[scenarioName] = new Dictionary<string, double[]>(StringComparer.Ordinal);
            over100ByScenario[scenarioName] = new[] { "w0", "w1" }.Select(wk =>
            {
                var all = scenarioResults.Where(r => r.Scenario == scenarioName).SelectMany(r => r.Writers[wk].BeginMs).ToArray();
                pooledByScenario[scenarioName][wk] = all;
                return (double)all.LongCount(x => x > 100.0) / all.Length;
            }).ToArray();
        }

        var pacedWorstOver100Rate = over100ByScenario["paced-jitter-out-of-tx"].Max();
        var pacedWorstPooledP95 = Math.Max(paced.BeginByWriter["w0"].P95, paced.BeginByWriter["w1"].P95);
        var scenarioEvaluations = new List<object>();
        foreach (var scenarioName in new[] { "tight-unthrottled", "paced-jitter-out-of-tx" })
        {
            var c = perScenarioComputed[scenarioName];
            var rates = over100ByScenario[scenarioName];
            var p95W0 = Percentile(pooledByScenario[scenarioName]["w0"].OrderBy(x => x).ToArray(), 0.95);
            var p95W1 = Percentile(pooledByScenario[scenarioName]["w1"].OrderBy(x => x).ToArray(), 0.95);
            var maxPooledP95 = Math.Max(p95W0, p95W1);
            var maxPooledOver100 = Math.Max(rates[0], rates[1]);
            var maxSingle = c.BeginByWriter.Values.Max(b => b.Max);
            var maxWalPeak = c.Rounds.Max(r => r.WalPeakBytes);
            var p95Met = maxPooledP95 <= beginP95Limit;
            var maxMet = maxSingle <= beginMaxLimitMs;
            var rate100Met = maxPooledOver100 <= beginOver100msRateLimit;

            scenarioEvaluations.Add(new
            {
                scenario = scenarioName,
                isExploratory = true,
                beginImmediateP95 = new { thresholdMs = beginP95Limit, actualW0P95Ms = p95W0, actualW1P95Ms = p95W1, actualWorstWriterPooledP95Ms = maxPooledP95, met = p95Met },
                beginImmediateAntiStarvationTail = new
                {
                    thresholdMaxMs = beginMaxLimitMs, actualMaxMs = maxSingle, maxMet,
                    thresholdOver100msRate = beginOver100msRateLimit, actualWorstOver100msRate = maxPooledOver100,
                    over100msRatesByWriter = new Dictionary<string, double> { ["w0"] = rates[0], ["w1"] = rates[1] }, rate100Met,
                    met = maxMet && rate100Met
                },
                busyFailureRate = new
                {
                    threshold = busyRateLimit, actual = c.PooledBusyRate,
                    numeratorBusyAttempts = c.BusyAttempts, denominatorTotalAttempts = c.TotalAttempts,
                    busyPoisonedCount = c.BusyPoisonedTotal,
                    met = c.PooledBusyRate <= busyRateLimit && c.BusyPoisonedTotal == 0
                },
                walGrowthAndPeak = new
                {
                    bytesPerBatchThreshold = walPerBatchLimit,
                    actualWorstRoundBytesPerBatch = c.WorstRoundWalBytesPerBatch,
                    medianRoundBytesPerBatch = c.MedianRoundWalBytesPerBatch,
                    thresholdWalPeakBytes = walPeakLimitBytes, actualObservedMaxWalPeakBytes = maxWalPeak,
                    postCheckpointWalBytesAllZero = c.Rounds.All(r => r.PostCheckpointWalBytes == 0),
                    met = c.WorstRoundWalBytesPerBatch <= walPerBatchLimit && maxWalPeak <= walPeakLimitBytes && c.Rounds.All(r => r.PostCheckpointWalBytes == 0)
                }
            });
        }

        var idleStats = SampleStats.From(idleBeginMs);
        var evidenceDir = Environment.GetEnvironmentVariable("TINYHARNESS_R2D_EVIDENCE_DIR");
        if (string.IsNullOrWhiteSpace(evidenceDir)) evidenceDir = Path.Combine(Path.GetTempPath(), "tinyharness-r2d-evidence");
        Directory.CreateDirectory(evidenceDir);
        var evidenceFile = Path.Combine(evidenceDir, "r2d-cross-session-contention-exploratory.json");
        var payload = new
        {
            scopeNote = "探索性基线与建议回归门槛（补 R0 §10.2 跨会话并发竞争项的排队 P95/忙失败率/WAL 基线）；不追认 R2-D 冻结门禁达标，不替代或覆盖任何 R0 冻结阈值。",
            environment = new
            {
                synchronous = 2, busyTimeoutMs = 5000, walAutoCheckpointPages = 8192,
                commitsPerWriterPerRound = commitsPerWriter, roundsPerScenario = roundsCount,
                scenarios = new[] { "tight-unthrottled（execDelayMs=0，无事务外工作紧循环）", "paced-jitter-out-of-tx（base=5ms 确定性抖动事务外延迟：jitter = max(1, base/2 + ((seq*mult+offset) % (base+1)))，范围约 2..7ms；w0 mult=37 offset=3，w1 mult=41 offset=19）" },
                topology = "同库 2 个不同 Session 写进程 + 1 读进程，独立 OS 进程，QPC 屏障释放"
            },
            uncontendedBeginImmediateBaseline = new
            {
                scope = "同一已打开空闲库连接上精确 BEGIN IMMEDIATE 语句段（含无竞争固定开销，不含事务内元数据核验；无写入 Rollback 无 fsync）",
                n = idleStats.N, medianMs = idleStats.Median, minMs = idleStats.Min, maxMs = idleStats.Max, p95Ms = idleStats.P95
            },
            scenarios = scenarioSummaries,
            exploratoryThresholdProposal = new
            {
                isExploratory = true,
                derivation = "预先固定的探索性目标上限（不按当前测量结果动态放宽）：P95≤50ms；长尾护栏 max≤300ms 且 >100ms 尝试占比≤0.5%；忙失败率≤0.5% 且毒化0；WAL 每批净增长≤1.5×paced最坏轮基线（动态相对项另列数值）、WAL 峰值≤64MiB。当前基线参考值另列 baselineReferences，判定可能与参考值存在 UNMET，如实报告。",
                baselineReferences = new
                {
                    pacedWorstPooledP95Ms = pacedWorstPooledP95,
                    pacedWorstMaxMs = paced.BeginByWriter.Values.Max(b => b.Max),
                    pacedWorstOver100msRate = pacedWorstOver100Rate
                },
                beginP95LimitMs = beginP95Limit,
                beginMaxLimitMs,
                beginOver100msRateLimit,
                busyFailureRateLimit = busyRateLimit,
                walBytesPerBatchLimit = walPerBatchLimit,
                walPeakLimitBytes,
                evaluationsByScenario = scenarioEvaluations
            },
            rawPerRoundData = scenarioResults.Select(rr => new
            {
                rr.Scenario, rr.Round, rr.ExecDelayMs, rr.ReaderPid,
                writers = rr.Writers.Values.Select(w => new
                {
                    w.WorkerId, w.Pid, w.SuccessCount, w.TotalCommitAttempts, w.BusyFailureAttempts,
                    beginImmediateMs = w.BeginMs,
                    commitSuccessEndQpc = w.SuccessEndQpc,
                    activeTxIntervals = w.ActiveTxIntervals.Select(iv => new { startQpc = iv.S, endQpc = iv.E }).ToArray()
                }).ToArray()
            }).ToArray()
        };
        File.WriteAllText(evidenceFile, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        TestContext.Out.WriteLine("Cross-session contention evidence written: " + evidenceFile);

        foreach (var ss in scenarioSummaries)
        {
            var text = JsonSerializer.Serialize(ss);
            TestContext.Out.WriteLine("SCENARIO_SUMMARY " + text);
        }
        TestContext.Out.WriteLine("EXPLORATORY_EVAL " + JsonSerializer.Serialize(scenarioEvaluations));
        TestContext.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Idle BEGIN IMMEDIATE baseline n={idleStats.N}: median={idleStats.Median:F4}ms, p95={idleStats.P95:F4}ms, max={idleStats.Max:F4}ms"));

        // 硬结构与语义断言（不对探索性阈值数值本身做门槛断言）：
        foreach (var rr in scenarioResults)
        {
            // 区间取 [BEGIN IMMEDIATE 成功返回, 调用 tx.Commit() 前]，是写锁必定持有的严格子区间（不受提交后 OS 抢占延迟影响），跨进程重叠必须为 0。
            Assert.That(rr.ActiveTxOverlapPairs, Is.EqualTo(0), $"写锁必持区间跨进程重叠 {rr.ActiveTxOverlapPairs} 对（最大 {rr.MaxActiveTxOverlapMs}ms）。");
            foreach (var w in rr.Writers.Values)
            {
                Assert.That(w.BeginMs.Length, Is.EqualTo(w.TotalCommitAttempts));
                Assert.That(w.TotalCommitAttempts, Is.EqualTo(w.SuccessCount + w.BusyFailureAttempts));
                Assert.That(w.ParentConflicts, Is.EqualTo(0));
                Assert.That(w.BusyPoisonedCount, Is.EqualTo(0));
            }

            Assert.That(rr.WalPeakBytes, Is.GreaterThanOrEqualTo(rr.WalEndBeforeCloseBytes));
            Assert.That(rr.PostCheckpointWalBytes, Is.EqualTo(0));
        }

        var tight = perScenarioComputed["tight-unthrottled"];
        Assert.That(tight.TotalAttempts, Is.EqualTo(commitsPerWriter * 2 * roundsCount));
        Assert.That(paced.TotalAttempts, Is.EqualTo(commitsPerWriter * 2 * roundsCount));
    }

    private sealed class WriterBeginStats
    {
        public required string Worker;
        public int N { get; init; }
        public double Median { get; init; }
        public double Min { get; init; }
        public double Max { get; init; }
        public double P95 { get; init; }
        public double P99 { get; init; }
        public double Over50msRate { get; init; }
        public long Over50msCount { get; init; }
        public required double[] RoundP95s { get; init; }
    }

    private sealed record ScenarioComputed(
        Dictionary<string, WriterBeginStats> BeginByWriter,
        long TotalAttempts, long BusyAttempts, long CommittedAttempts, double PooledBusyRate, long BusyPoisonedTotal,
        List<object> WalSummaries, double WorstRoundWalBytesPerBatch, double MedianRoundWalBytesPerBatch,
        Dictionary<string, double> WorstRoundP95ByWriter, ScenarioRound[] Rounds);

    private static ScenarioComputed ComputeScenarioStats(ScenarioRound[] rounds, List<double> idleBaseline)
    {
        var byWriter = new Dictionary<string, WriterBeginStats>();
        foreach (var key in new[] { "w0", "w1" })
        {
            var pooled = rounds.SelectMany(r => r.Writers[key].BeginMs).OrderBy(x => x).ToArray();
            var n = pooled.Length;
            var over50 = pooled.LongCount(x => x > 50.0);
            byWriter[key] = new WriterBeginStats
            {
                Worker = key,
                N = n,
                Median = Percentile(pooled, 0.50),
                Min = pooled[0],
                Max = pooled[^1],
                P95 = Percentile(pooled, 0.95),
                P99 = Percentile(pooled, 0.99),
                Over50msRate = (double)over50 / n,
                Over50msCount = over50,
                RoundP95s = rounds.Select(r => Percentile(r.Writers[key].BeginMs.OrderBy(x => x).ToArray(), 0.95)).ToArray()
            };
        }

        var totalAttempts = rounds.Sum(r => r.Writers.Values.Sum(w => w.TotalCommitAttempts));
        var busyAttempts = rounds.Sum(r => r.Writers.Values.Sum(w => w.BusyFailureAttempts));
        var committed = rounds.Sum(r => r.Writers.Values.Sum(w => w.SuccessCount));
        var walSummaries = new List<object>();
        var perBatchList = new List<double>();
        foreach (var rr in rounds)
        {
            var winCommits = rr.Writers["w0"].SuccessCount + rr.Writers["w1"].SuccessCount;
            var net = rr.WalEndBeforeCloseBytes - rr.WalAtGoBytes;
            var perBatch = winCommits > 0 ? (double)net / winCommits : 0;
            perBatchList.Add(perBatch);
            walSummaries.Add(new
            {
                rr.Round, walAtGoReleaseBytes = rr.WalAtGoBytes, walPeakExternalBytes = rr.WalPeakExternalBytes,
                walPeakBytes = rr.WalPeakBytes, walEndBeforeCloseBytes = rr.WalEndBeforeCloseBytes,
                walNetGrowthBytes = net, windowMeasuredCommits = winCommits, walNetGrowthBytesPerBatch = perBatch,
                windowSpanMs = rr.WindowSpanMs, walGrowthMiBPerSec = rr.WindowSpanMs > 0 ? (net / 1048576.0) / (rr.WindowSpanMs / 1000.0) : 0,
                postCheckpointWalBytes = rr.PostCheckpointWalBytes, externalWalSamples = rr.ExternalWalSamples
            });
        }

        return new ScenarioComputed(
            byWriter, totalAttempts, busyAttempts, committed, totalAttempts > 0 ? (double)busyAttempts / totalAttempts : 0,
            rounds.Sum(r => r.Writers.Values.Sum(w => w.BusyPoisonedCount)),
            walSummaries, perBatchList.Max(), SampleStats.From(perBatchList).Median,
            byWriter.ToDictionary(kv => kv.Key, kv => kv.Value.RoundP95s.Max(), StringComparer.Ordinal), rounds);
    }

    private static object BuildWriterBeginSummary(string key, WriterBeginStats s) => new
    {
        writer = key,
        pooled = new { n = s.N, medianMs = s.Median, minMs = s.Min, maxMs = s.Max, p95Ms = s.P95, p99Ms = s.P99, over50msCount = s.Over50msCount, over50msRate = s.Over50msRate },
        perRoundP95Ms = s.RoundP95s
    };

    private static double Percentile(double[] sorted, double p) =>
        sorted[Math.Min(sorted.Length - 1, Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1))];

    private static List<double> MeasureIdleBeginImmediateBaseline(R2DIsolatedRoot ws)
    {
        var idleDb = new SessionContentDatabase(Path.Combine(ws.Root, "idle-begin-baseline"));
        idleDb.CreateNewAsync(CancellationToken.None).GetAwaiter().GetResult();
        var sid = R2DDatasets.NewHex32();
        R2DConcurrencyAndWalTests.SeedContendSessionAsync(idleDb.StoreDirectory, sid, "tb", "rb").GetAwaiter().GetResult();
        var idleBeginMs = new List<double>();
        using var idleConn = idleDb.OpenVerifiedV3ConnectionAsync(CancellationToken.None).GetAwaiter().GetResult();
        for (var i = 0; i < 20; i++)
        {
            using var warmTx = idleDb.BeginVerifiedV3WriteTransaction(idleConn);
            warmTx.Rollback();
        }

        var stage = new SessionContentCommitStageTimings();
        for (var i = 0; i < 200; i++)
        {
            using var tx = idleDb.BeginVerifiedV3WriteTransaction(idleConn, stage);
            idleBeginMs.Add(stage.BeginImmediateSqlTicks * (1000.0 / Stopwatch.Frequency));
            tx.Rollback();
        }
        return idleBeginMs;
    }

    private static async Task<ScenarioRound> RunOneRoundAsync(
        R2DIsolatedRoot ws, string scenarioName, int roundIndex, int iterations, int execDelayMs)
    {
        var tag = $"{scenarioName}-{roundIndex}";
        var storeDir = Path.Combine(ws.Root, "cs-" + tag, "store");
        await new SessionContentDatabase(storeDir).CreateNewAsync(CancellationToken.None);
        var sid1 = R2DDatasets.NewHex32();
        var sid2 = R2DDatasets.NewHex32();
        await R2DConcurrencyAndWalTests.SeedContendSessionAsync(storeDir, sid1, "t1", "r1");
        await R2DConcurrencyAndWalTests.SeedContendSessionAsync(storeDir, sid2, "t2", "r2");

        var signalDir = Path.Combine(ws.Root, "cs-" + tag, "signals");
        Directory.CreateDirectory(signalDir);
        var walPath = Path.Combine(storeDir, "session-store.db-wal");
        long FileLen(string p) => File.Exists(p) ? new FileInfo(p).Length : 0L;

        var children = new List<R2DConcurrencyAndWalTests.ChildHandle>();
        long walPeakExternal = 0;
        var walSamples = 0;
        using var pollerCts = new CancellationTokenSource();
        Task? pollerTask = null;
        try
        {
            children.Add(R2DConcurrencyAndWalTests.Launch(ws, "content-contend-worker", storeDir, "cross-writer", sid1, "t1", "r1", "w0", iterations.ToString(CultureInfo.InvariantCulture), signalDir, execDelayMs.ToString(CultureInfo.InvariantCulture)));
            children.Add(R2DConcurrencyAndWalTests.Launch(ws, "content-contend-worker", storeDir, "cross-writer", sid2, "t2", "r2", "w1", iterations.ToString(CultureInfo.InvariantCulture), signalDir, execDelayMs.ToString(CultureInfo.InvariantCulture)));
            children.Add(R2DConcurrencyAndWalTests.Launch(ws, "content-contend-worker", storeDir, "reader", sid1, "t1", "r1", "r0", (iterations * 2).ToString(CultureInfo.InvariantCulture), signalDir, "0"));

            foreach (var id in new[] { "w0", "w1", "r0" })
                await R2DConcurrencyAndWalTests.WaitForFileAsync(Path.Combine(signalDir, $"ready-{id}.json"), TimeSpan.FromSeconds(45), children.ToArray());

            var walAtGo = FileLen(walPath);
            var targetQpc = Stopwatch.GetTimestamp() + (long)(0.25 * Stopwatch.Frequency);
            R2DConcurrencyAndWalTests.WriteAtomic(Path.Combine(signalDir, "go"), targetQpc.ToString(CultureInfo.InvariantCulture));

            pollerTask = Task.Run(async () =>
            {
                while (!pollerCts.IsCancellationRequested)
                {
                    try
                    {
                        var len = FileLen(walPath);
                        if (len > Interlocked.Read(ref walPeakExternal)) Interlocked.Exchange(ref walPeakExternal, len);
                        Interlocked.Increment(ref walSamples);
                    }
                    catch (IOException) { }

                    try { await Task.Delay(10, pollerCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            });

            foreach (var c in children)
            {
                var (exit, stdout, stderr) = await c.WaitAsync(TimeSpan.FromSeconds(120));
                Assert.That(exit, Is.EqualTo(0), $"Worker failed:\n{stdout}\n{stderr}");
            }

            pollerCts.Cancel();
            try { await pollerTask.ConfigureAwait(false); } catch (OperationCanceledException) { }

            var writers = new Dictionary<string, WorkerRoundData>(StringComparer.Ordinal);
            foreach (var key in new[] { "w0", "w1" })
            {
                var json = R2DConcurrencyAndWalTests.ReadJsonFile(Path.Combine(signalDir, $"result-{key}.json"));
                var begins = json.GetProperty("beginImmediateAttemptMs").EnumerateArray().Select(x => x.GetDouble()).ToArray();
                var intervals = json.GetProperty("commitAttemptIntervals").EnumerateArray().Select(p => (p[0].GetInt64(), p[1].GetInt64())).ToList();
                var successEnds = json.GetProperty("commitSuccessEndQpc").EnumerateArray().Select(x => x.GetInt64()).ToArray();
                var activeTx = json.GetProperty("activeTxIntervals").EnumerateArray().Select(p => (p[0].GetInt64(), p[1].GetInt64())).ToList();
                Assert.That(intervals.Count, Is.EqualTo(begins.Length));
                Assert.That(activeTx.Count, Is.EqualTo(successEnds.Length));
                writers[key] = new WorkerRoundData(
                    key, json.GetProperty("pid").GetInt32(),
                    json.GetProperty("successCount").GetInt64(), json.GetProperty("totalCommitAttempts").GetInt64(),
                    json.GetProperty("busyFailureAttempts").GetInt64(), json.GetProperty("busyPoisonedCount").GetInt64(),
                    json.GetProperty("parentConflicts").GetInt32(), begins, intervals, successEnds, activeTx);
            }

            var readerJson = R2DConcurrencyAndWalTests.ReadJsonFile(Path.Combine(signalDir, "result-r0.json"));
            var w0Json = R2DConcurrencyAndWalTests.ReadJsonFile(Path.Combine(signalDir, "result-w0.json"));
            var w1Json = R2DConcurrencyAndWalTests.ReadJsonFile(Path.Combine(signalDir, "result-w1.json"));
            var pids = new[] { writers["w0"].Pid, writers["w1"].Pid, readerJson.GetProperty("pid").GetInt32() };
            Assert.That(pids.Distinct().Count(), Is.EqualTo(3));
            Assert.That(pids, Does.Not.Contain(Environment.ProcessId));

            // 提交完成顺序交错：按成功提交完成 QPC 排序写者标签序列。
            var completionEvents = writers["w0"].SuccessEndQpc.Select(t => (T: t, W: "w0")).Concat(writers["w1"].SuccessEndQpc.Select(t => (T: t, W: "w1")))
                                      .OrderBy(x => x.T).ToArray();
            var seqTags = completionEvents.Select(x => x.W).ToArray();
            var alternations = 0;
            var maxRun = 1;
            var curRun = 1;
            for (var i = 1; i < seqTags.Length; i++)
            {
                if (seqTags[i] != seqTags[i - 1])
                {
                    alternations++;
                    curRun = 1;
                }
                else
                {
                    curRun++;
                    maxRun = Math.Max(maxRun, curRun);
                }
            }

            var w0Intervals = writers["w0"].CallIntervals;
            var w1Intervals = writers["w1"].CallIntervals;
            // 持有写事务区间（BEGIN IMMEDIATE 成功返回后至 Commit 完成）跨进程重叠对数：
            var activeOverlapPairs = 0L;
            var maxActiveOverlapTicks = 0L;
            foreach (var (as_, ae) in writers["w0"].ActiveTxIntervals)
                foreach (var (bs, be) in writers["w1"].ActiveTxIntervals)
                    if (as_ < be && bs < ae)
                    {
                        activeOverlapPairs++;
                        maxActiveOverlapTicks = Math.Max(maxActiveOverlapTicks, Math.Min(ae, be) - Math.Max(as_, bs));
                    }
            var maxActiveOverlapMs = R2DConcurrencyAndWalTests.QpcToMs(maxActiveOverlapTicks);

            var envelopeFromJson = R2DConcurrencyAndWalTests.QpcToMs(
                Math.Min(w0Json.GetProperty("endQpc").GetInt64(), w1Json.GetProperty("endQpc").GetInt64()) -
                Math.Max(w0Json.GetProperty("startQpc").GetInt64(), w1Json.GetProperty("startQpc").GetInt64()));
            var windowSpanMs = R2DConcurrencyAndWalTests.QpcToMs(
                Math.Max(w0Json.GetProperty("endQpc").GetInt64(), w1Json.GetProperty("endQpc").GetInt64()) -
                Math.Min(w0Json.GetProperty("startQpc").GetInt64(), w1Json.GetProperty("startQpc").GetInt64()));
            var simInCallMs = ComputeSimultaneousMs(w0Intervals, w1Intervals);

            var workerEndWal = Math.Max(w0Json.GetProperty("walEndBeforeCloseBytes").GetInt64(), w1Json.GetProperty("walEndBeforeCloseBytes").GetInt64());
            await R2DConcurrencyAndWalTests.VerifyAllBatchesSlotsAsync(storeDir, sid1, 1 + 2 + iterations);
            await R2DConcurrencyAndWalTests.VerifyAllBatchesSlotsAsync(storeDir, sid2, 1 + 2 + iterations);

            return new ScenarioRound(
                scenarioName, roundIndex, execDelayMs, writers, readerJson.GetProperty("pid").GetInt32(),
                envelopeFromJson, simInCallMs, activeOverlapPairs, maxActiveOverlapMs, alternations, maxRun,
                string.Concat(seqTags.Take(40).Select(s => s == "w0" ? "0" : "1")),
                walAtGo, Interlocked.Read(ref walPeakExternal), Math.Max(Interlocked.Read(ref walPeakExternal), workerEndWal),
                workerEndWal, PostCheckpointWalLength(storeDir), windowSpanMs, Volatile.Read(ref walSamples));
        }
        finally
        {
            pollerCts.Cancel();
            if (pollerTask is not null)
            {
                try { await pollerTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            foreach (var c in children) c.Dispose();
        }
    }

    private static long PostCheckpointWalLength(string storeDir)
    {
        var db = new SessionContentDatabase(storeDir);
        var walPath = db.DatabasePath + "-wal";
        using var conn = db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).GetAwaiter().GetResult();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA synchronous;";
            Assert.That(Convert.ToInt64(pragma.ExecuteScalar()), Is.EqualTo(2));
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var reader = cmd.ExecuteReader();
            reader.Read();
        }
        return File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
    }

    private static double ComputeSimultaneousMs(List<(long S, long E)> a, List<(long S, long E)> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;

        var events = new List<(long T, int Delta, bool IsA)>(a.Count * 2 + b.Count * 2);
        foreach (var (s, e) in a) { events.Add((s, 1, true)); events.Add((e, -1, true)); }
        foreach (var (s, e) in b) { events.Add((s, 1, false)); events.Add((e, -1, false)); }
        events.Sort((x, y) => x.T != y.T ? x.T.CompareTo(y.T) : x.Delta.CompareTo(y.Delta));

        var activeA = 0;
        var activeB = 0;
        long lastT = events[0].T;
        long simTicks = 0;
        foreach (var (t, delta, isA) in events)
        {
            if (t > lastT)
            {
                if (activeA > 0 && activeB > 0) simTicks += t - lastT;
                lastT = t;
            }
            if (isA) activeA += delta; else activeB += delta;
        }

        return R2DConcurrencyAndWalTests.QpcToMs(simTicks);
    }
}
