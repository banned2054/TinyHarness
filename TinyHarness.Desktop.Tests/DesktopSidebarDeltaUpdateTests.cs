using System.Collections.Specialized;
using System.ComponentModel;
using NUnit.Framework;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         侧栏差量更新契约：无变化刷新保持安静；索引循环轻量路径应用会话行但不重读目录册；
///         单行元数据变化只触及目标行。
///     </para>
///     <para>
///         Sidebar delta-update contracts: an unchanged refresh stays quiet; the index loop's lightweight path applies
///         session rows without reloading the catalog; a single-row metadata change only touches the target row.
///     </para>
/// </summary>
[TestFixture]
public sealed class DesktopSidebarDeltaUpdateTests
{
    /// <summary>
    ///     <para>
    ///         无变化刷新零扰动：SidebarRows 与项目菜单集合零事件，抽样行的权限属性零通知，
    ///         行数、行实例与选中保持不变。
    ///     </para>
    ///     <para>
    ///         An unchanged refresh is fully quiet: zero events on SidebarRows and the project menu, zero permission
    ///         notifications on sampled rows, with row count, row instances and selection preserved.
    ///     </para>
    /// </summary>
    [Test]
    public async Task UnchangedRefresh_StaysQuietOnSidebarRowsPermissionAndProjectMenu()
    {
        var fixture = await SidebarProjectFixture.CreateAsync("tinyharness-sidebar-delta-");
        var firstId = await WriteHostedSessionAsync(fixture.Store, fixture.First, fixture.FirstProjectId,
                                                                 0,
                                                                 CancellationToken.None);
        await WriteHostedSessionAsync(fixture.Store, fixture.Second, fixture.SecondProjectId, 1,
                                                   CancellationToken.None);
        await WriteHostedSessionAsync(fixture.Store, fixture.Third, fixture.ThirdProjectId, 2,
                                                   CancellationToken.None);
        await CommitLegacySessionAsync(fixture.Store, fixture.Scratch, CancellationToken.None);

        await using var model = fixture.Window();
        await model.InitializeAsync();

        Assert.That(model.Sessions, Has.Count.EqualTo(4), "前置：3 个绑定行与 1 个待初始化旧日志行全部加载。");
        var rowsBefore     = model.Sessions.ToArray();
        var sidebarBefore  = model.SidebarRows.ToArray();
        var selectedBefore = model.SelectedSession;
        Assert.That(sidebarBefore.Distinct().Count(), Is.EqualTo(sidebarBefore.Length), "前置：侧栏行无重复。");

        var sidebarCounter = new CollectionEventCounter(model.SidebarRows);
        var menuCounter    = new CollectionEventCounter(rowsBefore[0].ProjectMenuOptions);
        using var watches = new RowNotificationWatchCollection(rowsBefore.Take(3),
        [
            nameof(SessionViewModel.PermissionMode),
            nameof(SessionViewModel.PermissionPickerLabel)
        ]);

        await model.InitializeAsync();

        Assert.That(sidebarCounter.TotalEvents, Is.EqualTo(0), "无变化刷新不得扰动 SidebarRows 投影。");
        Assert.That(menuCounter.TotalEvents, Is.EqualTo(0),
                    "projectOptions 复用必须让项目菜单集合零事件。");
        foreach (var (row, counts) in watches.CountsByRow)
            Assert.That(counts, Is.Empty, $"行 {row.Id} 的权限属性不得发出通知。");
        Assert.That(model.Sessions.Count, Is.EqualTo(rowsBefore.Length), "行数必须不变：安静不得来自未加载。");
        Assert.That(model.Sessions.ToArray(), Is.EqualTo(rowsBefore), "刷新不得替换任何行实例。");
        Assert.That(model.SidebarRows.ToArray(), Is.EqualTo(sidebarBefore), "侧栏投影序列必须逐位不变。");
        Assert.That(model.SelectedSession, Is.SameAs(selectedBefore), "选中页必须跨刷新保持。");
    }

