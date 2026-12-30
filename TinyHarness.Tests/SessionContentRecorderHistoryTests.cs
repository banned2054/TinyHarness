using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed class SessionContentRecorderHistoryTests
{
    [Test]
    public async Task ContentRecorder_PreservesLocalHistoryAndArtifactsWhileRedactingAudit()
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var token = TestContext.CurrentContext.CancellationToken;
        const string secret = "artifact-secret-value";
        const string laterSecret = "key-added-after-construction";
        const string fullOutput = "before " + secret + " after";
        const string fullStderr = "stderr detail " + secret;
        var session = new ChatSession(Guid.NewGuid().ToString("N"), store.Root,
                                      new SessionModelIdentity("model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var turn = new SessionTurn("turn-id", "question " + secret);
        var run = new SessionRun("run-id", session.Id, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("system"));
        context.Append(ChatMessage.User("question " + secret));

        var secrets = new Dictionary<string, string> { ["KEY"] = secret };
        using var writer = store.CreateRawWriter(session.Id, secrets);
        var published = new List<SessionHistoryItem>();
        var publishErrors = new List<Exception>();
        var artifactPath = Path.Combine(store.Root, "full-output.txt");
        var stderrArtifactPath = Path.Combine(store.Root, "full-stderr.txt");
        await File.WriteAllTextAsync(artifactPath, fullOutput, token);
        await File.WriteAllTextAsync(stderrArtifactPath, fullStderr, token);

        var recorder = (SessionContentRunRecorder)writer.CreateRunRecorder(
            session.Id, turn.Id, run.Id,
            ct => writer.CommitAsync(session, context, ct),
            (item, _) =>
            {
                published.Add(item);
                throw new InvalidOperationException("display unavailable");
            },
            publishErrors.Add)!;
        secrets["LATER_KEY"] = laterSecret;

        // 1. 构造后追加的 secret 也必须在后续审计摘要中脱敏；7 个发布项连续失败只转为 DisplayWarning。
        await recorder.StartAsync("system", "question " + secret, token);
        var call = new ChatToolCall("call-id", "shell",
                                    " {\"command\":\"echo\",\"token\":\"example\",\"_plan\":\"private\"} ");
        await recorder.RecordAssistantAsync(ChatMessage.Assistant("processing", [call]), token);
        var preparation = new ToolPreparation
        {
            ToolName        = "shell",
            CallId          = call.Id,
            Arguments       = new JsonObject(),
            Capability      = "process.execute",
            Summary         = "run command " + secret + " " + laterSecret,
            TargetPaths     = [],
            ExecutionPolicy = "backend=test"
        };
        await recorder.RecordPreparedAsync(preparation, token);
        await recorder.RecordStructuredPermissionAsync(
            preparation, PermissionDecision.Allow, SessionContentAuthorizationStatus.ExplicitlyAllowed,
            "allow-once " + secret, null, token);

        var intentRecord = new ToolCallRecord
        {
            CallId = preparation.CallId, InvocationId = "call-00000001", ToolName = preparation.ToolName,
            Capability = preparation.Capability, SideEffects = true, State = ToolCallExecutionState.UnknownResult
        };
        await writer.CommitExecutionIntentDeltaAsync(
            session, run, new ToolExecutionDelta(intentRecord, 0, [intentRecord], 0, IsExecutionIntent : true),
            completeProtocolBoundary : 2, pendingInspectionReason : "check tool result", token);

        var firstResult = new ToolResult
        {
            Succeeded          = false,
            Content            = "model-view-output-1",
            Stdout             = "preview",
            Stderr             = "stderr preview",
            StdoutArtifactPath = artifactPath,
            StderrArtifactPath = stderrArtifactPath,
            PatchChanges =
            [
                new PatchChange("confirmed.txt", "modify", "confirmed diff " + secret, PatchChange.ConfirmedState),
                new PatchChange("unknown.txt", "modify", "partial diff", PatchChange.UnknownState)
            ]
        };
        await recorder.RecordResultAsync(preparation, firstResult, token);

        // 2. 重复提交结果与单条 assistant 内重复 CallId 拒绝且不推进提交序号。
        var sequenceAfterResult = writer.CommitSequence;
        var firstDuplicate = await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => recorder.RecordResultAsync(preparation, firstResult, token));
        Assert.That(firstDuplicate.Message, Does.Contain("call-00000001"));
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => recorder.RecordAssistantAsync(ChatMessage.Assistant("duplicate", [call, call]), token));
        Assert.That(writer.CommitSequence, Is.EqualTo(sequenceAfterResult));

        // 3. CallId 跨轮复用后迟到的旧结果不能污染新调用，错误带旧 InvocationId。
        File.Delete(artifactPath);
        File.Delete(stderrArtifactPath);
        var missingCall = new ChatToolCall(call.Id, "shell", "{\"command\":\"echo\"}");
        await recorder.RecordAssistantAsync(ChatMessage.Assistant("another process", [missingCall]), token);
        var missingPreparation = new ToolPreparation
        {
            ToolName = "shell", CallId = missingCall.Id, Arguments = preparation.Arguments,
            Capability = "filesystem.read", Summary = preparation.Summary, TargetPaths = [],
            ExecutionPolicy = "backend=test"
        };
        await recorder.RecordPreparedAsync(missingPreparation, token);
        var sequenceBeforeLateConfirmation = writer.CommitSequence;
        var lateDuplicate = await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => recorder.RecordResultAsync(preparation, firstResult, token));
        Assert.That(lateDuplicate.Message, Does.Contain("call-00000001"));
        Assert.That(writer.CommitSequence, Is.EqualTo(sequenceBeforeLateConfirmation));

        await recorder.RecordResultAsync(missingPreparation, new ToolResult
        {
            Succeeded = true, Content = "model-view-output-2", OutputTruncated = true, ExitCode = 1,
            Stdout = "bounded preview", StdoutArtifactPath = Path.Combine(store.Root, "missing-output.txt")
        }, token);
        var sequenceAfterSecondResult = writer.CommitSequence;
        lateDuplicate = await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => recorder.RecordResultAsync(missingPreparation, firstResult, token));
        Assert.That(lateDuplicate.Message, Does.Contain("call-00000002"));
        Assert.That(writer.CommitSequence, Is.EqualTo(sequenceAfterSecondResult));

        var oversizedCall = new ChatToolCall("call-oversized", "shell", "{\"command\":\"echo\"}");
        await recorder.RecordAssistantAsync(ChatMessage.Assistant("oversized process", [oversizedCall]), token);
        var oversizedPreparation = new ToolPreparation
        {
            ToolName = "shell", CallId = oversizedCall.Id, Arguments = preparation.Arguments,
            Capability = "filesystem.read", Summary = preparation.Summary, TargetPaths = [],
            ExecutionPolicy = "backend=test"
        };
        await recorder.RecordPreparedAsync(oversizedPreparation, token);
        var oversizedArtifactPath = Path.Combine(store.Root, "oversized-output.txt");
        await File.WriteAllBytesAsync(oversizedArtifactPath, new byte[2 * 1024 * 1024 + 1], token);
        await recorder.RecordResultAsync(oversizedPreparation, new ToolResult
        {
            Succeeded = true, Content = "model-view-output-3", OutputTruncated = true, ExitCode = 0,
            Stdout = "bounded preview", StdoutArtifactPath = oversizedArtifactPath
        }, token);
        writer.Dispose();
        store.AssertNoLegacyArtifacts();

        // 5. 持久化重读：UnknownResult、失败状态、原始参数、含 secret 完整 diff、混合 patch（v3 OutputIncomplete=true）与身份。
        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, session.Id, token);
        var page = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                     SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes),
            token);
        Assert.That(page.HasEarlier, Is.False);
        Assert.That(page.HasLater, Is.False);
        Assert.That(page.Overflow, Is.Empty);
        Assert.That(page.Items.Select(item => item.Kind),
                    Is.EqualTo(["user", "process", "tool", "process", "tool", "process", "tool"]));

        var projectedTools = page.Items.Where(item => item.Kind == SessionHistoryKind.Tool).ToArray();
        Assert.That(projectedTools.Select(item => item.InvocationId),
                    Is.EqualTo(["call-00000001", "call-00000002", "call-00000003"]));
        Assert.That(projectedTools.All(item => item.Sequence > 1 && !string.IsNullOrWhiteSpace(item.Id)), Is.True);

        var savedTools = new List<SessionHistoryItem>(projectedTools.Length);
        foreach (var projected in projectedTools)
        {
            Assert.That(projected.ArgumentsJson, Is.Null, "窗口投影不预载参数正文，详情读取才水合");
            savedTools.Add(await catalog.ReadContentToolDetailsAsync(projected,
                                                                    SessionHistoryPagingLimits.MaxPageBytes, token));
        }

        var isWindows = OperatingSystem.IsWindows();
        var expectedFirstStdout = isWindows ? fullOutput : "preview";
        var expectedFirstStderr = isWindows ? fullStderr : "stderr preview";
        var expectedFirstWarn = isWindows
            ? "patch execution left one or more file outcomes unknown"
            : "patch execution left one or more file outcomes unknown; " +
              "stdout: artifact could not be read; stderr: artifact could not be read";
        var expectedSecondWarn = isWindows ? "stdout: artifact is missing" : "stdout: artifact could not be read";
        var expectedThirdWarn = isWindows
            ? "stdout: artifact exceeds 2 MiB limit"
            : "stdout: artifact could not be read";

        var savedTool = savedTools[0];
        Assert.That(savedTool.State, Is.EqualTo(nameof(ToolCallExecutionState.UnknownResult)));
        Assert.That(savedTool.Succeeded, Is.False);
        Assert.That(savedTool.Text, Is.EqualTo(firstResult.Content));
        Assert.That(savedTool.Stdout, Is.EqualTo(expectedFirstStdout));
        Assert.That(savedTool.Stderr, Is.EqualTo(expectedFirstStderr));
        Assert.That(savedTool.PatchChanges![0].Diff, Is.EqualTo("confirmed diff " + secret));
        Assert.That(savedTool.PatchChanges[1].Diff, Is.EqualTo("partial diff"));
        Assert.That(savedTool.OutputIncomplete, Is.True, "v3 对未知 patch 置 OutputIncomplete=true");
        Assert.That(savedTool.OutputWarning, Is.EqualTo(expectedFirstWarn));
        Assert.That(savedTool.PatchChanges!.Select(change => change.State),
                    Is.EqualTo([PatchChange.ConfirmedState, PatchChange.UnknownState]));
        Assert.That(savedTool.ArgumentsJson, Is.EqualTo(call.ArgumentsJson));
        Assert.That(savedTool.Summary, Does.Not.Contain(secret).And.Not.Contain(laterSecret));
        Assert.That(savedTool.Approval, Is.EqualTo("allow-once [REDACTED]"));

        // 6. 缺失工件与超过 2 MiB 单件工件：保留预览并生成精确 OutputWarning（ConfirmedResult 不改模型视图正文）。
        Assert.That(savedTools[1].State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(savedTools[1].OutputIncomplete, Is.True);
        Assert.That(savedTools[1].OutputWarning, Is.EqualTo(expectedSecondWarn));
        Assert.That(savedTools[1].Stdout, Is.EqualTo("bounded preview"));
        Assert.That(savedTools[1].Text, Is.EqualTo("model-view-output-2"));
        Assert.That(savedTools[1].ExitCode, Is.EqualTo(1));
        Assert.That(savedTools[2].State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(savedTools[2].OutputIncomplete, Is.True);
        Assert.That(savedTools[2].OutputWarning, Is.EqualTo(expectedThirdWarn));
        Assert.That(savedTools[2].Stdout, Is.EqualTo("bounded preview"));
        Assert.That(savedTools[2].Text, Is.EqualTo("model-view-output-3"));

        // 7. 实时发布与 v3 重读（窗口投影字段 + 详情完整 JSON）一致。
        Assert.That(published, Has.Count.EqualTo(7));
        Assert.That(published.Select(item => item.Kind),
                    Is.EqualTo(page.Items.Select(item => item.Kind)));
        foreach (var projected in page.Items)
        {
            var live = published.Single(item => item.Id == projected.Id);
            var saved = projected.Kind == SessionHistoryKind.Tool
                ? savedTools.Single(item => item.Id == projected.Id)
                : projected;
            Assert.That((projected.OutputWarning, projected.State, projected.Succeeded, projected.OutputIncomplete),
                        Is.EqualTo((saved.OutputWarning, saved.State, saved.Succeeded, saved.OutputIncomplete)));
            var liveJson = JsonSerializer.SerializeToElement(live, SessionHistoryJsonContext.Default.SessionHistoryItem);
            var savedJson = JsonSerializer.SerializeToElement(saved, SessionHistoryJsonContext.Default.SessionHistoryItem);
            Assert.That(JsonElement.DeepEquals(liveJson, savedJson), Is.True, saved.Id);
        }

        // 4. 7 次连续发布错误全部上报且 7 条历史完整落盘。
        Assert.That(publishErrors, Has.Count.EqualTo(7));
        Assert.That(publishErrors.All(error => error is InvalidOperationException), Is.True);
        Assert.That(recorder.DisplayWarning, Does.StartWith("Live history display failed for 7 item(s)"));

        // 8. Allow 与结果审计策略、InvocationId 对应、本地原文保留与审计脱敏同时成立。
        await using (var db = await store.OpenConnectionAsync(token))
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT c.invocation_id, c.authorization_status, c.approval_outcome, c.output_warning,
                       p.body_text
                FROM tool_call c
                LEFT JOIN content_blob p ON p.session_id=c.session_id AND p.content_id=c.protocol_result_content_id
                WHERE c.session_id=$sid ORDER BY c.declaration_ordinal;
                """;
            cmd.Parameters.AddWithValue("$sid", session.Id);
            await using (var reader = await cmd.ExecuteReaderAsync(token))
            {
                var rows = new List<(string Inv, string Auth, string? Outcome, string? Warn, string? Proto)>();
                while (await reader.ReadAsync(token))
                    rows.Add((reader.GetString(0), reader.GetString(1),
                              reader.IsDBNull(2) ? null : reader.GetString(2),
                              reader.IsDBNull(3) ? null : reader.GetString(3),
                              reader.IsDBNull(4) ? null : reader.GetString(4)));
                Assert.That(rows.Select(row => row.Inv),
                            Is.EqualTo(["call-00000001", "call-00000002", "call-00000003"]));
                Assert.That(rows[0].Auth, Is.EqualTo("ExplicitlyAllowed"));
                Assert.That(rows[0].Outcome, Is.EqualTo("allow-once [REDACTED]"));
                Assert.That(rows.Select(row => row.Warn),
                            Is.EqualTo([expectedFirstWarn, expectedSecondWarn, expectedThirdWarn]));
                Assert.That(rows.Select(row => row.Proto), Is.EqualTo([
                    firstResult.Content, "model-view-output-2", "model-view-output-3"
                ]));
            }

            cmd.CommandText = """
                SELECT e.event_kind, e.invocation_id, e.payload_json
                FROM tool_call_event e
                WHERE e.session_id=$sid AND e.event_kind <> 'Declared'
                ORDER BY e.commit_position, e.event_index;
                """;
            await using (var reader = await cmd.ExecuteReaderAsync(token))
            {
                var events = new List<(string Kind, string? Inv, string Json)>();
                while (await reader.ReadAsync(token))
                    events.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2)));
                foreach (var ev in events.Where(ev => ev.Kind is "Prepared" or "Authorized"))
                    Assert.That(ev.Json, Does.Not.Contain(secret).And.Not.Contain(laterSecret));

                var preparedSummaries = new List<string?>();
                foreach (var ev in events.Where(ev => ev.Kind == "Prepared"))
                {
                    using var doc = JsonDocument.Parse(ev.Json);
                    preparedSummaries.Add(doc.RootElement.GetProperty("summary").GetString());
                }
                Assert.That(preparedSummaries,
                            Is.EqualTo([
                                "run command [REDACTED] [REDACTED]",
                                "run command [REDACTED] [REDACTED]",
                                "run command [REDACTED] [REDACTED]"
                            ]));
                using var authDoc = JsonDocument.Parse(events.Single(ev => ev.Kind == "Authorized").Json);
                Assert.That(authDoc.RootElement.GetProperty("authorizationStatus").GetString(),
                            Is.EqualTo("ExplicitlyAllowed"));
                Assert.That(authDoc.RootElement.GetProperty("executionPolicy").GetString(), Is.EqualTo("backend=test"));
                var confirmedPolicies = new List<string?>();
                foreach (var ev in events.Where(ev => ev.Kind == "ConfirmedResult"))
                {
                    using var doc = JsonDocument.Parse(ev.Json);
                    confirmedPolicies.Add(doc.RootElement.GetProperty("executionPolicy").GetString());
                }
                Assert.That(confirmedPolicies, Is.EqualTo(["backend=test", "backend=test"]));
                Assert.That(events.Where(ev => ev.Kind is "UnknownResult" or "ConfirmedResult").Select(ev => ev.Inv),
                            Is.EqualTo(savedTools.Select(item => item.InvocationId)));
            }

            cmd.CommandText = "SELECT COUNT(*) FROM session_control_event WHERE session_id=$sid AND event_kind='audit' AND (payload_json LIKE '%' || $secret || '%' OR payload_json LIKE '%' || $later || '%')";
            cmd.Parameters.AddWithValue("$secret", secret);
            cmd.Parameters.AddWithValue("$later", laterSecret);
            Assert.That(await cmd.ExecuteScalarAsync(token), Is.EqualTo(0L));

            cmd.CommandText = "SELECT output_incomplete FROM tool_call WHERE session_id=$sid ORDER BY declaration_ordinal";
            var incompleteFlags = new List<long>();
            await using (var reader = await cmd.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token)) incompleteFlags.Add(reader.GetInt64(0));
            Assert.That(incompleteFlags, Is.EqualTo([1L, 1L, 1L]));

            cmd.CommandText = """
                SELECT b.body_text FROM timeline_entry t
                JOIN content_blob b ON b.session_id=t.session_id AND b.content_id=t.primary_content_id
                WHERE t.session_id=$sid AND t.entry_kind='user' AND t.turn_id=$turn;
                """;
            cmd.Parameters.AddWithValue("$turn", turn.Id);
            Assert.That(await cmd.ExecuteScalarAsync(token), Is.EqualTo("question " + secret));
        }
        Assert.That(page.Items[0].Text, Is.EqualTo("question " + secret));
        Assert.That(page.Items[0].InvocationId, Is.Null);
    }

    [Test]
    public async Task ContentRecorder_UnknownResultMergesExecutionAndArtifactWarnings()
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var token = TestContext.CurrentContext.CancellationToken;
        var session = new ChatSession(Guid.NewGuid().ToString("N"), store.Root,
                                      new SessionModelIdentity("model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var turn = new SessionTurn("turn-art", "run artifact merge");
        var run = new SessionRun("run-art", session.Id, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("run artifact merge"));
        using var writer = store.CreateRawWriter(session.Id);
        var recorder = (SessionContentRunRecorder)writer.CreateRunRecorder(
            session.Id, turn.Id, run.Id, ct => writer.CommitAsync(session, context, ct), null)!;
        await recorder.StartAsync("sys", "run artifact merge", token);

        // 1) 含 TxA 的副作用调用 ExecutionIncomplete=true，同时 stdout 缺失、stderr 超 2 MiB：拼接既有告警与两条工件告警。
        var unknownCall = new ChatToolCall("unknown-art", "shell", "{}");
        await recorder.RecordAssistantAsync(ChatMessage.Assistant("", [unknownCall]), token);
        var unknownPrep = new ToolPreparation
        {
            ToolName = "shell", CallId = unknownCall.Id, Arguments = new JsonObject(),
            Capability = "process.execute", Summary = "run unknown", ExecutionPolicy = "backend=test"
        };
        await recorder.RecordPreparedAsync(unknownPrep, token);
        await recorder.RecordStructuredPermissionAsync(
            unknownPrep, PermissionDecision.Allow, SessionContentAuthorizationStatus.ExplicitlyAllowed,
            "allowed", null, token);
        var intentRecord = new ToolCallRecord
        {
            CallId = unknownPrep.CallId, InvocationId = "call-00000001", ToolName = unknownPrep.ToolName,
            Capability = unknownPrep.Capability, SideEffects = true, State = ToolCallExecutionState.UnknownResult
        };
        await writer.CommitExecutionIntentDeltaAsync(
            session, run, new ToolExecutionDelta(intentRecord, 0, [intentRecord], 0, IsExecutionIntent : true),
            completeProtocolBoundary : 2, pendingInspectionReason : "check unknown", token);
        var oversizedStderr = Path.Combine(store.Root, "big-stderr.txt");
        await File.WriteAllBytesAsync(oversizedStderr, new byte[2 * 1024 * 1024 + 1], token);
        await recorder.RecordResultAsync(unknownPrep, new ToolResult
        {
            Succeeded = false, ExecutionIncomplete = true, Content = "partial model text",
            Stdout = "kept stdout preview", Stderr = "kept stderr preview",
            StdoutArtifactPath = Path.Combine(store.Root, "absent-stdout.txt"),
            StderrArtifactPath = oversizedStderr
        }, token);

        // 2) 只读确认结果同时缺失 stdout/stderr 工件：拼接 "stdout: ...; stderr: ..."。
        var readOnlyCall = new ChatToolCall("readonly-art", "read", "{}");
        await recorder.RecordAssistantAsync(ChatMessage.Assistant("next", [readOnlyCall]), token);
        var readOnlyPrep = new ToolPreparation
        {
            ToolName = "read", CallId = readOnlyCall.Id, Arguments = new JsonObject(),
            Capability = "filesystem.read", Summary = "read files"
        };
        await recorder.RecordPreparedAsync(readOnlyPrep, token);
        await recorder.RecordResultAsync(readOnlyPrep, new ToolResult
        {
            Succeeded = true, Content = "model text", Stdout = "so preview", Stderr = "se preview",
            StdoutArtifactPath = Path.Combine(store.Root, "absent-so.txt"),
            StderrArtifactPath = Path.Combine(store.Root, "absent-se.txt")
        }, token);

        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, session.Id, token);
        var page = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                     SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes),
            token);
        var tools = page.Items.Where(item => item.Kind == SessionHistoryKind.Tool).ToArray();
        Assert.That(tools, Has.Length.EqualTo(2));
        var first = await catalog.ReadContentToolDetailsAsync(tools[0], SessionHistoryPagingLimits.MaxPageBytes, token);
        Assert.That(first.State, Is.EqualTo(nameof(ToolCallExecutionState.UnknownResult)));
        Assert.That(first.OutputIncomplete, Is.True);
        var isWindows = OperatingSystem.IsWindows();
        Assert.That(first.OutputWarning, Is.EqualTo(isWindows
            ? "tool execution is incomplete; retained output does not confirm overall completion; " +
              "stdout: artifact is missing; stderr: artifact exceeds 2 MiB limit"
            : "tool execution is incomplete; retained output does not confirm overall completion; " +
              "stdout: artifact could not be read; stderr: artifact could not be read"));
        Assert.That(first.Stdout, Is.EqualTo("kept stdout preview"));
        Assert.That(first.Stderr, Is.EqualTo("kept stderr preview"));
        Assert.That(first.Text, Is.EqualTo("partial model text"));

        var second = await catalog.ReadContentToolDetailsAsync(tools[1], SessionHistoryPagingLimits.MaxPageBytes, token);
        Assert.That(second.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(second.OutputIncomplete, Is.True);
        Assert.That(second.OutputWarning, Is.EqualTo(isWindows
            ? "stdout: artifact is missing; stderr: artifact is missing"
            : "stdout: artifact could not be read; stderr: artifact could not be read"));
        Assert.That(second.Stdout, Is.EqualTo("so preview"));
        Assert.That(second.Stderr, Is.EqualTo("se preview"));
        Assert.That(second.Text, Is.EqualTo("model text"));
    }

    [Test]
    public async Task ContentRecorder_ReadArtifactAggregateBudgetAndCancellation()
    {
        using var dir = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        const int twoMiB = 2 * 1024 * 1024;
        const int fourMiB = 4 * 1024 * 1024;
        var firstPath = Path.Combine(dir.Root, "first.bin");
        var secondPath = Path.Combine(dir.Root, "second.bin");
        var smallPath = Path.Combine(dir.Root, "small.bin");
        await File.WriteAllBytesAsync(firstPath, new byte[twoMiB], token);
        await File.WriteAllBytesAsync(secondPath, new byte[twoMiB], token);
        await File.WriteAllBytesAsync(smallPath, new byte[1024], token);

        var isWindows = OperatingSystem.IsWindows();
        var remaining = fourMiB;
        var first = await SessionContentRunRecorder.ReadArtifactAsync(firstPath, remaining, token);
        if (isWindows)
        {
            Assert.That(first.Warning, Is.Null);
            Assert.That(first.Text, Has.Length.EqualTo(twoMiB));
            Assert.That(first.BytesRead, Is.EqualTo(twoMiB));
            remaining -= first.BytesRead;

            var second = await SessionContentRunRecorder.ReadArtifactAsync(secondPath, remaining, token);
            Assert.That(second.Warning, Is.Null);
            Assert.That(second.BytesRead, Is.EqualTo(twoMiB));
            remaining -= second.BytesRead;
            Assert.That(remaining, Is.Zero);
        }
        else
        {
            Assert.That(first, Is.EqualTo(new SessionContentRunRecorder.ArtifactReadResult(
                null, "artifact could not be read", 0)));
            // 非 Windows 保守拒绝不扣减已读字节；显式置零验证 limit<=0 聚合预算分支跨平台一致。
            remaining = 0;
        }

        // 预算耗尽后即使是很小的工件也报告 4 MiB 聚合预算超限并保留预览（Text=null）。
        var third = await SessionContentRunRecorder.ReadArtifactAsync(smallPath, remaining, token);
        Assert.That(third, Is.EqualTo(new SessionContentRunRecorder.ArtifactReadResult(
            null, "aggregate 4 MiB artifact budget exceeded", 0)));

        // 聚合剩余额度小于单件上限、且工件字节数未超 2 MiB 时，超限原因也是聚合预算而非 2 MiB 单件上限。
        var partialBudget = await SessionContentRunRecorder.ReadArtifactAsync(smallPath, 512, token);
        Assert.That(partialBudget, Is.EqualTo(isWindows
            ? new SessionContentRunRecorder.ArtifactReadResult(null, "aggregate 4 MiB artifact budget exceeded", 512)
            : new SessionContentRunRecorder.ArtifactReadResult(null, "artifact could not be read", 0)));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        try
        {
            _ = await SessionContentRunRecorder.ReadArtifactAsync(smallPath, fourMiB, cts.Token);
            Assert.Fail("Expected OperationCanceledException from pre-cancelled token.");
        }
        catch (OperationCanceledException)
        {
            // 取消异常按契约原样传播，不被吞为工件读取告警。
        }

        // 路径含 NUL 统一映射为不可读；不存在路径在 Windows 映射为缺失，在非 Windows 保守映射为不可读。
        var invalidPath = await SessionContentRunRecorder.ReadArtifactAsync("bad\0path", fourMiB, token);
        Assert.That(invalidPath.Warning, Is.EqualTo("artifact could not be read"));
        Assert.That(invalidPath.Text, Is.Null);
        var missing = await SessionContentRunRecorder.ReadArtifactAsync(
            Path.Combine(dir.Root, "missing.txt"), fourMiB, token);
        Assert.That(missing.Warning, Is.EqualTo(isWindows ? "artifact is missing" : "artifact could not be read"));
        // 目录不是普通工件文件：拒绝读取并返回 artifact could not be read。
        var directoryAsFile = await SessionContentRunRecorder.ReadArtifactAsync(dir.Root, fourMiB, token);
        Assert.That(directoryAsFile,
                    Is.EqualTo(new SessionContentRunRecorder.ArtifactReadResult(null, "artifact could not be read", 0)));
    }

    [Test]
    public async Task ContentRecorder_RejectsDirectoryAndInvalidPathsWithIncompleteWarning()
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var token = TestContext.CurrentContext.CancellationToken;

        var dirSessionId = await RecordSingleReadOnlyResultAsync(store, new ToolResult
        {
            Succeeded = true, Content = "dir model view", Stdout = "kept dir preview", StdoutArtifactPath = store.Root
        }, token);
        var (projected, detail) = await ReadSingleToolAsync(store, dirSessionId, token);
        Assert.That(projected.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(projected.OutputIncomplete, Is.True);
        Assert.That(projected.OutputWarning, Is.EqualTo("stdout: artifact could not be read"));
        Assert.That(detail.Stdout, Is.EqualTo("kept dir preview"));
        Assert.That(detail.Text, Is.EqualTo("dir model view"));
        Assert.That(detail.OutputIncomplete, Is.True);
        Assert.That(detail.OutputWarning, Is.EqualTo("stdout: artifact could not be read"));

        var invalidSessionId = await RecordSingleReadOnlyResultAsync(store, new ToolResult
        {
            Succeeded = true, Content = "bad model view", Stdout = "kept bad preview", StdoutArtifactPath = "bad\0path"
        }, token);
        var (_, invalidDetail) = await ReadSingleToolAsync(store, invalidSessionId, token);
        Assert.That(invalidDetail.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(invalidDetail.Stdout, Is.EqualTo("kept bad preview"));
        Assert.That(invalidDetail.OutputIncomplete, Is.True);
        Assert.That(invalidDetail.OutputWarning, Is.EqualTo("stdout: artifact could not be read"));
    }

    [Test]
    public async Task ContentRecorder_ReadArtifactRejectsSymbolicLink()
    {
        using var store = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var targetPath = Path.Combine(workspace.Root, "target-secret.txt");
        const string targetContent = "target secret body that must not be read through link";
        await File.WriteAllTextAsync(targetPath, targetContent, token);
        var linkPath = Path.Combine(workspace.Root, "artifact-link.txt");
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Assert.Ignore($"Symbolic link creation is unavailable in this host environment ({ex.GetType().Name}): {ex.Message}");
        }

        var direct = await SessionContentRunRecorder.ReadArtifactAsync(linkPath, 4 * 1024 * 1024, token);
        Assert.That(direct,
                    Is.EqualTo(new SessionContentRunRecorder.ArtifactReadResult(null, "artifact could not be read", 0)));

        using (var cts = new CancellationTokenSource())
        {
            await cts.CancelAsync();
            try
            {
                _ = await SessionContentRunRecorder.ReadArtifactAsync(linkPath, 4 * 1024 * 1024, cts.Token);
                Assert.Fail("Expected OperationCanceledException for reparse-point artifact with cancelled token.");
            }
            catch (OperationCanceledException)
            {
            }
        }

        var sessionId = await RecordSingleReadOnlyResultAsync(store, new ToolResult
        {
            Succeeded = true, Content = "link model view", Stdout = "kept link preview", StdoutArtifactPath = linkPath
        }, token);
        var (projected, detail) = await ReadSingleToolAsync(store, sessionId, token);
        Assert.That(projected.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(projected.OutputIncomplete, Is.True);
        Assert.That(projected.OutputWarning, Is.EqualTo("stdout: artifact could not be read"));
        Assert.That(detail.Stdout, Is.EqualTo("kept link preview"));
        Assert.That(detail.Stdout, Is.Not.EqualTo(targetContent));
        Assert.That(detail.OutputIncomplete, Is.True);
        Assert.That(detail.OutputWarning, Is.EqualTo("stdout: artifact could not be read"));
    }

    [Test]
    public void ConfirmedResultCanonicalPayloadExtensionSlotsDoNotCollide()
    {
        const string goldenDefaultHash = "6bceef63a148e9f9585d44853835f5d659629db52ff4d38e41587db4f4996a30";
        static string Hash(string? policy = null, string? warn = null, bool incomplete = false)
        {
            var fact = new SettleToolConfirmedResultFact(
                "turn-canon", "run-canon", "call-00000001", true, "proto", "ui", "so", "se", 0, false, false, null,
                "evt-canon", McpObservationTerminal : null, McpObservationEventId : null,
                ExecutionPolicy : policy, OutputWarning : warn, OutputIncomplete : incomplete);
            return SessionContentIncrementalStore.BuildCanonicalBatchPayload(
                new SessionContentBatchRequest("0123456789abcdef0123456789abcdef", "commit-canon-1", 7,
                                               1_700_000_000_000, [fact]));
        }

        // 默认组合完全不追加扩展字段，保持历史编码摘要字节不变。
        var defaultHash = Hash();
        Assert.That(defaultHash, Is.EqualTo(goldenDefaultHash));

        // 审查给出的碰撞对 A/B，以及扩展标记与 ExecutionPolicy 字面值相同的组合均不得碰撞。
        var hashes = new[]
        {
            defaultHash,
            Hash(policy : "outputIncomplete", warn : null, incomplete : false),
            Hash(policy : null, warn : null, incomplete : true),
            Hash(policy : "settle-ext-v1", warn : null, incomplete : false),
            Hash(policy : null, warn : "outputIncomplete", incomplete : false),
            Hash(policy : "outputIncomplete", warn : "outputIncomplete", incomplete : true)
        };
        Assert.That(hashes[1], Is.Not.EqualTo(hashes[2]));
        Assert.That(hashes[3], Is.Not.EqualTo(hashes[2]));
        Assert.That(hashes.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(hashes.Length));
    }

    [Test]
    public async Task ContentRecorder_ReadArtifactRejectsAncestorJunction()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("mklink junction test requires Windows.");

        using var store = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var realParent = Path.Combine(workspace.Root, "real-parent");
        Directory.CreateDirectory(realParent);
        const string targetContent = "ancestor junction target content";
        var realFile = Path.Combine(realParent, "real-output.txt");
        await File.WriteAllTextAsync(realFile, targetContent, token);

        var junctionPath = Path.Combine(workspace.Root, "linked-parent");
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /c mklink /J \"{junctionPath}\" \"{realParent}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using (var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start mklink."))
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdoutTask, stderrTask);
            await process.WaitForExitAsync(token);
            Assert.That(process.ExitCode, Is.Zero,
                        $"mklink /J failed: {stdoutTask.Result} {stderrTask.Result}");
        }

        try
        {
            var direct = await SessionContentRunRecorder.ReadArtifactAsync(
                Path.Combine(junctionPath, "real-output.txt"), 4 * 1024 * 1024, token);
            Assert.That(direct,
                        Is.EqualTo(new SessionContentRunRecorder.ArtifactReadResult(null, "artifact could not be read", 0)));

            // 同一物理文件走真实父目录路径可正常读取，证明仅拒绝含联接点的祖先路径。
            var realDirect = await SessionContentRunRecorder.ReadArtifactAsync(realFile, 4 * 1024 * 1024, token);
            Assert.That(realDirect.Warning, Is.Null);
            Assert.That(realDirect.Text, Is.EqualTo(targetContent));

            var sessionId = await RecordSingleReadOnlyResultAsync(store, new ToolResult
            {
                Succeeded = true, Content = "junction model view", Stdout = "kept junction preview",
                StdoutArtifactPath = Path.Combine(junctionPath, "real-output.txt")
            }, token);
            var (projected, detail) = await ReadSingleToolAsync(store, sessionId, token);
            Assert.That(projected.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
            Assert.That(projected.OutputIncomplete, Is.True);
            Assert.That(projected.OutputWarning, Is.EqualTo("stdout: artifact could not be read"));
            Assert.That(detail.Stdout, Is.EqualTo("kept junction preview"));
            Assert.That(detail.OutputIncomplete, Is.True);
            Assert.That(detail.OutputWarning, Is.EqualTo("stdout: artifact could not be read"));
        }
        finally
        {
            if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, recursive : false);
        }

        Assert.That(File.Exists(realFile), Is.True, "删除目录联接点不得影响真实目标目录中的文件");
    }

    [Test]
    public async Task ContentRecorder_OpenArtifactStreamBlocksParentRenameWhileHeld()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("Windows ancestor directory handle pinning test.");
        using var dir = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var parentDir = Path.Combine(dir.Root, "parent");
        Directory.CreateDirectory(parentDir);
        var filePath = Path.Combine(parentDir, "artifact.txt");
        await File.WriteAllTextAsync(filePath, "pinned artifact content", token);
        var renamedDir = Path.Combine(dir.Root, "parent-renamed");

        var (stream, pins) = SessionContentRunRecorder.OpenArtifactStream(filePath);
        try
        {
            Assert.Throws<IOException>(() => Directory.Move(parentDir, renamedDir));
            Assert.That(Directory.Exists(parentDir), Is.True);
            Assert.That(Directory.Exists(renamedDir), Is.False);
        }
        finally
        {
            stream.Dispose();
            if (pins is not null)
                foreach (var pin in pins) pin.Dispose();
        }

        // 释放流与祖先固定句柄后父目录恢复可重命名。
        Directory.Move(parentDir, renamedDir);
        Assert.That(Directory.Exists(renamedDir), Is.True);
        Assert.That(File.Exists(Path.Combine(renamedDir, "artifact.txt")), Is.True);
    }

    private static async Task<string> RecordSingleReadOnlyResultAsync(
        V3TestSessionStore store, ToolResult result, CancellationToken token)
    {
        var session = new ChatSession(Guid.NewGuid().ToString("N"), store.Root,
                                      new SessionModelIdentity("model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var turn = new SessionTurn(Guid.NewGuid().ToString("N"), "read artifact");
        var run = new SessionRun(Guid.NewGuid().ToString("N"), session.Id, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("read artifact"));
        using (var writer = store.CreateRawWriter(session.Id))
        {
            var recorder = (SessionContentRunRecorder)writer.CreateRunRecorder(
                session.Id, turn.Id, run.Id, ct => writer.CommitAsync(session, context, ct), null)!;
            await recorder.StartAsync("sys", "read artifact", token);
            var call = new ChatToolCall("call-read-1", "read", "{}");
            await recorder.RecordAssistantAsync(ChatMessage.Assistant("", [call]), token);
            var prep = new ToolPreparation
            {
                ToolName = "read", CallId = call.Id, Arguments = new JsonObject(),
                Capability = "filesystem.read", Summary = "read artifact"
            };
            await recorder.RecordPreparedAsync(prep, token);
            await recorder.RecordResultAsync(prep, result, token);
        }
        store.AssertNoLegacyArtifacts();
        return session.Id;
    }

    private static async Task<(SessionHistoryItem Projected, SessionHistoryItem Detail)> ReadSingleToolAsync(
        V3TestSessionStore store, string sessionId, CancellationToken token)
    {
        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token);
        var page = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                     SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes),
            token);
        var projected = page.Items.Single(item => item.Kind == SessionHistoryKind.Tool);
        var detail = await catalog.ReadContentToolDetailsAsync(projected, SessionHistoryPagingLimits.MaxPageBytes, token);
        return (projected, detail);
    }
}
