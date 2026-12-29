using TinyHarness.Tests.SessionStorage.R6;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.ProjectInstructions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         宿主预检范围过滤的可观测对照：只有拥有权限权威的会话才在交给加载器前剔除工作区外
///         <see cref="TinyHarness.Core.Models.ProjectInstructions.InstructionScope" />；无权威会话把外部
///         scope 原样交给加载器，由加载器的路径检查跳过。两个用例以「先前探测到的子目录是否在外部
///         scope 轮之后保留」为判据，任一方向的过滤回归都会使一侧失败。
///     </para>
///     <para>
///         An observable contrast for the host's preflight scope filter: only a session with permission
///         authority removes out-of-workspace instruction scopes before the loader, while a session without
///         authority passes the external scope through and the loader's own path check skips it. Both tests use
///         whether a previously probed subdirectory survives the external-scope round, so a regression in
///         either filtering direction fails one side.
///     </para>
/// </summary>
public class InstructionScopeFilterTests
{
    private const string SystemPrompt = "system prompt";

    private static readonly SessionModelIdentity Identity =
        new("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);

    private static AgentOptions Options() => new()
    {
        Model = "test-model", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30
    };

    // ---- 有权威宿主：外部 scope 在交给加载器前被剔除，已探测子目录保留 ----

    [Test]
    public async Task AuthorityHost_ExternalScopeNeverReachesLoader_KeepsTrackedSubdirectory()
    {
        using var dir     = new TestTempDir();
        using var outside = new TestTempDir();
        using var store   = await V3TestSessionStore.CreateAsync();
        dir.WriteFile("AGENTS.md", "ROOT_RULE_SENTINEL");
        dir.WriteFile(Path.Combine("sub", "file.txt"), "SUBDIR_CONTENT_SENTINEL");
        outside.WriteFile("outside-entry.txt", "EXTERNAL_LIST_SENTINEL");
        var client = new FakeChatClient();
        EnqueueTwoRounds(client, dir, outside);
        var engine = new PermissionEngine(dir.Root, resourcePolicy : new TestResourcePolicy(dir.Root));
        using var host = Host(dir, store, client, engine);

        await RunSubdirectoryReadAsync(host, store);
        var outsideRun = await host.SubmitTurnAsync("list outside", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outsideRun.Result!.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={outsideRun.Result.Status} error={outsideRun.Result.Error}");
            Assert.That(outsideRun.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(AllRequestText(client), Does.Contain("outside-entry.txt"),
                        "有权威宿主的外部列举在基线放行后必须真实执行。");
            Assert.That(AllRequestText(client), Does.Not.Contain("instruction coverage"));
            Assert.That(client.Requests, Is.EqualTo(4), "两回合各两次模型请求（读取轮与最终回答）。");
        });
        Assert.That(await ProbedDirectoriesAsync(store, host.Session.Id), Is.EqualTo([".", "sub"]),
                    "外部 scope 不得进入加载器：已探测子目录必须沿用上一快照保留。");
    }

    // ---- 无权威宿主：外部 scope 到达加载器并被其路径检查跳过，探测集合缩回根 ----

    [Test]
    public async Task NoAuthorityHost_ExternalScopeReachesLoader_NarrowsTrackedDiscovery()
    {
        using var dir     = new TestTempDir();
        using var outside = new TestTempDir();
        using var store   = await V3TestSessionStore.CreateAsync();
        dir.WriteFile("AGENTS.md", "ROOT_RULE_SENTINEL");
        dir.WriteFile(Path.Combine("sub", "file.txt"), "SUBDIR_CONTENT_SENTINEL");
        outside.WriteFile("outside-entry.txt", "EXTERNAL_LIST_SENTINEL");
        var client = new FakeChatClient();
        EnqueueTwoRounds(client, dir, outside);
        using var host = Host(dir, store, client, engine : null);

        await RunSubdirectoryReadAsync(host, store);
        var outsideRun = await host.SubmitTurnAsync("list outside", CancellationToken.None);

        var call = outsideRun.Result!.ToolCalls!.Single();
        Assert.Multiple(() =>
        {
            Assert.That(outsideRun.Result.Status, Is.EqualTo(AgentStatus.Completed));
            // 覆盖检查在 Execute 内抛出，派发计数已递增：工具进入执行但未列举外部条目。
            Assert.That(outsideRun.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(call.State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(AllRequestText(client), Does.Contain("escapes the workspace root"));
            Assert.That(AllRequestText(client), Does.Not.Contain("outside-entry.txt"),
                        "无权威会话的外部列举必须在覆盖边界被拒。");
            Assert.That(AllRequestText(client), Does.Not.Contain("EXTERNAL_LIST_SENTINEL"));
            Assert.That(client.Requests, Is.EqualTo(4));
        });
        Assert.That(await ProbedDirectoriesAsync(store, host.Session.Id), Is.EqualTo(["."]),
                    "无权威宿主不预先过滤 scope：外部 scope 进入加载器后，探测集合不再沿用子目录。");
    }

    // ---- 装置 ----

    /// <summary>
    ///     <para>
    ///         构造两个回合的脚本：先读工作区子目录文件，再列举工作区外目录。子目录没有 AGENTS.md，
    ///         读取只改变探测集合而不改变规则修订，因此不会被边界延期，每回合恰两次模型请求。
    ///     </para>
    ///     <para>
    ///         Scripts two turns: read a workspace subdirectory file, then list an outside directory. The
    ///         subdirectory carries no AGENTS.md, so the read changes only the probed set and never the rule
    ///         revision, avoiding boundary deferrals and keeping exactly two model requests per turn.
    ///     </para>
    /// </summary>
    private static void EnqueueTwoRounds(FakeChatClient client, TestTempDir dir, TestTempDir outside)
    {
        client.Enqueue(FakeChatClient.ToolCall("read_file",
                                               JsonPath(Path.Combine(dir.Root, "sub", "file.txt")), "sub_read"));
        client.Enqueue(FakeChatClient.Text("inside done"));
        client.Enqueue(FakeChatClient.ToolCall("list_files", JsonPath(outside.Root), "outside_list"));
        client.Enqueue(FakeChatClient.Text("outside done"));
    }

    /// <summary>
    ///     <para>读取子目录文件并断言前置：该回合结束后已探测集合包含子目录。</para>
    ///     <para>Reads the subdirectory file and asserts the precondition that the probed set now contains it.</para>
    /// </summary>
    private static async Task RunSubdirectoryReadAsync(ChatSessionHost host, V3TestSessionStore store)
    {
        var inside = await host.SubmitTurnAsync("read sub file", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(inside.Result!.Status, Is.EqualTo(AgentStatus.Completed),
                        $"status={inside.Result.Status} error={inside.Result.Error}");
            Assert.That(inside.Result.ToolExecutions, Is.EqualTo(1));
        });
        Assert.That(await ProbedDirectoriesAsync(store, host.Session.Id), Does.Contain("sub"),
                    "前置不成立：子目录读取未进入探测集合。");
    }

    private static ChatSessionHost Host(TestTempDir dir, V3TestSessionStore store, FakeChatClient client,
                                        PermissionEngine? engine) =>
        new(dir.Root, Identity, Options(), client,
            new ToolRegistry([
                new ReadFileTool(new Workspace(dir.Root, true)),
                new ListFilesTool(new Workspace(dir.Root, true))
            ]), SystemPrompt, engine,
            instructionLoader : new ProjectInstructionLoader(dir.Workspace),
            sessionWriterFactory : id => store.CreateWriter(id));

    /// <summary>
    ///     <para>读取持久化日志中最后一条规则记录的探测目录；不依赖宿主私有上下文。</para>
    ///     <para>Reads the probed directories of the last persisted instruction record; no host internals.</para>
    /// </summary>
    private static async Task<IReadOnlyList<string>> ProbedDirectoriesAsync(V3TestSessionStore store, string sessionId)
    {
        var persisted = await store.ReadAsync(sessionId, CancellationToken.None);
        var records   = persisted?.Conversation?.ProjectInstructionRecords;
        Assert.That(records, Is.Not.Null.And.Not.Empty);
        return records![^1].Snapshot.ProbedDirectories;
    }

    private static string JsonPath(string path) =>
        new JsonObject { ["path"] = Path.GetFullPath(path) }.ToJsonString();

    /// <summary>
    ///     <para>把所有请求消息正文拼接为一段文本，供包含/缺失断言使用。</para>
    ///     <para>Joins every request message body into one text for containment and absence assertions.</para>
    /// </summary>
    private static string AllRequestText(FakeChatClient client) =>
        string.Join("\n", client.RequestLog.SelectMany(request => request.Messages).Select(message => message.Content));
}
