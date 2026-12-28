using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using NUnit.Framework;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class DesktopLazySandboxTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task ChatAndFileTools_DoNotInitializeSandbox(bool readFile, bool rulesPathIsFile)
    {
        using var fixture = await Fixture.CreateAsync();
        const string blocker = "blocks the rules directory";
        if (rulesPathIsFile) await File.WriteAllTextAsync(fixture.RulesDirectory, blocker);
        var       plans   = 0;
        var factory = fixture.Factory(new ScriptModel(readFile ? "read_file" : null, """{"path":"ordinary.txt"}"""),
                                      _ =>
                                      {
                                          plans++;
                                          throw new InvalidOperationException("A chat must never plan the baseline.");
                                      });
        await using var session = await fixture.OpenAsync(factory);
        Assert.That(Directory.Exists(fixture.RulesDirectory), Is.False, "打开会话不物化规则目录。");

        var run = await session.SubmitAsync("hello").WaitAsync(Limit);

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run.Result.ToolExecutions, Is.EqualTo(readFile ? 1 : 0));
        Assert.That(plans, Is.Zero);
        Assert.That(Directory.Exists(fixture.SandboxHome), Is.False, "聊天不能创建沙箱运行目录。");
        if (rulesPathIsFile)
            Assert.That(await File.ReadAllTextAsync(fixture.RulesDirectory), Is.EqualTo(blocker));
        var persisted = await DesktopSessionHistory.ReadAsync(fixture.Store, session.Id, default);
        Assert.That(persisted!.Conversation!.Messages.Any(message => message.Role    == "User" &&
                                                                     message.Content == "hello"), Is.True);
    }

    [TestCase("workspace", true)]
    [TestCase("workspace", false)]
    [TestCase("host", true)]
    [TestCase("host", false)]
    public async Task RulesDirectoryFault_RefusesEitherScopeAndRetriesInTheOpenSession(
        string scope, bool faultBeforeOpen)
    {
        using var fixture = await Fixture.CreateAsync();
        const string blocker = "blocks the rules directory";
        if (faultBeforeOpen) await File.WriteAllTextAsync(fixture.RulesDirectory, blocker);

        var plans     = 0;
        var approvals = 0;
        var arguments = JsonNode.Parse(ShellArguments)!.AsObject();
        arguments["executionScope"] = scope;
        var factory = fixture.Factory(new ScriptModel("shell", arguments.ToJsonString(), roundsWithTools : 2), _ =>
        {
            plans++;
            return null;
        });
        DesktopSession? opened = null;
        await using var session = opened = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Root) { PermissionMode = SessionApprovalMode.HumanApproval },
            _ => ValueTask.CompletedTask, approval =>
            {
                if (approval is not null)
                {
                    approvals++;
                    opened!.Approvals.Respond(approval.Id, ApprovalResolution.Denied("Unexpected approval"));
                }

                return ValueTask.CompletedTask;
            }, default);
        if (!faultBeforeOpen) await File.WriteAllTextAsync(fixture.RulesDirectory, blocker);

        var failed = await session.SubmitAsync("try shell while the rules directory is broken").WaitAsync(Limit);
        Assert.Multiple(() =>
        {
            Assert.That(failed.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(failed.Result.ToolExecutions, Is.Zero);
            Assert.That(failed.Result.ToolCalls!.Single().PreparationError,
                        Does.Contain("could not secure command rules directory").And.Contain(fixture.RulesDirectory));
            Assert.That(plans, Is.Zero);
            Assert.That(approvals, Is.Zero);
        });
        Assert.That(await File.ReadAllTextAsync(fixture.RulesDirectory), Is.EqualTo(blocker));
        var editor = new CommandRulesSettingsViewModel(fixture.Config);
        await editor.LoadAsync();
        Assert.That(editor.FileError, Does.Contain(fixture.RulesDirectory));

        File.Delete(fixture.RulesDirectory);
        var retried = await session.SubmitAsync("retry after repairing the rules path").WaitAsync(Limit);
        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(fixture.RulesDirectory), Is.True);
            Assert.That(plans, Is.EqualTo(1));
            Assert.That(approvals, Is.Zero);
            Assert.That(retried.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(retried.Result.ToolExecutions, Is.Zero);
            Assert.That(retried.Result.ToolCalls!.Single().PreparationError,
                        Does.Contain("setup executable was not found"));
        });
        await editor.LoadAsync();
        Assert.That(editor.HasFileError, Is.False);
    }

    [TestCase("workspace")]
    [TestCase("host")]
    public async Task PreparedShell_RefusesARulesDirectoryReplacementDuringApproval(string scope)
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.SeedSandboxComponentsAsync();

        var args = new JsonObject
        {
            ["mode"] = "shell", ["shell"] = "cmd", ["command"] = "exit /b 31",
            ["executionScope"] = scope, ["networkAccess"] = "enabled"
        };
        var factory = fixture.Factory(new ScriptModel("shell", args.ToJsonString()), _ => null);
        var approvals = 0;
        DesktopSession? opened = null;
        await using var session = opened = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Root) { PermissionMode = SessionApprovalMode.HumanApproval },
            _ => ValueTask.CompletedTask, approve =>
            {
                if (approve is not null)
                {
                    approvals++;
                    Directory.Move(fixture.RulesDirectory, fixture.RulesDirectory + ".previous");
                    Directory.CreateDirectory(fixture.RulesDirectory);
                    opened!.Approvals.Respond(approve.Id, ApprovalResolution.Granted(GrantScope.SingleOperation));
                }

                return ValueTask.CompletedTask;
            }, default);

        var run = await session.SubmitAsync("approve after replacing the rules directory").WaitAsync(Limit);
        var persisted = await DesktopSessionHistory.ReadAsync(fixture.Store, session.Id, default);
        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(approvals, Is.EqualTo(1));
            Assert.That(persisted!.Conversation!.Messages.Single(message => message.Role == "Tool").Content,
                        Does.Contain("could not secure command rules directory").And.Contain(fixture.RulesDirectory));
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task ProductionFileTools_HardDenyManagedScratchState(bool declaration, bool write)
    {
        using var fixture = await Fixture.CreateAsync();
        var target = declaration
            ? Path.Combine(SandboxManagedNuGetScratchOwnership.ResolveDirectory(), "test.owner")
            : Path.Combine(SandboxManagedNuGetScratchLayout.ContainerDirectory(fixture.SandboxHome),
                           ".generation.json");
        var tool = write ? "apply_patch" : "read_file";
        var args = write
            ? new JsonObject { ["patch"] = $"--- {target}\n+++ {target}\n@@ -1 +1 @@\n-unchanged\n+unchanged\n" }
            : new JsonObject { ["path"] = target };
        var factory = fixture.Factory(new ScriptModel(tool, args.ToJsonString()));
        await using var session = await fixture.OpenAsync(factory);
        var run = await session.SubmitAsync("check file-tool policy").WaitAsync(Limit);

        Assert.That(run.Result!.ToolExecutions, Is.Zero);
        Assert.That(run.Result.ToolCalls!.Single().PreparationError, Does.Contain("protected by the permission"));
    }

    [Test]
    public async Task ProductionEntry_TopLevelPlanningCompletesBeforeComponentCheck()
    {
        using var fixture = await Fixture.CreateAsync();
        // 正常生产入口（无 override）：真实 TopLevel 规划在组合前完成，失败来自组件校验
        // ——证明规划阶段（只读 profile 顶层与会话存储目录创建）已成功走完。
        var       factory = fixture.Factory(new ScriptModel("shell", ShellArguments));
        await using var session = await fixture.OpenAsync(factory);
        var       run     = await session.SubmitAsync("try shell").WaitAsync(Limit);
        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.ToolExecutions, Is.Zero);
            Assert.That(run.Result.ToolCalls!.Single().PreparationError,
                        Does.Contain("setup executable was not found"));
            Assert.That(Directory.Exists(fixture.SandboxHome), Is.False);
        });

        var chat = await session.SubmitAsync("plain chat afterwards").WaitAsync(Limit);
        Assert.That(chat.Result!.Status, Is.EqualTo(AgentStatus.Completed));
    }

    [Test]
    public async Task FirstSandboxTool_PlanningFailureLeavesToolUnexecutedAndChatUsable()
    {
        using var fixture = await Fixture.CreateAsync();
        var       plans   = 0;
        var factory = fixture.Factory(new ScriptModel("shell", ShellArguments), _ =>
        {
            plans++;
            throw new InvalidOperationException("top-level baseline planning failed");
        });
        await using var session = await fixture.OpenAsync(factory);
        Assert.That(plans, Is.Zero);
        var run = await session.SubmitAsync("try shell").WaitAsync(Limit);
        Assert.That(plans, Is.EqualTo(1));
        Assert.That(run.Result!.ToolExecutions, Is.Zero);
        Assert.That(run.Result.ToolCalls!.Single().PreparationError,
                    Does.Contain("top-level baseline planning failed"));
        Assert.That(Directory.Exists(fixture.SandboxHome), Is.False);

        var chat = await session.SubmitAsync("plain chat afterwards").WaitAsync(Limit);
        Assert.That(chat.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(plans, Is.EqualTo(1));
    }

    [Test]
    public async Task ProjectBoundSession_PlanningFailureLeavesToolUnexecutedAndChatUsable()
    {
        using var fixture = await Fixture.CreateAsync();
        var       plans   = 0;
        var factory = fixture.Factory(new ScriptModel("shell", ShellArguments), _ =>
        {
            plans++;
            throw new InvalidOperationException("top-level baseline planning failed");
        });
        // 有项目会话与无项目会话共用同一延迟准备与基线规划调用点。
        await using var session =
            await fixture.OpenAsync(factory, SessionProjectAssignmentState.Project);
        // 显式证明走了项目绑定分支：会话归属 Project 且 ProjectId 非空。
        Assert.Multiple(() =>
        {
            Assert.That(session.Host.Session.ProjectId, Is.Not.Null);
            Assert.That(session.Host.Session.ProjectAssignmentState,
                        Is.EqualTo(SessionProjectAssignmentState.Project));
        });
        Assert.That(plans, Is.Zero);
        var run = await session.SubmitAsync("try shell").WaitAsync(Limit);
        Assert.Multiple(() =>
        {
            Assert.That(plans, Is.EqualTo(1));
            Assert.That(run.Result!.ToolExecutions, Is.Zero);
            Assert.That(run.Result.ToolCalls!.Single().PreparationError,
                        Does.Contain("top-level baseline planning failed"));
            Assert.That(Directory.Exists(fixture.SandboxHome), Is.False);
        });

        var chat = await session.SubmitAsync("plain chat afterwards").WaitAsync(Limit);
        Assert.That(chat.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(plans, Is.EqualTo(1));
    }

    [Test]
    public async Task StopDuringPlanning_CancelsPreparationAndAllowsFollowingChat()
    {
        using var fixture = await Fixture.CreateAsync();
        var       entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var       exited  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = fixture.Factory(new ScriptModel("shell", ShellArguments), token =>
        {
            entered.TrySetResult();
            try
            {
                token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
                return null;
            }
            finally
            {
                exited.TrySetResult();
            }
        });
        await using var session = await fixture.OpenAsync(factory);
        var             running = session.SubmitAsync("start shell preparation");
        await entered.Task.WaitAsync(Limit);
        Assert.That(session.Cancel(), Is.True);
        var run = await running.WaitAsync(Limit);
        await exited.Task.WaitAsync(Limit);
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
        Assert.That(run.Result.ToolExecutions, Is.Zero);
        Assert.That(Directory.Exists(fixture.SandboxHome), Is.False);

        var chat = await session.SubmitAsync("continue chatting").WaitAsync(Limit);
        Assert.That(chat.Result!.Status, Is.EqualTo(AgentStatus.Completed));
    }

    [Test]
    public async Task MissingSandboxComponents_AreRejectedOnlyWhenToolIsRequested()
    {
        using var       fixture = await Fixture.CreateAsync();
        var             factory = fixture.Factory(new ScriptModel("shell", ShellArguments), _ => null);
        await using var session = await fixture.OpenAsync(factory);
        var             run     = await session.SubmitAsync("try missing sandbox").WaitAsync(Limit);
        Assert.That(run.Result!.ToolExecutions, Is.Zero);
        Assert.That(run.Result.ToolCalls!.Single().PreparationError, Does.Contain("setup executable was not found"));
    }

    [Test]
    public async Task SuccessfulComposition_IsReusedBeforeNetworkApproval_AndNeverExecutesDeniedCalls()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.SeedSandboxComponentsAsync();
        var scans     = 0;
        var approvals = 0;
        var arguments = """{"mode":"direct","executable":"unused-command","arguments":[],"networkAccess":"enabled"}""";
        var factory = fixture.Factory(new ScriptModel("shell", arguments, 2), _ =>
        {
            scans++;
            return null;
        });
        DesktopSession? session = null;
        session = await factory.OpenAsync(new DesktopSessionRequest(fixture.Root), _ => ValueTask.CompletedTask,
                                          approval =>
                                          {
                                              if (approval is not null)
                                              {
                                                  approvals++;
                                                  Assert.That(scans, Is.EqualTo(1));
                                                  Assert.That(approval.ExecutionPolicy,
                                                              Does.Contain("windows-sandbox"));
                                                  session!.Approvals.Respond(approval.Id,
                                                                             ApprovalResolution
                                                                                .Denied("fixture denial"));
                                              }

                                              return ValueTask.CompletedTask;
                                          }, default);
        await using (session)
        {
            var run = await session.SubmitAsync("two sandbox requests").WaitAsync(Limit);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(run.Result.ToolCalls!.Count, Is.EqualTo(2));
            Assert.That(run.Result.ToolCalls.All(call => call.PreparationError is null), Is.True);
            Assert.That(approvals, Is.GreaterThanOrEqualTo(1));
            Assert.That(scans, Is.EqualTo(1));
            Assert.That(run.Result.ToolExecutions, Is.Zero);
        }

        var declarations = SandboxManagedNuGetScratchOwnershipScope.DeclarationDirectory!;
        var fallback = SandboxManagedNuGetScratchOwnershipScope.FallbackDeclarationDirectory!;
        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedNuGetScratchOwnershipScope.FindDeclaration(declarations, fixture.Marker),
                        Is.Not.Null, "the claim must be recorded in the test declaration directory");
            Assert.That(Directory.Exists(fallback), Is.False,
                        "the LocalApplicationData fallback must remain absent with a declaration override");
        });
    }

    private const string ShellArguments = """{"mode":"direct","executable":"unused-command","arguments":[]}""";

    private sealed class ScriptModel(string? tool, string arguments, int toolCalls = 1, int roundsWithTools = 1)
        : IChatCompletionClient
    {
        private int _requests;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            var requestIndex = Interlocked.Increment(ref _requests) - 1;
            if (tool is not null && requestIndex % 2 == 0 && requestIndex / 2 < roundsWithTools)
            {
                for (var index = 0; index < toolCalls; index++)
                    yield return new ChatStreamEvent
                    {
                        Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = index,
                        ToolCallId           = $"lazy-call-{requestIndex}-{index}",
                        ToolCallFunctionName = tool, ToolCallArgumentsDelta = arguments
                    };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
            }
            else
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason          = "stop" };
            }
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _parent =
            Path.Combine(Path.GetTempPath(), "tinyharness-lazy-sandbox-" + Guid.NewGuid().ToString("N"));

        public string Root        => Path.Combine(_parent, "workspace");
        public string Store       => Path.Combine(_parent, "sessions");
        public string Config      => Path.Combine(_parent, "user.json");
        public string SandboxHome => Path.Combine(_parent, "sandbox-home");
        public string RulesDirectory => PersistentCommandRuleStore.GetRulesDirectory(Config);

        /// <summary>
        ///     <para>本次夹具唯一父目录名；用于在声明文件内容中定位本夹具，而不依赖临时目录的最终路径展开。</para>
        ///     <para>
        ///         The unique parent directory name of this fixture, used to locate it inside declaration contents
        ///         without depending on final-path expansion of the temporary directory.
        ///     </para>
        /// </summary>
        public string Marker => Path.GetFileName(_parent);

        public void Dispose() => Directory.Delete(_parent, true);

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            Directory.CreateDirectory(fixture.Root);
            await File.WriteAllTextAsync(Path.Combine(fixture.Root, "ordinary.txt"), "fixture content");
            await UserConfigStore.SaveAsync(fixture.Config, new UserConfig
            {
                DefaultProfile = "offline",
                Profiles =
                [
                    new UserProfile
                    {
                        Name = "offline", Endpoint = "https://offline.invalid/v1", ApiKeyCredentialTarget = "fixture",
                        DefaultModel = "offline",
                        Models = [new UserProfileModel { Id = "offline", ContextWindowTokens = 128_000 }]
                    }
                ],
                Settings = new UserConfigSettings
                {
                    SessionStoreDirectory = fixture.Store,
                    WindowsSandbox = new WindowsSandboxSettings
                    {
                        Enabled              = true, SandboxHome = fixture.SandboxHome,
                        SetupExecutablePath  = Path.Combine(fixture._parent, "missing-setup.exe"),
                        RunnerExecutablePath = Path.Combine(fixture._parent, "missing-runner.exe")
                    }
                }
            }, default);
            return fixture;
        }

        // scan 为 null 时不注入 override：走正常生产入口的真实 TopLevel 规划。
        public DesktopSessionFactory Factory(IChatCompletionClient                                   model,
                                             Func<CancellationToken, SandboxBaselineReadProtection?>? scan = null) =>
            new((_, _) => model, new Credentials(), Config) { BaselineReadProtectionOverride = scan };

        public async Task SeedSandboxComponentsAsync()
        {
            Directory.CreateDirectory(SandboxHome);
            await File.WriteAllBytesAsync(Path.Combine(_parent, "missing-setup.exe"), []);
            await File.WriteAllBytesAsync(Path.Combine(_parent, "missing-runner.exe"), []);
            var setup = Directory.CreateDirectory(Path.Combine(SandboxHome, ".sandbox"));
            await File.WriteAllTextAsync(Path.Combine(setup.FullName, "setup_marker.json"),
                """{"version":5,"offline_username":"TinyHarnessOffline","online_username":"TinyHarnessOnline"}""");
        }

        public Task<DesktopSession> OpenAsync(
            DesktopSessionFactory factory,
            SessionProjectAssignmentState assignmentState = SessionProjectAssignmentState.NoProject) =>
            factory.OpenAsync(new DesktopSessionRequest(Root) { ProjectAssignmentState = assignmentState },
                              _ => ValueTask.CompletedTask, _ => ValueTask.CompletedTask, default);
    }

    private sealed class Credentials : ICredentialStore
    {
        public bool    IsSupported                              => true;
        public string? Read(string   targetName)                => "offline-key";
        public void    Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool    Delete(string targetName) => throw new NotSupportedException();
    }
}

