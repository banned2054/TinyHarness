using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests;

/// <summary>
///     <para>R0 会话存储重构基线：可复用合成历史生成、三方独立对账与显式 opt-in 写放大基准。</para>
///     <para>R0 session storage refactor baseline: reusable synthetic history, three-way reconciliation, and opt-in write-amplification benchmarks.</para>
/// </summary>
public sealed class SessionStorageBaselineBenchmarkTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

    private static readonly SessionModelIdentity Model =
        new("baseline-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);

    private static ToolCallRecord CreateReadOnlyCallRecord(int index) => new()
    {
        CallId       = $"call-{index}",
        InvocationId = $"inv-{index}",
        ToolName     = "read_file",
        Capability   = "filesystem.read",
        SideEffects  = false,
        Summary      = new string('x', 64),
        State        = ToolCallExecutionState.ConfirmedResult
    };

    private static string ResolveCapability(string toolName) => toolName switch
    {
        "read_file"   => "filesystem.read",
        "search_text" => "filesystem.search",
        "apply_patch" => "filesystem.write",
        "write_file"  => "filesystem.write",
        "run_shell"   => "process.execute",
        _ => throw new InvalidOperationException($"Unknown benchmark tool name '{toolName}'.")
    };

    [Test]
    public async Task SmallScaleLongRun_WritesRealHistory_AndReconcilesIndependently()
    {
        using var dir = new TestTempDir();
        var storeRoot = Path.Combine(dir.Root, "sessions");
        var sessionId = "00000000000000000000000000000024";

        var manifest = await GenerateLongRunAsync(
            storeRoot,
            sessionId,
            processCount: 10,
            totalCalls: 14,
            notStartedCount: 1,
            editCount: 2,
            writeCount: 1,
            editWriteStartDisplayPos: 12);

        var actual = await InspectAndReconcileAsync(storeRoot, sessionId, manifest);

        Assert.That(actual.ProcessHistoryCount, Is.EqualTo(manifest.ExpectedProcessCount));
        Assert.That(actual.ToolHistoryCount, Is.EqualTo(manifest.ExpectedToolCount));
        Assert.That(actual.TotalProcessGroupRecords, Is.EqualTo(manifest.ExpectedTotalGroupRecords));
        Assert.That(actual.RestoredDistinctInvocations, Is.EqualTo(manifest.ExpectedToolCount));
        Assert.That(actual.RestoredConfirmedCount, Is.EqualTo(manifest.ExpectedExecutedCount));
        Assert.That(actual.RestoredNotStartedCount, Is.EqualTo(manifest.ExpectedNotStartedCount));
        Assert.That(actual.RestoredUnknownCount, Is.EqualTo(0));
        Assert.That(actual.ApplyPatchCount, Is.EqualTo(manifest.ExpectedEditCount));
        Assert.That(actual.WriteFileCount, Is.EqualTo(manifest.ExpectedWriteCount));
        Assert.That(actual.EditAndWriteDisplayPositions.All(pos => pos >= 12), Is.True);
        Assert.That(actual.CatalogReadableCount, Is.EqualTo(manifest.ExpectedTotalGroupRecords));
    }

    [Test]
    [Explicit("Opt-in R0 large dataset test: generates 874 persisted process records (402 process + 472 tool).")]
    public async Task RealLongRunEquivalent_874ProcessRecords_ReconcilesAllHistoryAndPositions()
    {
        using var dir = new TestTempDir();
        var storeRoot = Path.Combine(dir.Root, "sessions");
        var sessionId = "00000000000000000000000000000874";

        var genStarted = Stopwatch.GetTimestamp();
        var manifest = await GenerateLongRunAsync(
            storeRoot,
            sessionId,
            processCount: 402,
            totalCalls: 472,
            notStartedCount: 3,
            editCount: 38,
            writeCount: 8,
            editWriteStartDisplayPos: 401);
        var genMs = Stopwatch.GetElapsedTime(genStarted).TotalMilliseconds;

        var actual = await InspectAndReconcileAsync(storeRoot, sessionId, manifest);

        TestContext.Out.WriteLine(
            $"RealLongRun874: genMs={genMs:F1}, jsonlBytes={actual.JsonlBytes}, runRecords={actual.RunRecords}, " +
            $"cumulativeToolEntries={actual.CumulativeToolEntries}, restoredInvocations={actual.RestoredDistinctInvocations}, " +
            $"process={actual.ProcessHistoryCount}, tool={actual.ToolHistoryCount}, totalGroup={actual.TotalProcessGroupRecords}, " +
            $"confirmed={actual.RestoredConfirmedCount}, notStarted={actual.RestoredNotStartedCount}, unknown={actual.RestoredUnknownCount}, " +
            $"executedReadOnly={actual.RestoredExecutedReadOnlyCount}, executedSideEffect={actual.RestoredExecutedSideEffectCount}, " +
            $"notStartedShell={actual.RestoredNotStartedShellCount}, " +
            $"applyPatch={actual.ApplyPatchCount}, writeFile={actual.WriteFileCount}, " +
            $"minEditWritePos={(actual.EditAndWriteDisplayPositions.Count > 0 ? actual.EditAndWriteDisplayPositions.Min() : 0)}, " +
            $"maxEditWritePos={(actual.EditAndWriteDisplayPositions.Count > 0 ? actual.EditAndWriteDisplayPositions.Max() : 0)}, " +
            $"catalogReadable={actual.CatalogReadableCount}, catalogMs={actual.CatalogMs:F1}, readMs={actual.ReadMs:F1}");

        Assert.That(actual.ProcessHistoryCount, Is.EqualTo(manifest.ExpectedProcessCount));
        Assert.That(actual.ToolHistoryCount, Is.EqualTo(manifest.ExpectedToolCount));
        Assert.That(actual.TotalProcessGroupRecords, Is.EqualTo(874));
        Assert.That(actual.RestoredDistinctInvocations, Is.EqualTo(472));
        Assert.That(actual.RestoredConfirmedCount, Is.EqualTo(469));
        Assert.That(actual.RestoredNotStartedCount, Is.EqualTo(3));
        Assert.That(actual.RestoredUnknownCount, Is.EqualTo(0));
        Assert.That(actual.RestoredExecutedReadOnlyCount, Is.EqualTo(423));
        Assert.That(actual.RestoredExecutedSideEffectCount, Is.EqualTo(46));
        Assert.That(actual.RestoredNotStartedShellCount, Is.EqualTo(3));
        Assert.That(actual.ApplyPatchCount, Is.EqualTo(38));
        Assert.That(actual.WriteFileCount, Is.EqualTo(8));
        Assert.That(actual.EditAndWriteDisplayPositions.Count, Is.EqualTo(46));
        Assert.That(actual.EditAndWriteDisplayPositions.All(pos => pos > 400), Is.True,
                    "All 46 edit/write records must appear strictly after display position 400.");
        Assert.That(actual.CatalogReadableCount, Is.EqualTo(874));
    }

    [Test]
    [Explicit("Opt-in R0 write-amplification benchmark: writes ~190 MiB across temp directories.")]
    public async Task WriteAmplification_Growth250_To_1000_IsMeasuredIndependently()
    {
        var results = new List<GrowthRow>();
        foreach (var callCount in new[] { 250, 500, 1_000 })
            results.Add(await MeasureSingleRunAsync(callCount));

        var multi500 = await MeasureMultiRunAsync(totalCalls: 500, runs: 10);

        TestContext.Out.WriteLine("| Mode | Runs | ExpectedCalls | Commits | RunRecords | CumulativeToolEntries | ActualDistinctInvocations | JsonlBytes | WriteMs | CatalogMs | ReadMs |");
        TestContext.Out.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var r in results.Append(multi500))
        {
            TestContext.Out.WriteLine(
                $"| {r.Mode} | {r.Runs} | {r.ExpectedCalls} | {r.Commits} | {r.RunRecords} | {r.CumulativeToolEntries} | {r.ActualDistinctInvocations} | {r.JsonlBytes} | {r.WriteMs:F1} | {r.CatalogMs:F1} | {r.ReadMs:F1} |");
        }

        foreach (var r in results)
        {
            var expected = (long)r.ExpectedCalls * (r.ExpectedCalls + 1) / 2;
            Assert.That(r.ActualDistinctInvocations, Is.EqualTo(r.ExpectedCalls));
            Assert.That(r.CumulativeToolEntries, Is.EqualTo(expected));
        }

        var single500 = results.Single(r => r.ExpectedCalls == 500);
        Assert.That(multi500.Runs, Is.EqualTo(10));
        Assert.That(multi500.ActualDistinctInvocations, Is.EqualTo(500));
        Assert.That(multi500.CumulativeToolEntries, Is.EqualTo(10L * 50 * 51 / 2));
        Assert.That(multi500.CumulativeToolEntries, Is.LessThan(single500.CumulativeToolEntries));
    }

    [Test]
    public async Task TailWindow_Vs_ForwardFirstPage_ReconcilesExactIdsAndOrder()
    {
        using var dir = new TestTempDir();
        var storeRoot = Path.Combine(dir.Root, "sessions");
        var sessionId = "00000000000000000000000000000260";

        // 260 条持久化历史（>200），保证正向第一页（1..200）与尾窗（61..260）有明确区分。
        var manifest = await GenerateLongRunAsync(
            storeRoot,
            sessionId,
            processCount: 120,
            totalCalls: 140,
            notStartedCount: 1,
            editCount: 2,
            writeCount: 1,
            editWriteStartDisplayPos: 210);

        var catalog = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
        TestAssert.NotNull(catalog);
        Assert.That(catalog!.EntryCount, Is.EqualTo(manifest.Entries.Count));

        var forwardPage = await catalog.ReadPageAsync(SessionHistoryPagingLimits.MaxPageItems, null, CancellationToken.None);
        var tailWindow = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                     SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes),
            CancellationToken.None);

        AssertForwardPageAndTailWindow(manifest, forwardPage, tailWindow);
        Assert.That(forwardPage.Items[0].Id, Is.Not.EqualTo(tailWindow.Items[0].Id));
        Assert.That(forwardPage.Items[^1].Id, Is.Not.EqualTo(tailWindow.Items[^1].Id));
    }

    [Test]
    public void TotalLogSizeLimitClassifier_DistinguishesLogLimitFromOtherErrors()
    {
        var logLimit = new SessionStoreException(
            $"Session log would exceed {SessionStoreWriter.MaxLogBytes:N0} bytes; no data was appended.");
        var batchLimit = new SessionStoreException(
            $"Session batch exceeds {SessionStoreWriter.MaxSnapshotBytes:N0} bytes; no data was appended.");
        var wrappedLogLimit = new SessionStoreException(logLimit.Message, new IOException("disk full"));
        var unrelatedStore = new SessionStoreException("Session 'abc' is already open by another writer.");
        var ioError = new IOException("I/O error");

        Assert.That(IsTotalLogSizeLimitException(logLimit), Is.True);
        Assert.That(IsTotalLogSizeLimitException(batchLimit), Is.False);
        Assert.That(IsTotalLogSizeLimitException(wrappedLogLimit), Is.False);
        Assert.That(IsTotalLogSizeLimitException(unrelatedStore), Is.False);
        Assert.That(IsTotalLogSizeLimitException(ioError), Is.False);
    }

    [Test]
    [Explicit("Opt-in R0 8-cell growth matrix with staged timing and 256 MiB limit probe.")]
    public async Task GrowthMatrix_8Combinations_SingleAndMulti_MeasuresStagesAndValidatesLimit()
    {
        var specs = new (string Mode, int Runs, int CallsPerRun)[]
        {
            ("Single", 1, 250),
            ("Single", 1, 500),
            ("Single", 1, 1_000),
            ("Single", 1, 2_000),
            ("Multi", 5, 50),
            ("Multi", 10, 50),
            ("Multi", 20, 50),
            ("Multi", 40, 50)
        };

        var rows = new List<MatrixRow>();
        foreach (var (mode, runs, perRun) in specs)
            rows.Add(await MeasureMatrixCellAsync(mode, runs, perRun));

        TestContext.Out.WriteLine("| Mode | Runs | RequestedCalls | SucceededCalls | FailedCall | SucceededBatches | RunRecords | CumulativeEntries | FileBytes | FileMiB | RemainingBytes | Status |");
        TestContext.Out.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
        foreach (var r in rows)
        {
            var failedCol = r.FailedCallOrdinal?.ToString() ?? "-";
            TestContext.Out.WriteLine(
                $"| {r.Mode} | {r.Runs} | {r.RequestedCalls} | {r.SucceededCalls} | {failedCol} | {r.SucceededBatches} | {r.RunRecords} | {r.CumulativeEntries} | {r.FileBytes} | {r.FileBytes / (1024.0 * 1024.0):F2} | {r.RemainingBytes} | {r.Status} |");
        }

        TestContext.Out.WriteLine();
        TestContext.Out.WriteLine("| Dataset | InitialCommitMs | BuildMs | CopyMs | CommitTotalMs | FailedCommitMs | UnclassifiedMs | WriteTotalMs | CommitRatio | CatalogMs | ReadMs |");
        TestContext.Out.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var r in rows)
        {
            var ratio = r.WriteTotalMs > 0 ? r.CommitTotalMs / r.WriteTotalMs * 100.0 : 0.0;
            TestContext.Out.WriteLine(
                $"| {r.Mode}({r.Runs}x{r.CallsPerRun}) | {r.InitialCommitMs:F3} | {r.BuildMs:F3} | {r.CopyMs:F3} | {r.CommitTotalMs:F2} | {r.FailedCommitMs:F3} | {r.UnclassifiedMs:F2} | {r.WriteTotalMs:F2} | {ratio:F2}% | {r.CatalogMs:F2} | {r.ReadMs:F2} |");
        }

        TestContext.Out.WriteLine();
        TestContext.Out.WriteLine("| Dataset | SucceededCallCommits | MedianMs | P95Ms | MaxMs | First10PctMeanMs | Last10PctMeanMs |");
        TestContext.Out.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var r in rows)
        {
            TestContext.Out.WriteLine(
                $"| {r.Mode}({r.Runs}x{r.CallsPerRun}) | {r.CommitCount} | {r.CommitMedianMs:F3} | {r.CommitP95Ms:F3} | {r.CommitMaxMs:F3} | {r.First10MeanMs:F3} | {r.Last10MeanMs:F3} |");
        }

        foreach (var r in rows)
        {
            var isExpectedCapacityCell = r.Mode == "Single" && r.RequestedCalls == 2_000;
            if (isExpectedCapacityCell)
            {
                // 反向约束：在当前固定生成规则与旧 JSONL 256 MiB 上限下，Single(1x2000) 必须真实触发总量限制，
                // 且不硬编码具体失败序号（如 1363/1364），仅断言生产容量不变量与可靠前缀一致性。
                Assert.That(r.HitTotalLogLimit, Is.True,
                            "Single(1x2000) must trigger the 256 MiB total log size limit under current JSONL write amplification.");
                TestContext.Out.WriteLine();
                TestContext.Out.WriteLine(
                    $"CapacityLimitDetail: Dataset={r.Mode}({r.Runs}x{r.CallsPerRun}), " +
                    $"RequestedCalls={r.RequestedCalls}, SucceededCalls={r.SucceededCalls}, " +
                    $"FailedCallOrdinal={r.FailedCallOrdinal}, SucceededBatches={r.SucceededBatches} (1 initial + {r.SucceededCalls} tool calls), " +
                    $"FileBytes={r.FileBytes}, LimitBytes={r.LimitBytes}, RemainingBytes={r.RemainingBytes}, " +
                    $"Classification={r.ExceptionClassification}, Reason=\"{r.ExceptionReason}\"");
                Assert.That(r.SucceededCalls, Is.GreaterThan(0).And.LessThan(r.RequestedCalls));
                Assert.That(r.FailedCallOrdinal, Is.EqualTo(r.SucceededCalls + 1));
                Assert.That(r.SucceededBatches, Is.EqualTo(r.SucceededCalls + 1));
                Assert.That(r.FileBytes, Is.LessThanOrEqualTo(r.LimitBytes));
                Assert.That(r.RemainingBytes, Is.EqualTo(r.LimitBytes - r.FileBytes));
            }
            else
            {
                // 其余 7 组不得触发容量限制或任何异常。
                Assert.That(r.HitTotalLogLimit, Is.False,
                            $"Dataset {r.Mode}({r.Runs}x{r.CallsPerRun}) must not hit the 256 MiB total log size limit.");
                Assert.That(r.Status, Is.EqualTo("OK"));
                Assert.That(r.SucceededCalls, Is.EqualTo(r.RequestedCalls));
                Assert.That(r.FailedCallOrdinal, Is.Null);
                Assert.That(r.SucceededBatches, Is.EqualTo(r.RequestedCalls + 1));
            }

            var expectedEntries = r.Mode == "Single"
                ? (long)r.SucceededCalls * (r.SucceededCalls + 1) / 2
                : (long)r.Runs * r.CallsPerRun * (r.CallsPerRun + 1) / 2;
            Assert.That(r.CumulativeEntries, Is.EqualTo(expectedEntries));
        }
    }

    [Test]
    [Explicit("Opt-in R0 repeat warm-read benchmark (30 iterations each, nearest-rank P95, real tail window).")]
    public async Task RepresentativeSamples_RepeatWarmReads_AndReportsPercentiles()
    {
        const int repeats = 30;
        var readOnlyCases = new (string Name, int Runs, int CallsPerRun)[]
        {
            ("Single(500)", 1, 500),
            ("Single(1000)", 1, 1_000),
            ("Multi(10x50)", 10, 50)
        };

        TestContext.Out.WriteLine("| Dataset | Operation | Samples | MedianMs | MinMs | MaxMs | P95Ms | Cache |");
        TestContext.Out.WriteLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |");

        foreach (var (name, runs, callsPerRun) in readOnlyCases)
        {
            using var dir = new TestTempDir();
            var storeRoot = Path.Combine(dir.Root, "sessions");
            var sessionId = Guid.NewGuid().ToString("N");
            await GenerateReadOnlySessionAsync(storeRoot, sessionId, runs, callsPerRun);

            // 预热一次，后续 30 次均为同进程已预热热读取。
            var warmCatalog = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
            TestAssert.NotNull(warmCatalog);
            Assert.That(warmCatalog!.EntryCount, Is.EqualTo(0), "Read-only tool snapshot dataset has 0 history entries.");
            _ = await SessionStoreReader.ReadAsync(storeRoot, sessionId, CancellationToken.None);

            var catalogSamples = new List<double>(repeats);
            var readSamples    = new List<double>(repeats);
            for (var i = 0; i < repeats; i++)
            {
                var c0 = Stopwatch.GetTimestamp();
                var catalog = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
                catalogSamples.Add(Stopwatch.GetElapsedTime(c0).TotalMilliseconds);
                TestAssert.NotNull(catalog);

                var r0 = Stopwatch.GetTimestamp();
                var restored = await SessionStoreReader.ReadAsync(storeRoot, sessionId, CancellationToken.None);
                readSamples.Add(Stopwatch.GetElapsedTime(r0).TotalMilliseconds);
                TestAssert.NotNull(restored);
            }

            WriteStatRow(name, "Catalog.LoadAsync", repeats, ComputeStats(catalogSamples));
            WriteStatRow(name, "SessionStoreReader.ReadAsync", repeats, ComputeStats(readSamples));
        }

        // RealLongRun874：使用真实 874 条持久化历史，严格区分正向第一页与真实尾窗。
        using (var dir = new TestTempDir())
        {
            var storeRoot = Path.Combine(dir.Root, "sessions");
            var sessionId = "00000000000000000000000000000874";
            var manifest  = await GenerateLongRunAsync(storeRoot, sessionId, 402, 472, 3, 38, 8, 401);
            var tailReq   = new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                                     SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes);

            // 预热并逐 ID 校验正向第一页与真实尾窗契约（确认非空、有序、归属一致且完全不相交）。
            var verifyCatalog = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
            TestAssert.NotNull(verifyCatalog);
            Assert.That(verifyCatalog!.EntryCount, Is.EqualTo(874));
            var verifyForward = await verifyCatalog.ReadPageAsync(SessionHistoryPagingLimits.MaxPageItems, null, CancellationToken.None);
            var verifyTail    = await verifyCatalog.ReadWindowAsync(tailReq, CancellationToken.None);
            AssertForwardPageAndTailWindow(manifest, verifyForward, verifyTail);
            var forwardIds = verifyForward.Items.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            var tailIds    = verifyTail.Items.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            Assert.That(forwardIds.Overlaps(tailIds), Is.False, "Forward page 1 (1..200) and tail window (675..874) must be disjoint.");
            _ = await SessionStoreReader.ReadAsync(storeRoot, sessionId, CancellationToken.None);

            var loadSamples            = new List<double>(repeats); // A. Catalog.LoadAsync
            var firstForwardSamples    = new List<double>(repeats); // B. 首次读取正向第一页（独立新目录）
            var firstTailSamples       = new List<double>(repeats); // C. 首次读取尾窗（独立新目录）
            var loadPlusTailSamples    = new List<double>(repeats); // D. Catalog.LoadAsync + TailWindow
            var repeatTailSamples      = new List<double>(repeats); // E. 已加载目录上的重复尾窗读取
            var readerSamples          = new List<double>(repeats); // F. SessionStoreReader.ReadAsync

            for (var i = 0; i < repeats; i++)
            {
                // B: 在全新加载的目录上测量首次读取正向第一页（不把 LoadAsync 计入 B）。
                var catForForward = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
                var b0 = Stopwatch.GetTimestamp();
                var fwd = await catForForward!.ReadPageAsync(SessionHistoryPagingLimits.MaxPageItems, null, CancellationToken.None);
                firstForwardSamples.Add(Stopwatch.GetElapsedTime(b0).TotalMilliseconds);
                Assert.That(fwd.Items.Count, Is.EqualTo(200));
                Assert.That(fwd.Items[0].Id, Is.EqualTo(manifest.Entries[0].Id));

                // A, C, D: 在全新加载的目录上分别测量 LoadAsync、首次 TailWindow 与两者合计。
                var a0 = Stopwatch.GetTimestamp();
                var catForTail = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
                var aMs = Stopwatch.GetElapsedTime(a0).TotalMilliseconds;

                var c0 = Stopwatch.GetTimestamp();
                var tail = await catForTail!.ReadWindowAsync(tailReq, CancellationToken.None);
                var cMs = Stopwatch.GetElapsedTime(c0).TotalMilliseconds;
                var dMs = Stopwatch.GetElapsedTime(a0).TotalMilliseconds;

                Assert.That(tail.Items.Count, Is.EqualTo(200));
                Assert.That(tail.Items[^1].Id, Is.EqualTo(manifest.Entries[^1].Id));
                loadSamples.Add(aMs);
                firstTailSamples.Add(cMs);
                loadPlusTailSamples.Add(dMs);

                // F: SessionStoreReader.ReadAsync
                var f0 = Stopwatch.GetTimestamp();
                var restored = await SessionStoreReader.ReadAsync(storeRoot, sessionId, CancellationToken.None);
                readerSamples.Add(Stopwatch.GetElapsedTime(f0).TotalMilliseconds);
                TestAssert.NotNull(restored);
            }

            // E: 在已加载且已读取过一次尾窗的目录上重复 30 次尾窗读取。
            var loadedCatalog = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
            _ = await loadedCatalog!.ReadWindowAsync(tailReq, CancellationToken.None);
            for (var i = 0; i < repeats; i++)
            {
                var e0 = Stopwatch.GetTimestamp();
                var tail = await loadedCatalog.ReadWindowAsync(tailReq, CancellationToken.None);
                repeatTailSamples.Add(Stopwatch.GetElapsedTime(e0).TotalMilliseconds);
                Assert.That(tail.Items.Count, Is.EqualTo(200));
                Assert.That(tail.Items[^1].Id, Is.EqualTo(manifest.Entries[^1].Id));
            }

            WriteStatRow("RealLongRun874", "A. Catalog.LoadAsync", repeats, ComputeStats(loadSamples));
            WriteStatRow("RealLongRun874", "B. FirstForwardPage(ReadPageAsync 200)", repeats, ComputeStats(firstForwardSamples));
            WriteStatRow("RealLongRun874", "C. FirstTailWindow(ReadWindowAsync Tail 200)", repeats, ComputeStats(firstTailSamples));
            WriteStatRow("RealLongRun874", "D. Catalog.LoadAsync + TailWindow", repeats, ComputeStats(loadPlusTailSamples));
            WriteStatRow("RealLongRun874", "E. RepeatTailWindow(LoadedCatalog)", repeats, ComputeStats(repeatTailSamples));
            WriteStatRow("RealLongRun874", "F. SessionStoreReader.ReadAsync", repeats, ComputeStats(readerSamples));
        }
    }

    private static void WriteStatRow(string dataset, string operation, int samples, (double Median, double Min, double Max, double P95) stats) =>
        TestContext.Out.WriteLine(
            $"| {dataset} | {operation} | {samples} | {stats.Median:F2} | {stats.Min:F2} | {stats.Max:F2} | {stats.P95:F2} | WarmInProc |");

    private static void AssertForwardPageAndTailWindow(
        ExpectedLongRunManifest manifest,
        SessionHistoryPage      forwardPage,
        HistoryWindow           tailWindow)
    {
        var expectedPageCount = Math.Min(SessionHistoryPagingLimits.MaxPageItems, manifest.Entries.Count);
        Assert.That(forwardPage.Items.Count, Is.EqualTo(expectedPageCount), "Forward page 1 item count mismatch.");
        Assert.That(tailWindow.Items.Count, Is.EqualTo(expectedPageCount), "Tail window item count mismatch.");
        Assert.That(tailWindow.Overflow.Count, Is.EqualTo(0), "Tail window must not have overflow items.");
        Assert.That(tailWindow.HasLater, Is.False, "Tail window must reach the latest persisted record.");
        Assert.That(tailWindow.HasEarlier, Is.EqualTo(manifest.Entries.Count > expectedPageCount));

        for (var i = 0; i < expectedPageCount; i++)
        {
            var expected = manifest.Entries[i];
            var actual   = forwardPage.Items[i];
            Assert.That(actual.Id, Is.EqualTo(expected.Id), $"Forward page 1 id mismatch at index {i}.");
            Assert.That(actual.RunId, Is.EqualTo(manifest.RunId), $"Forward page 1 runId mismatch at index {i}.");
            Assert.That(actual.Kind, Is.EqualTo(expected.Kind), $"Forward page 1 kind mismatch at index {i}.");
        }

        var tailStart = manifest.Entries.Count - expectedPageCount;
        for (var i = 0; i < expectedPageCount; i++)
        {
            var expected = manifest.Entries[tailStart + i];
            var actual   = tailWindow.Items[i];
            Assert.That(actual.Id, Is.EqualTo(expected.Id), $"Tail window id mismatch at index {i} (pos {expected.DisplayPosition}).");
            Assert.That(actual.RunId, Is.EqualTo(manifest.RunId), $"Tail window runId mismatch at index {i}.");
            Assert.That(actual.Kind, Is.EqualTo(expected.Kind), $"Tail window kind mismatch at index {i}.");
        }

        Assert.That(tailWindow.Items[^1].Id, Is.EqualTo(manifest.Entries[^1].Id),
                    "Last persisted history item must appear as the final entry of the tail window.");
    }

    [Test]
    public async Task ColdReadProbe_RunsInSeparateProcess_AndReportsMetrics()
    {
        using var dir = new TestTempDir();
        var storeRoot = Path.Combine(dir.Root, "sessions");
        var sessionId = "00000000000000000000000000000020";
        var manifest = await GenerateLongRunAsync(
            storeRoot, sessionId,
            processCount: 10, totalCalls: 10, notStartedCount: 1,
            editCount: 1, writeCount: 1, editWriteStartDisplayPos: 15);

        var expectedTailDigest = ComputeExpectedTailDigest(manifest.Entries);
        var expected = new ColdDatasetExpectation(
            sessionId,
            ExpectedTurns: 1,
            ExpectedRuns: 1,
            ExpectedCalls: 10,
            ExpectedEntryCount: 20,
            ExpectedCommitSequence: manifest.CommitSequence,
            ExpectedTailCount: 20,
            ExpectedFirstTailId: manifest.Entries[0].Id,
            ExpectedLastTailId: manifest.Entries[^1].Id,
            ExpectedTailHasEarlier: false,
            ExpectedTailIdsSha256: expectedTailDigest);

        var catSample  = await RunColdReadProbeAsync(dir.Root, storeRoot, sessionId, "catalog-tail");
        var readSample = await RunColdReadProbeAsync(dir.Root, storeRoot, sessionId, "reader-full");

        Assert.That(catSample.Pid, Is.Not.EqualTo(Environment.ProcessId));
        Assert.That(readSample.Pid, Is.Not.EqualTo(Environment.ProcessId));
        Assert.That(catSample.Pid, Is.Not.EqualTo(readSample.Pid));
        AssertColdCatalogSample(catSample, expected, verifyTail: true);
        AssertColdReaderSample(readSample, expected);
        Assert.That(catSample.PeakWsBytes, Is.GreaterThan(0));
        Assert.That(catSample.AllocBytes, Is.GreaterThan(0));
    }

    [Test]
    [Explicit("Opt-in R0 independent-process cold-start benchmark: 4 datasets x 2 ops x 5 separate OS processes (40 processes total).")]
    public async Task RepresentativeSamples_ColdStartInSeparateProcesses_MeasuresLatencyAndResources()
    {
        const int runsPerOp = 5;
        var cases = new (string Name, string CatalogOp, Func<string, string, Task<ColdDatasetExpectation>> Generate)[]
        {
            ("Single(500)", "catalog-only", async (root, id) =>
            {
                var commitSeq = await GenerateReadOnlySessionAsync(root, id, 1, 500);
                // 纯工具快照样本不写入 history 记录，目录条目预期为 0，通过 CommitSequence 与 HasHistoricalRuns 核对真实日志。
                return new ColdDatasetExpectation(id, 1, 1, 500, 0, commitSeq, 0, "-", "-", false, "-");
            }),
            ("Single(1000)", "catalog-only", async (root, id) =>
            {
                var commitSeq = await GenerateReadOnlySessionAsync(root, id, 1, 1_000);
                return new ColdDatasetExpectation(id, 1, 1, 1_000, 0, commitSeq, 0, "-", "-", false, "-");
            }),
            ("Multi(10x50)", "catalog-only", async (root, id) =>
            {
                var commitSeq = await GenerateReadOnlySessionAsync(root, id, 10, 50);
                return new ColdDatasetExpectation(id, 10, 10, 500, 0, commitSeq, 0, "-", "-", false, "-");
            }),
            ("RealLongRun874", "catalog-tail", async (root, id) =>
            {
                var manifest = await GenerateLongRunAsync(root, id, 402, 472, 3, 38, 8, 401);
                var tailSlice = manifest.Entries.Skip(manifest.Entries.Count - SessionHistoryPagingLimits.MaxPageItems).ToArray();
                return new ColdDatasetExpectation(
                    id,
                    ExpectedTurns: 1,
                    ExpectedRuns: 1,
                    ExpectedCalls: 472,
                    ExpectedEntryCount: 874,
                    ExpectedCommitSequence: manifest.CommitSequence,
                    ExpectedTailCount: SessionHistoryPagingLimits.MaxPageItems,
                    ExpectedFirstTailId: tailSlice[0].Id,
                    ExpectedLastTailId: tailSlice[^1].Id,
                    ExpectedTailHasEarlier: true,
                    ExpectedTailIdsSha256: ComputeExpectedTailDigest(tailSlice));
            })
        };

        var allProcessInstances = new List<(int Pid, long StartTicks)>();
        ColdReadSample? envSample = null;

        TestContext.Out.WriteLine("| Dataset | Operation | N | StartupMedMs | OpMedMs | OpMinMs | OpMaxMs | TailMedMs | PeakWsMedMiB | AllocMedMiB | GC0/1/2(Med) | PIDs |");
        TestContext.Out.WriteLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |");

        foreach (var (name, catalogOp, generate) in cases)
        {
            using var dir = new TestTempDir();
            var storeRoot = Path.Combine(dir.Root, "sessions");
            var sessionId = Guid.NewGuid().ToString("N");
            var expected  = await generate(storeRoot, sessionId);

            // 路径 1：5 个独立 OS 进程分别执行 CatalogLoad（RealLongRun874 含 TailWindow）。
            var catSamples = new List<ColdReadSample>(runsPerOp);
            for (var i = 0; i < runsPerOp; i++)
            {
                var s = await RunColdReadProbeAsync(dir.Root, storeRoot, sessionId, catalogOp);
                catSamples.Add(s);
                allProcessInstances.Add((s.Pid, s.ProcessStartTicks));
                envSample ??= s;
                AssertColdCatalogSample(s, expected, verifyTail: catalogOp == "catalog-tail");
            }

            // 路径 2：5 个独立 OS 进程分别执行 SessionStoreReader.ReadAsync（与目录扫描进程隔离）。
            var readSamples = new List<ColdReadSample>(runsPerOp);
            for (var i = 0; i < runsPerOp; i++)
            {
                var s = await RunColdReadProbeAsync(dir.Root, storeRoot, sessionId, "reader-full");
                readSamples.Add(s);
                allProcessInstances.Add((s.Pid, s.ProcessStartTicks));
                AssertColdReaderSample(s, expected);
            }

            WriteColdStatRow(name, catalogOp, catSamples, isReader: false);
            WriteColdStatRow(name, "reader-full", readSamples, isReader: true);
        }

        // Windows 会复用已退出进程的 PID，因此使用 (Pid, ProcessStartTicks) 验证全部 40 次均为独立 OS 进程实例。
        Assert.That(allProcessInstances.Distinct().Count(), Is.EqualTo(allProcessInstances.Count),
                    "Every cold-start sample must execute in a distinct OS process instance (PID + StartTime).");
        Assert.That(allProcessInstances.Select(p => p.Pid), Does.Not.Contain(Environment.ProcessId));

        if (envSample is not null)
        {
            TestContext.Out.WriteLine();
            TestContext.Out.WriteLine(
                $"ColdStartEnv: Framework={envSample.Framework}, OS={envSample.Os}, Arch={envSample.Arch}, " +
                $"LogicalProcessors={envSample.LogicalCpu}, TotalDistinctChildProcesses={allProcessInstances.Count}");
        }
    }

    private static void AssertColdCatalogSample(ColdReadSample sample, ColdDatasetExpectation expected, bool verifyTail)
    {
        Assert.That(sample.MetaSessionId, Is.EqualTo(expected.SessionId), "Catalog metadata SessionId mismatch.");
        Assert.That(sample.CommitSeq, Is.EqualTo(expected.ExpectedCommitSequence), "Catalog ReliableUpperSequence mismatch.");
        Assert.That(sample.HasHistoricalRuns, Is.True, "Catalog must recognize historical runs in the log.");
        Assert.That(sample.WarningPresent, Is.False, "Catalog must load cleanly without warnings.");
        Assert.That(sample.EntryCount, Is.EqualTo(expected.ExpectedEntryCount), "Catalog entry count mismatch.");
        if (!verifyTail) return;

        Assert.That(sample.TailCount, Is.EqualTo(expected.ExpectedTailCount), "Tail window item count mismatch.");
        Assert.That(sample.FirstTailId, Is.EqualTo(expected.ExpectedFirstTailId), "Tail window first item ID mismatch.");
        Assert.That(sample.LastTailId, Is.EqualTo(expected.ExpectedLastTailId), "Tail window last item ID mismatch.");
        Assert.That(sample.TailHasEarlier, Is.EqualTo(expected.ExpectedTailHasEarlier), "Tail window HasEarlier mismatch.");
        Assert.That(sample.TailHasLater, Is.False, "Tail window HasLater must be false.");
        Assert.That(sample.TailOverflow, Is.EqualTo(0), "Tail window must not report overflow items.");
        Assert.That(sample.TailIdsSha256, Is.EqualTo(expected.ExpectedTailIdsSha256),
                    "Tail window full ordered (Id|RunId|Kind) SHA-256 digest mismatch.");
    }

    private static void AssertColdReaderSample(ColdReadSample sample, ColdDatasetExpectation expected)
    {
        Assert.That(sample.MetaSessionId, Is.EqualTo(expected.SessionId), "Reader SessionId mismatch.");
        Assert.That(sample.CommitSeq, Is.EqualTo(expected.ExpectedCommitSequence), "Reader CommitSequence mismatch.");
        Assert.That(sample.RestoredTurns, Is.EqualTo(expected.ExpectedTurns), "Reader Turn count mismatch.");
        Assert.That(sample.RestoredRuns, Is.EqualTo(expected.ExpectedRuns), "Reader Run count mismatch.");
        Assert.That(sample.RestoredCalls, Is.EqualTo(expected.ExpectedCalls), "Reader ToolCalls count mismatch.");
        Assert.That(sample.DistinctInvocations, Is.EqualTo(expected.ExpectedCalls),
                    "Reader distinct InvocationId count mismatch.");
    }

    private static string ComputeExpectedTailDigest(IEnumerable<ExpectedHistoryEntry> entries) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', entries.Select(e => $"{e.Id}|{e.RunId}|{e.Kind}")))));

    private static void WriteColdStatRow(string dataset, string op, List<ColdReadSample> samples, bool isReader)
    {
        var startupStats = ComputeStats(samples.Select(s => s.StartupMs).ToList());
        var opValues = isReader
            ? samples.Select(s => s.ReadMs).ToList()
            : samples.Select(s => s.CatalogMs).ToList();
        var opStats   = ComputeStats(opValues);
        var tailStats = ComputeStats(samples.Select(s => s.TailMs).ToList());
        var wsStats   = ComputeStats(samples.Select(s => s.PeakWsBytes / (1024.0 * 1024.0)).ToList());
        var alStats   = ComputeStats(samples.Select(s => s.AllocBytes / (1024.0 * 1024.0)).ToList());
        var gc0Med    = ComputeStats(samples.Select(s => (double)s.Gc0).ToList()).Median;
        var gc1Med    = ComputeStats(samples.Select(s => (double)s.Gc1).ToList()).Median;
        var gc2Med    = ComputeStats(samples.Select(s => (double)s.Gc2).ToList()).Median;
        var tailCol   = op == "catalog-tail" ? $"{tailStats.Median:F2}" : "-";
        var pids      = string.Join(",", samples.Select(s => s.Pid));

        TestContext.Out.WriteLine(
            $"| {dataset} | {op} | {samples.Count} | {startupStats.Median:F2} | {opStats.Median:F2} | {opStats.Min:F2} | {opStats.Max:F2} | {tailCol} | {wsStats.Median:F2} | {alStats.Median:F2} | {gc0Med:F0}/{gc1Med:F0}/{gc2Med:F0} | {pids} |");
    }

    private static async Task<ColdReadSample> RunColdReadProbeAsync(
        string isolatedRoot, string storeRoot, string sessionId, string operation)
    {
        var probeExe = ResolveIndexProbeExePath();
        var childTemp = Path.Combine(isolatedRoot, "child-tmp");
        Directory.CreateDirectory(childTemp);

        var startTimestamp = Stopwatch.GetTimestamp();
        var psi = new ProcessStartInfo
        {
            FileName               = probeExe,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            WorkingDirectory       = isolatedRoot
        };
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["TEMP"] = childTemp;
        psi.Environment["TMP"]  = childTemp;
        psi.ArgumentList.Add("cold-read");
        psi.ArgumentList.Add(storeRoot);
        psi.ArgumentList.Add(sessionId);
        psi.ArgumentList.Add(operation);
        psi.ArgumentList.Add(startTimestamp.ToString(CultureInfo.InvariantCulture));

        using var process = Process.Start(psi)
                            ?? throw new InvalidOperationException("Failed to start TinyHarness.IndexProbe.");
        var processStartTicks = process.StartTime.ToUniversalTime().Ticks;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await IndexProbeProcess.StopIfRunningAsync(process).ConfigureAwait(false);
            throw;
        }

        var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
        var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
        Assert.That(process.ExitCode, Is.EqualTo(0),
                    $"Cold-read probe '{operation}' failed (exit={process.ExitCode}): stderr={stderr} stdout={stdout}");

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in stdout.Split('\t', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq > 0) map[token[..eq]] = token[(eq + 1)..];
        }

        return new ColdReadSample(
            int.Parse(map["pid"], CultureInfo.InvariantCulture),
            processStartTicks,
            double.Parse(map["startupMs"], CultureInfo.InvariantCulture),
            double.Parse(map["catalogMs"], CultureInfo.InvariantCulture),
            double.Parse(map["tailMs"], CultureInfo.InvariantCulture),
            double.Parse(map["readMs"], CultureInfo.InvariantCulture),
            map["metaSessionId"],
            long.Parse(map["commitSeq"], CultureInfo.InvariantCulture),
            map["hasHistoricalRuns"] == "1",
            map["warningPresent"] == "1",
            int.Parse(map["entryCount"], CultureInfo.InvariantCulture),
            int.Parse(map["tailCount"], CultureInfo.InvariantCulture),
            map["firstTailId"],
            map["lastTailId"],
            map["tailHasEarlier"] == "1",
            map["tailHasLater"] == "1",
            int.Parse(map["tailOverflow"], CultureInfo.InvariantCulture),
            map["tailIdsSha256"],
            int.Parse(map["restoredTurns"], CultureInfo.InvariantCulture),
            int.Parse(map["restoredRuns"], CultureInfo.InvariantCulture),
            int.Parse(map["restoredCalls"], CultureInfo.InvariantCulture),
            int.Parse(map["distinctInvocations"], CultureInfo.InvariantCulture),
            long.Parse(map["peakWsBytes"], CultureInfo.InvariantCulture),
            long.Parse(map["allocBytes"], CultureInfo.InvariantCulture),
            int.Parse(map["gc0"], CultureInfo.InvariantCulture),
            int.Parse(map["gc1"], CultureInfo.InvariantCulture),
            int.Parse(map["gc2"], CultureInfo.InvariantCulture),
            map["framework"],
            map["os"],
            map["arch"],
            int.Parse(map["logicalCpu"], CultureInfo.InvariantCulture));
    }

    private static string ResolveIndexProbeExePath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "TinyHarness.slnx")))
            current = current.Parent;
        Assert.That(current, Is.Not.Null, "Could not locate TinyHarness.slnx.");

        var segments = AppContext.BaseDirectory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var binIndex = Array.LastIndexOf(segments, "bin");
        var probeBin = Path.Combine(current!.FullName, "TinyHarness.IndexProbe", "bin");
        if (binIndex >= 0 && binIndex + 2 < segments.Length)
        {
            var sameConfig = Path.Combine(probeBin, segments[binIndex + 1], segments[binIndex + 2], "TinyHarness.IndexProbe.exe");
            if (File.Exists(sameConfig)) return sameConfig;
        }

        throw new FileNotFoundException($"Could not find matching TinyHarness.IndexProbe.exe under '{probeBin}'.");
    }

    private sealed record ColdDatasetExpectation(
        string SessionId,
        int    ExpectedTurns,
        int    ExpectedRuns,
        int    ExpectedCalls,
        int    ExpectedEntryCount,
        long   ExpectedCommitSequence,
        int    ExpectedTailCount,
        string ExpectedFirstTailId,
        string ExpectedLastTailId,
        bool   ExpectedTailHasEarlier,
        string ExpectedTailIdsSha256);

    private sealed record ColdReadSample(
        int    Pid,
        long   ProcessStartTicks,
        double StartupMs,
        double CatalogMs,
        double TailMs,
        double ReadMs,
        string MetaSessionId,
        long   CommitSeq,
        bool   HasHistoricalRuns,
        bool   WarningPresent,
        int    EntryCount,
        int    TailCount,
        string FirstTailId,
        string LastTailId,
        bool   TailHasEarlier,
        bool   TailHasLater,
        int    TailOverflow,
        string TailIdsSha256,
        int    RestoredTurns,
        int    RestoredRuns,
        int    RestoredCalls,
        int    DistinctInvocations,
        long   PeakWsBytes,
        long   AllocBytes,
        int    Gc0,
        int    Gc1,
        int    Gc2,
        string Framework,
        string Os,
        string Arch,
        int    LogicalCpu);

    [TestCase(49_999)]
    [TestCase(50_000)]
    [TestCase(50_001)]
    [Explicit("Opt-in R0 catalog scale boundary test: 49,999 / 50,000 / 50,001 lightweight history entries.")]
    public async Task CatalogEntryCapBoundary_49999_50000_50001_ReconcilesRetentionAndUnreachableRange(int totalEntries)
    {
        using var dir = new TestTempDir();
        var storeRoot = Path.Combine(dir.Root, "sessions");
        var sessionId = $"c{totalEntries:x31}";
        var session   = new ChatSession(sessionId, dir.Root, Model, FixedUtc);
        var context   = new ConversationContext();
        context.Append(ChatMessage.System("R0 catalog 50k boundary test."));
        var turn = new SessionTurn("turn-1", "Catalog boundary", FixedUtc);
        var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        var expectedIds = new List<string>(totalEntries);
        long fileBytes;
        using (var writer = new SessionStoreWriter(storeRoot, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
            const int batchSize = 500;
            for (var start = 1; start <= totalEntries; start += batchSize)
            {
                var count = Math.Min(batchSize, totalEntries - start + 1);
                var batch = new SessionLogRecord[count];
                for (var i = 0; i < count; i++)
                {
                    var ordinal = start + i;
                    var item = new SessionHistoryItem
                    {
                        Id        = string.Empty,
                        SessionId = sessionId,
                        TurnId    = turn.Id,
                        RunId     = run.Id,
                        Kind      = SessionHistoryKind.Final,
                        Text      = $"entry-{ordinal}"
                    };
                    batch[i] = new SessionLogRecord(
                        string.Empty, "history",
                        JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
                }

                var appended = await writer.AppendRecordsAsync(batch, CancellationToken.None);
                foreach (var rec in appended) expectedIds.Add(rec.Id);
            }

            fileBytes = new FileInfo(writer.SnapshotPath).Length;
        }

        var load0   = Stopwatch.GetTimestamp();
        var catalog = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
        var loadMs  = Stopwatch.GetElapsedTime(load0).TotalMilliseconds;
        TestAssert.NotNull(catalog);

        var (_, entries) = catalog!.SnapshotEntries();
        var tailWindow = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                     SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes),
            CancellationToken.None);

        var dropped = totalEntries - catalog.EntryCount;
        var evicted = catalog.TruncationNotice is not null;
        var retainedFirstOrdinal = expectedIds.IndexOf(entries[0].Id) + 1;
        var retainedLastOrdinal  = expectedIds.IndexOf(entries[^1].Id) + 1;

        TestContext.Out.WriteLine(
            $"CatalogBoundary {totalEntries}: persisted={totalEntries}, fileMiB={fileBytes / (1024.0 * 1024.0):F2}, " +
            $"catalogRecognizable={catalog.EntryCount}, dropped={dropped}, evicted={evicted}, " +
            $"retainedRange={retainedFirstOrdinal}-{retainedLastOrdinal}, " +
            $"unreachableRange={(dropped > 0 ? $"1-{dropped}" : "(none)")}, " +
            $"tailCount={tailWindow.Items.Count}, tailLastIdMatches={(tailWindow.Items[^1].Id == expectedIds[^1])}, " +
            $"loadMs={loadMs:F2}, notice=\"{catalog.TruncationNotice ?? "(none)"}\"");

        Assert.That(tailWindow.Items.Count, Is.EqualTo(SessionHistoryPagingLimits.MaxPageItems));
        Assert.That(tailWindow.Items[^1].Id, Is.EqualTo(expectedIds[^1]));
        Assert.That(tailWindow.HasLater, Is.False);
        Assert.That(tailWindow.HasEarlier, Is.True);

        if (totalEntries <= SessionHistoryCatalog.MaxCatalogEntries)
        {
            Assert.That(catalog.EntryCount, Is.EqualTo(totalEntries));
            Assert.That(catalog.TruncationNotice, Is.Null);
            Assert.That(retainedFirstOrdinal, Is.EqualTo(1));
            Assert.That(retainedLastOrdinal, Is.EqualTo(totalEntries));
        }
        else
        {
            // 超过 50,000 条时丢弃最旧四分之一（50,001 / 4 = 12,500），剩余 37,501 条；被丢弃部分在目录中永久不可达。
            var expectedDropped = totalEntries / 4;
            Assert.That(catalog.EntryCount, Is.EqualTo(totalEntries - expectedDropped));
            Assert.That(catalog.TruncationNotice, Is.Not.Null.And.Not.Empty);
            Assert.That(retainedFirstOrdinal, Is.EqualTo(expectedDropped + 1));
            Assert.That(retainedLastOrdinal, Is.EqualTo(totalEntries));
        }
    }

    private static bool IsTotalLogSizeLimitException(Exception ex)
    {
        if (ex is not SessionStoreException sse) return false;
        if (sse.InnerException is not null) return false;
        var expectedMessage = $"Session log would exceed {SessionStoreWriter.MaxLogBytes:N0} bytes; no data was appended.";
        return string.Equals(sse.Message, expectedMessage, StringComparison.Ordinal);
    }

    private static async Task<long> GenerateReadOnlySessionAsync(string storeRoot, string sessionId, int runs, int callsPerRun)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 benchmark system prompt."));
        using var writer = new SessionStoreWriter(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);
        var idx = 0;
        for (var r = 0; r < runs; r++)
        {
            var turn = new SessionTurn($"turn-{r + 1}", $"Run {r + 1}", FixedUtc);
            var run  = new SessionRun($"run-{r + 1}", sessionId, turn.Id, FixedUtc);
            session.AddTurn(turn);
            turn.AddRun(run);
            var records = new List<ToolCallRecord>(callsPerRun);
            for (var c = 0; c < callsPerRun; c++)
            {
                idx++;
                records.Add(CreateReadOnlyCallRecord(idx));
                run.RecordExecutionIntent(records.ToArray());
                await writer.CommitAsync(session, context, CancellationToken.None);
            }
        }

        return writer.CommitSequence;
    }

    private static async Task<MatrixRow> MeasureMatrixCellAsync(string mode, int runs, int callsPerRun)
    {
        using var dir   = new TestTempDir();
        var storeRoot   = Path.Combine(dir.Root, "sessions");
        var totalCalls  = runs * callsPerRun;
        var sessionId   = Guid.NewGuid().ToString("N");
        var session     = new ChatSession(sessionId, dir.Root, Model, FixedUtc);
        var context     = new ConversationContext();
        context.Append(ChatMessage.System("R0 benchmark system prompt."));

        double  initialCommitMs         = 0;
        double  buildMs                 = 0;
        double  copyMs                  = 0;
        double  commitTotalMs           = 0;
        double  failedCommitMs          = 0;
        var     commitTimes             = new List<double>(totalCalls);
        string  snapshotPath;
        long    succeededBatches;
        int     succeededCalls          = 0;
        int?    failedCallOrdinal       = null;
        bool    hitTotalLogLimit        = false;
        string  exceptionClassification = "None";
        string  exceptionReason         = string.Empty;
        string  status                  = "OK";
        long?   fileBytesBeforeFailure  = null;

        // WriteTotalMs 覆盖范围：SessionStoreWriter 创建、初始空会话提交、全部 Turn/Run 创建、
        // Build/Copy、所有工具调用 CommitAsync（含失败尝试）以及 writer.Dispose()。
        var writeStarted = Stopwatch.GetTimestamp();
        using (var writer = new SessionStoreWriter(storeRoot, sessionId))
        {
            var init0 = Stopwatch.GetTimestamp();
            await writer.CommitAsync(session, context, CancellationToken.None);
            initialCommitMs = Stopwatch.GetElapsedTime(init0).TotalMilliseconds;

            var idx = 0;
            for (var r = 0; r < runs && !hitTotalLogLimit; r++)
            {
                var turn    = new SessionTurn($"turn-{r + 1}", $"Run {r + 1}", FixedUtc);
                var run     = new SessionRun($"run-{r + 1}", sessionId, turn.Id, FixedUtc);
                session.AddTurn(turn);
                turn.AddRun(run);
                var records = new List<ToolCallRecord>(callsPerRun);

                for (var c = 0; c < callsPerRun; c++)
                {
                    idx++;
                    var b0 = Stopwatch.GetTimestamp();
                    var rec = CreateReadOnlyCallRecord(idx);
                    records.Add(rec);
                    buildMs += Stopwatch.GetElapsedTime(b0).TotalMilliseconds;

                    var c0 = Stopwatch.GetTimestamp();
                    run.RecordExecutionIntent(records.ToArray());
                    copyMs += Stopwatch.GetElapsedTime(c0).TotalMilliseconds;

                    var m0 = Stopwatch.GetTimestamp();
                    try
                    {
                        await writer.CommitAsync(session, context, CancellationToken.None);
                    }
                    catch (Exception ex) when (IsTotalLogSizeLimitException(ex))
                    {
                        failedCommitMs          = Stopwatch.GetElapsedTime(m0).TotalMilliseconds;
                        hitTotalLogLimit        = true;
                        failedCallOrdinal       = idx;
                        fileBytesBeforeFailure  = new FileInfo(writer.SnapshotPath).Length;
                        exceptionClassification = $"TotalLogSizeLimit({ex.GetType().Name})";
                        exceptionReason         = ex.Message;
                        status                  = $"TotalLogLimitAtCall{idx}";
                        break;
                    }
                    catch (Exception ex)
                    {
                        var currentBytes = File.Exists(writer.SnapshotPath) ? new FileInfo(writer.SnapshotPath).Length : -1L;
                        Assert.Fail(
                            $"Unexpected non-capacity-limit exception in {mode}({runs}x{callsPerRun}) at call #{idx} " +
                            $"(succeededCalls={succeededCalls}, commitSeq={writer.CommitSequence}, fileBytes={currentBytes}): " +
                            $"{ex.GetType().FullName}: {ex.Message}" +
                            (ex.InnerException is not null ? $" | Inner: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}" : string.Empty));
                    }

                    var ms = Stopwatch.GetElapsedTime(m0).TotalMilliseconds;
                    commitTotalMs += ms;
                    commitTimes.Add(ms);
                    succeededCalls++;
                }
            }

            snapshotPath     = writer.SnapshotPath;
            succeededBatches = writer.CommitSequence;
        }
        var writeTotalMs   = Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds;
        var unclassifiedMs = writeTotalMs - initialCommitMs - buildMs - copyMs - commitTotalMs - failedCommitMs;

        var (bytes, runRecords, cumulativeTools, distinctCount) = InspectRunStats(snapshotPath);
        var limitBytes     = SessionStoreWriter.MaxLogBytes;
        var remainingBytes = limitBytes - bytes;

        if (hitTotalLogLimit)
        {
            Assert.That(bytes, Is.EqualTo(fileBytesBeforeFailure!.Value),
                        "Failed capacity-limit commit must not append any bytes to the JSONL file.");
            Assert.That(bytes, Is.LessThanOrEqualTo(limitBytes));
        }

        // 无论是否触发 256 MiB 上限，都通过三条生产读取路径核对已提交可靠前缀。
        // 1. SessionLogScanner 严格前缀扫描（禁止不完整尾行）。
        var failedInvocationId = failedCallOrdinal is { } failedOrd ? $"inv-{failedOrd}" : null;
        var scannedBatches     = 0L;
        var sawFailedInScan    = false;
        var scanResult = await SessionLogScanner.ScanAsync(
            snapshotPath, sessionId, null, null, allowIncompleteTail: false,
            (batch, _) =>
            {
                scannedBatches++;
                if (failedInvocationId is not null)
                {
                    foreach (var rec in batch.Records)
                    {
                        if (rec.Kind == "run" &&
                            rec.Payload.TryGetProperty("run", out var runEl) &&
                            runEl.TryGetProperty("toolCalls", out var tc) &&
                            tc.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var call in tc.EnumerateArray())
                            {
                                if (call.TryGetProperty("invocationId", out var inv) &&
                                    string.Equals(inv.GetString(), failedInvocationId, StringComparison.Ordinal))
                                    sawFailedInScan = true;
                            }
                        }
                    }
                }

                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        Assert.That(scanResult.Warning, Is.Null, "Reliable prefix scan must not have trailing partial line warning.");
        Assert.That(scanResult.LastSequence, Is.EqualTo(succeededBatches));
        Assert.That(scannedBatches, Is.EqualTo(succeededBatches));
        Assert.That(scanResult.CapturedLength, Is.EqualTo(bytes));
        Assert.That(sawFailedInScan, Is.False, $"Failed call '{failedInvocationId}' must not appear in scanned JSONL batches.");

        // 2. SessionHistoryCatalog.LoadAsync。
        var cat0 = Stopwatch.GetTimestamp();
        var catalog = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
        var catalogMs = Stopwatch.GetElapsedTime(cat0).TotalMilliseconds;
        TestAssert.NotNull(catalog);
        Assert.That(catalog!.ReliableUpperSequence, Is.EqualTo(succeededBatches));
        Assert.That(catalog.Warning, Is.Null);

        // 3. SessionStoreReader.ReadAsync：逐 Run、逐调用核对全部已成功提交的调用身份与顺序，并确认失败调用未进入。
        var rd0 = Stopwatch.GetTimestamp();
        var restored = await SessionStoreReader.ReadAsync(storeRoot, sessionId, CancellationToken.None);
        var readMs = Stopwatch.GetElapsedTime(rd0).TotalMilliseconds;

        TestAssert.NotNull(restored);
        Assert.That(restored!.Id, Is.EqualTo(sessionId));
        var expectedIdx = 0;
        var restoredTotalCalls = 0;
        for (var r = 0; r < restored.Turns.Count; r++)
        {
            var t = restored.Turns[r];
            Assert.That(t.Id, Is.EqualTo($"turn-{r + 1}"));
            var run = TestAssert.Single(t.Runs);
            Assert.That(run.Id, Is.EqualTo($"run-{r + 1}"));
            var calls = run.ToolCalls ?? [];
            for (var c = 0; c < calls.Count; c++)
            {
                expectedIdx++;
                restoredTotalCalls++;
                var call = calls[c];
                Assert.That(call.InvocationId, Is.EqualTo($"inv-{expectedIdx}"));
                Assert.That(call.CallId, Is.EqualTo($"call-{expectedIdx}"));
                Assert.That(call.ToolName, Is.EqualTo("read_file"));
                Assert.That(call.Capability, Is.EqualTo("filesystem.read"));
                Assert.That(call.SideEffects, Is.False);
                Assert.That(call.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
            }
        }

        Assert.That(restoredTotalCalls, Is.EqualTo(succeededCalls),
                    "Restored tool call count must equal actual succeeded calls.");
        Assert.That(distinctCount, Is.EqualTo(succeededCalls),
                    "Distinct persisted invocations must equal actual succeeded calls.");
        if (!hitTotalLogLimit)
            Assert.That(restored.Turns.Count, Is.EqualTo(runs));
        if (failedInvocationId is not null)
        {
            var allRestoredIds = restored.Turns
                                         .SelectMany(t => t.Runs)
                                         .SelectMany(r => r.ToolCalls ?? [])
                                         .Select(c => c.InvocationId);
            Assert.That(allRestoredIds, Does.Not.Contain(failedInvocationId),
                        $"Failed call '{failedInvocationId}' must not appear in restored session.");
        }

        var stats = ComputeStats(commitTimes);
        var slice = Math.Max(1, commitTimes.Count / 10);
        var first10Mean = commitTimes.Count > 0 ? commitTimes.Take(slice).Average() : 0;
        var last10Mean  = commitTimes.Count > 0 ? commitTimes.Skip(Math.Max(0, commitTimes.Count - slice)).Average() : 0;

        return new MatrixRow(
            mode, runs, callsPerRun, totalCalls, succeededCalls, failedCallOrdinal, succeededBatches,
            runRecords, cumulativeTools, bytes, limitBytes, remainingBytes,
            initialCommitMs, buildMs, copyMs, commitTotalMs, failedCommitMs, unclassifiedMs, writeTotalMs,
            catalogMs, readMs, status, hitTotalLogLimit, exceptionClassification, exceptionReason,
            commitTimes.Count, stats.Median, stats.P95, stats.Max, first10Mean, last10Mean);
    }

    private static (double Median, double Min, double Max, double P95) ComputeStats(List<double> values)
    {
        if (values.Count == 0) return (0, 0, 0, 0);
        var sorted = values.OrderBy(v => v).ToArray();
        var n      = sorted.Length;
        var median = n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
        var p95Idx = Math.Clamp((int)Math.Ceiling(0.95 * n) - 1, 0, n - 1);
        return (median, sorted[0], sorted[^1], sorted[p95Idx]);
    }

    private sealed record MatrixRow(
        string Mode,
        int    Runs,
        int    CallsPerRun,
        int    RequestedCalls,
        int    SucceededCalls,
        int?   FailedCallOrdinal,
        long   SucceededBatches,
        long   RunRecords,
        long   CumulativeEntries,
        long   FileBytes,
        long   LimitBytes,
        long   RemainingBytes,
        double InitialCommitMs,
        double BuildMs,
        double CopyMs,
        double CommitTotalMs,
        double FailedCommitMs,
        double UnclassifiedMs,
        double WriteTotalMs,
        double CatalogMs,
        double ReadMs,
        string Status,
        bool   HitTotalLogLimit,
        string ExceptionClassification,
        string ExceptionReason,
        int    CommitCount,
        double CommitMedianMs,
        double CommitP95Ms,
        double CommitMaxMs,
        double First10MeanMs,
        double Last10MeanMs);

    private static async Task<ExpectedLongRunManifest> GenerateLongRunAsync(
        string storeRoot,
        string sessionId,
        int    processCount,
        int    totalCalls,
        int    notStartedCount,
        int    editCount,
        int    writeCount,
        int    editWriteStartDisplayPos)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 synthetic system prompt."));

        var turn = new SessionTurn("turn-1", "Implement refactor and verify.", FixedUtc);
        var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        var executedCount   = totalCalls - notStartedCount;
        var totalGroup      = processCount + totalCalls;
        var records         = new List<ToolCallRecord>(totalCalls);
        var expectedItems   = new List<ExpectedHistoryEntry>(totalGroup);

        using var writer = new SessionStoreWriter(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);

        var processWritten  = 0;
        var toolsWritten    = 0;
        var editsRemaining  = editCount;
        var writesRemaining = writeCount;

        for (var pos = 1; pos <= totalGroup; pos++)
        {
            var placeEditOrWrite = pos >= editWriteStartDisplayPos &&
                                   (editsRemaining > 0 || writesRemaining > 0) &&
                                   toolsWritten < totalCalls;

            var writeTool = placeEditOrWrite ||
                            (toolsWritten < totalCalls &&
                             (processWritten >= processCount || pos % 2 == 0));

            if (!writeTool)
            {
                processWritten++;
                var text = $"Process step {processWritten}: inspecting module state and dependencies.";
                context.Append(ChatMessage.Assistant(text));
                var item = new SessionHistoryItem
                {
                    Id        = string.Empty,
                    SessionId = sessionId,
                    TurnId    = turn.Id,
                    RunId     = run.Id,
                    Kind      = SessionHistoryKind.Process,
                    Text      = text
                };
                var appended = await writer.AppendRecordsAsync(
                    [new SessionLogRecord(string.Empty, "history",
                        JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem))],
                    CancellationToken.None);
                expectedItems.Add(new ExpectedHistoryEntry(
                    pos, appended[0].Id, sessionId, turn.Id, run.Id,
                    SessionHistoryKind.Process, null, null, null, null, null, null, null, text));
                await writer.CommitAsync(session, context, CancellationToken.None);
                continue;
            }

            toolsWritten++;
            var isNotStarted = toolsWritten > executedCount;
            string toolName;
            if (placeEditOrWrite && editsRemaining > 0)
            {
                toolName = "apply_patch";
                editsRemaining--;
            }
            else if (placeEditOrWrite && writesRemaining > 0)
            {
                toolName = "write_file";
                writesRemaining--;
            }
            else
            {
                toolName = isNotStarted ? "run_shell" : (toolsWritten % 3 == 0 ? "search_text" : "read_file");
            }

            var callId       = $"call-{toolsWritten}";
            var invocationId = $"inv-{toolsWritten}";
            var capability   = ResolveCapability(toolName);
            var isSideEffect = !ToolCapabilities.IsReadOnly(capability);
            var state        = isNotStarted ? ToolCallExecutionState.KnownNotStarted : ToolCallExecutionState.ConfirmedResult;
            var reason       = isNotStarted ? "cancelled before dispatch" : null;
            var stdout       = isNotStarted ? null : $"ok:{toolName}:{toolsWritten}";

            var intentRecord = new ToolCallRecord
            {
                CallId           = callId,
                InvocationId     = invocationId,
                ToolName         = toolName,
                Capability       = capability,
                SideEffects      = isSideEffect,
                Summary          = $"{toolName} #{toolsWritten}",
                NotStartedReason = null,
                State            = isSideEffect ? ToolCallExecutionState.UnknownResult : state
            };
            records.Add(intentRecord);
            run.RecordExecutionIntent(records.ToArray());
            if (isSideEffect)
            {
                // 事务 A：副作用调用必须先以 UnknownResult 经 CommitExecutionIntentAsync 可靠提交执行意图。
                await writer.CommitExecutionIntentAsync(session, context, CancellationToken.None);
            }

            var toolItem = new SessionHistoryItem
            {
                Id               = string.Empty,
                SessionId        = sessionId,
                TurnId           = turn.Id,
                RunId            = run.Id,
                Kind             = SessionHistoryKind.Tool,
                CallId           = callId,
                InvocationId     = invocationId,
                ToolName         = toolName,
                Capability       = capability,
                Summary          = $"{toolName} #{toolsWritten}",
                NotStartedReason = reason,
                State            = state.ToString(),
                Succeeded        = isNotStarted ? null : true,
                Stdout           = stdout
            };

            var toolAppended = await writer.AppendRecordsAsync(
                [new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(toolItem, SessionHistoryJsonContext.Default.SessionHistoryItem))],
                CancellationToken.None);

            // 事务 B：结算内存状态，后续 CommitAsync 写入终态 run 记录。
            intentRecord.State            = state;
            intentRecord.NotStartedReason = reason;
            run.RecordExecutionIntent(records.ToArray());

            expectedItems.Add(new ExpectedHistoryEntry(
                pos, toolAppended[0].Id, sessionId, turn.Id, run.Id,
                SessionHistoryKind.Tool, invocationId, callId, toolName, capability,
                isSideEffect, state.ToString(), reason, stdout));
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        return new ExpectedLongRunManifest(
            sessionId,
            turn.Id,
            run.Id,
            writer.CommitSequence,
            processCount,
            totalCalls,
            executedCount,
            notStartedCount,
            editCount,
            writeCount,
            totalGroup,
            expectedItems);
    }

    private static async Task<ActualPersistedStats> InspectAndReconcileAsync(
        string storeRoot, string sessionId, ExpectedLongRunManifest manifest)
    {
        var path      = Path.Combine(storeRoot, $"{sessionId}.session.jsonl");
        var fileBytes = new FileInfo(path).Length;

        long runRecords      = 0;
        long cumulativeTools = 0;
        var jsonlHistory     = new List<SessionHistoryItem>(manifest.ExpectedTotalGroupRecords);
        var processHistory   = 0;
        var toolHistory      = 0;
        var applyPatch       = 0;
        var writeFile        = 0;
        var editWritePos     = new List<int>();
        var groupPos         = 0;

        // A. 原始 JSONL 中的 history 与 run 统计。
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("records", out var records)) continue;
            foreach (var rec in records.EnumerateArray())
            {
                if (!rec.TryGetProperty("kind", out var kindProp)) continue;
                var kind = kindProp.GetString();
                if (kind == "run")
                {
                    runRecords++;
                    if (rec.TryGetProperty("payload", out var payload) &&
                        payload.TryGetProperty("run", out var runEl)   &&
                        runEl.TryGetProperty("toolCalls", out var tc)  &&
                        tc.ValueKind == JsonValueKind.Array)
                    {
                        cumulativeTools += tc.GetArrayLength();
                    }
                }
                else if (kind == "history")
                {
                    var item = rec.GetProperty("payload")
                                  .Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem);
                    if (item is null) continue;
                    if (item.Kind is SessionHistoryKind.Process or SessionHistoryKind.Tool)
                    {
                        groupPos++;
                        jsonlHistory.Add(item with { Id = rec.GetProperty("id").GetString()! });
                        if (item.Kind == SessionHistoryKind.Process) processHistory++;
                        else
                        {
                            toolHistory++;
                            if (item.ToolName == "apply_patch")
                            {
                                applyPatch++;
                                editWritePos.Add(groupPos);
                            }
                            else if (item.ToolName == "write_file")
                            {
                                writeFile++;
                                editWritePos.Add(groupPos);
                            }
                        }
                    }
                }
            }
        }

        // B. SessionHistoryCatalog 分页读取结果。
        var catalogStarted = Stopwatch.GetTimestamp();
        var catalog        = await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
        var catalogMs      = Stopwatch.GetElapsedTime(catalogStarted).TotalMilliseconds;

        var catalogHistory = new List<SessionHistoryItem>(manifest.ExpectedTotalGroupRecords);
        SessionHistoryCursor? cursor = null;
        while (true)
        {
            var page = await catalog.ReadPageAsync(200, cursor, CancellationToken.None);
            foreach (var item in page.Items)
            {
                if (item.Kind is SessionHistoryKind.Process or SessionHistoryKind.Tool)
                    catalogHistory.Add(item);
            }
            if (page.NextCursor is null) break;
            cursor = page.NextCursor;
        }

        // C. SessionStoreReader 恢复后的 Run.ToolCalls。
        var readStarted = Stopwatch.GetTimestamp();
        var restored    = await SessionStoreReader.ReadAsync(storeRoot, sessionId, CancellationToken.None);
        var readMs      = Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds;

        TestAssert.NotNull(restored);
        Assert.That(restored!.Id, Is.EqualTo(manifest.SessionId));
        var restoredTurn = TestAssert.Single(restored.Turns);
        Assert.That(restoredTurn.Id, Is.EqualTo(manifest.TurnId));
        var restoredRun  = TestAssert.Single(restoredTurn.Runs);
        Assert.That(restoredRun.Id, Is.EqualTo(manifest.RunId));
        var restoredCalls = restoredRun.ToolCalls ?? [];

        // 三方逐条对账：预期清单 vs A (JSONL) vs B (Catalog) vs C (恢复后 Run.ToolCalls)。
        Assert.That(jsonlHistory.Count, Is.EqualTo(manifest.Entries.Count), "JSONL history count mismatch.");
        Assert.That(catalogHistory.Count, Is.EqualTo(manifest.Entries.Count), "Catalog history count mismatch.");

        var expectedTools = new Dictionary<string, ExpectedHistoryEntry>(StringComparer.Ordinal);
        for (var i = 0; i < manifest.Entries.Count; i++)
        {
            var expected = manifest.Entries[i];
            AssertHistoryEntryMatches(expected, jsonlHistory[i], "JSONL");
            AssertHistoryEntryMatches(expected, catalogHistory[i], "Catalog");
            if (expected.Kind == SessionHistoryKind.Tool)
                expectedTools.Add(expected.InvocationId!, expected);
        }

        Assert.That(restoredCalls.Count, Is.EqualTo(expectedTools.Count), "Restored Run.ToolCalls count mismatch.");
        var seenInvocations     = new HashSet<string>(StringComparer.Ordinal);
        var confirmed           = 0;
        var notStarted          = 0;
        var unknown             = 0;
        var executedReadOnly    = 0;
        var executedSideEffect  = 0;
        var notStartedShell     = 0;

        foreach (var call in restoredCalls)
        {
            Assert.That(call.InvocationId, Is.Not.Null.And.Not.Empty);
            Assert.That(seenInvocations.Add(call.InvocationId!), Is.True, $"Duplicate invocation '{call.InvocationId}'.");
            Assert.That(expectedTools.TryGetValue(call.InvocationId!, out var expected), Is.True,
                        $"Unexpected invocation '{call.InvocationId}'.");
            Assert.That(call.CallId, Is.EqualTo(expected!.CallId));
            Assert.That(call.ToolName, Is.EqualTo(expected.ToolName));
            Assert.That(call.Capability, Is.EqualTo(expected.Capability));
            Assert.That(call.SideEffects, Is.EqualTo(expected.SideEffects!.Value));
            Assert.That(call.State, Is.EqualTo(expected.State));
            Assert.That(call.NotStartedReason, Is.EqualTo(expected.NotStartedReason));

            if (call.State == nameof(ToolCallExecutionState.ConfirmedResult))
            {
                confirmed++;
                if (call.SideEffects) executedSideEffect++;
                else executedReadOnly++;
            }
            else if (call.State == nameof(ToolCallExecutionState.KnownNotStarted))
            {
                notStarted++;
                if (call.ToolName == "run_shell") notStartedShell++;
            }
            else if (call.State == nameof(ToolCallExecutionState.UnknownResult))
            {
                unknown++;
            }
        }

        return new ActualPersistedStats(
            fileBytes,
            runRecords,
            cumulativeTools,
            seenInvocations.Count,
            processHistory,
            toolHistory,
            processHistory + toolHistory,
            confirmed,
            notStarted,
            unknown,
            executedReadOnly,
            executedSideEffect,
            notStartedShell,
            applyPatch,
            writeFile,
            editWritePos,
            catalogHistory.Count,
            catalogMs,
            readMs);
    }

    private static void AssertHistoryEntryMatches(
        ExpectedHistoryEntry expected, SessionHistoryItem actual, string source)
    {
        Assert.That(actual.Id, Is.EqualTo(expected.Id), $"{source} id mismatch at pos {expected.DisplayPosition}.");
        Assert.That(actual.SessionId, Is.EqualTo(expected.SessionId), $"{source} sessionId mismatch.");
        Assert.That(actual.TurnId, Is.EqualTo(expected.TurnId), $"{source} turnId mismatch.");
        Assert.That(actual.RunId, Is.EqualTo(expected.RunId), $"{source} runId mismatch.");
        Assert.That(actual.Kind, Is.EqualTo(expected.Kind), $"{source} kind mismatch.");
        if (expected.Kind == SessionHistoryKind.Process)
        {
            Assert.That(actual.Text, Is.EqualTo(expected.TextOrStdout), $"{source} process text mismatch.");
            return;
        }

        Assert.That(actual.InvocationId, Is.EqualTo(expected.InvocationId), $"{source} invocationId mismatch.");
        Assert.That(actual.CallId, Is.EqualTo(expected.CallId), $"{source} callId mismatch.");
        Assert.That(actual.ToolName, Is.EqualTo(expected.ToolName), $"{source} toolName mismatch.");
        Assert.That(actual.Capability, Is.EqualTo(expected.Capability), $"{source} capability mismatch.");
        Assert.That(actual.State, Is.EqualTo(expected.State), $"{source} state mismatch.");
        Assert.That(actual.NotStartedReason, Is.EqualTo(expected.NotStartedReason), $"{source} notStartedReason mismatch.");
        Assert.That(actual.Stdout, Is.EqualTo(expected.TextOrStdout), $"{source} stdout mismatch.");
    }

    private static async Task<GrowthRow> MeasureSingleRunAsync(int callCount)
    {
        using var dir = new TestTempDir();
        var storeRoot = Path.Combine(dir.Root, "sessions");
        var sessionId = $"{callCount:x32}";
        var session   = new ChatSession(sessionId, dir.Root, Model, FixedUtc);
        var context   = new ConversationContext();
        context.Append(ChatMessage.System("R0 benchmark system prompt."));

        var turn    = new SessionTurn("turn-1", "Run benchmark.", FixedUtc);
        var run     = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);
        var records = new List<ToolCallRecord>(callCount);

        string snapshotPath;
        long   commits;
        double writeMs;
        using (var writer = new SessionStoreWriter(storeRoot, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);

            var writeStarted = Stopwatch.GetTimestamp();
            for (var i = 0; i < callCount; i++)
            {
                records.Add(CreateReadOnlyCallRecord(i + 1));
                run.RecordExecutionIntent(records.ToArray());
                await writer.CommitAsync(session, context, CancellationToken.None);
            }

            writeMs      = Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds;
            snapshotPath = writer.SnapshotPath;
            commits      = writer.CommitSequence;
        }

        var (bytes, runRecords, cumulativeTools, distinctCount) = InspectRunStats(snapshotPath);

        var catalogStarted = Stopwatch.GetTimestamp();
        await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
        var catalogMs = Stopwatch.GetElapsedTime(catalogStarted).TotalMilliseconds;

        var readStarted = Stopwatch.GetTimestamp();
        var restored    = await SessionStoreReader.ReadAsync(storeRoot, sessionId, CancellationToken.None);
        var readMs      = Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds;

        TestAssert.NotNull(restored);
        var restoredRun   = TestAssert.Single(TestAssert.Single(restored!.Turns).Runs);
        var restoredCalls = restoredRun.ToolCalls ?? [];
        Assert.That(restoredCalls.Count, Is.EqualTo(callCount));
        Assert.That(restoredCalls.All(c => c.Capability == "filesystem.read" && !c.SideEffects), Is.True);

        return new GrowthRow("SingleRun", 1, callCount, commits, runRecords,
                             cumulativeTools, distinctCount, bytes, writeMs, catalogMs, readMs);
    }

    private static async Task<GrowthRow> MeasureMultiRunAsync(int totalCalls, int runs)
    {
        using var dir = new TestTempDir();
        var storeRoot   = Path.Combine(dir.Root, "sessions");
        var sessionId   = $"1{runs:x7}{totalCalls:x24}";
        var session     = new ChatSession(sessionId, dir.Root, Model, FixedUtc);
        var context     = new ConversationContext();
        context.Append(ChatMessage.System("R0 multi-run benchmark system prompt."));

        var callsPerRun = totalCalls / runs;
        string snapshotPath;
        long   commits;
        double writeMs;
        using (var writer = new SessionStoreWriter(storeRoot, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);

            var writeStarted = Stopwatch.GetTimestamp();
            var idx = 0;
            for (var r = 0; r < runs; r++)
            {
                var turn    = new SessionTurn($"turn-{r + 1}", $"Run {r + 1}", FixedUtc);
                var run     = new SessionRun($"run-{r + 1}", sessionId, turn.Id, FixedUtc);
                session.AddTurn(turn);
                turn.AddRun(run);
                var records = new List<ToolCallRecord>(callsPerRun);

                for (var c = 0; c < callsPerRun; c++)
                {
                    idx++;
                    records.Add(CreateReadOnlyCallRecord(idx));
                    run.RecordExecutionIntent(records.ToArray());
                    await writer.CommitAsync(session, context, CancellationToken.None);
                }
            }

            writeMs      = Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds;
            snapshotPath = writer.SnapshotPath;
            commits      = writer.CommitSequence;
        }

        var (bytes, runRecords, cumulativeTools, distinctCount) = InspectRunStats(snapshotPath);

        var catalogStarted = Stopwatch.GetTimestamp();
        await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None);
        var catalogMs = Stopwatch.GetElapsedTime(catalogStarted).TotalMilliseconds;

        var readStarted = Stopwatch.GetTimestamp();
        var restored    = await SessionStoreReader.ReadAsync(storeRoot, sessionId, CancellationToken.None);
        var readMs      = Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds;

        TestAssert.NotNull(restored);
        Assert.That(restored!.Turns.Count, Is.EqualTo(runs));
        var restoredInvocations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in restored.Turns)
        {
            var r = TestAssert.Single(t.Runs);
            var calls = r.ToolCalls ?? [];
            Assert.That(calls.Count, Is.EqualTo(callsPerRun));
            foreach (var call in calls)
            {
                Assert.That(call.Capability, Is.EqualTo("filesystem.read"));
                Assert.That(call.SideEffects, Is.False);
                Assert.That(restoredInvocations.Add(call.InvocationId!), Is.True);
            }
        }

        Assert.That(restoredInvocations.Count, Is.EqualTo(totalCalls));

        return new GrowthRow("MultiRun", runs, totalCalls, commits, runRecords,
                             cumulativeTools, distinctCount, bytes, writeMs, catalogMs, readMs);
    }

    private static (long Bytes, long RunRecords, long CumulativeTools, int DistinctInvocations) InspectRunStats(string path)
    {
        var fileBytes = new FileInfo(path).Length;
        long runRecords = 0;
        long cumulativeTools = 0;
        var distinct = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("records", out var records)) continue;
            foreach (var rec in records.EnumerateArray())
            {
                if (!rec.TryGetProperty("kind", out var kindProp) || kindProp.GetString() != "run") continue;
                runRecords++;
                if (rec.TryGetProperty("payload", out var payload) &&
                    payload.TryGetProperty("run", out var runEl)   &&
                    runEl.TryGetProperty("toolCalls", out var tc)  &&
                    tc.ValueKind == JsonValueKind.Array)
                {
                    cumulativeTools += tc.GetArrayLength();
                    foreach (var call in tc.EnumerateArray())
                    {
                        if (call.TryGetProperty("invocationId", out var inv) && inv.ValueKind == JsonValueKind.String)
                            distinct.Add(inv.GetString()!);
                    }
                }
            }
        }

        return (fileBytes, runRecords, cumulativeTools, distinct.Count);
    }

    private sealed record ExpectedHistoryEntry(
        int     DisplayPosition,
        string  Id,
        string  SessionId,
        string  TurnId,
        string  RunId,
        string  Kind,
        string? InvocationId,
        string? CallId,
        string? ToolName,
        string? Capability,
        bool?   SideEffects,
        string? State,
        string? NotStartedReason,
        string? TextOrStdout);

    private sealed record ExpectedLongRunManifest(
        string                              SessionId,
        string                              TurnId,
        string                              RunId,
        long                                CommitSequence,
        int                                 ExpectedProcessCount,
        int                                 ExpectedToolCount,
        int                                 ExpectedExecutedCount,
        int                                 ExpectedNotStartedCount,
        int                                 ExpectedEditCount,
        int                                 ExpectedWriteCount,
        int                                 ExpectedTotalGroupRecords,
        IReadOnlyList<ExpectedHistoryEntry> Entries);

    private sealed record ActualPersistedStats(
        long      JsonlBytes,
        long      RunRecords,
        long      CumulativeToolEntries,
        int       RestoredDistinctInvocations,
        int       ProcessHistoryCount,
        int       ToolHistoryCount,
        int       TotalProcessGroupRecords,
        int       RestoredConfirmedCount,
        int       RestoredNotStartedCount,
        int       RestoredUnknownCount,
        int       RestoredExecutedReadOnlyCount,
        int       RestoredExecutedSideEffectCount,
        int       RestoredNotStartedShellCount,
        int       ApplyPatchCount,
        int       WriteFileCount,
        List<int> EditAndWriteDisplayPositions,
        int       CatalogReadableCount,
        double    CatalogMs,
        double    ReadMs);

    private sealed record GrowthRow(
        string Mode,
        int    Runs,
        int    ExpectedCalls,
        long   Commits,
        long   RunRecords,
        long   CumulativeToolEntries,
        int    ActualDistinctInvocations,
        long   JsonlBytes,
        double WriteMs,
        double CatalogMs,
        double ReadMs);
}