    /// <summary>
    ///     <para>
    ///         索引循环轻量路径应用会话行变化但不重读目录册：新增行进入正确分组且无重复，
    ///         目录册改名暂不应用；随后的目录册检查把组名收敛并复用分组实例。
    ///     </para>
    ///     <para>
    ///         The index loop's lightweight path applies session-row changes without reloading the catalog: the new row
    ///         joins the right group without duplicates while the rename stays unapplied; a following catalog check
    ///         converges the name and reuses the group instance.
    ///     </para>
    /// </summary>
    [Test]
    public async Task LightRefresh_AppliesSessionRowsWithoutCatalogReload()
    {
        var fixture = await SidebarProjectFixture.CreateAsync("tinyharness-sidebar-delta-");
        await fixture.SeedAsync(fixture.First, fixture.FirstProjectId, 0,
                                                   CancellationToken.None);


        await using var model = fixture.Window();
        await model.InitializeAsync();

        var group = model.Projects.Single(item => item.Project is { } project && project.Id == fixture.FirstProjectId);
        var oldName = group.Name;

        // 索引 bump：新增一份绑定日志并对账，只重建新增条目。
        var newId = await fixture.SeedAsync(fixture.First, fixture.FirstProjectId, 1,
                                                               CancellationToken.None);
            Assert.That(await DesktopSessionHistory.SessionIdsAsync(fixture.Store),
                        Is.EquivalentTo(model.Sessions.Select(row => row.Id).Append(newId)));

        // 目录册改名只落文件：不经 monitor 应用，轻路径也不重读目录册。
        var renamed = await RenameProjectAsync(fixture.Store, fixture.FirstProjectId, "差量改名项目",
                                               CancellationToken.None);

        await model.RefreshSessionListAsync(fixture.Store);

        Assert.That(model.Sessions.Count, Is.EqualTo(2), "轻路径必须应用新增会话行。");
        var newRow = model.Sessions.Single(session => session.Id == newId);
        Assert.That(model.Sessions.Count(session => session.Id   == newId), Is.EqualTo(1), "新增行不得重复。");
        var groupAfterLight =
            model.Projects.Single(item => item.Project is { } project && project.Id == fixture.FirstProjectId);
        Assert.That(groupAfterLight, Is.SameAs(group), "轻路径必须复用分组实例。");
        Assert.That(groupAfterLight.Sessions, Does.Contain(newRow), "新增会话行必须进入所属项目分组。");
        Assert.That(model.SidebarRows.Count(row => ReferenceEquals(row, newRow)), Is.EqualTo(1),
                    "侧栏投影中新增行必须恰好出现一次。");
        Assert.That(groupAfterLight.Name, Is.EqualTo(oldName),
                    "轻路径不重读目录册：改名不被本轮应用是有意契约，由目录册检查收敛。");

        await model.CheckProjectCatalogAsync(CancellationToken.None);

        Assert.That(model.Projects.Single(item => item.Project is { } project && project.Id == fixture.FirstProjectId),
                    Is.SameAs(group), "目录册收敛必须复用原分组实例。");
        Assert.That(group.Name, Is.EqualTo(renamed.Name), "目录册检查必须把组名收敛到改名结果。");
    }

