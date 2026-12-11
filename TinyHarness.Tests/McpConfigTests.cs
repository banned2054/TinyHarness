using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.McpClient;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         MCP 配置契约测试：settings.mcpServers 的绑定、严格校验、保存往返（含保留未修正条目）、
///         模型可见名称生成，以及出站 HTTP 策略层。
///     </para>
///     <para>
///         MCP configuration-contract tests: binding and strict validation of settings.mcpServers, save round trips
///         (including rejected entries kept verbatim), model-facing name generation, and the outbound HTTP policy layer.
///     </para>
/// </summary>
public class McpConfigTests
{
    private const string Secret = "pasted-secret-value";

    private const string Profile =
        """{"name":"work","endpoint":"https://api.example.invalid/v1","defaultModel":"model-a","models":[{"id":"model-a","contextWindowTokens":1000}]}""";

    private static string Entry(string entry) =>
        """{"defaultProfile":"work","profiles":[""" + Profile +
        """],"settings":{"mcpServers":{"entry":""" + entry.Replace("{SECRET}", Secret) + "}}}";

    private static async Task<(string Path, TestTempDir Dir)> WriteConfigAsync(string json)
    {
        var dir = new TestTempDir();
        return (dir.WriteFile("user-config.json", json), dir);
    }

    private static McpServerSettings Server(
        string id = "reference", bool enabled = true, string url = "https://mcp.example.invalid/mcp",
        string? variable = null, string[]? allowed = null) => new()
    {
        Id = id, Enabled = enabled, Url = url, BearerTokenEnvironmentVariable = variable,
        AllowedTools = allowed ?? []
    };

    /// <summary>
    ///     <para>把绑定结果写成可比较的规范文本；记录的集合属性按引用比较，不能直接用相等断言。</para>
    ///     <para>
    ///         Renders bound settings as comparable canonical text; the record's collection properties compare by
    ///         reference, so equality assertions cannot be used directly.
    ///     </para>
    /// </summary>
    private static string Canonical(McpServersSettings settings) =>
        string.Join("|", settings.Servers.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                                    .Select(pair => $"{pair.Key}={pair.Value.Enabled},{pair.Value.Transport},{pair.Value.Url}," +
                                                    $"{pair.Value.BearerTokenEnvironmentVariable},{string.Join(",", pair.Value.AllowedTools)}"));

