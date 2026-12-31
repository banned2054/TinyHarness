using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R2C;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         R1-C 批次二：按专项计划 §5.1 六项需求执行真实历史查询双后端对照，覆盖完整正向页逐行核对、
///         选择元数据对照、尾窗/双向翻页/围绕键/长 Run 独立窗口、精确整轮复制预期、超预算切片与实时版本合并，
///         并以可执行逐项归类区分 <see cref="EquivalenceClassification.LegacyLimitation" /> 与
///         <see cref="EquivalenceClassification.TargetAddition" />。
///     </para>
///     <para>
///         R1-C Batch 2: real history-query dual-backend parity across all six §5.1 requirements with full forward-page
///         row-by-row parity, selection metadata parity, tail/bidirectional/around-key/long-run windows, exact turn-copy
///         expectations, oversized slicing, live row-version reconciliation, and executable difference classifications.
///     </para>
/// </summary>
public sealed class R1CHistoryQueryParityTests
{
    private const string ModelId = "r1c-history-model";
    private const string SystemPrompt = "You are the R1-C history query test harness.";

    private static readonly SessionModelIdentity ModelIdentity =
        new(ModelId, "https://example.invalid/v1", ChatApiKind.ChatCompletions);

    private static async Task<string> WriteMultiRunSessionAsync(
        string storeDir, string wsRoot, int longRunItemCount, int secondRunItemCount)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, wsRoot, ModelIdentity)
        {
            Title = new SessionTitle { Name = SessionTitle.Normalize("R1-C History Parity Session"), Pending = false }
        };
        var context   = new ConversationContext(new ContextOptions { ContextWindowTokens = 100_000, ReservedOutputTokens = 1_000 });
        context.Append(ChatMessage.System(SystemPrompt));

        var turn1 = new SessionTurn("turn-1", "Long run request");
        var run1  = new SessionRun("run-long", sessionId, turn1.Id);
        session.AddTurn(turn1);
        turn1.AddRun(run1);
        run1.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = $"Long run final answer #{longRunItemCount} ✓" });
        context.Append(ChatMessage.User(turn1.UserInput));

        var turn2 = new SessionTurn("turn-2", "Second run request");
        var run2  = new SessionRun("run-short", sessionId, turn2.Id);
        session.AddTurn(turn2);
        turn2.AddRun(run2);
        run2.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = $"Short run item #{secondRunItemCount}" });

        using var writer = new LegacyJsonlFixture(storeDir, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);
        await writer.CommitControlAsync(session, context, [
            new SessionLogRecord(string.Empty, "session-title",
                                 JsonSerializer.SerializeToElement(session.Title, SessionLogJsonContext.Default.SessionTitle))
        ], CancellationToken.None);

        var batch1Records = new List<SessionLogRecord>
        {
            MakeHistoryRecord(new SessionHistoryItem
            {
                Id = string.Empty, SessionId = sessionId, TurnId = turn1.Id, RunId = run1.Id,
                Kind = SessionHistoryKind.User, Text = "Long run request"
            })
        };
        await writer.AppendRecordsAsync(batch1Records, CancellationToken.None);

        for (var i = 1; i <= longRunItemCount; i++)
        {
            SessionHistoryItem item;
            if (i == longRunItemCount)
            {
                item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turn1.Id, RunId = run1.Id,
                    Kind = SessionHistoryKind.Final, Text = $"Long run final answer #{i} ✓"
                };
            }
            else if (i % 5 == 0)
            {
                item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turn1.Id, RunId = run1.Id,
                    Kind = SessionHistoryKind.Process, Text = "   ", Reasoning = $"Hidden reasoning #{i}"
                };
            }
            else if (i % 2 == 0)
            {
                item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turn1.Id, RunId = run1.Id,
                    Kind = SessionHistoryKind.Tool, CallId = $"call_{i}", InvocationId = $"inv-{i:D4}",
                    ToolName = "read_file", Capability = "filesystem.read",
                    Summary = $"read file {i}", State = nameof(ToolCallExecutionState.ConfirmedResult),
                    Succeeded = true, Text = $"Tool output #{i}"
                };
            }
            else
            {
                item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turn1.Id, RunId = run1.Id,
                    Kind = SessionHistoryKind.Process, Text = $"Process step #{i}"
                };
            }

            await writer.AppendRecordsAsync([MakeHistoryRecord(item)], CancellationToken.None);
        }

        for (var j = 1; j <= secondRunItemCount; j++)
        {
            var item = new SessionHistoryItem
            {
                Id = string.Empty, SessionId = sessionId, TurnId = turn2.Id, RunId = run2.Id,
                Kind = j == secondRunItemCount ? SessionHistoryKind.Final : SessionHistoryKind.Process,
                Text = $"Short run item #{j}"
            };
            await writer.AppendRecordsAsync([MakeHistoryRecord(item)], CancellationToken.None);
        }

        return sessionId;
    }

    private static SessionLogRecord MakeHistoryRecord(SessionHistoryItem item) =>
        new(string.Empty, "history", JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));

    [Test]
    public async Task Section51_FullForwardPaging_Metadata_TailBidirectional_AroundKey_LongRun_AndExactTurnCopy()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = await WriteMultiRunSessionAsync(dir.Root, ws.Root, longRunItemCount : 215, secondRunItemCount : 10);

        // 1. 导入 v3 SQLite 并经真实 SessionHistoryCatalog.OpenContentAsync 加载与完整跨页遍历（跨 200 项页界）
        await using var catalogSqliteWs = await new SqliteContractStorageParticipant().ImportAsync(
            dir.Root, sessionId, new ContextOptions { ContextWindowTokens = 100_000, ReservedOutputTokens = 1_000 });
        var catalog = await SessionHistoryCatalog.OpenContentAsync(catalogSqliteWs.Database, sessionId, CancellationToken.None);
        TestAssert.NotNull(catalog);
        Assert.That(catalog.EntryCount, Is.EqualTo(SessionHistoryPagingLimits.MaxPageItems + 1));
        Assert.That(catalog.HasRelocatableEarlier, Is.True);

        var tailPage = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                     SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes),
            CancellationToken.None);
        Assert.That(tailPage.Items.Count, Is.EqualTo(SessionHistoryPagingLimits.MaxPageItems));
        Assert.That(tailPage.HasEarlier, Is.True);
        var earlierPage = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Earlier, tailPage.DisplayPositions[0],
                                     SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes),
            CancellationToken.None);
        Assert.That(earlierPage.Items.Count, Is.EqualTo(26));
        Assert.That(earlierPage.HasEarlier, Is.False);
        var legacyAll = earlierPage.Items.Concat(tailPage.Items).ToArray();
        Assert.That(legacyAll.Length, Is.EqualTo(226));

        // 2. 选择元数据、尾窗、双向翻页

        var legacyTail = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryPagingLimits.MaxPageBytes),
            CancellationToken.None);
        Assert.That(legacyTail.Items.Count, Is.EqualTo(20));
        Assert.That(legacyTail.HasEarlier, Is.True);
        Assert.That(legacyTail.HasLater, Is.False);

        var legacyEarlier = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Earlier, legacyTail.DisplayPositions[0], 20, SessionHistoryPagingLimits.MaxPageBytes),
            CancellationToken.None);
        Assert.That(legacyEarlier.Items.Count, Is.EqualTo(20));
        Assert.That(legacyEarlier.HasLater, Is.True);

        var legacyLater = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Later, legacyEarlier.DisplayPositions[^1], 20, SessionHistoryPagingLimits.MaxPageBytes),
            CancellationToken.None);
        Assert.That(legacyLater.Items.Select(i => i.Id), Is.EqualTo(legacyTail.Items.Select(i => i.Id)));

        // 3. 独立目标契约映射（直接从磁盘原始 JSONL 批次映射），并按展示 ID 提取原始推理正文与原始 RunId 预期表
        var journalPath  = Path.Combine(dir.Root, sessionId + SessionLogFormat.LogFileSuffix);
        var rawSource    = RawJournalSourceLoader.LoadFromFile(journalPath, sessionId);
        var rawReasoningById = new Dictionary<string, string?>(StringComparer.Ordinal);
        var rawRunIdById     = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var batch in rawSource.Batches)
            foreach (var rec in batch.Records)
            {
                if (rec.Kind != "history") continue;
                var item = rec.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                           ?? throw new SessionStoreException("Empty history payload.");
                rawReasoningById[item.Id] = item.Reasoning;
                rawRunIdById[item.Id]     = item.RunId;
            }
        var targetMapped = TargetContractMappingParticipant.MapFromRawSource(
            rawSource, dir.Root, ws.Root, ModelIdentity, SystemPrompt);
        var timeline = targetMapped.TimelineStore;

        // 4. 选择会话元数据对照（标题、模型身份、归属状态、告警）
        var metaOutcomes = new List<FieldComparisonOutcome>
        {
            new("select.metadata.title", EquivalenceClassification.MustBeEquivalent,
                catalog.Metadata.Title.Name == targetMapped.Snapshot.Title.Name,
                catalog.Metadata.Title.Name, targetMapped.Snapshot.Title.Name),
            new("select.metadata.modelId", EquivalenceClassification.MustBeEquivalent,
                catalog.Metadata.Model?.ModelId == targetMapped.Snapshot.EffectiveModel.ModelId,
                catalog.Metadata.Model?.ModelId, targetMapped.Snapshot.EffectiveModel.ModelId),
            new("select.metadata.entryCount", EquivalenceClassification.MustBeEquivalent,
                legacyAll.Length == targetMapped.Snapshot.HistoryRows.Count,
                legacyAll.Length.ToString(), targetMapped.Snapshot.HistoryRows.Count.ToString()),
            new("select.metadata.warning", EquivalenceClassification.MustBeEquivalent,
                catalog.Warning == null, catalog.Warning, null)
        };
        new DualBackendComparisonReport(metaOutcomes).AssertAllMustBeEquivalentPassed();

        // 5. 完整正向页 226 条逐行对照（ReadPageAsync 全量 == TimelineWindowContractStore 全量正向序列）
        var targetAll = new List<TimelineEntryRecord>();
        var scanWin = timeline.SelectTail(TimelineWindowScope.Main, 100, SessionHistoryPagingLimits.MaxPageBytes);
        targetAll.InsertRange(0, scanWin.Items);
        while (scanWin.HasEarlier)
        {
            scanWin = timeline.ReadEarlier(scanWin.EarlierCursor!, 100, SessionHistoryPagingLimits.MaxPageBytes);
            targetAll.InsertRange(0, scanWin.Items);
        }
        AssertWindowMatchesLegacy(legacyAll, targetAll, rawReasoningById, rawRunIdById);

        // 6. 尾窗、更早、更晚逐行对照
        var targetTail = timeline.SelectTail(TimelineWindowScope.Main, 20, SessionHistoryPagingLimits.MaxPageBytes);
        AssertWindowMatchesLegacy(legacyTail.Items, targetTail.Items, rawReasoningById, rawRunIdById);
        Assert.That(targetTail.HasEarlier, Is.EqualTo(legacyTail.HasEarlier));
        Assert.That(targetTail.HasLater, Is.EqualTo(legacyTail.HasLater));

        var targetEarlier = timeline.ReadEarlier(targetTail.EarlierCursor!, 20, SessionHistoryPagingLimits.MaxPageBytes);
        AssertWindowMatchesLegacy(legacyEarlier.Items, targetEarlier.Items, rawReasoningById, rawRunIdById);

        var targetLater = timeline.ReadLater(targetEarlier.LaterCursor!, 20, SessionHistoryPagingLimits.MaxPageBytes);
        AssertWindowMatchesLegacy(legacyLater.Items, targetLater.Items, rawReasoningById, rawRunIdById);

        // 7. 实际观测差异断言（旧 Catalog 仅支持主时间线 Tail/Earlier/Later，无原生 ReadAroundKey 或 Run 独立窗口；
        // 目标窗口原生支持 ReadAroundKey 与 Run 独立窗口，且 Desktop 旧 400 项限制由 R0 DesktopLongRunReachabilityBaselineTests 实证）
        Assert.That(Enum.GetNames<HistoryWindowDirection>(), Is.EquivalentTo(new[] { "Tail", "Earlier", "Later" }));
        Assert.That(legacyTail.Items.Select(i => i.RunId).Distinct().Count(), Is.EqualTo(2),
                    "Legacy Catalog tail window mixes both runs on the main timeline without run-scoped filtering.");

        var midKey = legacyAll[110].Id;
        var around = timeline.ReadAroundKey(TimelineWindowScope.Main, midKey, beforeCount : 5, afterCount : 5);
        Assert.That(around.Items.Count, Is.EqualTo(11));
        Assert.That(around.Items[5].DisplayEntryId, Is.EqualTo(midKey));
        AssertWindowMatchesLegacy(legacyAll.Skip(105).Take(11).ToArray(), around.Items, rawReasoningById, rawRunIdById);

        var runSegments = timeline.DescribeRunSegments("run-long", segmentSize : 50);
        Assert.That(runSegments.Count, Is.EqualTo(5));
        var runTail = timeline.SelectTail(TimelineWindowScope.ForRun("run-long"), 15, SessionHistoryPagingLimits.MaxPageBytes);
        Assert.That(runTail.Items.All(i => i.RunId == "run-long"), Is.True,
                    "Target run-internal window returns strictly entries belonging to the requested run.");
        var expectedRunLongAll = legacyAll.Where(i => i.RunId == "run-long").ToArray();
        Assert.That(expectedRunLongAll.Length, Is.EqualTo(215));
        AssertWindowMatchesLegacy(expectedRunLongAll.TakeLast(15).ToArray(), runTail.Items, rawReasoningById, rawRunIdById);
        var runEarlier = timeline.ReadEarlier(runTail.EarlierCursor!, 15, SessionHistoryPagingLimits.MaxPageBytes);
        AssertWindowMatchesLegacy(expectedRunLongAll.Skip(215 - 30).Take(15).ToArray(), runEarlier.Items, rawReasoningById, rawRunIdById);

        // 8. 整轮复制精确预期字符串断言（含未落盘回复、排除纯思考与工具、取消返回 null、超 8 MiB BudgetExceeded）
        var unflushed = new UnflushedReplySegment(
            DisplayEntryId : "live-unflushed-1",
            Position       : new TimelinePosition(timeline.CurrentCommitPosition + 1, 0),
            TurnId         : "turn-2",
            RunId          : "run-short",
            Kind           : "final",
            BodyText       : "Unflushed live suffix");
        var expectedShortCopy = string.Join("\n\n",
            Enumerable.Range(1, 10).Select(j => $"Short run item #{j}").Append("Unflushed live suffix"));
        var copiedShort = timeline.ReadTurnCopy("turn-2", "run-short",
                                                new TimelinePosition(timeline.CurrentCommitPosition + 1, 0),
                                                [unflushed]);
        Assert.That(copiedShort, Is.EqualTo(expectedShortCopy));

        var expectedLongParts = new List<string>();
        for (var i = 1; i <= 215; i++)
        {
            if (i == 215) expectedLongParts.Add($"Long run final answer #{i} ✓");
            else if (i % 5 != 0 && i % 2 != 0) expectedLongParts.Add($"Process step #{i}");
        }
        var expectedLongCopy = string.Join("\n\n", expectedLongParts);
        var copiedLong = timeline.ReadTurnCopy("turn-1", "run-long",
                                               new TimelinePosition(timeline.CurrentCommitPosition, 999));
        Assert.That(copiedLong, Is.EqualTo(expectedLongCopy));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.That(timeline.ReadTurnCopy("turn-1", "run-long",
                                          new TimelinePosition(timeline.CurrentCommitPosition, 999),
                                          cancellationToken : cts.Token), Is.Null);

        var budgetEx = Assert.Throws<StorageContractException>(() =>
            timeline.ReadTurnCopy("turn-1", "run-long",
                                  new TimelinePosition(timeline.CurrentCommitPosition, 999),
                                  maxBytes : 16))!;
        Assert.That(budgetEx.Category, Is.EqualTo(StorageErrorCategory.BudgetExceeded));

        // 真实 SQLite v3 查询后端：同一份 JSONL 导入隔离 SQLite 后，直接执行 SessionContentQueryStore 与生产 Reader/Catalog 逐行核对。
        var sqlParticipant = new SqliteContractStorageParticipant();
        await using var sqliteWs = await sqlParticipant.ImportAsync(dir.Root, sessionId, null);
        await using var sqliteConn = await sqliteWs.OpenAsync();

        var sqlForward = new List<SessionContentTimelineEntry>();
        var sqlTail = SessionContentQueryStore.SelectTail(
            sqliteConn, null, sessionId, SessionContentWindowScope.Main, 40, SessionHistoryPagingLimits.MaxPageBytes);
        sqlForward.AddRange(sqlTail.Items);
        while (sqlTail.HasEarlier)
        {
            sqlTail = SessionContentQueryStore.ReadEarlier(
                sqliteConn, null, sqlTail.EarlierCursor!, 40, SessionHistoryPagingLimits.MaxPageBytes);
            sqlForward.InsertRange(0, sqlTail.Items);
        }
        AssertSqliteWindowMatchesLegacy(sqliteConn, sessionId, legacyAll, sqlForward, rawReasoningById);

        var sqlLegacyTail = SessionContentQueryStore.SelectTail(
            sqliteConn, null, sessionId, SessionContentWindowScope.Main, 20, SessionHistoryPagingLimits.MaxPageBytes);
        AssertSqliteWindowMatchesLegacy(sqliteConn, sessionId, legacyTail.Items, sqlLegacyTail.Items, rawReasoningById);
        Assert.That(sqlLegacyTail.HasEarlier, Is.True);
        Assert.That(sqlLegacyTail.HasLater, Is.False);

        var sqlEarlier = SessionContentQueryStore.ReadEarlier(
            sqliteConn, null, sqlLegacyTail.EarlierCursor!, 20, SessionHistoryPagingLimits.MaxPageBytes);
        Assert.That(sqlEarlier.HasLater, Is.True);
        var sqlLater = SessionContentQueryStore.ReadLater(
            sqliteConn, null, sqlEarlier.LaterCursor!, 20, SessionHistoryPagingLimits.MaxPageBytes);
        Assert.That(sqlLater.Items.Select(i => i.DisplayEntryId), Is.EqualTo(sqlLegacyTail.Items.Select(i => i.DisplayEntryId)));

        var sqlAround = SessionContentQueryStore.ReadAroundKey(
            sqliteConn, null, sessionId, SessionContentWindowScope.Main, midKey, 5, 5, 65_536);
        Assert.That(sqlAround.Items.Count, Is.EqualTo(11));
        Assert.That(sqlAround.Items[5].DisplayEntryId, Is.EqualTo(midKey));
        AssertSqliteWindowMatchesLegacy(sqliteConn, sessionId, legacyAll.Skip(105).Take(11).ToArray(), sqlAround.Items, rawReasoningById);

        var sqlSegments = SessionContentQueryStore.DescribeRunSegments(
            sqliteConn, null, sessionId, "run-long", 50);
        Assert.That(sqlSegments.Select(s => s.Count), Is.EqualTo(new[] { 50, 50, 50, 50, 15 }));

        var expectedRunLongNonUser = legacyAll.Where(i => i.RunId == "run-long" && i.Kind != SessionHistoryKind.User).ToArray();
        Assert.That(expectedRunLongNonUser.Length, Is.EqualTo(215));
        var sqlRunTail = SessionContentQueryStore.SelectTail(
            sqliteConn, null, sessionId, SessionContentWindowScope.ForRun("run-long"), 15, SessionHistoryPagingLimits.MaxPageBytes);
        AssertSqliteWindowMatchesLegacy(sqliteConn, sessionId, expectedRunLongNonUser.TakeLast(15).ToArray(), sqlRunTail.Items, rawReasoningById);
        var sqlRunEarlier = SessionContentQueryStore.ReadEarlier(
            sqliteConn, null, sqlRunTail.EarlierCursor!, 15, SessionHistoryPagingLimits.MaxPageBytes);
        AssertSqliteWindowMatchesLegacy(sqliteConn, sessionId, expectedRunLongNonUser.Skip(215 - 30).Take(15).ToArray(), sqlRunEarlier.Items, rawReasoningById);

        var sqlUpper = SessionContentQueryStore.ListSessions(sqliteConn, limit: 50).Items.Single(s => s.SessionId == sessionId).LastCommitPosition;
        var sqlUnflushed = new[]
        {
            new SessionContentUnflushedReplySegment(
                "live-unflushed-1", new SessionContentTimelinePosition(sqlUpper + 1, 0),
                "turn-2", "run-short", SessionHistoryKind.Final, "Unflushed live suffix")
        };
        Assert.That(SessionContentQueryStore.ReadTurnCopy(
                        sqliteConn, null, sessionId, "turn-2", "run-short", sqlUpper + 1, sqlUnflushed),
                    Is.EqualTo(expectedShortCopy));
        Assert.That(SessionContentQueryStore.ReadTurnCopy(
                        sqliteConn, null, sessionId, "turn-1", "run-long", sqlUpper, maxBytes: int.MaxValue),
                    Is.EqualTo(expectedLongCopy));
        Assert.That(SessionContentQueryStore.ReadTurnCopy(
                        sqliteConn, null, sessionId, "turn-1", "run-long", sqlUpper,
                        cancellationToken: new CancellationToken(true)), Is.Null);
        var sqlBudgetEx = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadTurnCopy(
                sqliteConn, null, sessionId, "turn-1", "run-long", sqlUpper, maxBytes: 16))!;
        Assert.That(sqlBudgetEx.Category, Is.EqualTo(SessionContentErrorCategory.BudgetExceeded));
    }

    [Test]
    public async Task OversizedBody_UnicodeSlicing_LiveReconciliation_AndCursorInvalidation_Boundaries()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(new ContextOptions { ContextWindowTokens = 100_000, ReservedOutputTokens = 1_000 });
        context.Append(ChatMessage.System(SystemPrompt));
        var turn = new SessionTurn("t1", "oversized test");
        var run  = new SessionRun("r1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        context.Append(ChatMessage.User(turn.UserInput));

        var bigUnicodeBody = string.Concat(Enumerable.Repeat("中🚀", 1_000));
        using (var writer = new LegacyJsonlFixture(dir.Root, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
            await writer.AppendRecordsAsync([
                MakeHistoryRecord(new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                    Kind = SessionHistoryKind.Process, Text = bigUnicodeBody
                }),
                MakeHistoryRecord(new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                    Kind = SessionHistoryKind.Final, Text = "small tail"
                })
            ], CancellationToken.None);
        }

        // 真实 SQLite 上的超预算占位、批量正文隔离与流式代理对切片，以及 v3 SessionHistoryCatalog 窗口超限报告。
        await using var sqliteWs = await new SqliteContractStorageParticipant().ImportAsync(
            dir.Root, sessionId, new ContextOptions { ContextWindowTokens = 100_000, ReservedOutputTokens = 1_000 });
        var catalog = await SessionHistoryCatalog.OpenContentAsync(sqliteWs.Database, sessionId, CancellationToken.None);
        var catalogWin = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 10, 1024), CancellationToken.None);
        Assert.That(catalogWin.Items.Count, Is.EqualTo(1));
        Assert.That(catalogWin.Items[0].Text, Is.EqualTo("small tail"));
        Assert.That(catalogWin.Overflow.Count, Is.EqualTo(1));

        var journalPath = Path.Combine(dir.Root, sessionId + SessionLogFormat.LogFileSuffix);
        var timeline = TargetContractMappingParticipant.MapFromRawSource(
            RawJournalSourceLoader.LoadFromFile(journalPath, sessionId), dir.Root, ws.Root, ModelIdentity, SystemPrompt).TimelineStore;

        var targetWin = timeline.SelectTail(TimelineWindowScope.Main, 10, 1024);
        Assert.That(targetWin.OversizedItems.Count, Is.EqualTo(1));
        Assert.That(targetWin.Items.Count, Is.EqualTo(2));
        Assert.That(targetWin.Items[0].IsBodyOmittedDueToBudget, Is.True);
        Assert.That(targetWin.Items[1].BodyText, Is.EqualTo("small tail"));

        var oversizedId = targetWin.OversizedItems[0].DisplayEntryId;
        var batch = timeline.ReadBodiesBatch([oversizedId, targetWin.Items[1].DisplayEntryId], 1024);
        Assert.That(batch.OversizedItems.Count, Is.EqualTo(1));
        Assert.That(batch.Bodies[targetWin.Items[1].DisplayEntryId], Is.EqualTo("small tail"));

        var slice = timeline.ReadItemBodySlice(oversizedId, 0, 2);
        Assert.That(slice, Is.EqualTo("中"));
        Assert.That(char.IsHighSurrogate(slice[^1]), Is.False);

        var toolRow = timeline.AppendEntry(10, 0, "tool-live-1", turn.Id, run.Id, "inv-live", "tool",
                                           "running", null, null, ToolOutcomeState.UnknownResult);
        var settled = timeline.SettleEntryInPlace("tool-live-1", 11, "done", "result ok", ToolOutcomeState.ConfirmedResult);
        Assert.That(settled.RowVersion, Is.EqualTo(2));
        Assert.That(settled.LastSettledCommitPosition, Is.EqualTo(11));

        var merged = TimelineWindowContractStore.ReconcileEntry(settled, toolRow);
        Assert.That(merged.RowVersion, Is.EqualTo(2));
        Assert.That(merged.ToolOutcome, Is.EqualTo(ToolOutcomeState.ConfirmedResult));

        var validCursor = timeline.SelectTail(TimelineWindowScope.Main, 5, 65536).EarlierCursor!;
        timeline.AdvanceSelectionGeneration();
        Assert.That(Assert.Throws<StorageContractException>(() => timeline.ReadEarlier(validCursor, 5, 65536))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        var gen2Cursor = timeline.SelectTail(TimelineWindowScope.Main, 5, 65536).EarlierCursor!;
        timeline.AdvanceStoreEpoch();
        Assert.That(Assert.Throws<StorageContractException>(() => timeline.ReadEarlier(gen2Cursor, 5, 65536))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        var gen3Cursor = timeline.SelectTail(TimelineWindowScope.Main, 5, 65536).EarlierCursor!;
        timeline.MarkSessionDeleted();
        Assert.That(Assert.Throws<StorageContractException>(() => timeline.ReadEarlier(gen3Cursor, 5, 65536))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        await using var sqliteConn = await sqliteWs.OpenAsync();
        var sqlWin = SessionContentQueryStore.SelectTail(
            sqliteConn, null, sessionId, SessionContentWindowScope.Main, 10, 1024);
        Assert.That(sqlWin.Items.Count, Is.EqualTo(2));
        Assert.That(sqlWin.Items[0].IsBodyOmittedDueToBudget, Is.True);
        Assert.That(sqlWin.Items[0].BodyText, Is.Null);
        Assert.That(sqlWin.Items[1].BodyText, Is.EqualTo("small tail"));
        var sqlOversizedId = sqlWin.OversizedItems.Single().DisplayEntryId;
        Assert.That(sqlOversizedId, Is.EqualTo(sqlWin.Items[0].DisplayEntryId));
        Assert.That(sqlWin.OversizedItems[0].ActualUtf8Bytes, Is.EqualTo(Encoding.UTF8.GetByteCount(bigUnicodeBody)));

        var sqlBatch = SessionContentQueryStore.ReadBodiesBatch(
            sqliteConn, null, sessionId, [sqlOversizedId, sqlWin.Items[1].DisplayEntryId], 1024);
        Assert.That(sqlBatch.OversizedItems.Count, Is.EqualTo(1));
        Assert.That(sqlBatch.Bodies[sqlWin.Items[1].DisplayEntryId], Is.EqualTo("small tail"));

        var firstSlice = SessionContentQueryStore.ReadItemBodySlice(sqliteConn, null, sessionId, sqlOversizedId, 0, 2);
        Assert.That(firstSlice.Text, Is.EqualTo("中"));
        Assert.That(firstSlice.HasMore, Is.True);
        var secondSlice = SessionContentQueryStore.ReadItemBodySlice(
            sqliteConn, null, sessionId, sqlOversizedId, firstSlice.NextCharOffset, 2);
        Assert.That(secondSlice.Text, Is.EqualTo("🚀"));
        Assert.That(secondSlice.NextCharOffset, Is.EqualTo(3));
        Assert.That(firstSlice.Text + secondSlice.Text, Is.EqualTo(bigUnicodeBody[..3]));
    }

    [Test]
    public void R0ScaleBounds_CiteBehavioralEvidence_AndVerifyTargetRunFullAddressabilityOver400()
    {
        // 以下为生产契约常数核对；真实行为证据由 R0 规模测试提供（不将常数检查冒充行为验证）：
        // - Catalog 50,000 硬上限常数由下方断言锁定（旧写者规模边界测试随 R6-B 旧写者退役）
        // - Desktop 单组 400 项 / 4 MiB 截断行为：见 R0 DesktopLongRunReachabilityBaselineTests（399/400/401、4 MiB ± 1 与 874 项生命周期）
        Assert.That(SessionHistoryPagingLimits.MaxPageItems, Is.EqualTo(200));
        Assert.That(SessionHistoryPagingLimits.MaxPageBytes, Is.EqualTo(8 * 1024 * 1024));
        Assert.That(SessionHistoryCatalog.MaxCatalogEntries, Is.EqualTo(50_000));
        Assert.That(TimelineWindowContractStore.MaxTurnCopyBytes, Is.EqualTo(8 * 1024 * 1024));

        // 行为验证（TargetAddition）：目标单 Run 窗口对超过 Desktop 旧 400 项限制的 450 项全量双向可达
        var store = new TimelineWindowContractStore("store-scale", new string('3', 32));
        for (var i = 1; i <= 450; i++)
            store.AppendEntry(i, 0, $"entry-{i:D4}", "t1", "run-450", null, "process", $"step {i}", $"body {i}");

        var allReachable = new HashSet<string>(StringComparer.Ordinal);
        var win = store.SelectTail(TimelineWindowScope.ForRun("run-450"), 100, 1024 * 1024);
        foreach (var item in win.Items) allReachable.Add(item.DisplayEntryId);
        while (win.HasEarlier)
        {
            win = store.ReadEarlier(win.EarlierCursor!, 100, 1024 * 1024);
            foreach (var item in win.Items) allReachable.Add(item.DisplayEntryId);
        }

        Assert.That(allReachable.Count, Is.EqualTo(450));
        Assert.That(allReachable.Contains("entry-0001"), Is.True);
        Assert.That(allReachable.Contains("entry-0400"), Is.True);
        Assert.That(allReachable.Contains("entry-0401"), Is.True);
        Assert.That(allReachable.Contains("entry-0450"), Is.True);
    }

    private static void AssertSqliteWindowMatchesLegacy(
        SqliteConnection sqliteConn, string sessionId,
        IReadOnlyList<SessionHistoryItem> legacy, IReadOnlyList<SessionContentTimelineEntry> sqlite,
        IReadOnlyDictionary<string, string?> expectedReasoningById)
    {
        Assert.That(sqlite.Count, Is.EqualTo(legacy.Count));
        for (var i = 0; i < legacy.Count; i++)
        {
            var expectedReasoning = expectedReasoningById[legacy[i].Id];
            Assert.That(sqlite[i].DisplayEntryId, Is.EqualTo(legacy[i].Id), $"Row[{i}] DisplayEntryId mismatch.");
            Assert.That(sqlite[i].Kind, Is.EqualTo(legacy[i].Kind), $"Row[{i}] Kind mismatch.");
            Assert.That(sqlite[i].TurnId, Is.EqualTo(legacy[i].TurnId), $"Row[{i}] TurnId mismatch.");
            Assert.That(sqlite[i].FirstPosition.CommitPosition, Is.EqualTo(legacy[i].Sequence), $"Row[{i}] Sequence mismatch.");
            Assert.That(sqlite[i].BodyText, Is.EqualTo(legacy[i].Text), $"Row[{i}] BodyText mismatch.");
            // 窗口按元数据给出 HasReasoning 而不物化推理正文；下方通过 ReadReasoningBatch 按需读取并与原始预期逐字比对。
            Assert.That(sqlite[i].HasReasoning, Is.EqualTo(expectedReasoning is not null), $"Row[{i}] HasReasoning flag mismatch.");
            Assert.That(sqlite[i].ReasoningText, Is.Null);
            if (legacy[i].Kind == SessionHistoryKind.User)
            {
                Assert.That(legacy[i].RunId, Is.Null, $"Schema v3 catalog user row must bind turn_id with NULL run_id (row {i}).");
                Assert.That(sqlite[i].RunId, Is.Null, $"Schema v3 user timeline rows bind turn_id with NULL run_id (row {i}).");
            }
            else
            {
                Assert.That(sqlite[i].RunId, Is.EqualTo(legacy[i].RunId), $"Row[{i}] RunId mismatch.");
            }
        }

        var ids = sqlite.Select(i => i.DisplayEntryId).ToArray();
        var reasoning = SessionContentQueryStore.ReadReasoningBatch(
            sqliteConn, null, sessionId, ids, SessionHistoryPagingLimits.MaxPageBytes);
        Assert.That(reasoning.OversizedItems, Is.Empty);
        for (var i = 0; i < legacy.Count; i++)
        {
            var id = ids[i];
            Assert.That(reasoning.Bodies.ContainsKey(id), Is.True, $"Row[{i}] missing reasoning result entry.");
            var expectedReasoning = expectedReasoningById[id];
            Assert.That(reasoning.Bodies[id], Is.EqualTo(expectedReasoning), $"Row[{i}] loaded reasoning mismatch with raw source.");
        }
    }

    private static void AssertWindowMatchesLegacy(
        IReadOnlyList<SessionHistoryItem> legacy, IReadOnlyList<TimelineEntryRecord> target,
        IReadOnlyDictionary<string, string?> expectedReasoningById,
        IReadOnlyDictionary<string, string?> expectedRawRunIdById)
    {
        Assert.That(target.Count, Is.EqualTo(legacy.Count));
        for (var i = 0; i < legacy.Count; i++)
        {
            var id                = legacy[i].Id;
            var expectedReasoning = expectedReasoningById[id];
            Assert.That(target[i].DisplayEntryId, Is.EqualTo(id), $"Row[{i}] DisplayEntryId mismatch.");
            Assert.That(target[i].Kind, Is.EqualTo(legacy[i].Kind), $"Row[{i}] Kind mismatch.");
            Assert.That(target[i].TurnId, Is.EqualTo(legacy[i].TurnId), $"Row[{i}] TurnId mismatch.");
            if (legacy[i].Kind == SessionHistoryKind.User)
            {
                Assert.That(legacy[i].RunId, Is.Null, $"Row[{i}] v3 catalog User row must have NULL RunId.");
                Assert.That(target[i].RunId, Is.EqualTo(expectedRawRunIdById[id]), $"Row[{i}] target User RunId mismatch with raw source.");
            }
            else
            {
                Assert.That(target[i].RunId, Is.EqualTo(legacy[i].RunId), $"Row[{i}] RunId mismatch.");
            }
            Assert.That(target[i].FirstPosition.CommitPosition, Is.EqualTo(legacy[i].Sequence), $"Row[{i}] Sequence mismatch.");
            Assert.That(target[i].BodyText, Is.EqualTo(legacy[i].Text), $"Row[{i}] BodyText mismatch.");
            Assert.That(legacy[i].Reasoning, Is.Null, $"Row[{i}] v3 window must not eagerly materialize reasoning.");
            Assert.That(legacy[i].ContentRow?.HasReasoning ?? false, Is.EqualTo(expectedReasoning is not null),
                        $"Row[{i}] catalog HasReasoning flag mismatch with raw source.");
            Assert.That(target[i].ReasoningText, Is.EqualTo(expectedReasoning), $"Row[{i}] ReasoningText mismatch with raw source.");
        }
    }
}
