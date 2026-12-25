using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.IndexProbe;

internal static partial class Program
{
    private const int R2DPageItems = 200;
    private const int R2DPageBytes = 8 * 1024 * 1024;

    /// <summary>
    ///     <para>
    ///         在全新独立 OS 进程内对既有隔离 v3 库执行一次只读冷开测量（openMs 与查询分段计时分开，
    ///         分配/GC 采样覆盖完整目标操作含连接打开，后置摘要在采样外计算）；输出单行制表符分隔字段。
    ///     </para>
    ///     <para>
    ///         Runs one read-only cold-open measurement on an existing isolated v3 database in a fresh OS process,
    ///         reporting connection-open and query timings separately and sampling allocations/GC around the full
    ///         target operation; emits single-line tab-separated fields.
    ///     </para>
    /// </summary>
    private static async Task<int> ContentReadColdAsync(
        string storeDirectory, string sessionId, string operation, string parentStartTimestampText, long entryTimestamp)
    {
        if (!long.TryParse(parentStartTimestampText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                           out var parentStartTimestamp))
            throw new ArgumentException("A valid Stopwatch timestamp is required.", nameof(parentStartTimestampText));

        var startupMs   = Math.Max(0, Stopwatch.GetElapsedTime(parentStartTimestamp, entryTimestamp).TotalMilliseconds);
        var db          = new SessionContentDatabase(storeDirectory);
        double openMs   = 0;
        double listMs   = 0;
        double tailMs   = 0;
        double queryMs  = 0;
        double opMs     = 0;

        var gc0Before   = GC.CollectionCount(0);
        var gc1Before   = GC.CollectionCount(1);
        var gc2Before   = GC.CollectionCount(2);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);

        var entryCount = 0;
        var tailCount = 0;
        var toolCount = 0;
        var msgCount = 0;
        var partCount = 0;
        var boundary = 0;
        long commitPos = 0;
        long tailLastCommitPos = 0;
        string firstId = "-";
        string lastId = "-";
        string idsSha256 = "-";
        long synchronous = -1;

