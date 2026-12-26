using NUnit.Framework;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Desktop.Runtime;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class R3DIsolatedDesktopTests
{
    private static readonly SessionModelIdentity ModelId =
        new("gpt-5-mini", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
    private const string SystemPrompt = "You are a concise R3-D desktop test assistant.";

    private static AgentOptions CreateOptions() => new()
    {
        Model                     = ModelId.ModelId,
        MaxAgentSteps             = 8,
        DefaultToolTimeoutSeconds = 30,
        Context                   = new ContextOptions { ContextWindowTokens = 64_000 }
    };

    private static string CreateTempRoot(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "TinyHarness.Tests", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempRoot(string dir)
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive : true);
    }

    [Test]
    public async Task DesktopRuntime_IsolatedV3_MultiTurn_ApprovalChange_Reopen_StrictResume_And_Relock()
    {
        var root     = CreateTempRoot("r3d-desktop-v3");
        var storeDir = Path.Combine(root, "isolated-store");
        var workDir  = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workDir);

        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
            await using (var store = new SessionContentIncrementalStore(db))
            {
                var factory = new DesktopSessionFactory();
                string sessionId;

                await using (var manager = new DesktopSessionManager())
                {
                    var model1 = new ScriptedChatClient("Desktop reply 1.", "Desktop reply 2.");
                    var session1 = await manager.OpenAsync(null, ct => factory.OpenIsolatedV3Async(
                        store, workDir, ModelId, CreateOptions(), model1, new ToolRegistry([]), SystemPrompt,
                        approvalMode : SessionApprovalMode.HumanApproval, cancellationToken : ct));
                    sessionId = session1.Id;

                    var run1 = await session1.SubmitAsync("First turn");
                    Assert.That(run1.Result?.Status, Is.EqualTo(AgentStatus.Completed), run1.Result?.Error);

                    await session1.ChangeApprovalModeAsync(SessionApprovalMode.AIAutoReview);
                    var run2 = await session1.SubmitAsync("Second turn");
                    Assert.That(run2.Result?.Status, Is.EqualTo(AgentStatus.Completed), run2.Result?.Error);

                    // 打开期间同 Session 执行锁必须互斥。
                    try
                    {
                        await factory.OpenIsolatedV3Async(
                            store, workDir, ModelId, CreateOptions(), new ScriptedChatClient(), new ToolRegistry([]),
                            SystemPrompt, sessionId : sessionId, cancellationToken : CancellationToken.None);
                        Assert.Fail("Expected SessionStoreException while session lock is held.");
                    }
                    catch (SessionStoreException)
                    {
                    }

                    await manager.RemoveAsync(sessionId);
                }

                // 首屏列表与轻量详情不触发完整协议恢复。
                var list = await SessionContentIsolatedRuntime.ListSessionsAsync(db, 10, CancellationToken.None);
                Assert.That(list.Count, Is.EqualTo(1));
                Assert.That(list[0].SessionId, Is.EqualTo(sessionId));

                var detail = await SessionContentIsolatedRuntime.ReadSessionDetailAsync(db, sessionId, CancellationToken.None);
                Assert.That(detail, Is.Not.Null);
                Assert.That(detail!.CompleteProtocolBoundary, Is.GreaterThanOrEqualTo(4));

                // 重开并严格续聊第三轮。
                await using (var manager2 = new DesktopSessionManager())
                {
                    var model2 = new ScriptedChatClient("Desktop reply 3.");
                    var session2 = await manager2.OpenAsync(sessionId, ct => factory.OpenIsolatedV3Async(
                        store, workDir, ModelId, CreateOptions(), model2, new ToolRegistry([]), SystemPrompt,
                        sessionId : sessionId, cancellationToken : ct));
                    Assert.That(session2.Host.Session.Turns.Count, Is.EqualTo(2));

                    var run3 = await session2.SubmitAsync("Third turn");
                    Assert.That(run3.Result?.Status, Is.EqualTo(AgentStatus.Completed), run3.Result?.Error);
                    Assert.That(run3.Result?.FinalMessage, Is.EqualTo("Desktop reply 3."));
                }

                // 释放后应可再次获取同 Session 独占执行锁。
                using var relock = SessionContentIsolatedRuntime.AcquireSessionLock(storeDir, sessionId);
                Assert.That(relock.CanRead, Is.True);
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Test]
    public async Task DesktopRuntime_IsolatedV3_MidStreamCancel_Reopen_PreservesAnchorAndExcludesUncommitted()
    {
        var root     = CreateTempRoot("r3d-desktop-cancel");
        var storeDir = Path.Combine(root, "isolated-store");
        var workDir  = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workDir);

        string sessionId;
        try
        {
            var factory = new DesktopSessionFactory();
            {
                var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
                await using var store = new SessionContentIncrementalStore(db);
                var enteredStream     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var model1            = new CancelAwareChatClient("ANCHOR_REPLY_1", "UNCOMMITTED_DESKTOP_CHUNK", enteredStream);

                await using var session1 = await factory.OpenIsolatedV3Async(
                    store, workDir, ModelId, CreateOptions(), model1, new ToolRegistry([]), SystemPrompt,
                    cancellationToken : CancellationToken.None);
                sessionId = session1.Id;

                var r1 = await session1.SubmitAsync("Turn 1 anchor");
                Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);

                var r2Task = session1.SubmitAsync("Turn 2 cancel mid-stream");
                await enteredStream.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(session1.Cancel(), Is.True);
                var r2 = await r2Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Cancelled));
            }

            // 释放并重建 store 与宿主，验证 Cancelled 终态持久化且下一请求保留锚点、排除未提交分片。
            {
                var db2 = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
                await using var store2 = new SessionContentIncrementalStore(db2);
                var model2             = new CancelAwareChatClient("AFTER_CANCEL_OK");

                await using var session2 = await factory.OpenIsolatedV3Async(
                    store2, workDir, ModelId, CreateOptions(), model2, new ToolRegistry([]), SystemPrompt,
                    sessionId : sessionId, cancellationToken : CancellationToken.None);

                Assert.That(session2.Host.Session.Turns.Count, Is.EqualTo(2));
                Assert.That(session2.Host.Session.Turns[1].Runs[^1].Result?.Status, Is.EqualTo(AgentStatus.Cancelled));

                var r3 = await session2.SubmitAsync("Turn 3 after cancel");
                Assert.That(r3.Result?.Status, Is.EqualTo(AgentStatus.Completed), r3.Result?.Error);

                var nextMessages = model2.Requests[0].Messages;
                Assert.That(nextMessages.Any(m => m.Content?.Contains("ANCHOR_REPLY_1", StringComparison.Ordinal) == true), Is.True);
                Assert.That(nextMessages.Any(m => m.Content?.Contains("Turn 3 after cancel", StringComparison.Ordinal) == true), Is.True);
                Assert.That(nextMessages.Any(m => m.Content?.Contains("UNCOMMITTED_DESKTOP_CHUNK", StringComparison.Ordinal) == true), Is.False);
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class CancelAwareChatClient(
        string firstReply,
        string? secondUncommittedChunk = null,
        TaskCompletionSource? enteredSecondStream = null) : IChatCompletionClient
    {
        private int _call;
        public List<ChatCompletionRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var step = _call++;
            if (step == 0)
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = firstReply };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
                yield break;
            }

            yield return new ChatStreamEvent
            {
                Kind         = ChatStreamEventKind.ContentDelta,
                ContentDelta = secondUncommittedChunk ?? "uncommitted"
            };
            enteredSecondStream?.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class ScriptedChatClient(params string[] replies) : IChatCompletionClient
    {
        private readonly Queue<string> _replies = new(replies);

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            var text = _replies.Count > 0 ? _replies.Dequeue() : "Done.";
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = text };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }
}
