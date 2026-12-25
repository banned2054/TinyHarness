using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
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

namespace TinyHarness.Tests.SessionStorage.R2D;

internal sealed record R2DGroupItem(
    int Position,
    string Kind,
    string ToolName,
    string Capability,
    bool SideEffects,
    string State,
    string InvocationId,
    string CallId,
    string DisplayEntryId,
    string? UiText,
    string? ProtocolText,
    string ArgumentsJson,
    string? NotStartedReason,
    string? JsonlHistoryId)
{
    public bool IsEditOrWrite => ToolName is "apply_patch" or "write_file";
}

internal sealed record R2DManifest(
    string SessionId,
    string TurnId,
    string RunId,
    IReadOnlyList<R2DGroupItem> Group,
    string UserPrompt)
{
    public string ExpectedRunScopeEntryIdsHash(IEnumerable<string> ids) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join('\n', ids))));
}

internal sealed record R2DJsonlBuildResult(
    string StoreRoot,
    string LogPath,
    R2DManifest Manifest,
    long FileBytes,
    long CommitSequence,
    long RunRecords,
    long CumulativeToolEntries,
    int ModelRequestAudits)
{
    public bool? Is59MiBEquivalent => FileBytes == 62_155_466 ? true : null;
}

internal sealed record R2DSqliteBuildStats(
    long WalPeakSampledBytes,
    long DbBeforeCheckpointBytes,
    long WalBeforeCheckpointBytes,
    long ShmBeforeCheckpointBytes,
    long DbAfterCheckpointBytes,
    long WalAfterCheckpointBytes,
    double CheckpointMs,
    long LastCommitPosition,
    long CheckpointLogFrames,
    long CheckpointDoneFrames);

