using System.Text;
using System.Text.Json;
using TinyHarness.Cli.Commands;
using TinyHarness.Cli.Exceptions;
using TinyHarness.Cli.Models;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         验证严格离线的 session list/show：基于 SQLite v3 读取，不解析凭据、调用模型或启动工具；
///         对 S1/未知目录/损坏库拒绝常规读写且不修改原文件，对 S8 给出漂移报警并保持只读可见，缺失 ID 返回 1。
///     </para>
///     <para>
///         Verifies strictly offline session list/show backed by SQLite v3 without resolving credentials, calling
///         models or starting tools; rejects S1/unrecognized/damaged stores without modifying files, warns on S8 while
///         remaining read-only readable, and returns 1 for missing IDs.
///     </para>
/// </summary>
public class SessionCommandTests
{
    [Test]
    public void InitializationCursorAcceptsUppercaseIdsAndRejectsInvalidArguments()
    {
        var id = new string('a', 32);
        Assert.That(CommandLine.Parse(["session", "initialize-projects", id.ToUpperInvariant()]).Primary,
                    Is.EqualTo(id));
        Assert.Throws<CliUsageException>(() => CommandLine.Parse(["session", "initialize-projects", "../bad"]));
        Assert.Throws<CliUsageException>(() => CommandLine.Parse(["session", "initialize-projects", id, "extra"]));
    }