    [Test]
    public async Task ConfigRoundTrip_PreservesMcpServers_WhenProviderProxyAndPermissionSettingsAreSaved()
    {
        var (path, dir) = await WriteConfigAsync(
            """
            {"defaultProfile":"work","profiles":[PROFILE],"settings":{
              "permissions":{"defaultApprovalMode":"HumanApproval"},
              "mcpServers":{
                "reference":{"enabled":true,"url":"https://mcp.example.invalid/mcp",
                             "bearerTokenEnvironmentVariable":"TINYHARNESS_MCP_TOKEN","allowedTools":["search_docs","fetch"]},
                "archive":{"url":"https://archive.example.invalid/mcp"}
              }}}
            """.Replace("PROFILE", Profile, StringComparison.Ordinal));
        using (dir)
        {
            var loaded  = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var servers = TestAssert.NotNull(loaded.Settings?.McpServers);
            var expected = new McpServersSettings
            {
                Servers = new Dictionary<string, McpServerSettings>(StringComparer.Ordinal)
                {
                    ["reference"] = Server(variable : "TINYHARNESS_MCP_TOKEN", allowed : ["search_docs", "fetch"]),
                    ["archive"]   = Server(id : "archive", enabled : false, url : "https://archive.example.invalid/mcp")
                }
            };

            Assert.Multiple(() =>
            {
                Assert.That(servers.Diagnostics, Is.Empty);
                Assert.That(servers.RejectedEntries, Is.Empty);
                Assert.That(Canonical(servers), Is.EqualTo(Canonical(expected)));
            });

            // 保存供应商、代理与权限设置的修改；mcpServers 未被这次编辑触及。
            var saved = loaded with
            {
                DefaultProfile = "home",
                Profiles =
                [
                    new UserProfile
                    {
                        Name = "home", Endpoint = "https://home.example.invalid/v1", DefaultModel = "model-b",
                        Models = [new UserProfileModel { Id = "model-b", ContextWindowTokens = 2000 }]
                    }
                ],
                Settings = loaded.Settings! with
                {
                    Permissions = new PermissionSettings { DefaultApprovalMode = SessionApprovalMode.AIAutoReview },
                    Network = new NetworkSettings
                    {
                        DefaultRoute = new NetworkRoute { Mode = NetworkMode.System },
                        Proxies =
                        [
                            new ProxyDefinition
                            {
                                Id = "office", Name = "Office", Protocol = ProxyProtocol.Http,
                                Host = "proxy.example.invalid", Port = 8080
                            }
                        ]
                    }
                }
            };

            await UserConfigStore.SaveAsync(path, saved, CancellationToken.None);
            var json     = await File.ReadAllTextAsync(path);
            var reloaded = await UserConfigStore.LoadAsync(path, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(Canonical(TestAssert.NotNull(reloaded.Settings?.McpServers)), Is.EqualTo(Canonical(servers)));
                Assert.That(reloaded.DefaultProfile, Is.EqualTo("home"));
                Assert.That(reloaded.Settings?.Network?.Proxies[0].Id, Is.EqualTo("office"));
                Assert.That(reloaded.Settings?.Permissions?.DefaultApprovalMode,
                            Is.EqualTo(SessionApprovalMode.AIAutoReview));
                Assert.That(json, Does.Contain("\"bearerTokenEnvironmentVariable\": \"TINYHARNESS_MCP_TOKEN\""));
            });
        }
    }

    [Test]
    public async Task ConfigRoundTrip_WritesRejectedEntriesBackVerbatim_AndDiagnosticsNeverEchoValues()
    {
        var (path, dir) = await WriteConfigAsync(
            """
            {"defaultProfile":"work","profiles":[PROFILE],"settings":{"mcpServers":{
              "reference":{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":["search_docs"]},
              "legacy":{"url":"https://legacy.example.invalid/mcp","bearerToken":"SECRET"},
              "broken":{"transport":"sse","url":"https://broken.example.invalid/mcp"},
              "absent":null
            }}}
            """.Replace("PROFILE", Profile, StringComparison.Ordinal).Replace("SECRET", Secret, StringComparison.Ordinal));
        using (dir)
        {
            var loaded  = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var servers = TestAssert.NotNull(loaded.Settings?.McpServers);

            Assert.Multiple(() =>
            {
                Assert.That(servers.Servers.Keys, Is.EqualTo(["reference"]));
                Assert.That(servers.Diagnostics.Select(diagnostic => diagnostic.ServerId),
                            Is.EquivalentTo(["legacy", "broken", "absent"]));
                Assert.That(servers.Diagnostics.Single(d => d.ServerId == "legacy").Message,
                            Does.Contain("'bearerToken'"));
                Assert.That(servers.Diagnostics.Single(d => d.ServerId == "broken").Message,
                            Does.Contain("unsupported value; expected 'streamableHttp'"));
                Assert.That(servers.Diagnostics.Single(d => d.ServerId == "absent").Message, Does.Contain("must be an object"));
                Assert.That(string.Join("\n", servers.Diagnostics.Select(d => d.Message)), Does.Not.Contain(Secret));
            });

            var saved = loaded with { DefaultProfile = "work" };
            await UserConfigStore.SaveAsync(path, saved, CancellationToken.None);
            var raw = JsonNode.Parse(await File.ReadAllTextAsync(path))!["settings"]!["mcpServers"]!.AsObject();

            Assert.Multiple(() =>
            {
                // 未修正的条目原样写回，用户稍后还能对照诊断修改；有效条目按规范形式写出。
                Assert.That(raw["legacy"]!["bearerToken"]!.GetValue<string>(), Is.EqualTo(Secret));
                Assert.That(raw["broken"]!["transport"]!.GetValue<string>(), Is.EqualTo("sse"));
                // JSON null 在 JsonNode 中以空引用表示，这里断言键被保留。
                Assert.That(raw.ContainsKey("absent") && raw["absent"] is null, Is.True);
                Assert.That(raw["reference"]!["enabled"]!.GetValue<bool>(), Is.True);
                Assert.That(raw["reference"]!["transport"]!.GetValue<string>(), Is.EqualTo("streamableHttp"));
            });
        }
    }

    [TestCase("""{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":["a"],"bearerToken":"x"}""",
               "contains unknown field(s) 'bearerToken'")]
    [TestCase("""{"enabled":true,"transport":"sse","url":"https://mcp.example.invalid/mcp","allowedTools":["a"]}""",
               "unsupported value; expected 'streamableHttp'")]
    [TestCase("""{"enabled":true,"url":"http://mcp.example.invalid/mcp","allowedTools":["a"]}""",
               "must use https; plain http is accepted only for a loopback host")]
    [TestCase("""{"enabled":true,"url":"http://127.0.0.1/mcp","bearerTokenEnvironmentVariable":"{SECRET}","allowedTools":["a"]}""",
               "must use https when bearerTokenEnvironmentVariable is configured")]
    [TestCase("""{"enabled":true,"url":"http://[::1]/mcp","bearerTokenEnvironmentVariable":"{SECRET}","allowedTools":["a"]}""",
               "must use https when bearerTokenEnvironmentVariable is configured")]
    [TestCase("""{"url":"http://localhost/mcp","bearerTokenEnvironmentVariable":"{SECRET}"}""",
               "must use https when bearerTokenEnvironmentVariable is configured")]
    [TestCase("""{"enabled":true,"url":"https://user:{SECRET}@mcp.example.invalid/mcp","allowedTools":["a"]}""",
               "must not embed credentials")]
    [TestCase("""{"enabled":true,"url":"https://mcp.example.invalid/mcp?token={SECRET}","allowedTools":["a"]}""",
               "must not contain a query string or a fragment")]
    [TestCase("""{"enabled":true,"url":"https://mcp.example.invalid/mcp#token={SECRET}","allowedTools":["a"]}""",
               "must not contain a query string or a fragment")]
    [TestCase("""{"enabled":true,"url":"mcp.example.invalid/mcp","allowedTools":["a"]}""", "must be an absolute URL")]
    [TestCase("""{"enabled":true,"allowedTools":["a"]}""", "must be a non-empty absolute URL")]
    [TestCase("""{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":[]}""",
               "has an empty allowedTools list")]
    [TestCase("""{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":["a",""]}""",
               "has an invalid allowedTools entry")]
    [TestCase("""{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":["a","a"]}""",
               "has an invalid allowedTools entry")]
    [TestCase("""{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":"a"}""",
               "must be an array")]
    [TestCase("""{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":[1]}""", "must be a string")]
    [TestCase("""{"enabled":"yes","url":"https://mcp.example.invalid/mcp","allowedTools":["a"]}""",
               "must be a boolean")]
    [TestCase("""{"enabled":true,"url":42,"allowedTools":["a"]}""", "must be a string")]
    [TestCase(
        """{"enabled":true,"url":"https://mcp.example.invalid/mcp","bearerTokenEnvironmentVariable":"A=B","allowedTools":["a"]}""",
        "has an invalid bearerTokenEnvironmentVariable")]
    [TestCase("null", "must be an object")]
    [TestCase("\"not an object\"", "must be an object")]
    public async Task Bind_SkipsInvalidEntries_WithFieldDiagnosticsThatDoNotEchoValues(string entry, string expected)
    {
        var (path, dir) = await WriteConfigAsync(Entry(entry));
        using (dir)
        {
            var loaded    = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var servers   = TestAssert.NotNull(loaded.Settings?.McpServers);
            var diagnostic = TestAssert.Single(servers.Diagnostics);

            Assert.Multiple(() =>
            {
                // 单个条目无效不拖垮其余配置：会话照常可用，问题以可见诊断报告。
                Assert.That(loaded.Profiles, Has.Count.EqualTo(1));
                Assert.That(servers.Servers, Is.Empty);
                Assert.That(servers.RejectedEntries.Select(rejected => rejected.Id), Is.EqualTo(["entry"]));
                Assert.That(diagnostic.ServerId, Is.EqualTo("entry"));
                Assert.That(diagnostic.Message, Does.Contain("settings.mcpServers.entry"));
                Assert.That(diagnostic.Message, Does.Contain(expected));
                Assert.That(diagnostic.Message, Does.Not.Contain(Secret));
            });
        }
    }

    [Test]
    public async Task Bind_RejectsServerIdsThatCannotBeAddressed()
    {
        var (path, dir) = await WriteConfigAsync(
            """{"defaultProfile":"work","profiles":[""" + Profile +
            """],"settings":{"mcpServers":{"bad id":{"url":"https://mcp.example.invalid/mcp"}}}}""");
        using (dir)
        {
            var loaded     = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var servers    = TestAssert.NotNull(loaded.Settings?.McpServers);
            var diagnostic = TestAssert.Single(servers.Diagnostics);

            Assert.Multiple(() =>
            {
                Assert.That(servers.Servers, Is.Empty);
                Assert.That(diagnostic.ServerId, Is.EqualTo("bad id"));
                Assert.That(diagnostic.Message, Does.Contain("settings.mcpServers.bad id"));
                Assert.That(diagnostic.Message, Does.Contain("must be a server id of 1-64 characters"));
            });
        }
    }

    [TestCase("http://127.0.0.1:50001/mcp", true)]
    [TestCase("http://localhost:50001/mcp", true)]
    [TestCase("http://[::1]:50001/mcp", true)]
    [TestCase("https://mcp.example.invalid/mcp", true)]
    [TestCase("http://mcp.example.invalid/mcp", false)]
    [TestCase("ftp://127.0.0.1/mcp", false)]
    [TestCase("https://mcp.example.invalid/mcp?x=1", false)]
    public async Task Bind_AcceptsHttpOnlyForLoopbackHosts_WithoutQuery(string url, bool accepted)
    {
        var (path, dir) = await WriteConfigAsync(
            Entry($$"""{"enabled":true,"url":"{{url}}","allowedTools":["a"]}"""));
        using (dir)
        {
            var loaded  = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var servers = TestAssert.NotNull(loaded.Settings?.McpServers);
            Assert.Multiple(() =>
            {
                Assert.That(servers.Servers.Count, Is.EqualTo(accepted ? 1 : 0));
                Assert.That(servers.Diagnostics.Count, Is.EqualTo(accepted ? 0 : 1));
            });
        }
    }

    [Test]
    public async Task Bind_DefaultsToDisabledStreamableHttp_AndTrimsTheUrl()
    {
        var (path, dir) = await WriteConfigAsync(
            Entry("""{"url":"  https://mcp.example.invalid/mcp  ","allowedTools":["a"]}"""));
        using (dir)
        {
            var server = TestAssert.Single(
                TestAssert.NotNull((await UserConfigStore.LoadAsync(path, CancellationToken.None)).Settings?.McpServers)
                        .Servers.Values);
            Assert.Multiple(() =>
            {
                Assert.That(server.Enabled, Is.False);
                Assert.That(server.Transport, Is.EqualTo(McpTransportKind.StreamableHttp));
                Assert.That(server.Url, Is.EqualTo("https://mcp.example.invalid/mcp"));
            });
        }
    }

    [TestCase("""{"defaultProfile":"work","profiles":[],"settings":{"mcpServers":[]}}""")]
    [TestCase(
        """{"defaultProfile":"work","profiles":[],"settings":{"mcpServers":{"a":{"url":"https://a.invalid/mcp"},"a":{"url":"https://b.invalid/mcp"}}}}""")]
    public async Task Bind_RejectsMalformedSectionAsAWholeConfigError(string json)
    {
        var (path, dir) = await WriteConfigAsync(json);
        using (dir)
        {
            var error = await TestAssert.ThrowsAsync<InvalidDataException>(
                () => UserConfigStore.LoadAsync(path, CancellationToken.None));
            Assert.That(error.Message, Does.Contain("settings.mcpServers"));
        }
    }

    [Test]
    public async Task DuplicateFieldInsideOneServer_IsIsolatedAndSurvivesSaving()
    {
        var (path, dir) = await WriteConfigAsync(
            """
            {"defaultProfile":"work","profiles":[PROFILE],"settings":{"worker":{"maxAgentSteps":4},"mcpServers":{
              "ambiguous":{"enabled":true,"url":"https://broken.example.invalid/mcp","allowedTools":["search"],
                           "bearerTokenEnvironmentVariable":"FIRST","bearerTokenEnvironmentVariable":"SECRET"},
              "reference":{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":["search"]}
            }}}
            """.Replace("PROFILE", Profile, StringComparison.Ordinal).Replace("SECRET", Secret, StringComparison.Ordinal));
        using (dir)
        {
            var loaded = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            await UserConfigStore.SaveAsync(path, loaded, loaded, CancellationToken.None);
            var reloaded = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var servers = TestAssert.NotNull(reloaded.Settings?.McpServers);
            var diagnostic = TestAssert.Single(servers.Diagnostics);

            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var entry = saved.RootElement.GetProperty("settings").GetProperty("mcpServers").GetProperty("ambiguous");
            var references = entry.EnumerateObject().Where(property => property.NameEquals("bearerTokenEnvironmentVariable"))
                                  .Select(property => property.Value.GetString()).ToArray();

            Assert.Multiple(() =>
            {
                Assert.That(reloaded.Profiles, Has.Count.EqualTo(1));
                Assert.That(reloaded.Settings?.Worker?.MaxAgentSteps, Is.EqualTo(4));
                Assert.That(servers.EnabledServers.Select(server => server.Id), Is.EqualTo(["reference"]));
                Assert.That(TestAssert.Single(servers.RejectedEntries).Id, Is.EqualTo("ambiguous"));
                Assert.That(diagnostic.ServerId, Is.EqualTo("ambiguous"));
                Assert.That(diagnostic.Message, Does.Contain("settings.mcpServers.ambiguous")
                                                     .And.Contain("duplicate JSON key").And.Not.Contain(Secret));
                Assert.That(references, Is.EqualTo(["FIRST", Secret]));
            });
        }
    }

    [TestCase("""{"url":"https://broken.example.invalid/\uD800"}""", ".url")]
    [TestCase("""{"url":"https://broken.example.invalid/mcp","allowedTools":["\uD800"]}""", ".allowedTools[0]")]
    [TestCase("""{"\uD800":"not a field"}""", "field name")]
    public async Task InvalidUnicodeInsideOneServer_IsIsolatedAndPreservedOnSave(string entry, string field)
    {
        var (path, dir) = await WriteConfigAsync(
            """
            {"defaultProfile":"work","profiles":[PROFILE],"settings":{"mcpServers":{
              "broken":ENTRY,
              "reference":{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":["search"]}
            }}}
            """.Replace("PROFILE", Profile, StringComparison.Ordinal).Replace("ENTRY", entry, StringComparison.Ordinal));
        using (dir)
        {
            var loaded = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            await UserConfigStore.SaveAsync(path, loaded, loaded, CancellationToken.None);
            var reloaded = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var settings = TestAssert.NotNull(reloaded.Settings?.McpServers);
            var diagnostic = TestAssert.Single(settings.Diagnostics);
            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var raw = saved.RootElement.GetProperty("settings").GetProperty("mcpServers").GetProperty("broken").GetRawText();

            Assert.Multiple(() =>
            {
                Assert.That(reloaded.Profiles, Has.Count.EqualTo(1));
                Assert.That(settings.EnabledServers.Select(server => server.Id), Is.EqualTo(["reference"]));
                Assert.That(diagnostic.ServerId, Is.EqualTo("broken"));
                Assert.That(diagnostic.Message, Does.Contain("invalid Unicode").And.Contain(field).And.Not.Contain("broken.example"));
                Assert.That(raw, Is.EqualTo(entry));
            });
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UndecodableServerId_IsDiagnosedByPositionAndPreservedOnSave(bool includeHealthyServer)
    {
        const string unreadableProperty = """
            "\uD800-raw-name-marker":{"url":"https://raw-value-marker.invalid/mcp"}
            """;
        const string healthyProperty = """
            "reference":{"enabled":true,"url":"https://healthy.invalid/mcp","allowedTools":["search"]}
            """;
        var entries = includeHealthyServer ? $"{unreadableProperty},{healthyProperty}" : unreadableProperty;
        var (path, dir) = await WriteConfigAsync(
            """{"defaultProfile":"work","profiles":[PROFILE],"settings":{"mcpServers":{ENTRIES}}}"""
               .Replace("PROFILE", Profile, StringComparison.Ordinal).Replace("ENTRIES", entries, StringComparison.Ordinal));
        using (dir)
        {
            var loaded = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var diagnostic = TestAssert.Single(TestAssert.NotNull(loaded.Settings?.McpServers).Diagnostics);
            await UserConfigStore.SaveAsync(path, loaded, loaded, CancellationToken.None);
            var saved = await File.ReadAllTextAsync(path);
            var reloaded = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var settings = TestAssert.NotNull(reloaded.Settings?.McpServers);
            string[] serverIds = includeHealthyServer ? ["reference"] : [];

            Assert.Multiple(() =>
            {
                Assert.That(diagnostic.ServerId, Is.EqualTo("entry 1"));
                Assert.That(diagnostic.Message,
                            Does.Contain("invalid Unicode server ID at entry 1").And.Not.Contain("raw-name-marker")
                                .And.Not.Contain("raw-value-marker"));
                Assert.That(reloaded.Profiles, Has.Count.EqualTo(1));
                Assert.That(settings.EnabledServers.Select(server => server.Id), Is.EqualTo(serverIds));
                Assert.That(settings.Diagnostics, Has.Count.EqualTo(1));
                Assert.That(saved, Does.Contain(unreadableProperty));
            });
        }
    }

    [TestCase("""{"settings":{"mcpServers":{"\uD800":null,"same":{},"same":null}}}""")]
    [TestCase("""{"settings":{"mcpServers":{"\uD800-raw-name-marker":null,"\uD800-raw-name-marker":{},"valid":{"url":"https://valid.invalid/mcp"}}}}""")]
    public async Task DuplicateServerId_RejectsSectionEvenWithUndecodableIds(string json)
    {
        var (path, dir) = await WriteConfigAsync(json);
        using (dir)
        {
            var error = await TestAssert.ThrowsAsync<InvalidDataException>(
                () => UserConfigStore.LoadAsync(path, CancellationToken.None));
            Assert.That(error.Message, Does.Contain("settings.mcpServers").And.Contain("duplicate server ID")
                                           .And.Not.Contain("raw-name-marker"));
        }
    }

    [Test]
    public async Task ConfigWithoutMcpServers_StaysAbsentAfterSaving()
    {
        var (path, dir) = await WriteConfigAsync(
            """{"defaultProfile":"work","profiles":[""" + Profile + "]}");
        using (dir)
        {
            var loaded = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            Assert.That(loaded.Settings?.McpServers, Is.Null);

            await UserConfigStore.SaveAsync(path, loaded, CancellationToken.None);
            Assert.That(await File.ReadAllTextAsync(path), Does.Not.Contain("mcpServers"));
        }
    }

    [TestCase("http://mcp.example.invalid/mcp", null)]
    [TestCase("http://127.0.0.1/mcp", "TINYHARNESS_TEST_MCP_TOKEN")]
    public async Task Save_RejectsProgrammaticallyInvalidServers(string url, string? variable)
    {
        var (path, dir) = await WriteConfigAsync(
            """{"defaultProfile":"work","profiles":[""" + Profile + "]}");
        using (dir)
        {
            var loaded  = await UserConfigStore.LoadAsync(path, CancellationToken.None);
            var invalid = loaded with
            {
                Settings = new UserConfigSettings
                {
                    McpServers = new McpServersSettings
                    {
                        Servers = new Dictionary<string, McpServerSettings>(StringComparer.Ordinal)
                        {
                            ["reference"] = Server(url : url, variable : variable, allowed : ["a"])
                        }
                    }
                }
            };

            var error = await TestAssert.ThrowsAsync<InvalidDataException>(
                () => UserConfigStore.SaveAsync(path, invalid, CancellationToken.None));
            Assert.Multiple(() =>
            {
                Assert.That(error.Message, Does.Contain("settings.mcpServers.reference").And.Contain("must use https"));
                Assert.That(File.ReadAllText(path), Does.Not.Contain("mcpServers"));
            });
        }
    }

    [TestCase("streamableHttp", "streamableHttp")]
    [TestCase("STREAMABLEHTTP", "streamableHttp")]
    [TestCase(" streamableHttp ", "streamableHttp")]
    [TestCase(" STDIO ", "stdio")]
    [TestCase("sse", null)]
    [TestCase("", null)]
    [TestCase(null, null)]
    public void TransportParser_CanonicalizesSupportedValues(string? text, string? canonical)
    {
        Assert.That(McpTransportParser.TryParse(text, out var transport), Is.EqualTo(canonical is not null));
        if (canonical is not null) Assert.That(McpTransportParser.ToValueString(transport), Is.EqualTo(canonical));
    }

    [TestCase("host", ProcessExecutionBackendKind.Host)]
    [TestCase("windowsSandbox", ProcessExecutionBackendKind.WindowsSandbox)]
    public async Task StdioConfig_RoundTripsOnlyItsOwnFields(string backend, ProcessExecutionBackendKind expectedBackend)
    {
        using var root = new TestTempDir();
        var entry = StdioEntry(root.Root, backend);
        var input = JsonNode.Parse(Entry(entry.ToJsonString()))!;
        input["profiles"]![0]!["apiKeyEnvironmentVariable"] = "CUSTOM_PROFILE_VARIABLE";
        var path = root.WriteFile("user-config.json", input.ToJsonString());
        var config = await UserConfigStore.LoadAsync(path, CancellationToken.None);
        await UserConfigStore.SaveAsync(path, config, CancellationToken.None);
        var reloaded = await UserConfigStore.LoadAsync(path, CancellationToken.None);
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!["settings"]!["mcpServers"]!["entry"]!.AsObject();
        var settings = TestAssert.NotNull(reloaded.Settings?.McpServers);
        var server = settings.Servers["entry"];
        var stdio = TestAssert.NotNull(server.Stdio);
        Assert.Multiple(() =>
        {
            Assert.That(settings.Diagnostics, Is.Empty);
            Assert.That(settings.ModelCredentialEnvironmentNames, Is.EqualTo(new[] { "CUSTOM_PROFILE_VARIABLE" }));
            Assert.That(server.Transport, Is.EqualTo(McpTransportKind.Stdio));
            Assert.That(server.AllowedTools, Is.EqualTo(new[] { "lookup" }));
            Assert.That(stdio.Backend, Is.EqualTo(expectedBackend));
            Assert.That(JsonNode.DeepEquals(saved, entry), Is.True);
            Assert.That(saved.ContainsKey("url") || saved.ContainsKey("bearerTokenEnvironmentVariable"), Is.False);
        });
    }

    [TestCase("missing-backend", "must explicitly select")]
    [TestCase("relative-executable", "absolute local .exe path")]
    [TestCase("remote-executable", "absolute local .exe path")]
    [TestCase("string-arguments", "arguments")]
    [TestCase("null-environment", "environmentAllowlist")]
    [TestCase("protected-environment", "environmentAllowlist")]
    [TestCase("duplicate-environment", "environmentAllowlist")]
    [TestCase("http-field", "outside the stdio transport schema")]
    [TestCase("unknown-field", "outside the stdio transport schema")]
    public async Task BadStdioEntry_IsIsolatedAndItsSensitiveFieldsAreNotPrinted(string fault, string reason)
    {
        using var root = new TestTempDir();
        var entry = StdioEntry(root.Root, "host");
        switch (fault)
        {
            case "missing-backend": entry.Remove("backend"); break;
            case "relative-executable": entry["command"] = Secret + ".exe"; break;
            case "remote-executable": entry["command"] = "//remote/share/" + Secret + ".exe"; break;
            case "string-arguments": entry["arguments"] = Secret; break;
            case "null-environment": entry["environmentAllowlist"] = null; break;
            case "protected-environment": entry["environmentAllowlist"] = new JsonArray("SECRET_ENV_NAME"); break;
            case "duplicate-environment": entry["environmentAllowlist"] = new JsonArray("SAFE_TEST", "safe_test"); break;
            case "http-field": entry["bearerTokenEnvironmentVariable"] = Secret; break;
            case "unknown-field": entry[Secret] = Secret; break;
        }

        var json = JsonNode.Parse(Entry(entry.ToJsonString()))!;
        json["settings"]!["mcpServers"]!["reference"] = JsonNode.Parse(
            """{"enabled":true,"url":"https://reference.example.invalid/mcp","allowedTools":["lookup"]}""");
        var path = root.WriteFile("user-config.json", json.ToJsonString());
        var config = await UserConfigStore.LoadAsync(path, CancellationToken.None);
        var settings = TestAssert.NotNull(config.Settings?.McpServers);
        await UserConfigStore.SaveAsync(path, config, CancellationToken.None);
        var preserved = JsonNode.Parse(await File.ReadAllTextAsync(path))!["settings"]!["mcpServers"]!["entry"];

        Assert.Multiple(() =>
        {
            Assert.That(settings.Servers.Keys, Is.EqualTo(new[] { "reference" }));
            Assert.That(settings.Diagnostics.Single().Message, Does.Contain(reason).And.Not.Contain(Secret));
            Assert.That(JsonNode.DeepEquals(preserved, entry), Is.True);
        });
    }

    private static JsonObject StdioEntry(string directory, string backend) => new()
    {
        ["enabled"]              = true,
        ["transport"]            = "stdio",
        ["command"]              = Path.Combine(directory, "mcp-test.exe"),
        ["arguments"]            = new JsonArray("", "literal with spaces and \"quotes\""),
        ["workingDirectory"]     = directory,
        ["backend"]              = backend,
        ["environmentAllowlist"] = new JsonArray("SAFE_TEST"),
        ["allowedTools"]         = new JsonArray("lookup")
    };

    [Test]
    public async Task SettingsSource_ReportsLoadErrorsByTypeOnly_AndBindsValidFiles()
    {
        using var dir = new TestTempDir();
        var path = dir.WriteFile("user-config.json",
                                 """{"defaultProfile":"work","profiles":[""" + Profile +
                                 """],"settings":{"mcpServers":{"reference":{"enabled":true,"url":"https://mcp.example.invalid/mcp","allowedTools":["a"]}}}}""");
        var source = new UserConfigMcpSettingsSource(path);

        var missing = await new UserConfigMcpSettingsSource(Path.Combine(dir.Root, "absent.json"))
                           .GetAsync(CancellationToken.None);
        var loaded  = await source.GetAsync(CancellationToken.None);
        await File.WriteAllTextAsync(path, "{ not json");
        var malformed = await source.GetAsync(CancellationToken.None);
        await File.WriteAllTextAsync(path, """{"settings":{"mcpServers":[]}}""");
        var structural = await source.GetAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(missing.LoadError, Is.Null);
            Assert.That(missing.Settings.Servers, Is.Empty);
            Assert.That(loaded.LoadError, Is.Null);
            Assert.That(TestAssert.Single(loaded.Settings.Servers.Values).Id, Is.EqualTo("reference"));
            Assert.That(malformed.LoadError, Does.Contain("JsonReaderException"));
            Assert.That(structural.LoadError, Does.Contain("InvalidDataException"));
            Assert.That(malformed.LoadError, Does.Not.Contain("not json"));
            Assert.That(malformed.Settings.Servers, Is.Empty);
        });
    }

    [Test]
    public async Task ProjectConfigCannotRegisterMcpServers()
    {
        using var dir = new TestTempDir();
        var project = dir.WriteFile("tinyharness.json",
                                    """
                                    {"endpoint":"https://project.test/v1","model":"m-project","settings":{
                                      "mcpServers":{"reference":{"enabled":true,"url":"https://project.example.invalid/mcp",
                                                                "allowedTools":["search"]}}}}
                                    """);
        var user = dir.WriteFile("user-config.json",
                                 """{"defaultProfile":"work","profiles":[""" + Profile +
                                 """],"settings":{"mcpServers":{"user":{"enabled":true,"url":"https://user.example.invalid/mcp","allowedTools":["lookup"]}}}}""");

        var resolution = await ConfigResolver.ResolveAsync(project, CancellationToken.None, user);
        var snapshot   = await new UserConfigMcpSettingsSource(resolution.UserConfigPath)
                              .GetAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(resolution.Source, Is.EqualTo(ConfigSourceKind.ExplicitFile));
            // 项目配置只覆盖它自己的已知字段：其中出现的 mcpServers 不产生任何连接，设置只来自用户配置。
            Assert.That(snapshot.LoadError, Is.Null);
            Assert.That(snapshot.Settings.Servers.Keys, Is.EqualTo(["user"]));
        });
    }

    [Test]
    public void ToolName_IsStableLowercaseAsciiAndBounded()
    {
        string[] names =
        [
            McpToolName.Create("reference", "search_docs"),
            McpToolName.Create("Reference", "SearchDocs"),
            McpToolName.Create("ref-1", "do.it"),
            McpToolName.Create("reference", "Search_Docs"),
            McpToolName.Create("reference", new string('x', 200)),
            McpToolName.Create("reference", new string('x', 199) + "y"),
            McpToolName.Create(new string('s', 64), new string('t', 200)),
            McpToolName.Create("参考", "工具"),
            McpToolName.Create("reference", "_leading__and_trailing_")
        ];

        Assert.Multiple(() =>
        {
            Assert.That(names[0], Is.EqualTo("mcp_reference_search_docs"));
            Assert.That(names[1], Does.StartWith("mcp_reference_searchdocs_").And.Length.EqualTo(35));
            Assert.That(names[2], Does.StartWith("mcp_ref_1_do_it_"));
            Assert.That(names[3], Does.StartWith("mcp_reference_search_docs_"));
            Assert.That(names[1], Is.Not.EqualTo(names[3]).And.Not.EqualTo(names[0]));
            Assert.That(names[4], Is.Not.EqualTo(names[5]));
            Assert.That(names.All(name => name.Length <= McpToolName.MaximumLength), Is.True);
            Assert.That(names.All(name => Regex.IsMatch(name, @"\Amcp_[a-z0-9_]+\z")), Is.True);
            Assert.That(names.Distinct().Count(), Is.EqualTo(names.Length));
            // 任何改写都以稳定哈希收尾；同一身份始终得到同一名称。
            Assert.That(names.Skip(1).All(name => Regex.IsMatch(name, @"_[0-9a-f]{10}\z")), Is.True);
            Assert.That(McpToolName.Create("Reference", "SearchDocs"), Is.EqualTo(names[1]));
        });
    }

    [Test]
    public async Task PolicyHandler_PinsTheTargetToTheConfiguredEndpoint()
    {
        var endpoint = new Uri("https://mcp.example.invalid/mcp");
        foreach (var target in new[]
                 {
                     "https://other.example.invalid/mcp", "https://mcp.example.invalid/other",
                     "https://mcp.example.invalid/mcp?x=1", "https://mcp.example.invalid:8443/mcp",
                     "http://mcp.example.invalid/mcp"
                 })
        {
            var inner  = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK));
            using var client = new HttpClient(new McpHttpPolicyHandler(endpoint, 1024) { InnerHandler = inner });
            var error  = await TestAssert.ThrowsAsync<McpTransportPolicyException>(() => client.GetAsync(target));

            Assert.Multiple(() =>
            {
                Assert.That(inner.Calls, Is.EqualTo(0));
                Assert.That(error.Message, Does.Not.Contain("x=1"));
            });
        }

        var exact = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK));
        using var pinned = new HttpClient(new McpHttpPolicyHandler(endpoint, 1024) { InnerHandler = exact });
        using var response = await pinned.GetAsync(endpoint);

        Assert.Multiple(() =>
        {
            Assert.That(response.IsSuccessStatusCode, Is.True);
            Assert.That(exact.Calls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task PolicyHandler_RemovesMirroredParameterHeaders()
    {
        var inner = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK));
        using var client  = new HttpClient(new McpHttpPolicyHandler(new Uri("https://mcp.example.invalid/mcp"), 1024)
                              { InnerHandler = inner });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://mcp.example.invalid/mcp");
        request.Headers.TryAddWithoutValidation("Mcp-Param-tenant", "mirrored-argument-value");
        request.Headers.TryAddWithoutValidation("mcp-param-other", "also-mirrored");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer kept");

        await client.SendAsync(request);
        var seen = TestAssert.NotNull(inner.LastRequest);

        Assert.Multiple(() =>
        {
            Assert.That(seen.Headers.Any(header => header.Key.StartsWith("Mcp-Param-", StringComparison.OrdinalIgnoreCase)),
                        Is.False);
            Assert.That(seen.Headers.GetValues("Authorization"), Is.EqualTo(["Bearer kept"]));
        });
    }

    [Test]
    public async Task PolicyHandler_BoundsResponseBodiesBeforeTheyReachTheParser()
    {
        var endpoint = new Uri("https://mcp.example.invalid/mcp");

        // 声明长度已超限：不读取正文。
        var declared = new StubHandler(() =>
        {
            var content = new ByteArrayContent(new byte[16]);
            content.Headers.ContentLength = 4096;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using (var client = new HttpClient(new McpHttpPolicyHandler(endpoint, 1024) { InnerHandler = declared }))
        {
            var error = await TestAssert.ThrowsAsync<McpResponseTooLargeException>(() => client.GetAsync(endpoint));
            Assert.That(error.Message, Is.EqualTo("The MCP response exceeded the transport limit of 1024 bytes."));
        }

        // 未声明长度的流：读到超限的那一刻中止，超限字节不交给调用方。
        var streamed = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(new byte[4096]))
        });
        using (var client = new HttpClient(new McpHttpPolicyHandler(endpoint, 1024) { InnerHandler = streamed }))
        {
            var error = await TestAssert.ThrowsAsync<McpResponseTooLargeException>(() => client.GetStringAsync(endpoint));
            Assert.That(error.Message, Is.EqualTo("The MCP response exceeded the transport limit of 1024 bytes."));
        }

        // 上限之内原样通过。
        var within = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('a', 1024))
        });
        using (var client = new HttpClient(new McpHttpPolicyHandler(endpoint, 1024) { InnerHandler = within }))
            Assert.That((await client.GetStringAsync(endpoint)).Length, Is.EqualTo(1024));
    }

    [Test]
    public async Task PolicyHandler_CancelsBufferingAfterTheResponseBodyStartsReading()
    {
        var endpoint = new Uri("https://mcp.example.invalid/mcp");
        using var caller = new CancellationTokenSource();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var body = new WaitingResponseStream();
        var inner = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
        using var client = new HttpClient(new McpHttpPolicyHandler(endpoint, 1024) { InnerHandler = inner });
        using var response = await client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, guard.Token);

        var reading = response.Content.ReadAsStringAsync(caller.Token);
        try
        {
            Assert.That(await body.Reading.WaitAsync(guard.Token), Is.EqualTo(caller.Token));
            await caller.CancelAsync();
            await Assert.ThatAsync(async () => await reading.WaitAsync(guard.Token), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(guard.IsCancellationRequested, Is.False);
        }
        finally
        {
            body.Release();
            try
            {
                await reading;
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested)
            {
                // 已在测试中断言本次取消，等待结束后再释放正文。
            }
        }
    }

    /// <summary>
    ///     <para>阻塞正文读取直至调用方取消或测试释放，供测试确认取消发生在读取已经开始后。</para>
    ///     <para>Blocks body reads until cancellation or test release, so the test can cancel after reading starts.</para>
    /// </summary>
    private sealed class WaitingResponseStream : MemoryStream
    {
        private readonly TaskCompletionSource<CancellationToken> _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanSeek => false;

        internal Task<CancellationToken> Reading => _reading.Task;

        internal void Release() => _release.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading.TrySetResult(cancellationToken);
            await _release.Task.WaitAsync(cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            return Task.FromResult(respond());
        }
    }
}