    /// <summary>
    ///     <para>
    ///         单行摘要变化只触及目标行：目标行活动时间前进且实例保持，其余行零归属与活动通知；
    ///         SidebarRows 事件数仅记录不硬断言（活动变化不一定引发行移动，手动顺序主导）。
    ///     </para>
    ///     <para>
    ///         A single-summary change only touches the target row: its activity advances with the instance kept while
    ///         other rows raise no ownership or activity notifications; SidebarRows events are recorded, not asserted,
    ///         since activity changes do not necessarily move rows under manual ordering.
    ///     </para>
    /// </summary>
    [Test]
    public async Task SingleRowMetadataChange_OnlyTouchesTargetRow()
    {
        var fixture = await SidebarProjectFixture.CreateAsync("tinyharness-sidebar-delta-");
        var targetId = await WriteHostedSessionAsync(fixture.Store, fixture.First, fixture.FirstProjectId,
                                                                  0,
                                                                  CancellationToken.None);
        await WriteHostedSessionAsync(fixture.Store, fixture.Second, fixture.SecondProjectId, 1,
                                                   CancellationToken.None);
        await WriteHostedSessionAsync(fixture.Store, fixture.Third, fixture.ThirdProjectId, 2,
                                                   CancellationToken.None);

        await using var model = fixture.Window();
        await model.InitializeAsync();

        var targetRow      = model.Sessions.Single(session => session.Id == targetId);
        var quietRows      = model.Sessions.Where(session => session.Id  != targetId).ToArray();
        var baseline       = targetRow.LastActivityUtc;
        var sidebarCounter = new CollectionEventCounter(model.SidebarRows);
        using var watches = new RowNotificationWatchCollection(quietRows,
        [
            nameof(SessionViewModel.LastActivityUtc),
            nameof(SessionViewModel.ProjectId)
        ]);

        // 只推进目标行的索引摘要活动时间；来源标记不变，权威日志不动。
        await SidebarProjectFixture.ShiftActivityAsync(fixture.Store, targetId, 1);

        await model.InitializeAsync();

        Assert.That(model.Sessions.Single(session => session.Id == targetId), Is.SameAs(targetRow),
                    "刷新不得替换目标行实例。");
        Assert.That(targetRow.LastActivityUtc, Is.GreaterThan(baseline), "目标行活动时间必须前进。");
        foreach (var (row, counts) in watches.CountsByRow)
            Assert.That(counts, Is.Empty, $"行 {row.Id} 不得发出 LastActivityUtc/ProjectId 通知。");
        TestContext.Progress.WriteLine($"sidebar_rows_events_after_single_row_change={sidebarCounter.TotalEvents}");
    }

    /// <summary>
    ///     <para>
    ///         同一刷新周期内同时发生摘要活动时间推进与另一项目改名：项目名称收敛到改名结果、分组实例复用、会话行数不变，
    ///         且目标会话活动时间推进。
    ///     </para>
    ///     <para>
    ///         A summary activity advance and another project's rename in one refresh cycle converge the project name,
    ///         reuse the group instance, keep the session row count unchanged, and advance the target activity.
    ///     </para>
    /// </summary>
    [Test]
    public async Task SummaryChangeAndProjectRenameInSameCycle_ConvergeNameKeepGroupAndCount()
    {
        var fixture = await SidebarProjectFixture.CreateAsync("tinyharness-sidebar-delta-");
        try
        {
            var targetId = await fixture.SeedAsync(fixture.First, fixture.FirstProjectId, 0, CancellationToken.None);
            await fixture.SeedAsync(fixture.Second, fixture.SecondProjectId, 1, CancellationToken.None);

            await using (var model = fixture.Window())
            {
                await model.InitializeAsync();

                ProjectViewModel GroupById(string id) =>
                    model.Projects.Single(item => item.Project is { } project && project.Id == id);

                var group6               = GroupById(fixture.SecondProjectId);
                var rowCountBefore       = model.Sessions.Count;
                var targetRow            = model.Sessions.Single(session => session.Id == targetId);
                var targetActivityBefore = targetRow.LastActivityUtc;

                // 外部同时发生：另一会话摘要活动时间推进 1 小时，目标项目改名。
                await SidebarProjectFixture.ShiftActivityAsync(fixture.Store, targetId, 1);
                var renamed6 = await RenameProjectAsync(fixture.Store, fixture.SecondProjectId, "联合改名项目-06",
                                                        CancellationToken.None);

                await model.InitializeAsync();
                await model.CheckProjectCatalogAsync(CancellationToken.None);

                Assert.That(GroupById(fixture.SecondProjectId).Name, Is.EqualTo(renamed6.Name), "联合变化后组名必须收敛。");
                Assert.That(GroupById(fixture.SecondProjectId), Is.SameAs(group6), "联合变化仍必须复用原分组实例。");
                Assert.That(model.Sessions.Count, Is.EqualTo(rowCountBefore), "联合变化不改行数。");
                Assert.That(model.Sessions.Single(session => session.Id == targetId), Is.SameAs(targetRow),
                            "联合变化不得替换既有会话行实例。");
                Assert.That(targetRow.LastActivityUtc, Is.GreaterThan(targetActivityBefore),
                            "联合变化中目标摘要活动时间必须推进。");
            }
        }
        finally
        {
            await DeleteFixtureRootAsync(fixture.Store, "tinyharness-sidebar-delta-");
        }
    }

