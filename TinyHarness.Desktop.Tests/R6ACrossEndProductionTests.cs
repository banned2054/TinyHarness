using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>验证 R6-A Part 2：CLI（真实子进程）与 Desktop 生产入口接管 SQLite v3、跨端互通、零旧文件 I/O、跨进程锁与 S1/S2/S8/S9 门控。</para>
///     <para>Verifies R6-A Part 2: CLI (real child process) and Desktop production entry points on SQLite v3, cross-end interop, zero legacy I/O, cross-process locking, and S1/S2/S8/S9 gates.</para>
/// </summary>
[Platform("Win")]
[NonParallelizable]
public sealed class R6ACrossEndProductionTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII=");

    [Test]
    public async Task DesktopAndCliAlternateCreateReopenContinueDeleteAndEnforceZeroLegacyIo()
    {
        using var fixture = new CrossEndFixture();
        var model = new ScriptedChatClient("reply-from-model", inputTokens : 12, outputTokens : 7);
        var factory = fixture.CreateFactory(model);

        // 1. Desktop 生产入口创建会话 A（全新空目录自动原子初始化为合法 S7）。
        string sessionAId;
        await using (var createdA = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Workspace, ProfileName : "chat-profile", ModelId : "chat-model"),
            _ => ValueTask.CompletedTask, null, CancellationToken.None))
        {
            sessionAId = createdA.Id;
            var turn1 = await createdA.Host.SubmitTurnAsync("hello from desktop", CancellationToken.None);
            Assert.That(turn1.Result?.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(turn1.Result?.InputTokens, Is.EqualTo(12));
            Assert.That(turn1.Result?.OutputTokens, Is.EqualTo(7));
        }

        AssertZeroLegacyFiles(fixture.Store);

        // 2. 真实 CLI 子进程读取 Desktop 创建的会话 A（list & show）。
        var cliList1 = await fixture.RunCliAsync("session", "list");
        Assert.That(cliList1.ExitCode, Is.Zero, cliList1.Stderr);
        Assert.That(cliList1.Stdout, Does.Contain(sessionAId));
        Assert.That(cliList1.Stdout, Does.Contain("turns 1"));

        var cliShowA = await fixture.RunCliAsync("session", "show", sessionAId);
        Assert.That(cliShowA.ExitCode, Is.Zero, cliShowA.Stderr);
        Assert.That(cliShowA.Stdout, Does.Contain("format          : sqlite-v3"));
        Assert.That(cliShowA.Stdout, Does.Contain("hello from desktop"));

        // 3. Desktop 重开会话 A 并续聊，同时验证跨实例同会话独占执行锁拒绝并发打开。
        await using (var reopenedA = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Workspace, SessionId : sessionAId),
            _ => ValueTask.CompletedTask, null, CancellationToken.None))
        {
            var lockEx = await Assert.ThrowsAsync<SessionStoreException>(() => factory.OpenAsync(
                new DesktopSessionRequest(fixture.Workspace, SessionId : sessionAId),
                _ => ValueTask.CompletedTask, null, CancellationToken.None));
            Assert.That(lockEx!.Message, Does.Contain("already open").IgnoreCase);

            var turn2 = await reopenedA.Host.SubmitTurnAsync("continue from desktop", CancellationToken.None);
            Assert.That(turn2.Result?.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(reopenedA.Host.Session.Turns, Has.Count.EqualTo(2));
        }

        // 4. Desktop 创建会话 B（Responses 协议）。
        string sessionBId;
        await using (var createdB = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Workspace, ProfileName : "responses-profile", ModelId : "resp-model"),
            _ => ValueTask.CompletedTask, null, CancellationToken.None))
        {
            sessionBId = createdB.Id;
            var turnB = await createdB.Host.SubmitTurnAsync("hello responses", CancellationToken.None);
            Assert.That(turnB.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        }

        // 5. Desktop ViewModel 读取 A/B、置顶 A、删除 B；CLI list/show 不可见 B 且不可续聊 B。
        var vm = new MainWindowViewModel(
            factory, fixture.UserConfigPath,
            action => { action(); return ValueTask.CompletedTask; });
        try
        {
            await vm.InitializeAsync();
            Assert.That(vm.Sessions.Select(s => s.Id), Is.EquivalentTo(new[] { sessionAId, sessionBId }), vm.Notice);
            var rowA = vm.Sessions.Single(s => s.Id == sessionAId);
            vm.ToggleSessionPinCommand.Execute(rowA);
            await WaitUntilAsync(() => rowA.IsPinned || vm.Notice.Contains("失败"), "pin A");
            Assert.That(rowA.IsPinned, Is.True, vm.Notice);

            await SessionContentDeletion.DeleteAsync(
                fixture.Store, sessionBId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None);

            var cliList2 = await fixture.RunCliAsync("session", "list");
            Assert.That(cliList2.ExitCode, Is.Zero, cliList2.Stderr);
            Assert.That(cliList2.Stdout, Does.Contain(sessionAId));
            Assert.That(cliList2.Stdout, Does.Contain("turns 2"));
            Assert.That(cliList2.Stdout, Does.Not.Contain(sessionBId));

            var cliShowB = await fixture.RunCliAsync("session", "show", sessionBId);
            Assert.That(cliShowB.ExitCode, Is.EqualTo(1));

            var resumeBEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => factory.OpenAsync(
                new DesktopSessionRequest(fixture.Workspace, SessionId : sessionBId),
                _ => ValueTask.CompletedTask, null, CancellationToken.None));
            Assert.That(resumeBEx!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));

            AssertZeroLegacyFiles(fixture.Store);
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [Test]
    public async Task SameTimestampKeysetPaginationImageAttachmentAndHistoryWindowWorkOnV3()
    {
        using var fixture = new CrossEndFixture();
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(fixture.Store, CancellationToken.None);
        var fixedActivity = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var expectedIds = new List<string>();
        await using (var store = new SessionContentIncrementalStore(runtime.Database))
        {
            for (var i = 0; i < 4; i++)
            {
                var sid = Guid.NewGuid().ToString("N");
                expectedIds.Add(sid);
                await store.CreateSessionAsync(sid, fixture.Workspace, "gpt-test", fixedActivity, CancellationToken.None);
            }

            // 写入一条带图片附件的新会话（经真实宿主提交并落盘 session_attachment）。
            var imgSessionId = Guid.NewGuid().ToString("N");
            expectedIds.Add(imgSessionId);
            using (var host = new ChatSessionHost(
                fixture.Workspace,
                new SessionModelIdentity("gpt-test", "https://example.invalid/v1", ChatApiKind.ChatCompletions),
                new AgentOptions { Model = "gpt-test", MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 },
                new ScriptedChatClient("1px png"),
                new TinyHarness.Core.Services.Tools.ToolRegistry([]),
                "sys",
                sessionWriterFactory : id => SessionContentIsolatedRuntime.CreateLockedWriter(store, id)))
            {
                imgSessionId = host.Session.Id;
                expectedIds[^1] = imgSessionId;
                var attachmentId = Guid.NewGuid();
                var sha = Convert.ToHexStringLower(SHA256.HashData(OnePixelPng));
                var attachment = new UserImageAttachment(attachmentId, 1, "image/png", OnePixelPng.Length, sha, 1, 1);
                var image = new PreparedUserImageInput(
                    new UserImageInput(Guid.NewGuid(),
                                       [UserInputPart.FromText("describe image"), UserInputPart.FromImage(attachmentId)],
                                       [attachment]),
                    ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty.Add(attachmentId, [.. OnePixelPng]));
                await host.ChangeModelAsync(
                    new SessionModelBinding(host.Session.Model, new ScriptedChatClient("1px png"),
                                            new ContextOptions { ContextWindowTokens = 64_000 },
                                            null, "chat-profile|cred:tinyharness-r6a-cred", "chat-profile",
                                            null, false, null, null)
                    {
                        SupportsImageInput = true
                    },
                    CancellationToken.None);
                var run = await host.SubmitTurnAsync(image, CancellationToken.None);
                Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
                var readBack = await new SessionContentAttachmentStore(runtime.Database)
                    .ReadVerifiedAsync(imgSessionId, attachmentId.ToString("N"), CancellationToken.None);
                Assert.That(readBack, Is.EqualTo(OnePixelPng));
            }

            // 强制全部会话共享同一活跃时间戳，验证键集分页无重无漏。
            ExecuteSql(fixture.Store, $"UPDATE session SET last_activity_utc = {fixedActivity};");
            await store.CheckpointTruncateAsync(CancellationToken.None);
        }

        var collected = new List<string>();
        await using (var conn = await runtime.Database.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var tx = conn.BeginTransaction(deferred : true);
            SessionContentSessionListCursor? cursor = null;
            do
            {
                var page = SessionContentQueryStore.ListSessions(conn, tx, 2, cursor);
                collected.AddRange(page.Items.Select(x => x.SessionId));
                cursor = page.NextCursor;
            } while (cursor is not null);
        }

        Assert.That(collected, Is.EqualTo(expectedIds.OrderBy(id => id, StringComparer.Ordinal).ToArray()));

        var catalog = await SessionHistoryCatalog.OpenContentAsync(runtime.Database, expectedIds[^1], CancellationToken.None);
        var window = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryPagingLimits.MaxPageBytes),
            CancellationToken.None);
        Assert.That(window.Items, Is.Not.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task OpenFailureBlocksRefreshAndStartupWithoutLegacyAccess(bool denied)
    {
        using var fixture = new CrossEndFixture();
        var factory = fixture.CreateFactory(new ScriptedChatClient("ok"));
        await using (var created = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Workspace, ProfileName : "chat-profile", ModelId : "chat-model"),
            _ => ValueTask.CompletedTask, null, CancellationToken.None))
            await created.Host.SubmitTurnAsync("existing", CancellationToken.None);

        var failed = false;
        var legacy = 0;
        await using var vm = new MainWindowViewModel(factory, fixture.UserConfigPath,
            action => { action(); return ValueTask.CompletedTask; })
        {
            BeforeRuntimeOpenForTests = () =>
            {
                if (!failed) return;
                if (denied) throw new UnauthorizedAccessException("open denied");
                throw new IOException("open failed");
            },
            LegacyOrganizationAccessForTests = () => legacy++
        };
        await vm.InitializeAsync();
        Assert.That(vm.Sessions, Has.Count.EqualTo(1));
        failed = true;
        await vm.RefreshAsync();
        Assert.That(vm.RuntimeForStore(fixture.Store), Is.Null);
        Assert.That(vm.IsStoreBlockedForWrite(fixture.Store), Is.True);
        await vm.StartAsync();
        Assert.That(vm.RuntimeForStore(fixture.Store), Is.Null);
        Assert.That(vm.IsStoreBlockedForWrite(fixture.Store), Is.True);
        Assert.That(legacy, Is.Zero);
    }

    [Test]
    public async Task V3StartupRecoversInterruptedDeletionAndRestoresManualSidebarOrder()
    {
        using var fixture = new CrossEndFixture();
        var factory = fixture.CreateFactory(new ScriptedChatClient("ok"));
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            await using var created = await factory.OpenAsync(
                new DesktopSessionRequest(fixture.Workspace, ProfileName : "chat-profile", ModelId : "chat-model"),
                _ => ValueTask.CompletedTask, null, CancellationToken.None);
            await created.Host.SubmitTurnAsync($"question {i}", CancellationToken.None);
            ids.Add(created.Id);
        }
        var db = await DesktopSessionHistory.DatabaseAsync(fixture.Store);
        await SessionStoreRuntimeOrganization.MutateOrganizationStateAsync(db,
            state => state with { ManualSessionOrder = ids.ToArray(), ArchivedSessionIds = [ids[2]] },
            CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => SessionContentDeletion.DeleteProductionAsync(
            db, ids[2], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None, point =>
            {
                if (point == "after-pending") throw new IOException("interrupted");
            }));

        await using var vm = new MainWindowViewModel(factory, fixture.UserConfigPath,
            action => { action(); return ValueTask.CompletedTask; });
        await vm.InitializeAsync();
        vm.SelectSessionSidebarModeCommand.Execute(null);
        Assert.That(vm.SidebarRows.OfType<SessionViewModel>().Select(row => row.Id), Is.EqualTo(ids.Take(2)));
        await using var connection = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT state FROM session_tombstone WHERE session_id=$id";
        cmd.Parameters.AddWithValue("$id", ids[2]);
        Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo("deleted"));
        var saved = await SessionStoreRuntimeOrganization.LoadOrganizationStateAsync(db, CancellationToken.None);
        Assert.That(saved.ManualSessionOrder, Is.EqualTo(ids.Take(2)));
        Assert.That(saved.ArchivedSessionIds, Is.Empty);
    }

    [Test]
    public async Task OrphanSidecarShowsDiagnosticOnlyInMigrationDetails()
    {
        using var fixture = new CrossEndFixture();
        Directory.CreateDirectory(fixture.Store);
        await File.WriteAllTextAsync(Path.Combine(fixture.Store, SessionStoreMigration.LeaseFileName), "");
        await File.WriteAllTextAsync(Path.Combine(fixture.Store, "session-store.db-wal"), "orphan");
        var before = SnapshotDirectory(fixture.Store);
        await using var vm = new MainWindowViewModel(
            fixture.CreateFactory(new ScriptedChatClient("unused")), fixture.UserConfigPath,
            action => { action(); return ValueTask.CompletedTask; });
        await vm.InitializeAsync();
        Assert.That(vm.IsMigrationOpen, Is.True);
        Assert.That(vm.Notice, Does.Not.Contain("MigrationDiagnostic"));
        Assert.That(vm.Maintenance.Message, Does.Contain("InconsistentMigrationState"));
        Assert.That(vm.Maintenance.Message, Does.Contain("DatabaseSidecar"));
        Assert.That(vm.Maintenance.Guidance, Does.Contain("退出其他"));
        Assert.That(vm.Maintenance.Upgrade.CanExecute(null), Is.False);
        Assert.That(SnapshotDirectory(fixture.Store), Is.EqualTo(before));
    }

    [Test]
    public async Task LegacyS1DirectoryRefusesAllEntriesAndPreservesEveryByte()
    {
        using var fixture = new CrossEndFixture();
        Directory.CreateDirectory(fixture.Store);
        var fakeLog = Path.Combine(fixture.Store, $"{Guid.NewGuid():N}{SessionLogFormat.LogFileSuffix}");
        await File.WriteAllTextAsync(fakeLog, "{\"format\":\"legacy\"}\n");
        await File.WriteAllTextAsync(Path.Combine(fixture.Store, "projects.json"), "{\"schema\":1,\"projects\":[]}");
        var before = SnapshotDirectory(fixture.Store);

        var vm = new MainWindowViewModel(
            fixture.CreateFactory(new ScriptedChatClient("unused")), fixture.UserConfigPath,
            action => { action(); return ValueTask.CompletedTask; });
        try
        {
            await vm.InitializeAsync();
            Assert.That(vm.IsMigrationOpen, Is.True);
            Assert.That(vm.Notice, Does.Not.Contain("Migration required"));
            Assert.That(vm.Maintenance.Message, Does.Contain("Migration required"));
            Assert.That(vm.Maintenance.Summary, Does.Contain("1 个会话"));
            Assert.That(vm.Maintenance.Upgrade.CanExecute(null), Is.False);
            Assert.That(vm.Sessions, Is.Empty);

            var cliList = await fixture.RunCliAsync("session", "list");
            Assert.That(cliList.ExitCode, Is.EqualTo(1));
            Assert.That(cliList.Stderr, Does.Contain("Migration required"));

            var openEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => fixture.CreateFactory(
                new ScriptedChatClient("unused")).OpenAsync(
                new DesktopSessionRequest(fixture.Workspace),
                _ => ValueTask.CompletedTask, null, CancellationToken.None));
            Assert.That(openEx!.Message, Does.Contain("Migration required"));
            Assert.That(SnapshotDirectory(fixture.Store), Is.EqualTo(before));
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [Test]
    public async Task S8DriftAllowsReadOnlyBrowseAndBlocksEveryWrite()
    {
        using var fixture = new CrossEndFixture();
        var model = new ScriptedChatClient("s8-reply");
        var factory = fixture.CreateFactory(model);
        string sessionId;
        await using (var created = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Workspace, ProfileName : "chat-profile", ModelId : "chat-model"),
            _ => ValueTask.CompletedTask, null, CancellationToken.None))
        {
            sessionId = created.Id;
            await created.Host.SubmitTurnAsync("before drift", CancellationToken.None);
        }

        // 引入旧根文件触发 S8 漂移。
        var dbPath = Path.Combine(fixture.Store, SessionStoreDatabase.DatabaseFileName);
        var dbHashBefore = Sha256File(dbPath);
        await File.WriteAllTextAsync(Path.Combine(fixture.Store, "sidebar-preferences.json"), "{}");

        // CLI list/show 只读可用并输出漂移报警。
        var cliList = await fixture.RunCliAsync("session", "list");
        Assert.That(cliList.ExitCode, Is.Zero, cliList.Stderr);
        Assert.That(cliList.Stdout, Does.Contain(sessionId));
        Assert.That(cliList.Stderr, Does.Contain(SessionContentAccess.LegacyDriftWarning));

        var cliShow = await fixture.RunCliAsync("session", "show", sessionId);
        Assert.That(cliShow.ExitCode, Is.Zero, cliShow.Stderr);
        Assert.That(cliShow.Stdout, Does.Contain("before drift"));
        Assert.That(cliShow.Stderr, Does.Contain(SessionContentAccess.LegacyDriftWarning));

        // Desktop 初始化报警只读，并拒绝新建/续聊/删除写入。
        var vm = new MainWindowViewModel(factory, fixture.UserConfigPath,
            action => { action(); return ValueTask.CompletedTask; });
        try
        {
            await vm.InitializeAsync();
            Assert.That(vm.Notice, Does.Contain(SessionContentAccess.LegacyDriftWarning));
            Assert.That(vm.Sessions.Select(s => s.Id), Is.EqualTo(new[] { sessionId }));

            var createEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => factory.OpenAsync(
                new DesktopSessionRequest(fixture.Workspace, ProfileName : "chat-profile", ModelId : "chat-model"),
                _ => ValueTask.CompletedTask, null, CancellationToken.None));
            Assert.That(createEx!.Category, Is.EqualTo(SessionContentErrorCategory.ReadOnly));

            var resumeEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => factory.OpenAsync(
                new DesktopSessionRequest(fixture.Workspace, SessionId : sessionId),
                _ => ValueTask.CompletedTask, null, CancellationToken.None));
            Assert.That(resumeEx!.Category, Is.EqualTo(SessionContentErrorCategory.ReadOnly));

            var deleteEx = await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentDeletion.DeleteAsync(
                fixture.Store, sessionId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None));
            Assert.That(deleteEx!.Category, Is.EqualTo(SessionContentErrorCategory.ReadOnly));
        }
        finally
        {
            await vm.DisposeAsync();
        }

        Assert.That(Sha256File(dbPath), Is.EqualTo(dbHashBefore));
    }

    [Test]
    public async Task RealCliCreateContinueDesktopDeleteCommandCrossProcessLockAndUsageCompaction()
    {
        using var server = new LoopbackChatCompletionsServer("cli-created-reply");
        using var fixture = new CrossEndFixture(endpointOverride : server.BaseUrl);
        var model = new ScriptedChatClient("desktop-reply", inputTokens : 33, outputTokens : 11);
        var factory = fixture.CreateFactory(model);

        // 1. 真实 CLI 子进程通过本地 loopback 服务创建会话并续聊，验证零旧文件落盘与用量入库。
        var cliRun1 = await fixture.RunCliAsync("run", "hello from real cli");
        Assert.That(cliRun1.ExitCode, Is.Zero, cliRun1.Stderr + "\n" + cliRun1.Stdout);
        AssertZeroLegacyFiles(fixture.Store);

        string cliSessionId;
        var openedRuntime = await SessionStoreRuntime.OpenExistingAsync(fixture.Store, CancellationToken.None);
        await using (var conn = await openedRuntime.Database.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT session_id FROM session LIMIT 1;";
            cliSessionId = (string)(await cmd.ExecuteScalarAsync())!;
        }

        var cliRun2 = await fixture.RunCliWithStdinAsync("second cli turn\n/exit\n", "chat", "--session", cliSessionId);
        Assert.That(cliRun2.ExitCode, Is.Zero, cliRun2.Stderr + "\n" + cliRun2.Stdout);

        // 2. 跨进程同会话锁冲突：独立子进程独占持有 {cliSessionId}.lock 时 Desktop 拒绝打开。
        var lockPath = Path.Combine(fixture.Store, cliSessionId + ".lock");
        using (var holder = StartLockHolderProcess(lockPath))
        {
            try
            {
                var ready = await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                if (!string.Equals(ready, "LOCKED", StringComparison.Ordinal))
                    Assert.Fail($"Lock holder failed: {await holder.StandardError.ReadToEndAsync()}");

                var lockEx = await Assert.ThrowsAsync<SessionStoreException>(() => factory.OpenAsync(
                    new DesktopSessionRequest(fixture.Workspace, SessionId : cliSessionId),
                    _ => ValueTask.CompletedTask, null, CancellationToken.None));
                Assert.That(lockEx!.Message, Does.Contain("already open").IgnoreCase);
                var blocked = await fixture.RunCliWithStdinAsync("must not persist\n/exit\n", "chat", "--session", cliSessionId);
                Assert.That(blocked.ExitCode, Is.Not.Zero);
                Assert.That(blocked.Stderr + blocked.Stdout, Does.Contain("already open").IgnoreCase);
            }
            finally
            {
                if (!holder.HasExited)
                {
                    await holder.StandardInput.WriteLineAsync("release");
                    await holder.StandardInput.FlushAsync();
                    if (!holder.WaitForExit(5000)) holder.Kill(entireProcessTree : true);
                    await holder.WaitForExitAsync();
                }
            }
        }

        // 3. Desktop 重开 CLI 创建的会话并续聊，验证压缩检查点与用量记账写入 SQLite v3。
        var priorKey = Environment.GetEnvironmentVariable("TINYHARNESS_R6A_KEY");
        Environment.SetEnvironmentVariable("TINYHARNESS_R6A_KEY", "offline-synthetic-key");
        try
        {
            await using (var reopened = await factory.OpenAsync(
                new DesktopSessionRequest(fixture.Workspace, SessionId : cliSessionId,
                                          ProfileName : "chat-profile", ModelId : "chat-model"),
                _ => ValueTask.CompletedTask, null, CancellationToken.None))
            {
                Assert.That(reopened.Host.Session.Turns, Has.Count.EqualTo(2));
                await reopened.ChangeModelAsync("chat-profile", "chat-model", null,
                                                reopened.Host.Session.ModelSelection!.Revision);
                var turn3 = await reopened.Host.SubmitTurnAsync("desktop turn with usage", CancellationToken.None);
                Assert.That(turn3.Result?.Status, Is.EqualTo(AgentStatus.Completed));
                Assert.That(turn3.Result?.InputTokens, Is.EqualTo(33));
                Assert.That(turn3.Result?.OutputTokens, Is.EqualTo(11));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TINYHARNESS_R6A_KEY", priorKey);
        }

        // 验证 CLI 互读最新 3 轮及用量。
        var cliShow = await fixture.RunCliAsync("session", "show", cliSessionId);
        Assert.That(cliShow.ExitCode, Is.Zero, cliShow.Stderr);
        Assert.That(cliShow.Stdout, Does.Contain("turns           : 3"));
        Assert.That(cliShow.Stdout, Does.Contain("33 in / 11 out"));

        await using (var db = await openedRuntime.Database.OpenVerifiedV3ConnectionAsync(default))
        {
            using var request = db.CreateCommand();
            request.CommandText = """
                SELECT COUNT(*) FROM model_request WHERE session_id=$id AND request_kind='primary'
                AND raw_input_tokens=33 AND raw_output_tokens=11
                """;
            request.Parameters.AddWithValue("$id", cliSessionId);
            Assert.That(await request.ExecuteScalarAsync(), Is.EqualTo(1L));
        }

        // 4. 经 Desktop 真实归档与删除命令（MainWindowViewModel.SessionDeletion）删除，验证墓碑与防复活。
        var vm = new MainWindowViewModel(factory, fixture.UserConfigPath,
            action => { action(); return ValueTask.CompletedTask; });
        try
        {
            await vm.InitializeAsync();
            var row = vm.Sessions.Single(s => s.Id == cliSessionId);
            vm.ToggleSessionArchiveCommand.Execute(row);
            await WaitUntilAsync(() => row.IsArchived || vm.Notice.Contains("失败"), "archive cli session");
            Assert.That(row.IsArchived, Is.True, vm.Notice);

            vm.ToggleArchiveViewCommand.Execute(null);
            vm.OpenSessionDeletionCommand.Execute(row);
            Assert.That(vm.IsSessionDeletionOpen, Is.True);
            vm.ConfirmSessionDeletionCommand.Execute(null);
            await WaitUntilAsync(() => !vm.IsSessionDeletionRunning && vm.Sessions.All(s => s.Id != cliSessionId),
                                 "delete cli session via command");
        }
        finally
        {
            await vm.DisposeAsync();
        }

        // 确认墓碑持久化、CLI list/show 不可见且不可续聊、零旧文件落盘。
        await using (var conn = await openedRuntime.Database.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT state FROM session_tombstone WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", cliSessionId);
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo("deleted"));
        }

        var listAfterDelete = await fixture.RunCliAsync("session", "list");
        Assert.That(listAfterDelete.ExitCode, Is.Zero, listAfterDelete.Stderr);
        Assert.That(listAfterDelete.Stdout, Does.Not.Contain(cliSessionId));

        var resumeDeleted = await Assert.ThrowsAsync<SessionContentStoreException>(() => factory.OpenAsync(
            new DesktopSessionRequest(fixture.Workspace, SessionId : cliSessionId),
            _ => ValueTask.CompletedTask, null, CancellationToken.None));
        Assert.That(resumeDeleted!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
        AssertZeroLegacyFiles(fixture.Store);
    }

    [Test]
    public async Task ApprovedPatchRunsOnceAndReopenDoesNotReplayIt()
    {
        using var fixture = new CrossEndFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Workspace, ".git"));
        var target = Path.Combine(fixture.Workspace, ".git", "probe.txt");
        var client = new ScriptedChatClient("patched") { Patch = true };
        var factory = fixture.CreateFactory(client);
        var approval = new TaskCompletionSource<DesktopApproval>(TaskCreationOptions.RunContinuationsAsynchronously);
        string id;
        await using (var session = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Workspace) { PermissionMode = SessionApprovalMode.HumanApproval },
            _ => ValueTask.CompletedTask, pending =>
            {
                if (pending is not null) approval.TrySetResult(pending);
                return ValueTask.CompletedTask;
            }, default))
        {
            id = session.Id;
            var submission = session.SubmitAsync("apply patch");
            var prompt = await approval.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.That(prompt.TargetPaths, Does.Contain(target));
            Assert.That(File.Exists(target), Is.False);
            Assert.That(session.Approvals.Respond(prompt.Id, ApprovalResolution.Granted(GrantScope.SingleOperation)), Is.True);
            var run = await submission.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            Assert.That(run.Result?.ToolExecutions, Is.EqualTo(1));
            Assert.That((await File.ReadAllTextAsync(target)).Trim(), Is.EqualTo("approved"));
        }

        await File.WriteAllTextAsync(target, "after");
        var cli = await fixture.RunCliAsync("session", "show", id);
        Assert.That(cli.ExitCode, Is.Zero, cli.Stderr);
        await using var reopened = await factory.OpenAsync(new DesktopSessionRequest(fixture.Workspace, SessionId : id),
                                                           _ => ValueTask.CompletedTask, null, default);
        Assert.That(reopened.Host.InspectionPending, Is.False);
        Assert.That(await File.ReadAllTextAsync(target), Is.EqualTo("after"));
        var window = await DesktopSessionHistory.WindowAsync(fixture.Store, id, default);
        var tool = window.Items.Single(item => item.Kind == SessionHistoryKind.Tool);
        Assert.That(tool.ToolName, Is.EqualTo("apply_patch"));
        Assert.That(tool.Succeeded, Is.True);
        Assert.That(tool.Approval, Is.Not.Empty);
    }

    [Test]
    public async Task CompactionCheckpointAndRequestUsageSurviveReopen()
    {
        using var fixture = new CrossEndFixture();
        var database = await DesktopSessionHistory.DatabaseAsync(fixture.Store);
        var options = new AgentOptions
        {
            Model = "chat-model", MaxAgentSteps = 8, DefaultToolTimeoutSeconds = 30,
            Context = new ContextOptions
            {
                ContextWindowTokens = 3000, ReservedOutputTokens = 200, CompactionThresholdTokens = 900,
                SummaryTokens = 200, RetainedUserMessageTokens = 200
            }
        };
        string id;
        await using (var store = new SessionContentIncrementalStore(database))
        using (var host = new ChatSessionHost(fixture.Workspace,
            new SessionModelIdentity("chat-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions),
            options, new ScriptedChatClient("summary", 17, 3) { LongFirstReply = true },
            new TinyHarness.Core.Services.Tools.ToolRegistry([]), "system",
            sessionWriterFactory : sid => SessionContentIsolatedRuntime.CreateLockedWriter(store, sid)))
        {
            id = host.Session.Id;
            for (var i = 0; i < 5; i++)
            {
                var turn = await host.SubmitTurnAsync("turn " + i, default);
                Assert.That(turn.Result?.Status, Is.EqualTo(AgentStatus.Completed), turn.Result?.Error);
            }
        }

        var saved = await DesktopSessionHistory.ReadAsync(fixture.Store, id, default);
        Assert.That(saved.Conversation!.State?.Summary, Does.Contain("summary"));
        var cli = await fixture.RunCliAsync("session", "show", id);
        Assert.That(cli.ExitCode, Is.Zero, cli.Stderr);
        await using var connection = await database.OpenVerifiedV3ConnectionAsync(default);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM model_request WHERE session_id=$id AND request_kind='compaction'
            AND raw_input_tokens=17 AND raw_output_tokens=3
            """;
        command.Parameters.AddWithValue("$id", id);
        Assert.That(await command.ExecuteScalarAsync(), Is.GreaterThan(0L));
    }

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task MigratedLegacySessionWithoutModelSelectionMatchesRealProviderAndPreservesInitialModel(
        ChatApiKind protocol)
    {
        using var fixture = new CrossEndFixture();
        var backupRoot = Path.Combine(fixture.Root, "backup");
        Directory.CreateDirectory(backupRoot);
        var expectedProfile = protocol == ChatApiKind.Responses ? "responses-profile" : "chat-profile";
        var expectedModelId = protocol == ChatApiKind.Responses ? "resp-model" : "chat-model";
        var switchedProfile = protocol == ChatApiKind.Responses ? "chat-profile" : "responses-profile";
        var switchedModelId = protocol == ChatApiKind.Responses ? "chat-model" : "resp-model";
        var initialModel    = new SessionModelIdentity(expectedModelId, "https://example.invalid/v1", protocol);
        var sessionId       = Guid.NewGuid().ToString("N");
        var now             = new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);

        // 构造无 model-selection 记录的真实旧 JSONL 会话（S1），经正式保全 + 导入 + 切换链路迁至 S7。
        Directory.CreateDirectory(fixture.Store);
        var legacySession = new ChatSession(sessionId, fixture.Workspace, initialModel, now);
        var legacyContext = new ConversationContext(new ContextOptions { ContextWindowTokens = 64_000 });
        legacyContext.Append(ChatMessage.System("system"));
        var turn = new SessionTurn(Guid.NewGuid().ToString("N"), "legacy hello", now.AddSeconds(1));
        var run  = new SessionRun(Guid.NewGuid().ToString("N"), sessionId, turn.Id, now.AddSeconds(2));
        legacySession.AddTurn(turn);
        turn.AddRun(run);
        legacyContext.Append(ChatMessage.User(turn.UserInput));
        legacyContext.Append(ChatMessage.Assistant("legacy reply"));
        run.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "legacy reply", Steps = 1 }, now.AddSeconds(3));

        await new LegacyJsonlFixture(fixture.Store, sessionId)
            .CommitAsync(legacySession, legacyContext, CancellationToken.None);

        File.WriteAllText(Path.Combine(fixture.Store, SessionStoreMigration.LeaseFileName), "");
        File.WriteAllText(Path.Combine(fixture.Store, sessionId + ".lock"), "");
        await SessionLegacyPreservation.CreateAsync(fixture.Store, backupRoot, CancellationToken.None);
        await SessionContentMigrationImporter.ImportAsync(fixture.Store, CancellationToken.None, backupRoot);
        await SessionContentCutover.SwitchAsync(fixture.Store, CancellationToken.None);

        // 验证 FindTarget 直接按初始模型身份唯一匹配到真实提供方。
        var user = await UserConfigStore.LoadAsync(fixture.UserConfigPath, CancellationToken.None);
        var runtime = await SessionStoreRuntime.OpenExistingAsync(fixture.Store, CancellationToken.None);
        var persisted = await SessionContentIsolatedRuntime.ReadPersistedSessionAsync(runtime.Database, sessionId, CancellationToken.None);
        Assert.That(persisted.Model, Is.EqualTo(initialModel));
        Assert.That(persisted.ModelSelections, Is.Empty);
        var target = DesktopSessionFactory.FindTarget(user, persisted.ModelSelection, persisted.Model!);
        Assert.That(target, Is.Not.Null);
        Assert.That(target!.Value.Profile.Name, Is.EqualTo(expectedProfile));
        Assert.That(target.Value.Model.Id, Is.EqualTo(expectedModelId));

        // 经 DesktopSessionFactory 正式打开链验证自动绑定真实提供方，且切换模型后重开仍保留初始模型身份。
        var factory = fixture.CreateFactory(new ScriptedChatClient("after-switch"));
        await using (var opened = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Workspace, SessionId : sessionId),
            _ => ValueTask.CompletedTask, null, CancellationToken.None))
        {
            Assert.That(opened.Host.Session.InitialModel, Is.EqualTo(initialModel));
            Assert.That(opened.Host.Session.ModelSelection?.GetProfileName(), Is.EqualTo(expectedProfile));
            Assert.That(opened.Host.Session.ModelSelection?.Model, Is.EqualTo(initialModel));

            await opened.ChangeModelAsync(switchedProfile, switchedModelId, null,
                                          opened.Host.Session.ModelSelection!.Revision);
            var turn2 = await opened.Host.SubmitTurnAsync("after switch", CancellationToken.None);
            Assert.That(turn2.Result?.Status, Is.EqualTo(AgentStatus.Completed), turn2.Result?.Error);
        }

        await using (var reopened = await factory.OpenAsync(
            new DesktopSessionRequest(fixture.Workspace, SessionId : sessionId),
            _ => ValueTask.CompletedTask, null, CancellationToken.None))
        {
            Assert.That(reopened.Host.Session.InitialModel, Is.EqualTo(initialModel));
            Assert.That(reopened.Host.Session.ModelSelection?.GetProfileName(), Is.EqualTo(switchedProfile));
            Assert.That(reopened.Host.Session.ModelSelection?.Model.ModelId, Is.EqualTo(switchedModelId));
        }

        var catalog = await SessionHistoryCatalog.OpenContentAsync(runtime.Database, sessionId, CancellationToken.None);
        Assert.That(catalog.Metadata.Model, Is.EqualTo(initialModel));
    }

    private static Process StartLockHolderProcess(string lockPath)
    {
        var escaped = lockPath.Replace("'", "''", StringComparison.Ordinal);
        var script =
            $"$fs = [System.IO.File]::Open('{escaped}', [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None); " +
            "[Console]::Out.WriteLine('LOCKED'); [Console]::Out.Flush(); " +
            "$null = [Console]::In.ReadLine(); $fs.Dispose()";
        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            Arguments              = $"-NoProfile -NonInteractive -Command \"{script}\"",
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true
        };
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start lock holder process.");
    }

    private sealed class LoopbackChatCompletionsServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly string _reply;

        public string BaseUrl { get; }

        public LoopbackChatCompletionsServer(string reply)
        {
            _reply = reply;
            var port = ReservePort();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception ex) when (_cts.IsCancellationRequested && ex is HttpListenerException or ObjectDisposedException)
                {
                    break;
                }

                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                _ = await reader.ReadToEndAsync();
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/event-stream; charset=utf-8";
                var payload =
                    $"data: {{\"id\":\"chatcmpl-r6a\",\"object\":\"chat.completion.chunk\",\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":{JsonSerializer.Serialize(_reply)}}},\"finish_reason\":null}}]}}\n\n" +
                    "data: {\"id\":\"chatcmpl-r6a\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":14,\"completion_tokens\":6,\"total_tokens\":20}}\n\n" +
                    "data: [DONE]\n\n";
                var bytes = Encoding.UTF8.GetBytes(payload);
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }

        private static int ReservePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Close();
            _loop.GetAwaiter().GetResult();
            _cts.Dispose();
        }
    }

    private static void AssertZeroLegacyFiles(string storeDir)
    {
        var entries = Directory.GetFileSystemEntries(storeDir).Select(Path.GetFileName).ToArray();
        Assert.That(entries.Any(n => n!.EndsWith(".session.jsonl", StringComparison.OrdinalIgnoreCase)), Is.False);
        Assert.That(entries.Any(n => n!.Equals("session-index.db", StringComparison.OrdinalIgnoreCase)), Is.False);
        Assert.That(entries.Any(n => n!.Equals("projects.json", StringComparison.OrdinalIgnoreCase)), Is.False);
        Assert.That(entries.Any(n => n!.Equals("pinned-items.json", StringComparison.OrdinalIgnoreCase)), Is.False);
        Assert.That(entries.Any(n => n!.Equals("archived-sessions.json", StringComparison.OrdinalIgnoreCase)), Is.False);
        Assert.That(entries.Any(n => n!.Equals("sidebar-preferences.json", StringComparison.OrdinalIgnoreCase)), Is.False);
    }

    private static string[] SnapshotDirectory(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                 .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                 .Select(p => $"{Path.GetRelativePath(root, p).Replace('\\', '/')}:{Sha256File(p)}")
                 .ToArray();

    private static string Sha256File(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static void ExecuteSql(string root, string sql)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, SessionStoreDatabase.DatabaseFileName),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, string reason)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
                Assert.Fail($"Timed out waiting for: {reason}");
            await Task.Delay(15);
        }
    }

    private sealed class CrossEndFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"tinyharness-r6a-e2e-{Guid.NewGuid():N}");
        public string Store => Path.Combine(Root, "store");
        public string Workspace => Path.Combine(Root, "workspace");
        public string ConfigDir => Path.Combine(Root, "config");
        public string UserConfigPath => Path.Combine(ConfigDir, "user-config.json");

        private readonly Action<string>? _priorProbe = SessionLogAccessProbe.LegacyAccessForTests.Value;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _accesses = new();

        public CrossEndFixture(string? endpointOverride = null)
        {
            SessionLogAccessProbe.LegacyAccessForTests.Value = _accesses.Enqueue;
            var chatEndpoint = endpointOverride ?? "https://example.invalid/v1";
            var credField = endpointOverride is null
                ? "\"apiKeyCredentialTarget\": \"tinyharness-r6a-cred\""
                : "\"apiKeyEnvironmentVariable\": \"TINYHARNESS_R6A_KEY\"";
            Directory.CreateDirectory(Workspace);
            Directory.CreateDirectory(ConfigDir);
            File.WriteAllText(UserConfigPath,
                $$"""
                {
                  "defaultProfile": "chat-profile",
                  "profiles": [
                    {
                      "name": "chat-profile",
                      "defaultModel": "chat-model",
                      "endpoint": {{JsonSerializer.Serialize(chatEndpoint)}},
                      "chatApi": "chat-completions",
                      {{credField}},
                      "models": [{ "id": "chat-model", "displayName": "Chat", "contextWindowTokens": 64000, "supportsImageInput": true }]
                    },
                    {
                      "name": "responses-profile",
                      "defaultModel": "resp-model",
                      "endpoint": "https://example.invalid/v1",
                      "chatApi": "responses",
                      "apiKeyCredentialTarget": "tinyharness-r6a-cred",
                      "models": [{ "id": "resp-model", "displayName": "Resp", "contextWindowTokens": 64000 }]
                    }
                  ],
                  "settings": {
                    "sessionStoreDirectory": {{JsonSerializer.Serialize(Store)}},
                    "permissions": { "pendingMigration": false, "defaultApprovalMode": "HumanApproval" }
                  }
                }
                """);
        }

        public DesktopSessionFactory CreateFactory(IChatCompletionClient model) =>
            new((_, _) => model, new FakeCredentials(), UserConfigPath);

        public async Task<(int ExitCode, string Stdout, string Stderr)> RunCliWithStdinAsync(
            string stdinText, params string[] args)
        {
            var cliDll = FindCliDll();
            var psi = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Workspace,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(cliDll);
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            psi.Environment[UserConfigStore.DirectoryOverrideVariable] = ConfigDir;
            psi.Environment["TINYHARNESS_R6A_KEY"] = "offline-synthetic-key";
            psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

            var report = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".probe");
            psi.Environment["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location;
            psi.Environment["TINYHARNESS_R6A_PROBE"] = report;
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CLI process.");
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteAsync(stdinText);
            process.StandardInput.Close();
            await process.WaitForExitAsync();
            var errors = await stderrTask;
            Assert.That(File.Exists(report), Is.True, errors);
            Assert.That(await File.ReadAllTextAsync(report), Is.EqualTo("ready"), errors);
            return (process.ExitCode, await stdoutTask, errors);
        }

        public Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(params string[] args) =>
            RunCliWithStdinAsync(string.Empty, args);

        private static string FindCliDll()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "TinyHarness.Cli", "bin", "Debug", "net11.0", "TinyHarness.dll");
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }

            throw new FileNotFoundException("Could not locate TinyHarness.Cli Debug build output (TinyHarness.dll).");
        }

        public void Dispose()
        {
            SessionLogAccessProbe.LegacyAccessForTests.Value = _priorProbe;
            if (Directory.Exists(Root))
            {
                // Windows 下 SQLite 句柄释放或外部扫描可能触发短暂共享冲突，仅对 ERROR_SHARING_VIOLATION 做有界重试，不吞异常。
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        Directory.Delete(Root, true);
                        break;
                    }
                    catch (IOException ex) when ((ex.HResult & 0xffff) == 32 && attempt < 40)
                    {
                        Thread.Sleep(50);
                    }
                }
            }

            Assert.That(_accesses, Is.Empty);
        }
    }

    private sealed class FakeCredentials : ICredentialStore
    {
        public bool IsSupported => true;
        public void Save(string targetName, string secret) { }
        public string? Read(string targetName) => "offline-synthetic-key";
        public bool Delete(string targetName) => false;
    }

    private sealed class ScriptedChatClient(string reply, int? inputTokens = null, int? outputTokens = null)
        : IChatCompletionClient
    {
        internal bool Patch { get; init; }
        internal bool LongFirstReply { get; init; }
        private int _requests;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            var first = Interlocked.Increment(ref _requests) == 1;
            if (first && Patch)
            {
                yield return new ChatStreamEvent
                {
                    Kind = ChatStreamEventKind.ToolCallDelta, ToolCallId = "approved-call", ToolCallIndex = 0,
                    ToolCallFunctionName = "apply_patch",
                    ToolCallArgumentsDelta = """{"patch":"--- /dev/null\n+++ .git/probe.txt\n@@ -0,0 +1 @@\n+approved\n"}"""
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }
            yield return new ChatStreamEvent
            {
                Kind = ChatStreamEventKind.ContentDelta, ContentDelta = first && LongFirstReply ? new string('R', 6000) : reply
            };
            yield return new ChatStreamEvent
            {
                Kind = ChatStreamEventKind.End,
                FinishReason = "stop",
                InputTokens = LongFirstReply && first ? null : inputTokens,
                OutputTokens = outputTokens
            };
        }
    }
}
