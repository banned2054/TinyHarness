global using NUnit.Framework;
using System.Diagnostics;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests.SessionStorage.R2D;

namespace TinyHarness.Desktop.Tests;

[TestFixture, NonParallelizable]
public sealed class DesktopR4AcceptanceMeasurements
{
    private const string Id = "00000000000000000000000000005928";
    private const string ShortId = "10000000000000000000000000001050";
    private static string Root => Environment.GetEnvironmentVariable("R4D_DATA") ??
                                  throw new InvalidOperationException("Set R4D_DATA to an isolated dataset directory.");

    [Test, Explicit("Create a fresh R4 dataset once before measuring")]
    public async Task Seed()
    {
        if (Directory.Exists(Root)) throw new IOException("Dataset directory already exists.");
        var data = await R2DDatasets.BuildJsonlLongRunAsync(Path.Combine(Root, "json"), Id, true, 62_155_466, 3_085);
        var rows = data.Manifest.Group;
        Assert.That(rows.Count, Is.EqualTo(874));
        Assert.That(rows.Count(x => x.Kind == "process"), Is.EqualTo(402));
        Assert.That(rows.Count(x => x.Kind == "tool"), Is.EqualTo(472));
        Assert.That(rows.Count(x => x.State == "ConfirmedResult"), Is.EqualTo(469));
        Assert.That(rows.Count(x => x.NotStartedReason != null), Is.EqualTo(3));
        Assert.That(rows.Count(x => x.ToolName == "apply_patch"), Is.EqualTo(38));
        Assert.That(rows.Count(x => x.ToolName == "write_file"), Is.EqualTo(8));
        await R2DDatasets.BuildSqliteFromManifestAsync(Path.Combine(Root, "v3"), data.Manifest);
        await R2DDatasets.BuildJsonlReadOnlyAsync(Path.Combine(Root, "short"), ShortId, 10, 50);
        var sid = await R2DDatasets.BuildSqliteReadOnlyAsync(Path.Combine(Root, "multi"), 10, 50);
        await File.WriteAllTextAsync(Path.Combine(Root, "sid"), sid);
        await File.WriteAllLinesAsync(Path.Combine(Root, "keys"), rows.Select(x =>
            x.Kind == "process" ? $"{x.JsonlHistoryId}\t{x.DisplayEntryId}\t" :
            $"{data.Manifest.RunId}:{x.InvocationId}\t{data.Manifest.RunId}:{x.InvocationId}\t{x.ToolName}"));
    }

    [Test, Explicit("Run once per fresh test host")]
    public Task JsonLong() => MeasureAsync(false);

    [Test, Explicit("Run once per fresh test host")]
    public Task ContentLong() => MeasureAsync(true);

    [Test, Explicit("Reopen JSONL pages in a warm test host")]
    public Task JsonReopens() => ReopenAsync(false);

    [Test, Explicit("Reopen isolated pages in a warm test host")]
    public Task ContentReopens() => ReopenAsync(true);

    private static async Task ReopenAsync(bool content)
    {
        for (var i = 0; i <= 30; i++)
            await MeasureAsync(content, firstOnly: true);
    }

    private static void Report(string metric, double value) =>
        TestContext.Out.WriteLine(FormattableString.Invariant($"R4D {Environment.ProcessId} {metric} {value:F4}"));

