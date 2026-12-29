using System.Collections.Immutable;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using static TinyHarness.Tests.MultimodalVisionModelTests;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed partial class MultimodalMcpSessionTests
{
    private static readonly SessionModelIdentity Identity =
        new("test-model", "http://127.0.0.1/v1", ChatApiKind.ChatCompletions);

    [Test]
    public async Task ApprovedCallMatchesReceipt(
        [Values] bool stdio, [Values] bool preRead, [Values("image-v1", "images-v1")] string mapping)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var fixture = new McpProviderFixture();
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        await using var receiver = new McpImageReceiver();
        await receiver.AddAsync(fixture, mapping, stdio, false, token);
        var input = Input(mapping);
        var expected = input.Input.Parts.Where(part => part.AttachmentId.HasValue)
                            .Select(part => input.Input.Attachments.Single(image => image.Id == part.AttachmentId)).ToArray();
        Assert.That(expected.Select(image => image.Number), Is.EqualTo(mapping == "image-v1" ? new[] { 1 } : [3, 1, 2]));
        var model = Model(input, preRead);
        var approver = new McpApprover
        {
            OnPrompt = async (prompt, cancellation) =>
            {
                var trace = await receiver.MethodsAsync(cancellation);
                Assert.That(trace, Does.Not.Contain("tools/call"));
                if (prompt.IsExternalCall)
                {
                    Assert.That(trace, Does.Contain("tools/list"));
                    Assert.That(model.Requests, Is.EqualTo(preRead ? 0 : 1));
                }
                else Assert.That(trace, Is.Empty);
            }
        };
        using var host = Host(fixture, store, model, approver, mapping, preRead);
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
        var run = await host.SubmitTurnAsync(input, token);

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error + fixture.Sink.Text);
        Assert.That(run.Result!.ToolExecutions, Is.EqualTo(1));
        Assert.That(model.Requests, Is.EqualTo(preRead ? 1 : 2));
        Assert.That(approver.Requests.Select(prompt => prompt.IsExternalCall), Is.EqualTo(stdio ? new[] { false, true } : [true]));
        var request = approver.Requests.Last();
        Assert.That(request.AllowedScopes, Is.EqualTo(new[] { GrantScope.SingleOperation }));
        var approved = request.Preparation.McpImageApproval!;
        Assert.That(approved.Mapping, Is.EqualTo(mapping));
        Assert.That(approved.Images.Select(image => image.Attachment.Id), Is.EqualTo(expected.Select(image => image.Id)));
        Assert.That(approved.Question, Does.Contain("Compare"));
        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods.Count(method => method == "start"), Is.EqualTo(stdio ? 1 : 0));
        Assert.That(methods.Count(method => method == (stdio ? "initialize" : "server/discover")), Is.EqualTo(1));
        Assert.That(methods.Count(method => method == "tools/list"), Is.EqualTo(1));
        Assert.That(methods.Count(method => method == "tools/call"), Is.EqualTo(1));
        var receipt = await receiver.ReceiptAsync(token);
        Assert.That(receipt["tool"]!.GetValue<string>(), Is.EqualTo("observe"));
        Assert.That(receipt["mapping"]!.GetValue<string>(), Is.EqualTo(mapping));
        Assert.That(receipt["question"]!.GetValue<string>(), Is.EqualTo(approved.Question));
        var received = receipt["images"]!.AsArray();
        Assert.That(received, Has.Count.EqualTo(expected.Length));
        for (var index = 0; index < expected.Length; index++)
        {
            var image = received[index]!;
            var original = expected[index];
            Assert.That(image["sha256"]!.GetValue<string>(), Is.EqualTo(original.Sha256));
            Assert.That(image["mimeType"]!.GetValue<string>(), Is.EqualTo(original.MimeType));
            Assert.That(image["length"]!.GetValue<int>(), Is.EqualTo(original.ByteLength));
            if (mapping == "images-v1")
                Assert.That(image["label"]!.GetValue<string>(), Is.EqualTo(approved.Images[index].Label));
            var encoded = Convert.ToBase64String(input.Originals[original.Id].AsSpan());
            Assert.That(request.Preparation.Arguments.ToJsonString(), Does.Not.Contain(encoded));
            Assert.That(fixture.Sink.Text, Does.Not.Contain(encoded));
        }

        var log = await ReadLogAsync(store, host, token);
        foreach (var original in input.Originals.Values)
            Assert.That(log, Does.Not.Contain(Convert.ToBase64String(original.AsSpan())[..32]));
        var saved = await store.ReadAsync(host.Session.Id, token);
        var restored = SessionResume.Restore(saved, fixture.Workspace.Root, "system");
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(saved.ImageObservations.Last().Status, Is.EqualTo(ImageObservationStatus.Completed));
        Assert.That(saved.ImageObservations.Last().ToolCallId, Is.EqualTo(preRead ? null : "read-images"));
        Assert.That(model.RequestLog.Last().Messages.Any(message => message.Content?.Contains("offline image observation") == true), Is.True);
        Assert.That(restored.Context.Messages.Count(message => message.Role == ChatRole.Tool), Is.EqualTo(preRead ? 0 : 1));
        Assert.That(restored.Context.Messages.Count(message => message.ToolCalls?.Count > 0), Is.EqualTo(preRead ? 0 : 1));
    }

    [Test]
    public async Task RejectedImageCallNeverReachesReceiver(
        [Values] bool stdio, [Values] bool preRead, [Values("denied", "too-many", "changed-target", "changed-original")] string reason)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var fixture = new McpProviderFixture();
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        await using var receiver = new McpImageReceiver();
        var mapping = reason == "too-many" ? "image-v1" : "images-v1";
        var server = await receiver.AddAsync(fixture, mapping, stdio, false, token);
        var input = CreateImages();
        var model = Model(input, preRead);
        var approver = new McpApprover(prompt =>
        {
            if (prompt.IsExternalCall)
            {
                if (reason == "denied") return ApprovalResolution.Denied("denied");
                if (reason == "changed-target")
                {
                    if (server.Stdio is { } launch)
                    {
                        var changed = new McpStdioSettings
                        {
                            Command = launch.Command, WorkingDirectory = launch.WorkingDirectory,
                            Backend = launch.Backend, EnvironmentAllowlist = launch.EnvironmentAllowlist,
                            Arguments = [.. launch.Arguments, "changed"]
                        };
                        fixture.Source.Set(server with { Stdio = changed });
                    }
                    else fixture.Source.Set(server with { Url = server.Url + "/changed" });
                }
            }
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        });
        using var host = Host(fixture, store, model, approver, mapping, preRead);
        var originalChanged = false;
        var changedOriginals = new Dictionary<Guid, string>();
        if (reason == "changed-original")
            host.BeforeImageReadForTests = async (image, cancellation) =>
            {
                Assert.That(approver.Requests.Last().IsExternalCall, Is.True);
                var path = new SessionContentAttachmentStore(store.Database).GetAttachmentFullPath(host.Session.Id, image.Id.ToString("N"));
                Assert.That(File.Exists(path), Is.True);
                await File.WriteAllBytesAsync(path, new byte[image.ByteLength], cancellation);
                changedOriginals[image.Id] = path;
                originalChanged = true;
            };
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
        var run = await host.SubmitTurnAsync(input, token);
        Assert.That(originalChanged, Is.EqualTo(reason == "changed-original"));
        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods, Does.Contain("tools/list"), run.Result?.Error + fixture.Sink.Text);
        Assert.That(methods, Does.Not.Contain("tools/call"));
        Assert.That(approver.Requests.Count(prompt => !prompt.IsExternalCall), Is.EqualTo(stdio ? 1 : 0));
        Assert.That(approver.Requests.Count(prompt => prompt.IsExternalCall), Is.EqualTo(reason == "too-many" ? 0 : 1));
        Assert.That(run.Result!.ToolExecutions, Is.Zero);
        Assert.That(host.InspectionPending, Is.False);
        if (reason != "changed-original") return;

        var sessionId = host.Session.Id;
        host.Dispose();
        await using (var connection = await store.OpenConnectionAsync(token))
        {
            using var command = connection.CreateCommand();
            // IntentCommitted 的暂态 outcome 也是 UnknownResult，按事件类型区分终态结算。
            command.CommandText = """
                SELECT c.lifecycle, c.outcome, e.event_kind, e.outcome_after
                FROM tool_call c LEFT JOIN tool_call_event e
                  ON e.session_id = c.session_id AND e.run_id = c.run_id AND e.invocation_id = c.invocation_id
                 AND e.event_kind IN ('KnownNotStarted', 'UnknownResult', 'ConfirmedResult')
                WHERE c.session_id = $sid AND c.run_id = $rid
                """;
            command.Parameters.AddWithValue("$sid", sessionId);
            command.Parameters.AddWithValue("$rid", run.Id);
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.That(await reader.ReadAsync(token), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("Settled"));
            Assert.That(reader.GetString(1), Is.EqualTo("KnownNotStarted"));
            Assert.That(reader.GetString(2), Is.EqualTo("KnownNotStarted"));
            Assert.That(reader.GetString(3), Is.EqualTo("KnownNotStarted"));
            Assert.That(await reader.ReadAsync(token), Is.False);
        }

        // 结算核验后只复原被篡改的原件，正常重开仍须通过附件完整性校验。
        foreach (var (imageId, path) in changedOriginals)
            await File.WriteAllBytesAsync(path, input.Originals[imageId].ToArray(), token);

        var snapshot = await store.ReadAsync(sessionId, token);
        var restored = SessionResume.Restore(snapshot, fixture.Workspace.Root, "system");
        Assert.That(restored.NeedsInspection, Is.Null);
        string[] expectedCalls = preRead ? [] : ["read-images"];
        var messages = restored.Context.Messages;
        Assert.That(messages.SelectMany(message => message.ToolCalls ?? []).Select(call => call.Id), Is.EqualTo(expectedCalls));
        Assert.That(messages.Where(message => message.Role == ChatRole.Tool).Select(message => message.ToolCallId),
                    Is.EqualTo(expectedCalls));
    }

    [Test]
    public async Task LostResponseBlocksAfterReopen([Values] bool stdio, [Values] bool preRead)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var fixture = new McpProviderFixture();
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        await using var receiver = new McpImageReceiver();
        await receiver.AddAsync(fixture, "images-v1", stdio, true, token);
        var input = CreateImages();
        var model = Model(input, preRead);
        string id;
        using (var host = Host(fixture, store, model, new McpApprover(), "images-v1", preRead))
        {
            id = host.Session.Id;
            await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
            var run = await host.SubmitTurnAsync(input, token);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed), run.Result?.Error);
            Assert.That(run.Result!.ToolExecutions, Is.EqualTo(1), run.Result.Error + fixture.Sink.Text);
            Assert.That(host.InspectionPending, Is.True);
        }

        var snapshot = await store.ReadAsync(id, token);
        var fact = snapshot.Turns.Single().Runs.Single().ToolCalls!.Single();
        Assert.That(fact.State, Is.EqualTo(nameof(ToolCallExecutionState.UnknownResult)));
        Assert.That(fact.InvocationId, Is.Not.Null.And.Not.Empty);
        Assert.That(snapshot.ImageObservations.Last().Status, Is.EqualTo(ImageObservationStatus.Unknown));
        var restored = SessionResume.Restore(snapshot, fixture.Workspace.Root, "system");
        Assert.That(restored.NeedsInspection, Is.Not.Null.And.Not.Empty);
        var retry = Model(input, false);
        var prompts = new McpApprover();
        using var resumed = new ChatSessionHost(restored.Session, restored.Context, Options(), retry, new ToolRegistry([]),
                                                "system", fixture.Engine, prompts, needsInspection: restored.NeedsInspection,
                                                mcpTools: fixture.CreateProvider())
        {
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true)
        };
        resumed.ConfigureImageAssistance(Config(fixture, "images-v1", preRead), null);
        var continued = await resumed.SubmitTurnAsync("try again", token);
        Assert.That(resumed.InspectionPending, Is.True);
        Assert.That(continued.Result!.ToolExecutions, Is.Zero);
        Assert.That(prompts.Requests, Is.Empty);
        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods.Count(method => method == "tools/list"), Is.EqualTo(1));
        Assert.That(methods.Count(method => method == "tools/call"), Is.EqualTo(1));
        Assert.That((await receiver.ReceiptAsync(token))["images"]!.AsArray(), Has.Count.EqualTo(3));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task UnavailableAndDeniedMcpImageApprovalRecordKnownNotStartedExactlyOnceOnV3(
        bool denied, bool cancel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var fixture = new McpProviderFixture();
        using var dir = new TestTempDir();
        await using var receiver = new McpImageReceiver();
        await receiver.AddAsync(fixture, "images-v1", false, false, token);
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, token);
        var input = CreateImages();
        var model = Model(input, preRead : false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var approver = new McpApprover(prompt =>
        {
            if (!prompt.IsExternalCall) return ApprovalResolution.Granted(GrantScope.SingleOperation);
            if (cancel) stop.Cancel();
            return denied ? ApprovalResolution.Denied("blocked") : ApprovalResolution.Unavailable("channel closed");
        });

        string sessionId;
        string runId;
        await using (var store = new SessionContentIncrementalStore(runtime.Database))
        using (var host = new ChatSessionHost(
            fixture.Workspace.Root, Identity, Options(), model, new ToolRegistry([]), "system",
            fixture.Engine, approver,
            sessionWriterFactory : id => SessionContentIsolatedRuntime.CreateLockedWriter(store, id),
            mcpTools : fixture.CreateProvider())
        {
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true)
        })
        {
            host.ConfigureImageAssistance(Config(fixture, "images-v1", preRead : false), null);
            await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
            var run = await host.SubmitTurnAsync(input, stop.Token);
            Assert.That(run.Result?.Status, Is.EqualTo(cancel ? AgentStatus.Cancelled : AgentStatus.Completed), run.Result?.Error + fixture.Sink.Text);
            Assert.That(host.PersistenceWarning, Is.Null);
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(run.Result!.ToolExecutions, Is.Zero);
            sessionId = host.Session.Id;
            runId = run.Id;
        }

        // 核验 tool_call 恰好结算为 KnownNotStarted 一次（无漏记、无重复事件），且未发往远端 tools/call。
        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods, Does.Not.Contain("tools/call"));
        await using var conn = await runtime.Database.OpenVerifiedV3ConnectionAsync(token);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT outcome FROM tool_call WHERE session_id = $sid AND run_id = $rid;";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$rid", runId);
            Assert.That(await cmd.ExecuteScalarAsync(token), Is.EqualTo("KnownNotStarted"));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT COUNT(*) FROM tool_call_event
                WHERE session_id = $sid AND run_id = $rid AND outcome_after = 'KnownNotStarted';
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$rid", runId);
            Assert.That(await cmd.ExecuteScalarAsync(token), Is.EqualTo(1L));
        }

        var persisted = await SessionContentIsolatedRuntime.ReadPersistedSessionAsync(runtime.Database, sessionId, token);
        Assert.That(persisted.ImageObservations, Is.Not.Empty);
        var expectedStatus = denied ? ImageObservationStatus.Rejected : ImageObservationStatus.NotDispatched;
        Assert.That(persisted.ImageObservations.Last().Status, Is.EqualTo(expectedStatus));
    }

    private static PreparedUserImageInput Input(string mapping)
    {
        var images = CreateImages();
        if (mapping == "images-v1") return images;
        var first = images.Input.Attachments[0];
        var single = new UserImageInput(images.Input.Id, [UserInputPart.FromText("Compare "), UserInputPart.FromImage(first.Id)], [first]);
        return new PreparedUserImageInput(single, ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty.Add(first.Id, images.Originals[first.Id]));
    }

    private static FakeChatClient Model(PreparedUserImageInput input, bool preRead)
    {
        var model = new FakeChatClient();
        var references = References(input);
        if (!preRead)
            EnqueueTool(model, references.Length == 1 ? references : [references[2], references[0], references[1]],
                        "Compare these images.", "read-images");
        model.Enqueue(FakeChatClient.Text("Done."));
        return model;
    }

    internal static async Task<string> ReadLogAsync(V3TestSessionStore store, ChatSessionHost host, CancellationToken token)
    {
        return string.Join(Environment.NewLine, await store.ReadRowsAsync(host.Session.Id, token));
    }

    private static AgentOptions Options() => McpDispatch.Options() with { EnableWorkItems = false };

    private static ChatSessionHost Host(McpProviderFixture fixture, V3TestSessionStore store, FakeChatClient model,
                                        McpApprover approver, string mapping, bool preRead)
    {
        var host = new ChatSessionHost(fixture.Workspace.Root, Identity, Options(), model, new ToolRegistry([]),
                                       "system", fixture.Engine, approver, sessionWriterFactory: id => store.CreateWriter(id),
                                       mcpTools: fixture.CreateProvider())
        {
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true)
        };
        host.ConfigureImageAssistance(Config(fixture, mapping, preRead), null);
        return host;
    }

    private static UserConfig Config(McpProviderFixture fixture, string mapping, bool preRead) => new()
    {
        Settings = new UserConfigSettings
        {
            McpServers = fixture.Source.Current.Settings,
            Media = new MediaSettings
            {
                Image = new ImageAssistanceSettings
                {
                    Backend = ImageAssistanceBackend.Mcp,
                    Timing = preRead ? ImageAssistanceTiming.PreRead : ImageAssistanceTiming.OnDemand,
                    Mcp = new ImageAssistanceMcp("reference", "observe", mapping)
                }
            }
        }
    };
}
