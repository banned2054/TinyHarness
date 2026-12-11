using System.Runtime.CompilerServices;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;

namespace TinyHarness.Tests;

/// <summary>
///     <para>为两端宿主测试持有独立配置、会话目录和本机 stdio 探针的观察文件。</para>
///     <para>Owns isolated configuration, sessions, and observation files for both hosts' local stdio probe.</para>
/// </summary>
internal sealed class McpStdioHostFixture : IDisposable
{
    internal const string CredentialVariable = "TINYHARNESS_TEST_STDIO_HOST_MODEL";
    internal const string FakeKey = "fixture-stdio-host-model-key";
    internal const string Endpoint = "https://mcp-stdio-fixture.invalid/v1";
    internal const string ToolName = "mcp_local_echo";
    private readonly TestTempDir _directory = new();

    internal string Workspace { get; }
    internal string ConfigDirectory { get; }
    internal string ConfigPath => Path.Combine(ConfigDirectory, UserConfigStore.FileName);
    internal string SessionStore { get; }
    internal string ProcessDirectory { get; }
    internal string StartupMarker => Path.Combine(ProcessDirectory, "approved.txt");
    internal string ProbePath => Path.Combine(AppContext.BaseDirectory, "TinyHarness.RuntimeTempSlotTestHost.exe");

    internal McpStdioHostFixture()
    {
        Workspace = _directory.CreateDirectory("w");
        ConfigDirectory = _directory.CreateDirectory("u");
        SessionStore = _directory.CreateDirectory("s");
        ProcessDirectory = _directory.CreateDirectory("w/p");
    }

    internal Task SaveAsync(CancellationToken cancellationToken) => UserConfigStore.SaveAsync(ConfigPath, new UserConfig
    {
        DefaultProfile = "stdio-fixture",
        Profiles =
        [
            new UserProfile
            {
                Name = "stdio-fixture", Endpoint = Endpoint, DefaultModel = "offline-model",
                ApiKeyEnvironmentVariable = CredentialVariable, ApiKeyCredentialTarget = "fixture",
                Models = [new UserProfileModel { Id = "offline-model", ContextWindowTokens = 64_000 }]
            }
        ],
        Settings = new UserConfigSettings
        {
            SessionStoreDirectory = SessionStore,
            WindowsSandbox = new WindowsSandboxSettings { Enabled = false },
            McpServers = new McpServersSettings
            {
                Servers = new Dictionary<string, McpServerSettings>(StringComparer.Ordinal)
                {
                    ["local"] = new()
                    {
                        Id = "local", Enabled = true, Transport = McpTransportKind.Stdio, AllowedTools = ["echo"],
                        Stdio = new McpStdioSettings
                        {
                            Command = ProbePath, Arguments = ["mcp-stdio-fixture", "protocol", ProcessDirectory, "host fixture"],
                            WorkingDirectory = ProcessDirectory, EnvironmentAllowlist = [], Backend = ProcessExecutionBackendKind.Host
                        }
                    }
                }
            }
        }
    }, cancellationToken);

    public void Dispose()
    {
        _directory.Dispose();
        if (Directory.Exists(_directory.Root)) throw new IOException($"MCP stdio test data remains at '{_directory.Root}'.");
    }

    internal sealed class Model : IChatCompletionClient
    {
        internal List<ChatCompletionRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
                                                                     [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (Requests.Count == 1 && request.Tools?.Any(tool => tool.Name == ToolName) == true)
            {
                yield return new ChatStreamEvent
                {
                    Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "call_fixture",
                    ToolCallFunctionName = ToolName, ToolCallArgumentsDelta = "{}"
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "offline stdio host finished" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }
}
