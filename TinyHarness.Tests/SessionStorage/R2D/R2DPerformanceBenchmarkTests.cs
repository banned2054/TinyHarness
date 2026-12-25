using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2D;

/// <summary>
///     <para>
///         R2-D 显式 opt-in 性能与冻结阈值对照基准（同机 Release、真实 SQLite synchronous=FULL）。
///         证据 JSON 在阈值断言之前写出；任一冻结阈值未达标则测试以断言失败结束，不把测量完成解释为 R2-D 通过。
///     </para>
///     <para>
///         Explicit opt-in R2-D performance and frozen-threshold benchmarks (same machine, Release, synchronous=FULL).
///         Evidence JSON is written before threshold assertions; any unmet frozen threshold fails the benchmark assertion
///         so measurement completion is never misreported as R2-D exit-condition pass.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class R2DPerformanceBenchmarkTests
{
    private sealed record ThresholdCheck(
        string Name, string Dataset, double Threshold, double Actual, string Unit, string Comparison, string Notes)
    {
        public bool Met => Comparison switch
        {
            "<=" => Actual <= Threshold,
            ">=" => Actual >= Threshold,
            _ => throw new InvalidOperationException($"Unknown comparison '{Comparison}'.")
        };
    }

    private static ThresholdCheck LessEqual(string name, string dataset, double threshold, double actual, string unit, string notes = "") =>
        new(name, dataset, threshold, actual, unit, "<=", notes);

    private static string EvidenceDir()
    {
        var dir = Environment.GetEnvironmentVariable("TINYHARNESS_R2D_EVIDENCE_DIR");
        if (string.IsNullOrWhiteSpace(dir)) dir = Path.Combine(Path.GetTempPath(), "tinyharness-r2d-evidence");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void AssertThresholdsOrWriteEvidence(string fileName, List<ThresholdCheck> checks, object evidence)
    {
        var path = Path.Combine(EvidenceDir(), fileName);
        File.WriteAllText(path, JsonSerializer.Serialize(
            new { checks, allThresholdsMet = checks.All(c => c.Met), evidence }, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        TestContext.Out.WriteLine($"Evidence written: {path}");

        foreach (var c in checks)
            TestContext.Out.WriteLine(
                $"[{(c.Met ? "MET" : "UNMET")}] {c.Dataset} | {c.Name}: {c.Actual:F4} {c.Unit} (threshold {c.Comparison} {c.Threshold:F4}) | {c.Notes}");

        var unmet = checks.Where(c => !c.Met)
                          .Select(c => $"{c.Dataset}/{c.Name}: actual={c.Actual:F3} {c.Unit} {c.Comparison} {c.Threshold:F3}")
                          .ToArray();
        if (unmet.Length > 0)
            Assert.Fail($"Frozen R0/§9 thresholds NOT met ({unmet.Length}/{checks.Count}):\n" + string.Join('\n', unmet));
    }

    private sealed class ReadMetrics
    {
        public string Dataset { get; set; } = "";
        public object? JsonlReference { get; set; }
        public object? SqliteCold { get; set; }
        public object? SqliteWarm { get; set; }
        public double ColdFirstQueryMedian { get; set; }
        public double ColdFirstOpMedian { get; set; }
        public double ColdReaderOpMedian { get; set; }
        public double WarmFirstMedian { get; set; }
        public double WarmTailOnlyMedian { get; set; }
        public double WarmReaderMedian { get; set; }
        public double WarmStrictMedian { get; set; }
        public double ColdPeakWsMiBMedian { get; set; }
        public double ColdAllocMiBMedian { get; set; }
        public double ColdReaderPeakWsMiBMedian { get; set; }
        public double ColdReaderAllocMiBMedian { get; set; }
    }

    private static async Task<List<Dictionary<string, string>>> RunSqliteColdAsync(
        R2DIsolatedRoot ws, string storeDir, string sessionId, string operation, int count)
    {
        var list = new List<Dictionary<string, string>>(count);
        for (var i = 0; i < count; i++)
        {
            var r = await R2DProbeRunner.RunColdProbeAsync(ws, storeDir, sessionId, operation);
            var map = r.ParseLastKeyValueLine();
            Assert.That(r.Pid, Is.Not.EqualTo(Environment.ProcessId));
            Assert.That(map.GetInt64("pid"), Is.EqualTo(r.Pid));
            Assert.That(map.GetInt64("synchronous"), Is.EqualTo(2));
            list.Add(map);
        }

        Assert.That(list.Select(m => (Pid: m.GetInt64("pid"), Start: m.GetInt64("startTimeUtcTicks"))).Distinct().Count(),
                    Is.EqualTo(count), "Every cold sample must run in a distinct OS process instance.");
        return list;
    }

    private static async Task<Dictionary<string, string>> RunWarmProbeAsync(
        R2DIsolatedRoot ws, string storeDir, string sessionId, string operation, int repeats = 30)
    {
        var r = await R2DProbeRunner.RunSuccessAsync(
            ws, ["content-read-warm", storeDir, sessionId, operation, repeats.ToString(CultureInfo.InvariantCulture)],
            TimeSpan.FromMinutes(5));
        var map = r.ParseLastKeyValueLine();
        Assert.That(map.GetInt64("synchronous"), Is.EqualTo(2));
        Assert.That(map.GetInt64("repeats"), Is.EqualTo(repeats));
        return map;
    }

    private static async Task<Dictionary<string, string>> RunColdJsonlProbeAsync(
        R2DIsolatedRoot ws, string storeRoot, string sessionId, string operation)
    {
        var r = await R2DProbeRunner.RunColdProbeAsync(ws, storeRoot, sessionId, operation, "cold-read");
        var map = r.ParseLastKeyValueLine();
        Assert.That(map.GetInt64("warningPresent"), Is.EqualTo(0));
        return map;
    }

    private static object StatObj(IEnumerable<double> values)
    {
        var s = SampleStats.From(values);
        return new
        {
            n = s.N,
            median = Math.Round(s.Median, 4),
            min = Math.Round(s.Min, 4),
            max = Math.Round(s.Max, 4),
            p95 = Math.Round(s.P95, 4),
            mean = Math.Round(s.Mean, 4)
        };
    }

    private static object WarmObj(Dictionary<string, string> m) => new
    {
        n = int.Parse(m["repeats"], CultureInfo.InvariantCulture),
        median = double.Parse(m["medianMs"], CultureInfo.InvariantCulture),
        min = double.Parse(m["minMs"], CultureInfo.InvariantCulture),
        max = double.Parse(m["maxMs"], CultureInfo.InvariantCulture),
        p95 = double.Parse(m["p95Ms"], CultureInfo.InvariantCulture)
    };

    private static double StatMedian(List<Dictionary<string, string>> samples, string key) =>
        SampleStats.From(samples.Select(s => s.GetDouble(key))).Median;

    [Test]
    [Explicit("Opt-in R2-D cold >=5 / warm >=30 read benchmark under FULL sync against frozen R0 thresholds.")]
    public async Task R2D_ReadThresholds_ColdAtLeast5Warm30_FullSync()
    {
        using var ws = new R2DIsolatedRoot();
        var metrics = new List<ReadMetrics>();
        var allColdIdentity = new List<(long Pid, long StartTicks)>();

        async Task<ReadMetrics> MeasureDatasetAsync(
            string name, string jsonlStoreRoot, string jsonlSessionId, string sqliteDir, string sqliteSid,
            string? expectedFirstTailId, string expectedLastTailId, long expectedTools, long expectedTimelineMainCount,
            bool expectedJsonlHasCatalog, R2DJsonlBuildResult? jsonlInfo)
        {
            var jColdCat = new List<Dictionary<string, string>>();
            var jColdRead = new List<Dictionary<string, string>>();
            for (var i = 0; i < 5; i++)
            {
                jColdCat.Add(await RunColdJsonlProbeAsync(ws, jsonlStoreRoot, jsonlSessionId,
                    expectedJsonlHasCatalog ? "catalog-tail" : "catalog-only"));
                jColdRead.Add(await RunColdJsonlProbeAsync(ws, jsonlStoreRoot, jsonlSessionId, "reader-full"));
            }

            var jWarmCat = new List<double>();
            var jWarmReader = new List<double>();
            _ = await SessionHistoryCatalog.LoadAsync(jsonlStoreRoot, jsonlSessionId, CancellationToken.None);
            for (var i = 0; i < 30; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                _ = await SessionHistoryCatalog.LoadAsync(jsonlStoreRoot, jsonlSessionId, CancellationToken.None);
                jWarmCat.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                var t1 = Stopwatch.GetTimestamp();
                _ = await SessionStoreReader.ReadAsync(jsonlStoreRoot, jsonlSessionId, CancellationToken.None);
                jWarmReader.Add(Stopwatch.GetElapsedTime(t1).TotalMilliseconds);
            }

            var sColdFirst = await RunSqliteColdAsync(ws, sqliteDir, sqliteSid, "first-screen", 5);
            var sColdTail = await RunSqliteColdAsync(ws, sqliteDir, sqliteSid, "tail-only", 5);
            var sColdReader = await RunSqliteColdAsync(ws, sqliteDir, sqliteSid, "reader-full", 5);
            var sColdStrict = await RunSqliteColdAsync(ws, sqliteDir, sqliteSid, "strict-resume", 5);
            var sColdTimeline = await RunSqliteColdAsync(ws, sqliteDir, sqliteSid, "timeline-all", 5);

            foreach (var c in sColdFirst)
            {
                Assert.That(c.GetInt64("tailCount"), Is.EqualTo(200));
                if (expectedFirstTailId is not null) Assert.That(c["firstId"], Is.EqualTo(expectedFirstTailId));
                Assert.That(c["lastId"], Is.EqualTo(expectedLastTailId));
            }
            foreach (var c in sColdReader) Assert.That(c.GetInt64("toolCount"), Is.EqualTo(expectedTools));
            foreach (var c in sColdStrict)
            {
                Assert.That(c.GetInt64("msgCount"), Is.EqualTo(c.GetInt64("boundary")));
                Assert.That(c.GetInt64("boundary"), Is.GreaterThan(0));
            }
            foreach (var c in sColdTimeline) Assert.That(c.GetInt64("entryCount"), Is.EqualTo(expectedTimelineMainCount));
            Assert.That(sColdFirst.Select(c => c["idsSha256"]).Distinct().Count(), Is.EqualTo(1));
            Assert.That(sColdTimeline.Select(c => c["idsSha256"]).Distinct().Count(), Is.EqualTo(1));
            allColdIdentity.AddRange(sColdFirst.Concat(sColdTail).Concat(sColdReader).Concat(sColdStrict).Concat(sColdTimeline)
                                          .Select(m => (m.GetInt64("pid"), m.GetInt64("startTimeUtcTicks"))));

            var wFirst = await RunWarmProbeAsync(ws, sqliteDir, sqliteSid, "first-screen", 30);
            var wTailOnly = await RunWarmProbeAsync(ws, sqliteDir, sqliteSid, "tail-only", 30);
            var wReader = await RunWarmProbeAsync(ws, sqliteDir, sqliteSid, "reader-full", 30);
            var wStrict = await RunWarmProbeAsync(ws, sqliteDir, sqliteSid, "strict-resume", 30);
            var wTimeline = await RunWarmProbeAsync(ws, sqliteDir, sqliteSid, "timeline-all", 30);

            var res = new ReadMetrics
            {
                Dataset = name,
                ColdFirstQueryMedian = StatMedian(sColdFirst, "queryMs"),
                ColdFirstOpMedian = StatMedian(sColdFirst, "opMs"),
                ColdReaderOpMedian = StatMedian(sColdReader, "opMs"),
                WarmFirstMedian = double.Parse(wFirst["medianMs"], CultureInfo.InvariantCulture),
                WarmTailOnlyMedian = double.Parse(wTailOnly["medianMs"], CultureInfo.InvariantCulture),
                WarmReaderMedian = double.Parse(wReader["medianMs"], CultureInfo.InvariantCulture),
                WarmStrictMedian = double.Parse(wStrict["medianMs"], CultureInfo.InvariantCulture),
                ColdPeakWsMiBMedian = SampleStats.From(sColdFirst.Select(m => m.GetDouble("peakWsBytes") / (1024.0 * 1024.0))).Median,
                ColdAllocMiBMedian = SampleStats.From(sColdFirst.Select(m => m.GetDouble("allocBytes") / (1024.0 * 1024.0))).Median,
                ColdReaderPeakWsMiBMedian = SampleStats.From(sColdReader.Select(m => m.GetDouble("peakWsBytes") / (1024.0 * 1024.0))).Median,
                ColdReaderAllocMiBMedian = SampleStats.From(sColdReader.Select(m => m.GetDouble("allocBytes") / (1024.0 * 1024.0))).Median,
                JsonlReference = new
                {
                    jsonlInfo?.FileBytes,
                    jsonlInfo?.CommitSequence,
                    jsonlInfo?.RunRecords,
                    jsonlInfo?.CumulativeToolEntries,
                    jsonlInfo?.ModelRequestAudits,
                    coldCatalogMs = StatObj(jColdCat.Select(m => m.GetDouble("catalogMs"))),
                    coldTailMs = StatObj(jColdCat.Where(m => m.GetDouble("tailMs") > 0).Select(m => m.GetDouble("tailMs"))),
                    coldReaderMs = StatObj(jColdRead.Select(m => m.GetDouble("readMs"))),
                    warmCatalogMs = StatObj(jWarmCat),
                    warmReaderMs = StatObj(jWarmReader)
                },
                SqliteCold = new
                {
                    firstScreenOpenMs = StatObj(sColdFirst.Select(m => m.GetDouble("openMs"))),
                    firstScreenQueryMs = StatObj(sColdFirst.Select(m => m.GetDouble("queryMs"))),
                    firstScreenOpMs = StatObj(sColdFirst.Select(m => m.GetDouble("opMs"))),
                    tailOnlyQueryMs = StatObj(sColdTail.Select(m => m.GetDouble("queryMs"))),
                    readerFullOpMs = StatObj(sColdReader.Select(m => m.GetDouble("opMs"))),
                    strictResumeOpMs = StatObj(sColdStrict.Select(m => m.GetDouble("opMs"))),
                    timelineAllOpMs = StatObj(sColdTimeline.Select(m => m.GetDouble("opMs"))),
                    firstScreenPeakWsMiB = StatObj(sColdFirst.Select(m => m.GetDouble("peakWsBytes") / (1024.0 * 1024.0))),
                    firstScreenAllocMiB = StatObj(sColdFirst.Select(m => m.GetDouble("allocBytes") / (1024.0 * 1024.0))),
                    readerFullPeakWsMiB = StatObj(sColdReader.Select(m => m.GetDouble("peakWsBytes") / (1024.0 * 1024.0))),
                    readerFullAllocMiB = StatObj(sColdReader.Select(m => m.GetDouble("allocBytes") / (1024.0 * 1024.0)))
                },
                SqliteWarm = new
                {
                    firstScreen = WarmObj(wFirst),
                    tailOnly = WarmObj(wTailOnly),
                    readerFull = WarmObj(wReader),
                    strictResume = WarmObj(wStrict),
                    timelineAll = WarmObj(wTimeline)
                }
            };
            metrics.Add(res);
            return res;
        }

        const string jSidSingle = "10000000000000000000000000000100";
        var jRootSingle = Path.Combine(ws.Root, "j-single1000", "sessions");
        await R2DDatasets.BuildJsonlReadOnlyAsync(jRootSingle, jSidSingle, 1, 1_000);
        var sDirSingle = Path.Combine(ws.Root, "s-single1000");
        var sSidSingle = await R2DDatasets.BuildSqliteReadOnlyAsync(sDirSingle, 1, 1_000);
        await MeasureDatasetAsync("Single(1000)", jRootSingle, jSidSingle, sDirSingle, sSidSingle,
                                  "disp-tool-801", "disp-tool-1000", 1_000, 1_001, false, null);

        const string jSidMulti = "10000000000000000000000000001050";
        var jRootMulti = Path.Combine(ws.Root, "j-multi10x50", "sessions");
        await R2DDatasets.BuildJsonlReadOnlyAsync(jRootMulti, jSidMulti, 10, 50);
        var sDirMulti = Path.Combine(ws.Root, "s-multi10x50");
        var sSidMulti = await R2DDatasets.BuildSqliteReadOnlyAsync(sDirMulti, 10, 50);
        // Multi 非末 9 个 Run 各多 1 行 final，用户 10 行 + final 9 行 + tool 500 行 = 519 行主时间线。
        await MeasureDatasetAsync("Multi(10x50)", jRootMulti, jSidMulti, sDirMulti, sSidMulti,
                                  null, "disp-tool-500", 500, 519, false, null);

        var jRoot874 = Path.Combine(ws.Root, "j-874", "sessions");
        var j874 = await R2DDatasets.BuildJsonlLongRunAsync(jRoot874, "00000000000000000000000000000874", realisticBodies : false);
        Assert.That(j874.Manifest.Group, Has.Count.EqualTo(874));
        var sDir874 = Path.Combine(ws.Root, "s-874");
        await R2DDatasets.BuildSqliteFromManifestAsync(sDir874, j874.Manifest);
        await MeasureDatasetAsync("RealLongRun874", jRoot874, j874.Manifest.SessionId, sDir874, j874.Manifest.SessionId,
                                  j874.Manifest.Group[674].DisplayEntryId, j874.Manifest.Group[^1].DisplayEntryId,
                                  472, 875, true, j874);

        var jRoot59 = Path.Combine(ws.Root, "j-59mib", "sessions");
        var j59 = await R2DDatasets.BuildJsonlLongRunAsync(jRoot59, "5928".PadLeft(32, '0'), realisticBodies : true,
                                                            exactTargetFileBytes : 62_155_466, exactTargetBatches : 3_085);
        var sDir59 = Path.Combine(ws.Root, "s-59mib");
        await R2DDatasets.BuildSqliteFromManifestAsync(sDir59, j59.Manifest);
        await MeasureDatasetAsync("Equivalent59_28MiB", jRoot59, j59.Manifest.SessionId, sDir59, j59.Manifest.SessionId,
                                  j59.Manifest.Group[674].DisplayEntryId, j59.Manifest.Group[^1].DisplayEntryId,
                                  472, 875, true, j59);

        Assert.That(allColdIdentity.Distinct().Count(), Is.EqualTo(allColdIdentity.Count),
                    "All cold samples across datasets must run in distinct OS processes.");

        var m = metrics.ToDictionary(x => x.Dataset, StringComparer.Ordinal);
        var checks = new List<ThresholdCheck>
        {
            LessEqual("first-screen metadata+tail warm median", "Multi(10x50)", 43.0, m["Multi(10x50)"].WarmFirstMedian, "ms", "R0 ≤43 ms"),
            LessEqual("full reader warm median", "Multi(10x50)", 47.0, m["Multi(10x50)"].WarmReaderMedian, "ms", "R0 ≤47 ms (SQLite 含工具 timeline 正文行，更严格)"),
            LessEqual("first-screen index ready warm median", "RealLongRun874", 85.0, m["RealLongRun874"].WarmFirstMedian, "ms", "R0 ≤85 ms"),
            LessEqual("tail window incl ready warm median", "RealLongRun874", 50.0, m["RealLongRun874"].WarmFirstMedian, "ms", "R0 ≤50 ms"),
            LessEqual("full reader warm median", "RealLongRun874", 0.60 * 309.69, m["RealLongRun874"].WarmReaderMedian, "ms", "0.60×309.69=185.814"),
            LessEqual("full reader cold median (incl open)", "RealLongRun874", 0.60 * 1104.33, m["RealLongRun874"].ColdReaderOpMedian, "ms", "0.60×1104.33=662.598"),
            LessEqual("full reader warm median", "Single(1000)", 0.60 * 1080.54, m["Single(1000)"].WarmReaderMedian, "ms", "0.60×1080.54=648.324")
        };
        checks.Add(LessEqual("Single(1000) strict resume warm median (supplement ref)", "Single(1000)", 0.60 * 1080.54, m["Single(1000)"].WarmStrictMedian, "ms", "补充参考：strict-resume 含全部正文 SHA-256 核验"));
        checks.Add(LessEqual("full reader cold median (incl open)", "Single(1000)", 0.60 * 3123.37, m["Single(1000)"].ColdReaderOpMedian, "ms", "0.60×3123.37=1874.022（另附 0.6×2774.73=1664.84 参考）"));
        checks.Add(LessEqual("cold first-screen op (excl process startup) median", "RealLongRun874", 620.0, m["RealLongRun874"].ColdFirstOpMedian, "ms", "R0 ≤620 ms（本处含连接 open 与 ListSessions，更严格）"));
        checks.Add(LessEqual("cold first-screen query-only median", "RealLongRun874", 620.0, m["RealLongRun874"].ColdFirstQueryMedian, "ms", "补充：不含连接 open 的 queryMs 中位"));
        checks.Add(LessEqual("cold first-screen peak WS median", "RealLongRun874", 1.15 * 63.96, m["RealLongRun874"].ColdPeakWsMiBMedian, "MiB", "≤1.15×63.96 MiB"));
        checks.Add(LessEqual("cold first-screen managed alloc median", "RealLongRun874", 0.50 * 162.11, m["RealLongRun874"].ColdAllocMiBMedian, "MiB", "≤0.50×162.11 MiB"));
        checks.Add(LessEqual("Single1000 cold peak WS median", "Single(1000)", 1.15 * 72.29, m["Single(1000)"].ColdPeakWsMiBMedian, "MiB", "R0 列为 catalog-only 对照，本处为含尾窗 first-screen"));
        checks.Add(LessEqual("Single1000 cold alloc median", "Single(1000)", 0.50 * 655.20, m["Single(1000)"].ColdAllocMiBMedian, "MiB", "R0 列为 catalog-only 对照"));

        AssertThresholdsOrWriteEvidence("r2d-read-thresholds.json", checks, new { metrics, pidProcessCount = allColdIdentity.Count });
    }

    [Test]
    [Explicit("Opt-in R2-D natural-close WriteTotal >=5 rounds per cell plus R2-B loop reference and stage breakdown.")]
    public async Task R2D_WriteAndGrowth_AtLeastFiveRounds_FullSync()
    {
        using var ws = new R2DIsolatedRoot();
        var cells = new (string Mode, int Runs, int CallsPerRun)[]
        {
            ("Single", 1, 250), ("Single", 1, 500), ("Single", 1, 1_000), ("Single", 1, 2_000),
            ("Multi", 5, 50), ("Multi", 10, 50), ("Multi", 20, 50), ("Multi", 40, 50)
        };

        var cellResults = new List<object>();
        var cellStats = new Dictionary<string, (SampleStats WriteTotal, SampleStats NaturalLoop, SampleStats R2BLoop, SampleStats P95Commit, SampleStats DriftRatio, SampleStats WriteBytes, long TotalAfterMedian, double WalPeakNaturalMedian)>();

        foreach (var (mode, runs, perRun) in cells)
        {
            var key = $"{mode}({runs}x{perRun})";
            var natMaps = new List<Dictionary<string, string>>();
            var natWalPeaks = new List<double>();
            var r2bMaps = new List<Dictionary<string, string>>();

            for (var r = 0; r < 5; r++)
            {
                var natDir = Path.Combine(ws.Root, $"amp-nat-{mode}-{runs}-{perRun}-r{r}");
                var (natMap, extWalPeak, _) = await RunNaturalWriteWithExternalWalPollingAsync(ws, natDir, runs * perRun, runs);
                Assert.That(natMap.GetInt64("synchronous"), Is.EqualTo(2));
                Assert.That(natMap.GetInt64("reopenedToolCalls"), Is.EqualTo(runs * perRun));
                Assert.That(natMap.GetInt64("prefixValueMismatchCount"), Is.EqualTo(0));
                Assert.That(natMap.GetInt64("walAfterCheckpointBytes"), Is.EqualTo(0));
                natMaps.Add(natMap);
                natWalPeaks.Add(extWalPeak);

                var storeDir = Path.Combine(ws.Root, $"amp-r2b-{mode}-{runs}-{perRun}-r{r}");
                var res = await R2DProbeRunner.RunSuccessAsync(
                    ws, ["content-write-amp", storeDir, (runs * perRun).ToString(CultureInfo.InvariantCulture), runs.ToString(CultureInfo.InvariantCulture)],
                    TimeSpan.FromMinutes(10));
                var r2bMap = res.ParseLastKeyValueLine();
                Assert.That(r2bMap.GetInt64("reopenedToolCalls"), Is.EqualTo(runs * perRun));
                Assert.That(r2bMap.GetInt64("walAfter"), Is.EqualTo(0));
                r2bMaps.Add(r2bMap);
            }

            var writeTotal = SampleStats.From(natMaps.Select(m => m.GetDouble("writeTotalMs")));
            var natLoop = SampleStats.From(natMaps.Select(m => m.GetDouble("loopElapsedMs")));
            var r2bLoop = SampleStats.From(r2bMaps.Select(m => m.GetDouble("elapsedMs")));
            var p95 = SampleStats.From(natMaps.Select(m => m.GetDouble("p95Ms")));
            var drift = SampleStats.From(natMaps.Select(m => m.GetDouble("last10AvgMs") / m.GetDouble("first10AvgMs")));
            var writeBytes = SampleStats.From(natMaps.Select(m => m.GetDouble("processWriteBytesDelta")));
            var totalAfterMed = (long)SampleStats.From(natMaps.Select(m => (double)(m.GetInt64("dbAfterCheckpointBytes") + m.GetInt64("walAfterCheckpointBytes")))).Median;
            var walPeakNatMed = SampleStats.From(natWalPeaks).Median;
            cellStats[key] = (writeTotal, natLoop, r2bLoop, p95, drift, writeBytes, totalAfterMed, walPeakNatMed);

            cellResults.Add(new
            {
                mode, runs, callsPerRun = perRun, totalCalls = runs * perRun,
                rounds = natMaps.Count,
                writeTotalScope = "单一连续 Stopwatch：store 构造 + CreateSessionAsync + R2-B 同构 loop + 自然 DisposeAsync（含最后连接自然 checkpoint）；内部无 checkpoint/文件大小/PRAGMA 诊断，无手动双 Dispose",
                writeTotalMs = new { median = writeTotal.Median, min = writeTotal.Min, max = writeTotal.Max },
                naturalLoopElapsedMs = new { median = natLoop.Median, min = natLoop.Min, max = natLoop.Max },
                naturalDisposeMsMedian = natMaps.Select(m => m.GetDouble("naturalDisposeMs")).OrderBy(x => x).ElementAt(2),
                naturalLoopOverWriteTotalRatioMedian = natMaps.Select(m => m.GetDouble("loopElapsedMs") / m.GetDouble("writeTotalMs")).OrderBy(x => x).ElementAt(2),
                r2bWriteAmpLoopElapsedMs = new { median = r2bLoop.Median, min = r2bLoop.Min, max = r2bLoop.Max },
                r2bWriteAmpWalBeforeBytesMedian = SampleStats.From(r2bMaps.Select(m => m.GetDouble("walBefore"))).Median,
                externalWalPeakBytesMedian = walPeakNatMed,
                naturalCloseWalAfterBytesMedian = SampleStats.From(natMaps.Select(m => (double)m.GetInt64("walAfterNaturalCloseBytes"))).Median,
                commitP95Ms = new { median = p95.Median, min = p95.Min, max = p95.Max },
                commitP50MedianMs = SampleStats.From(natMaps.Select(m => m.GetDouble("p50Ms"))).Median,
                driftRatioLast10OverFirst10 = new { median = drift.Median, min = drift.Min, max = drift.Max },
                processWriteBytesMedian = writeBytes.Median,
                dbAfterCheckpointBytesMedian = SampleStats.From(natMaps.Select(m => (double)m.GetInt64("dbAfterCheckpointBytes"))).Median,
                totalAfterBytesMedian = totalAfterMed,
                perRoundWriteTotalMs = natMaps.Select(m => m.GetDouble("writeTotalMs")).ToArray(),
                perRoundLoopElapsedMs = natMaps.Select(m => m.GetDouble("loopElapsedMs")).ToArray(),
                perRoundP95Ms = natMaps.Select(m => m.GetDouble("p95Ms")).ToArray()
            });
        }

        var sideEffect = new List<object>();
        foreach (var (calls, runs) in new[] { (250, 5), (1_000, 1) })
        {
            var rounds = new List<Dictionary<string, string>>();
            for (var r = 0; r < 5; r++)
            {
                var storeDir = Path.Combine(ws.Root, $"se-{runs}-{calls}-{r}");
                var res = await R2DProbeRunner.RunSuccessAsync(
                    ws, ["content-side-effect-amp", storeDir, calls.ToString(CultureInfo.InvariantCulture), runs.ToString(CultureInfo.InvariantCulture)],
                    TimeSpan.FromMinutes(10));
                var map = res.ParseLastKeyValueLine();
                Assert.That(map.GetInt64("dispatched"), Is.EqualTo(calls));
                rounds.Add(map);
            }

            sideEffect.Add(new
            {
                mode = runs == 1 ? "SideEffect Single" : "SideEffect Multi",
                runs,
                calls,
                rounds = rounds.Count,
                elapsedMs = StatObj(rounds.Select(m => m.GetDouble("elapsedMs"))),
                perCallP50Ms = StatObj(rounds.Select(m => m.GetDouble("p50Ms"))),
                perCallP95Ms = StatObj(rounds.Select(m => m.GetDouble("p95Ms"))),
                processWriteBytesMedian = rounds.Select(m => m.GetDouble("processWriteBytesDelta")).OrderBy(x => x).ElementAt(2),
                dbAfterBytesMedian = rounds.Select(m => m.GetDouble("dbAfter")).OrderBy(x => x).ElementAt(2),
                walAfterMaxBytes = rounds.Max(m => m.GetDouble("walAfter"))
            });
        }

        var stages = new List<object>();
        foreach (var (label, calls, runs) in new[] { ("Single(1x1000)", 1_000, 1), ("Multi(5x50)", 250, 5) })
        {
            var profs = new List<JsonElement>();
            for (var r = 0; r < 5; r++)
            {
                var dir = Path.Combine(ws.Root, $"prof-{calls}-{runs}-{r}");
                var res = await R2DProbeRunner.RunSuccessAsync(
                    ws, ["content-profile", dir, calls.ToString(CultureInfo.InvariantCulture), runs.ToString(CultureInfo.InvariantCulture)],
                    TimeSpan.FromMinutes(5));
                profs.Add(res.ParseLastJsonLine());
            }

            double StageMean(string stage) =>
                profs.Select(p => p.GetProperty("stagesMs").GetProperty(stage).GetProperty("mean").GetDouble()).Average();
            Assert.That(profs.All(p => p.GetProperty("synchronous").GetInt64() == 2), Is.True);
            stages.Add(new
            {
                dataset = label,
                rounds = 5,
                loopElapsedMsMedian = SampleStats.From(profs.Select(p => p.GetProperty("elapsedMs").GetDouble())).Median,
                p95MsMedian = SampleStats.From(profs.Select(p => p.GetProperty("p95Ms").GetDouble())).Median,
                schemaCreateMsMedian = SampleStats.From(profs.Select(p => p.GetProperty("schemaCreateMs").GetDouble())).Median,
                walAutoCheckpoint = profs[0].GetProperty("walAutoCheckpoint").GetInt64(),
                synchronous = profs[0].GetProperty("synchronous").GetInt64(),
                stageMeanMs = new
                {
                    prepare = StageMean("prepare"),
                    gateWait = StageMean("gateWait"),
                    openAndBegin = StageMean("openAndBegin"),
                    beginImmediateSql = StageMean("beginImmediateSql"),
                    beginTxMetaVerify = StageMean("beginTxMetaVerify"),
                    replayPrecheck = StageMean("replayPrecheck"),
                    sessionAndParent = StageMean("sessionAndParent"),
                    bodyOverheadAndSlotVerify = StageMean("bodyOverheadAndSlotVerify"),
                    writeFacts = StageMean("writeFacts"),
                    txCommit = StageMean("txCommit"),
                    nonCommitCpuAndBegin = profs.Average(p => p.GetProperty("stagesMs").GetProperty("stageSumTotal").GetProperty("mean").GetDouble() -
                                                              p.GetProperty("stagesMs").GetProperty("txCommit").GetProperty("mean").GetDouble())
                }
            });
        }

        var checks = new List<ThresholdCheck>
        {
            LessEqual("short write R0 natural WriteTotal median", "Multi(5x50)", 575.0, cellStats["Multi(5x50)"].WriteTotal.Median, "ms",
                      $"单一连续外层计时（含自然关闭）5轮中位 ≤575 ms；自然 loop 中位 {cellStats["Multi(5x50)"].NaturalLoop.Median:F2} ms，content-write-amp loop 中位 {cellStats["Multi(5x50)"].R2BLoop.Median:F2} ms 作 R2-B 对照"),
            LessEqual("Single(1x1000) R0 natural WriteTotal median", "Single(1x1000)", 0.85 * 2_478.03, cellStats["Single(1x1000)"].WriteTotal.Median, "ms",
                      $"单一连续外层计时（含自然关闭）5轮中位 ≤0.85×2478.03=2106.33 ms；自然 loop 中位 {cellStats["Single(1x1000)"].NaturalLoop.Median:F2} ms，content-write-amp loop 中位 {cellStats["Single(1x1000)"].R2BLoop.Median:F2} ms"),
            LessEqual("Single(1x1000) last10/first10 drift median", "Single(1x1000)", 1.25, cellStats["Single(1x1000)"].DriftRatio.Median, "ratio", "R0 ≤1.25×"),
            LessEqual("Single(1x2000) last10/first10 drift median", "Single(1x2000)", 1.25, cellStats["Single(1x2000)"].DriftRatio.Median, "ratio", "R0 ≤1.25×"),
            LessEqual("max of 5-round median commit P95 across all growth cells", "AllGrowth", 4.0, cellStats.Values.Max(v => v.P95Commit.Median), "ms",
                      "各规模 5 轮 P95 的中位数最大值 ≤4.0 ms"),
            LessEqual("processWriteBytes growth ratio 1000->2000", "Single(1x2000)", 2.5,
                      cellStats["Single(1x2000)"].WriteBytes.Median / cellStats["Single(1x1000)"].WriteBytes.Median, "ratio",
                      "O(N) 线性写放大补充约束（N 翻倍进程写入倍率 ≤2.5）"),
            LessEqual("post-checkpoint main DB+WAL size", "Single(1000)", 35.0 * 1024 * 1024, cellStats["Single(1x1000)"].TotalAfterMedian, "bytes",
                      "R0 ≤35 MiB（WAL 截断后 0；主库含全部内部 B-tree 索引，不重复相加）"),
            LessEqual("post-checkpoint main DB+WAL size", "Multi(40x50)", 23.0 * 1024 * 1024, cellStats["Multi(40x50)"].TotalAfterMedian, "bytes",
                      "R0 ≤23 MiB")
        };

        AssertThresholdsOrWriteEvidence("r2d-write-thresholds.json", checks,
            new { cells = cellResults, sideEffect, stageBreakdown = stages });
    }

    private static async Task<(Dictionary<string, string> Map, long ExternalWalPeakBytes, int WalSampleCount)> RunNaturalWriteWithExternalWalPollingAsync(
        R2DIsolatedRoot ws, string storeDir, int totalCalls, int runs)
    {
        using var process = R2DProbeRunner.Start(ws,
            ["content-natural-write-total", storeDir, totalCalls.ToString(CultureInfo.InvariantCulture), runs.ToString(CultureInfo.InvariantCulture)],
            out _);
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var walPath = Path.Combine(storeDir, "session-store.db-wal");
        long peakWal = 0;
        var samples = 0;

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            while (!process.HasExited && !cts.IsCancellationRequested)
            {
                try
                {
                    var len = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
                    if (len > peakWal) peakWal = len;
                    samples++;
                }
                catch (IOException)
                {
                    // WAL 在 checkpoint/关闭瞬间被替换或删除：跳过该采样，不当作失败。
                }

                await Task.Delay(10, cts.Token).ConfigureAwait(false);
            }

            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await IndexProbeProcess.StopIfRunningAsync(process).ConfigureAwait(false);
            throw new TimeoutException("Natural write-total probe timed out.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        Assert.That(process.ExitCode, Is.EqualTo(0), $"content-natural-write-total failed:\n{stdout}\n{stderr}");
        return (R2DStats.ParseKeyValues(stdout.Trim()), peakWal, samples);
    }

    [Test]
    [Explicit("Opt-in R2-D full reconciliation, small-budget bidirectional reachability and space accounting for 874 and exact 59.28 MiB samples.")]
    public async Task R2D_874And59MiB_ReconcileReachabilityAndSpace()
    {
        using var ws = new R2DIsolatedRoot();
        var reports = new List<object>();
        var checks = new List<ThresholdCheck>();

        async Task RunSampleAsync(string label, bool realistic, long? exactBytes, int exactBatches)
        {
            var jRoot = Path.Combine(ws.Root, $"j-{label}", "sessions");
            var j = await R2DDatasets.BuildJsonlLongRunAsync(jRoot, realistic ? "5928".PadLeft(32, '0') : "00000000000000000000000000000874",
                                                              realistic, exactBytes, exactBatches);
            Assert.That(j.Manifest.Group, Has.Count.EqualTo(874));

            // A. 旧 JSONL 严格扫描 + Catalog 分页 + Reader 三方对账。
            var scan = await SessionLogScanner.ScanAsync(
                j.LogPath, j.Manifest.SessionId, null, null, allowIncompleteTail : false,
                (_, _) => ValueTask.CompletedTask, CancellationToken.None);
            Assert.That(scan.Warning, Is.Null);
            Assert.That(scan.LastSequence, Is.EqualTo(j.CommitSequence));
            if (exactBatches > 0) Assert.That(j.CommitSequence, Is.EqualTo(exactBatches));

            var catalog = await SessionHistoryCatalog.LoadAsync(j.StoreRoot, j.Manifest.SessionId, CancellationToken.None);
            Assert.That(catalog, Is.Not.Null);
            Assert.That(catalog!.EntryCount, Is.EqualTo(874));
            Assert.That(catalog.Warning, Is.Null);

            var jsonlItems = new List<SessionHistoryItem>();
            SessionHistoryCursor? cursor = null;
            while (true)
            {
                var page = await catalog.ReadPageAsync(200, cursor, CancellationToken.None);
                jsonlItems.AddRange(page.Items);
                if (page.NextCursor is null) break;
                cursor = page.NextCursor;
            }
            Assert.That(jsonlItems.Select(i => i.Id).ToArray(), Is.EqualTo(j.Manifest.Group.Select(g => g.JsonlHistoryId).ToArray()));

            var restored = await SessionStoreReader.ReadAsync(j.StoreRoot, j.Manifest.SessionId, CancellationToken.None);
            Assert.That(restored, Is.Not.Null);
            var restoredRun = restored!.Turns.Single().Runs.Single();
            Assert.That(restoredRun.ToolCalls, Has.Count.EqualTo(472));
            Assert.That(restoredRun.ToolCalls!.Count(c => c.State == "ConfirmedResult"), Is.EqualTo(469));
            Assert.That(restoredRun.ToolCalls!.Count(c => c.State == "KnownNotStarted" && c.ToolName == "run_shell"), Is.EqualTo(3));

            // B. SQLite 增量等价库（59 MiB 样本附带 2 个真实外部附件）。
            var sDir = Path.Combine(ws.Root, $"s-{label}");
            var buildStats = await R2DDatasets.BuildSqliteFromManifestAsync(sDir, j.Manifest);
            if (realistic)
            {
                var attDb = new SessionContentDatabase(sDir);
                var attStore = new SessionContentAttachmentStore(attDb);
                var imgSid = R2DDatasets.NewHex32();
                await using (var imgSessionStore = new SessionContentIncrementalStore(attDb))
                    await imgSessionStore.CreateSessionAsync(
                        imgSid, "img-ws", "baseline-model", 1_700_000_000_000, CancellationToken.None);
                for (var k = 0; k < 2; k++)
                {
                    var bytes = new byte[32 * 1024];
                    new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }.CopyTo(bytes, 0);
                    await attStore.PublishImageUserMessageAsync(
                        new SessionImageMessagePublishRequest(
                            imgSid, $"{k + 1:D32}", $"{k + 100:D32}", "image/png", bytes, 1,
                            $"att-commit-{k}", $"at-turn-{k}", k, "image input", $"at-msg-{k}", k, $"ev-att-{k}", 1_700_000_000_500 + k),
                        CancellationToken.None);
                }
            }

            var space = await MeasureAndCheckpointAsync(sDir);
            var db = new SessionContentDatabase(sDir);
            await R2DDbAssertions.AssertHealthyFullAsync(sDir);

            await using var store = new SessionContentIncrementalStore(new SessionContentDatabase(sDir));
            var snap = await store.ReadSessionSnapshotAsync(j.Manifest.SessionId, CancellationToken.None);
            Assert.That(snap.ToolCalls.Count, Is.EqualTo(472));
            Assert.That(snap.RequiresInspection, Is.False);
            Assert.That(snap.ActiveRunId, Is.EqualTo(j.Manifest.RunId));

            // 小页预算（37 项/页）RunInternal 正向游标遍历，强制 24 页多次跨页。
            await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            var scope = SessionContentWindowScope.ForRun(j.Manifest.RunId);
            var forward = new List<SessionContentTimelineEntry>();
            var tailRun = SessionContentQueryStore.SelectTail(conn, null, j.Manifest.SessionId, scope, 37, 8 * 1024 * 1024);
            var pages = new List<List<SessionContentTimelineEntry>>();
            var curPage = tailRun;
            pages.Add(curPage.Items.ToList());
            while (curPage.HasEarlier)
            {
                curPage = SessionContentQueryStore.ReadEarlier(conn, null, curPage.EarlierCursor!, 37, 8 * 1024 * 1024);
                pages.Add(curPage.Items.ToList());
            }
            pages.Reverse();
            foreach (var pg in pages) forward.AddRange(pg);

            Assert.That(forward.Count, Is.EqualTo(874));
            Assert.That(forward.Select(e => e.DisplayEntryId).ToArray(),
                        Is.EqualTo(j.Manifest.Group.Select(g => g.DisplayEntryId).ToArray()));
            for (var i = 0; i < forward.Count; i++)
            {
                var expected = j.Manifest.Group[i];
                Assert.That(forward[i].Kind, Is.EqualTo(expected.Kind));
                if (expected.Kind == "process" || expected.UiText is not null)
                    Assert.That(forward[i].BodyText, Is.EqualTo(expected.UiText), $"Body mismatch at pos {expected.Position}");
            }

            // 从第 1 项锚点经 ReadAroundKey + ReadLater 反向向后遍历，验证与小预算正向集合完全一致。
            var aroundFirst = SessionContentQueryStore.ReadAroundKey(
                conn, null, j.Manifest.SessionId, scope, forward[0].DisplayEntryId, 0, 5, 8 * 1024 * 1024);
            var backwardCollected = new List<string>();
            foreach (var item in aroundFirst.Items) backwardCollected.Add(item.DisplayEntryId);
            var curLater = aroundFirst;
            while (curLater.HasLater)
            {
                curLater = SessionContentQueryStore.ReadLater(conn, null, curLater.LaterCursor!, 37, 8 * 1024 * 1024);
                foreach (var item in curLater.Items) backwardCollected.Add(item.DisplayEntryId);
            }
            Assert.That(backwardCollected, Is.EqualTo(forward.Select(e => e.DisplayEntryId).ToArray()));

            // 关键位置与 46 个编辑/写入位置断言。
            foreach (var pos in new[] { 1, 400, 401, 486, 874 })
            {
                Assert.That(forward[pos - 1].DisplayEntryId, Is.EqualTo(j.Manifest.Group[pos - 1].DisplayEntryId));
                var around = SessionContentQueryStore.ReadAroundKey(
                    conn, null, j.Manifest.SessionId, scope, j.Manifest.Group[pos - 1].DisplayEntryId, 3, 3, 8 * 1024 * 1024);
                Assert.That(around.Items.Any(e => e.DisplayEntryId == j.Manifest.Group[pos - 1].DisplayEntryId), Is.True);
            }
            var editWritePositions = j.Manifest.Group.Where(g => g.IsEditOrWrite).Select(g => g.Position).ToArray();
            Assert.That(editWritePositions, Has.Length.EqualTo(46));
            Assert.That(editWritePositions.Distinct().Count(), Is.EqualTo(46));
            Assert.That(editWritePositions.All(p => p > 400 && p is >= 401 and <= 446), Is.True);
            Assert.That(j.Manifest.Group.Count(g => g.ToolName == "apply_patch"), Is.EqualTo(38));
            Assert.That(j.Manifest.Group.Count(g => g.ToolName == "write_file"), Is.EqualTo(8));

            var nsTools = snap.ToolCalls.Where(t => t.Outcome == SessionContentToolOutcome.KnownNotStarted).ToArray();
            Assert.That(nsTools, Has.Length.EqualTo(3));
            foreach (var t in nsTools)
            {
                Assert.That(t.ToolName, Is.EqualTo("run_shell"));
                Assert.That(t.UiResultContentId, Is.Null, "Not-started tool must keep UI result NULL.");
                Assert.That(t.ProtocolResultContentId, Is.Not.Null, "Not-started tool must retain protocol explanation blob.");
            }

            var resume = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, j.Manifest.SessionId);
            Assert.That(resume.EffectiveMessages.Count, Is.EqualTo(resume.CompleteProtocolBoundary));
            Assert.That(resume.UnsettledUnknownInvocationIds, Is.Empty);

            var copy = SessionContentQueryStore.ReadTurnCopy(conn, null, j.Manifest.SessionId, j.Manifest.TurnId, j.Manifest.RunId,
                                                             tailRun.SnapshotUpperCommitPosition, null);
            Assert.That(string.IsNullOrWhiteSpace(copy), Is.False);

            var jsonlMiB = j.FileBytes / (1024.0 * 1024.0);
            var sqlitePostCheckpointMiB = space.BusinessTotalBytes / (1024.0 * 1024.0);
            TestContext.Out.WriteLine(
                $"{label}: JSONL bytes={j.FileBytes} ({jsonlMiB:F2} MiB, batches={j.CommitSequence}, runRecords={j.RunRecords}, cumToolEntries={j.CumulativeToolEntries}, modelReqAudits={j.ModelRequestAudits}); " +
                $"SQLite mainDb={space.MainDbBytes} WAL_beforeCkpt={buildStats.WalBeforeCheckpointBytes} peakWAL_sampled={buildStats.WalPeakSampledBytes} WAL_after={space.WalBytes} " +
                $"SHM_after={space.ShmBytes} attachments={space.AttachmentBytes} listIndexDb={space.ListIndexDbBytes} businessTotalPostCkpt={space.BusinessTotalBytes} ({sqlitePostCheckpointMiB:F2} MiB), ckptMs={buildStats.CheckpointMs:F2}");

            reports.Add(new
            {
                label,
                jsonl = new
                {
                    j.FileBytes,
                    jsonlMiB,
                    j.CommitSequence,
                    j.RunRecords,
                    j.CumulativeToolEntries,
                    j.ModelRequestAudits,
                    catalogEntries = catalog.EntryCount
                },
                sqlite = new
                {
                    space.MainDbBytes,
                    space.WalBytes,
                    space.ShmBytes,
                    space.AttachmentBytes,
                    space.ListIndexDbBytes,
                    space.BusinessTotalBytes,
                    sqlitePostCheckpointMiB,
                    pageCount = SpacePageCount(sDir),
                    pageSize = SpacePageSize(sDir),
                    walPeakSampledBytes = buildStats.WalPeakSampledBytes,
                    walBeforeCheckpointBytes = buildStats.WalBeforeCheckpointBytes,
                    checkpointMs = buildStats.CheckpointMs,
                    mainDbIncludesAllInternalIndexesOnce = true
                }
            });

            if (label == "RealLongRun874")
            {
                checks.Add(LessEqual("post-checkpoint business total disk bytes", label, 12.0 * 1024 * 1024,
                                     space.BusinessTotalBytes, "bytes", "R0 874 ≤12 MiB（主库含索引不重复加 + 附件 + WAL=0 + SHM）"));
            }
            else
            {
                checks.Add(LessEqual("post-checkpoint business total disk bytes (reference to 874 threshold)", label, 12.0 * 1024 * 1024,
                                     space.BusinessTotalBytes, "bytes", "同阈值参考对照：59.28 MiB 样本唯一正文更大，未放宽阈值，如实判定"));
            }
        }

        await RunSampleAsync("RealLongRun874", realistic : false, null, 0);
        await RunSampleAsync("Equivalent59_28MiB", realistic : true, 62_155_466, 3_085);

        AssertThresholdsOrWriteEvidence("r2d-reconcile-space-thresholds.json", checks, new { samples = reports });
    }

    private static long SpacePageCount(string sDir)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(SessionSqlite.ConnectionString(SessionStoreDatabase.PathFor(sDir), Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA page_count;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static long SpacePageSize(string sDir)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(SessionSqlite.ConnectionString(SessionStoreDatabase.PathFor(sDir), Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA page_size;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static async Task<StoreSpaceUsage> MeasureAndCheckpointAsync(string storeDir)
    {
        var db = new SessionContentDatabase(storeDir);
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) { }
        }

        var s = StoreSpaceUsage.Measure(storeDir);
        Assert.That(s.WalBytes, Is.EqualTo(0));
        var mainBytes = s.MainDbBytes;
        Assert.That(mainBytes % SpacePageSize(storeDir), Is.EqualTo(0), "Main DB must be whole pages (indexes inside main file).");
        Assert.That(mainBytes, Is.EqualTo(SpacePageCount(storeDir) * SpacePageSize(storeDir)));
        return s;
    }
}