        switch (operation)
        {
            case "first-screen":
            {
                var tOpen = Stopwatch.GetTimestamp();
                await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
                openMs = Stopwatch.GetElapsedTime(tOpen).TotalMilliseconds;

                var tList = Stopwatch.GetTimestamp();
                var list = SessionContentQueryStore.ListSessions(conn, tx : null, limit : 50);
                listMs = Stopwatch.GetElapsedTime(tList).TotalMilliseconds;

                var tTail = Stopwatch.GetTimestamp();
                var tail = SessionContentQueryStore.SelectTail(
                    conn, null, sessionId, SessionContentWindowScope.Main, R2DPageItems, R2DPageBytes);
                tailMs = Stopwatch.GetElapsedTime(tTail).TotalMilliseconds;
                queryMs = listMs + tailMs;
                opMs = openMs + queryMs;

                entryCount = list.Items.Count;
                tailCount = tail.Items.Count;
                toolCount = -1;
                msgCount = -1;
                tailLastCommitPos = tail.SnapshotUpperCommitPosition;
                var tailIds = tail.Items.Select(i => i.DisplayEntryId).ToArray();
                firstId = tailIds.Length > 0 ? tailIds[0] : "-";
                lastId = tailIds.Length > 0 ? tailIds[^1] : "-";
                idsSha256 = Sha256Lines(tailIds);
                synchronous = ReadScalarInt64(conn, "PRAGMA synchronous;");
                break;
            }
            case "tail-only":
            {
                var tOpen = Stopwatch.GetTimestamp();
                await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
                openMs = Stopwatch.GetElapsedTime(tOpen).TotalMilliseconds;

                var tTail = Stopwatch.GetTimestamp();
                var tail = SessionContentQueryStore.SelectTail(
                    conn, null, sessionId, SessionContentWindowScope.Main, R2DPageItems, R2DPageBytes);
                tailMs = Stopwatch.GetElapsedTime(tTail).TotalMilliseconds;
                queryMs = tailMs;
                opMs = openMs + tailMs;
                tailCount = tail.Items.Count;
                tailLastCommitPos = tail.SnapshotUpperCommitPosition;
                var tailIds = tail.Items.Select(i => i.DisplayEntryId).ToArray();
                firstId = tailIds.Length > 0 ? tailIds[0] : "-";
                lastId = tailIds.Length > 0 ? tailIds[^1] : "-";
                idsSha256 = Sha256Lines(tailIds);
                synchronous = ReadScalarInt64(conn, "PRAGMA synchronous;");
                break;
            }
            case "reader-full":
            {
                await using var store = new SessionContentIncrementalStore(db);
                var t0 = Stopwatch.GetTimestamp();
                var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
                queryMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                opMs = queryMs;

                entryCount = snap.TimelineEntryCount;
                toolCount = snap.ToolCalls.Count;
                msgCount = snap.ProtocolMessageCount;
                boundary = snap.CompleteProtocolBoundary;
                commitPos = snap.LastCommitPosition;
                var invIds = snap.ToolCalls.Select(t => t.InvocationId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                idsSha256 = Sha256Lines(invIds);
                await using var checkConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
                synchronous = ReadScalarInt64(checkConn, "PRAGMA synchronous;");
                break;
            }
            case "strict-resume":
            {
                var tOpen = Stopwatch.GetTimestamp();
                await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
                openMs = Stopwatch.GetElapsedTime(tOpen).TotalMilliseconds;

                var t0 = Stopwatch.GetTimestamp();
                var snap = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, sessionId);
                tailMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                queryMs = tailMs;
                opMs = openMs + queryMs;

                msgCount = snap.EffectiveMessages.Count;
                partCount = snap.EffectiveMessages.Sum(m => m.Parts.Count);
                boundary = snap.CompleteProtocolBoundary;
                commitPos = snap.LastCommitPosition;
                toolCount = snap.UnsettledUnknownInvocationIds.Count;
                idsSha256 = Sha256Lines(snap.EffectiveMessages.Select(m => m.MessageId));
                synchronous = ReadScalarInt64(conn, "PRAGMA synchronous;");
                break;
            }
            case "timeline-all":
            {
                var tOpen = Stopwatch.GetTimestamp();
                await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
                openMs = Stopwatch.GetElapsedTime(tOpen).TotalMilliseconds;

                var t0 = Stopwatch.GetTimestamp();
                var ordered = ReadAllTimelineForward(conn, sessionId);
                queryMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                opMs = openMs + queryMs;

                entryCount = ordered.Count;
                firstId = ordered.Count > 0 ? ordered[0].DisplayEntryId : "-";
                lastId = ordered.Count > 0 ? ordered[^1].DisplayEntryId : "-";
                idsSha256 = Sha256Lines(ordered.Select(i => i.DisplayEntryId));
                synchronous = ReadScalarInt64(conn, "PRAGMA synchronous;");
                break;
            }
            default:
                throw new ArgumentException($"Unknown content-read-cold operation '{operation}'.");
        }

        var allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        var gc0Delta   = GC.CollectionCount(0) - gc0Before;
        var gc1Delta   = GC.CollectionCount(1) - gc1Before;
        var gc2Delta   = GC.CollectionCount(2) - gc2Before;