    /// <summary>
    ///     <para>
    ///         轻量刷新把目标会话摘要活动时间推进应用到目标行，其余行数量与 ID 集合保持不变。
    ///     </para>
    ///     <para>
    ///         The lightweight refresh applies the target summary's activity advance to the target row while every
    ///         other row's count and id set stay unchanged.
    ///     </para>
    /// </summary>
    [Test]
    public async Task LightRefresh_SummaryChange_AdvancesTargetActivityAndKeepsRowCounts()
    {
        var fixture = await SidebarProjectFixture.CreateAsync("tinyharness-sidebar-delta-");
        try
        {
            var targetId = await fixture.SeedAsync(fixture.First, fixture.FirstProjectId, 0, CancellationToken.None);
            await fixture.SeedAsync(fixture.Second, fixture.SecondProjectId, 1, CancellationToken.None);
            await fixture.SeedAsync(fixture.Third, fixture.ThirdProjectId, 2, CancellationToken.None);

            await using (var model = fixture.Window())
            {
                await model.InitializeAsync();

                var targetRow       = model.Sessions.Single(session => session.Id == targetId);
                var targetActivity  = targetRow.LastActivityUtc;
                var countBefore     = model.Sessions.Count;
                var otherIdsBefore  = model.Sessions.Where(session => session.Id != targetId)
                                                   .Select(session => session.Id)
                                                   .OrderBy(id => id, StringComparer.Ordinal)
                                                   .ToArray();

                await SidebarProjectFixture.ShiftActivityAsync(fixture.Store, targetId, 1);
                await model.RefreshSessionListAsync(fixture.Store);

                Assert.That(model.Sessions.Single(session => session.Id == targetId).LastActivityUtc,
                            Is.GreaterThan(targetActivity), "轻刷新必须把摘要活动时间推进到目标行。");
                Assert.That(model.Sessions.Count, Is.EqualTo(countBefore), "轻刷新不改行数。");
                var otherIdsAfter = model.Sessions.Where(session => session.Id != targetId)
                                                 .Select(session => session.Id)
                                                 .OrderBy(id => id, StringComparer.Ordinal)
                                                 .ToArray();
                Assert.That(otherIdsAfter, Is.EqualTo(otherIdsBefore), "轻刷新后其他行的数量与 ID 集合不变。");
            }
        }
        finally
        {
            await DeleteFixtureRootAsync(fixture.Store, "tinyharness-sidebar-delta-");
        }
    }

