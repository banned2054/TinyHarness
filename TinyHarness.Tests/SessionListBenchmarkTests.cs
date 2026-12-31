using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>会话列表链路的隔离基准：用测试造数器生成合成旧 store 以复现负载规模。</para>
///     <para>
///         Isolated benchmark for the session-list chain: builds a synthetic legacy store through the test fixture
///         to reproduce load volumes.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         标记 Explicit 且带 benchmark 类别，常规测试运行不执行；负载写入 %TEMP% 隔离目录，
///         不触碰真实用户日志，不调用真实模型。结果同时输出到测试进度与负载目录下的 bench-report.json。
///     </para>
///     <para>
///         Marked Explicit with the benchmark category so normal test runs skip it; the load lives in an isolated
///         %TEMP% directory, never touching real user logs or calling a real model. Results go to the test progress
///         output and to bench-report.json inside the load directory.
///     </para>
/// </remarks>
[TestFixture]
[Category("benchmark")]
public class SessionListBenchmarkTests
{
    private const string ShortAnswer = "The quick brown fox jumps over the lazy dog near the riverbank.";

    private const string LongTurnSeed =
        "Analysis paragraph with moderately long content used to grow the log bytes for realistic paging costs. ";

    private static readonly SessionModelIdentity Identity =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    private static string FixtureRoot => Path.Combine(Path.GetTempPath(), "tinyharness-session-list-bench");

    /// <summary>
    ///     <para>生成或复用隔离合成 store：3000 短会话、20 长会话（60 回合）、10 工具密集会话（30 回合）。</para>
    ///     <para>
    ///         Builds or reuses the isolated synthetic store: 3000 short sessions, 20 long sessions (60 turns), and
    ///         10 tool-heavy sessions (30 turns).
    ///     </para>
    /// </summary>
    [Test]
    [Explicit]
    public async Task Fixture_BuildSyntheticStore_ReportsVolumes()
    {
        var (store, counts) = await EnsureFixtureAsync(CancellationToken.None);
        TestContext.Progress.WriteLine($"fixture store={store} " +
                                       $"short={counts.Short} long={counts.Long} toolHeavy={counts.ToolHeavy}");
        Assert.That(Directory.GetFiles(store, "*" + SessionLogFormat.LogFileSuffix).Length,
                    Is.EqualTo(counts.Short       + counts.Long + counts.ToolHeavy));
    }

    /// <summary>
    ///     <para>确保合成 store 存在且完整；已有完整夹具时直接复用，不追加。</para>
    ///     <para>
    ///         Ensures the synthetic store exists and is complete; an existing complete fixture is reused without
    ///         appending.
    ///     </para>
    /// </summary>
    private static async Task<(string Store, (int Short, int Long, int ToolHeavy) Counts)> EnsureFixtureAsync(
        CancellationToken cancellationToken)
    {
        const int shortCount = 3000;
        const int longCount  = 20;
        const int toolCount  = 10;
        var       root       = FixtureRoot;
        Directory.CreateDirectory(root);
        // 工作区根必须是 store 之外的独立目录，否则受保护边界校验会把归属整理判为失败。
        var store      = Path.Combine(root, "store");
        var workspaces = Path.Combine(root, "workspaces");
        Directory.CreateDirectory(workspaces);
        var markerPath = Path.Combine(root, "fixture-complete.json");
        if (File.Exists(markerPath) && Directory.Exists(store))
        {
            var counts = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(markerPath, cancellationToken))!;
            return (store, (counts[0], counts[1], counts[2]));
        }

        if (Directory.Exists(store)) Directory.Delete(store, true);
        Directory.CreateDirectory(store);

        for (var i = 0; i < shortCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await CommitSingleTurnAsync(store, WorkspaceRoot(),
                                        $"short question {i} about the workspace", ShortAnswer,
                                        cancellationToken);
        }

        // 预生成约 2KB 的长回答，避免每个回合重复构造字符串。
        var builder = new StringBuilder(2048);
        while (builder.Length < 2048) builder.Append(LongTurnSeed);
        var longAnswer = builder.ToString();

        for (var i = 0; i < longCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var       client = new FakeChatClient();
            using var host   = NewHost(WorkspaceRoot(), store, client);
            for (var turn = 0; turn < 60; turn++)
            {
                client.Enqueue(FakeChatClient.Text(longAnswer));
                await host.SubmitTurnAsync($"long session {i} turn {turn}: {LongTurnSeed}", cancellationToken);
            }
        }

        for (var i = 0; i < toolCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var       client = new FakeChatClient();
            using var host   = NewHost(WorkspaceRoot(), store, client);
            for (var turn = 0; turn < 30; turn++)
            {
                // 工具调用在无审批方时走准备失败路径，仍产生工具事实与历史条目的字节量。
                client.Enqueue(FakeChatClient.ToolCall("read_thing", $"{{\"path\":\"src/file_{i}_{turn}.cs\"}}"));
                client.Enqueue(FakeChatClient.Text(ShortAnswer));
                await host.SubmitTurnAsync($"tool session {i} turn {turn}: inspect the sources", cancellationToken);
            }
        }

        await File.WriteAllTextAsync(markerPath,
                                     JsonSerializer.Serialize(new[] { shortCount, longCount, toolCount }),
                                     cancellationToken);
        return (store, (shortCount, longCount, toolCount));
    }

    /// <summary>
    ///     <para>删除夹具标记与 store 后重建，保证每次测量从统一未绑定状态开始。</para>
    ///     <para>
    ///         Deletes the fixture marker and store before rebuilding so every measurement starts from one uniform
    ///         unbound state.
    ///     </para>
    /// </summary>
    private static async Task<(string Store, (int Short, int Long, int ToolHeavy) Counts)> RebuildFixtureAsync(
        CancellationToken cancellationToken)
    {
        var markerPath = Path.Combine(FixtureRoot, "fixture-complete.json");
        if (File.Exists(markerPath)) File.Delete(markerPath);
        var store = Path.Combine(FixtureRoot, "store");
        if (Directory.Exists(store)) Directory.Delete(store, true);
        return await EnsureFixtureAsync(cancellationToken);
    }

    /// <summary>
    ///     <para>夹具共用的执行目录；位于 store 之外，满足受保护边界。</para>
    ///     <para>The fixture's shared workspace root; outside the store, satisfying the protected boundary.</para>
    /// </summary>
    private static string WorkspaceRoot() => Path.Combine(FixtureRoot, "workspaces");

    /// <summary>
    ///     <para>提交一个单回合会话；对应真实常见日志的规模。</para>
    ///     <para>Commits a single-turn session; matching the size of typical real logs.</para>
    /// </summary>
    private static async Task CommitSingleTurnAsync(
        string store, string workspaceRoot, string input, string answer, CancellationToken cancellationToken)
    {
        var       client = new FakeChatClient();
        using var host   = NewHost(workspaceRoot, store, client);
        client.Enqueue(FakeChatClient.Text(answer));
        await host.SubmitTurnAsync(input, cancellationToken);
    }

    private static ChatSessionHost NewHost(string workspaceRoot, string store, FakeChatClient client) =>
        new(workspaceRoot,
            Identity,
            new AgentOptions { Model = "offline", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
            client,
            new ToolRegistry([]),
            "You are a benchmark harness.",
            sessionWriterFactory : id => new LegacyJsonlFixture(store, id));
}
