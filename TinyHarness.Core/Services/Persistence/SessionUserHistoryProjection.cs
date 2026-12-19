using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Models.Persistence;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>对账含图会话的首发与补充，按输入位置补齐缺失展示。</para>
///     <para>Reconciles turns and amendments with images, recovering missing display items at their input positions.</para>
/// </summary>
internal sealed class SessionUserHistoryProjection
{
    private readonly Dictionary<(long Sequence, int Index), InputSource> _sources = [];
    private readonly Dictionary<string, InputSource> _turns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InputSource> _amendments = new(StringComparer.Ordinal);
    private readonly HashSet<(string Turn, string Run)> _runs = [];
    private readonly Dictionary<Guid, InputSource> _images = [];
    private readonly Dictionary<(string Turn, string? Run, string Digest), Queue<InputSource>> _texts = [];
    private readonly HashSet<(long Sequence, int Index)> _boundHistory = [];
    private readonly HashSet<string> _imageTurns = new(StringComparer.Ordinal);
    private readonly HashSet<(string Turn, string Run)> _imageAmendmentRuns = [];
    private int _representedSources;
    private (long Sequence, int Index) _lastDisplayPosition;
    private bool _requiresRecovery;

    internal bool HasImages => _imageTurns.Count > 0;
    internal bool RequiresRecovery => _requiresRecovery || _representedSources != _sources.Count;
    internal IReadOnlyCollection<string> ImageTurnIds => _imageTurns;

    internal void FindImageSources(SessionLogBatch batch)
    {
        for (var index = 0; index < batch.Records.Count; index++)
        {
            var record = batch.Records[index];
            if (record.Kind != "user-input") continue;
            var turnId = record.Payload.GetProperty("turnId").GetString()!;
            _imageTurns.Add(turnId);
            if (batch.Records[index + 1] is { Kind: "run-amendment" } amendment)
                _imageAmendmentRuns.Add((turnId, amendment.Payload.GetProperty("runId").GetString()!));
        }
    }