    private static async Task MeasureAsync(bool content, bool firstOnly = false)
    {
        var store = Path.Combine(Root, content ? "v3" : "json");
        await using var manager = new DesktopSessionManager();
        var page = new SessionViewModel(manager, new DesktopSessionFactory(), Root, Id, store, dispatch: action =>
        {
            action();
            return ValueTask.CompletedTask;
        })
        {
            IsolatedDatabase = content ? new SessionContentDatabase(store) : null,
            ModelOptions = [new ModelChoice("offline", "offline")]
        };
        HistoryTrace.Initialize();
        try
        {
            var sw = Stopwatch.StartNew();
            page.IsSelected = true;
            await page.EnsureMetadataLoadedAsync();
            await page.EnsureHistoryLoadedAsync();
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(60));
            Report("open", sw.Elapsed.TotalMilliseconds);
            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            Report("mounted", group.Items.Count);
            Assert.That(group.Items.Count, Is.LessThan(874));
            var lines = await File.ReadAllLinesAsync(Path.Combine(Root, "keys"));
            var entries = lines.Select(x => x.Split('\t')).ToArray();
            var keys = entries.Select(x => x[content ? 1 : 0]).ToArray();
            var names = entries.ToDictionary(x => x[content ? 1 : 0], x => x[2]);
            Assert.That(keys.Distinct().Count(), Is.EqualTo(874));
            for (var i = 0; i < 7; i++)
            {
                sw.Restart();
                await Task.Yield();
                Report("yield", sw.Elapsed.TotalMilliseconds);
                sw.Restart();
                page.IsSelected = false;
                page.IsSelected = true;
                await page.EnsureHistoryLoadedAsync();
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                Report("select", sw.Elapsed.TotalMilliseconds);
                sw.Restart();
                if (group.IsExpanded) group.ToggleCommand.Execute(null);
                group.ToggleCommand.Execute(null);
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                Report(i == 0 ? "expand" : "cycle", sw.Elapsed.TotalMilliseconds);
                if (firstOnly) return;
                foreach (var earlier in new[] { true, false })
                {
                    var seen = new HashSet<string>();
                    var elapsed = 0d;
                    for (var step = 0; step < 50; step++)
                    {
                        var ids = group.Items.Select(x => x is MessageItemViewModel m ? m.Id :
                            ((ToolActivityItemViewModel)x).CallId).ToArray();
                        Assert.That(ids, Is.EqualTo(keys.Skip(Array.IndexOf(keys, ids[0])).Take(ids.Length)));
                        var tools = group.Items.OfType<ToolActivityItemViewModel>();
                        Assert.That(tools.Select(t => t.Name), Is.EqualTo(ids.Select(id => names[id]).Where(n => n.Length > 0)));
                        seen.UnionWith(ids);
                        if (!(earlier ? group.HasEarlierItems : group.HasLaterItems)) break;
                        sw.Restart();
                        page.UpdateViewport(new TimelineViewport(600, earlier ? 0 : 11_400, 12_000, null, null));
                        await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                        elapsed += sw.Elapsed.TotalMilliseconds;
                    }
                    Assert.That(seen, Is.EquivalentTo(keys));
                    Assert.That(seen.Count(id => names[id] == "apply_patch"), Is.EqualTo(38));
                    Assert.That(seen.Count(id => names[id] == "write_file"), Is.EqualTo(8));
                    Report(earlier ? "back" : "forward", elapsed);
                }
            }
            using var process = Process.GetCurrentProcess();
            Report("peakMiB", process.PeakWorkingSet64 / 1048576d);
            Report("managedMiB", GC.GetTotalMemory(false) / 1048576d);
        }
        finally
        {
            HistoryTrace.Shutdown();
        }
    }

    [Test, Explicit("Compare warm reads on the seeded 10 x 50 dataset")]
    public async Task ShortReads()
    {
        var store = Path.Combine(Root, "short");
        var db = new SessionContentDatabase(Path.Combine(Root, "multi"));
        var sid = await File.ReadAllTextAsync(Path.Combine(Root, "sid"));
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(default);
        var expected = new List<string>();
        for (var run = 0; run < 10; run++)
        {
            expected.Add($"disp-u-{run}");
            expected.AddRange(Enumerable.Range(run * 50 + 1, 50).Select(n => $"disp-tool-{n}"));
            if (run < 9) expected.Add($"disp-fin-{run}");
        }

        for (var i = -1; i < 30; i++)
        {
            var sw = Stopwatch.StartNew();
            var catalog = await SessionHistoryCatalog.LoadAsync(store, ShortId, default);
            var request = new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                                   SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes);
            var jsonTail = await catalog!.ReadWindowAsync(request, default);
            var jsonFirst = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            var list = SessionContentQueryStore.ListSessions(conn, null, 50);
            var tail = SessionContentQueryStore.SelectTail(conn, null, sid, SessionContentWindowScope.Main, 200, 8 * 1024 * 1024);
            var sqlFirst = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            var session = await SessionStoreReader.ReadAsync(store, ShortId, default);
            var jsonFull = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            await using var reader = new SessionContentIncrementalStore(db);
            var snapshot = await reader.ReadSessionSnapshotAsync(sid, default);
            var sqlFull = sw.Elapsed.TotalMilliseconds;

            // JSONL 样本只有累计工具快照，没有独立历史行。
            Assert.That(catalog.Metadata.SessionId, Is.EqualTo(ShortId));
            Assert.That(catalog.EntryCount, Is.Zero);
            Assert.That(jsonTail.Items, Is.Empty);
            Assert.That(jsonTail.HasEarlier || jsonTail.HasLater, Is.False);
            Assert.That(list.Items.Single().SessionId, Is.EqualTo(sid));
            Assert.That(tail.Items.Select(x => x.DisplayEntryId), Is.EqualTo(expected.TakeLast(200)));
            Assert.That(session!.Id, Is.EqualTo(ShortId));
            var runs = session.Turns.SelectMany(t => t.Runs).ToArray();
            Assert.That(runs, Has.Length.EqualTo(10));
            Assert.That(runs.Select(r => r.ToolCalls?.Count), Is.All.EqualTo(50));
            Assert.That(snapshot.SessionId, Is.EqualTo(sid));
            Assert.That(snapshot.Runs, Has.Count.EqualTo(10));
            Assert.That(snapshot.ToolCalls, Has.Count.EqualTo(500));
            Assert.That(snapshot.TimelineEntryCount, Is.EqualTo(expected.Count));
            if (i < 0) continue;
            Report("jsonFirst", jsonFirst);
            Report("sqlFirst", sqlFirst);
            Report("jsonFull", jsonFull);
            Report("sqlFull", sqlFull);
        }
    }
}
