using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>内存中的 MCP 设置来源：测试直接替换快照，并记录被读取的次数。</para>
///     <para>An in-memory MCP settings source: tests swap the snapshot directly and reads are counted.</para>
/// </summary>
internal sealed class InMemoryMcpSettingsSource : IMcpSettingsSource
{
    private McpSettingsSnapshot _snapshot = McpSettingsSnapshot.Empty;

    public int Reads { get; private set; }

    public McpSettingsSnapshot Current => _snapshot;

    public Task<McpSettingsSnapshot> GetAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads++;
        return Task.FromResult(_snapshot);
    }

    public void Set(params McpServerSettings[] servers) =>
        Set(new McpSettingsSnapshot
        {
            Settings = new McpServersSettings
            {
                Servers = servers.ToDictionary(server => server.Id, StringComparer.Ordinal)
            }
        });

    public void Set(McpSettingsSnapshot snapshot) => _snapshot = snapshot;

    public void FailWith(string loadError) =>
        _snapshot = new McpSettingsSnapshot { LoadError = loadError, Settings = new McpServersSettings() };
}

/// <summary>
///     <para>记录全部诊断的出口，供断言可见提示与脱敏。</para>
///     <para>A sink that records every diagnostic, for asserting visible notices and redaction.</para>
/// </summary>
internal sealed class RecordingMcpDiagnosticSink : IMcpDiagnosticSink
{
    public List<McpDiagnostic> Diagnostics { get; } = [];

    public string Text => string.Join("\n", Diagnostics.Select(diagnostic => diagnostic.Message));

    public void Report(McpDiagnostic diagnostic) => Diagnostics.Add(diagnostic);
}

/// <summary>
///     <para>
///         一个提供者测试宿主：临时工作区、工作区访问状态、与该状态联动的权限引擎、内存设置来源、
///         伪造的环境变量表和记录型诊断出口。
///     </para>
///     <para>
///         A provider test fixture: a temporary workspace, its access state, a permission engine bound to that state,
///         an in-memory settings source, a fake environment table and a recording diagnostic sink.
///     </para>
/// </summary>
internal sealed class McpProviderFixture : IDisposable
{
    public McpProviderFixture(bool readOnly = false)
    {
        Access = new WorkspaceAccessState(WorkspaceDirectoryIdentity.Capture(Workspace.Root));
        Access.SetReadOnly(readOnly);
        Engine = new PermissionEngine(Workspace.Root,
                                      resourcePolicy  : new TestResourcePolicy(Workspace.Root),
                                      workspaceReadOnly: () => Access.IsReadOnly);
    }

    public TestTempDir Workspace { get; } = new();

    public WorkspaceAccessState Access { get; }

    public PermissionEngine Engine { get; }

    public InMemoryMcpSettingsSource Source { get; } = new();

    public RecordingMcpDiagnosticSink Sink { get; } = new();

    public Dictionary<string, string?> Environment { get; } = new(StringComparer.Ordinal);

    public McpClientLimits Limits { get; set; } = new();

    public McpToolProvider CreateProvider() =>
        new(Engine, Access, Source, Limits,
            name => Environment.TryGetValue(name, out var value) ? value : null,
            Sink);

    public McpServerSettings AddServer(string url, string id = "reference", params string[] allowedTools) =>
        AddServer(new McpServerSettings
        {
            Id = id, Enabled = true, Url = url, AllowedTools = allowedTools
        });

    public McpServerSettings AddServer(McpServerSettings server)
    {
        var all = Source.Current.Settings.Servers.Values
                      .ToDictionary(entry => entry.Id, entry => entry, StringComparer.Ordinal);
        all[server.Id] = server;
        Source.Set(new McpSettingsSnapshot { Settings = new McpServersSettings { Servers = all } });
        return server;
    }

    public Task<ISessionMcpToolSet> DiscoverAsync(
        string runId = "run-1", TimeSpan? toolTimeout = null, IReadOnlyList<string>? reserved = null,
        CancellationToken cancellationToken = default) =>
        CreateProvider().CreateAsync(new SessionMcpToolRequest
        {
            SessionId         = "session-1",
            RunId             = runId,
            WorkspaceRoot     = Workspace.Root,
            ReservedToolNames = reserved ?? [],
            ToolTimeout       = toolTimeout ?? TimeSpan.FromSeconds(30)
        }, cancellationToken);

