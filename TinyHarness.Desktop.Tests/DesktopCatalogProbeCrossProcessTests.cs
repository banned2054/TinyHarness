using IndexProbeProcess = TinyHarness.Tests.IndexProbeProcess;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         以真实子进程（TinyHarness.IndexProbe 的 catalog 模式）作为另一进程写目录册：窗口侧一次
///         CheckProjectCatalogAsync 即发现新建与改名并保持组实例复用。
///     </para>
///     <para>
///         Uses a real child process (TinyHarness.IndexProbe catalog modes) as the other process writing the
///         catalog: one CheckProjectCatalogAsync discovers the probe's create and rename and keeps reusing group
///         instances.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         探针可执行文件先复制到 %TEMP% 隔离目录再启动，避免直接运行仓库内构建产物；
///         夹具仅位于 %TEMP%，不触碰真实用户数据。
///     </para>
///     <para>
///         The probe executable is copied into an isolated %TEMP% directory before launch rather than run from the
///         repository build output; fixtures live only under %TEMP% and never touch real user data.
///     </para>
/// </remarks>
[TestFixture]
public sealed class DesktopCatalogProbeCrossProcessTests
{
    private static readonly SessionModelIdentity Identity =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    /// <summary>
    ///     <para>探针子进程创建项目后，一次同步检查发现该项目并正确投影。</para>
    ///     <para>
    ///         After the probe child process creates a project, one sync check discovers it and projects it
    ///         correctly.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ProbeCreatedProjectIsDiscoveredByOneSyncCheck()
    {
        var             fixture = await CatalogProbeFixture.CreateAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        Assert.That(model.Projects, Is.Empty, "前置：空 store 初始化后无项目组。");

        var (exit, output) = await IndexProbeProcess.RunAsync(fixture.Root, "catalog-create", fixture.Store, fixture.Workspace);
        Assert.That(exit, Is.EqualTo(0), output);
        Assert.That(output, Does.Contain("created="), "探针必须报告创建结果。");

        await model.CheckProjectCatalogAsync(CancellationToken.None);

        var group = model.Projects.Single(item => item.Project is not null);
        Assert.That(ProjectRoots.AreEqual(group.Root, fixture.Workspace), Is.True,
                    "窗口必须发现探针创建的项目。");
        Assert.That(group.Name, Is.EqualTo(ProjectRoots.DefaultDisplayName(ProjectRoots.Normalize(fixture.Workspace))),
                    "组名必须与探针写入的目录册一致。");
        Assert.That(model.SidebarRows.OfType<ProjectViewModel>().ToArray(), Has.Length.EqualTo(1),
                    "不得产生重复组。");
    }

    /// <summary>
    ///     <para>探针子进程改名后，一次同步检查更新组名且复用原分组实例。</para>
    ///     <para>
    ///         After the probe child process renames, one sync check updates the group name and reuses the original
    ///         group instance.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ProbeRenameIsAppliedByOneSyncCheckWithReusedInstance()
    {
        var             fixture = await CatalogProbeFixture.CreateAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();

        var (exit, output) = await IndexProbeProcess.RunAsync(fixture.Root, "catalog-create", fixture.Store, fixture.Workspace);
        Assert.That(exit, Is.EqualTo(0), output);
        await model.CheckProjectCatalogAsync(CancellationToken.None);
        var group     = model.Projects.Single(item => item.CanEdit);
        var projectId = group.Project!.Id;

        var (renameExit, renameOutput) =
            await IndexProbeProcess.RunAsync(fixture.Root, "catalog-rename", fixture.Store, projectId, "探针改名项目");
        Assert.That(renameExit, Is.EqualTo(0), renameOutput);

        await model.CheckProjectCatalogAsync(CancellationToken.None);

        Assert.That(model.Projects.Single(item => item.Key == group.Key), Is.SameAs(group),
                    "跨进程改名仍必须复用原分组实例。");
        Assert.That(group.Name, Is.EqualTo("探针改名项目"), "组名必须跟随探针写入的目录册。");
    }

    private sealed class CatalogProbeFixture
    {
        public required string      Root        { get; init; }
        public required string      Workspace   { get; init; }
        public required string      Store       { get; init; }
        public required string      Config      { get; init; }
        public          Credentials Credentials { get; } = new();
        public          int         Models      { get; private set; }

        public MainWindowViewModel Window() => new(new DesktopSessionFactory((_, _) =>
        {
            Models++;
            return new Model();
        }, Credentials, Config), Config, action =>
        {
            action();
            return ValueTask.CompletedTask;
        }) { UseLegacyStoreForTests = true };

        public static async Task<CatalogProbeFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "tinyharness-catalog-probe-" + Guid.NewGuid().ToString("N"));
            var fixture = new CatalogProbeFixture
            {
                Root      = root,
                Workspace = Path.Combine(root, "work-a"),
                Store     = Path.Combine(root, "sessions"),
                Config    = Path.Combine(root, "user.json")
            };
            Directory.CreateDirectory(fixture.Workspace);
            Directory.CreateDirectory(fixture.Store);
            await UserConfigStore.SaveAsync(fixture.Config, new UserConfig
            {
                DefaultProfile = "offline", Profiles =
                [
                    new UserProfile
                    {
                        Name         = "offline", Endpoint = Identity.Endpoint, ApiKeyCredentialTarget = "fixture",
                        DefaultModel = "offline",
                        Models       = [new UserProfileModel { Id = "offline", ContextWindowTokens = 128_000 }]
                    }
                ],
                Settings = new UserConfigSettings { SessionStoreDirectory = fixture.Store }
            }, CancellationToken.None);
            return fixture;
        }
    }

    private sealed class Credentials : ICredentialStore
    {
        public bool IsSupported => true;

        public string? Read(string targetName) => "offline-fixture-key";

        public void Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool Delete(string targetName) => throw new NotSupportedException();
    }

    private sealed class Model : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
                                                                     [EnumeratorCancellation]
                                                                     CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new ChatStreamEvent
                { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "offline answer" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }
}
