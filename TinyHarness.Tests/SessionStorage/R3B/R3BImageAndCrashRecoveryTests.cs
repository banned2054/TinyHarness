using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2B;

namespace TinyHarness.Tests.SessionStorage.R3B;

[TestFixture]
public sealed class R3BImageAndCrashRecoveryTests
{
    private static readonly SessionModelIdentity TestModel =
        new("test-model", "https://api.example.invalid/v1", ChatApiKind.ChatCompletions);

    private static AgentOptions CreateOptions(int maxSteps = 8) => new()
    {
        Model                     = TestModel.ModelId,
        MaxAgentSteps             = maxSteps,
        DefaultToolTimeoutSeconds = 30,
        Context                   = new ContextOptions { ContextWindowTokens = 64_000, ReservedOutputTokens = 2_048 }
    };

    [Test]
    public async Task IsolatedHost_RealInspectMediaTool_ReachesVisionProviderAndPersistsObservation()
    {
        using var ws       = new R2BTestWorkspace("r3b-real-inspect-media");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var pendingImages = MultimodalVisionModelTests.CreateImages();
        var imgRef = MultimodalVisionModelTests.References(pendingImages)[0];

        var visionModel = new FakeChatClient();
        visionModel.Enqueue(FakeChatClient.Text($"{imgRef} observed: a 1x1 transparent test pixel."));

        var mainModel = new FakeChatClient();
        mainModel.Enqueue(FakeChatClient.ToolCall(
            InspectMediaTool.Name,
            $$$"""{"attachments":["{{{imgRef}}}"],"question":"What is in the image?"}""",
            "c_inspect_real"));
        mainModel.Enqueue(FakeChatClient.Text("Vision confirmed a 1x1 pixel."));

        var userConfig = new UserConfig
        {
            Profiles =
            [
                new UserProfile
                {
                    Name                      = "vision-prof",
                    Endpoint                  = "https://vision.example.invalid/v1",
                    ApiKeyEnvironmentVariable = "TINYHARNESS_TEST_VISION_KEY_UNUSED",
                    Models                    =
                    [
                        new UserProfileModel
                        {
                            Id                  = "vision-1",
                            SupportsImageInput  = true,
                            ContextWindowTokens = 64_000
                        }
                    ]
                }
            ],
            Settings = new UserConfigSettings
            {
                Media = new MediaSettings
                {
                    Image = new ImageAssistanceSettings
                    {
                        Backend = ImageAssistanceBackend.Model,
                        Timing  = ImageAssistanceTiming.OnDemand,
                        Model   = new ImageAssistanceModel("vision-prof", "vision-1")
                    }
                }
            }
        };

        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(8),
            mainModel,
            new ToolRegistry([]),
            "You are a test assistant.",
            permissions : permissions,
            approver : approver,
            sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid))
        {
            CreateImageClientForTests = (_, _) => visionModel
        };

        var prevEnv = Environment.GetEnvironmentVariable("TINYHARNESS_TEST_VISION_KEY_UNUSED");
        Environment.SetEnvironmentVariable("TINYHARNESS_TEST_VISION_KEY_UNUSED", "dummy-vision-secret-12345");
        try
        {
            host.ConfigureImageAssistance(userConfig, (_, _) => Task.FromResult(true));
            var run = await host.SubmitTurnAsync(pendingImages, CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            var toolReply = mainModel.RequestLog.Count > 1
                ? mainModel.RequestLog[1].Messages.LastOrDefault(m => m.Role == ChatRole.Tool)?.Content
                : "(no second model request)";
            Assert.That(visionModel.Requests, Is.EqualTo(1), $"Expected vision model call. Tool reply: {toolReply}");
            Assert.That(run.Result?.FinalMessage, Does.Contain("1x1 pixel"));

            // 核对 SQLite 控制事件表已按状态机记录 Unread -> Completed 图片观察且携带原图 SHA-256。
            await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            var obsPayloads = QueryControlEventPayloads(conn, host.Session.Id, "image-observation");
            Assert.That(obsPayloads, Has.Count.GreaterThanOrEqualTo(2));
            Assert.That(obsPayloads.Any(p => p.Contains("\"state\":\"Completed\"", StringComparison.Ordinal) &&
                                             p.Contains(pendingImages.Input.Attachments[0].Sha256, StringComparison.OrdinalIgnoreCase)),
                        Is.True, $"Real InspectMediaTool must persist Completed observation with image SHA-256. Actual payloads: {string.Join(" | ", obsPayloads)}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TINYHARNESS_TEST_VISION_KEY_UNUSED", prevEnv);
        }
    }

    [Test]
    public async Task IsolatedHost_RealMcpPreRead_EndToEnd_MultiImage_DeclarationOrdinal_AndFaultBranches()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;

        // 1. 完整成功路径（images-v1 多图预读 -> 随后首个普通工具 -> 核对 DeclarationOrdinal 0->1、全图 SHA-256 与观察上下文）
        {
            using var ws       = new R2BTestWorkspace("r3b-real-mcp-preread-ok");
            var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
            var       db       = new SessionContentDatabase(storeDir);
            await db.CreateNewAsync(token);
            await using var store = new SessionContentIncrementalStore(db);

            using var fixture  = new McpProviderFixture();
            await using var receiver = new McpImageReceiver();
            await receiver.AddAsync(fixture, "images-v1", false, false, token);

            var input = MultimodalVisionModelTests.CreateImages();
            var roTool = new ScriptedTool("read_note", "filesystem.read", "read note");
            var model  = new FakeChatClient();
            model.Enqueue(FakeChatClient.ToolCall("read_note", "{}", "c_after_preread"));
            model.Enqueue(FakeChatClient.Text("Pre-read and tool done."));

            var approver = new McpApprover();
            using var host = CreateMcpPreReadHost(fixture, store, model, approver, "images-v1", [roTool], out _);
            await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
            var run = await host.SubmitTurnAsync(input, token);

            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            var methods = await receiver.MethodsAsync(token);
            Assert.That(methods.Count(m => m == "tools/call"), Is.EqualTo(1), "Pre-read MCP tool must execute exactly once.");
            Assert.That(roTool.ExecuteCount, Is.EqualTo(1));

            // 核对 DeclarationOrdinal：host-image=0，随后普通工具=1；且 SQLite 中多图观察保留全部 3 张图 SHA-256。
            await using var conn = await db.OpenVerifiedV3ConnectionAsync(token);
            using (var ordCmd = conn.CreateCommand())
            {
                ordCmd.CommandText = "SELECT invocation_id, declaration_ordinal FROM tool_call WHERE session_id = $sid AND run_id = $rid ORDER BY declaration_ordinal ASC;";
                ordCmd.Parameters.AddWithValue("$sid", host.Session.Id);
                ordCmd.Parameters.AddWithValue("$rid", run.Id);
                var ords = new List<(string Inv, int Ord)>();
                using var r = ordCmd.ExecuteReader();
                while (r.Read()) ords.Add((r.GetString(0), r.GetInt32(1)));
                Assert.That(ords, Has.Count.EqualTo(2));
                Assert.That(ords[0].Inv, Does.StartWith("host-image-"));
                Assert.That(ords.Select(o => o.Ord).ToArray(), Is.EqualTo(new[] { 0, 1 }));
            }

            var obsPayloads = QueryControlEventPayloads(conn, host.Session.Id, "image-observation");
            var completedPayload = obsPayloads.LastOrDefault(p => p.Contains("\"state\":\"Completed\"", StringComparison.Ordinal));
            Assert.That(completedPayload, Is.Not.Null, "Pre-read MCP observation must settle as Completed.");
            foreach (var att in input.Input.Attachments)
                Assert.That(completedPayload, Does.Contain(att.Sha256), "All 3 images must be audited in SQLite.");
        }

        // 2. 必需记录失败（HostImagePrepared / Auth / TxA 提交前失败 -> 0 派发；TxB 失败 -> 执行 1 次并保守阻断）
        foreach (var failPhase in new[] { "prep", "auth", "txa", "txb" })
        {
            using var ws       = new R2BTestWorkspace($"r3b-real-mcp-fail-{failPhase}");
            var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
            var       db       = new SessionContentDatabase(storeDir);
            await db.CreateNewAsync(token);
            await using var store = new SessionContentIncrementalStore(db);

            using var fixture  = new McpProviderFixture();
            await using var receiver = new McpImageReceiver();
            await receiver.AddAsync(fixture, "images-v1", false, false, token);

            var input    = MultimodalVisionModelTests.CreateImages();
            var model    = new FakeChatClient();
            model.Enqueue(FakeChatClient.Text("unreachable"));
            var approver = new McpApprover();
            // 图片接收和协议写入分批提交，故障点按本次事务的工具事件定位。
            var targetEvent = failPhase switch
            {
                "prep" => "Prepared",
                "auth" => "Authorized",
                "txa"  => "IntentCommitted",
                "txb"  => "ConfirmedResult",
                _      => throw new InvalidOperationException(failPhase)
            };
            var injected = false;

            using var host = CreateMcpPreReadHost(fixture, store, model, approver, "images-v1", [], out var getWriter);
            await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
            var writer = getWriter()!;
            writer.BeforeCommitFaultHook = (connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT 1 FROM tool_call_event
                    WHERE session_id = $id AND commit_position = $pos AND event_kind = $kind LIMIT 1
                    """;
                command.Parameters.AddWithValue("$id", host.Session.Id);
                command.Parameters.AddWithValue("$pos", writer.CommitSequence + 1);
                command.Parameters.AddWithValue("$kind", targetEvent);
                if (injected || command.ExecuteScalar() is null) return;
                injected = true;
                throw new IOException($"Simulated MCP pre-read {failPhase} failure.");
            };

            var run = await host.SubmitTurnAsync(input, token);
            Assert.That(injected, Is.True, $"Expected fault at {targetEvent}.");
            var methods = await receiver.MethodsAsync(token);
            var callCount = methods.Count(m => m == "tools/call");

            if (failPhase is "prep" or "auth" or "txa")
            {
                Assert.That(callCount, Is.EqualTo(0), $"MCP pre-read {failPhase} failure must block dispatch (0 calls).");
            }
            else
            {
                Assert.That(callCount, Is.EqualTo(1),
                            $"MCP pre-read TxB failure happens after 1 execution. event={targetEvent}, status={run.Result?.Status}, error={run.Result?.Error}, methods=[{string.Join(",", methods)}]");
                var snap = await store.ReadSessionSnapshotAsync(host.Session.Id, token);
                Assert.That(snap.RequiresInspection, Is.True, "MCP pre-read TxB failure must retain UnknownResult block.");
                Assert.That(snap.CanDispatchSideEffects, Is.False);
            }
        }

        // 3. 拒绝审批 -> 0 派发，无未知阻断。
        {
            using var ws       = new R2BTestWorkspace("r3b-real-mcp-deny");
            var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
            var       db       = new SessionContentDatabase(storeDir);
            await db.CreateNewAsync(token);
            await using var store = new SessionContentIncrementalStore(db);

            using var fixture  = new McpProviderFixture();
            await using var receiver = new McpImageReceiver();
            await receiver.AddAsync(fixture, "images-v1", false, false, token);

            var input    = MultimodalVisionModelTests.CreateImages();
            var model    = new FakeChatClient();
            var approver = new McpApprover(_ => ApprovalResolution.Denied("user denied mcp pre-read"));
            using var host = CreateMcpPreReadHost(fixture, store, model, approver, "images-v1", [], out _);
            await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);

            var run = await host.SubmitTurnAsync(input, token);
            var methods = await receiver.MethodsAsync(token);
            Assert.That(methods.Count(m => m == "tools/call"), Is.EqualTo(0), "Denied MCP pre-read must never dispatch.");
            var snap = await store.ReadSessionSnapshotAsync(host.Session.Id, token);
            Assert.That(snap.RequiresInspection, Is.False);
            Assert.That(snap.CanDispatchSideEffects, Is.True);
        }
    }

    private static ChatSessionHost CreateMcpPreReadHost(
        McpProviderFixture                      fixture,
        SessionContentIncrementalStore          store,
        FakeChatClient                          model,
        IApprovalProvider                       approver,
        string                                  mapping,
        IReadOnlyList<ITool>                    extraTools,
        out Func<SessionContentStoreWriter?>    getWriter)
    {
        SessionContentStoreWriter? captured = null;
        getWriter = () => captured;
        var host = new ChatSessionHost(
            fixture.Workspace.Root,
            TestModel,
            CreateOptions(8),
            model,
            new ToolRegistry(extraTools),
            "You are a test assistant.",
            permissions : fixture.Engine,
            approver : approver,
            sessionWriterFactory : sid => captured = new SessionContentStoreWriter(store, sid),
            mcpTools : fixture.CreateProvider());
        var user = new UserConfig
        {
            Settings = new UserConfigSettings
            {
                McpServers = fixture.Source.Current.Settings,
                Media = new MediaSettings
                {
                    Image = new ImageAssistanceSettings
                    {
                        Backend = ImageAssistanceBackend.Mcp,
                        Timing  = ImageAssistanceTiming.PreRead,
                        Mcp     = new ImageAssistanceMcp("reference", "observe", mapping)
                    }
                }
            }
        };
        host.ConfigureImageAssistance(user, null);
        return host;
    }

    [Test]
    public async Task HostImagePrepared_ThenNormalAssistantTool_DeclarationOrdinalsDoNotCollide()
    {
        using var ws       = new R2BTestWorkspace("r3b-decl-ordinal");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var sessionId = Guid.NewGuid().ToString("N");
        using var writer = new SessionContentStoreWriter(store, sessionId);
        var session = new ChatSession(sessionId, workDir, TestModel);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        var turn = new SessionTurn(Guid.NewGuid().ToString("N"), "hi");
        var run = new SessionRun(Guid.NewGuid().ToString("N"), sessionId, turn.Id, modelSelection : session.ModelSelection);
        turn.AddRun(run);
        session.AddTurn(turn);
        context.Append(ChatMessage.User("hi"));

        var recorder = (SessionContentRunRecorder)writer.CreateRunRecorder(
            sessionId, turn.Id, run.Id,
            ct => writer.CommitAsync(session, context, ct),
            null);

        await recorder.StartAsync("sys", "hi", CancellationToken.None);

        var hostPrep = new ToolPreparation
        {
            CallId           = $"host-image-{Guid.NewGuid():N}",
            ToolName         = InspectMediaTool.Name,
            Capability       = ToolCapabilities.McpCall,
            Summary          = "pre-read image",
            Arguments        = new JsonObject { ["question"] = "describe" },
            McpImageApproval = new McpImageApproval("image-v1", "describe", ImmutableArray<McpImageSelection>.Empty)
        };
        await recorder.RecordHostImagePreparedAsync(hostPrep, CancellationToken.None);
        await recorder.RecordStructuredPermissionAsync(
            hostPrep, PermissionDecision.Deny, SessionContentAuthorizationStatus.ExplicitlyDenied,
            "denied", "denied", CancellationToken.None);

        // 随后同一 Run 声明首个普通工具调用：DeclarationOrdinal 必须严格递增（0 -> 1），不得冲突。
        var assistantMsg = ChatMessage.Assistant(string.Empty, [new ChatToolCall("c_norm_1", "read_file", "{}")]);
        await recorder.RecordAssistantAsync(assistantMsg, CancellationToken.None);

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT invocation_id, declaration_ordinal
            FROM tool_call
            WHERE session_id = $sid AND run_id = $rid
            ORDER BY declaration_ordinal ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$rid", run.Id);
        var ordinals = new List<(string InvId, int Ord)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) ordinals.Add((reader.GetString(0), reader.GetInt32(1)));

        Assert.That(ordinals, Has.Count.EqualTo(2));
        Assert.That(ordinals.Select(o => o.Ord).ToArray(), Is.EqualTo(new[] { 0, 1 }),
                    "Host image tool and first normal tool must have strictly monotonic DeclarationOrdinal values.");
    }

    [Test]
    public async Task RunMcpImageObservation_MultiImageAudit_Sanitization_AndNegativeRejections()
    {
        const string secret = "TOP_SECRET_CREDENTIAL_777";
        var images = MultimodalVisionModelTests.CreateImages();
        var refs   = MultimodalVisionModelTests.References(images);
        var inputFact = new SessionImageInputFact(
            SessionImageInputFact.SchemaName, Guid.NewGuid().ToString("N"), null, 0, images.Input);

        var confirmedInContext = new List<SessionImageObservation>();
        var savedFacts         = new List<SessionImageObservation>();
        var lateSecret         = "LATE_REGISTERED_SECRET_888";
        var lateSecretActive   = false;
        var obs = new RunMcpImageObservation(
            runId : Guid.NewGuid().ToString("N"),
            target : new ImageAssistanceMcp("srv", "observe", "images-v1"),
            route : ImageInputRoute.PreRead,
            currentUser : () => ChatMessage.User("describe") with { ImageInput = inputFact },
            containsSecret : text => text.Contains(secret, StringComparison.Ordinal) ||
                                     (lateSecretActive && text.Contains(lateSecret, StringComparison.Ordinal)),
            read : (_, _) => Task.FromResult(Array.Empty<byte>()),
            isCurrent : _ => Task.FromResult(true),
            matchesActiveTarget : () => true,
            save : (f, _, _) => { savedFacts.Add(f); return Task.CompletedTask; },
            applyConfirmedContext : (f, _, _) => { confirmedInContext.Add(f); return Task.CompletedTask; });
        obs.SetPublishedInputs([inputFact]);

        // 1. 多图（3 张）CreateAtomicIntentFact 必须保留全部 3 张图片的审计引用，绝不静默丢弃。
        var multiSelection = images.Input.Attachments
            .Select((att, idx) => new McpImageSelection(images.Input.Id, refs[idx], att))
            .ToImmutableArray();
        var multiPrep = new ToolPreparation
        {
            CallId           = $"host-image-{Guid.NewGuid():N}",
            ToolName         = InspectMediaTool.Name,
            Capability       = ToolCapabilities.McpCall,
            Summary          = "multi-image",
            Arguments        = new JsonObject
            {
                ["attachments"] = new JsonArray(refs.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
                ["question"]    = "Compare all 3 images."
            },
            McpImageApproval = new McpImageApproval("images-v1", "Compare all 3 images.", multiSelection)
        };
        var multiRec = new ToolCallRecord { CallId = multiPrep.CallId, InvocationId = multiPrep.CallId, ToolName = InspectMediaTool.Name };
        obs.Track(multiPrep, multiRec);

        var intentFact = obs.CreateAtomicIntentFact(multiPrep);
        Assert.That(intentFact.State, Is.EqualTo("Unknown"));
        Assert.That(intentFact.Images, Is.Not.Null);
        Assert.That(intentFact.Images!, Has.Count.EqualTo(3), "Multi-image intent must retain all 3 image references.");
        Assert.That(intentFact.Images!.Select(i => i.Sha256).ToArray(),
                    Is.EqualTo(images.Input.Attachments.Select(a => a.Sha256).ToArray()));

        // 2. 共享清洗与分流：含敏感密钥输出 -> 降级为 Failed 且绝不泄露原文；确认前不得推进上下文。
        var (unsafeFact, unsafeAtomic) = obs.PrepareAtomicTerminalSettlement(
            multiPrep, ImageObservationStatus.Completed, $"leaked {secret} in response");
        Assert.That(unsafeAtomic.State, Is.EqualTo("Failed"));
        Assert.That(unsafeAtomic.OutputText, Does.Not.Contain(secret));
        Assert.That(confirmedInContext, Is.Empty, "Must not advance context before TxB confirmation.");

        // 空输出 -> Failed。
        var (_, emptyAtomic) = obs.PrepareAtomicTerminalSettlement(multiPrep, ImageObservationStatus.Completed, "   ");
        Assert.That(emptyAtomic.State, Is.EqualTo("Failed"));

        // 超长输出 -> Partial 且截断至 MaxOutput。
        var overlong = new string('A', SessionImageObservation.MaxOutput + 128);
        var (_, partialAtomic) = obs.PrepareAtomicTerminalSettlement(multiPrep, ImageObservationStatus.Completed, overlong);
        Assert.That(partialAtomic.State, Is.EqualTo("Partial"));
        Assert.That(partialAtomic.OutputText!.Length, Is.LessThanOrEqualTo(SessionImageObservation.MaxOutput));

        // 仅在确认后调用 ApplyConfirmedAtomicTerminalAsync 才推进上下文。
        await obs.ApplyConfirmedAtomicTerminalAsync(multiPrep, unsafeFact, notify : true);
        Assert.That(confirmedInContext, Has.Count.EqualTo(1));
        Assert.That(confirmedInContext[0].Status, Is.EqualTo(ImageObservationStatus.Failed));
        Assert.That(confirmedInContext[0].Output, Does.Not.Contain(secret));

        // 3. 负测：待披露问题含敏感密钥时，Track 与 CreateAtomicIntentFact 均必须在派发前明确拒绝。
        var leakedPrep = new ToolPreparation
        {
            CallId           = $"host-image-{Guid.NewGuid():N}",
            ToolName         = InspectMediaTool.Name,
            Capability       = ToolCapabilities.McpCall,
            Summary          = "leaked-question",
            Arguments        = new JsonObject
            {
                ["attachments"] = new JsonArray(JsonValue.Create(refs[0])),
                ["question"]    = $"Inspect {lateSecret}"
            },
            McpImageApproval = new McpImageApproval("image-v1", $"Inspect {lateSecret}", [multiSelection[0]])
        };
        obs.Track(leakedPrep, new ToolCallRecord { CallId = leakedPrep.CallId, InvocationId = leakedPrep.CallId, ToolName = InspectMediaTool.Name });
        lateSecretActive = true;
        Assert.Throws<InvalidDataException>(() => obs.CreateAtomicIntentFact(leakedPrep));
    }

    [Test]
    public async Task ReopenWriter_AfterWideBatchAndMultipleReopens_NeverCollidesIds_AndPreservesCancelledAfterCommitConsistency()
    {
        using var ws       = new R2BTestWorkspace("r3b-reopen-id-and-cancel-after");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var sessionId = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sessionId, workDir, TestModel);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));

        static SessionLogRecord MakeWorkItemRecord(string title, int revision)
        {
            var item = new SessionWorkItem
            {
                Id           = Guid.NewGuid().ToString("N"),
                SourceTurnId = Guid.NewGuid().ToString("N"),
                UpdatedRunId = Guid.NewGuid().ToString("N"),
                Title        = title,
                DisplayTitle = title,
                Status       = "in_progress",
                Revision     = revision
            };
            var payload = JsonSerializer.SerializeToElement(item, SessionLogJsonContext.Default.SessionWorkItem);
            return new SessionLogRecord(Guid.NewGuid().ToString("N"), "work-item", payload);
        }

        // 1. 首代 writer 提交 1 个含 20 条事件的宽批次（远超旧 *16 猜测）。
        using (var writer1 = new SessionContentStoreWriter(store, sessionId))
        {
            await writer1.CommitAsync(session, context, CancellationToken.None);
            var wideBatch = Enumerable.Range(0, 20).Select(i => MakeWorkItemRecord($"item {i}", i + 1)).ToArray();
            await writer1.CommitControlAsync(session, context, wideBatch, CancellationToken.None);
        }

        // 2. 连续两次重开并各自提交不同载荷：绝不因 commit_id / event_id 猜测发生碰撞。
        using (var writer2 = await SessionContentStoreWriter.OpenExistingAsync(store, sessionId))
        {
            await writer2.CommitControlAsync(session, context, [MakeWorkItemRecord("reopen 2", 21)],
                                             CancellationToken.None);
        }

        using (var writer3 = await SessionContentStoreWriter.OpenExistingAsync(store, sessionId))
        {
            await writer3.CommitControlAsync(session, context, [MakeWorkItemRecord("reopen 3", 22)],
                                             CancellationToken.None);
        }

        // 3. 验证检查确认的 CancelledAfterCommit：落盘后观察到取消时，游标、健康态与宿主阻断投影必须一致推进。
        var storeDir2 = Path.Combine(ws.RootPath, "isolated-store-cancel-ack");
        var db2 = new SessionContentDatabase(storeDir2);
        await db2.CreateNewAsync(CancellationToken.None);
        await using var store2 = new SessionContentIncrementalStore(db2);

        var incompleteTool = new ScriptedTool("w_ack_cancel", "filesystem.write", "w",
                                              targetPathPrefix : Path.Combine(ws.RootPath, "ack-cancel"),
                                              execute : (_, _) => Task.FromResult(new ToolResult
                                              {
                                                  Succeeded = false, ExecutionIncomplete = true, Content = "incomplete"
                                              }));
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("w_ack_cancel", "{}", "c_ack_cancel"));
        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));
        SessionContentStoreWriter? ackWriter = null;

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(6),
            model,
            new ToolRegistry([incompleteTool]),
            "You are a test assistant.",
            permissions : permissions,
            approver : approver,
            sessionWriterFactory : sid => ackWriter = new SessionContentStoreWriter(store2, sid));

        await host.SubmitTurnAsync("Produce unknown result.", CancellationToken.None);
        Assert.That(host.InspectionPending, Is.True);
        var posBeforeAck = ackWriter!.CommitSequence;

        using var ackCts = new CancellationTokenSource();
        ackWriter.AfterCommitUncertainHook = () =>
        {
            ackCts.Cancel();
            throw new OperationCanceledException(ackCts.Token);
        };

        Assert.That(
            async () => await host.AcknowledgeInspectionAsync(CancellationToken.None),
            Throws.TypeOf<OperationCanceledException>());

        // 尽管抛出取消异常，检查确认已真实落盘：游标推进、写入器保持健康、宿主解除阻断、磁盘一致解除阻断。
        Assert.That(ackWriter.IsHealthy, Is.True, "CancelledAfterCommit on inspection ack must not poison writer.");
        Assert.That(ackWriter.CommitSequence, Is.EqualTo(posBeforeAck + 1),
                    "CancelledAfterCommit on inspection ack must advance local CommitSequence.");
        Assert.That(host.InspectionPending, Is.False,
                    "CancelledAfterCommit on inspection ack must clear host InspectionPending.");
        var snap = await store2.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        Assert.That(snap.RequiresInspection, Is.False);
        Assert.That(snap.CanDispatchSideEffects, Is.True);
    }

    [Test]
    public async Task RealChildProcessAbnormalExit_Verifies_F8_F11_F12_F13_AndRecovery()
    {
        // F8: 工具返回后、TxB 提交前子进程异常退出 -> 外部执行=1、重开保持 UnknownResult + 阻断、恢复不重放。
        {
            using var ws = new R2BTestWorkspace("r3b-child-f8");
            var (sessionId, markerLines, storeDir) = await RunCrashProbeAsync(ws.RootPath, "f8");
            Assert.That(markerLines, Has.Count.EqualTo(1), "F8: Tool must have executed exactly once before crash.");

            await using var store = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
            var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snap.RequiresInspection, Is.True);
            Assert.That(snap.CanDispatchSideEffects, Is.False);
            Assert.That(snap.ActiveRunId, Is.Not.Null);
            Assert.That(snap.Runs.Single().Status, Is.Null);
            Assert.That(snap.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));

            using var writer = await SessionContentStoreWriter.OpenExistingAsync(store, sessionId);
            await writer.RecoverDanglingRunAsync(snap.ActiveRunId!, snap.CompleteProtocolBoundary, "F8 recovery", CancellationToken.None);
            var afterRecover = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(afterRecover.ActiveRunId, Is.Null);
            Assert.That(afterRecover.RequiresInspection, Is.True, "F8: Recovery must preserve UnknownResult block.");
            Assert.That(afterRecover.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        }

        // F11 前（原子映射：最后一工具 TxB 与 AdvanceCompleteBoundary 同批）：
        // w1 已结 ConfirmedResult，w2 执行后在 TxB+边界批提交前崩溃 -> 未配对尾部回退至上一边界（2），不重放 w1/w2。
        {
            using var ws = new R2BTestWorkspace("r3b-child-f11-before");
            var (sessionId, markerLines, storeDir) = await RunCrashProbeAsync(ws.RootPath, "f11-before");
            Assert.That(markerLines, Is.EqualTo(new[] { "c_1", "c_2" }));

            await using var store = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
            var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snap.CompleteProtocolBoundary, Is.EqualTo(2),
                        "F11-before: Boundary must remain at previous complete boundary (System+User=2).");
            Assert.That(snap.ToolCalls.Single(t => t.CallId == "c_1").Outcome,
                        Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
            Assert.That(snap.ToolCalls.Single(t => t.CallId == "c_2").Outcome,
                        Is.EqualTo(SessionContentToolOutcome.UnknownResult));
            Assert.That(snap.RequiresInspection, Is.True);

            using var writer = await SessionContentStoreWriter.OpenExistingAsync(store, sessionId);
            await writer.RecoverDanglingRunAsync(snap.ActiveRunId!, snap.CompleteProtocolBoundary, "F11-before recovery", CancellationToken.None);
            var afterRecover = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(afterRecover.CompleteProtocolBoundary, Is.EqualTo(2));
            Assert.That(afterRecover.ActiveRunId, Is.Null);
            Assert.That(afterRecover.ToolCalls.Single(t => t.CallId == "c_1").Outcome,
                        Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
        }

        // F11 后：边界批提交后立即崩溃 -> 重开保留已推进的完整边界（5：System+User+Asst+Tool1+Tool2）。
        {
            using var ws = new R2BTestWorkspace("r3b-child-f11-after");
            var (sessionId, markerLines, storeDir) = await RunCrashProbeAsync(ws.RootPath, "f11-after");
            Assert.That(markerLines, Is.EqualTo(new[] { "c_1", "c_2" }));

            await using var store = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
            var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snap.CompleteProtocolBoundary, Is.EqualTo(5),
                        "F11-after: Boundary must reflect committed paired tool round (5).");
            Assert.That(snap.ToolCalls.All(t => t.Outcome == SessionContentToolOutcome.ConfirmedResult), Is.True);
            Assert.That(snap.RequiresInspection, Is.False);
            Assert.That(snap.ActiveRunId, Is.Not.Null);
            Assert.That(snap.Runs.Single().Status, Is.Null);
        }

        // F12 前：最终回复已落盘，FinishRun 提交前崩溃 -> 保持 ActiveRunId!=null、Status=null（绝不补造终态）。
        {
            using var ws = new R2BTestWorkspace("r3b-child-f12-before");
            var (sessionId, markerLines, storeDir) = await RunCrashProbeAsync(ws.RootPath, "f12-before");
            Assert.That(markerLines, Has.Count.EqualTo(1));

            await using var store = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
            var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snap.CompleteProtocolBoundary, Is.EqualTo(5),
                        "F12-before: Boundary must include final assistant reply (5).");
            Assert.That(snap.ActiveRunId, Is.Not.Null);
            Assert.That(snap.Runs.Single().Status, Is.Null, "F12-before: Must never fabricate Run status.");

            using var writer = await SessionContentStoreWriter.OpenExistingAsync(store, sessionId);
            await writer.RecoverDanglingRunAsync(snap.ActiveRunId!, snap.CompleteProtocolBoundary, "F12-before recovery", CancellationToken.None);
            var afterRecover = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(afterRecover.ActiveRunId, Is.Null);
            Assert.That(afterRecover.Runs.Single().IsDetachedByRecovery, Is.True);
            Assert.That(afterRecover.Runs.Single().Status, Is.Null);
        }

        // F12 后：FinishRun 提交后立即崩溃 -> 重开核对 ActiveRunId==null 且 Status=="Completed"。
        {
            using var ws = new R2BTestWorkspace("r3b-child-f12-after");
            var (sessionId, markerLines, storeDir) = await RunCrashProbeAsync(ws.RootPath, "f12-after");
            Assert.That(markerLines, Has.Count.EqualTo(1));

            await using var store = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
            var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snap.ActiveRunId, Is.Null);
            Assert.That(snap.Runs.Single().Status, Is.EqualTo("Completed"));
            Assert.That(snap.CanDispatchSideEffects, Is.True);
        }

        // F13 前：检查确认提交前崩溃 -> 重开仍阻断。
        {
            using var ws = new R2BTestWorkspace("r3b-child-f13-before");
            var (sessionId, _, storeDir) = await RunCrashProbeAsync(ws.RootPath, "f13-before");

            await using var store = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
            var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snap.RequiresInspection, Is.True, "F13-before: Must remain blocked.");
            Assert.That(snap.CanDispatchSideEffects, Is.False);
            Assert.That(snap.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        }

        // F13 后：检查确认提交后崩溃 -> 重开已解除阻断且保留历史 UnknownResult。
        {
            using var ws = new R2BTestWorkspace("r3b-child-f13-after");
            var (sessionId, _, storeDir) = await RunCrashProbeAsync(ws.RootPath, "f13-after");

            await using var store = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
            var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snap.RequiresInspection, Is.False, "F13-after: Committed ack must clear block on reopen.");
            Assert.That(snap.CanDispatchSideEffects, Is.True);
            Assert.That(snap.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        }
    }

    [Test]
    public async Task FreezeRequestSnapshot_MutatingImagesListWhileWaitingForGate_PreservesCanonicalHashAndPersistedPayload()
    {
        using var ws       = new R2BTestWorkspace("r3b-freeze-images");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var sessionId = Guid.NewGuid().ToString("N");
        await store.CreateSessionAsync(sessionId, workDir, TestModel.ModelId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None);

        var turnId = Guid.NewGuid().ToString("N");
        var runId  = Guid.NewGuid().ToString("N");
        await store.CommitBatchAsync(new SessionContentBatchRequest(
            sessionId,
            "c-init",
            0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            [
                new StartTurnWithUserMessageFact(turnId, 0, "hi", $"{sessionId}:msg:0", 0, $"{sessionId}:u:0", "e-init", runId, 0, null)
            ]), CancellationToken.None);

        using var enteredGate = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);

        // 1. 占用连接门禁，确保第二个提交在 FreezeRequestSnapshot 之后、写库之前确定性阻塞在 _connectionGate。
        var blockerTask = Task.Run(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(
                sessionId,
                "c-blocker",
                1,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordControlEventFact("audit", """{"event":"gate-hold"}""", "e-blocker")]),
            CancellationToken.None,
            beforeCommitFaultHook : (_, _) =>
            {
                enteredGate.Set();
                releaseGate.Wait(TimeSpan.FromSeconds(10));
            }));

        Assert.That(enteredGate.Wait(TimeSpan.FromSeconds(10)), Is.True);

        var originalImg1 = new SessionContentMcpImageReferenceFact("in1", "att1", 1, "aaaa1111");
        var originalImg2 = new SessionContentMcpImageReferenceFact("in1", "att2", 2, "bbbb2222");
        var mutableList  = new List<SessionContentMcpImageReferenceFact> { originalImg1, originalImg2 };
        var obsId        = Guid.NewGuid().ToString("N");
        var obsKey       = "freeze-key-1";

        var obsFact = new SessionContentMcpImageObservationFact(
            obsId, obsKey, "Unknown", "pending", "in1", "att1", "aaaa1111", mutableList);
        var pendingRequest = new SessionContentBatchRequest(
            sessionId,
            "c-frozen-obs",
            2,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            [new RecordHostMcpImageObservationFact(runId, obsFact, "e-frozen-obs")]);

        // 启动第二个提交（同步段会先完成 FreezeRequestSnapshot 与 canonical 计算，再挂起在 _connectionGate.WaitAsync）。
        var queuedTask = store.CommitBatchAsync(pendingRequest, CancellationToken.None);

        // 在门禁释放前就地篡改调用方原 List：若未深拷贝，落盘 JSON 将与 canonical SHA 矛盾。
        mutableList.Clear();
        mutableList.Add(new SessionContentMcpImageReferenceFact("in1", "att1", 1, "ffff9999"));

        releaseGate.Set();
        await blockerTask;
        var receipt = await queuedTask;
        Assert.That(receipt.CommitPosition, Is.EqualTo(3));

        // 核对 SQLite 实际落盘内容保持原始 2 张图，不含篡改后的 ffff9999。
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        var payloads = QueryControlEventPayloads(conn, sessionId, "image-observation");
        Assert.That(payloads, Has.Count.EqualTo(1));
        Assert.That(payloads[0], Does.Contain("aaaa1111").And.Contain("bbbb2222"));
        Assert.That(payloads[0], Does.Not.Contain("ffff9999"));

        // 幂等核对：原集合重放同 CommitId 命中幂等；篡改集合重放同 CommitId 报 IdempotencyPayloadMismatch。
        var replayOriginal = new SessionContentBatchRequest(
            sessionId, "c-frozen-obs", 2, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            [new RecordHostMcpImageObservationFact(runId, obsFact with { Images = [originalImg1, originalImg2] }, "e-frozen-obs")]);
        var replayReceipt = await store.CommitBatchAsync(replayOriginal, CancellationToken.None);
        Assert.That(replayReceipt.WasIdempotentReplay, Is.True);

        var replayTampered = new SessionContentBatchRequest(
            sessionId, "c-frozen-obs", 2, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            [new RecordHostMcpImageObservationFact(runId, obsFact with { Images = [new SessionContentMcpImageReferenceFact("in1", "att1", 1, "ffff9999")] }, "e-frozen-obs")]);
        var ex = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(replayTampered, CancellationToken.None));
        Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
    }

    [Test]
    public async Task InsertMcpObservationControlEvent_RejectsInvalidOrTamperedMultiImageTransitions_AndPreservesUnknownBlock()
    {
        using var ws       = new R2BTestWorkspace("r3b-mcp-multi-immutability");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var sessionId = Guid.NewGuid().ToString("N");
        await store.CreateSessionAsync(sessionId, workDir, TestModel.ModelId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None);

        var turnId = Guid.NewGuid().ToString("N");
        var runId  = Guid.NewGuid().ToString("N");
        var now    = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await store.CommitBatchAsync(new SessionContentBatchRequest(
            sessionId, "c-1", 0, now,
            [new StartTurnWithUserMessageFact(turnId, 0, "hi", $"{sessionId}:msg:0", 0, $"{sessionId}:u:0", "e-1", runId, 0, null)]),
            CancellationToken.None);

        var img1 = new SessionContentMcpImageReferenceFact("in1", "att1", 1, "sha111");
        var img2 = new SessionContentMcpImageReferenceFact("in1", "att2", 2, "sha222");

        // 1. 合法兼容：无 Images 的单图/旧格式观察仍正常接收。
        var legacyObsId = Guid.NewGuid().ToString("N");
        await store.CommitBatchAsync(new SessionContentBatchRequest(
            sessionId, "c-legacy-unk", 1, now,
            [new RecordHostMcpImageObservationFact(runId, new SessionContentMcpImageObservationFact(legacyObsId, "k-leg", "Unknown", "pending", "in1", "att1", "sha111", Images : null), "e-leg-1")]),
            CancellationToken.None);
        await store.CommitBatchAsync(new SessionContentBatchRequest(
            sessionId, "c-legacy-done", 2, now,
            [new RecordHostMcpImageObservationFact(runId, new SessionContentMcpImageObservationFact(legacyObsId, "k-leg", "Completed", "ok", "in1", "att1", "sha111", Images : null), "e-leg-2")]),
            CancellationToken.None);

        // 2. 结构非法：空 Images 列表 或 首图字段与 Images[0] 矛盾 -> 直接拒绝。
        var emptyEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "c-bad-empty", 3, now,
                [new RecordHostMcpImageObservationFact(runId, new SessionContentMcpImageObservationFact(Guid.NewGuid().ToString("N"), "k-bad1", "Unknown", "p", "in1", "att1", "sha111", Images : []), "e-bad-1")]),
            CancellationToken.None));
        Assert.That(emptyEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        var mismatchEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "c-bad-first", 3, now,
                [new RecordHostMcpImageObservationFact(runId, new SessionContentMcpImageObservationFact(Guid.NewGuid().ToString("N"), "k-bad2", "Unknown", "p", "in1", "att1", "WRONG_SHA", Images : [img1, img2]), "e-bad-2")]),
            CancellationToken.None));
        Assert.That(mismatchEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 3. 写入合法多图 Unknown 观察，随后尝试在终态丢图、换序、改 SHA、移除 Images -> 全部拒绝且保持 Unknown + 阻断。
        var multiObsId = Guid.NewGuid().ToString("N");
        var unkReceipt = await store.CommitBatchAsync(new SessionContentBatchRequest(
            sessionId, "c-multi-unk", 3, now,
            [new RecordHostMcpImageObservationFact(runId, new SessionContentMcpImageObservationFact(multiObsId, "k-multi", "Unknown", "pending", "in1", "att1", "sha111", Images : [img1, img2]), "e-multi-1")]),
            CancellationToken.None);

        var tamperedTerminals = new[]
        {
            // 丢弃第二张图
            new SessionContentMcpImageObservationFact(multiObsId, "k-multi", "Completed", "ok", "in1", "att1", "sha111", Images : [img1]),
            // 改变图片顺序
            new SessionContentMcpImageObservationFact(multiObsId, "k-multi", "Completed", "ok", "in1", "att2", "sha222", Images : [img2, img1]),
            // 篡改第二张图 SHA
            new SessionContentMcpImageObservationFact(multiObsId, "k-multi", "Completed", "ok", "in1", "att1", "sha111", Images : [img1, img2 with { Sha256 = "TAMPERED" }]),
            // 移除 Images 列表
            new SessionContentMcpImageObservationFact(multiObsId, "k-multi", "Completed", "ok", "in1", "att1", "sha111", Images : null)
        };

        for (var i = 0; i < tamperedTerminals.Length; i++)
        {
            var tEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
                new SessionContentBatchRequest(sessionId, $"c-tamper-{i}", unkReceipt.CommitPosition, now,
                    [new RecordHostMcpImageObservationFact(runId, tamperedTerminals[i], $"e-tamper-{i}")]),
                CancellationToken.None));
            Assert.That(tEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict),
                        $"Tampered multi-image terminal #{i} must be rejected.");
        }

        // 核对全部非法终态被拒绝后，提交位点未推进，原 Unknown 观察与副作用阻断保持完整。
        var stillBlocked = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        Assert.That(stillBlocked.LastCommitPosition, Is.EqualTo(unkReceipt.CommitPosition));
        Assert.That(stillBlocked.RequiresInspection, Is.True);
        Assert.That(stillBlocked.CanDispatchSideEffects, Is.False);
        Assert.That(stillBlocked.UnacknowledgedHostMcpObservations, Contains.Item(multiObsId));

        // 4. 提交与 Unknown 完全一致的多图终态 -> 成功解除阻断。
        await store.CommitBatchAsync(new SessionContentBatchRequest(
            sessionId, "c-multi-done", unkReceipt.CommitPosition, now,
            [new RecordHostMcpImageObservationFact(runId, new SessionContentMcpImageObservationFact(multiObsId, "k-multi", "Completed", "ok", "in1", "att1", "sha111", Images : [img1, img2]), "e-multi-done")]),
            CancellationToken.None);
        var cleared = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        Assert.That(cleared.RequiresInspection, Is.False);
        Assert.That(cleared.CanDispatchSideEffects, Is.True);
    }

    [Test]
    public async Task RealHost_IncrementalPath_TxBFailure_DoesNotLeakUnconfirmedToolResultIntoNextRequestContext()
    {
        using var ws       = new R2BTestWorkspace("r3b-txb-no-context-leak");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        const string unconfirmedMarker = "UNCONFIRMED_TXB_TOOL_OUTPUT_SENTINEL";
        var seTool = new ScriptedTool("w_leak", "filesystem.write", "write leak test",
                                      targetPathPrefix : Path.Combine(ws.RootPath, "leak"),
                                      execute : (_, _) => Task.FromResult(new ToolResult
                                      {
                                          Succeeded = true,
                                          Content   = unconfirmedMarker
                                      }));
        var model = new FakeChatClient();
        // Turn 1: TxB 失败留未配对尾部与 UnknownResult
        model.Enqueue(FakeChatClient.ToolCall("w_leak", "{}", "c_leak_1"));
        // Turn 2: 确认检查后再次成功派发副作用工具（核验逻辑/物理边界映射与 TxA 校验）
        model.Enqueue(FakeChatClient.ToolCall("w_leak", "{}", "c_leak_2"));
        model.Enqueue(FakeChatClient.Text("Turn 2 side-effect succeeded."));
        // Turn 3: 正常回合提交（核验无悬空尾时不重复触发 RecoverSessionFact）
        model.Enqueue(FakeChatClient.Text("Turn 3 normal answer."));

        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));
        var batchNum = 0;
        SessionContentStoreWriter? writer = null;

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(6),
            model,
            new ToolRegistry([seTool]),
            "You are a test assistant.",
            permissions : permissions,
            approver : approver,
            sessionWriterFactory : sid => writer = new SessionContentStoreWriter(store, sid)
            {
                BeforeCommitFaultHook = (_, _) =>
                {
                    // 1=Sys+Turn+Run, 2=ModelReq, 3=Decl+Asst, 4=Prep, 5=Auth, 6=TxA, 7=TxB
                    if (++batchNum == 7)
                        throw new IOException("Simulated TxB failure on single-tool round.");
                }
            });

        var run1 = await host.SubmitTurnAsync("Turn 1 side-effect.", CancellationToken.None);
        Assert.That(seTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(run1.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(host.InspectionPending, Is.True);

        // 解除模拟磁盘故障并确认检查，提交 Turn 2（再次成功派发副作用工具）。
        writer!.BeforeCommitFaultHook = null;
        await host.AcknowledgeInspectionAsync(CancellationToken.None);
        var run2 = await host.SubmitTurnAsync("Turn 2 side-effect after recovery.", CancellationToken.None);
        Assert.That(run2.Result?.Status, Is.EqualTo(AgentStatus.Completed), run2.Result?.Error);
        Assert.That(seTool.ExecuteCount, Is.EqualTo(2));

        // 核对 Turn 2 首个模型请求上下文绝不包含 Turn 1 未确认的 TxB 工具结果或工具配对。
        var turn2FirstRequestMessages = model.RequestLog[1].Messages;
        Assert.That(turn2FirstRequestMessages.Any(m => m.Content.Contains(unconfirmedMarker, StringComparison.Ordinal)),
                    Is.False, "Unconfirmed TxB tool result must never leak into subsequent model request context.");
        Assert.That(turn2FirstRequestMessages.Any(m => m.Role == ChatRole.Tool && m.ToolCallId == "c_leak_1"),
                    Is.False, "Unconfirmed tool call must not form a completed protocol pair in memory.");

        // 提交 Turn 3 正常回合：不得重复触发恢复。
        var run3 = await host.SubmitTurnAsync("Turn 3 normal question.", CancellationToken.None);
        Assert.That(run3.Result?.Status, Is.EqualTo(AgentStatus.Completed), run3.Result?.Error);
        Assert.That(seTool.ExecuteCount, Is.EqualTo(2));

        // 核对磁盘最终完整边界与精确恢复次数（仅 1 次 session.recovered，绝无重复恢复）。
        var finalSnap = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        // 物理消息序列：0=Sys, 1=U1, [2=Asst1 逻辑隐藏], 3=U2, 4=Asst2, 5=Tool2, 6=Asst2Final, 7=U3, 8=Asst3Final -> 边界=9
        Assert.That(finalSnap.CompleteProtocolBoundary, Is.EqualTo(9));
        Assert.That(finalSnap.RequiresInspection, Is.False);
        Assert.That(finalSnap.CanDispatchSideEffects, Is.True);

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        var auditPayloads = QueryControlEventPayloads(conn, host.Session.Id, "audit");
        var recoveryCount = auditPayloads.Count(p => p.Contains("session.recovered", StringComparison.Ordinal));
        Assert.That(recoveryCount, Is.EqualTo(1), "Only Turn 1's real unpaired tail should be recovered; Turn 2/3 must not trigger duplicate recovery.");
    }

    [Test]
    public async Task RealHost_IncrementalPath_CanceledConfirmedNotDispatched_RecordNotStartedFailure_RetainsTxAUnknownBlockAndNoPairedLeak()
    {
        using var ws       = new R2BTestWorkspace("r3b-canceled-not-started-fail");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        const string unconfirmedNotStartedMarker = "UNCONFIRMED_NOT_STARTED_SENTINEL";
        var seTool = new ScriptedTool("w_cancel_ns", "filesystem.write", "write cancel ns",
                                      targetPathPrefix : Path.Combine(ws.RootPath, "cancel-ns"),
                                      execute : (_, _) => Task.FromResult(new ToolResult
                                      {
                                          Succeeded                = false,
                                          ConfirmedNotDispatched   = true,
                                          CanceledWithKnownOutcome = true,
                                          Content                  = unconfirmedNotStartedMarker
                                      }));
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("w_cancel_ns", "{}", "c_cancel_ns_1"));
        model.Enqueue(FakeChatClient.Text("Follow-up after ack."));

        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));
        var batchNum = 0;
        SessionContentStoreWriter? writer = null;

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(6),
            model,
            new ToolRegistry([seTool]),
            "You are a test assistant.",
            permissions : permissions,
            approver : approver,
            sessionWriterFactory : sid => writer = new SessionContentStoreWriter(store, sid)
            {
                BeforeCommitFaultHook = (_, _) =>
                {
                    // 1=Sys+Turn+Run, 2=ModelReq, 3=Decl+Asst, 4=Prep, 5=Auth, 6=TxA, 7=RecordNotStarted
                    if (++batchNum == 7)
                        throw new IOException("Simulated RecordNotStarted failure after TxA.");
                }
            });

        var run1 = await host.SubmitTurnAsync("Turn 1 canceled before dispatch.", CancellationToken.None);
        Assert.That(run1.Result?.Status, Is.EqualTo(AgentStatus.Cancelled));
        Assert.That(host.InspectionPending, Is.True,
                    "When RecordNotStarted fails after TxA, host must retain TxA UnknownResult inspection block.");

        var snapBlocked = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        Assert.That(snapBlocked.RequiresInspection, Is.True);
        Assert.That(snapBlocked.CanDispatchSideEffects, Is.False);
        Assert.That(snapBlocked.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));

        // 清除故障并确认检查后发起下一轮：未确认的 NotStarted 结果绝不得在内存中形成已完成配对泄露给模型。
        writer!.BeforeCommitFaultHook = null;
        await host.AcknowledgeInspectionAsync(CancellationToken.None);
        var run2 = await host.SubmitTurnAsync("Turn 2 follow-up.", CancellationToken.None);
        Assert.That(run2.Result?.Status, Is.EqualTo(AgentStatus.Completed), run2.Result?.Error);

        var secondRequestMessages = model.RequestLog.Last().Messages;
        Assert.That(secondRequestMessages.Any(m => m.Content.Contains(unconfirmedNotStartedMarker, StringComparison.Ordinal)),
                    Is.False, "Unconfirmed NotStarted message must not leak into subsequent model request.");
        Assert.That(secondRequestMessages.Any(m => m.Role == ChatRole.Tool && m.ToolCallId == "c_cancel_ns_1"),
                    Is.False, "Unconfirmed NotStarted call must not form a completed pair in memory.");
    }

    [Test]
    public async Task ExplicitRecovery_F8AndF11Before_ContinueAndReopenAgain_NoDuplicateRecovery_CorrectOffsets_BlockBeforeAck_TxAPassesAfterAck()
    {
        // 1. F8 子进程崩溃（物理 3、完整边界 2、1 条未恢复尾）-> 显式恢复（覆盖 CancelledAfterCommit）-> 再次重开已恢复库继续写入
        {
            using var ws = new R2BTestWorkspace("r3b-f8-recover-reopen-continue");
            var (sessionId, markerLines, storeDir) = await RunCrashProbeAsync(ws.RootPath, "f8");
            Assert.That(markerLines, Has.Count.EqualTo(1));

            var db = new SessionContentDatabase(storeDir);
            await using var store = new SessionContentIncrementalStore(db);
            var crashedSnap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(crashedSnap.CompleteProtocolBoundary, Is.EqualTo(2));
            Assert.That(crashedSnap.ActiveRunId, Is.Not.Null);

            // 显式恢复且注入 CancelledAfterCommit：验证恢复已落盘且写入器同步清零未恢复尾部并保持健康。
            using (var recoveryWriter = await SessionContentStoreWriter.OpenExistingAsync(store, sessionId))
            {
                using var recCts = new CancellationTokenSource();
                recoveryWriter.AfterCommitUncertainHook = () =>
                {
                    recCts.Cancel();
                    throw new OperationCanceledException(recCts.Token);
                };
                var cancelEx = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
                    recoveryWriter.RecoverDanglingRunAsync(crashedSnap.ActiveRunId!, crashedSnap.CompleteProtocolBoundary,
                                                           "F8 explicit recovery with CancelledAfterCommit",
                                                           CancellationToken.None));
                Assert.That(cancelEx!.Category, Is.EqualTo(SessionContentErrorCategory.CancelledAfterCommit));
                Assert.That(recoveryWriter.IsHealthy, Is.True);
            }

            // 再次重开已恢复库：验证 OpenExistingAsync 依据恢复窗口还原逻辑偏移，绝不重复发 RecoverSessionFact。
            await using var reopenedStore = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
            using var writer2 = await SessionContentStoreWriter.OpenExistingAsync(reopenedStore, sessionId);

            var session = new ChatSession(sessionId, Path.Combine(ws.RootPath, "workspace"), TestModel);
            var t1 = new SessionTurn(Guid.NewGuid().ToString("N"), "turn 1");
            session.AddTurn(t1);
            var t2 = new SessionTurn(Guid.NewGuid().ToString("N"), "turn 2 after reopen");
            var r2 = new SessionRun(Guid.NewGuid().ToString("N"), sessionId, t2.Id, modelSelection : session.ModelSelection);
            t2.AddRun(r2);
            session.AddTurn(t2);

            var ctx = new ConversationContext();
            ctx.Append(ChatMessage.System("sys"));
            ctx.Append(ChatMessage.User("turn 1"));
            // U2 尚未写入上下文时调用 CommitAsync：必须为空操作，不得误判 U1 为 U2 或重复恢复。
            await writer2.CommitAsync(session, ctx, CancellationToken.None);

            // U2 写入上下文后提交：落在物理 protocol_index = 3，完整边界推进至 4。
            ctx.Append(ChatMessage.User("turn 2 after reopen"));
            await writer2.CommitAsync(session, ctx, CancellationToken.None);

            var afterTurn2Snap = await reopenedStore.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(afterTurn2Snap.CompleteProtocolBoundary, Is.EqualTo(4));
            Assert.That(afterTurn2Snap.RequiresInspection, Is.True);

            // 在 Turn 2 上声明、准备、授权一个副作用工具：确认检查前 TxA 必须被阻断；确认检查后 TxA（逻辑边界 3 -> 物理 4）通过。
            var recorder = (SessionContentRunRecorder)writer2.CreateRunRecorder(
                sessionId, t2.Id, r2.Id, ct => writer2.CommitAsync(session, ctx, ct), null);
            await recorder.RecordAssistantAsync(ChatMessage.Assistant(string.Empty, [new ChatToolCall("c_t2", "w2", "{}")]), CancellationToken.None);
            var prep = new ToolPreparation
            {
                CallId      = "c_t2",
                ToolName    = "w2",
                Capability  = "filesystem.write",
                Summary     = "write after reopen",
                Arguments   = new JsonObject(),
                TargetPaths = [Path.Combine(ws.RootPath, "after-reopen.txt")]
            };
            await recorder.RecordPreparedAsync(prep, CancellationToken.None);
            await recorder.RecordStructuredPermissionAsync(
                prep, PermissionDecision.Allow, SessionContentAuthorizationStatus.ExplicitlyAllowed,
                "allow", null, CancellationToken.None);

            var deltaRecord = new ToolCallRecord
            {
                CallId       = "c_t2",
                InvocationId = "call-00000001",
                ToolName     = "w2",
                Capability   = "filesystem.write",
                SideEffects  = true,
                State        = ToolCallExecutionState.UnknownResult
            };
            var delta = new ToolExecutionDelta(deltaRecord, 0, [deltaRecord], 0, IsExecutionIntent : true);

            // 确认检查前：SQLite 阻断副作用 TxA。
            var blockedEx = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
                writer2.CommitExecutionIntentDeltaAsync(session, r2, delta, completeProtocolBoundary : 3,
                                                        "pending check", CancellationToken.None));
            Assert.That(blockedEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

            // 确认检查后：TxA 以逻辑边界 3 映射物理边界 4 成功提交，随后 TxB 结算 ConfirmedResult。
            await writer2.CommitInspectionAcknowledgementAsync(session, DateTimeOffset.UtcNow, CancellationToken.None);
            await writer2.CommitExecutionIntentDeltaAsync(session, r2, delta, completeProtocolBoundary : 3,
                                                          "pending check", CancellationToken.None);
            await recorder.RecordResultAsync(prep, new ToolResult { Succeeded = true, Content = "w2 ok" }, CancellationToken.None);

            var finalSnap = await reopenedStore.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(finalSnap.CompleteProtocolBoundary, Is.EqualTo(6));
            Assert.That(finalSnap.RequiresInspection, Is.False);
            Assert.That(finalSnap.CanDispatchSideEffects, Is.True);

            await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            var recoveryCount = QueryControlEventPayloads(conn, sessionId, "audit")
                                .Count(p => p.Contains("session.recovered", StringComparison.Ordinal));
            Assert.That(recoveryCount, Is.EqualTo(1), "F8 reopen after recovery must never emit duplicate session.recovered.");
        }

        // 2. F11-before 子进程崩溃（物理 4、完整边界 2、2 条未恢复尾）-> 同写入器显式恢复后直接续写 Turn 2
        {
            using var ws = new R2BTestWorkspace("r3b-f11-recover-same-writer-continue");
            var (sessionId, markerLines, storeDir) = await RunCrashProbeAsync(ws.RootPath, "f11-before");
            Assert.That(markerLines, Has.Count.EqualTo(2));

            var db = new SessionContentDatabase(storeDir);
            await using var store = new SessionContentIncrementalStore(db);
            var crashedSnap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(crashedSnap.CompleteProtocolBoundary, Is.EqualTo(2));

            using var writer = await SessionContentStoreWriter.OpenExistingAsync(store, sessionId);
            await writer.RecoverDanglingRunAsync(crashedSnap.ActiveRunId!, crashedSnap.CompleteProtocolBoundary,
                                                 "F11-before explicit recovery", CancellationToken.None);

            var session = new ChatSession(sessionId, Path.Combine(ws.RootPath, "workspace"), TestModel);
            session.AddTurn(new SessionTurn(Guid.NewGuid().ToString("N"), "turn 1"));
            var t2 = new SessionTurn(Guid.NewGuid().ToString("N"), "turn 2 after f11");
            var r2 = new SessionRun(Guid.NewGuid().ToString("N"), sessionId, t2.Id, modelSelection : session.ModelSelection);
            t2.AddRun(r2);
            session.AddTurn(t2);

            var ctx = new ConversationContext();
            ctx.Append(ChatMessage.System("sys"));
            ctx.Append(ChatMessage.User("turn 1"));
            ctx.Append(ChatMessage.User("turn 2 after f11"));
            // 2 条未恢复尾已隐藏：U2 落在物理 protocol_index = 4，完整边界推进至 5，且绝不重复发 RecoverSessionFact。
            await writer.CommitAsync(session, ctx, CancellationToken.None);

            var snapAfterU2 = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snapAfterU2.CompleteProtocolBoundary, Is.EqualTo(5));

            var recorder = (SessionContentRunRecorder)writer.CreateRunRecorder(
                sessionId, t2.Id, r2.Id, ct => writer.CommitAsync(session, ctx, ct), null);
            await recorder.RecordAssistantAsync(ChatMessage.Assistant(string.Empty, [new ChatToolCall("c_f11_t2", "w3", "{}")]), CancellationToken.None);
            var prep = new ToolPreparation
            {
                CallId      = "c_f11_t2",
                ToolName    = "w3",
                Capability  = "filesystem.write",
                Summary     = "write after f11",
                Arguments   = new JsonObject(),
                TargetPaths = [Path.Combine(ws.RootPath, "after-f11.txt")]
            };
            await recorder.RecordPreparedAsync(prep, CancellationToken.None);
            await recorder.RecordStructuredPermissionAsync(
                prep, PermissionDecision.Allow, SessionContentAuthorizationStatus.ExplicitlyAllowed,
                "allow", null, CancellationToken.None);

            var deltaRecord = new ToolCallRecord
            {
                CallId       = "c_f11_t2",
                InvocationId = "call-00000001",
                ToolName     = "w3",
                Capability   = "filesystem.write",
                SideEffects  = true,
                State        = ToolCallExecutionState.UnknownResult
            };
            var delta = new ToolExecutionDelta(deltaRecord, 0, [deltaRecord], 0, IsExecutionIntent : true);

            await writer.CommitInspectionAcknowledgementAsync(session, DateTimeOffset.UtcNow, CancellationToken.None);
            await writer.CommitExecutionIntentDeltaAsync(session, r2, delta, completeProtocolBoundary : 3,
                                                         "pending check", CancellationToken.None);
            await recorder.RecordResultAsync(prep, new ToolResult { Succeeded = true, Content = "w3 ok" }, CancellationToken.None);

            await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            var recoveryCount = QueryControlEventPayloads(conn, sessionId, "audit")
                                .Count(p => p.Contains("session.recovered", StringComparison.Ordinal));
            Assert.That(recoveryCount, Is.EqualTo(1), "F11-before same-writer continuation must not emit duplicate session.recovered.");
        }
    }

    private static async Task<(string SessionId, List<string> MarkerLines, string StoreDir)> RunCrashProbeAsync(
        string workspaceRoot, string cutpoint)
    {
        var storeDir   = Path.Combine(workspaceRoot, "isolated-store");
        var workDir    = Path.Combine(workspaceRoot, "workspace");
        var markerPath = Path.Combine(workspaceRoot, "side-effect-marker.txt");
        Directory.CreateDirectory(storeDir);
        Directory.CreateDirectory(workDir);

        var probeExe = ResolveIndexProbeExePath();
        var psi = new ProcessStartInfo
        {
            FileName               = probeExe,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true
        };
        psi.ArgumentList.Add("core-crash-probe");
        psi.ArgumentList.Add(storeDir);
        psi.ArgumentList.Add(workDir);
        psi.ArgumentList.Add(markerPath);
        psi.ArgumentList.Add(cutpoint);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start TinyHarness.IndexProbe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.That(process.ExitCode, Is.EqualTo(99),
                    $"Expected isolated child process self-exit code 99 for cutpoint '{cutpoint}', got {process.ExitCode}. stdout={stdout} stderr={stderr}");

        var sessionLine = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                                .FirstOrDefault(l => l.StartsWith("session_id=", StringComparison.Ordinal));
        Assert.That(sessionLine, Is.Not.Null, $"Missing session_id output from crash probe '{cutpoint}'.");
        var sessionId = sessionLine!["session_id=".Length..].Trim();
        var markers = File.Exists(markerPath)
            ? File.ReadAllLines(markerPath).Where(l => !string.IsNullOrWhiteSpace(l)).ToList()
            : [];
        return (sessionId, markers, storeDir);
    }

    private static string ResolveIndexProbeExePath()
    {
        var testDir = TestContext.CurrentContext.TestDirectory;
        var repoRoot = Path.GetFullPath(Path.Combine(testDir, "..", "..", "..", ".."));
        var candidate = Path.Combine(repoRoot, "TinyHarness.IndexProbe", "bin", "Debug", "net11.0", "TinyHarness.IndexProbe.exe");
        if (File.Exists(candidate)) return candidate;
        var releaseCandidate = Path.Combine(repoRoot, "TinyHarness.IndexProbe", "bin", "Release", "net11.0", "TinyHarness.IndexProbe.exe");
        if (File.Exists(releaseCandidate)) return releaseCandidate;
        throw new FileNotFoundException($"TinyHarness.IndexProbe.exe not found at '{candidate}'.");
    }

    private static List<string> QueryControlEventPayloads(
        Microsoft.Data.Sqlite.SqliteConnection conn, string sessionId, string kind)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json FROM session_control_event WHERE session_id = $sid AND event_kind = $kind ORDER BY commit_position ASC, event_index ASC;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$kind", kind);
        using var reader = cmd.ExecuteReader();
        var list = new List<string>();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list;
    }

    private sealed class ScriptedApprovalProvider(Func<ApprovalRequest, ApprovalResolution> handler) : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class ScriptedTool(
        string                                                       name,
        string                                                       capability,
        string                                                       summary,
        string?                                                      targetPathPrefix = null,
        Func<ToolPreparation, CancellationToken, Task<ToolResult>>?  execute          = null) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name        = name,
            Description = summary,
            Parameters  = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName    = Definition.Name,
            CallId      = call.Id,
            Arguments   = new JsonObject(),
            Capability  = capability,
            Summary     = $"{summary}({call.Id})",
            TargetPaths = targetPathPrefix is null ? [] : [$"{targetPathPrefix}-{call.Id}.txt"]
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            if (execute is not null) return execute(preparation, cancellationToken);
            return Task.FromResult(new ToolResult { Succeeded = true, Content = $"{Definition.Name} ok" });
        }
    }
}
