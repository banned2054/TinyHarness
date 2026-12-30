using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         会话 JSONL 摘要扫描器的独立回归契约：摘要字段与严格读取一致，纯归属批次只推进更新时间，标题占位按首回合切换，
///         半行结尾按严格扫描失败拒绝，缺失日志返回 null。
///     </para>
///     <para>
///         Standalone regression contracts of the session JSONL summary builder: summary fields match strict reads,
///         ownership-only batches advance update time only, the title placeholder switches on the first turn,
///         a partial tail is rejected by the strict scan, and a missing log returns null.
///     </para>
/// </summary>
public class SessionSummaryBuilderTests
{
    private static readonly SessionModelIdentity Identity =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    [Test]
    public async Task SummaryBuilder_MatchesStrictReadFields()
    {
        using var dir    = new TestTempDir();
        var       store  = dir.Root;
        var       client = new FakeChatClient();
        using var host   = NewHost(store, client);
        client.Enqueue(FakeChatClient.Text("first answer"));
        await host.SubmitTurnAsync("first question\nwith a second line", CancellationToken.None);
        client.Enqueue(FakeChatClient.ToolCall("read_thing", "{\"path\":\"src/x.cs\"}"));
        client.Enqueue(FakeChatClient.Text("second answer"));
        await host.SubmitTurnAsync("second question", CancellationToken.None);
        var sessionId = host.Session.Id;

        var build     = await SessionSummaryBuilder.BuildAsync(store, sessionId, CancellationToken.None);
        var stored    = await SessionStoreReader.ReadAsync(store, sessionId, CancellationToken.None);
        var summary   = build!.Summary;
        var logLength = new FileInfo(Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix)).Length;