    [Test]
    public async Task Show_PreservesLocalContentWithoutReadingCredentialsOrOpaque()
    {
        using var    fixture = new SessionCliFixture();
        const string secret  = "synthetic-local-history-key";
        var          client  = new FakeChatClient();
        client.Enqueue(FakeChatClient.ReasonedText("inspect " + secret, "opaque-id", "opaque-value",
                                                   "answer "  + secret + "\u001b[2J"));
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(fixture.StoreDirectory, CancellationToken.None);
        string sessionId;
        await using (var store = new SessionContentIncrementalStore(runtime.Database))
        using (var host = new ChatSessionHost(
                                              fixture.Workspace,
                                              new SessionModelIdentity("test-model",
                                                                       "https://example.invalid/v1",
                                                                       ChatApiKind.ChatCompletions),
                                              new AgentOptions
                                              {
                                                  Model                     = "test-model",
                                                  MaxAgentSteps             = 4,
                                                  DefaultToolTimeoutSeconds = 30
                                              },
                                              client,
                                              new ToolRegistry([]), "sys",
                                              sessionWriterFactory : id =>
                                                  SessionContentIsolatedRuntime.CreateLockedWriter(
                                                      store, id,
                                                      new Dictionary<string, string> { ["key"] = secret })))
        {
            sessionId = host.Session.Id;
            await host.SubmitTurnAsync("token=example " + secret, CancellationToken.None);
            Assert.That(host.PersistenceWarning, Is.Null);
        }

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", sessionId),
                                                     CancellationToken.None);
        Assert.That(exit, Is.Zero, fixture.Io.Error);
        Assert.That(fixture.Io.Output, Does.Contain("token=example " + secret));
        Assert.That(fixture.Io.Output, Does.Contain("answer "        + secret + "\\u001B[2J"));
        Assert.That(fixture.Io.Output, Does.Not.Contain("opaque-id").And.Not.Contain("opaque-value"));
    }

    [Test]
    public async Task List_ShowsStoredSessionsOffline()
    {
        using var fixture = new SessionCliFixture();
        var       session = await CommitStoredSessionAsync(fixture.StoreDirectory, "why did it fail?", "the fix");

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("list"), CancellationToken.None);

        Assert.That(exit, Is.EqualTo(0), fixture.Io.Error);
        TestAssert.Contains(session.Id, fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.Contains("turns 1", fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.DoesNotContain("Run snapshots", fixture.Io.Output, StringComparison.Ordinal);
    }

    [Test]
    public async Task List_RefusesLegacyS1WithoutModifyingFiles()
    {
        using var fixture = new SessionCliFixture();
        Directory.CreateDirectory(fixture.StoreDirectory);
        var logPath = Path.Combine(fixture.StoreDirectory, $"{new string('f', 32)}{SessionStoreWriter.LogFileSuffix}");
        await File.WriteAllTextAsync(logPath, "not json");

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("list"), CancellationToken.None);

        Assert.That(exit, Is.EqualTo(1));
        TestAssert.Contains("Migration required", fixture.Io.Error, StringComparison.OrdinalIgnoreCase);
        Assert.That(await File.ReadAllTextAsync(logPath), Is.EqualTo("not json"));
    }

    [Test]
    public async Task List_RefusesUnrecognizedNonEmptyDirectoryWithoutModifyingFiles()
    {
        using var fixture = new SessionCliFixture();
        Directory.CreateDirectory(fixture.StoreDirectory);
        var path = Path.Combine(fixture.StoreDirectory, "not-a-session-id.txt");
        await File.WriteAllTextAsync(path, "{}");

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("list"), CancellationToken.None);

        Assert.That(exit, Is.EqualTo(1));
        TestAssert.Contains("not empty", fixture.Io.Error, StringComparison.OrdinalIgnoreCase);
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("{}"));
    }

    [Test]
    public async Task Show_PrintsTheStoredSessionDetails()
    {
        using var fixture = new SessionCliFixture();
        var       session = await CommitStoredSessionAsync(fixture.StoreDirectory, "why did it fail?", "the fix");

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", session.Id),
                                                     CancellationToken.None);

        Assert.That(exit, Is.EqualTo(0), fixture.Io.Error);
        TestAssert.Contains($"session         : {session.Id}", fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.Contains("format          : sqlite-v3", fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.Contains("why did it fail?", fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.Contains("the fix", fixture.Io.Output, StringComparison.Ordinal);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Show_RendersPagedHistoryIncludingToolDiff(bool oversized)
    {
        using var fixture = new SessionCliFixture();
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(fixture.StoreDirectory, CancellationToken.None);
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("apply_patch", "{}", "call-1"));
        model.Enqueue(FakeChatClient.Text("answer"));
        string sessionId;
        await using (var store = new SessionContentIncrementalStore(runtime.Database))
        using (var host = new ChatSessionHost(
            fixture.Workspace,
            new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions),
            new AgentOptions { Model = "test-model", MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 },
            model,
            new ToolRegistry([new StubPatchTool()]),
            "sys",
            permissions : new PermissionEngine(fixture.Workspace),
            approver : new AutoApproveStub(),
            sessionWriterFactory : id => SessionContentIsolatedRuntime.CreateLockedWriter(store, id)))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("question", CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            Assert.That(host.PersistenceWarning, Is.Null);
            for (var i = 0; i <= SessionHistoryReader.MaxPageItems / 2; i++)
            {
                model.Enqueue(FakeChatClient.Text($"last-answer-{i}"));
                var next = await host.SubmitTurnAsync($"follow-up-{i}", CancellationToken.None);
                Assert.That(next.Result?.Status, Is.EqualTo(AgentStatus.Completed), next.Result?.Error);
            }
        }

        var large = oversized
            ? new string('a', SessionContentQueryStore.BodySliceChunkBytes - 1) + "🌍" +
              new string('b', SessionHistoryReader.MaxPageBytes)
            : string.Empty;
        var args = oversized ? "{\"text\":\"" + large + "\"}" : "{}";
        if (oversized)
        {
            await using var db = await runtime.Database.OpenExistingV3Async(CancellationToken.None);
            using var tx = db.BeginTransaction();
            foreach (var tool in new[] { true, false })
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    SELECT content_id, source_owner_id FROM content_blob
                    WHERE session_id=$sid AND source_scope=$scope AND body_text=$old
                    """;
                cmd.Parameters.AddWithValue("$sid", sessionId);
                cmd.Parameters.AddWithValue("$scope", tool ? "tool_arguments" : "user_input");
                cmd.Parameters.AddWithValue("$old", tool ? "{}" : "follow-up-2");
                using var reader = await cmd.ExecuteReaderAsync();
                Assert.That(await reader.ReadAsync(), Is.True);
                var original = reader.GetString(0);
                var owner = reader.GetString(1);
                reader.Close();
                var blob = SessionContentBlobStore.PutOrShare(db, tx, sessionId,
                    tool ? SessionContentSourceScope.ToolArguments : SessionContentSourceScope.UserInput,
                    owner, tool ? args : large, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.CommandText = tool
                    ? "UPDATE tool_call SET arguments_content_id=$new WHERE session_id=$sid AND arguments_content_id=$original"
                    : "UPDATE timeline_entry SET primary_content_id=$new WHERE session_id=$sid AND primary_content_id=$original";
                cmd.Parameters.AddWithValue("$new", blob!.Value.ContentId);
                cmd.Parameters.AddWithValue("$original", original);
                Assert.That(await cmd.ExecuteNonQueryAsync(), Is.EqualTo(1));
            }
            tx.Commit();
        }

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", sessionId),
                                                     CancellationToken.None);

        Assert.That(exit, Is.EqualTo(0), fixture.Io.Error);
        TestAssert.Contains("history (SQLite v3):", fixture.Io.Output, StringComparison.Ordinal);
        var catalog = await SessionHistoryCatalog.OpenContentAsync(runtime.Database, sessionId, CancellationToken.None);
        var tail = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
            SessionHistoryReader.MaxPageItems, SessionHistoryReader.MaxPageBytes), CancellationToken.None);
        Assert.That(tail.HasEarlier, Is.True);
        var output = fixture.Io.Output;
        var displayLines = output.Split(Environment.NewLine);
        Assert.That(displayLines.Where(line => line.StartsWith("    arguments  : ", StringComparison.Ordinal)),
                    Is.EqualTo(new[] { "    arguments  : " + args }));
        var ids = new List<string>();
        await using (var db = await runtime.Database.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT display_entry_id FROM timeline_entry WHERE session_id=$sid
                ORDER BY first_commit_position, first_event_index
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) ids.Add(reader.GetString(0));
        }
        var shown = displayLines.Where(line => line.Contains("> seq ", StringComparison.Ordinal))
                                .Select(line => line[(line.IndexOf('<') + 1)..line.IndexOf('>')]);
        Assert.That(shown, Is.EqualTo(ids));
        var expected = Enumerable.Range(0, SessionHistoryReader.MaxPageItems / 2 + 1)
            .SelectMany(i => new[] { oversized && i == 2 ? large : $"follow-up-{i}", $"last-answer-{i}" });
        var actual = displayLines
            .Where(line => line.StartsWith("    text       : ", StringComparison.Ordinal))
            .Select(line => line["    text       : ".Length..])
            .SkipWhile(value => value != "follow-up-0");
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(fixture.Io.MaxWriteLength, Is.LessThan(128 * 1024));
        var end = $"last-answer-{SessionHistoryReader.MaxPageItems / 2}";
        Assert.That(output, Does.Contain("question").And.Contain(end));
        Assert.That(output.IndexOf("question", StringComparison.Ordinal),
                    Is.LessThan(output.IndexOf(end, StringComparison.Ordinal)));
        TestAssert.Contains("apply_patch", output, StringComparison.Ordinal);
        TestAssert.Contains("diff src/file.cs (modify; confirmed):", output, StringComparison.Ordinal);
        TestAssert.Contains("-old", output, StringComparison.Ordinal);
        TestAssert.Contains("+new", output, StringComparison.Ordinal);
        TestAssert.Contains("final", output, StringComparison.Ordinal);
        TestAssert.Contains("answer", output, StringComparison.Ordinal);
    }

    private sealed class AutoApproveStub : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation));
    }

    private sealed class StubPatchTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name        = "apply_patch",
            Description = "Returns a stub patch diff.",
            Parameters  = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName    = Definition.Name,
            CallId      = call.Id,
            Arguments   = new System.Text.Json.Nodes.JsonObject(),
            Capability  = "filesystem.write",
            Summary     = "modify src/file.cs",
            TargetPaths = ["src/file.cs"]
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult
            {
                Succeeded = true,
                Content   = "patched",
                PatchChanges =
                [
                    new PatchChange("src/file.cs", "modify", "@@ -1 +1 @@\n-old\n+new",
                                    PatchChange.ConfirmedState)
                ]
            });
    }

    [Test]
    public async Task Show_NeverPrintsVerbatimConversationSecrets()
    {
        using var    fixture = new SessionCliFixture();
        const string secret  = "synthetic-private-conversation-value";
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(fixture.StoreDirectory, CancellationToken.None);
        var identity = new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var chatSession = new ChatSession(Guid.NewGuid().ToString("N"), fixture.Workspace, identity);
        var context = new ConversationContext(new ContextOptions());
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User(secret));
        var turn = new SessionTurn(Guid.NewGuid().ToString("N"), "question");
        var run  = new SessionRun(Guid.NewGuid().ToString("N"), chatSession.Id, turn.Id);
        chatSession.AddTurn(turn);
        turn.AddRun(run);
        run.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "answer", Steps = 1 });
        await using (var store = new SessionContentIncrementalStore(runtime.Database))
        using (var writer = new SessionContentStoreWriter(store, chatSession.Id))
        {
            await writer.CommitAsync(chatSession, context, CancellationToken.None);
        }

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", chatSession.Id),
                                                     CancellationToken.None);

        Assert.That(exit, Is.EqualTo(0), fixture.Io.Error);
        TestAssert.DoesNotContain(secret, fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.DoesNotContain(secret, fixture.Io.Error, StringComparison.Ordinal);
        TestAssert.Contains("question", fixture.Io.Output, StringComparison.Ordinal);
    }

    [Test]
    public async Task Show_PrintsExecutionRecordsAndTheNeedsInspectionState()
    {
        using var fixture = new SessionCliFixture();
        var (sessionId, _) = await CommitUnknownAndNotStartedRoundAsync(
            fixture.StoreDirectory, fixture.Workspace, acknowledge : false);

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", sessionId),
                                                     CancellationToken.None);

        Assert.That(exit, Is.EqualTo(0), fixture.Io.Error);
        TestAssert.Contains("inspection      : needs inspection (pending; side effects blocked until confirmed on resume)",
                            fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.Contains("inspection : a side effect was possibly executed with an unknown result",
                            fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.Contains("result unknown; side effect possible", fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.Contains("known not started", fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.Contains("apply_patch", fixture.Io.Output, StringComparison.Ordinal);
        TestAssert.Contains("read_file", fixture.Io.Output, StringComparison.Ordinal);
    }

    [Test]
    public async Task Show_AcknowledgedInspectionDoesNotClaimCurrentBlocking()
    {
        using var fixture = new SessionCliFixture();
        var (sessionId, _) = await CommitUnknownAndNotStartedRoundAsync(
            fixture.StoreDirectory, fixture.Workspace, acknowledge : true);

        Assert.That(await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", sessionId),
                                                      CancellationToken.None), Is.EqualTo(0), fixture.Io.Error);
        Assert.That(fixture.Io.Output, Does.Contain("acknowledged"));
        Assert.That(fixture.Io.Output, Does.Contain("historical fact"));
        Assert.That(fixture.Io.Output, Does.Not.Contain("blocked until confirmed on resume"));
        Assert.That(fixture.Io.Output, Does.Not.Contain("blocked on resume until"));
    }

    private static async Task<(string SessionId, string TurnId)> CommitUnknownAndNotStartedRoundAsync(
        string storeDirectory, string workspaceRoot, bool acknowledge)
    {
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(storeDirectory, CancellationToken.None);
        var model = new FakeChatClient();
        model.Enqueue([
            new ChatStreamEvent
            {
                Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0,
                ToolCallId = "call_1", ToolCallFunctionName = "apply_patch", ToolCallArgumentsDelta = "{}"
            },
            new ChatStreamEvent
            {
                Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1,
                ToolCallId = "call_2", ToolCallFunctionName = "read_file", ToolCallArgumentsDelta = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        using var cts = new CancellationTokenSource();
        string sessionId;
        string turnId;
        await using (var store = new SessionContentIncrementalStore(runtime.Database))
        using (var host = new ChatSessionHost(
            workspaceRoot,
            new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions),
            new AgentOptions { Model = "test-model", MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 },
            model,
            new ToolRegistry([new StubUnknownSideEffectTool(cts), new StubSkippedReadTool()]),
            "sys",
            permissions : new PermissionEngine(workspaceRoot),
            approver : new AutoApproveStub(),
            sessionWriterFactory : id => SessionContentIsolatedRuntime.CreateLockedWriter(store, id)))
        {
            sessionId = host.Session.Id;
            await host.SubmitTurnAsync("fix it", cts.Token);
            turnId = host.Session.Turns.Single().Id;
            Assert.That(host.PersistenceWarning, Is.Null, host.PersistenceWarning);
            Assert.That(host.InspectionPending, Is.True);
            if (acknowledge)
                await host.AcknowledgeInspectionAsync(CancellationToken.None);
        }

        return (sessionId, turnId);
    }

    private sealed class StubUnknownSideEffectTool(CancellationTokenSource cancelRun) : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name        = "apply_patch",
            Description = "Simulates a side effect with unknown result.",
            Parameters  = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName    = Definition.Name,
            CallId      = call.Id,
            Arguments   = new System.Text.Json.Nodes.JsonObject(),
            Capability  = "filesystem.write",
            Summary     = "write src/a.cs",
            TargetPaths = []
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            cancelRun.Cancel();
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class StubSkippedReadTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name        = "read_file",
            Description = "Simulates a deferred read call after cancellation.",
            Parameters  = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName    = Definition.Name,
            CallId      = call.Id,
            Arguments   = new System.Text.Json.Nodes.JsonObject(),
            Capability  = "filesystem.read",
            Summary     = "read src/b.cs",
            TargetPaths = []
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult { Succeeded = true, Content = "should not run" });
    }

    [Test]
    public async Task Show_RejectsDamagedDatabase()
    {
        using var fixture = new SessionCliFixture();
        var       session = await CommitStoredSessionAsync(fixture.StoreDirectory, "q", "a");
        var       dbPath  = Path.Combine(fixture.StoreDirectory, SessionStoreDatabase.DatabaseFileName);
        await File.WriteAllBytesAsync(dbPath, "not a sqlite database"u8.ToArray());

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", session.Id),
                                                     CancellationToken.None);

        Assert.That(exit, Is.EqualTo(1));
        TestAssert.Contains("DataCorruption", fixture.Io.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Test]
    public async Task ListAndShow_RefuseUnrecognizedOldFilesAndLeaveThemUntouched()
    {
        using var fixture = new SessionCliFixture();
        var       id      = Guid.NewGuid().ToString("N");
        var paths = new[]
        {
            Path.Combine(fixture.StoreDirectory, id + ".session.json"),
            Path.Combine(fixture.StoreDirectory, id + ".audit.jsonl")
        };
        Directory.CreateDirectory(fixture.StoreDirectory);
        foreach (var path in paths)
            await File.WriteAllTextAsync(path, "unreadable old data");

        Assert.That(await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("list"),
                                                      CancellationToken.None), Is.EqualTo(1));
        Assert.That(fixture.Io.Error, Does.Contain("not empty"));
        fixture.Io.Clear();
        Assert.That(await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", id),
                                                      CancellationToken.None), Is.EqualTo(1));
        Assert.That(fixture.Io.Error, Does.Contain("not empty"));
        foreach (var path in paths)
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("unreadable old data"));
    }

    [Test]
    public async Task Show_UnknownIdReportsTheStoreDirectory()
    {
        using var fixture = new SessionCliFixture();

        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", new string('0', 32)),
                                                     CancellationToken.None);

        Assert.That(exit, Is.EqualTo(1));
        TestAssert.Contains("No session", fixture.Io.Error, StringComparison.Ordinal);
        TestAssert.Contains(fixture.StoreDirectory, fixture.Io.Error, StringComparison.Ordinal);
    }

    [Test]
    public async Task ListAndShow_StayReadOnlyAndSurfaceUnboundPlacement()
    {
        using var fixture = new SessionCliFixture();
        var stored = await CommitStoredSessionAsync(fixture.StoreDirectory, "q", "a", workspaceRoot : fixture.Workspace);
        var exit = await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("list"), CancellationToken.None);
        Assert.That(exit, Is.Zero, fixture.Io.Error);
        Assert.That(fixture.Io.Output, Does.Contain("unbound"));
        Assert.That(File.Exists(ProjectStore.FilePath(fixture.StoreDirectory)), Is.False);
    }

    [Test]
    public async Task LegacyDriftCatalogTriggersS8WarningWithoutBlockingReadOnlyShow()
    {
        using var fixture = new SessionCliFixture();
        var stored = await CommitStoredSessionAsync(fixture.StoreDirectory, "q", "a", workspaceRoot : fixture.Workspace);
        var catalogPath = ProjectStore.FilePath(fixture.StoreDirectory);
        await File.WriteAllTextAsync(catalogPath, "damaged");
        fixture.Io.Clear();

        Assert.That(await SessionCommand.ExecuteAsync(fixture.CreateContext(), Options("show", stored.Id),
                                                      CancellationToken.None), Is.Zero, fixture.Io.Error);
        Assert.That(fixture.Io.Output, Does.Contain("q"));
        Assert.That(fixture.Io.Error, Does.Contain(SessionContentAccess.LegacyDriftWarning));
        Assert.That(await File.ReadAllTextAsync(catalogPath), Is.EqualTo("damaged"));
    }

    [Test]
    public async Task RestoredBindingUsesOriginalWriterAndKeepsBoundIdWithoutCatalog()
    {
        using var fixture = new SessionCliFixture();
        var identity =
            new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.Workspace, identity);
        var context = new ConversationContext(new ContextOptions());
        context.Append(ChatMessage.System("sys"));
        using (var writer = new SessionStoreWriter(fixture.StoreDirectory, session.Id))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        using (var writer =
               await SessionStoreWriter.OpenExistingAsync(fixture.StoreDirectory, session.Id, null,
                                                          CancellationToken.None))
        {
            var restored = SessionResume.Restore(writer.LoadedSnapshot!, fixture.Workspace,
                                                 "sys", new ContextOptions());
            await SessionProjectBinding.BindRestoredAsync(fixture.StoreDirectory, restored.Session, writer,
                                                          CancellationToken.None);
            var sequence = writer.CommitSequence;
            Assert.That(restored.Session.ProjectId, Is.Not.Null);
            await File.WriteAllTextAsync(ProjectStore.FilePath(fixture.StoreDirectory), "damaged");
            await SessionProjectBinding.BindRestoredAsync(fixture.StoreDirectory, restored.Session, writer,
                                                          CancellationToken.None);
            Assert.That(writer.CommitSequence, Is.EqualTo(sequence));
            await writer.CommitAsync(restored.Session, restored.Context, CancellationToken.None);
        }

        var saved = await SessionStoreReader.ReadAsync(fixture.StoreDirectory, session.Id, CancellationToken.None);
        Assert.That(saved!.ProjectId, Is.Not.Null);
        Assert.That(saved.WorkspaceRoot, Is.EqualTo(fixture.Workspace));
    }

    private static CliOptions Options(string subcommand, string? primary = null) => new()
        { Kind = CliCommandKind.Session, Subcommand = subcommand, Primary = primary };

    private static async Task<PersistedSession> CommitStoredSessionAsync(
        string storeDirectory, string userInput, string finalMessage, string? workspaceRoot = null)
    {
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(storeDirectory, CancellationToken.None);
        var workspace = workspaceRoot ?? Path.Combine(Path.GetTempPath(), "tinyharness-session-command-ws");
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text(finalMessage));
        string sessionId;
        await using (var store = new SessionContentIncrementalStore(runtime.Database))
        using (var host = new ChatSessionHost(
            workspace,
            new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions),
            new AgentOptions { Model = "test-model", MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 },
            client,
            new ToolRegistry([]),
            "sys",
            sessionWriterFactory : id => SessionContentIsolatedRuntime.CreateLockedWriter(store, id)))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync(userInput, CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }

        return await SessionContentIsolatedRuntime.ReadPersistedSessionAsync(
            runtime.Database, sessionId, CancellationToken.None);
    }

    private sealed class SessionCliFixture : IDisposable
    {
        public SessionCliFixture()
        {
            Root               = Path.Combine(Path.GetTempPath(), $"tinyharness-session-cli-{Guid.NewGuid():N}");
            StoreDirectory     = Path.Combine(Root, "store");
            RunOutputDirectory = Path.Combine(Root, "run-output");
            Workspace          = Path.Combine(Root, "workspace");
            UserConfigPath     = Path.Combine(Root, "user-config.json");
            Io                 = new FakeCliConsole();
            Directory.CreateDirectory(Workspace);

            // 可信用户配置指定工作区外的受保护会话存储；工作目录不提供应用配置。
            File.WriteAllText(UserConfigPath,
                              $$"""
                              {
                                "settings": {
                                  "sessionStoreDirectory": {{JsonSerializer.Serialize(StoreDirectory)}}
                                }
                              }
                              """);
        }

        public string Root { get; }

        public string StoreDirectory { get; }

        public string RunOutputDirectory { get; }

        public string Workspace { get; }

        public string UserConfigPath { get; }

        public FakeCliConsole Io { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }

        public CommandContext CreateContext() => new()
        {
            Io             = Io,
            Credentials    = new FakeCredentialStore(),
            UserConfigPath = UserConfigPath
        };
    }

    private sealed class FakeCliConsole : ICliConsole
    {
        private readonly StringBuilder _error  = new();
        private readonly StringBuilder _output = new();

        public int MaxWriteLength { get; private set; }
        public string Output => _output.ToString();

        public string Error => _error.ToString();

        public bool IsInteractive => false;

        public Task WriteAsync(string text, CancellationToken cancellationToken)
        {
            MaxWriteLength = Math.Max(MaxWriteLength, text.Length);
            _output.Append(text);
            return Task.CompletedTask;
        }

        public Task WriteLineAsync(string text, CancellationToken cancellationToken)
        {
            MaxWriteLength = Math.Max(MaxWriteLength, text.Length);
            _output.AppendLine(text);
            return Task.CompletedTask;
        }

        public Task WriteErrorLineAsync(string text, CancellationToken cancellationToken)
        {
            _error.AppendLine(text);
            return Task.CompletedTask;
        }

        public Task<string?> ReadLineAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ReadHiddenLineAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public void Clear()
        {
            _error.Clear();
            _output.Clear();
        }
    }

    private sealed class FakeCredentialStore : ICredentialStore
    {
        public bool IsSupported => false;

        public void Save(string targetName, string secret)
        {
        }

        public string? Read(string targetName) => null;

        public bool Delete(string targetName) => false;
    }
}
