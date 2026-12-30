using TinyHarness.Tests.SessionStorage.R6;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Exceptions;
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
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public sealed class SessionHistoryTests
{
    [Test]
    public void SessionHistoryItemRoundTripsThroughGeneratedJsonMetadata()
    {
        var item = new SessionHistoryItem
        {
            Id               = "session:run:call:tool",
            Sequence         = 17,
            SessionId        = "session",
            TurnId           = "turn",
            RunId            = "run",
            Kind             = SessionHistoryKind.Tool,
            Text             = "Applied patch to one file.",
            CallId           = "call",
            InvocationId     = "call-00000001",
            ToolName         = "apply_patch",
            ArgumentsJson    = "{\"patch\":\"redacted presentation input\"}",
            Capability       = "filesystem.write",
            Summary          = "update src/example.cs",
            TargetPaths      = ["src/example.cs"],
            ExecutionPolicy  = "backend=host",
            Approval         = "allow once",
            State            = "confirmed result",
            Succeeded        = true,
            ExitCode         = 0,
            TimedOut         = false,
            OutputTruncated  = true,
            Stdout           = "bounded stdout",
            Stderr           = "bounded stderr",
            PatchChanges     = [new PatchChange("src/example.cs", "updated", "@@ -1 +1 @@", "applied")],
            OutputIncomplete = true
        };

        var json     = JsonSerializer.Serialize(item, SessionHistoryJsonContext.Default.SessionHistoryItem);
        var restored = JsonSerializer.Deserialize(json, SessionHistoryJsonContext.Default.SessionHistoryItem);

        Assert.That(restored, Is.Not.Null);
        var roundTripJson = JsonSerializer.Serialize(restored, SessionHistoryJsonContext.Default.SessionHistoryItem);
        using var document = JsonDocument.Parse(json);
        using var roundTripDocument = JsonDocument.Parse(roundTripJson);
        Assert.That(JsonElement.DeepEquals(document.RootElement, roundTripDocument.RootElement), Is.True);
        Assert.That(document.RootElement.TryGetProperty("payload", out _), Is.False);
        Assert.That(document.RootElement.GetProperty("kind").GetString(), Is.EqualTo("tool"));
        Assert.That(document.RootElement.GetProperty("patchChanges")[0].GetProperty("path").GetString(),
                    Is.EqualTo("src/example.cs"));
    }

    // 旧记录器的 JSONL 批次同时包含 history 与 audit，须独立验证两种载荷的原文和脱敏边界。
    [Test]
    public async Task Recorder_PreservesLocalHistoryAndArtifactsWhileRedactingAudit()
    {
        using var    dir        = new TestTempDir();
        const string secret     = "artifact-secret-value";
        const string fullOutput = "before " + secret + " after";
        var          sessionId  = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sessionId, dir.Root,
                                      new SessionModelIdentity("model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var turn = new SessionTurn("turn-id", "question " + secret);
        var run  = new SessionRun("run-id", session.Id, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        run.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "answer" });
        var context = new ConversationContext();
        context.Append(ChatMessage.System("system"));
        context.Append(ChatMessage.User("question " + secret));
        context.Append(ChatMessage.Assistant("answer"));
        var       secrets       = new Dictionary<string, string> { ["KEY"] = secret };
        using var writer        = new SessionStoreWriter(dir.Root, session.Id, secrets);
        var       published     = new List<SessionHistoryItem>();
        var       publishErrors = new List<Exception>();
        var       artifactPath  = Path.Combine(dir.Root, "full-output.txt");
        await File.WriteAllTextAsync(artifactPath, fullOutput);
        var recorder = new SessionLogRunRecorder(writer, session.Id, turn.Id, run.Id,
                                                 token => writer.CommitAsync(session, context, token), secrets,
                                                 (item, _) =>
                                                 {
                                                     published.Add(item);
                                                     throw new InvalidOperationException("display unavailable");
                                                 }, publishErrors.Add);
        const string laterSecret = "key-added-after-construction";
        secrets["LATER_KEY"] = laterSecret;

        await recorder.StartAsync("system", "question " + secret, CancellationToken.None);
        var call = new ChatToolCall("call-id", "shell",
                                    " {\"command\":\"echo\",\"token\":\"example\",\"_plan\":\"private\"} ");
        await recorder.RecordAssistantAsync(ChatMessage.Assistant("processing", [call]), CancellationToken.None);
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
        await recorder.RecordPreparedAsync(preparation, CancellationToken.None);
        await recorder.RecordPermissionAsync(preparation, PermissionDecision.Allow, "allowed", CancellationToken.None);
        var firstResult = new ToolResult
        {
            Succeeded          = false,
            OutputTruncated    = true,
            Stdout             = "preview",
            StdoutArtifactPath = artifactPath,
            PatchChanges =
            [
                new PatchChange("confirmed.txt", "modify", "confirmed diff " + secret, PatchChange.ConfirmedState),
                new PatchChange("unknown.txt", "modify", "partial diff", PatchChange.UnknownState)
            ]
        };
        await recorder.RecordResultAsync(preparation, firstResult, CancellationToken.None);
        var sequenceAfterResult = writer.CommitSequence;
        await TestAssert.ThrowsAsync<InvalidOperationException>(() => recorder.RecordResultAsync(preparation,
                                                                    firstResult, CancellationToken.None));
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => recorder.RecordAssistantAsync(ChatMessage.Assistant("duplicate", [call, call]), CancellationToken.None));
        Assert.That(writer.CommitSequence, Is.EqualTo(sequenceAfterResult));
        File.Delete(artifactPath);
        var missingCall = new ChatToolCall(call.Id, "shell", "{\"command\":\"echo\"}");
        await recorder.RecordAssistantAsync(ChatMessage.Assistant("another process", [missingCall]),
                                            CancellationToken.None);
        var missingPreparation = new ToolPreparation
        {
            ToolName        = preparation.ToolName,
            CallId          = missingCall.Id,
            Arguments       = preparation.Arguments,
            Capability      = preparation.Capability,
            Summary         = preparation.Summary,
            TargetPaths     = preparation.TargetPaths,
            ExecutionPolicy = preparation.ExecutionPolicy
        };
        await recorder.RecordPreparedAsync(missingPreparation, CancellationToken.None);
        var sequenceBeforeLateConfirmation = writer.CommitSequence;
        var duplicate =
            await TestAssert.ThrowsAsync<InvalidOperationException>(() => recorder.RecordResultAsync(preparation,
                                                                        firstResult, CancellationToken.None));
        Assert.That(duplicate.Message, Does.Contain("call-00000001"));
        Assert.That(writer.CommitSequence, Is.EqualTo(sequenceBeforeLateConfirmation));
        await recorder.RecordResultAsync(missingPreparation, new ToolResult
        {
            Succeeded          = true,
            OutputTruncated    = true,
            Stdout             = "bounded preview",
            StdoutArtifactPath = Path.Combine(dir.Root, "missing-output.txt")
        }, CancellationToken.None);
        var sequenceAfterSecondResult = writer.CommitSequence;
        duplicate =
            await TestAssert.ThrowsAsync<InvalidOperationException>(() => recorder.RecordResultAsync(missingPreparation,
                                                                        firstResult, CancellationToken.None));
        Assert.That(duplicate.Message, Does.Contain("call-00000002"));
        Assert.That(writer.CommitSequence, Is.EqualTo(sequenceAfterSecondResult));
        var oversizedCall = new ChatToolCall("call-oversized", "shell", "{\"command\":\"echo\"}");
        await recorder.RecordAssistantAsync(ChatMessage.Assistant("oversized process", [oversizedCall]),
                                            CancellationToken.None);
        var oversizedPreparation = new ToolPreparation
        {
            ToolName        = preparation.ToolName,
            CallId          = oversizedCall.Id,
            Arguments       = preparation.Arguments,
            Capability      = preparation.Capability,
            Summary         = preparation.Summary,
            TargetPaths     = preparation.TargetPaths,
            ExecutionPolicy = preparation.ExecutionPolicy
        };
        await recorder.RecordPreparedAsync(oversizedPreparation, CancellationToken.None);
        var oversizedArtifactPath = Path.Combine(dir.Root, "oversized-output.txt");
        await File.WriteAllBytesAsync(oversizedArtifactPath, new byte[2 * 1024 * 1024 + 1]);
        await recorder.RecordResultAsync(oversizedPreparation, new ToolResult
        {
            Succeeded          = true,
            OutputTruncated    = true,
            Stdout             = "bounded preview",
            StdoutArtifactPath = oversizedArtifactPath
        }, CancellationToken.None);
        writer.Dispose();

        var lines = await File.ReadAllLinesAsync(writer.SnapshotPath);
        var batches = lines
                     .Select(line => JsonSerializer.Deserialize(line, SessionLogJsonContext.Default.SessionLogBatch)!)
                     .ToArray();
        var historyRecords = batches.SelectMany(batch => batch.Records)
                                    .Where(record => record.Kind == "history").ToArray();
        var auditRecords = batches.SelectMany(batch => batch.Records)
                                  .Where(record => record.Kind == "audit")
                                  .Select(record =>
                                              record.Payload.Deserialize(PersistenceJsonContext.Default.AuditRecord)!)
                                  .ToArray();
        var savedItems = historyRecords.Select(record => record.Payload.Deserialize(
                                                SessionHistoryJsonContext.Default.SessionHistoryItem)!).ToArray();
        var savedTools = savedItems.Where(item => item.Kind == SessionHistoryKind.Tool).ToArray();
        var savedTool  = savedTools[0];

        Assert.That(published.Any(item => item.Kind == SessionHistoryKind.User), Is.True);
        Assert.That(publishErrors, Has.Count.EqualTo(7));
        Assert.That(savedItems.Select(item => item.Kind),
                    Is.EqualTo(["user", "process", "tool", "process", "tool", "process", "tool"]));
        Assert.That(savedTool.State, Is.EqualTo(nameof(ToolCallExecutionState.UnknownResult)));
        Assert.That(savedTool.Succeeded, Is.False);
        Assert.That(savedTool.Stdout, Is.EqualTo(fullOutput));
        Assert.That(savedTool.PatchChanges![0].Diff, Is.EqualTo("confirmed diff " + secret));
        Assert.That(savedTool.OutputIncomplete, Is.False);
        Assert.That(savedTool.OutputWarning, Is.Null);
        Assert.That(savedTool.PatchChanges!.Select(change => change.State),
                    Is.EqualTo([PatchChange.ConfirmedState, PatchChange.UnknownState]));
        Assert.That(savedTool.ArgumentsJson, Is.EqualTo(call.ArgumentsJson));
        Assert.That(savedTools.Select(item => item.InvocationId),
                    Is.EqualTo(["call-00000001", "call-00000002", "call-00000003"]));
        Assert.That(savedItems.All(item => item.Sequence > 1 && !string.IsNullOrWhiteSpace(item.Id)), Is.True);
        Assert.That(savedTools[1].State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(savedTools[1].OutputIncomplete, Is.True);
        Assert.That(savedTools[1].OutputWarning, Is.EqualTo("stdout: artifact is missing"));
        Assert.That(savedTools[1].Stdout, Is.EqualTo("bounded preview"));
        Assert.That(savedTools[2].OutputIncomplete, Is.True);
        Assert.That(savedTools[2].OutputWarning, Is.EqualTo("stdout: artifact exceeds 2 MiB limit"));
        Assert.That(savedTools[2].Stdout, Is.EqualTo("bounded preview"));
        var liveToolJson = JsonSerializer.SerializeToElement(published.Single(item => item.Id == savedTool.Id),
                                                             SessionHistoryJsonContext.Default.SessionHistoryItem);
        var savedToolJson = JsonSerializer.SerializeToElement(savedTool,
                                                              SessionHistoryJsonContext.Default.SessionHistoryItem);
        Assert.That(JsonElement.DeepEquals(liveToolJson, savedToolJson), Is.True);
        Assert.That(auditRecords.Any(item => item is
        {
            Kind: "tool.permission", Decision: "Allow", ExecutionPolicy: "backend=test"
        }), Is.True);
        Assert.That(auditRecords.Any(item => item is { Kind: "tool.result", ExecutionPolicy: "backend=test" }),
                    Is.True);
        Assert.That(auditRecords.Where(item => item.Kind == "tool.result").Select(item => item.InvocationId),
                    Is.EqualTo(savedTools.Select(item => item.InvocationId)));
        var historyJson = string.Join(Environment.NewLine,
                                      historyRecords.Select(record => record.Payload.GetRawText()));
        Assert.That(historyJson, Does.Contain(secret));
        Assert.That(savedItems[0].Text, Is.EqualTo("question " + secret));
        Assert.That(auditRecords.Where(item => item.Summary is not null)
                                .All(item => !item.Summary!.Contains(secret, StringComparison.Ordinal) &&
                                             !item.Summary.Contains(laterSecret, StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public async Task HostPersistsPrepareFailureHistoryAsKnownNotStartedAfterRestart()
    {
        using var dir    = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("missing", "{\"token\":\"hidden\"}"));
        client.Enqueue(FakeChatClient.Text("tool unavailable"));
        using var host = NewHost(dir, client, new ToolRegistry([]));

        var run       = await host.SubmitTurnAsync("try missing tool", CancellationToken.None);
        var sessionId = host.Session.Id;
        host.Dispose();
        var restored = await RestoreStoredSessionAsync(dir, sessionId);
        var page = await ReadPageAsync(dir, sessionId);
        var item = page.Items.Single(entry => entry.Kind == SessionHistoryKind.Tool);

        Assert.That(run.Result!.ToolExecutions, Is.Zero);
        Assert.That(run.Result.PersistenceWarning, Is.Null);
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.Session.Turns.Single().Runs.Single().Result!.ToolCalls!.Single().State,
                    Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        Assert.That(item.State, Is.EqualTo(nameof(ToolCallExecutionState.KnownNotStarted)));
        Assert.That(item.PreparationError, Does.Contain("Unknown tool"));
        Assert.That(item.Succeeded, Is.Null);
        Assert.That(item.ExitCode, Is.Null);
        var catalog = await SessionHistoryCatalog.OpenContentAsync(dir.Database, sessionId, default);
        Assert.That(await catalog.ReadContentToolArgumentsAsync(item.Id, SessionHistoryPagingLimits.MaxPageBytes, default),
                    Is.EqualTo("{\"token\":\"hidden\"}"));
    }

    [Test]
    public async Task HostPersistsPermissionDenialImmediatelyWithoutStartingTool()
    {
        using var dir    = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("write_test", "{\"path\":\"file.txt\"}"));
        client.Enqueue(FakeChatClient.Text("permission denied"));
        var       tool = new HistoryTestTool(dir.Root);
        using var host = NewHost(dir, client, new ToolRegistry([tool]), new DenyHistoryApprover());

        var run       = await host.SubmitTurnAsync("try write", CancellationToken.None);
        var sessionId = host.Session.Id;
        host.Dispose();
        var restored = await RestoreStoredSessionAsync(dir, sessionId);
        var page = await ReadPageAsync(dir, sessionId);
        var item = page.Items.Single(entry => entry.Kind == SessionHistoryKind.Tool);

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run.Result.PersistenceWarning, Is.Null);
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.Session.Turns.Single().Runs.Single().Result!.ToolCalls!.Single().State,
                    Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        Assert.That(tool.ExecuteCount, Is.Zero);
        Assert.That(item.State, Is.EqualTo(nameof(ToolCallExecutionState.KnownNotStarted)));
        Assert.That(item.Approval, Does.Contain("Permission denied by the approver"));
        Assert.That(item.Succeeded, Is.Null);
        Assert.That(item.ExitCode, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task HostPersistsReusedRawCallIdAcrossRoundsAndRestores(bool firstPreparationFails)
    {
        using var    dir       = await V3TestSessionStore.CreateAsync();
        const string rawCallId = "provider-reused-call";
        var          client    = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall(firstPreparationFails ? "missing" : "write_test", "{}", rawCallId));
        client.Enqueue(FakeChatClient.ToolCall("write_test", "{}", rawCallId));
        client.Enqueue(FakeChatClient.Text("finished"));
        var       tool   = new HistoryTestTool(dir.Root);
        var       events = new HistoryCollectingSink();
        using var host   = NewHost(dir, client, new ToolRegistry([tool]), new AllowHistoryApprover(), events);

        var run         = await host.SubmitTurnAsync("repeat provider call id", CancellationToken.None);
        var sessionId   = host.Session.Id;
        host.Dispose();
        var restored = await RestoreStoredSessionAsync(dir, sessionId);
        var page = await ReadPageAsync(dir, sessionId);
        var tools      = page.Items.Where(item => item.Kind == SessionHistoryKind.Tool).ToArray();
        var executions = restored.Session.Turns.Single().Runs.Single().Result!.ToolCalls!;

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run.Result.PersistenceWarning, Is.Null);
        Assert.That(tool.ExecuteCount, Is.EqualTo(firstPreparationFails ? 1 : 2));
        Assert.That(page.Warning, Is.Null);
        Assert.That(page.HasEarlier, Is.False);
        Assert.That(page.HasLater, Is.False);
        Assert.That(page.Items.Select(item => item.Kind),
                    Is.EqualTo(["user", "process", "tool", "process", "tool", "final"]));
        Assert.That(events.Items.Select(item => item.Id), Is.EqualTo(page.Items.Select(item => item.Id)));
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.RewoundTail, Is.False);
        Assert.That(tools.Select(item => item.InvocationId),
                    Is.EqualTo(["call-00000001", "call-00000002"]));
        Assert.That(tools.Select(item => item.CallId), Is.EqualTo([rawCallId, rawCallId]));
        Assert.That(executions.Select(item => item.InvocationId), Is.EqualTo(tools.Select(item => item.InvocationId)));
        Assert.That(executions.Select(item => item.State.ToString()), Is.EqualTo(tools.Select(item => item.State)));
        Assert.That(tools[0].State, Is.EqualTo(firstPreparationFails
                                                   ? nameof(ToolCallExecutionState.KnownNotStarted)
                                                   : nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(tools[0].PreparationError, firstPreparationFails ? Does.Contain("Unknown tool") : Is.Null);
        Assert.That(tools[0].Succeeded, firstPreparationFails ? Is.Null : Is.True);
        Assert.That(tools[0].ExitCode, firstPreparationFails ? Is.Null : Is.EqualTo(0));
        Assert.That(tools[1].State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(tools[1].Succeeded, Is.True);
        Assert.That(restored.Context.Messages.SelectMany(message => message.ToolCalls ?? [])
                            .Select(call => call.Id), Is.EqualTo([rawCallId, rawCallId]));
        var catalog = await SessionHistoryCatalog.OpenContentAsync(dir.Database, sessionId, default);
        foreach (var projected in page.Items)
        {
            var live = events.Items.Single(item => item.Id == projected.Id);
            Assert.That(projected.Summary, Is.EqualTo(live.Summary));
            Assert.That(projected.ExecutionPolicy, Is.EqualTo(live.ExecutionPolicy));
            Assert.That(projected.TargetPaths, Is.EqualTo(live.TargetPaths));
            Assert.That(projected.ExitCode, Is.EqualTo(live.ExitCode));
            var saved = projected.Kind == SessionHistoryKind.Tool
                ? await catalog.ReadContentToolDetailsAsync(projected, SessionHistoryPagingLimits.MaxPageBytes, default)
                : projected;
            var liveJson = JsonSerializer.SerializeToElement(live, SessionHistoryJsonContext.Default.SessionHistoryItem);
            var savedJson = JsonSerializer.SerializeToElement(saved, SessionHistoryJsonContext.Default.SessionHistoryItem);
            Assert.That(JsonElement.DeepEquals(liveJson, savedJson), Is.True, saved.Id);
        }

        await using var db = await dir.OpenConnectionAsync();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT display_entry_id FROM timeline_entry WHERE session_id = $id
            ORDER BY first_commit_position, first_event_index
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetString(0));
        Assert.That(ids, Is.EqualTo(page.Items.Select(item => item.Id)));
        await reader.DisposeAsync();
        command.CommandText = """
            SELECT c.invocation_id, c.exit_code, o.body_text, err.body_text
            FROM tool_call c
            LEFT JOIN content_blob o ON o.session_id=c.session_id AND o.content_id=c.stdout_content_id
            LEFT JOIN content_blob err ON err.session_id=c.session_id AND err.content_id=c.stderr_content_id
            WHERE c.session_id=$id AND c.outcome='ConfirmedResult' ORDER BY c.declaration_ordinal
            """;
        await using (var results = await command.ExecuteReaderAsync())
        {
            foreach (var invocation in firstPreparationFails
                         ? new[] { "call-00000002" }
                         : new[] { "call-00000001", "call-00000002" })
            {
                Assert.That(await results.ReadAsync(), Is.True);
                Assert.That(results.GetString(0), Is.EqualTo(invocation));
                Assert.That(results.GetInt32(1), Is.Zero);
                Assert.That(results.GetString(2), Is.EqualTo("test stdout"));
                Assert.That(results.GetString(3), Is.EqualTo("test stderr"));
            }
            Assert.That(await results.ReadAsync(), Is.False);
        }
        var audit = await ReadToolEventsAsync(dir, sessionId);
        foreach (var item in tools.Where(item => item.Succeeded is not null))
        {
            var invocationAudit = audit.Where(record => record.InvocationId == item.InvocationId).ToArray();
            Assert.That(invocationAudit.Select(record => record.Kind),
                        Is.EqualTo(["Prepared", "Authorized", "IntentCommitted", "ConfirmedResult"]));
            Assert.That(invocationAudit.All(record => record.CallId == rawCallId), Is.True);
        }

        if (firstPreparationFails)
        {
            var notStarted = audit.Single(record => record.Kind == "KnownNotStarted");
            Assert.That(notStarted.InvocationId, Is.EqualTo("call-00000001"));
            Assert.That(notStarted.Status, Is.EqualTo(nameof(ToolCallExecutionState.KnownNotStarted)));
        }
    }

    private static async Task<SessionRestoration> RestoreStoredSessionAsync(V3TestSessionStore directory, string sessionId)
    {
        var snapshot = await directory.ReadAsync(sessionId, CancellationToken.None);
        Assert.That(snapshot, Is.Not.Null);
        return SessionResume.Restore(snapshot!, directory.Root,
                                     new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                              ChatApiKind.ChatCompletions),
                                     "history test system prompt");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task HostPersistsEveryNotStartedCallInRoundOrderBeforeRetry(bool invalidFirst)
    {
        using var dir    = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(
        [
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0,
                ToolCallId             = invalidFirst ? "invalid" : "reused",
                ToolCallFunctionName   = invalidFirst ? "missing" : "write_test",
                ToolCallArgumentsDelta = "{}"
            },
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1,
                ToolCallId             = invalidFirst ? "reused" : "invalid",
                ToolCallFunctionName   = invalidFirst ? "write_test" : "missing",
                ToolCallArgumentsDelta = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        client.Enqueue(FakeChatClient.ToolCall("write_test", "{}", "reused"));
        client.Enqueue(FakeChatClient.Text("finished"));
        var       tool   = new HistoryTestTool(dir.Root);
        var       events = new HistoryCollectingSink();
        using var host   = NewHost(dir, client, new ToolRegistry([tool]), new AllowHistoryApprover(), events);

        var run       = await host.SubmitTurnAsync("retry the invalid round", CancellationToken.None);
        var sessionId = host.Session.Id;
        host.Dispose();
        var restored = await RestoreStoredSessionAsync(dir, sessionId);
        var page = await ReadPageAsync(dir, sessionId);
        var tools = page.Items.Where(item => item.Kind == SessionHistoryKind.Tool).ToArray();

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run.Result.PersistenceWarning, Is.Null);
        Assert.That(tool.ExecuteCount, Is.EqualTo(1));
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(page.Warning, Is.Null);
        Assert.That(page.Items.Select(item => item.Kind),
                    Is.EqualTo(["user", "process", "tool", "tool", "process", "tool", "final"]));
        Assert.That(events.Items.Select(item => item.Id), Is.EqualTo(page.Items.Select(item => item.Id)));
        Assert.That(tools.Select(item => item.InvocationId),
                    Is.EqualTo(["call-00000001", "call-00000002", "call-00000003"]));
        Assert.That(tools.Select(item => item.State), Is.EqualTo([
            nameof(ToolCallExecutionState.KnownNotStarted), nameof(ToolCallExecutionState.KnownNotStarted),
            nameof(ToolCallExecutionState.ConfirmedResult)
        ]));
        Assert.That(tools.Take(2)
                         .All(item => item.Succeeded is null && item.ExitCode is null && !item.OutputIncomplete),
                    Is.True);
        Assert.That(tools[invalidFirst ? 0 : 1].PreparationError, Does.Contain("Unknown tool"));
        Assert.That(tools[invalidFirst ? 1 : 0].PreparationError, Is.Null);
        Assert.That(tools[2].Succeeded, Is.True);
        Assert.That(restored.Session.Turns.Single().Runs.Single().Result!.ToolCalls!.Select(item => item.InvocationId),
                    Is.EqualTo(tools.Select(item => item.InvocationId)));
    }

    [Test]
    public async Task HostRetainsConfirmedFileFactsButRestoresIncompleteInvocationAsUnknown()
    {
        using var dir    = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls("write_test", 2, "partial"));
        var       tool = new HistoryTestTool(dir.Root, true);
        using var host = NewHost(dir, client, new ToolRegistry([tool]), new AllowHistoryApprover());

        var run         = await host.SubmitTurnAsync("cancel between files", CancellationToken.None);
        var sessionId   = host.Session.Id;
        host.Dispose();
        var restored = await RestoreStoredSessionAsync(dir, sessionId);
        var page = await ReadPageAsync(dir, sessionId);
        var tools = page.Items.Where(item => item.Kind == SessionHistoryKind.Tool).ToArray();

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
        Assert.That(run.Result.PersistenceWarning, Is.Null);
        Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
        Assert.That(tool.ExecuteCount, Is.EqualTo(1));
        Assert.That(page.Warning, Is.Null);
        Assert.That(tools, Has.Length.EqualTo(2));
        Assert.That(tools[0].InvocationId, Is.EqualTo("call-00000001"));
        Assert.That(tools[0].State, Is.EqualTo(nameof(ToolCallExecutionState.UnknownResult)));
        Assert.That(tools[0].Succeeded, Is.False);
        Assert.That(tools[0].OutputIncomplete, Is.True);
        Assert.That(tools[0].OutputWarning,
                    Is.EqualTo("tool execution is incomplete; retained output does not confirm overall completion"));
        var catalog = await SessionHistoryCatalog.OpenContentAsync(dir.Database, sessionId, default);
        var detail = await catalog.ReadContentToolDetailsAsync(tools[0], SessionHistoryPagingLimits.MaxPageBytes, default);
        Assert.That(detail.PatchChanges, Has.Count.EqualTo(1));
        Assert.That(detail.PatchChanges![0].State, Is.EqualTo(PatchChange.ConfirmedState));
        Assert.That(detail.PatchChanges![0].Diff, Is.EqualTo("confirmed first-file diff"));
        Assert.That(async () => await catalog.ReadContentToolDetailsAsync(tools[0], 1, default),
                    Throws.TypeOf<SessionStoreException>());
        Assert.That(tools[1].State, Is.EqualTo(nameof(ToolCallExecutionState.KnownNotStarted)));
        Assert.That(restored.NeedsInspection, Is.Not.Null);
        Assert.That(restored.Session.Turns.Single().Runs.Single().Result!.ToolCalls!.Select(item => item.State),
                    Is.EqualTo([ToolCallExecutionState.UnknownResult, ToolCallExecutionState.KnownNotStarted]));
        var audit = (await ReadToolEventsAsync(dir, sessionId)).Single(record => record.Kind == "UnknownResult");
        Assert.That(audit.InvocationId, Is.EqualTo(tools[0].InvocationId));
        Assert.That(audit.Status, Is.EqualTo(tools[0].State));
    }

    private static async Task<List<(string InvocationId, string CallId, string Kind, string Status)>> ReadToolEventsAsync(
        V3TestSessionStore store, string sessionId)
    {
        await using var db = await store.OpenConnectionAsync();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT e.invocation_id, c.call_id, e.event_kind, e.outcome_after
            FROM tool_call_event e JOIN tool_call c USING(session_id, run_id, invocation_id)
            WHERE e.session_id = $id AND e.event_kind <> 'Declared'
            ORDER BY e.commit_position, e.event_index
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        var events = new List<(string, string, string, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            events.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return events;
    }

    [TestCase("denied")]
    [TestCase("unavailable")]
    [TestCase("not-started")]
    [TestCase("host-image")]
    public async Task ToolDiagnosticsRedactSecretsWithoutChangingProtocol(string scenario)
    {
        const string secret = "synthetic-diagnostic-secret";
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var session = new ChatSession(Guid.NewGuid().ToString("N"), store.Root,
                                      new SessionModelIdentity("test", "https://example.invalid/v1", ChatApiKind.ChatCompletions));
        var turn = new SessionTurn(Guid.NewGuid().ToString("N"), "test");
        var run = new SessionRun(Guid.NewGuid().ToString("N"), session.Id, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("test"));
        using var writer = store.CreateRawWriter(session.Id, new Dictionary<string, string> { ["KEY"] = secret });
        var published = new List<SessionHistoryItem>();
        var recorder = (SessionContentRunRecorder)writer.CreateRunRecorder(session.Id, turn.Id, run.Id,
            ct => writer.CommitAsync(session, context, ct), (item, _) =>
            {
                published.Add(item);
                return ValueTask.CompletedTask;
            });
        await recorder.StartAsync("sys", "test", token);
        var image = scenario == "host-image";
        var denied = image || scenario == "denied";
        var args = new JsonObject { ["question"] = secret };
        var prep = new ToolPreparation
        {
            CallId = image ? $"host-image-{Guid.NewGuid():N}" : "provider-call",
            ToolName = image ? "inspect_media" : "write_test",
            Capability = image ? ToolCapabilities.McpCall : "filesystem.write",
            Arguments = args, Summary = $"endpoint/{secret} {args.ToJsonString()}",
            TargetPaths = ["target/" + secret], ExecutionPolicy = "policy/" + secret,
            McpImageApproval = image ? new McpImageApproval("image-v1", secret, []) : null
        };
        if (image)
            await recorder.RecordHostImagePreparedAsync(prep, token);
        else
        {
            var call = new ChatToolCall(prep.CallId, prep.ToolName, args.ToJsonString());
            await recorder.RecordAssistantAsync(ChatMessage.Assistant("", [call]), token);
            await recorder.RecordPreparedAsync(prep, token);
        }

        var reason = scenario + "/" + secret;
        var diagnostic = scenario + "/[REDACTED]";
        if (denied)
            await recorder.RecordStructuredPermissionAsync(prep, PermissionDecision.Deny,
                SessionContentAuthorizationStatus.ExplicitlyDenied, "approval/" + secret, reason, token);
        else
        {
            if (scenario == "unavailable")
                await recorder.RecordStructuredPermissionAsync(prep, PermissionDecision.Ask, null, reason, null, token);
            await recorder.RecordNotStartedAsync(new ToolCallRecord
            {
                CallId = prep.CallId, ToolName = prep.ToolName, State = ToolCallExecutionState.KnownNotStarted,
                NotStartedReason = reason, Approval = scenario == "unavailable" ? reason : null
            }, token);
        }

        var snapshot = await store.ReadAsync(session.Id, token);
        var saved = snapshot.Turns.Single().Runs.Single().ToolCalls!.Single();
        Assert.That(saved.CallId, Is.EqualTo(prep.CallId));
        Assert.That(saved.ToolName, Is.EqualTo(prep.ToolName));
        Assert.That(saved.Summary, Is.EqualTo(prep.Summary.Replace(secret, "[REDACTED]")));
        Assert.That(saved.NotStartedReason, Is.EqualTo(diagnostic));
        Assert.That(saved.Approval, Is.EqualTo(denied ? "approval/[REDACTED]" : null));
        if (!image) Assert.That(snapshot.Conversation!.Messages.Last().Content, Is.EqualTo(reason));

        var historical = (await ReadPageAsync(store, session.Id)).Items.Single(item => item.Kind == SessionHistoryKind.Tool);
        var live = published.Single(item => item.Kind == SessionHistoryKind.Tool);
        foreach (var item in new[] { live, historical })
        {
            Assert.That(item.CallId, Is.EqualTo(prep.CallId));
            Assert.That(item.Summary, Is.EqualTo(saved.Summary));
            Assert.That(item.ExecutionPolicy, Is.EqualTo("policy/[REDACTED]"));
            Assert.That(item.TargetPaths, Is.EqualTo(new[] { "target/[REDACTED]" }));
            Assert.That(item.NotStartedReason, Is.EqualTo(diagnostic));
            Assert.That(item.Approval ?? "", Does.Not.Contain(secret));
        }
        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, session.Id, token);
        Assert.That(await catalog.ReadContentToolArgumentsAsync(historical.Id, 1024, token), Is.EqualTo(args.ToJsonString()));

        await using var db = await store.OpenConnectionAsync(token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT c.approval_outcome, c.not_started_reason, t.summary_text, b.body_text,
                   e.event_kind, e.payload_json
            FROM tool_call c JOIN timeline_entry t USING(session_id, run_id, invocation_id)
            JOIN tool_call_event e USING(session_id, run_id, invocation_id)
            JOIN content_blob b ON b.session_id=c.session_id AND b.content_id=c.protocol_result_content_id
            WHERE c.session_id=$id AND e.event_kind IN ('Prepared','KnownNotStarted')
            ORDER BY e.commit_position, e.event_index
            """;
        cmd.Parameters.AddWithValue("$id", session.Id);
        await using (var reader = await cmd.ExecuteReaderAsync(token))
        {
            foreach (var kind in new[] { "Prepared", "KnownNotStarted" })
            {
                Assert.That(await reader.ReadAsync(token), Is.True);
                Assert.That(reader[0].ToString(), Does.Not.Contain(secret));
                Assert.That(reader.GetString(1), Is.EqualTo(diagnostic));
                Assert.That(reader.GetString(2), Is.EqualTo(diagnostic));
                Assert.That(reader.GetString(3), Is.EqualTo(reason));
                Assert.That(reader.GetString(4), Is.EqualTo(kind));
                Assert.That(reader.GetString(5), Does.Contain("[REDACTED]").And.Not.Contain(secret));
            }
            Assert.That(await reader.ReadAsync(token), Is.False);
        }
        if (scenario == "unavailable")
        {
            cmd.CommandText = "SELECT payload_json FROM session_control_event WHERE session_id=$id AND event_kind='audit' AND payload_json LIKE '%tool.permission%'";
            Assert.That((string?)await cmd.ExecuteScalarAsync(token), Does.Contain(diagnostic).And.Not.Contain(secret));
        }
    }

    private static async Task<HistoryWindow> ReadPageAsync(V3TestSessionStore store, string sessionId)
    {
        store.AssertNoLegacyArtifacts();
        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, default);
        var window = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                                    SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes), default);
        Assert.That(window.Overflow, Is.Empty);
        return window;
    }

    private static ChatSessionHost NewHost(
        V3TestSessionStore directory, FakeChatClient client, ToolRegistry tools,
        IApprovalProvider? approver = null, IHostEventSink? events = null) =>
        new(directory.Root,
            new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions),
            new AgentOptions { Model = "test-model", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
            client, tools, "history test system prompt", new PermissionEngine(directory.Root), approver, events,
            sessionWriterFactory : id => directory.CreateWriter(id));

    private sealed class DenyHistoryApprover : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ApprovalResolution.Denied("denied by test"));
    }

    private sealed class AllowHistoryApprover : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation));
    }

    private sealed class HistoryCollectingSink : IHostEventSink
    {
        public List<SessionHistoryItem> Items { get; } = [];

        public ValueTask PublishAsync(HostEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Kind == HostEventKind.HistoryItemCompleted && @event.Payload is SessionHistoryItem item)
                Items.Add(item);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HistoryTestTool(string workspaceRoot, bool cancelAfterConfirmedChange = false) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name        = "write_test",
            Description = "History test tool.",
            Parameters  = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName        = Definition.Name,
            CallId          = call.Id,
            Arguments       = new JsonObject(),
            Capability      = "filesystem.write",
            Summary         = "test write",
            TargetPaths     = [Path.Combine(workspaceRoot, "file.txt")],
            ExecutionPolicy = "backend=test"
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            if (cancelAfterConfirmedChange)
                throw new ToolExecutionCanceledException(new ToolResult
                {
                    Content = "cancelled between files",
                    PatchChanges =
                    [
                        new PatchChange("first.txt", "modify", "confirmed first-file diff", PatchChange.ConfirmedState)
                    ]
                }, cancellationToken);
            return Task.FromResult(new ToolResult
            {
                Succeeded = true, Content = "executed", ExitCode = 0, Stdout = "test stdout", Stderr = "test stderr"
            });
        }
    }
}