    /// <summary>
    ///     <para>在 ViewModel 释放后删除夹具临时根；仅对共享冲突尾延迟有界重试，超时或其他异常原样抛出。</para>
    ///     <para>
    ///         Deletes the fixture's temporary root after the ViewModel is released; retries only sharing-violation
    ///         tail delays within a bound and lets timeout or any other exception propagate.
    ///     </para>
    /// </summary>
    private static async Task DeleteFixtureRootAsync(string storeDirectory, string expectedPrefix)
    {
        var root     = Path.GetFullPath(Path.GetDirectoryName(storeDirectory)!);
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(Path.GetDirectoryName(root), tempRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(root).StartsWith(expectedPrefix, StringComparison.Ordinal) ||
            (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0))
            throw new InvalidOperationException($"Refusing to clean unexpected fixture directory '{root}'.");

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                return;
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 0x0020 && DateTime.UtcNow < deadline)
            {
                // 仅共享冲突（ERROR_SHARING_VIOLATION）在 ViewModel 释放后的句柄尾延迟窗口内重试，超时后原异常抛出。
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>以外部写者身份重读目录册并按当前修订号改名。</summary>
    private static async Task<Project> RenameProjectAsync(
        string store, string projectId, string newName, CancellationToken cancellationToken)
    {
        var path = await DesktopSessionHistory.DatabaseAsync(store);
        var catalog = await SessionStoreRuntimeOrganization.LoadProjectsAsync(path, cancellationToken);
        var project = catalog.Projects.Single(item => item.Id == projectId);
        return await SessionStoreRuntimeOrganization.RenameProjectAsync(path, projectId, newName, project.Revision, null, cancellationToken);
    }

    /// <summary>
    ///     <para>统计单个集合的全部变更事件次数。</para>
    ///     <para>Counts every collection-changed event raised by one collection.</para>
    /// </summary>
    private sealed class CollectionEventCounter : IDisposable
    {
        private readonly INotifyCollectionChanged _collection;

        public CollectionEventCounter(INotifyCollectionChanged collection)
        {
            _collection                  =  collection;
            collection.CollectionChanged += OnCollectionChanged;
        }

        public int TotalEvents { get; private set; }

        public void Dispose() => _collection.CollectionChanged -= OnCollectionChanged;

        private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => TotalEvents++;
    }

    /// <summary>
    ///     <para>批量挂接行通知计数；按行分桶统计被监视属性名的命中次数，未命中保持缺席。</para>
    ///     <para>
    ///         Batched row-notification counting; watched property hits are bucketed per row and misses stay absent.
    ///     </para>
    /// </summary>
    private sealed class RowNotificationWatchCollection : IDisposable
    {
        private readonly Dictionary<SessionViewModel, Dictionary<string, int>> _countsByRow = [];
        private readonly List<SessionViewModel>                                _rows        = [];
        private readonly HashSet<string>                                       _watched;

        public RowNotificationWatchCollection(IEnumerable<SessionViewModel> rows,
                                              IReadOnlyList<string>         watchedProperties)
        {
            _watched = [.. watchedProperties];
            foreach (var row in rows)
            {
                _rows.Add(row);
                _countsByRow[row]   =  [];
                row.PropertyChanged += OnRowPropertyChanged;
            }
        }

        public IReadOnlyDictionary<SessionViewModel, Dictionary<string, int>> CountsByRow => _countsByRow;

        public void Dispose()
        {
            foreach (var row in _rows) row.PropertyChanged -= OnRowPropertyChanged;
        }

        private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is not { } name  ||
                sender is not SessionViewModel row ||
                !_watched.Contains(name)           ||
                !_countsByRow.TryGetValue(row, out var counts))
                return;
            counts[name] = counts.GetValueOrDefault(name) + 1;
        }
    }

    /// <summary>
    ///     <para>经宿主提交一份最小合法会话日志；显式绑定或显式无项目。</para>
    ///     <para>Commits one minimal valid session log through the host; bound or explicitly no-project.</para>
    /// </summary>
    private static Task<string> WriteHostedSessionAsync(
        string store, string workspaceRoot, string? projectId, int index, CancellationToken cancellationToken) =>
        SidebarProjectFixture.WriteSessionAsync(store, workspaceRoot, projectId, "sidebar delta harness",
                                                $"sidebar delta session {index}", cancellationToken);

    /// <summary>
    ///     <para>直写无回合正文的旧格式日志，保留待初始化的归属状态。</para>
    ///     <para>Commits a legacy log without turns, leaving project assignment pending.</para>
    /// </summary>
    private static async Task<string> CommitLegacySessionAsync(
        string store, string root, CancellationToken cancellationToken)
    {
        var       session = new ChatSession(Guid.NewGuid().ToString("N"), root, SidebarProjectFixture.Identity);
        cancellationToken.ThrowIfCancellationRequested();
        await DesktopSessionHistory.CommitAsync(store, session);
        return session.Id;
    }
}