internal static class R2DDatasets
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
    private static readonly SessionModelIdentity Model =
        new("baseline-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);

    public static string NewHex32() => Guid.NewGuid().ToString("N");

    private static string ResolveCapability(string toolName) => toolName switch
    {
        "read_file" => "filesystem.read",
        "search_text" => "filesystem.search",
        "apply_patch" => "filesystem.write",
        "write_file" => "filesystem.write",
        "run_shell" => "process.execute",
        _ => throw new InvalidOperationException($"Unknown tool '{toolName}'.")
    };

    private static string MakeBodyText(int seed, bool realistic)
    {
        if (!realistic) return $"Process/result #{seed}: inspecting module state and dependencies.";
        // 非均匀正文：少量超大输出 + 中等与短文本混合，模拟真实工具输出分布。
        var targetChars = (seed % 17) == 0 ? 22_000 : (seed % 4) == 0 ? 6_500 : 2_800;
        var sb = new StringBuilder(targetChars + 64);
        sb.Append("result-").Append(seed).Append("：模块分析输出 / UTF-8 中文校验 ");
        while (sb.Length < targetChars)
            sb.Append(" segment ").Append(seed).Append('-').Append(sb.Length % 997).Append(" abcdefgh");
        return sb.ToString(0, targetChars);
    }

    private static string MakeArgumentsJson(int callNumber, bool realistic)
    {
        if (!realistic) return $"{{\"path\":\"src/file-{callNumber}.cs\"}}";
        var padding = (callNumber % 5) * 120;
        return "{\"path\":\"src/模块" + callNumber.ToString(CultureInfo.InvariantCulture) + ".cs\",\"context\":\"" +
               new string('c', 80 + padding) + "\"}";
    }

    /// <summary>
    ///     <para>镜像 R0 <c>GenerateReadOnlySessionAsync</c>：纯工具累计快照样本（Multi 10x50 或 Single 1000 等）。</para>
    /// </summary>
    public static async Task<long> BuildJsonlReadOnlyAsync(
        string storeRoot, string sessionId, int runs, int callsPerRun)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 benchmark system prompt."));
        using var writer = new SessionStoreWriter(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None).ConfigureAwait(false);
        var idx = 0;
        for (var r = 0; r < runs; r++)
        {
            var turn = new SessionTurn($"turn-{r + 1}", $"Run {r + 1}", FixedUtc);
            var run = new SessionRun($"run-{r + 1}", sessionId, turn.Id, FixedUtc);
            session.AddTurn(turn);
            turn.AddRun(run);
            var records = new List<ToolCallRecord>(callsPerRun);
            for (var c = 0; c < callsPerRun; c++)
            {
                idx++;
                records.Add(new ToolCallRecord
                {
                    CallId = $"call-{idx}",
                    InvocationId = $"inv-{idx}",
                    ToolName = "read_file",
                    Capability = "filesystem.read",
                    SideEffects = false,
                    Summary = new string('x', 64),
                    State = ToolCallExecutionState.ConfirmedResult
                });
                run.RecordExecutionIntent(records.ToArray());
                await writer.CommitAsync(session, context, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return writer.CommitSequence;
    }

    /// <summary>
    ///     <para>用真实增量存储构造纯工具调用拓扑（1 个用户展示行 + 每工具一行 timeline）的 SQLite v3 数据集。</para>
    ///     <para>Builds a SQLite v3 dataset via the real incremental store for R0 Single/Multi topologies.</para>
    /// </summary>
    public static async Task<string> BuildSqliteReadOnlyAsync(
        string storeDirectory, int runs, int callsPerRun)
    {
        var db = new SessionContentDatabase(storeDirectory);
        await db.CreateNewAsync(CancellationToken.None).ConfigureAwait(false);
        var sessionId = NewHex32();

        await using (var store = new SessionContentIncrementalStore(db))
        {
            await store.CreateSessionAsync(sessionId, @"C:\workspace\r2d", "baseline-model", FixedUtc.ToUnixTimeMilliseconds(),
                                           CancellationToken.None).ConfigureAwait(false);
            var parent = 0L;
            var nextProtoIdx = 0;
            var globalCall = 0;
            var summary = new string('x', 64);

            for (var r = 0; r < runs; r++)
            {
                var turnId = $"turn-{r + 1}";
                var runId = $"run-{r + 1}";
                var init = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        sessionId, $"init-turn-{r}", parent, FixedUtc.ToUnixTimeMilliseconds() + r,
                        [
                            new StartTurnWithUserMessageFact(
                                turnId, r, $"Run {r + 1}", $"m-u-{r}", nextProtoIdx++,
                                $"disp-u-{r}", $"ev-u-{r}", runId, 0)
                        ]),
                    CancellationToken.None).ConfigureAwait(false);
                parent = init.CommitPosition;

                for (var c = 0; c < callsPerRun; c++)
                {
                    globalCall++;
                    var invId = $"inv-{globalCall}";
                    var callId = $"call-{globalCall}";
                    var utc = FixedUtc.ToUnixTimeMilliseconds() + r * 100_000 + c;
                    var commit = await store.CommitBatchAsync(
                        new SessionContentBatchRequest(
                            sessionId, $"ro-call-{globalCall}", parent, utc,
                            [
                                new DeclareToolCallFact(turnId, runId, invId, callId, c, c, "read_file",
                                    $"disp-tool-{globalCall}", "{\"path\":\"src/a.cs\"}", $"ed-{globalCall}"),
                                new PrepareToolCallFact(turnId, runId, invId, callId, "read_file", "filesystem.read",
                                    summary, false, $"ep-{globalCall}"),
                                new AppendProtocolMessageFact(runId, $"ma-{globalCall}", nextProtoIdx++, "Assistant", null,
                                    AdvanceCompleteBoundary : false, EventId : $"ea-{globalCall}",
                                    DeclaredTools : [new SessionContentDeclaredToolPart(invId, callId)]),
                                new SettleToolConfirmedResultFact(turnId, runId, invId, true, summary, summary,
                                    null, null, 0, false, false, null, $"es-{globalCall}"),
                                new AppendProtocolMessageFact(runId, $"mt-{globalCall}", nextProtoIdx++, "Tool", summary,
                                    ToolCallId : callId, ToolName : "read_file", AdvanceCompleteBoundary : true,
                                    EventId : $"et-{globalCall}", ToolInvocationId : invId)
                            ]),
                        CancellationToken.None).ConfigureAwait(false);
                    parent = commit.CommitPosition;
                }

                // 非末轮 Run 先正常收尾，满足 SQLite 单活动 Run 不变量；末轮保持活动以对应 R0 Single(1x1000) 样本。
                if (r < runs - 1)
                {
                    var fin = await store.CommitBatchAsync(
                        new SessionContentBatchRequest(
                            sessionId, $"fin-run-{r}", parent, FixedUtc.ToUnixTimeMilliseconds() + r * 1_000_000,
                            [
                                new AppendProtocolMessageFact(runId, $"m-fin-{r}", nextProtoIdx++, "Assistant", "done",
                                    TurnIdForTimeline : turnId, DisplayEntryId : $"disp-fin-{r}", TimelineEntryKind : "final",
                                    AdvanceCompleteBoundary : true, EventId : $"ev-fin-m-{r}"),
                                new FinishRunFact(turnId, runId, "Completed", null, $"m-fin-{r}", callsPerRun, callsPerRun, $"ev-fin-a-{r}")
                            ]),
                        CancellationToken.None).ConfigureAwait(false);
                    parent = fin.CommitPosition;
                }
            }

            await store.CheckpointTruncateAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return sessionId;
    }

    /// <summary>
    ///     <para>
    ///         用真实增量存储构造与给定清单同序、同正文的 SQLite v3 数据集：
    ///         874 过程组项（或自定义）每项恰好一行展示记录（402 process + 472 tool），用户回合单独一行 user（run_id=NULL）。
    ///     </para>
    /// </summary>
    public static async Task<R2DSqliteBuildStats> BuildSqliteFromManifestAsync(
        string storeDirectory, R2DManifest manifest, CancellationToken cancellationToken = default)
    {
        var db = new SessionContentDatabase(storeDirectory);
        await db.CreateNewAsync(cancellationToken).ConfigureAwait(false);
        var walPath = db.DatabasePath + "-wal";
        long walPeakSampled = 0;
        void SampleWal()
        {
            var len = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
            if (len > walPeakSampled) walPeakSampled = len;
        }

        await using var store = new SessionContentIncrementalStore(db);
        await store.CreateSessionAsync(manifest.SessionId, @"C:\workspace\r2d", "baseline-model",
                                       FixedUtc.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);

        var init = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                manifest.SessionId, $"init-{manifest.TurnId}", 0, FixedUtc.ToUnixTimeMilliseconds(),
                [
                    new StartTurnWithUserMessageFact(
                        manifest.TurnId, 0, manifest.UserPrompt, $"m-u-{manifest.SessionId[..8]}", 0,
                        $"user-{manifest.SessionId[..12]}", "ev-user-init", manifest.RunId, 0)
                ]),
            cancellationToken).ConfigureAwait(false);

        var parent = init.CommitPosition;
        var nextProtoIdx = 1;
        var completeBoundary = 1;
        var declOrdinal = 0;

        foreach (var item in manifest.Group)
        {
            var utc = 1_700_000_000_000L + item.Position * 100L;
            if (item.Kind == "process")
            {
                var r = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        manifest.SessionId, $"proc-{item.Position}", parent, utc,
                        [
                            new AppendProtocolMessageFact(
                                manifest.RunId, $"mp-{item.Position}", nextProtoIdx++, "Assistant", item.UiText,
                                TurnIdForTimeline : manifest.TurnId, DisplayEntryId : item.DisplayEntryId,
                                TimelineEntryKind : "process", AdvanceCompleteBoundary : true,
                                EventId : $"ev-p-{item.Position}")
                        ]),
                    cancellationToken).ConfigureAwait(false);
                parent = r.CommitPosition;
                completeBoundary++;
                SampleWal();
                continue;
            }

            var prepFacts = new List<SessionContentFact>
            {
                new DeclareToolCallFact(manifest.TurnId, manifest.RunId, item.InvocationId, item.CallId,
                                        declOrdinal++, item.Position, item.ToolName, item.DisplayEntryId,
                                        item.ArgumentsJson, $"ev-d-{item.Position}"),
                new PrepareToolCallFact(manifest.TurnId, manifest.RunId, item.InvocationId, item.CallId,
                                        item.ToolName, item.Capability, $"{item.ToolName} #{item.Position}", false,
                                        $"ev-pr-{item.Position}")
            };

            if (item.State != nameof(ToolCallExecutionState.KnownNotStarted))
            {
                if (item.SideEffects)
                {
                    prepFacts.Add(new AuthorizeToolCallFact(
                        manifest.TurnId, manifest.RunId, item.InvocationId,
                        SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, $"ev-au-{item.Position}"));
                }

                var prep = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(manifest.SessionId, $"prep-{item.Position}", parent, utc, prepFacts),
                    cancellationToken).ConfigureAwait(false);
                parent = prep.CommitPosition;

                if (item.SideEffects)
                {
                    var outcome = await SessionContentToolExecutionDriver.ExecuteSideEffectCallAsync(
                        store, manifest.SessionId, manifest.TurnId, manifest.RunId, item.InvocationId, item.CallId,
                        item.ToolName, item.Capability, completeBoundary, "sample side-effect intent",
                        $"txa-{item.Position}", $"ev-txa-{item.Position}",
                        $"txb-{item.Position}", $"ev-txb-{item.Position}",
                        utc + 10,
                        _ => Task.FromResult(new SessionContentToolExecutionResult(
                            false, true, item.ProtocolText, item.UiText!)),
                        cancellationToken).ConfigureAwait(false);
                    if (!outcome.Dispatched || outcome.TxBReceipt is null)
                        throw new InvalidDataException($"Side-effect sample call at pos {item.Position} failed to dispatch/settle.");
                    parent = outcome.TxBReceipt.CommitPosition;
                }
                else
                {
                    var settle = await store.CommitBatchAsync(
                        new SessionContentBatchRequest(
                            manifest.SessionId, $"settle-{item.Position}", parent, utc + 1,
                            [
                                new SettleToolConfirmedResultFact(
                                    manifest.TurnId, manifest.RunId, item.InvocationId, true,
                                    item.ProtocolText, item.UiText, null, null, 0, false, false, null,
                                    $"ev-s-{item.Position}")
                            ]),
                        cancellationToken).ConfigureAwait(false);
                    parent = settle.CommitPosition;
                }

                // 协议声明与工具结果同批配对推进完整协议边界，不新增展示行（DisplayEntryId 为空）。
                var proto = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        manifest.SessionId, $"proto-{item.Position}", parent, utc + 2,
                        [
                            new AppendProtocolMessageFact(
                                manifest.RunId, $"ma-{item.Position}", nextProtoIdx++, "Assistant", null,
                                AdvanceCompleteBoundary : false, EventId : $"ev-pa-{item.Position}",
                                DeclaredTools : [new SessionContentDeclaredToolPart(item.InvocationId, item.CallId)]),
                            new AppendProtocolMessageFact(
                                manifest.RunId, $"mt-{item.Position}", nextProtoIdx++, "Tool", item.ProtocolText,
                                ToolCallId : item.CallId, ToolName : item.ToolName,
                                AdvanceCompleteBoundary : true, EventId : $"ev-pt-{item.Position}",
                                ToolInvocationId : item.InvocationId)
                        ]),
                    cancellationToken).ConfigureAwait(false);
                parent = proto.CommitPosition;
                completeBoundary += 2;
            }
            else
            {
                // 未启动 run_shell：审批通过后事务 A 意图落盘，事务外未派发，再以 KnownNotStarted 结算（协议说明非空、UI 结果 NULL）。
                prepFacts.Add(new AuthorizeToolCallFact(
                    manifest.TurnId, manifest.RunId, item.InvocationId,
                    SessionContentAuthorizationStatus.ExplicitlyAllowed, "allow", null, null, $"ev-au-{item.Position}"));
                var prep = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(manifest.SessionId, $"ns-prep-{item.Position}", parent, utc, prepFacts),
                    cancellationToken).ConfigureAwait(false);
                parent = prep.CommitPosition;

                var txA = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        manifest.SessionId, $"txa-{item.Position}", parent, utc + 1,
                        [
                            new CommitExecutionIntentFact(
                                manifest.TurnId, manifest.RunId, item.InvocationId, item.CallId, item.ToolName,
                                item.Capability, completeBoundary, "Not-started sample intent.", $"ev-txa-{item.Position}")
                        ]),
                    cancellationToken).ConfigureAwait(false);
                parent = txA.CommitPosition;

                var ns = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        manifest.SessionId, $"ns-{item.Position}", parent, utc + 2,
                        [
                            new SettleToolKnownNotStartedFact(
                                manifest.TurnId, manifest.RunId, item.InvocationId,
                                item.NotStartedReason ?? "cancelled before dispatch", item.ProtocolText,
                                $"ev-ns-{item.Position}")
                        ]),
                    cancellationToken).ConfigureAwait(false);
                parent = ns.CommitPosition;

                var nsProto = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        manifest.SessionId, $"ns-proto-{item.Position}", parent, utc + 3,
                        [
                            new AppendProtocolMessageFact(
                                manifest.RunId, $"ns-ma-{item.Position}", nextProtoIdx++, "Assistant", null,
                                AdvanceCompleteBoundary : false, EventId : $"ev-npa-{item.Position}",
                                DeclaredTools : [new SessionContentDeclaredToolPart(item.InvocationId, item.CallId)]),
                            new AppendProtocolMessageFact(
                                manifest.RunId, $"ns-mt-{item.Position}", nextProtoIdx++, "Tool", item.ProtocolText,
                                ToolCallId : item.CallId, ToolName : item.ToolName,
                                AdvanceCompleteBoundary : true, EventId : $"ev-npt-{item.Position}",
                                ToolInvocationId : item.InvocationId)
                        ]),
                    cancellationToken).ConfigureAwait(false);
                parent = nsProto.CommitPosition;
                completeBoundary += 2;
            }
        }

        SampleWal();
        var walBeforeCkpt = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
        var dbBeforeCkpt = new FileInfo(db.DatabasePath).Length;
        var shmBeforeCkpt = File.Exists(db.DatabasePath + "-shm") ? new FileInfo(db.DatabasePath + "-shm").Length : 0L;

        long ckptBusy, ckptLog, ckptDone;
        var ck0 = System.Diagnostics.Stopwatch.GetTimestamp();
        await using (var ckCmd = store.ActiveConnectionForDiagnostics!.CreateCommand())
        {
            ckCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await using var ckReader = await ckCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await ckReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("wal_checkpoint(TRUNCATE) returned no row.");
            ckptBusy = ckReader.GetInt64(0);
            ckptLog = ckReader.GetInt64(1);
            ckptDone = ckReader.GetInt64(2);
        }
        var checkpointMs = System.Diagnostics.Stopwatch.GetElapsedTime(ck0).TotalMilliseconds;

        var dbAfterCkpt = new FileInfo(db.DatabasePath).Length;
        var walAfterCkpt = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
        if (ckptBusy != 0 || walAfterCkpt != 0)
            throw new InvalidDataException($"TRUNCATE checkpoint incomplete: busy={ckptBusy}, log={ckptLog}, done={ckptDone}, walAfter={walAfterCkpt}.");

        return new R2DSqliteBuildStats(walPeakSampled, dbBeforeCkpt, walBeforeCkpt, shmBeforeCkpt,
                                       dbAfterCkpt, walAfterCkpt, checkpointMs, parent, ckptLog, ckptDone);
    }

    /// <summary>
    ///     <para>
    ///         生成与 R0 一致的 874 过程组长 Run JSONL（可选真实长度非均匀正文），并在指定 59.28 MiB 目标时
    ///         通过 403 条 model.request 审计与等长 kind 的填充审计精确校准至 62,155,466 字节、3,085 个批次。
    ///         所有数据均为离线合成，无真实会话内容。
    ///     </para>
    /// </summary>
    public static async Task<R2DJsonlBuildResult> BuildJsonlLongRunAsync(
        string storeRoot, string sessionId, bool realisticBodies,
        long? exactTargetFileBytes = null, int exactTargetBatches = 0)
    {
        const string turnId = "turn-1";
        const string runId = "run-1";
        const int processCount = 402, totalCalls = 472, notStartedCount = 3;
        const int editCount = 38, writeCount = 8, editWriteStartPos = 401;

        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 synthetic system prompt."));
        var turn = new SessionTurn(turnId, "Implement refactor and verify.", FixedUtc);
        var run = new SessionRun(runId, sessionId, turnId, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        var executedCount = totalCalls - notStartedCount;
        var totalGroup = processCount + totalCalls;
        var records = new List<ToolCallRecord>(totalCalls);
        var group = new List<R2DGroupItem>(totalGroup);

        using (var writer = new SessionStoreWriter(storeRoot, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None).ConfigureAwait(false);

            var processWritten = 0;
            var toolsWritten = 0;
            var editsRemaining = editCount;
            var writesRemaining = writeCount;
            var groupPos = 0;

            for (var pos = 1; pos <= totalGroup; pos++)
            {
                groupPos++;
                var placeEditOrWrite = pos >= editWriteStartPos &&
                                       (editsRemaining > 0 || writesRemaining > 0) &&
                                       toolsWritten < totalCalls;
                var writeTool = placeEditOrWrite ||
                                (toolsWritten < totalCalls &&
                                 (processWritten >= processCount || pos % 2 == 0));

                if (!writeTool)
                {
                    processWritten++;
                    var text = realisticBodies ? MakeBodyText(pos, true)
                                               : $"Process step {processWritten}: inspecting module state and dependencies.";
                    context.Append(ChatMessage.Assistant(text));
                    var item = new SessionHistoryItem
                    {
                        Id = string.Empty,
                        SessionId = sessionId,
                        TurnId = turnId,
                        RunId = runId,
                        Kind = SessionHistoryKind.Process,
                        Text = text
                    };
                    var appended = await writer.AppendRecordsAsync(
                        [new SessionLogRecord(string.Empty, "history",
                            JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem))],
                        CancellationToken.None).ConfigureAwait(false);
                    group.Add(new R2DGroupItem(
                        pos, "process", "", "", false, "", "", "", $"disp-{pos}", text, text,
                        "{}", null, appended[0].Id));
                    await writer.CommitAsync(session, context, CancellationToken.None).ConfigureAwait(false);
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

                var callId = $"call-{toolsWritten}";
                var invId = $"inv-{toolsWritten}";
                var capability = ResolveCapability(toolName);
                var isSideEffect = !ToolCapabilities.IsReadOnly(capability);
                var state = isNotStarted ? ToolCallExecutionState.KnownNotStarted : ToolCallExecutionState.ConfirmedResult;
                var reason = isNotStarted ? "cancelled before dispatch" : null;
                var body = isNotStarted
                    ? (realisticBodies ? $"Protocol explanation: run_shell #{toolsWritten} cancelled before dispatch; not executed."
                                       : "run_shell cancelled before dispatch; explanation retained for model.")
                    : MakeBodyText(toolsWritten, realisticBodies);
                var stdout = isNotStarted ? null : body;
                var argsJson = MakeArgumentsJson(toolsWritten, realisticBodies);
                var notStartedProtocol = isNotStarted ? body : null;

                var intentRecord = new ToolCallRecord
                {
                    CallId = callId,
                    InvocationId = invId,
                    ToolName = toolName,
                    Capability = capability,
                    SideEffects = isSideEffect,
                    Summary = $"{toolName} #{toolsWritten}",
                    State = isSideEffect ? ToolCallExecutionState.UnknownResult : state
                };
                records.Add(intentRecord);
                run.RecordExecutionIntent(records.ToArray());
                if (isSideEffect)
                    await writer.CommitExecutionIntentAsync(session, context, CancellationToken.None).ConfigureAwait(false);

                var toolItem = new SessionHistoryItem
                {
                    Id = string.Empty,
                    SessionId = sessionId,
                    TurnId = turnId,
                    RunId = runId,
                    Kind = SessionHistoryKind.Tool,
                    CallId = callId,
                    InvocationId = invId,
                    ToolName = toolName,
                    ArgumentsJson = argsJson,
                    Capability = capability,
                    Summary = $"{toolName} #{toolsWritten}",
                    NotStartedReason = reason,
                    State = state.ToString(),
                    Succeeded = isNotStarted ? null : true,
                    Stdout = stdout
                };

                var toolAppended = await writer.AppendRecordsAsync(
                    [new SessionLogRecord(string.Empty, "history",
                        JsonSerializer.SerializeToElement(toolItem, SessionHistoryJsonContext.Default.SessionHistoryItem))],
                    CancellationToken.None).ConfigureAwait(false);

                intentRecord.State = state;
                intentRecord.NotStartedReason = reason;
                run.RecordExecutionIntent(records.ToArray());

                var uiText = isNotStarted ? null : body;
                group.Add(new R2DGroupItem(
                    pos, "tool", toolName, capability, isSideEffect, state.ToString(),
                    invId, callId, $"disp-{pos}", uiText, isNotStarted ? notStartedProtocol : body,
                    argsJson, reason, toolAppended[0].Id));
                await writer.CommitAsync(session, context, CancellationToken.None).ConfigureAwait(false);
            }

            var logPath = writer.SnapshotPath;
            var modelRequestAudits = 0;
            var baseBatches = writer.CommitSequence;

            if (exactTargetFileBytes is { } targetBytes && exactTargetBatches > 0)
            {
                var extraBatches = exactTargetBatches - (int)baseBatches;
                Assert.That(extraBatches, Is.GreaterThanOrEqualTo(405),
                            $"Base batches {baseBatches} too large to fit {exactTargetBatches}.");
                Assert.That(baseBatches, Is.GreaterThanOrEqualTo(1000L), "Base batch sequence should be >= 1000 (4-digit sequences).");
                Assert.That(exactTargetBatches, Is.LessThanOrEqualTo(9_999), "Sequences must remain 4-digit for exact byte linearity.");

                var baseFileBytes = new FileInfo(logPath).Length;
                Assert.That(baseFileBytes, Is.LessThan(targetBytes - extraBatches * 1_000L),
                            $"Base JSONL size {baseFileBytes} leaves too little room for {extraBatches} audit batches.");

                // kind 长度均为 13（"model.request" 与 "sample.audit1"），Summary 为纯 ASCII，序号同为 4 位，故行字节数 = C + Summary长度。
                const int firstLen = 4_000;
                await AppendAuditBatchAsync(writer, sessionId, runId, "model.request", new string('p', firstLen),
                                            CancellationToken.None).ConfigureAwait(false);
                modelRequestAudits++;
                var afterFirstLen = new FileInfo(logPath).Length;
                var overheadC = afterFirstLen - baseFileBytes - firstLen;
                Assert.That(overheadC, Is.GreaterThan(100), "Unexpected JSONL audit envelope overhead.");

                var m = extraBatches - 1;
                var sumSummaryBytes = targetBytes - afterFirstLen - m * overheadC;
                Assert.That(sumSummaryBytes, Is.GreaterThan(m * 1_000L),
                            "Insufficient remaining byte budget for positive Summary lengths.");

                // 信封 WrittenUtc 的 JSON 小数秒尾零会被裁剪（每批固定开销有 0..7 字节抖动），故先写前 m-1 批，
                // 最后一批写出前重测已落盘精确字节数，按重测余量计算最后一批长度，把误差收敛到单批信封尾零差异（≤ 数十字节）。
                var baseL = sumSummaryBytes / m;
                for (var j = 0; j < m - 1; j++)
                {
                    var kind = j < 402 ? "model.request" : "sample.audit1";
                    Assert.That(baseL, Is.GreaterThanOrEqualTo(1_000));
                    await AppendAuditBatchAsync(writer, sessionId, runId, kind, new string('p', (int)baseL),
                                                CancellationToken.None).ConfigureAwait(false);
                    if (j < 402) modelRequestAudits++;
                }

                var beforeLastBytes = new FileInfo(logPath).Length;
                var lastKind = m - 1 < 402 ? "model.request" : "sample.audit1";
                var lastLen = (int)(targetBytes - beforeLastBytes - overheadC);
                Assert.That(lastLen, Is.GreaterThanOrEqualTo(1_000));
                await AppendAuditBatchAsync(writer, sessionId, runId, lastKind, new string('p', lastLen),
                                            CancellationToken.None).ConfigureAwait(false);
                if (lastKind == "model.request") modelRequestAudits++;
            }

            Assert.That(writer.CommitSequence, Is.EqualTo(exactTargetBatches > 0 ? (long)exactTargetBatches : writer.CommitSequence));
        }

        var stats = await InspectJsonlAsync(Path.Combine(storeRoot, sessionId + SessionStoreWriter.LogFileSuffix), sessionId);
        var finalLogPath = Path.Combine(storeRoot, sessionId + SessionStoreWriter.LogFileSuffix);
        var finalBytes = new FileInfo(finalLogPath).Length;
        if (exactTargetFileBytes is { } exactBytes)
            Assert.That(Math.Abs(finalBytes - exactBytes), Is.LessThanOrEqualTo(64),
                        "Calibrated 59.28 MiB JSONL must be within 64 bytes of target (single-envelope subsecond zero trimming only).");

        var commitSeq = File.ReadLines(finalLogPath, Encoding.UTF8).Count(l => !string.IsNullOrWhiteSpace(l));
        return new R2DJsonlBuildResult(
            storeRoot, finalLogPath, new R2DManifest(sessionId, turnId, runId, group, "Implement refactor and verify."),
            finalBytes, commitSeq, stats.RunRecords, stats.CumulativeToolEntries, stats.ModelRequestAudits);
    }

    private static async Task AppendAuditBatchAsync(
        SessionStoreWriter writer, string sessionId, string runId, string kind, string summary, CancellationToken ct)
    {
        var audit = new AuditRecord
        {
            RunId = runId,
            TimestampUtc = FixedUtc,
            Kind = kind,
            Summary = summary
        };
        await writer.AppendRecordsAsync(
            [new SessionLogRecord(string.Empty, "audit",
                JsonSerializer.SerializeToElement(audit, PersistenceJsonContext.Default.AuditRecord))],
            ct).ConfigureAwait(false);
    }

    public static async Task<(long RunRecords, long CumulativeToolEntries, int ModelRequestAudits, int ProcessCount, int ToolCount)> InspectJsonlAsync(
        string logPath, string sessionId)
    {
        long runRecords = 0, cumulativeTools = 0;
        var modelRequests = 0;
        var process = 0;
        var tool = 0;
        foreach (var line in File.ReadLines(logPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("records", out var records)) continue;
            foreach (var rec in records.EnumerateArray())
            {
                var kind = rec.GetProperty("kind").GetString();
                if (kind == "run")
                {
                    runRecords++;
                    if (rec.TryGetProperty("payload", out var payload) &&
                        payload.TryGetProperty("run", out var runEl) &&
                        runEl.TryGetProperty("toolCalls", out var tc) &&
                        tc.ValueKind == JsonValueKind.Array)
                        cumulativeTools += tc.GetArrayLength();
                }
                else if (kind == "history")
                {
                    var item = rec.GetProperty("payload").Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem);
                    if (item?.Kind == SessionHistoryKind.Process) process++;
                    else if (item?.Kind == SessionHistoryKind.Tool) tool++;
                }
                else if (kind == "audit")
                {
                    var audit = rec.GetProperty("payload").Deserialize(PersistenceJsonContext.Default.AuditRecord);
                    if (audit?.Kind == "model.request") modelRequests++;
                }
            }
        }

        return (runRecords, cumulativeTools, modelRequests, process, tool);
    }
}
