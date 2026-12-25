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
            var batchNum = 0;
            // 1=Sys+Turn+Run, 2=Unread(HostMcpObs), 3=HostImagePrepared(Decl+Prep), 4=Authorized, 5=Audit/Grant, 6=TxA, 7=TxB
            var targetBatch = failPhase switch { "prep" => 3, "auth" => 4, "txa" => 6, "txb" => 7, _ => -1 };

            using var host = CreateMcpPreReadHost(fixture, store, model, approver, "images-v1", [], out var getWriter);
            await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
            getWriter()!.BeforeCommitFaultHook = (_, _) =>
            {
                if (++batchNum == targetBatch)
                    throw new IOException($"Simulated MCP pre-read {failPhase} failure.");
            };

            var run = await host.SubmitTurnAsync(input, token);
            var methods = await receiver.MethodsAsync(token);
            var callCount = methods.Count(m => m == "tools/call");

            if (failPhase is "prep" or "auth" or "txa")
            {
                Assert.That(callCount, Is.EqualTo(0), $"MCP pre-read {failPhase} failure must block dispatch (0 calls).");
            }
            else
            {
                Assert.That(callCount, Is.EqualTo(1),
                            $"MCP pre-read TxB failure happens after 1 execution. batchNum={batchNum}, status={run.Result?.Status}, error={run.Result?.Error}, methods=[{string.Join(",", methods)}]");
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
