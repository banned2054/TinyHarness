using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Cli;
using TinyHarness.Cli.Commands;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         MCP 在宿主展示层的契约：外部调用的审批事实行（目的地、原始工具名、单次确认、无规则可存，
///         不出现本地后端与路径措辞）、CLI 审批器的独立标题与选项、可见诊断的单行文本与上屏规则，
///         CLI 事件出口把诊断写往诊断流而不与工具行交错，以及 <c>config show</c> 只展示凭据引用。
///     </para>
///     <para>
///         The host-presentation contract for MCP: the approval fact lines of an external call (destination,
///         original tool name, single confirmation, no rule to save, and none of the local backend or path wording),
///         the CLI approver's distinct title and options, the single-line text and on-screen rule of visible
///         diagnostics, the CLI event exit writing diagnostics to the diagnostics stream without interleaving with
///         tool lines, and <c>config show</c> listing credential references only.
///     </para>
/// </summary>
public class McpHostDisplayTests
{
    private const string SearchSchema =
        """{"type":"object","properties":{"query":{"type":"string","description":"The documentation query to search for."}},"required":["query"]}""";

    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    // ---- ApprovalDisplay.DescribeLines ----

    [Test]
    public async Task DescribeLines_ForAnExternalCall_ShowsDestinationAndSingleConfirmation_WithoutLocalBackendLines()
    {
        var (preparation, endpoint) = await PrepareRealExternalCallAsync("""{"query":"tiny harness"}""");

        var lines = ApprovalDisplay.DescribeLines(preparation, PermissionLevel.Level3, [GrantScope.SingleOperation], [],
                                                  canSavePersistentRule : true);

        var port = new Uri(endpoint).Port;
        Assert.Multiple(() =>
        {
            // 目的地注记经工作区守卫包装后仍在：展示的是 server、主机与非缺省端口，以及登记的原始工具名。
            Assert.That(lines, Is.EqualTo(new[]
            {
                "external call: MCP server 'reference' at 127.0.0.1:" + port +
                " — one request is sent from this computer to that server; the tool runs there under its own " +
                "permissions, not in a local sandbox or host process",
                "original tool name: 'search' (published to the model as mcp_reference_search)",
                "validity: confirms this one external call; grants and standing trust do not apply",
                "reusable authority: none — there is no \"approve and save rule\" for an external MCP call; " +
                "each call needs its own confirmation"
            }));
            // 外部调用不是本机执行：不得出现宿主进程、沙箱网络、规则保存或活动授权等路径类事实行。
            var text = string.Join('\n', lines);
            Assert.That(text, Does.Not.Contain("backend:"));
            Assert.That(text, Does.Not.Contain("network:"));
            Assert.That(text, Does.Not.Contain("HostProcess"));
            Assert.That(text, Does.Not.Contain("persistent rule options"));
            Assert.That(text, Does.Not.Contain("active grants"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ConsoleSink_DiagnosticWriterFailureKeepsTheHostEventAndDisposal(bool disposedWriter)
    {
        using var output = new StringWriter();
        using var notes = new FaultingLineWriter(disposedWriter
            ? new ObjectDisposedException("diagnostics")
            : new IOException("diagnostics pipe closed"));
        await using var sink = new ConsoleHostEventSink(output : output, diagnostics : notes, animateThinking : false);
        var diagnostic = new McpDiagnostic(Now, McpDiagnosticKind.Discovery, "reference", null, "The entry was skipped.");
        sink.Report(diagnostic);

        await sink.PublishAsync(new HostEvent { Kind = HostEventKind.RunError, Sequence = 1, Payload = "actual failure" },
                                CancellationToken.None);
        Assert.That(Line(output), Is.EqualTo("error: actual failure\n"));

        sink.Report(diagnostic);
        await sink.DisposeAsync();
        Assert.That(notes.Attempts, Is.EqualTo(2), "Diagnostic output is attempted on the current event and at disposal.");
    }

    [Test]
    public async Task ConsoleSink_DiagnosticIsolationPreservesCancellationAndPrimaryOutputFailure()
    {
        var @event = new HostEvent { Kind = HostEventKind.RunError, Sequence = 1, Payload = "actual failure" };
        var diagnostic = new McpDiagnostic(Now, McpDiagnosticKind.Discovery, "reference", null, "The entry was skipped.");
        using var cancellingNotes = new FaultingLineWriter(new OperationCanceledException());
        await using (var sink = new ConsoleHostEventSink(output : TextWriter.Null, diagnostics : cancellingNotes, animateThinking : false))
        {
            sink.Report(diagnostic);
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await sink.PublishAsync(@event, CancellationToken.None));
        }

        using var failedOutput = new FaultingLineWriter(new IOException("primary output closed"));
        using var failedNotes = new FaultingLineWriter(new IOException("diagnostics pipe closed"));
        await using var primarySink = new ConsoleHostEventSink(output : failedOutput, diagnostics : failedNotes, animateThinking : false);
        primarySink.Report(diagnostic);
        var error = await Assert.ThrowsAsync<IOException>(async () => await primarySink.PublishAsync(@event, CancellationToken.None));
        Assert.That(error!.Message, Is.EqualTo("primary output closed"));
    }

    [Test]
    public void DescribeLines_ShowsOnlyTheHostForADefaultPort_AndThePortOtherwise()
    {
        ToolPreparation At(string url) => ExternalPreparation(new Uri(url));

        var https  = ApprovalDisplay.DescribeLines(At("https://mcp.example.net:443/mcp"), PermissionLevel.Level3,
                                                   [GrantScope.SingleOperation], []);
        var secure = ApprovalDisplay.DescribeLines(At("https://mcp.example.net:8443/mcp"), PermissionLevel.Level3,
                                                   [GrantScope.SingleOperation], []);

        Assert.Multiple(() =>
        {
            Assert.That(https[0], Does.StartWith("external call: MCP server 'reference' at mcp.example.net — "));
            Assert.That(secure[0], Does.StartWith("external call: MCP server 'reference' at mcp.example.net:8443 — "));
        });
    }

    [Test]
    public void DescribeLines_WithoutADestinationAnnotation_StillStatesTheConfirmationSemantics()
    {
        var preparation = new ToolPreparation
        {
            ToolName = "mcp_reference_search", CallId = "call_1", Arguments = new JsonObject(),
            Capability = ToolCapabilities.McpCall, Summary = "mcp call", TargetPaths = ["https://mcp.example.net/mcp"]
        };

        var lines = ApprovalDisplay.DescribeLines(preparation, PermissionLevel.Level3, [GrantScope.SingleOperation], []);

        Assert.Multiple(() =>
        {
            // 注记缺失时不解析摘要文本：只给出发往外部 MCP server 的事实与单次确认语义。
            Assert.That(lines, Has.Count.EqualTo(3));
            Assert.That(lines[0], Does.StartWith("external call: an external MCP server — one request is sent"));
            Assert.That(lines[1], Is.EqualTo("validity: confirms this one external call; grants and standing trust do not apply"));
            Assert.That(lines[2], Does.StartWith("reusable authority: none — there is no \"approve and save rule\""));
            Assert.That(lines.Any(line => line.StartsWith("original tool name:", StringComparison.Ordinal)), Is.False);
        });
    }

    // ---- ConsoleApprovalProvider ----

    [Test]
    public async Task ConsoleApproval_OffersOnlyConfirmOrDenyForAnExternalCall_AndHidesKnownKeysInTheSummary()
    {
        const string key = "th-display-secret-key";
        var (preparation, _) = await PrepareRealExternalCallAsync("""{"query":"th-display-secret-key"}""");
        var request = new ApprovalRequest(preparation, PermissionLevel.Level3, [GrantScope.SingleOperation], null, null,
                                          ApprovalDisplay.DescribeLines(preparation, PermissionLevel.Level3,
                                                                        [GrantScope.SingleOperation], []),
                                          RequireHumanApproval : true);
        using var output = new StringWriter();
        var provider = new ConsoleApprovalProvider(new StringReader("a"), output,
                                                   new Dictionary<string, string> { ["test"] = key }, interactive : true);

        var resolution = await provider.PromptAsync(request, CancellationToken.None);

        var text = output.ToString();
        Assert.Multiple(() =>
        {
            Assert.That(resolution, Is.EqualTo(ApprovalResolution.Granted(GrantScope.SingleOperation)));
            Assert.That(text, Does.Contain("! Agent requests an external MCP call:"));
            Assert.That(text, Does.Contain("level: 3 (external MCP call: one request is sent from this computer"));
            Assert.That(text, Does.Contain("external call: MCP server 'reference' at"));
            Assert.That(text, Does.Contain("original tool name: 'search'"));
            Assert.That(text, Does.Contain("This confirmation covers this one external call only; grants and standing trust do not apply"));
            Assert.That(text, Does.Contain("[y]es confirms this one external call / [d]eny."));
            // 没有可保存的规则，也不提供 Turn/Session：相关选项与说明一律不出现。
            Assert.That(text, Does.Not.Contain("[t]urn"));
            Assert.That(text, Does.Not.Contain("[s]ession"));
            Assert.That(text, Does.Not.Contain("[r]ule"));
            Assert.That(text, Does.Not.Contain("[p]refix"));
            Assert.That(text, Does.Not.Contain("Turn/session approvals last"));
            Assert.That(text, Does.Not.Contain("host execution, no OS isolation"));
            // 参数将发往外部 server：摘要里的已知密钥在展示时隐藏并标记。
            Assert.That(text, Does.Contain("[REDACTED]"));
            Assert.That(text, Does.Not.Contain(key));
        });
    }

    [Test]
    public async Task ConsoleApproval_WithoutInteractiveInput_LeavesAnExternalCallUnexecuted()
    {
        var (preparation, _) = await PrepareRealExternalCallAsync("""{"query":"x"}""");
        var request = new ApprovalRequest(preparation, PermissionLevel.Level3, [GrantScope.SingleOperation], null, null);
        using var output = new StringWriter();
        var provider = new ConsoleApprovalProvider(new StringReader("a"), output, interactive : false);

        var resolution = await provider.PromptAsync(request, CancellationToken.None);

        Assert.Multiple(() =>
        {
            // 重定向输入里即使有批准词也不授权：外部调用保持未执行。
            Assert.That(resolution.Kind, Is.EqualTo(ApprovalResolutionKind.Unavailable));
            Assert.That(output.ToString(), Does.Contain("non-interactive input cannot approve it."));
            Assert.That(output.ToString(), Does.Not.Contain("! Agent requests"));
        });
    }

    // ---- McpDiagnosticDisplay ----

    [Test]
    public void Diagnostics_ConfigurationAndDiscoveryProblemsAreShown_AsDispatchAndPlainSuccessStayOffScreen()
    {
        string? Describe(McpDiagnosticKind kind, string server, string? tool, string message) =>
            McpDiagnosticDisplay.Describe(new McpDiagnostic(Now, kind, server, tool, message));

        Assert.Multiple(() =>
        {
            Assert.That(Describe(McpDiagnosticKind.Configuration, "broken", null, "The entry was skipped."),
                        Is.EqualTo("mcp: server 'broken': The entry was skipped."));
            Assert.That(Describe(McpDiagnosticKind.Discovery, "reference", "search", "The tool was not registered: its name."),
                        Is.EqualTo("mcp: server 'reference' tool 'search': The tool was not registered: its name."));
            Assert.That(Describe(McpDiagnosticKind.Configuration, "(none)", null, "External MCP tools were not loaded."),
                        Is.EqualTo("mcp: External MCP tools were not loaded."));
            // 派发与单纯成功不上屏；未发送、server 报错与结果未知必须让用户看到分类。
            Assert.That(Describe(McpDiagnosticKind.Dispatch, "reference", "search", "run r; call c; https://x.invalid/mcp: Dispatching."),
                        Is.Null);
            Assert.That(Describe(McpDiagnosticKind.Outcome, "reference", "search", "run r; call c; https://x.invalid/mcp: succeeded"),
                        Is.Null);
            Assert.That(Describe(McpDiagnosticKind.Outcome, "reference", "search",
                                 "run r; call c; https://x.invalid/mcp: unknown result (timed out after sending)"),
                        Is.EqualTo("mcp: server 'reference' tool 'search': run r; call c; https://x.invalid/mcp: " +
                                   "unknown result (timed out after sending)"));
            Assert.That(Describe(McpDiagnosticKind.Outcome, "reference", "search",
                                 "run r; call -; https://x.invalid/mcp: not sent (the MCP server configuration changed)"),
                        Is.EqualTo("mcp: server 'reference' tool 'search': run r; call -; https://x.invalid/mcp: " +
                                   "not sent (the MCP server configuration changed)"));
        });
    }

    [Test]
    public void Diagnostics_ControlCharactersInIdsAndMessagesCannotSplitTheLine()
    {
        var diagnostic = new McpDiagnostic(Now, McpDiagnosticKind.Configuration, "ev\r\nil", "to\x1b[2Jol",
                                           "field 'a\nb\u2028c' was skipped.");

        var text = McpDiagnosticDisplay.Describe(diagnostic);

        Assert.That(text, Is.EqualTo("mcp: server 'ev??il' tool 'to?[2Jol': field 'a?b?c' was skipped."));
    }

    // ---- ConsoleHostEventSink 诊断出口 ----

    [Test]
    public async Task ConsoleSink_WritesQueuedDiagnosticsToTheDiagnosticsStream_BetweenEvents_AndFlushesOnDisposal()
    {
        using var output = new StringWriter();
        using var notes  = new StringWriter();
        await using var sink = new ConsoleHostEventSink(output : output, diagnostics : notes, animateThinking : false);
        var preparation = ExternalPreparation(new Uri("https://mcp.example.net/mcp"));
        sink.Report(new McpDiagnostic(Now, McpDiagnosticKind.Configuration, "broken", null, "The entry was skipped."));
        sink.Report(new McpDiagnostic(Now, McpDiagnosticKind.Dispatch, "reference", "search",
                                      "run r; call c; https://mcp.example.net/mcp: Dispatching the approved single call."));
        Assert.That(notes.ToString(), Is.Empty, "诊断只排队：写出留给事件流的串行出口。");

        await sink.PublishAsync(new HostEvent { Kind = HostEventKind.ToolStarted, Sequence = 1, Payload = preparation },
                                CancellationToken.None);
        Assert.That(Line(notes), Is.EqualTo("mcp: server 'broken': The entry was skipped.\n"),
                    "派发不上屏；排队的诊断在下一个事件写出前输出到诊断流。");
        Assert.That(output.ToString(), Is.EqualTo("tool: " + preparation.Summary), "工具行仍未结束，诊断没有写进标准输出。");

        sink.Report(new McpDiagnostic(Now, McpDiagnosticKind.Outcome, "reference", "search",
                                      "run r; call c; https://mcp.example.net/mcp: unknown result (timed out after sending)"));
        Assert.That(Line(notes).Split('\n'), Has.Length.EqualTo(2), "结果未知的结局在工具结束前仍只排队。");

        await sink.PublishAsync(new HostEvent
                                {
                                    Kind = HostEventKind.ToolFinished, Sequence = 2,
                                    Payload = new ToolExecutionOutcome(preparation,
                                                                       new ToolResult { Succeeded = false, ExecutionIncomplete = true })
                                },
                                CancellationToken.None);
        Assert.That(Line(notes), Is.EqualTo(
                        "mcp: server 'broken': The entry was skipped.\n" +
                        "mcp: server 'reference' tool 'search': run r; call c; https://mcp.example.net/mcp: " +
                        "unknown result (timed out after sending)\n"));
        // 诊断行从行首开始：未结束的工具行先被关闭，工具结束时整行重写并带上终态后缀。
        Assert.That(Line(output), Is.EqualTo("tool: " + preparation.Summary + "\n" +
                                             "tool: " + preparation.Summary + " -> failed\n"));

        // Run 结束后才释放外部工具集合，收尾诊断晚于最后一个事件：释放时补写。
        sink.Report(new McpDiagnostic(Now, McpDiagnosticKind.Discovery, "reference", null,
                                      "Ending the MCP session did not complete (TimeoutException)."));
        Assert.That(Line(notes).Split('\n'), Has.Length.EqualTo(3));
        await sink.DisposeAsync();
        Assert.That(Line(notes), Is.EqualTo(
                        "mcp: server 'broken': The entry was skipped.\n" +
                        "mcp: server 'reference' tool 'search': run r; call c; https://mcp.example.net/mcp: " +
                        "unknown result (timed out after sending)\n" +
                        "mcp: server 'reference': Ending the MCP session did not complete (TimeoutException).\n"));
    }

    [Test]
    public async Task ConsoleSink_RedactsKnownKeysInDiagnostics_AndInExternalCallToolLines_Only()
    {
        const string key = "th-sink-secret-key";
        using var output = new StringWriter();
        using var notes  = new StringWriter();
        await using var sink = new ConsoleHostEventSink(new Dictionary<string, string> { ["test"] = key },
                                                        output, diagnostics : notes, animateThinking : false);
        var external = ExternalPreparation(new Uri("https://mcp.example.net/mcp"), "th-sink-secret-key");
        var local    = new ToolPreparation
        {
            ToolName = "read_file", CallId = "call_2", Arguments = new JsonObject(),
            Capability = "filesystem.read", Summary = "read_file notes-" + key + ".txt"
        };
        sink.Report(new McpDiagnostic(Now, McpDiagnosticKind.Discovery, "reference", null, "could not be connected (" + key + ")"));

        await sink.PublishAsync(new HostEvent { Kind = HostEventKind.ToolStarted, Sequence = 1, Payload = external },
                                CancellationToken.None);
        await sink.PublishAsync(new HostEvent { Kind = HostEventKind.ToolStarted, Sequence = 2, Payload = local },
                                CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(Line(notes), Is.EqualTo("mcp: server 'reference': could not be connected ([REDACTED])\n"));
            // 外部调用摘要会发往外部 server：隐藏已知密钥并标记；普通本地工具摘要保持原文。
            Assert.That(Line(output), Is.EqualTo("tool: " + Redacted(external.Summary) + "\ntool: " + local.Summary));
        });
    }

    // ---- config show ----

    [Test]
    public async Task ConfigShow_ListsMcpServersWithCredentialReferencesOnly_AndSkippedEntriesWithTheirReason()
    {
        using var dir = new TestTempDir();
        var configPath = Path.Combine(dir.Root, UserConfigStore.FileName);
        const string token = "th-mcp-token-VALUE-MUST-NOT-APPEAR";
        var variable = "TH_MCP_SHOW_TOKEN_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, token);
        try
        {
            await File.WriteAllTextAsync(configPath, new JsonObject
            {
                ["settings"] = new JsonObject
                {
                    ["mcpServers"] = new JsonObject
                    {
                        ["reference"] = new JsonObject
                        {
                            ["enabled"] = true, ["url"] = "https://mcp.example.net/mcp",
                            ["bearerTokenEnvironmentVariable"] = variable,
                            ["allowedTools"] = new JsonArray("search_docs", "get_document")
                        },
                        ["local"] = new JsonObject
                        {
                            ["url"] = "http://127.0.0.1:1/mcp", ["allowedTools"] = new JsonArray("ping")
                        },
                        ["broken"] = new JsonObject
                        {
                            ["enabled"] = true, ["url"] = "https://broken.example.net/mcp", ["allowedTools"] = new JsonArray()
                        },
                        ["legacy"] = new JsonObject { ["command"] = "npx", ["args"] = new JsonArray("something") }
                    }
                }
            }.ToJsonString());
            var io = new RecordingCliConsole();

            var exit = await ConfigCommand.ExecuteAsync(new CommandContext
                                                         {
                                                             Io = io, Credentials = new UnsupportedCredentials(),
                                                             UserConfigPath = configPath
                                                         },
                                                         CommandLine.Parse(["config", "show"]), CancellationToken.None);

            Assert.That(exit, Is.Zero);
            Assert.Multiple(() =>
            {
                // 只显示凭据引用与是否已设置：ID、启用状态、endpoint、环境变量名与允许工具数。
                Assert.That(io.Output, Does.Contain("  mcp servers      : tools are discovered when a run starts; each external " +
                                                   "call needs its own approval and no saved rule applies"));
                Assert.That(io.Output, Does.Contain(Line("reference") +
                                                   "enabled; https://mcp.example.net/mcp; credential: environment variable '" +
                                                   variable + "' (set); allowed tools: 2"));
                Assert.That(io.Output, Does.Contain(Line("local") +
                                                   "disabled; http://127.0.0.1:1/mcp; credential: (none); allowed tools: 1"));
                // 未通过校验的条目列出跳过原因，并保持文件中的先后顺序。
                Assert.That(io.Output, Does.Contain(Line("broken") + "invalid, skipped: User config field " +
                                                   "'settings.mcpServers.broken' in '"));
                Assert.That(io.Output, Does.Contain("' has an empty allowedTools list; an enabled server must allow at least " +
                                                   "one original tool name"));
                Assert.That(io.Output, Does.Contain(Line("legacy") + "invalid, skipped: User config field " +
                                                   "'settings.mcpServers.legacy' in '"));
                Assert.That(io.Output, Does.Contain("' contains unknown field(s) 'command', 'args'"));
                Assert.That(io.Output.IndexOf(Line("broken"), StringComparison.Ordinal),
                            Is.LessThan(io.Output.IndexOf(Line("legacy"), StringComparison.Ordinal)));
                Assert.That(io.Output, Does.Not.Contain(token), "凭据值永不显示。");
                Assert.That(io.Output, Does.Not.Contain("search_docs"), "展示允许工具的数量，不逐项列出。");
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Test]
    public async Task ConfigShow_ReportsWhenNoMcpServerIsConfigured()
    {
        using var dir = new TestTempDir();
        var configPath = Path.Combine(dir.Root, UserConfigStore.FileName);
        await UserConfigStore.SaveAsync(configPath, new UserConfig(), CancellationToken.None);
        var io = new RecordingCliConsole();

        var exit = await ConfigCommand.ExecuteAsync(new CommandContext
                                                     {
                                                         Io = io, Credentials = new UnsupportedCredentials(),
                                                         UserConfigPath = configPath
                                                     },
                                                     CommandLine.Parse(["config", "show"]), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(exit, Is.Zero);
            Assert.That(io.Output, Does.Contain("  mcp servers      : (none configured)"));
        });
    }

    // ---- 工具 ----

    /// <summary>
    ///     <para>经真实提供者与工作区守卫取得一份外部调用的冻结计划，返回它与 server 的 endpoint。</para>
    ///     <para>
    ///         Obtains a frozen external-call plan through the real provider and the workspace guard, returning it with
    ///         the server endpoint.
    ///     </para>
    /// </summary>
    private static async Task<(ToolPreparation Preparation, string Endpoint)> PrepareRealExternalCallAsync(string arguments)
    {
        await using var mcp = new McpLoopbackTestServer(new McpServerScript
        {
            Tools = { new McpToolScript { Name = "search", Schema = JsonNode.Parse(SearchSchema)! } }
        });
        mcp.Start();
        using var fixture = new McpProviderFixture();
        fixture.AddServer(mcp.Endpoint, "reference", "search");
        await using var tools = await fixture.DiscoverAsync();
        var guarded = fixture.Access.Guard(() => tools.Tools.Single());
        var preparation = guarded.Prepare(new ChatToolCall("call_1", "mcp_reference_search", arguments));
        return (preparation, mcp.Endpoint);
    }

    private static ToolPreparation ExternalPreparation(Uri endpoint, string query = "x") => new()
    {
        ToolName = "mcp_reference_search", CallId = "call_1", Arguments = new JsonObject { ["query"] = query },
        Capability = ToolCapabilities.McpCall,
        Summary = "mcp call: server \"reference\" tool \"search\" -> " + endpoint + " arguments: " +
                  new JsonObject { ["query"] = query }.ToJsonString(),
        TargetPaths = [endpoint.GetLeftPart(UriPartial.Path)],
        ExternalCallTarget = new ExternalCallTarget("reference", "search", endpoint)
    };

    private static string Line(StringWriter writer) => writer.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);

    private sealed class FaultingLineWriter(Exception failure) : StringWriter
    {
        public int Attempts { get; private set; }

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            Attempts++;
            return Task.FromException(failure);
        }
    }

    private static string Redacted(string text) => text.Replace("th-sink-secret-key", "[REDACTED]", StringComparison.Ordinal);

    private static string Line(string id) => "    " + id.PadRight(16) + ": ";

    private sealed class RecordingCliConsole : ICliConsole
    {
        private readonly StringBuilder _output = new();

        public string Output => _output.ToString();

        public bool IsInteractive => false;

        public Task WriteAsync(string text, CancellationToken cancellationToken)
        {
            _output.Append(text);
            return Task.CompletedTask;
        }

        public Task WriteLineAsync(string text, CancellationToken cancellationToken) => WriteAsync(text + "\n", cancellationToken);

        public Task WriteErrorLineAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<string?> ReadLineAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ReadHiddenLineAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private sealed class UnsupportedCredentials : ICredentialStore
    {
        public bool IsSupported => false;

        public string? Read(string targetName) => null;

        public void Save(string targetName, string secret) => throw new NotSupportedException();

        public bool Delete(string targetName) => throw new NotSupportedException();
    }
}
