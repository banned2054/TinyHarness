using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using NUnit.Framework;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class DesktopStartupOrganizeTests
{
    [Test]
    public async Task OneStartupOrganizesLegacyLogsAcrossBatchesAndRestartsStayIdempotent()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 101; index++)
            await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model   = fixture.Window();
        var             logPath = Directory.GetFiles(fixture.Store, "*" + SessionStoreWriter.LogFileSuffix)[0];
        var             prefix  = await File.ReadAllBytesAsync(logPath);

        await model.StartAsync();

        var entries = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(entries.Count(entry => entry.Session!.ProjectId is not null), Is.EqualTo(101));
        Assert.That(entries.Select(entry => entry.Session!.ProjectId).Distinct().Count(), Is.EqualTo(1),
                    "同目录旧日志必须复用同一个项目。");
        Assert.That((await File.ReadAllBytesAsync(logPath)).Take(prefix.Length), Is.EqualTo(prefix));
        Assert.That(model.OrganizeNotice, Is.Empty);
        Assert.That(fixture.Models, Is.Zero);
        Assert.That(fixture.Credentials.Reads, Is.Zero);

        var catalog = await ProjectStore.LoadAsync(ProjectStore.FilePath(fixture.Store), CancellationToken.None);
        Assert.That(catalog.Projects, Has.Count.EqualTo(1));
        var bound = await File.ReadAllBytesAsync(logPath);
        await model.StartAsync();
        Assert.That(await File.ReadAllBytesAsync(logPath), Is.EqualTo(bound), "第二次启动不得重复追加归属。");
        Assert.That(model.OrganizeNotice, Is.Empty);
    }

    [Test]
    public async Task StartupOnMissingStoreCreatesNoCatalogOrLogsAndKeepsBlankPageOutOfSidebar()
    {
        var             fixture = await Fixture.CreateAsync();
        await using var model   = fixture.Window();
        await model.StartAsync();
        Assert.That(File.Exists(ProjectStore.FilePath(fixture.Store)), Is.False, "空 store 不得生成项目目录册。");
        if (Directory.Exists(fixture.Store))
            Assert.That(Directory.GetFiles(fixture.Store, "*" + SessionStoreWriter.LogFileSuffix), Is.Empty);
        Assert.That(model.Projects, Is.Empty);
        Assert.That(model.SidebarRows, Is.Empty, "空白新对话页不出现在侧栏投影中。");
        Assert.That(model.SelectedSession, Is.Not.Null.And.Property(nameof(SessionViewModel.Id)).Null);
        Assert.That(model.OrganizeNotice, Is.Empty);
    }

    [Test]
    public async Task DraftTypingAndBlankPageSelectionSurviveTheRoundAndRefresh()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 101; index++)
            await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model   = fixture.Window();
        var             startup = model.StartAsync();
        // 目录册出现即证明扫描已在后台建立项目；此时输入必须可用。
        await WaitUntilAsync(() => File.Exists(ProjectStore.FilePath(fixture.Store)), "整理未开始写入目录册。");
        model.SelectedSession!.Draft = "typed during scan";
        var blank = model.SelectedSession;
        await startup;
        Assert.That(model.SelectedSession, Is.SameAs(blank), "整理与统一加载不得抢空白页选中。");
        Assert.That(model.SelectedSession.Draft, Is.EqualTo("typed during scan"));
        Assert.That(model.SelectedSession.Id, Is.Null);
        var entries = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(entries.All(entry => entry.Session!.ProjectId is not null), Is.True);

        await model.RefreshAsync();
        Assert.That(model.SelectedSession, Is.SameAs(blank), "刷新不得抢空白页选中。");
        Assert.That(model.SelectedSession.Draft, Is.EqualTo("typed during scan"));
        Assert.That(model.SelectedSession.Id, Is.Null);
    }

    [Test]
    public async Task SendingDuringTheRoundPreservesNoProjectWhileLegacySessionsAreBound()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 101; index++)
            await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model   = fixture.Window();
        var             startup = model.StartAsync();
        await WaitUntilAsync(() => File.Exists(ProjectStore.FilePath(fixture.Store)), "整理未开始写入目录册。");
        model.SelectedSession!.Draft = "send during scan";
        await model.SelectedSession.SendAsync();
        await model.SelectedSession.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(model.SelectedSession.Id, Is.Not.Null);
        await startup;
        var page = model.SelectedSession;
        Assert.That(page.ProjectId, Is.Null);
        Assert.That(page.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.NoProject));
        var entries = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(entries.Single(entry => entry.Session!.Id == page.Id).Session!.ProjectAssignmentState,
                    Is.EqualTo(SessionProjectAssignmentState.NoProject));
        Assert.That(entries.Where(entry => entry.Session!.Id != page.Id)
                           .All(entry => entry.Session!.ProjectId is not null), Is.True);
        Assert.That(entries, Has.Count.EqualTo(102));
        Assert.That(fixture.Models, Is.GreaterThan(0));
    }

    [Test]
    public async Task OccupiedWriterIsSkippedMarkedUnfinishedAndRetriedOnNextStartup()
    {
        var fixture = await Fixture.CreateAsync();
        var ids     = new List<string>();
        for (var index = 0; index < 3; index++)
            ids.Add(await CommitLegacySessionAsync(fixture.Store, fixture.First));
        await using (var gate = new FileStream(Path.Combine(fixture.Store, ids[0] + ".lock"), FileMode.Open,
                                               FileAccess.ReadWrite, FileShare.None))
        {
            await using var model = fixture.Window();
            await model.StartAsync();
            var entries = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
            Assert.That(entries.Single(entry => entry.Id == ids[0]).Session!.ProjectId, Is.Null);
            Assert.That(entries.Where(entry => entry.Id != ids[0])
                               .All(entry => entry.Session!.ProjectId is not null), Is.True,
                        "占用项跳过时其他会话必须继续。");
            Assert.That(model.OrganizeNotice, Does.Contain("1 项待处理"));
            var group = model.Projects.Single(item => item.Key == PendingKey(fixture.Store, fixture.First));
            Assert.That(group.Name, Does.StartWith("整理未完成"));
            Assert.That(group.Detail, Does.Contain("待处理："));
        }

        await using var retried = fixture.Window();
        await retried.StartAsync();
        var bound = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(bound.All(entry => entry.Session!.ProjectId is not null), Is.True, "释放占用后下次启动必须重试。");
        Assert.That(retried.Projects.Any(group => group.Key.StartsWith("pending:")), Is.False);
        Assert.That(retried.OrganizeNotice, Is.Empty);
    }

    [Test]
    public async Task DamagedLogIsReportedAndNeverRepaired()
    {
        var fixture    = await Fixture.CreateAsync();
        var damagedId  = Guid.NewGuid().ToString("N");
        var damagedLog = Path.Combine(fixture.Store, damagedId + SessionStoreWriter.LogFileSuffix);
        Directory.CreateDirectory(fixture.Store);
        await File.WriteAllTextAsync(damagedLog, "{broken");
        var             bytes = await File.ReadAllBytesAsync(damagedLog);
        await using var model = fixture.Window();
        await model.StartAsync();
        Assert.That(await File.ReadAllBytesAsync(damagedLog), Is.EqualTo(bytes), "损坏日志不得被改写。");
        // 损坏日志由索引以失败条目呈现（窗口提示），不进入归属整理的待处理集合。
        Assert.That(model.Notice, Does.Contain("部分历史无法读取"));
        Assert.That(model.Sessions.Any(session => session.Id == damagedId), Is.False,
                    "损坏日志不得伪装成可读会话行。");
        var row = await new SessionIndexStore(fixture.Store).GetRowAsync(damagedId, CancellationToken.None);
        Assert.That(row!.State, Is.EqualTo(SessionIndexEntryState.Failed));
        // 严格读取对损坏日志抛结构化异常（只有文件缺失才返回 null），不修复也不伪装成可读会话。
        await Assert.ThrowsAsync<SessionStoreException>(() => SessionStoreReader.ReadAsync(fixture.Store, damagedId,
                                                            CancellationToken.None));
    }

    /// <summary>
    ///     <para>有效索引下启动按摘要呈现列表：预置的哨兵标题原样出现，未变日志不被正文扫描改写。</para>
    ///     <para>
    ///         Startup under a valid index renders rows from summaries: a preseeded sentinel title appears and
    ///         unchanged logs are never body-scanned.
    ///     </para>
    /// </summary>
    [Test]
    public async Task StartupWithValidIndexRendersRowsFromSummaries()
    {
        var fixture = await Fixture.CreateAsync();
        await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await CommitLegacySessionAsync(fixture.Store, fixture.Second);
        var index = new SessionIndexStore(fixture.Store);
        await new SessionIndexReconciler(index).ReconcileAsync(CancellationToken.None);
        // 改写索引摘要标题并保持来源标记不变：启动必须零正文扫描地呈现索引摘要。
        var rows = await index.ListRowsAsync(CancellationToken.None);
        foreach (var row in rows)
            await index.WriteSummaryAsync(row.Summary! with { Title = "sentinel-" + row.Id[..8] },
                                          row.SourceLength, row.SourceModifiedUtc, CancellationToken.None);

        await using var model = fixture.Window();
        await model.StartAsync();
        Assert.That(model.Sessions.Count(session => session.Id is not null),
                    Is.EqualTo(2), "有效索引下启动必须按摘要呈现全部会话行。");
        Assert.That(model.Sessions.Where(session => session.Id is not null)
                         .All(session => session.Title.StartsWith("sentinel-")),
                    Is.True, "列表标题必须来自索引摘要而非日志正文重扫。");
        Assert.That(model.OrganizeNotice, Is.Empty);
    }

    /// <summary>
    ///     <para>有效索引下启动只整理索引标记为待初始化的日志：已绑定日志字节不变，待处理日志完成绑定。</para>
    ///     <para>
    ///         Startup under a valid index organizes only the indexed pending logs: bound-log bytes stay unchanged
    ///         while the pending log completes binding.
    ///     </para>
    /// </summary>
    [Test]
    public async Task StartupOrganizesOnlyIndexedPendingSessions()
    {
        var fixture   = await Fixture.CreateAsync();
        var boundId   = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        var pendingId = await CommitLegacySessionAsync(fixture.Store, fixture.Second);
        var index     = new SessionIndexStore(fixture.Store);
        await new SessionIndexReconciler(index).ReconcileAsync(CancellationToken.None);

        // 先把其中一个日志绑定到项目，再启动：定向整理不得触碰已绑定日志。
        var projectId = Guid.NewGuid().ToString("N");
        using (var writer =
               await SessionStoreWriter.OpenExistingAsync(fixture.Store, boundId, null, CancellationToken.None))
        {
            await writer.AppendRecordsAsync(
            [
                new SessionLogRecord(string.Empty, "project-binding",
                                     JsonSerializer.SerializeToElement(
                                                                       new
                                                                           SessionLogProjectBinding(SessionLogProjectBinding
                                                                              .SchemaName, projectId),
                                                                       SessionLogJsonContext.Default
                                                                          .SessionLogProjectBinding))
            ], CancellationToken.None);
        }

        await new SessionIndexReconciler(index).ReconcileAsync(CancellationToken.None);
        var boundPath  = Path.Combine(fixture.Store, boundId + SessionStoreWriter.LogFileSuffix);
        var boundBytes = await File.ReadAllBytesAsync(boundPath);

        await using var model = fixture.Window();
        await model.StartAsync();
        Assert.That((await SessionStoreReader.ReadAsync(fixture.Store, pendingId, CancellationToken.None))!
                   .ProjectId, Is.Not.Null, "待初始化日志必须被定向整理绑定。");
        Assert.That(await File.ReadAllBytesAsync(boundPath), Is.EqualTo(boundBytes),
                    "已绑定日志不得被再次整理追加。");
        Assert.That(model.OrganizeNotice, Is.Empty);
    }

    /// <summary>
    ///     <para>首次启动无索引：后台建库完成后索引文件存在，列表仍完整呈现。</para>
    ///     <para>
    ///         The first startup has no index: background reconciliation builds the database while the list still
    ///         renders completely.
    ///     </para>
    /// </summary>
    [Test]
    public async Task FirstStartupBuildsIndexWhileRenderingFullList()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 3; index++)
            await CommitLegacySessionAsync(fixture.Store, fixture.First);
        var indexPath = Path.Combine(fixture.Store, SessionIndexStore.DatabaseFileName);
        Assert.That(File.Exists(indexPath), Is.False, "前置：首次启动前索引不存在。");

        await using var model = fixture.Window();
        await model.StartAsync();
        Assert.That(model.Sessions.Count(session => session.Id is not null), Is.EqualTo(3),
                    "索引缺失时降级摘要扫描必须呈现全部会话。");
        Assert.That(File.Exists(indexPath), Is.True, "启动轮必须后台建立索引数据库。");
        Assert.That((await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None))
                   .All(entry => entry.Session!.ProjectId is not null), Is.True,
                    "建库后定向整理必须完成归属绑定。");
        Assert.That(model.OrganizeNotice, Is.Empty);
    }

    [Test]
    public async Task DamagedCatalogIsReportedPerItemAndNeverOverwritten()
    {
        var fixture = await Fixture.CreateAsync();
        await CommitLegacySessionAsync(fixture.Store, fixture.First);
        var catalogPath = ProjectStore.FilePath(fixture.Store);
        await File.WriteAllTextAsync(catalogPath, "damaged");
        await using var model = fixture.Window();
        await model.StartAsync();
        Assert.That(await File.ReadAllTextAsync(catalogPath), Is.EqualTo("damaged"), "损坏目录册不得按空目录册覆盖。");
        Assert.That(model.OrganizeNotice, Does.Contain("失败"));
        var group = model.Projects.Single(item => item.Key == PendingKey(fixture.Store, fixture.First));
        Assert.That(group.Name, Does.StartWith("整理未完成"));
    }

    [Test]
    public async Task CancelStopsTheRoundEvenWhenMoreLogsRemainAndRestartCompletes()
    {
        const int sessionCount = 101;
        var       fixture      = await Fixture.CreateAsync();
        for (var index = 0; index < sessionCount; index++)
            await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model        = fixture.Window();
        var             firstBatch   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var             releaseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 等真实批次提交后再取消；门闩保证快机器也不会抢先处理完剩余日志。
        model.OrganizeBatchCompletedOverride = async token =>
        {
            firstBatch.TrySetResult();
            await releaseBatch.Task.WaitAsync(token);
        };
        var startup = model.StartAsync();
        try
        {
            await Task.WhenAny(firstBatch.Task, startup).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.That(firstBatch.Task.IsCompletedSuccessfully, Is.True,
                        $"整理在第一批完成前结束。startup={startup.Status}; Notice={model.Notice}; " +
                        $"OrganizeNotice={model.OrganizeNotice}");
            model.CancelInitializationCommand.Execute(null);
            await startup.WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            Assert.Fail($"等待整理进度或取消结束超时。startup={startup.Status}; "                     +
                        $"firstBatch={firstBatch.Task.Status}; Notice={model.Notice}; " +
                        $"OrganizeNotice={model.OrganizeNotice}");
        }
        finally
        {
            model.CancelInitializationCommand.Execute(null);
            releaseBatch.TrySetResult();
            await startup.WaitAsync(TimeSpan.FromSeconds(60));
            model.OrganizeBatchCompletedOverride = null;
        }

        Assert.That(model.LoadingHistory, Is.False);
        var partial = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(partial, Has.Count.EqualTo(sessionCount));
        Assert.That(partial.Count(entry => entry.Session!.ProjectId is not null), Is.EqualTo(100),
                    "第一批已提交，取消后不得继续处理剩余日志。");

        await model.StartAsync();
        var complete = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(complete, Has.Count.EqualTo(sessionCount));
        Assert.That(complete.All(entry => entry.Session!.ProjectId is not null), Is.True, "下次启动必须从头重试。");
    }

    [Test]
    public async Task RepeatedTriggersDuringOneRoundShareTheSameRound()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 101; index++)
            await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model        = fixture.Window();
        var             firstBatch   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var             releaseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.OrganizeBatchCompletedOverride = async token =>
        {
            firstBatch.TrySetResult();
            await releaseBatch.Task.WaitAsync(token);
        };
        var startup = model.StartAsync();
        try
        {
            await Task.WhenAny(firstBatch.Task, startup).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.That(firstBatch.Task.IsCompletedSuccessfully, Is.True,
                        $"第一批未完成。startup={startup.Status}; Notice={model.Notice}; " +
                        $"OrganizeNotice={model.OrganizeNotice}");
            await model.RefreshAsync();
            await model.RefreshAsync();
        }
        finally
        {
            releaseBatch.TrySetResult();
            model.OrganizeBatchCompletedOverride = null;
            await startup.WaitAsync(TimeSpan.FromSeconds(60));
        }

        var entries = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(entries.All(entry => entry.Session!.ProjectId is not null), Is.True);
        Assert.That(entries.Select(entry => entry.Session!.ProjectId).Distinct().Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task StoreSwitchCancelsTheOldRoundOrganizesTheNewStoreAndRebindsTheBlankPage()
    {
        var fixture     = await Fixture.CreateAsync();
        var secondStore = Path.Combine(Path.GetDirectoryName(fixture.Store)!, "sessions-2");
        for (var index = 0; index < 101; index++)
            await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model        = fixture.Window();
        var             firstBatch   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var             releaseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.OrganizeBatchCompletedOverride = async token =>
        {
            firstBatch.TrySetResult();
            await releaseBatch.Task.WaitAsync(token);
        };
        var startup = model.StartAsync();
        try
        {
            await Task.WhenAny(firstBatch.Task, startup).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.That(firstBatch.Task.IsCompletedSuccessfully, Is.True,
                        $"第一批未完成。startup={startup.Status}; Notice={model.Notice}; " +
                        $"OrganizeNotice={model.OrganizeNotice}");
            await WaitUntilAsync(() => model.SelectedSession!.StoreDirectory is not null, "草稿未完成首次绑定。");
            var draftStore = model.SelectedSession!.StoreDirectory;
            Assert.That(draftStore, Is.EqualTo(fixture.Store));

            var switchedId = await CommitLegacySessionAsync(secondStore, fixture.Second);
            var user       = await UserConfigStore.LoadAsync(fixture.Config, CancellationToken.None);
            await UserConfigStore.SaveAsync(fixture.Config, user with
            {
                Settings = (user.Settings ?? new UserConfigSettings()) with { SessionStoreDirectory = secondStore }
            }, CancellationToken.None);
            model.OrganizeBatchCompletedOverride = null;
            await model.RefreshAsync();

            await WaitUntilAsync(async () =>
                                     (await SessionStoreReader.ReadAsync(secondStore, switchedId,
                                                                         CancellationToken.None))!.ProjectId is not null,
                                 "新 store 的日志未被新一轮整理绑定。");
            await startup.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.That(model.SelectedSession!.StoreDirectory, Is.EqualTo(secondStore),
                        "空白新对话页必须跟随当前 store 重新绑定，不沿用旧 store。");
        }
        finally
        {
            releaseBatch.TrySetResult();
            model.OrganizeBatchCompletedOverride = null;
            await startup.WaitAsync(TimeSpan.FromSeconds(60));
        }
    }

    [Test]
    public async Task ClosingDuringARoundAwaitsItAndLeavesNoLateWrites()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 101; index++)
            await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model        = fixture.Window();
        var             firstBatch   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var             releaseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.OrganizeBatchCompletedOverride = async token =>
        {
            firstBatch.TrySetResult();
            await releaseBatch.Task.WaitAsync(token);
        };
        var startup = model.StartAsync();
        try
        {
            await Task.WhenAny(firstBatch.Task, startup).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.That(firstBatch.Task.IsCompletedSuccessfully, Is.True,
                        $"第一批未完成。startup={startup.Status}; Notice={model.Notice}; " +
                        $"OrganizeNotice={model.OrganizeNotice}");
            releaseBatch.TrySetResult();
            model.OrganizeBatchCompletedOverride = null;
            await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
            await startup.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            releaseBatch.TrySetResult();
            model.OrganizeBatchCompletedOverride = null;
            await startup.WaitAsync(TimeSpan.FromSeconds(60));
        }

        var lengths = Directory.GetFiles(fixture.Store, "*" + SessionStoreWriter.LogFileSuffix)
                               .Select(File.ReadAllBytes).Select(bytes => bytes.Length).ToArray();
        await Task.Delay(300);
        Assert.That(Directory.GetFiles(fixture.Store, "*" + SessionStoreWriter.LogFileSuffix)
                             .Select(File.ReadAllBytes).Select(bytes => bytes.Length).ToArray(),
                    Is.EqualTo(lengths), "关闭后不得再有后台写入。");
    }

    [Test]
    public async Task UnboundLegacyRowsKeepDirectoryGroupsAndBlankPageStaysOutOfSidebar()
    {
        var             fixture = await Fixture.CreateAsync();
        var             id      = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model   = fixture.Window();
        var             log     = Path.Combine(fixture.Store, id + SessionStoreWriter.LogFileSuffix);
        var             prefix  = await File.ReadAllBytesAsync(log);
        await model.InitializeAsync();
        var blank = model.SelectedSession!;
        Assert.That(blank.Id, Is.Null, "启动后选中空白新对话页。");
        var legacy = model.Sessions.Single(session => session.Id == id);
        var group  = model.Projects.Single(item => item.Key      == PendingKey(fixture.Store, fixture.First));
        Assert.That(model.Projects.Count, Is.EqualTo(1), "只有旧日志目录分组，空白页不产生草稿分组。");
        var category = model.SidebarRows.OfType<SidebarCategoryViewModel>().Single();
        Assert.That(category.Key, Is.EqualTo("projects"));
        Assert.That(model.SidebarRows, Is.EqualTo(new object[] { category, group, legacy }),
                    "项目分类只含旧日志目录分组及其正式行，空白新对话页不出现。");
        Assert.That(group.Sessions, Does.Contain(legacy));
        Assert.That(group.Name, Is.EqualTo(legacy.WorkspaceLabel), "旧日志未整理前只按目录展示，不叫待初始化。");
        Assert.That(group.CanEdit, Is.False);
        Assert.That(model.Projects.Any(item => item.Name is not null && item.Name.Contains("待初始化")), Is.False);

        model.SelectedSession = legacy;
        await legacy.EnsureHistoryLoadedAsync();
        Assert.That(await File.ReadAllBytesAsync(log), Is.EqualTo(prefix), "只读刷新、历史读取与会话选择不得触发迁移。");
        Assert.That(legacy.ProjectId, Is.Null);
        Assert.That(model.OrganizeNotice, Is.Empty);
    }

    [Test]
    public async Task OrganizeNoticeTogglesRaiseHasOrganizeNoticeChanges()
    {
        var fixture = await Fixture.CreateAsync();
        var ids     = new List<string>();
        for (var index = 0; index < 3; index++)
            ids.Add(await CommitLegacySessionAsync(fixture.Store, fixture.First));
        await using var model  = fixture.Window();
        var             raised = new List<bool>();
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.HasOrganizeNotice))
                raised.Add(model.HasOrganizeNotice);
        };

        await using (var gate = new FileStream(Path.Combine(fixture.Store, ids[0] + ".lock"), FileMode.Open,
                                               FileAccess.ReadWrite, FileShare.None))
        {
            await model.StartAsync();
            Assert.That(model.OrganizeNotice, Does.Contain("1 项待处理"));
            Assert.That(model.HasOrganizeNotice, Is.True);
        }

        await model.StartAsync();
        Assert.That(model.OrganizeNotice, Is.Empty);
        Assert.That(model.HasOrganizeNotice, Is.False);
        Assert.That(raised, Is.EqualTo(new[] { true, false }), "空与非空互切时都必须通知 HasOrganizeNotice。");
    }

    [Test]
    public async Task CancelledStartupRoundStillLoadsUnifiedHistoryWithoutStallNotice()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 250; index++)
            await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model   = fixture.Window();
        var             startup = model.StartAsync();
        // 确定性接缝：等到首个日志已追加归属再取消——此时本批已有事实且远未结束，
        // 取消必然落在批次中段而不是项目阶段或批间空档。
        var lengths = Directory.GetFiles(fixture.Store, "*" + SessionStoreWriter.LogFileSuffix)
                               .ToDictionary(path => path, path => new FileInfo(path).Length);
        await WaitUntilAsync(() => Directory.GetFiles(fixture.Store, "*" + SessionStoreWriter.LogFileSuffix)
                                            .Any(path => new FileInfo(path).Length > lengths[path]),
                             "第一批未开始追加归属。");
        model.CancelInitializationCommand.Execute(null);
        await startup;
        Assert.That(model.OrganizeNotice, Does.Not.Contain("扫描游标未推进"), "用户取消不是停滞，不得弹停滞诊断。");
        Assert.That(model.Sessions.Any(session => session.Id is not null), Is.True,
                    "取消只停止写入，整理后的统一只读加载仍必须执行。");
        var partial = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(partial.Count(entry => entry.Session!.ProjectId is not null), Is.LessThan(250),
                    "取消后不得继续扫描剩余日志。");
    }

    [Test]
    [Platform("Win")]
    public Task ExceptionRoundClearsStaleIssuesAndMarksUnboundGroupsWithSummary() =>
        VerifyExceptionSummaryAsync(injectFailure : false);

    [Test]
    public Task InjectedExceptionRoundClearsStaleIssuesAndMarksUnboundGroupsWithSummary() =>
        VerifyExceptionSummaryAsync(injectFailure : true);

    private static async Task VerifyExceptionSummaryAsync(bool injectFailure)
    {
        using var temp    = new TestTempDir();
        var       fixture = await Fixture.CreateAsync(temp);
        var       ids     = new List<string>();
        for (var index = 0; index < 3; index++)
            ids.Add(await CommitLegacySessionAsync(fixture.Store, fixture.First));
        await using var model = fixture.Window();
        await using (var gate = new FileStream(Path.Combine(fixture.Store, ids[0] + ".lock"), FileMode.Open,
                                               FileAccess.ReadWrite, FileShare.None))
        {
            await model.StartAsync();
            var stale = model.Projects.Single(item => item.Key == PendingKey(fixture.Store, fixture.First));
            Assert.That(stale.Detail, Does.Contain("待处理："), "前置：上一轮已产生按目录明细。");
        }

        await VerifyFailedRefreshAsync(model, fixture.Store, PendingKey(fixture.Store, fixture.First), injectFailure);
    }

    [Test]
    [Platform("Win")]
    public Task ExceptionRoundAfterStoreSwitchDoesNotMarkOldStoreUnboundGroups() =>
        VerifyStoreSwitchExceptionAsync(injectFailure : false);

    [Test]
    public Task InjectedExceptionRoundAfterStoreSwitchDoesNotMarkOldStoreUnboundGroups() =>
        VerifyStoreSwitchExceptionAsync(injectFailure : true);

    private static async Task VerifyStoreSwitchExceptionAsync(bool injectFailure)
    {
        using var       temp        = new TestTempDir();
        var             fixture     = await Fixture.CreateAsync(temp);
        var             secondStore = Path.Combine(Path.GetDirectoryName(fixture.Store)!, "sessions-2");
        var             oldId       = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        var             newId       = await CommitLegacySessionAsync(secondStore, fixture.Second);
        await using var model       = fixture.Window();
        await using (var gate = new FileStream(Path.Combine(fixture.Store, oldId + ".lock"), FileMode.Open,
                                               FileAccess.ReadWrite, FileShare.None))
        {
            await model.StartAsync();
            // 前置：旧 store 的未绑定旧日志行留在 Sessions，且保留原 store 绑定。
            Assert.That(model.Projects.Single(item => item.Key == PendingKey(fixture.Store, fixture.First))
                             .Sessions.Single().StoreDirectory, Is.EqualTo(fixture.Store));
        }

        await using (var gate = new FileStream(Path.Combine(secondStore, newId + ".lock"), FileMode.Open,
                                               FileAccess.ReadWrite, FileShare.None))
        {
            var user = await UserConfigStore.LoadAsync(fixture.Config, CancellationToken.None);
            await UserConfigStore.SaveAsync(fixture.Config, user with
            {
                Settings = (user.Settings ?? new UserConfigSettings()) with { SessionStoreDirectory = secondStore }
            }, CancellationToken.None);
            await model.StartAsync();
            Assert.That(model.Projects.Single(item => item.Key == PendingKey(secondStore, fixture.Second))
                             .Sessions.Single().StoreDirectory, Is.EqualTo(secondStore), "前置：新 store 的未绑定行已加载。");
        }

        await VerifyFailedRefreshAsync(model, secondStore, PendingKey(secondStore, fixture.Second),
                                       injectFailure, PendingKey(fixture.Store, fixture.First));
    }

    private static async Task VerifyFailedRefreshAsync(
        MainWindowViewModel model, string store, string key, bool injectFailure, string? oldKey = null)
    {
        if (!injectFailure)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            await WithEnumerationDeniedAsync(store, () =>
                VerifyPublishedIssuesAsync(model, store, key, oldKey, "Cannot enumerate"));
            return;
        }

        var marker   = $"organize-{Guid.NewGuid():N}";
        var injected = 0;
        Assert.That(model.OrganizeRoundCompletion, Is.Null);
        model.ResolveDirectoryOverride = (root, token) =>
        {
            // 刷新前的置顶、归档准备和尾部重载仍走真实解析，仅在后台整理占用槽位时注入。
            if (model.OrganizeRoundCompletion is not null && Interlocked.Increment(ref injected) == 1)
                throw new SessionStoreException(marker);
            return SessionStoreOperations.ResolveProtectedStoreDirectoryAsync(root, model.UserConfigPath, token);
        };
        try
        {
            await VerifyPublishedIssuesAsync(model, store, key, oldKey, marker);
            Assert.That(injected, Is.EqualTo(1));
        }
        finally
        {
            model.ResolveDirectoryOverride = null;
        }
    }

    private static async Task VerifyPublishedIssuesAsync(
        MainWindowViewModel model, string store, string key, string? oldKey, string reason)
    {
        var published = new TaskCompletionSource<(string Key, string Name, string? Detail)[]>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // 整理槽位在尾部补标前已释放。只在同一次分组重建中同步取快照，避免跨线程轮询可变集合。
        void OnProjectsChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (args.Action != NotifyCollectionChangedAction.Add || !model.OrganizeNotice.Contains(reason)) return;
            var groups = model.Projects.Select(group => (group.Key, group.Name, group.Detail)).ToArray();
            if (groups.Any(group => group.Key == key && group.Detail?.Contains(reason) == true) &&
                (oldKey is null || groups.Any(group => group.Key == oldKey)))
                published.TrySetResult(groups);
        }

        model.Projects.CollectionChanged += OnProjectsChanged;
        try
        {
            await model.RefreshAsync();
            var groups = await published.Task.WaitAsync(TimeSpan.FromSeconds(60),
                                                        TestContext.CurrentContext.CancellationToken);

            // 枚举异常会重复包含完整路径，目录名中的“待处理”不属于上一轮的摘要或明细。
            var notice = model.OrganizeNotice.Replace(store, "<store>");
            Assert.That(notice, Does.Contain(reason).And.Not.Contain("待处理"));
            var marked = groups.Single(group => group.Key == key);
            Assert.That(marked.Name, Does.StartWith("整理未完成"));
            Assert.That(marked.Detail?.Replace(store, "<store>"), Does.Contain(reason).And.Not.Contain("待处理："),
                        "上一轮的按目录明细不得残留。");
            if (oldKey is null) return;

            var stale = groups.Single(group => group.Key == oldKey);
            Assert.That(stale.Detail, Is.Null, "旧 store 的未绑定组不得标上新 store 整轮的异常摘要。");
            Assert.That(stale.Name, Does.Not.StartWith("整理未完成"));
        }
        finally
        {
            model.Projects.CollectionChanged -= OnProjectsChanged;
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task WithEnumerationDeniedAsync(string store, Func<Task> verify)
    {
        using var identity  = WindowsIdentity.GetCurrent();
        var       sid       = identity.User ?? throw new InvalidOperationException("无法确定当前测试身份。");
        var       directory = new DirectoryInfo(store);
        var       deny      = new FileSystemAccessRule(sid, FileSystemRights.ListDirectory, AccessControlType.Deny);
        for (var entry = directory; entry is not null; entry = entry.Parent)
            Assert.That(entry.Attributes.HasFlag(FileAttributes.ReparsePoint), Is.False, "测试路径不得经过链接。");

        var acl = directory.GetAccessControl();
        Assert.That(HasDeny(acl), Is.False);
        var original = acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var logs     = CountLogs();
        Assert.That(logs, Is.Positive);
        acl.AddAccessRule(deny);
        Assert.That(HasDeny(acl), Is.True);
        try
        {
            directory.SetAccessControl(acl);
            var applied = directory.GetAccessControl();
            try
            {
                var count = await Task.Run(CountLogs);
                Assert.That(count, Is.EqualTo(logs));
                if (!HasDeny(applied) && applied.GetSecurityDescriptorSddlForm(AccessControlSections.Access) == original)
                    Assert.Inconclusive($"当前环境未保留拒绝列目录规则，仍可枚举 {count} 条日志，真实 ACL 路径未验收。");
                Assert.Fail("目录 ACL 已更改，但后台仍能枚举会话日志。");
            }
            catch (UnauthorizedAccessException)
            {
                Assert.That(HasDeny(applied), Is.True, "目录枚举被拒绝，但未读回当前身份的拒绝规则。");
            }

            TestContext.Out.WriteLine("ListDirectory denied, enumeration raised UnauthorizedAccessException.");
            await verify();
        }
        finally
        {
            var current = directory.GetAccessControl();
            current.RemoveAccessRuleSpecific(deny);
            directory.SetAccessControl(current);
            Assert.That(directory.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access),
                        Is.EqualTo(original), "测试目录 ACL 未还原。");
            Assert.That(CountLogs(), Is.EqualTo(logs));
            TestContext.Out.WriteLine($"ACL restored, logs={logs}.");
        }

        int CountLogs() => Directory.EnumerateFiles(store, "*" + SessionStoreWriter.LogFileSuffix).Count();

        bool HasDeny(DirectorySecurity security) =>
            security.GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                    .Any(rule => sid.Equals(rule.IdentityReference) && rule.AccessControlType == AccessControlType.Deny &&
                                 rule.FileSystemRights.HasFlag(FileSystemRights.ListDirectory));
    }

    [Test]
    public async Task SameProjectKeepsAllMembersAndSidebarRowsAfterOrganize()
    {
        var fixture = await Fixture.CreateAsync();
        // 交错提交制造可区分的活动时间：A1(t1) < B1(t2) < B2(t3) < A2(t4)，正确的组序为 First 在 Second 前；
        // 丢失成员的错误实现只剩各组最旧成员（t1、t2），组序会翻转为 Second 在前。
        var a1      = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await Task.Delay(20);
        var b1 = await CommitLegacySessionAsync(fixture.Store, fixture.Second);
        await Task.Delay(20);
        var b2 = await CommitLegacySessionAsync(fixture.Store, fixture.Second);
        await Task.Delay(20);
        var             a2    = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model = fixture.Window();
        await model.StartAsync();

        SessionViewModel ById(string id) => model.Sessions.Single(session => session.Id == id);
        model.SelectRecentProjectOrderCommand.Execute(null);
        Assert.That(model.IsManualProjectOrder, Is.False);
        var first  = model.Projects.Single(group => ProjectRoots.AreEqual(group.Root, fixture.First));
        var second = model.Projects.Single(group => ProjectRoots.AreEqual(group.Root, fixture.Second));
        Assert.That(first.Sessions.Select(session => session.Id), Is.EqualTo(new[] { a2, a1 }),
                    "同项目多个会话必须全部保留并按活动时间降序。");
        Assert.That(second.Sessions.Select(session => session.Id), Is.EqualTo(new[] { b2, b1 }));
        // First 的最近活动 t4 晚于 Second 的 t3；空白新对话页没有分组，也不参与排序。
        Assert.That(model.Projects, Is.EqualTo(new object[] { first, second }),
                    "项目组必须按成员最近对话活动排序。");
        var category = model.SidebarRows.OfType<SidebarCategoryViewModel>().Single();
        Assert.That(category.Key, Is.EqualTo("projects"));
        Assert.That(model.SidebarRows,
                    Is.EqualTo(new object[] { category, first, ById(a2), ById(a1), second, ById(b2), ById(b1) }),
                    "铺平侧栏行必须与分组投影一致：组头在前、成员随后且顺序稳定。");

        // 项目「+」把空白页切到该项目并保留输入，但不产生草稿侧栏行。
        model.SelectedSession!.Draft = "typed before retarget";
        await model.NewProjectSessionAsync(first);
        var blank = model.SelectedSession!;
        Assert.That(model.Sessions, Does.Not.Contain(blank), "空白页不属于正式会话集合。");
        Assert.That(blank.ProjectId, Is.EqualTo(first.Project!.Id));
        Assert.That(blank.Draft, Is.EqualTo("typed before retarget"));
        Assert.That(first.Sessions.Select(session => session.Id), Is.EqualTo(new[] { a2, a1 }),
                    "空白页切换项目不得在分组中新增草稿成员。");
        Assert.That(model.SidebarRows,
                    Is.EqualTo(new object[] { category, first, ById(a2), ById(a1), second, ById(b2), ById(b1) }),
                    "侧栏行不因空白页切换目标而改变。");
    }

    [Test]
    public async Task ProjectGroupsKeepInstanceAndExpansionAcrossReload()
    {
        var fixture = await Fixture.CreateAsync();
        var id1     = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await Task.Delay(20);
        var             id2   = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        await using var model = fixture.Window();
        await model.StartAsync();

        var group = model.Projects.Single(item => item.CanEdit);
        model.ToggleProjectCommand.Execute(group);
        Assert.That(group.IsExpanded, Is.False);

        await model.InitializeAsync();

        Assert.That(model.Projects.Single(item => item.Key == group.Key), Is.SameAs(group),
                    "重建必须复用原分组对象。");
        Assert.That(group.IsExpanded, Is.False, "重建不得重置展开状态。");
        Assert.That(group.Sessions.Select(session => session.Id).OrderBy(id => id, StringComparer.Ordinal),
                    Is.EqualTo(new[] { id1, id2 }.OrderBy(id => id, StringComparer.Ordinal)),
                    "重建后同项目成员必须完整。");
    }

    [Test]
    public async Task StartupRoundRefusesToWriteWhenStoreSitsInsideSandboxAdditionalWriteRoot()
    {
        var fixture = await Fixture.CreateAsync();
        // 沙箱启用且整个 fixture 根（含 store）是额外写根：store 不在任何日志的 WorkspaceRoot 内，
        // Core 的逐日志校验发现不了，必须由 Desktop 在写入前拒绝。
        var root    = Path.GetDirectoryName(fixture.Store)!;
        var user    = await UserConfigStore.LoadAsync(fixture.Config, CancellationToken.None);
        await UserConfigStore.SaveAsync(fixture.Config, user with
        {
            Settings = (user.Settings ?? new UserConfigSettings()) with
            {
                WindowsSandbox = new WindowsSandboxSettings { Enabled = true, AdditionalWriteRoots = [root] }
            }
        }, CancellationToken.None);
        var id     = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        var before = SnapshotStore(fixture.Store);

        await using var model = fixture.Window();
        await model.StartAsync();

        Assert.That(SnapshotStore(fixture.Store), Is.EqualTo(before),
                    "保护拒绝前后目录内文件集与字节必须完全不变：不得创建目录册、锁或追加日志。");
        Assert.That(model.OrganizeNotice, Does.Contain("lies inside"), "拒绝原因必须进入整理摘要。");
        var entries = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(entries.Single().Session!.ProjectId, Is.Null, "整理不得追加归属。");
        var page = model.Sessions.Single(session => session.Id == id);
        Assert.That(page.ProjectId, Is.Null);
        var group = model.Projects.Single(item => item.Key == PendingKey(fixture.Store, fixture.First));
        Assert.That(group.Name, Does.StartWith("整理未完成"));
        Assert.That(group.Detail, Does.Contain("lies inside"), "只读历史可见且未完成组带拒绝原因。");
    }

    [Test]
    public async Task SameRootAcrossTwoStoresKeepsPendingGroupsAndIssuesIsolated()
    {
        var             fixture     = await Fixture.CreateAsync();
        var             secondStore = Path.Combine(Path.GetDirectoryName(fixture.Store)!, "sessions-2");
        var             oldId       = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        var             newId       = await CommitLegacySessionAsync(secondStore, fixture.First);
        await using var model       = fixture.Window();
        await using (var gate = new FileStream(Path.Combine(fixture.Store, oldId + ".lock"), FileMode.Open,
                                               FileAccess.ReadWrite, FileShare.None))
        {
            await model.StartAsync();
            // 前置：旧 store 的未绑定行已按目录成组并带本 store 的待处理原因。
            var oldGroup = model.Projects.Single(item => item.Key == PendingKey(fixture.Store, fixture.First));
            Assert.That(oldGroup.Sessions.Single().StoreDirectory, Is.EqualTo(fixture.Store));
            Assert.That(oldGroup.Detail, Does.Contain("待处理"));
        }

        await using (var gate = new FileStream(Path.Combine(secondStore, newId + ".lock"), FileMode.Open,
                                               FileAccess.ReadWrite, FileShare.None))
        {
            var user = await UserConfigStore.LoadAsync(fixture.Config, CancellationToken.None);
            await UserConfigStore.SaveAsync(fixture.Config, user with
            {
                Settings = (user.Settings ?? new UserConfigSettings()) with { SessionStoreDirectory = secondStore }
            }, CancellationToken.None);
            await model.RefreshAsync();
            if (model.OrganizeRoundCompletion is { } organizeRound)
                await organizeRound.WaitAsync(TimeSpan.FromSeconds(60));
            await WaitUntilAsync(() => model.Projects.Any(item =>
                                                              item.Key == PendingKey(secondStore, fixture.First) &&
                                                              item.Detail?.Contains("待处理") == true),
                                 "新 store 的未完成组未带原因。");
        }

        var current = model.Projects.Single(item => item.Key == PendingKey(secondStore, fixture.First));
        Assert.That(current.Sessions.Select(session => session.StoreDirectory), Is.EqualTo(new[] { secondStore }),
                    "新 store 组只含新 store 的行。");
        var stale = model.Projects.Single(item => item.Key == PendingKey(fixture.Store, fixture.First));
        Assert.That(stale.Sessions.Select(session => session.StoreDirectory), Is.EqualTo(new[] { fixture.Store }),
                    "旧 store 组只含旧 store 的行。");
        Assert.That(stale.Detail, Is.Null, "旧 store 的组不得串用新 store 的整理原因。");
        Assert.That(stale.Name, Is.Not.StartsWith("整理未完成"));
    }

    [Test]
    public async Task RoundSkipsWritesWithObservableNoticeWhenResolvedStoreDriftsFromCapturedStore()
    {
        var fixture = await Fixture.CreateAsync();
        await CommitLegacySessionAsync(fixture.Store, fixture.First);
        // 首导空格使轻量解析视为相对路径并拼上 cwd，而受保护解析会 trim：两者不一致必须跳过写入并给出可见原因。
        var user = await UserConfigStore.LoadAsync(fixture.Config, CancellationToken.None);
        await UserConfigStore.SaveAsync(fixture.Config, user with
        {
            Settings = (user.Settings ?? new UserConfigSettings()) with
            {
                SessionStoreDirectory = " " + fixture.Store
            }
        }, CancellationToken.None);
        var before = SnapshotStore(fixture.Store);

        await using var model = fixture.Window();
        await model.StartAsync();

        Assert.That(SnapshotStore(fixture.Store), Is.EqualTo(before), "解析不一致时不得写入捕获的 store。");
        Assert.That(model.OrganizeNotice, Does.Contain("不一致"), "跳过必须给出可观察的未完成原因，而非静默成功。");
        var entries = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(entries.Single().Session!.ProjectId, Is.Null, "未写入即未绑定。");
    }

    /// <summary>
    ///     <para>未归属旧日志的侧栏分组键：长度前缀分隔 store 与执行目录，与 MainWindowViewModel 的构造一致。</para>
    ///     <para>Group key for unbound legacy rows: a length prefix separates store and root, matching MainWindowViewModel.</para>
    /// </summary>
    private static string PendingKey(string store, string root)
    {
        var normalizedStore = ProjectRoots.Normalize(store);
        return "pending:" + normalizedStore.Length + ":" + normalizedStore + ProjectRoots.Normalize(root);
    }

    /// <summary>
    ///     <para>记录目录内全部文件的相对文件名与字节，用于断言拒绝整理前后完全无写入。</para>
    ///     <para>Records every file's name and bytes under the store to assert zero writes across a refused round.</para>
    /// </summary>
    private static IReadOnlyList<KeyValuePair<string, byte[]>> SnapshotStore(string store) =>
        Directory.GetFiles(store, "*", SearchOption.AllDirectories)
                 .OrderBy(path => path, StringComparer.Ordinal)
                 .Select(path => new KeyValuePair<string, byte[]>(Path.GetFileName(path), File.ReadAllBytes(path)))
                 .ToArray();

    private static async Task<string> CommitLegacySessionAsync(string store, string root)
    {
        var       session = new ChatSession(Guid.NewGuid().ToString("N"), root, Fixture.Identity);
        using var writer  = new SessionStoreWriter(store, session.Id);
        await writer.CommitAsync(session, new ConversationContext(new ContextOptions()), CancellationToken.None);
        return session.Id;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.That(condition(), Is.True, message);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string message)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(10);
        }

        Assert.That(await condition(), Is.True, message);
    }

    private sealed class Fixture(TestTempDir? temp = null)
        : OfflineWorkspacePair(temp is null ? "tinyharness-startup-organize-" : Path.Combine(temp.Root, "round-"),
                               "work-a", "work-b")
    {
        public static readonly SessionModelIdentity Identity =
            new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

        public          Credentials Credentials { get; } = new();
        public          int         Models      { get; private set; }

        public DesktopSessionFactory Factory => new((_, _) =>
        {
            Models++;
            return new Model();
        }, Credentials, Config) { UseLegacyStoreForTests = true };

        public MainWindowViewModel Window() => new(Factory, Config, action =>
        {
            action();
            return ValueTask.CompletedTask;
        }) { UseLegacyStoreForTests = true };

        public static async Task<Fixture> CreateAsync(TestTempDir? temp = null)
        {
            var fixture = new Fixture(temp);
            await fixture.PrepareAsync(Identity.Endpoint);
            return fixture;
        }
    }

    private sealed class Credentials : ICredentialStore
    {
        public int  Reads       { get; private set; }
        public bool IsSupported => true;

        public string? Read(string targetName)
        {
            Reads++;
            return "offline-fixture-key";
        }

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