/// <summary>
///     <para>
///         本程序集的归属声明隔离作用域：通过 Core 的进程内测试接缝把受管 scratch 的宿主级声明目录指向唯一临时目录，
///         使 Desktop 测试不会写真实 <c>%LOCALAPPDATA%</c>；结束时恢复接缝并清理临时目录。生产路径没有环境变量
///         开关，因此这里只改进程内状态；本程序集未声明程序集级并行，接缝在整轮测试内保持稳定。
///     </para>
///     <para>
///         The assembly-wide ownership-declaration scope for this test assembly: it points the managed scratch
///         host-level declaration directory at a unique temporary directory through the Core in-process test seam, so
///         Desktop tests never write the real <c>%LOCALAPPDATA%</c>; the seam is restored and the directory removed at
///         the end. Production has no environment switch, so only in-process state changes here; the assembly
///         declares no assembly-level parallelism, so the seam stays stable for the whole run.
///     </para>
/// </summary>
[SetUpFixture]
public sealed class SandboxManagedNuGetScratchOwnershipScope
{
    private string? _previousOverride;
    private string? _previousLeaseDirectory;
    private Func<string?>? _previousLocalAppData;
    private string? _root;

    /// <summary>
    ///     <para>本轮测试使用的临时声明目录；作用域结束或未启动时为 null。</para>
    ///     <para>The temporary declaration directory for this run; null outside the scope.</para>
    /// </summary>
    internal static string? DeclarationDirectory { get; private set; }