    public void Dispose() => Workspace.Dispose();
}

/// <summary>
///     <para>记录审批请求并按脚本给出结论的测试审批器；缺省按单次操作批准。</para>
///     <para>
///         A test approver that records requests and resolves them by script, approving a single operation by default.
///     </para>
/// </summary>
internal sealed class McpApprover(Func<ApprovalRequest, ApprovalResolution>? resolve = null) : IApprovalProvider
{
    public List<ApprovalRequest> Requests { get; } = [];

    public Func<ApprovalRequest, CancellationToken, Task>? OnPrompt { get; set; }

    public async Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (OnPrompt is { } onPrompt) await onPrompt(request, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        // 让出一次控制权，避免实现依赖审批同步完成。
        await Task.Yield();
        return resolve?.Invoke(request) ?? ApprovalResolution.Granted(GrantScope.SingleOperation);
    }
}

/// <summary>
///     <para>记录准备、授权结论与工具结果的运行记录器，供断言结局分层。</para>
///     <para>
///         A run recorder that captures preparations, permission decisions and tool results, for asserting outcome
///         layers.
///     </para>
/// </summary>
internal sealed class McpCapturingRecorder : IRunRecorder
{
    public List<ToolPreparation> Preparations { get; } = [];

    public List<(PermissionDecision Decision, string Outcome)> Decisions { get; } = [];

    public List<ToolResult> Results { get; } = [];

    public Task StartAsync(string systemPrompt, string userInput, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task RecordPreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        Preparations.Add(preparation);
        return Task.CompletedTask;
    }

    public Task RecordPermissionAsync(ToolPreparation preparation, PermissionDecision decision, string outcome,
                                      CancellationToken cancellationToken)
    {
        Decisions.Add((decision, outcome));
        return Task.CompletedTask;
    }

    public Task RecordResultAsync(ToolPreparation preparation, ToolResult result, CancellationToken cancellationToken)
    {
        Results.Add(result);
        return Task.CompletedTask;
    }

    public Task RecordCompactionAsync(ContextChange change, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RecordModelUsageAsync(int? inputTokens, int? outputTokens, string? finishReason,
                                      CancellationToken cancellationToken) => Task.CompletedTask;

    public Task CompleteAsync(AgentResult result, IReadOnlyList<ChatMessage> messages,
                              CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
///     <para>
///         通过真实 AgentLoop 驱动一次外部工具调用：脚本模型先发起一次工具调用再给出最终文本。
///         返回运行结果、记录器与循环历史。
///     </para>
///     <para>
///         Drives one external tool call through the real AgentLoop: the scripted model issues one tool call and then
///         a final text. Returns the run result, the recorder and the loop history.
///     </para>
/// </summary>
internal static class McpDispatch
{
    internal static AgentOptions Options(int timeoutSeconds = 30) => new()
    {
        Model                     = "test-model",
        MaxAgentSteps             = 5,
        DefaultToolTimeoutSeconds = timeoutSeconds
    };

    internal static async Task<(AgentResult Run, McpCapturingRecorder Recorder, IReadOnlyList<ChatMessage> History)>
        CallAsync(ITool tool, PermissionEngine? engine, McpApprover approver, string argumentsJson = "{}",
                  CancellationToken cancellationToken = default, int timeoutSeconds = 30)
    {
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall(tool.Definition.Name, argumentsJson, "call_1"));
        client.Enqueue(FakeChatClient.Text("done"));

        var recorder = new McpCapturingRecorder();
        var loop = new AgentLoop(client, new ToolRegistry([tool]), Options(timeoutSeconds), engine, approver, recorder);
        var run = await loop.RunAsync("sys", "use the external tool", cancellationToken).ConfigureAwait(false);
        return (run, recorder, loop.History);
    }

    /// <summary>
    ///     <para>返回模型实际收到的工具结果消息。</para>
    ///     <para>The tool result message the model actually received.</para>
    /// </summary>
    internal static string ToolMessage(IReadOnlyList<ChatMessage> history) =>
        history.FirstOrDefault(message => message.Role == ChatRole.Tool)?.Content
        ?? throw new InvalidOperationException("No tool message reached the model.");
}
