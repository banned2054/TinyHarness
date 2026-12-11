using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.McpClient;

namespace TinyHarness.Tests;

/// <summary>
///     <para>为应用入口验收提供独立用户配置和可记录的本机模型及 MCP 服务。</para>
///     <para>Provides isolated user configuration and recording loopback model and MCP servers for host-entry tests.</para>
/// </summary>
internal sealed class McpHostEntryFixture : IDisposable
{
    internal const string ServerId = "reference";
    internal const string InitialTool = "old-tool";
    internal const string CurrentTool = "current-tool";
    internal const string CredentialVariable = "TINYHARNESS_MCP_ENTRY_TEST_KEY";
    internal const string FakeKey = "test-mcp-entry-key";
    private const string Schema = """
        {"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}
        """;

    private readonly TestTempDir _directory = new();

    internal McpHostEntryFixture()
    {
        Workspace = _directory.CreateDirectory("w");
        UserConfigDirectory = _directory.CreateDirectory("u");
        SessionStore = _directory.CreateDirectory("s");
    }

    internal string Workspace { get; }
    internal string UserConfigDirectory { get; }
    internal string UserConfigPath => Path.Combine(UserConfigDirectory, UserConfigStore.FileName);
    internal string SessionStore { get; }

    internal Task SaveConfigAsync(MockSseServer model, McpLoopbackTestServer mcp, string toolName,
                                  CancellationToken cancellationToken, string? credentialTarget = null) =>
        UserConfigStore.SaveAsync(UserConfigPath, new UserConfig
        {
            DefaultProfile = "loopback",
            Profiles =
            [
                new UserProfile
                {
                    Name = "loopback", Endpoint = model.BaseUrl, DefaultModel = "mock-model",
                    ApiKeyEnvironmentVariable = CredentialVariable,
                    ApiKeyCredentialTarget = credentialTarget ?? string.Empty,
                    Models = [new UserProfileModel { Id = "mock-model", ContextWindowTokens = 64_000 }]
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
                        [ServerId] = new() { Id = ServerId, Enabled = true, Url = mcp.Endpoint, AllowedTools = [toolName] }
                    }
                }
            }
        }, cancellationToken);

    internal static McpLoopbackTestServer CreateMcpServer(string name, McpToolBehavior behavior = McpToolBehavior.Echo) =>
        new(new McpServerScript
        {
            Tools = { new McpToolScript { Name = name, Schema = JsonNode.Parse(Schema)!, Behavior = behavior } }
        });

    internal static string ModelToolName(string originalName) => McpToolName.Create(ServerId, originalName);

    internal static void ScriptTurn(MockSseServer model, string originalName, string requestId, string answer,
                                    string argumentsJson = "{\"query\":\"offline query\"}")
    {
        var call = new JsonObject
        {
            ["index"] = 0, ["id"] = requestId, ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = ModelToolName(originalName), ["arguments"] = argumentsJson
            }
        };
        model.EnqueueRaw(Chunk(new JsonObject { ["role"] = "assistant", ["tool_calls"] = new JsonArray(call) }) +
                         Chunk(new JsonObject(), "tool_calls") + "data: [DONE]\n\n");
        model.EnqueueRaw(Chunk(new JsonObject { ["role"] = "assistant", ["content"] = answer }) +
                         Chunk(new JsonObject(), "stop") + "data: [DONE]\n\n");
    }

    private static string Chunk(JsonObject delta, string? finishReason = null)
    {
        var chunk = new JsonObject
        {
            ["id"] = "chatcmpl-mcp-entry", ["object"] = "chat.completion.chunk", ["created"] = 1,
            ["model"] = "mock-model",
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finishReason })
        };
        return $"data: {chunk.ToJsonString()}\n\n";
    }

    internal static JsonObject GetModelToolSchema(MockSseServer.ReceivedRequest request, string originalName) =>
        JsonNode.Parse(request.Body)!["tools"]!.AsArray()
                .Select(tool => tool!["function"]!.AsObject())
                .Single(tool => tool["name"]!.GetValue<string>() == ModelToolName(originalName))["parameters"]!.AsObject();

    public void Dispose()
    {
        _directory.Dispose();
        if (Directory.Exists(_directory.Root)) throw new IOException($"MCP entry test data remains at '{_directory.Root}'.");
    }
}