    internal void Track(SessionLogBatch batch)
    {
        for (var index = 0; index < batch.Records.Count; index++)
        {
            var record = batch.Records[index];
            var position = (batch.Sequence, Index: index);
            switch (record.Kind)
            {
                case "turn":
                {
                    var turn = record.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogTurn)!;
                    if (!_imageTurns.Contains(turn.Id)) break;
                    var source = new InputSource(position, record.Id, true, turn.Id, null,
                                                 Digest(turn.UserInput), turn.ImageInputId);
                    if (!_turns.TryAdd(turn.Id, source)) break;
                    _sources.Add(position, source);
                    if (source.ImageId is { } imageId) _images.TryAdd(imageId, source);
                    break;
                }
                case "run":
                {
                    var turn = record.Payload.GetProperty("turnId").GetString()!;
                    if (!_imageTurns.Contains(turn)) break;
                    var run = record.Payload.GetProperty("run").GetProperty("id").GetString()!;
                    _runs.Add((turn, run));
                    if (!_turns.TryGetValue(turn, out var source) || source.RunId is not null) break;
                    source.RunId = run;
                    RegisterText(source);
                    break;
                }
                case "run-amendment":
                {
                    var amendment = record.Payload.Deserialize(SessionLogJsonContext.Default.RunAmendment)!;
                    if (amendment.CanonicalMessageIndex is not null ||
                        !_runs.Contains((amendment.TurnId, amendment.RunId)) ||
                        !IsImageRun(amendment.TurnId, amendment.RunId)) break;

                    var source = new InputSource(position, record.Id, false, amendment.TurnId, amendment.RunId,
                                                 Digest(amendment.DisplayText), amendment.ImageInputId);
                    if (!_amendments.TryAdd(amendment.Id, source)) break;
                    _sources.Add(position, source);
                    if (source.ImageId is { } imageId) _images.TryAdd(imageId, source);
                    else RegisterText(source);
                    break;
                }
                case "history":
                {
                    var kind = record.Payload.GetProperty("kind").GetString();
                    // 项目指令可在首条用户展示前提交；其余展示参与检查迟到输入跨越的位置。
                    if (kind == SessionHistoryKind.ProjectInstructions) break;
                    var displayPosition = kind == SessionHistoryKind.User
                        ? BindUserHistory(batch, index)?.Position ?? position
                        : position;
                    if (displayPosition.CompareTo(_lastDisplayPosition) < 0) _requiresRecovery = true;
                    _lastDisplayPosition = displayPosition;
                    break;
                }
            }
        }
    }

    internal bool ReplacesHistory(long sequence, int index) => _boundHistory.Contains((sequence, index));

    internal bool HasInput(long sequence, int index) => _sources.ContainsKey((sequence, index));

    /// <summary>
    ///     <para>
    ///         描述某个输入位置的轻量目录投影：来源记录、绑定的历史位置、Turn、Run 与图片来源，只含值。
    ///     </para>
    ///     <para>
    ///         Describes the lightweight catalog projection of one input position: source record, bound history
    ///         position, turn, run and image source, as plain values only.
    ///     </para>
    /// </summary>
    /// <param name="sequence">
    ///     <para>输入来源所在批次序号。</para>
    ///     <para>The batch sequence containing the input source.</para>
    /// </param>
    /// <param name="index">
    ///     <para>输入来源的批内位置。</para>
    ///     <para>The record position of the input source within its batch.</para>
    /// </param>
    internal UserInputCatalogProjection DescribeInput(long sequence, int index)
    {
        var source = _sources[(sequence, index)];
        return new UserInputCatalogProjection(source.RecordId,
                                              source.IsTurn,
                                              source.History?.Id,
                                              source.HistoryPosition,
                                              source.HistoryImageId,
                                              source.TurnId,
                                              source.RunId,
                                              source.ImageId,
                                              source.ImageId.HasValue && source.HistoryImageId is null);
    }

    internal SessionHistoryItem ProjectInput(SessionLogBatch batch, int index)
    {
        var source = _sources[(batch.Sequence, index)];
        if (source.History is { } history &&
            (source.ImageId is null || history.ImageInput is not null)) return history;

        var record = batch.Records[index];
        var textProperty = record.Kind == "turn" ? "userInput" : "displayText";
        var image = source.ImageId.HasValue
            ? batch.Records[index - 1].Payload.Deserialize(SessionImageJsonContext.Default.SessionImageInputFact)!.Input
            : null;
        if (source.History is { } previous) return previous with { ImageInput = image };

        return new SessionHistoryItem
        {
            Id               = record.Id,
            Sequence         = batch.Sequence,
            SessionId        = batch.SessionId,
            TurnId           = source.TurnId,
            RunId            = source.RunId,
            Kind             = SessionHistoryKind.User,
            Text             = record.Payload.GetProperty(textProperty).GetString(),
            ImageInput       = image,
            IsProjectedInput = true
        };
    }

    private InputSource? BindUserHistory(SessionLogBatch batch, int index)
    {
        var record = batch.Records[index];
        var payload = record.Payload;
        var turn = payload.GetProperty("turnId").GetString()!;
        if (!_imageTurns.Contains(turn) ||
            !payload.TryGetProperty("text", out var body) ||
            body.GetString() is not { } text) return null;

        var run = payload.TryGetProperty("runId", out var runValue) ? runValue.GetString() : null;
        var digest = Digest(text);
        var previous = index > 0 ? batch.Records[index - 1] : null;
        InputSource? candidate;
        if (payload.TryGetProperty("imageInput", out var image) && image.ValueKind == JsonValueKind.Object)
            _images.TryGetValue(image.GetProperty("id").GetGuid(), out candidate);
        else if (previous is { Kind: "audit" } && previous.Payload.GetProperty("kind").GetString() == "run.started")
            _turns.TryGetValue(turn, out candidate);
        else if (previous is { Kind: "run-amendment" } &&
                 (!previous.Payload.TryGetProperty("canonicalMessageIndex", out var messageIndex) ||
                  messageIndex.ValueKind == JsonValueKind.Null) &&
                 _amendments.TryGetValue(previous.Payload.GetProperty("id").GetString()!, out var inline) &&
                 inline.Digest == digest && inline.ImageId is null)
            candidate = inline;
        else
            candidate = FindTextSource(turn, run, digest);

        if (candidate is null ||
            candidate.TurnId != turn ||
            (run is not null && candidate.RunId != run) ||
            candidate.Digest != digest) return null;

        if (candidate.History is null)
        {
            var history = payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)!;
            candidate.History           = history;
            candidate.HistoryPosition   = (batch.Sequence, index);
            candidate.HistoryImageId    = history.ImageInput?.Id;
            _representedSources++;
            if (candidate.ImageId is not null && history.ImageInput is null)
                _requiresRecovery = true;
        }
        else
        {
            candidate.HistoryPosition = (batch.Sequence, index);
            candidate.HistoryImageId  = candidate.History.ImageInput?.Id;
            _requiresRecovery = true;
        }
        _boundHistory.Add((batch.Sequence, index));
        return candidate;
    }

    private bool IsImageRun(string turnId, string runId) =>
        _imageAmendmentRuns.Contains((turnId, runId)) ||
        (_turns.TryGetValue(turnId, out var turn) && turn.ImageId is not null && turn.RunId == runId);

    private InputSource? FindTextSource(string turn, string? run, string digest)
    {
        if (_texts.TryGetValue((turn, run, digest), out var candidates))
        {
            // 早期格式的纯文字展示没有补充 ID，按本次运行中相同正文的受理顺序对账。
            while (candidates.TryPeek(out var candidate))
            {
                if (candidate.History is null) return candidate;
                candidates.Dequeue();
            }
        }

        return run is null &&
               _turns.TryGetValue(turn, out var source) &&
               source.ImageId is null && source.Digest == digest
            ? source
            : null;
    }

    private void RegisterText(InputSource source)
    {
        if (source.ImageId is not null) return;
        var key = (source.TurnId, source.RunId, source.Digest);
        if (!_texts.TryGetValue(key, out var queue)) _texts.Add(key, queue = new Queue<InputSource>());
        queue.Enqueue(source);
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class InputSource((long Sequence, int Index) position, string recordId, bool isTurn, string turnId,
                                     string? runId, string digest, Guid? imageId)
    {
        internal (long Sequence, int Index) Position { get; } = position;
        internal string RecordId { get; } = recordId;
        internal bool   IsTurn   { get; } = isTurn;
        internal string TurnId   { get; } = turnId;
        internal string? RunId   { get; set; } = runId;
        internal string Digest   { get; } = digest;
        internal Guid?  ImageId  { get; } = imageId;
        internal SessionHistoryItem? History { get; set; }
        internal (long Sequence, int Index)? HistoryPosition { get; set; }
        internal Guid?                       HistoryImageId { get; set; }
    }
}

/// <summary>
///     <para>
///         输入位置在轻量目录中的投影描述；仅保存值，不持有已释放 JSON 文档的元素。
///     </para>
///     <para>
///         The lightweight catalog projection of an input position; stores only values and never retains elements of
///         a released JSON document.
///     </para>
/// </summary>
internal sealed record UserInputCatalogProjection(
    string SourceRecordId,
    bool   IsTurn,
    string? BoundHistoryId,
    (long Sequence, int Index)? BoundHistoryPosition,
    Guid?  BoundHistoryImageId,
    string TurnId,
    string? RunId,
    Guid?  ImageId,
    bool   NeedsImageFact);
