using System.Collections.Immutable;
using System.Security.Cryptography;
using NUnit.Framework;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Desktop.Runtime;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class R3DIsolatedDesktopMediaTests
{
    private static readonly SessionModelIdentity VisionModel =
        new("gpt-5-mini", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
    private const string SystemPrompt = "You are a concise R3-D desktop media test assistant.";

    private static AgentOptions CreateOptions(int windowTokens = 64_000, int reservedOutput = 2_048) => new()
    {
        Model                     = VisionModel.ModelId,
        MaxAgentSteps             = 8,
        DefaultToolTimeoutSeconds = 30,
        Context                   = new ContextOptions { ContextWindowTokens = windowTokens, ReservedOutputTokens = reservedOutput }
    };

    private static string CreateTempRoot(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "TinyHarness.Tests", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static PreparedUserImageInput CreateSinglePngInput(string leadingText)
    {
        const string pngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC";
        var          bytes     = Convert.FromBase64String(pngBase64);
        var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", bytes.Length,
                                            Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, 1);
        ImmutableArray<UserInputPart> parts = string.IsNullOrEmpty(leadingText)
            ? [UserInputPart.FromImage(image.Id)]
            : [UserInputPart.FromText(leadingText), UserInputPart.FromImage(image.Id)];
        return new PreparedUserImageInput(new UserImageInput(Guid.NewGuid(), parts, [image]),
                                          ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty.Add(
                                              image.Id, ImmutableArray.CreateRange(bytes)));
    }

    [Test]
    public async Task DesktopRuntime_IsolatedV3_NativeImage_Reopen_NextRequestIncludesExactBytesAndMime()
    {
        var root     = CreateTempRoot("r3d-desktop-image");
        var storeDir = Path.Combine(root, "isolated-store");
        var workDir  = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workDir);

        var imageInput = CreateSinglePngInput("Describe this pixel.");
        var expected   = imageInput.Input.Attachments[0];
        string sessionId;

        try
        {
            var factory = new DesktopSessionFactory();
            {
                var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
                await using var store = new SessionContentIncrementalStore(db);
                var model1 = new CapturingChatClient("Desktop saw 1 image.");
                var opts   = CreateOptions();

                await using var session1 = await factory.OpenIsolatedV3Async(
                    store, workDir, VisionModel, opts, model1, new ToolRegistry([]), SystemPrompt,
                    cancellationToken : CancellationToken.None);
                sessionId = session1.Id;

                var binding1 = new SessionModelBinding(
                    VisionModel, model1, opts.Context, opts.ReasoningEffort,
                    "route-native", "prof-native", null, ownsClient : false)
                {
                    SupportsImageInput = true
                };
                await session1.Host.ChangeModelAsync(binding1, CancellationToken.None);

                var run1 = await session1.SubmitAsync(imageInput);
                Assert.That(run1.Result?.Status, Is.EqualTo(AgentStatus.Completed), run1.Result?.Error);
                Assert.That(model1.Requests, Has.Count.EqualTo(1));
                var firstImages = model1.Requests[0].UserContent!.Values
                                        .SelectMany(list => list)
                                        .OfType<ProjectedUserContent.Image>()
                                        .ToArray();
                Assert.That(firstImages, Has.Length.EqualTo(1));
            }

            // 释放旧宿主与 store 后完全重建，核对下一请求投影字节哈希与 MIME。
            {
                var db2 = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
                await using var store2 = new SessionContentIncrementalStore(db2);
                var model2 = new CapturingChatClient("Follow-up after desktop image reopen.");
                var opts2  = CreateOptions();

                await using var session2 = await factory.OpenIsolatedV3Async(
                    store2, workDir, VisionModel, opts2, model2, new ToolRegistry([]), SystemPrompt,
                    sessionId : sessionId, cancellationToken : CancellationToken.None);

                var binding2 = new SessionModelBinding(
                    VisionModel, model2, opts2.Context, opts2.ReasoningEffort,
                    "route-native", "prof-native", null, ownsClient : false)
                {
                    SupportsImageInput = true
                };
                await session2.Host.ChangeModelAsync(binding2, CancellationToken.None);

                var run2 = await session2.SubmitAsync("Follow-up about that image.");
                Assert.That(run2.Result?.Status, Is.EqualTo(AgentStatus.Completed), run2.Result?.Error);
                Assert.That(model2.Requests, Has.Count.EqualTo(1));
                var restoredImages = model2.Requests[0].UserContent!.Values
                                           .SelectMany(list => list)
                                           .OfType<ProjectedUserContent.Image>()
                                           .ToArray();
                Assert.That(restoredImages, Has.Length.EqualTo(1));
                Assert.That(restoredImages[0].MimeType, Is.EqualTo(expected.MimeType));
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(restoredImages[0].Bytes.Span));
                Assert.That(actualSha, Is.EqualTo(expected.Sha256));
                Assert.That(session2.Host.Session.Turns[0].ImageInput?.Input.Attachments[0].Id, Is.EqualTo(expected.Id));
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive : true);
        }
    }

    [Test]
    public async Task DesktopRuntime_IsolatedV3_Compaction_Reopen_NextRequestHasSummaryAndExcludesFolded()
    {
        var root     = CreateTempRoot("r3d-desktop-compaction");
        var storeDir = Path.Combine(root, "isolated-store");
        var workDir  = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workDir);

        const string foldedMarker  = "DESKTOP_FOLDED_ORIGINAL_SECRET_8811";
        const string summaryMarker = "DESKTOP_COMPACTION_SUMMARY_3322";
        var          longAssistant = $"{foldedMarker} " + new string('Z', 3_600);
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
        try
        {
            var factory = new DesktopSessionFactory();
            {
                var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
                await using var store = new SessionContentIncrementalStore(db);
                var model1 = new CapturingChatClient(
                    longAssistant,
                    "Desktop short ack 2.",
                    "Desktop short ack 3.",
                    summaryMarker,
                    "Desktop short ack 4 after compaction.");

                await using var session1 = await factory.OpenIsolatedV3Async(
                    store, workDir, VisionModel, opts, model1, new ToolRegistry([]), SystemPrompt,
                    cancellationToken : CancellationToken.None);
                sessionId = session1.Id;

                var r1 = await session1.SubmitAsync("Turn 1 question");
                Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);
                var r2 = await session1.SubmitAsync("Turn 2 question");
                Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Completed), r2.Result?.Error);
                var r3 = await session1.SubmitAsync("Turn 3 question");
                Assert.That(r3.Result?.Status, Is.EqualTo(AgentStatus.Completed), r3.Result?.Error);
                var r4 = await session1.SubmitAsync("Turn 4 triggers compaction");
                Assert.That(r4.Result?.Status, Is.EqualTo(AgentStatus.Completed), r4.Result?.Error);

                await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM context_checkpoint WHERE session_id = $sid AND status = 'active';";
                cmd.Parameters.AddWithValue("$sid", sessionId);
                Assert.That(Convert.ToInt32(await cmd.ExecuteScalarAsync(CancellationToken.None)), Is.EqualTo(1));
            }

            // 释放旧宿主与 store 后重建，严格重开并断言下一请求含摘要且不含已折叠长回答。
            {
                var db2 = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
                await using var store2 = new SessionContentIncrementalStore(db2);
                var model2 = new CapturingChatClient("Desktop follow-up after compaction reopen.");

                await using var session2 = await factory.OpenIsolatedV3Async(
                    store2, workDir, VisionModel, opts, model2, new ToolRegistry([]), SystemPrompt,
                    sessionId : sessionId, cancellationToken : CancellationToken.None);

                Assert.That(session2.Host.Session.Turns.Count, Is.EqualTo(4), "Full history must remain readable after compaction.");
                Assert.That(session2.Host.Session.Turns[0].Runs[^1].Result?.FinalMessage, Is.EqualTo(longAssistant),
                            "Original turn 1 assistant text must remain verbatim after compaction.");
                var r5 = await session2.SubmitAsync("Follow-up question");
                Assert.That(r5.Result?.Status, Is.EqualTo(AgentStatus.Completed), r5.Result?.Error);

                var nextMessages = model2.Requests[0].Messages;
                Assert.That(nextMessages.Any(m => m.Content?.Contains(summaryMarker, StringComparison.Ordinal) == true), Is.True,
                            "Expected compaction summary in next request after reopen.");
                Assert.That(nextMessages.Any(m => m.Content?.Contains("Desktop short ack 4 after compaction.", StringComparison.Ordinal) == true), Is.True,
                            "Expected turn 4 latest assistant reply in next request.");
                Assert.That(nextMessages.Any(m => m.Content?.Contains("Follow-up question", StringComparison.Ordinal) == true), Is.True,
                            "Expected new question in next request.");
                Assert.That(nextMessages.Any(m => m.Content?.Contains(foldedMarker, StringComparison.Ordinal) == true), Is.False,
                            "Expected folded assistant text to be excluded from next request after reopen.");
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive : true);
        }
    }

    private sealed class CapturingChatClient(params string[] replies) : IChatCompletionClient
    {
        private readonly Queue<string> _replies = new(replies);
        public List<ChatCompletionRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            var text = _replies.Count > 0 ? _replies.Dequeue() : "Done.";
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = text };
            yield return new ChatStreamEvent
            {
                Kind         = ChatStreamEventKind.End,
                InputTokens  = 1_200,
                OutputTokens = 100,
                FinishReason = "stop"
            };
        }
    }
}
