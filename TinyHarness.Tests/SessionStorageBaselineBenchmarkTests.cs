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
    public void TotalLogSizeLimitClassifier_DistinguishesLogLimitFromOtherErrors()
    {
        var logLimit = new SessionStoreException(
            $"Session log would exceed {SessionLogFormat.MaxLogBytes:N0} bytes; no data was appended.");
        var batchLimit = new SessionStoreException(
            $"Session batch exceeds {SessionLogFormat.MaxSnapshotBytes:N0} bytes; no data was appended.");
        var wrappedLogLimit = new SessionStoreException(logLimit.Message, new IOException("disk full"));
        var unrelatedStore = new SessionStoreException("Session 'abc' is already open by another writer.");
        var ioError = new IOException("I/O error");

        Assert.That(IsTotalLogSizeLimitException(logLimit), Is.True);
        Assert.That(IsTotalLogSizeLimitException(batchLimit), Is.False);
        Assert.That(IsTotalLogSizeLimitException(wrappedLogLimit), Is.False);
        Assert.That(IsTotalLogSizeLimitException(unrelatedStore), Is.False);
        Assert.That(IsTotalLogSizeLimitException(ioError), Is.False);
    }


    private static bool IsTotalLogSizeLimitException(Exception ex)
    {
        if (ex is not SessionStoreException sse) return false;
        if (sse.InnerException is not null) return false;
        var expectedMessage = $"Session log would exceed {SessionLogFormat.MaxLogBytes:N0} bytes; no data was appended.";
        return string.Equals(sse.Message, expectedMessage, StringComparison.Ordinal);
    }

    private static async Task<long> GenerateReadOnlySessionAsync(string storeRoot, string sessionId, int runs, int callsPerRun)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 benchmark system prompt."));
        using var writer = new LegacyJsonlFixture(storeRoot, sessionId);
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

        using var writer = new LegacyJsonlFixture(storeRoot, sessionId);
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
        TestAssert.NotNull(catalog);

        var catalogHistory = new List<SessionHistoryItem>(manifest.ExpectedTotalGroupRecords);
        SessionHistoryCursor? cursor = null;
        while (true)
        {
            var page = await catalog!.ReadPageAsync(200, cursor, CancellationToken.None);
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
        using (var writer = new LegacyJsonlFixture(storeRoot, sessionId))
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
        using (var writer = new LegacyJsonlFixture(storeRoot, sessionId))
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