        using var proc = Process.GetCurrentProcess();
        var peakWsBytes = proc.PeakWorkingSet64;
        long startTicks = proc.StartTime.ToUniversalTime().Ticks;

        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"pid={Environment.ProcessId}\tstartTimeUtcTicks={startTicks}\tstartupMs={startupMs:F3}\t" +
            $"openMs={openMs:F3}\tlistMs={listMs:F3}\ttailMs={tailMs:F3}\tqueryMs={queryMs:F3}\topMs={opMs:F3}\t" +
            $"entryCount={entryCount}\tlistCount={entryCount}\ttailCount={tailCount}\ttoolCount={toolCount}\t" +
            $"msgCount={msgCount}\tpartCount={partCount}\tboundary={boundary}\tcommitPos={commitPos}\t" +
            $"tailUpperCommitPos={tailLastCommitPos}\tfirstId={firstId}\tlastId={lastId}\tidsSha256={idsSha256}\t" +
            $"synchronous={synchronous}\tpeakWsBytes={peakWsBytes}\tallocBytes={allocDelta}\t" +
            $"gc0={gc0Delta}\tgc1={gc1Delta}\tgc2={gc2Delta}\t" +
            $"framework={RuntimeInformation.FrameworkDescription}\tarch={RuntimeInformation.ProcessArchitecture}\t" +
            $"logicalCpu={Environment.ProcessorCount}"));
        return 0;
    }

    /// <summary>
    ///     <para>同进程热读取基准：复用已核验连接（<c>reader-full</c> 复用 store 实例），先预热 5 次再执行指定次数测量，逐次核对非空结果。</para>
    ///     <para>Same-process warm-read benchmark reusing a verified connection (and store for reader-full), with 5 warmup calls followed by measured repeats.</para>
    /// </summary>
    private static async Task<int> ContentReadWarmAsync(
        string storeDirectory, string sessionId, string operation, int repeats)
    {
        if (repeats <= 0) throw new ArgumentException("repeats must be positive.");
        var db = new SessionContentDatabase(storeDirectory);
        var latMs = new List<double>(repeats);
        long checksum = 0;
        long synchronous = -1;

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        synchronous = ReadScalarInt64(conn, "PRAGMA synchronous;");

        async Task<long> RunOnceAsync()
        {
            switch (operation)
            {
                case "first-screen":
                {
                    var list = SessionContentQueryStore.ListSessions(conn, null, 50);
                    var tail = SessionContentQueryStore.SelectTail(
                        conn, null, sessionId, SessionContentWindowScope.Main, R2DPageItems, R2DPageBytes);
                    return list.Items.Count + tail.Items.Count + (tail.Items.Count > 0 ? 1 : 0);
                }
                case "tail-only":
                {
                    var tail = SessionContentQueryStore.SelectTail(
                        conn, null, sessionId, SessionContentWindowScope.Main, R2DPageItems, R2DPageBytes);
                    return tail.Items.Count;
                }
                case "list-sessions":
                {
                    var list = SessionContentQueryStore.ListSessions(conn, null, 50);
                    return list.Items.Count;
                }
                case "strict-resume":
                {
                    var snap = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, sessionId);
                    return snap.EffectiveMessages.Count + snap.EffectiveMessages.Sum(m => m.Parts.Count);
                }
                case "timeline-all":
                {
                    var items = ReadAllTimelineForward(conn, sessionId);
                    return items.Count;
                }
                case "reader-full":
                {
                    await using var store = new SessionContentIncrementalStore(db);
                    var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
                    return snap.ToolCalls.Count + snap.TimelineEntryCount;
                }
                default:
                    throw new ArgumentException($"Unknown warm operation '{operation}'.");
            }
        }

        for (var w = 0; w < 5; w++)
            checksum += await RunOnceAsync().ConfigureAwait(false);

        for (var i = 0; i < repeats; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var result = await RunOnceAsync().ConfigureAwait(false);
            latMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            checksum += result;
        }

        var sorted = latMs.OrderBy(x => x).ToArray();
        var p50 = sorted[(int)Math.Ceiling(sorted.Length * 0.50) - 1];
        var p95 = sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];

        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"operation={operation}\trepeats={repeats}\tmedianMs={p50:F4}\tminMs={sorted[0]:F4}\tmaxMs={sorted[^1]:F4}\t" +
            $"p95Ms={p95:F4}\tsynchronous={synchronous}\tchecksum={checksum}"));
        return 0;
    }

    private static List<SessionContentTimelineEntry> ReadAllTimelineForward(SqliteConnection conn, string sessionId)
    {
        var pages = new List<SessionContentTimelineWindowResult>();
        var cur = SessionContentQueryStore.SelectTail(
            conn, null, sessionId, SessionContentWindowScope.Main, R2DPageItems, R2DPageBytes);
        pages.Add(cur);
        while (cur.HasEarlier)
        {
            if (cur.EarlierCursor is null)
                throw new InvalidDataException("HasEarlier=true but EarlierCursor is null.");
            cur = SessionContentQueryStore.ReadEarlier(conn, null, cur.EarlierCursor, R2DPageItems, R2DPageBytes);
            pages.Add(cur);
        }

        pages.Reverse();
        var all = new List<SessionContentTimelineEntry>();
        foreach (var page in pages) all.AddRange(page.Items);
        for (var i = 1; i < all.Count; i++)
        {
            if (all[i].FirstPosition.CompareTo(all[i - 1].FirstPosition) <= 0)
                throw new InvalidDataException($"Timeline order violation at {i}.");
        }

        if (all.Select(i => i.DisplayEntryId).Distinct(StringComparer.Ordinal).Count() != all.Count)
            throw new InvalidDataException("Duplicate DisplayEntryId during timeline traversal.");
        return all;
    }

    private static long ReadScalarInt64(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string Sha256Lines(IEnumerable<string> lines) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
}