        Assert.That(summary.Id, Is.EqualTo(stored!.Id));
        Assert.That(summary.WorkspaceRoot, Is.EqualTo(stored.WorkspaceRoot));
        Assert.That(summary.ProjectId, Is.EqualTo(stored.ProjectId));
        Assert.That(summary.ProjectAssignmentState, Is.EqualTo(stored.ProjectAssignmentState));
        Assert.That(summary.Title, Is.EqualTo("first question"));
        Assert.That(summary.CreatedUtc, Is.EqualTo(stored.CreatedUtc));
        Assert.That(summary.UpdatedUtc, Is.EqualTo(stored.UpdatedUtc));
        Assert.That(summary.LastActivityUtc, Is.EqualTo(stored.LastActivityUtc));
        Assert.That(summary.TurnCount, Is.EqualTo(stored.Turns.Count));
        Assert.That(summary.PermissionModeName, Is.EqualTo(stored.PermissionSelection?.Mode));
        Assert.That(summary.CommitSequence, Is.EqualTo(stored.CommitSequence));
        Assert.That(summary.IndexedBytes, Is.EqualTo(logLength));
        Assert.That(build.SourceLength, Is.EqualTo(logLength));
    }

    /// <summary>
    ///     <para>纯归属维护批次推进更新时间但不推进活动时间。</para>
    ///     <para>An ownership-only batch advances the update time but not the activity time.</para>
    /// </summary>
    [Test]
    public async Task SummaryBuilder_OwnershipOnlyBatchDoesNotAdvanceActivity()
    {
        using var dir    = new TestTempDir();
        var       store  = dir.Root;
        var       client = new FakeChatClient();
        string    sessionId;
        using (var host = NewHost(store, client))
        {
            client.Enqueue(FakeChatClient.Text("answer"));
            await host.SubmitTurnAsync("question", CancellationToken.None);
            sessionId = host.Session.Id;
        }

        var projectId = "0123456789abcdef0123456789abcdef";

        using (var writer =
               await SessionStoreWriter.OpenExistingAsync(store, sessionId, null, CancellationToken.None))
        {
            await writer.AppendRecordsAsync(
            [
                new SessionLogRecord(string.Empty, "project-binding",
                                     JsonSerializer.SerializeToElement(
                                                                       new
                                                                           SessionLogProjectBinding(SessionLogProjectBinding
                                                                                       .SchemaName, projectId),
                                                                       SessionLogJsonContext.Default
                                                                          .SessionLogProjectBinding))
            ], CancellationToken.None);
        }

        var after   = await SessionStoreReader.ReadAsync(store, sessionId, CancellationToken.None);
        var build   = await SessionSummaryBuilder.BuildAsync(store, sessionId, CancellationToken.None);
        var summary = build!.Summary;
        Assert.That(after!.ProjectId, Is.EqualTo(projectId));
        Assert.That(after.UpdatedUtc, Is.GreaterThan(after.LastActivityUtc), "归属批次应只推进更新时间");
        Assert.That(summary.ProjectId, Is.EqualTo(projectId));
        Assert.That(summary.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.Project));
        Assert.That(summary.UpdatedUtc, Is.EqualTo(after.UpdatedUtc));
        Assert.That(summary.LastActivityUtc, Is.EqualTo(after.LastActivityUtc));
    }

    /// <summary>
    ///     <para>首回合到达前标题为 ID 占位；提交回合批次后标题切换为输入首行。</para>
    ///     <para>
    ///         The title stays the id placeholder until the first turn lands, then switches to the input's first
    ///         line once a turn batch commits.
    ///     </para>
    /// </summary>
    [Test]
    public async Task SummaryBuilder_TitlePlaceholderSwitchesOnFirstTurn()
    {
        using var dir       = new TestTempDir();
        var       store     = dir.Root;
        var       sessionId = Guid.NewGuid().ToString("N");
        var       created   = DateTimeOffset.UtcNow;

        // 无回合提交只写身份与状态批次。
        using (var writer = new SessionStoreWriter(store, sessionId))
        {
            await writer.CommitAsync(new ChatSession(sessionId, dir.Root, Identity, created),
                                     new ConversationContext(new ContextOptions()), CancellationToken.None);
        }

        var initial = await SessionSummaryBuilder.BuildAsync(store, sessionId, CancellationToken.None);
        Assert.That(initial!.Summary.TurnCount, Is.EqualTo(0));
        Assert.That(initial.Summary.Title, Is.EqualTo(sessionId[..8]));

        // 第二次提交携带首个回合；writer 按已提交序号续写。
        var session = new ChatSession(sessionId, dir.Root, Identity, created);
        session.AddTurn(new SessionTurn("turn-1", "seeded projection title"));
        using (var reopened =
               await SessionStoreWriter.OpenExistingAsync(store, sessionId, null, CancellationToken.None))
        {
            await reopened.CommitAsync(session, new ConversationContext(new ContextOptions()),
                                       CancellationToken.None);
        }

        var build = await SessionSummaryBuilder.BuildAsync(store, sessionId, CancellationToken.None);
        Assert.That(build!.Summary.Title, Is.EqualTo("seeded projection title"));
        Assert.That(build.Summary.TurnCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>半行结尾按严格扫描失败报告，不产生半提交摘要。</para>
    ///     <para>A partial-line tail is a strict-scan failure and never yields a half-committed summary.</para>
    /// </summary>
    [Test]
    public async Task SummaryBuilder_RejectsPartialTail()
    {
        using var dir    = new TestTempDir();
        var       store  = dir.Root;
        var       client = new FakeChatClient();
        string    sessionId;
        using (var host = NewHost(store, client))
        {
            client.Enqueue(FakeChatClient.Text("answer"));
            await host.SubmitTurnAsync("question", CancellationToken.None);
            sessionId = host.Session.Id;
        }

        var logPath = Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix);
        await File.AppendAllTextAsync(logPath, "{\"format\":\"tinyharness.session-log/1", CancellationToken.None);

        await Assert.ThrowsAsync<SessionStoreException>(
            () => SessionSummaryBuilder.BuildAsync(store, sessionId, CancellationToken.None));
    }

    /// <summary>
    ///     <para>缺失日志返回 null。</para>
    ///     <para>A missing log returns null.</para>
    /// </summary>
    [Test]
    public async Task SummaryBuilder_MissingLogReturnsNull()
    {
        using var dir   = new TestTempDir();
        var       build = await SessionSummaryBuilder.BuildAsync(dir.Root, HexId('1'), CancellationToken.None);
        Assert.That(build, Is.Null);
    }

    private static string HexId(char seed) => new(seed, 32);

    private static ChatSessionHost NewHost(string store, FakeChatClient client) =>
        new(store,
            Identity,
            new AgentOptions { Model = "offline", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
            client,
            new ToolRegistry([]),
            "You are a test harness.",
            sessionWriterFactory : id => new SessionStoreWriter(store, id));
}
