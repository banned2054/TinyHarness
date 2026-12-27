using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace TinyHarness.Desktop;

/// <summary>
///     <para>可选的有界历史性能记录，只接受固定事件和数值，后台写入且不影响正常加载。</para>
///     <para>Optional bounded history tracing: accepts only fixed events and numbers, writing in the background without affecting loading.</para>
/// </summary>
internal sealed class HistoryTrace : IDisposable
{
    private const int Capacity = 4096;
    private const int Limit = 20000;
    private readonly Channel<TraceEvent> _queue = Channel.CreateBounded<TraceEvent>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true
    });
    private readonly Stream _stream;
    private readonly Task _writer;
    private int _accepted;
    private int _dropped;
    private int _closed;
    private static long _nextSession;

    internal static HistoryTrace? Current { get; private set; }
    internal static bool Enabled => Current is not null;
    internal static long NewSession() => Enabled ? Interlocked.Increment(ref _nextSession) : 0;
    internal static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;
    internal static double Elapsed(long start) => start == 0 ? 0 : Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    internal HistoryTrace(Stream stream)
    {
        _stream = stream;
        _writer = Task.Run(WriteAsync);
    }

    internal static HistoryTrace? Open(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
        try
        {
            var name = $"tinyharness-history-{Guid.NewGuid():N}.jsonl";
            return new HistoryTrace(new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write,
                                                   FileShare.Read, 16384, FileOptions.Asynchronous));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static void Initialize() => Initialize(Environment.GetEnvironmentVariable("TINYHARNESS_HISTORY_TRACE"));

    internal static int Instance(object? value) =>
        value is null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);

    internal static void Item(TraceKind kind, ViewModels.ConversationItemViewModel item,
                              bool expanded = false, double height = 0, object? owner = null)
    {
        if (!Enabled) return;
        Record(new TraceEvent(kind, InstanceId: Instance(item), Owner: Instance(owner),
                              Row: ViewModels.ConversationItemViewModel.LogOrderKey(item.Seq, item.RecordIndex),
                              Expanded: expanded, Height: height));
    }

    internal static void Initialize(string? directory) => Current = Open(directory);

    internal static void Record(TraceEvent entry) => Current?.Enqueue(entry);

    internal void Enqueue(TraceEvent entry)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        if (entry.Timestamp == 0) entry = entry with { Timestamp = Stopwatch.GetTimestamp() };
        if (Interlocked.Increment(ref _accepted) > Limit || !_queue.Writer.TryWrite(entry))
            Interlocked.Increment(ref _dropped);
    }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (var entry in _queue.Reader.ReadAllAsync()) await WriteEntryAsync(entry);
            await WriteEntryAsync(new TraceEvent(TraceKind.Summary, Timestamp: Stopwatch.GetTimestamp(), Count: Volatile.Read(ref _dropped)));
            await _stream.FlushAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // 诊断介质不可用时不能中断正常会话；不输出异常文本。
        }
        finally
        {
            try { await _stream.DisposeAsync(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        }
    }

    private async Task WriteEntryAsync(TraceEvent e)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("event", e.Kind.ToString());
            json.WriteNumber("timestamp_ms", e.Timestamp * 1000.0 / Stopwatch.Frequency);
            json.WriteNumber("session", e.Session);
            json.WriteNumber("selection", e.Selection);
            json.WriteNumber("direction", e.Direction);
            json.WriteNumber("duration_ms", e.DurationMs);
            json.WriteNumber("bytes", e.Bytes);
            json.WriteNumber("count", e.Count);
            json.WriteNumber("allocated_bytes", e.AllocatedBytes);
            json.WriteNumber("process_allocated_bytes", e.ProcessAllocatedBytes);
            json.WriteNumber("heap_bytes", e.HeapBytes);
            json.WriteNumber("gc0", e.Gc0);
            json.WriteNumber("gc1", e.Gc1);
            json.WriteNumber("gc2", e.Gc2);
            json.WriteNumber("offset", Finite(e.Offset));
            json.WriteNumber("extent", Finite(e.Extent));
            json.WriteNumber("viewport", Finite(e.Viewport));
            json.WriteNumber("anchor_error", Finite(e.AnchorError));
            if (e.Kind == TraceKind.VisualWindow)
            {
                json.WriteNumber("mounted", e.Mounted);
                json.WriteNumber("headers", e.Headers);
                json.WriteNumber("blocks", 0);
                json.WriteNumber("visual_before", Finite(e.EarlierSpacer));
                json.WriteNumber("visual_after", Finite(e.LaterSpacer));
                json.WriteNumber("renderers", e.Renderers);
                json.WriteNumber("builders", e.Builders);
                json.WriteNumber("created", e.Created);
                json.WriteNumber("removed", e.Removed);
            }
            json.WriteNumber("anchor_y", Finite(e.AnchorY));
            json.WriteBoolean("anchor_valid", e.AnchorValid);
            json.WriteBoolean("following", e.Following);
            json.WriteBoolean("has_later", e.HasLater);
            json.WriteNumber("source", e.Source);
            json.WriteNumber("instance", e.InstanceId);
            json.WriteNumber("owner", e.Owner);
            json.WriteNumber("row", e.Row);
            json.WriteNumber("first", e.First);
            json.WriteNumber("last", e.Last);
            json.WriteNumber("revision", e.Revision);
            json.WriteNumber("delta", Finite(e.Delta));
            json.WriteNumber("height", Finite(e.Height));
            json.WriteBoolean("expanded", e.Expanded);
            if (e.Kind == TraceKind.GroupBounds)
            {
                json.WriteNumber("earlier_spacer", e.EarlierSpacer);
                json.WriteNumber("later_spacer", e.LaterSpacer);
            }
            json.WriteEndObject();
        }
        await _stream.WriteAsync(buffer.WrittenMemory);
        await _stream.WriteAsync("\n"u8.ToArray());
    }

    private static double Finite(double value) => double.IsFinite(value) ? value : 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _queue.Writer.TryComplete();
        _writer.GetAwaiter().GetResult();
    }

    internal static void Shutdown()
    {
        var trace = Current;
        Current = null;
        trace?.Dispose();
    }
}

internal enum TraceKind
{
    Selection, Catalog, Fresh, Page, Projection, FirstPage, FirstLayout, StableLayout, Layout, Scroll, Summary,
    Wheel, Anchor, Rebind, LostAnchor, GroupBounds, GroupRequest, GroupRead, GroupCommit, Evict,
    Reasoning, Segment, Tool, Group, Attach, Detach, MarkdownSize, VisualWindow
}

internal readonly record struct TraceEvent(
    TraceKind Kind, long Timestamp = 0, long Session = 0, long Selection = 0, int Direction = 0,
    double DurationMs = 0, long Bytes = 0, int Count = 0, long AllocatedBytes = 0,
    int Gc0 = 0, int Gc1 = 0, int Gc2 = 0, double Offset = 0, double Extent = 0,
    double Viewport = 0, double AnchorY = 0, bool AnchorValid = false, bool Following = false,
    bool HasLater = false, int Source = 0, long ProcessAllocatedBytes = 0, long HeapBytes = 0,
    int InstanceId = 0, int Owner = 0, long Row = 0, long First = 0, long Last = 0, int Revision = 0,
    double Delta = 0, double Height = 0, bool Expanded = false, double EarlierSpacer = 0, double LaterSpacer = 0,
    double AnchorError = 0, int Mounted = 0, int Headers = 0, int Renderers = 0, int Builders = 0,
    int Created = 0, int Removed = 0);