    internal static string? FallbackDeclarationDirectory { get; private set; }

    [OneTimeSetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(),
                             "tinyharness-desktop-scratch-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _previousOverride = SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests;
        _previousLocalAppData = SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests;
        _previousLeaseDirectory = SandboxProvisionLeaseStore.DefaultLeaseDirectoryOverrideForTests;

        var testLocalAppData = Path.Combine(_root, "local-app-data");
        SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = () => testLocalAppData;
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = null;
        FallbackDeclarationDirectory = SandboxManagedNuGetScratchOwnership.ResolveDirectory();
        DeclarationDirectory = Path.Combine(_root, "declarations");
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = DeclarationDirectory;
        SandboxProvisionLeaseStore.DefaultLeaseDirectoryOverrideForTests = Path.Combine(_root, "provision-leases");
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = _previousOverride;
        SandboxManagedNuGetScratchOwnership.LocalApplicationDataOverrideForTests = _previousLocalAppData;
        SandboxProvisionLeaseStore.DefaultLeaseDirectoryOverrideForTests = _previousLeaseDirectory;
        DeclarationDirectory = null;
        FallbackDeclarationDirectory = null;
        if (_root is not null && Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    /// <summary>
    ///     <para>在给定声明目录中查找内容包含夹具标记的声明文件；目录不存在或无匹配时返回 null。</para>
    ///     <para>
    ///         Finds the declaration whose content contains the fixture marker in the given directory; returns null
    ///         when the directory is absent or nothing matches.
    ///     </para>
    /// </summary>
    internal static string? FindDeclaration(string directory, string marker) =>
        !Directory.Exists(directory)
            ? null
            : Directory.GetFiles(directory, "*.owner")
                       .FirstOrDefault(file => File.ReadAllText(file)
                                                  .Contains(marker, StringComparison.OrdinalIgnoreCase));

}
