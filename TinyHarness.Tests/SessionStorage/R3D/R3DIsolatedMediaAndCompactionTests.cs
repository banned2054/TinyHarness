using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2B;

namespace TinyHarness.Tests.SessionStorage.R3D;

[TestFixture]
public sealed class R3DIsolatedMediaAndCompactionTests
{
    private static readonly SessionModelIdentity VisionModel =
        new("gpt-5-mini", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
    private const string SystemPrompt = "You are a concise R3-D media test assistant.";

    private static AgentOptions CreateOptions(int windowTokens = 64_000, int reservedOutput = 2_048) => new()
    {
        Model                     = VisionModel.ModelId,
        MaxAgentSteps             = 8,
        DefaultToolTimeoutSeconds = 30,
        Context                   = new ContextOptions { ContextWindowTokens = windowTokens, ReservedOutputTokens = reservedOutput }
    };

    [Test]
    public async Task Cli_IsolatedV3_NativeMultiImage_Reopen_NextRequestIncludesImages()
    {
        using var ws       = new R2BTestWorkspace("r3d-cli-image-reopen");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var multiImages = MultimodalVisionModelTests.CreateImages();
        Assert.That(multiImages.Input.Attachments.Length, Is.EqualTo(3));

        string sessionId;
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);

            var model1 = new FakeChatClient();
            model1.Enqueue(FakeChatClient.Text("Observed 3 images via CLI."));
            var opts = CreateOptions();
            using var host = await IsolatedV3CliRunner.OpenHostAsync(
                store, workDir, VisionModel, opts, model1, new ToolRegistry([]), SystemPrompt,
                cancellationToken : CancellationToken.None);
            sessionId = host.Session.Id;

            var binding = new SessionModelBinding(
                VisionModel, model1, opts.Context, opts.ReasoningEffort,
                "route-native", "prof-native", null, ownsClient : false)
            {
                SupportsImageInput = true
            };
            await host.ChangeModelAsync(binding, CancellationToken.None);

            var run = await host.SubmitTurnAsync(multiImages, CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            var firstImages = model1.RequestLog[0].UserContent!.Values
                                    .SelectMany(list => list)
                                    .OfType<ProjectedUserContent.Image>()
                                    .ToArray();
            Assert.That(firstImages, Has.Length.EqualTo(3));
        }

        // 释放旧 host/store 后完全重建，验证附件读写与下一请求恢复真实图片。
        {
            var db2 = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
            await using var store2 = new SessionContentIncrementalStore(db2);

            var model2 = new FakeChatClient();
            model2.Enqueue(FakeChatClient.Text("Follow-up after image reopen."));
            var opts2 = CreateOptions();
            using var host2 = await IsolatedV3CliRunner.OpenHostAsync(
                store2, workDir, VisionModel, opts2, model2, new ToolRegistry([]), SystemPrompt,
                sessionId : sessionId, cancellationToken : CancellationToken.None);

            var binding2 = new SessionModelBinding(
                VisionModel, model2, opts2.Context, opts2.ReasoningEffort,
                "route-native", "prof-native", null, ownsClient : false)
            {
                SupportsImageInput = true
            };
            await host2.ChangeModelAsync(binding2, CancellationToken.None);

            var run2 = await host2.SubmitTurnAsync("Follow-up question about those images", CancellationToken.None);
            Assert.That(run2.Result?.Status, Is.EqualTo(AgentStatus.Completed), run2.Result?.Error);
            Assert.That(model2.RequestLog[0].UserContent, Is.Not.Null);
            var restoredImages = model2.RequestLog[0].UserContent!.Values
                                       .SelectMany(list => list)
                                       .OfType<ProjectedUserContent.Image>()
                                       .ToArray();
            Assert.That(restoredImages, Has.Length.EqualTo(3));
            // 按 Input.Parts 中图片引用顺序逐张核对 MIME 与 SHA-256。
            var expectedOrdered = multiImages.Input.Parts
                .Where(p => p.AttachmentId is not null)
                .Select(p => multiImages.Input.Attachments.Single(a => a.Id == p.AttachmentId))
                .ToArray();
            for (var i = 0; i < expectedOrdered.Length; i++)
            {
                var att       = expectedOrdered[i];
                var actualSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(restoredImages[i].Bytes.Span));
                Assert.That(restoredImages[i].MimeType, Is.EqualTo(att.MimeType), $"MIME mismatch at index {i}");
                Assert.That(actualSha, Is.EqualTo(att.Sha256), $"SHA-256 mismatch at index {i}");
                var rel  = SessionContentAttachmentStore.GetCanonicalRelativePath(sessionId, att.Id.ToString("N"));
                var full = Path.Combine(storeDir, rel);
                Assert.That(File.Exists(full), Is.True, $"Expected external original at '{full}'.");
            }
            Assert.That(host2.Session.Turns[0].ImageInput, Is.Not.Null);
            var restoredIds = host2.Session.Turns[0].ImageInput!.Input.Parts
                .Where(p => p.AttachmentId is not null)
                .Select(p => p.AttachmentId)
                .ToArray();
            Assert.That(restoredIds, Is.EqualTo(expectedOrdered.Select(a => a.Id).ToArray()));
        }
    }

    [Test]
    public async Task Cli_IsolatedV3_Compaction_Reopen_NextRequestHasSummaryAndExcludesFolded()
    {
        using var ws       = new R2BTestWorkspace("r3d-cli-compaction-reopen");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        const string foldedMarker  = "CLI_FOLDED_ORIGINAL_SECRET_9911";
        const string summaryMarker = "CLI_COMPACTION_SUMMARY_4422";
        var          longAssistant = $"{foldedMarker} " + new string('X', 3_600);
        var opts = new AgentOptions
        {
            Model                     = VisionModel.ModelId,
            MaxAgentSteps             = 8,
            DefaultToolTimeoutSeconds = 30,
            Context                   = new ContextOptions
            {
                ContextWindowTokens       = 6_000,
                ReservedOutputTokens      = 200,
                CompactionThresholdTokens = 900,
                SummaryTokens             = 200,
                RetainedUserMessageTokens = 200
            }
        };

        string sessionId;
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);

            var model1 = new FakeChatClient();
            model1.Enqueue(FakeChatClient.TextWithUsage(100, 1_100, longAssistant));
            model1.Enqueue(FakeChatClient.TextWithUsage(1_200, 50, "Short ack 2."));
            model1.Enqueue(FakeChatClient.TextWithUsage(1_300, 50, "Short ack 3."));
            model1.Enqueue(FakeChatClient.TextWithUsage(800, 100, summaryMarker));
            model1.Enqueue(FakeChatClient.TextWithUsage(600, 50, "Short ack 4 after compaction."));

            using var host1 = await IsolatedV3CliRunner.OpenHostAsync(
                store, workDir, VisionModel, opts, model1, new ToolRegistry([]), SystemPrompt,
                cancellationToken : CancellationToken.None);
            sessionId = host1.Session.Id;

            var r1 = await host1.SubmitTurnAsync("Turn 1 question", CancellationToken.None);
            Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);
            var r2 = await host1.SubmitTurnAsync("Turn 2 question", CancellationToken.None);
            Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Completed), r2.Result?.Error);
            var r3 = await host1.SubmitTurnAsync("Turn 3 question", CancellationToken.None);
            Assert.That(r3.Result?.Status, Is.EqualTo(AgentStatus.Completed), r3.Result?.Error);
            var r4 = await host1.SubmitTurnAsync("Turn 4 triggers compaction", CancellationToken.None);
            Assert.That(r4.Result?.Status, Is.EqualTo(AgentStatus.Completed), r4.Result?.Error);

            // 验证 SQLite 中已落盘 exactly 1 个 active 检查点。
            await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM context_checkpoint WHERE session_id = $sid AND status = 'active';";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            Assert.That(Convert.ToInt32(await cmd.ExecuteScalarAsync(CancellationToken.None)), Is.EqualTo(1));
        }

        // 释放旧 host/store 后重建，严格重开并断言下一请求含摘要且不含已折叠长回答。
        {
            var db2 = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
            await using var store2 = new SessionContentIncrementalStore(db2);

            var model2 = new FakeChatClient();
            model2.Enqueue(FakeChatClient.Text("Follow-up after compaction reopen."));
            using var host2 = await IsolatedV3CliRunner.OpenHostAsync(
                store2, workDir, VisionModel, opts, model2, new ToolRegistry([]), SystemPrompt,
                sessionId : sessionId, cancellationToken : CancellationToken.None);

            Assert.That(host2.Session.Turns.Count, Is.EqualTo(4), "Full history must remain readable after compaction.");
            Assert.That(host2.Session.Turns[0].Runs[^1].Result?.FinalMessage, Is.EqualTo(longAssistant),
                        "Original turn 1 assistant text must remain verbatim after compaction.");
            var r5 = await host2.SubmitTurnAsync("Follow-up question", CancellationToken.None);
            Assert.That(r5.Result?.Status, Is.EqualTo(AgentStatus.Completed), r5.Result?.Error);

            var nextMessages = model2.RequestLog[0].Messages;
            Assert.That(nextMessages.Any(m => m.Content?.Contains(summaryMarker, StringComparison.Ordinal) == true), Is.True,
                        "Expected compaction summary in next request after reopen.");
            Assert.That(nextMessages.Any(m => m.Content?.Contains("Short ack 4 after compaction.", StringComparison.Ordinal) == true), Is.True,
                        "Expected turn 4 latest assistant reply in next request.");
            Assert.That(nextMessages.Any(m => m.Content?.Contains("Follow-up question", StringComparison.Ordinal) == true), Is.True,
                        "Expected new question in next request.");
            Assert.That(nextMessages.Any(m => m.Content?.Contains(foldedMarker, StringComparison.Ordinal) == true), Is.False,
                        "Expected folded assistant text to be excluded from next request after reopen.");
        }
    }
}
