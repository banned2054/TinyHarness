using System.Collections.Immutable;
using System.Text;
using TinyHarness.Core.Models.ChatCompletions;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>维护草稿的编辑位置、引用身份和附件准备状态。</para>
///     <para>Owns draft edit positions, reference identity and attachment preparation state.</para>
/// </summary>
internal sealed class ComposerImageDraft
{
    private const int UndoLimit = 12;
    private static readonly State Empty = new(string.Empty, ImmutableSortedDictionary<int, DraftImage>.Empty);
    private readonly List<State> _undo = [];
    private readonly List<State> _redo = [];
    private readonly List<Selection> _selections = [];
    private State _state = Empty;
    private Guid _inputId = Guid.NewGuid();
    private int _nextNumber;
    private int _generation;

    internal event Action<bool>? Changed;
    internal string Text => _state.Text;
    internal bool HasImages => _state.References.Count > 0;
    internal bool HasPendingPaste => _selections.Any(selection => selection.Valid && selection.PasteTurn is not null);
    internal bool HasContent => HasImages || !string.IsNullOrWhiteSpace(Text);
    internal bool CanSend => !HasPendingPaste && HasContent && Images.All(image => image.Prepared is not null);
    internal IReadOnlyList<DraftImage> Images => _state.References.Values.Distinct().OrderBy(image => image.Number).ToArray();

    internal Selection TrackSelection(int start, int end)
    {
        var selection = new Selection(Math.Min(start, end), Math.Max(start, end));
        _selections.Add(selection);
        return selection;
    }

    /// <summary>
    ///     <para>先占住粘贴位置并阻止发送，再允许异步读取剪贴板。</para>
    ///     <para>Reserves the paste position and blocks sending before the asynchronous clipboard read.</para>
    /// </summary>
    internal Selection TrackPaste(int start, int end)
    {
        var selection = TrackSelection(start, end);
        selection.PasteTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AdvancePasteQueue();
        Changed?.Invoke(false);
        return selection;
    }

    internal void ReleaseSelection(Selection selection)
    {
        if (!_selections.Remove(selection) || selection.PasteTurn is null) return;
        selection.Invalidate();
        AdvancePasteQueue();
        Changed?.Invoke(false);
    }

    internal void PasteText(Selection selection, string text) => Replace(selection.Start, selection.End, text, [], selection);

    internal void Reset(string text) => ReplaceAll(Empty with { Text = text }, 0);

    /// <summary>
    ///     <para>捕获当前草稿文本、图片引用映射与编号计数器，供发送失败或未落盘取消时无损回填。</para>
    ///     <para>Captures the current draft text, image reference map and numbering counter for lossless restoration on unpersisted failure or cancellation.</para>
    /// </summary>
    internal Snapshot CaptureSnapshot() => new(_state.Text, _state.References, _nextNumber);

    /// <summary>
    ///     <para>从快照无损恢复草稿内容与图片引用状态，清空选区及撤销栈并分配新的输入身份。</para>
    ///     <para>Restores draft text and image references from a snapshot, clearing selections and undo stacks while assigning a fresh input id.</para>
    /// </summary>
    internal void RestoreSnapshot(Snapshot snapshot) =>
        ReplaceAll(new State(snapshot.Text, snapshot.References), snapshot.NextNumber);

    private void ReplaceAll(State next, int nextNumber)
    {
        ClearSelections();
        _undo.Clear();
        _redo.Clear();
        _generation++;
        _nextNumber = nextNumber;
        Update(next);
    }

    internal void Replace(int start, int end, string text) => Replace(start, end, text, []);

    internal IReadOnlyList<DraftImage> InsertImages(
        int start, int end, IReadOnlyList<Func<CancellationToken, Task<DraftImageData>>> sources, Selection? paste = null)
    {
        var remaining = _state.References.Where(pair => pair.Key < start || pair.Key >= end).ToArray();
        if (remaining.Select(pair => pair.Value).Distinct().Count() + sources.Count > UserImageInput.MaxAttachments ||
            remaining.Length + sources.Count > UserImageInput.MaxReferences)
            throw new InvalidOperationException("此草稿最多包含 8 张图片及 16 处图片引用。");
        var images = sources.Select(source => new DraftImage(++_nextNumber, source)).ToArray();
        Replace(start, end, string.Concat(images.Select(image => image.Glyph)),
                images.Select((image, offset) => new KeyValuePair<int, DraftImage>(offset, image)).ToArray(), paste);
        return images;
    }

    /// <summary>
    ///     <para>按历史原图身份添加引用，已有附件须与历史描述一致。</para>
    ///     <para>Adds a reference by original image identity, requiring existing attachments to match the history metadata.</para>
    /// </summary>
    internal DraftImage ReinsertOriginal(UserImageAttachment original, Func<CancellationToken, Task<DraftImageData>> source)
    {
        var image = Images.FirstOrDefault(image => image.Id == original.Id);
        if (image is not null)
        {
            image.EnsureSameOriginal(original);
            InsertReference(Text.Length, Text.Length, image);
            return image;
        }

        if (Images.Count >= UserImageInput.MaxAttachments || _state.References.Count >= UserImageInput.MaxReferences)
            throw new InvalidOperationException("此草稿最多包含 8 张图片及 16 处图片引用。");
        image = new DraftImage(++_nextNumber, source, original);
        Replace(Text.Length, Text.Length, image.Glyph.ToString(), [new(0, image)]);
        return image;
    }

    internal void InsertReference(int start, int end, DraftImage image)
    {
        if (!Images.Contains(image)) throw new InvalidOperationException("此草稿已移除该原图。");
        var remaining = _state.References.Count(pair => pair.Key < start || pair.Key >= end);
        if (remaining >= UserImageInput.MaxReferences)
            throw new InvalidOperationException("此草稿最多包含 16 处图片引用。");
        Replace(start, end, image.Glyph.ToString(), [new(0, image)]);
    }

    internal void RemoveImage(DraftImage image)
    {
        if (!Images.Contains(image)) return;
        Remember();
        ClearSelections();
        var text = new StringBuilder(Text.Length);
        var references = ImmutableSortedDictionary.CreateBuilder<int, DraftImage>();
        for (var index = 0; index < Text.Length; index++)
        {
            if (_state.References.TryGetValue(index, out var current))
            {
                if (ReferenceEquals(image, current)) continue;
                references.Add(text.Length, current);
            }
            text.Append(Text[index]);
        }
        Update(new State(text.ToString(), references.ToImmutable()));
    }

    internal string CopyText(int start, int end)
    {
        var text = new StringBuilder(end - start);
        for (var i = start; i < end; i++)
            if (_state.References.TryGetValue(i, out var image)) text.Append(image.Label);
            else text.Append(Text[i]);
        return text.ToString();
    }

    internal void Undo() => Restore(_undo, _redo);
    internal void Redo() => Restore(_redo, _undo);

    internal ClipboardSlice Capture(int start, int end) =>
        new(Text[start..end], _state.References.Where(pair => pair.Key >= start && pair.Key < end)
                                    .Select(pair => new KeyValuePair<int, DraftImage>(pair.Key - start, pair.Value)).ToArray(),
            _generation);

    internal bool OwnsClipboardSlice(ClipboardSlice slice) => slice.Generation == _generation;

    internal bool TryPaste(int start, int end, ClipboardSlice slice, Selection? paste = null)
    {
        if (!OwnsClipboardSlice(slice)) return false;
        var byId = Images.ToDictionary(image => image.Id);
        var references = new List<KeyValuePair<int, DraftImage>>(slice.References.Count);
        foreach (var (position, image) in slice.References)
        {
            if (!byId.TryGetValue(image.Id, out var current))
            {
                byId.Add(image.Id, image);
                current = image;
            }
            if (!ReferenceEquals(current, image))
                current.EnsureSameOriginal(image.Original ?? image.Prepared?.Describe(image.Id, image.Number));
            references.Add(new(position, current));
        }

        var images = _state.References.Where(pair => pair.Key < start || pair.Key >= end)
                          .Select(pair => pair.Value).Concat(references.Select(pair => pair.Value)).ToArray();
        if (images.Length > UserImageInput.MaxReferences || images.Distinct().Count() > UserImageInput.MaxAttachments)
            throw new InvalidOperationException("此草稿最多包含 8 张图片及 16 处图片引用。");
        if (images.Distinct().Sum(image => image.Prepared?.Bytes.Length ?? 0) > UserImageInput.MaxInputImageBytes)
            throw new InvalidOperationException("粘贴后原图合计将超过 32 MiB。");
        var text = slice.Text.ToCharArray();
        foreach (var (position, image) in references) text[position] = image.Glyph;
        Replace(start, end, new string(text), references, paste);
        return true;
    }

    internal PreparedUserImageInput? Freeze()
    {
        if (HasPendingPaste) throw new InvalidOperationException("正在读取剪贴板，请稍后发送。");
        if (!HasImages) return null;
        var attachments = ImmutableArray.CreateBuilder<UserImageAttachment>();
        var originals = ImmutableDictionary.CreateBuilder<Guid, ImmutableArray<byte>>();
        foreach (var image in Images)
        {
            var data = image.Prepared ?? throw new InvalidOperationException($"{image.Label} {image.StateLabel}。");
            attachments.Add(data.Describe(image.Id, image.Number));
            originals.Add(image.Id, data.Bytes);
        }

        var parts = ImmutableArray.CreateBuilder<UserInputPart>();
        var start = 0;
        foreach (var (position, image) in _state.References)
        {
            if (start < position) parts.Add(UserInputPart.FromText(Text[start..position]));
            parts.Add(UserInputPart.FromImage(image.Id));
            start = position + 1;
        }
        if (start < Text.Length) parts.Add(UserInputPart.FromText(Text[start..]));
        var input = new UserImageInput(_inputId, parts.ToImmutable(), attachments.ToImmutable());
        input.ValidateAndGetText();
        return new PreparedUserImageInput(input, originals.ToImmutable());
    }

    internal async Task PrepareAsync(DraftImage image)
    {
        if (!Images.Contains(image) || image.Preparing || image.Prepared is not null) return;
        using var cancellation = new CancellationTokenSource();
        image.Preparation = cancellation;
        image.ResumePreparation = false;
        image.Error = null;
        Changed?.Invoke(false);
        try
        {
            var prepared = await image.Source(cancellation.Token);
            if (!ReferenceEquals(image.Preparation, cancellation) || cancellation.IsCancellationRequested) return;
            if (image.Original is { } original && !prepared.Matches(original))
                throw new InvalidDataException($"{image.Label} 的原图与历史记录不一致。");
            var size = Images.Where(other => !ReferenceEquals(image, other)).Sum(other => other.Prepared?.Bytes.Length ?? 0);
            if (size + prepared.Bytes.Length > UserImageInput.MaxInputImageBytes)
                throw new InvalidDataException("原图合计超过 32 MiB。");
            image.Prepared = prepared;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(image.Preparation, cancellation)) image.Error = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(image.Preparation, cancellation))
            {
                image.Preparation = null;
                Changed?.Invoke(false);
            }
        }
    }

    private void Replace(
        int start, int end, string text, IReadOnlyList<KeyValuePair<int, DraftImage>> inserted, Selection? paste = null)
    {
        var contentChanged = !Text.AsSpan(start, end - start).SequenceEqual(text.AsSpan()) ||
                             !_state.References.Where(pair => pair.Key >= start && pair.Key < end)
                                    .SequenceEqual(inserted.Select(pair => KeyValuePair.Create(start + pair.Key, pair.Value)));
        if (!contentChanged && paste is null) return;
        var delta = text.Length - (end - start);
        foreach (var selection in _selections)
        {
            if (!selection.Valid || ReferenceEquals(selection, paste)) continue;
            // 同一选区的连续粘贴只替换一次，后续内容接在第一次之后。
            if (paste is not null && selection.PasteTurn is not null && selection.Start == start && selection.End == end)
                selection.Start = selection.End = end + delta;
            else if (!contentChanged) continue;
            else if (end <= selection.Start)
            {
                selection.Start += delta;
                selection.End += delta;
            }
            else if (start < selection.End) selection.Invalidate();
        }
        if (!contentChanged) return;
        Remember();

        var refs = ImmutableSortedDictionary.CreateBuilder<int, DraftImage>();
        foreach (var (index, image) in _state.References)
            if (index < start) refs.Add(index, image);
            else if (index >= end) refs.Add(index + delta, image);
        foreach (var (offset, image) in inserted) refs.Add(start + offset, image);
        Update(new State(string.Concat(Text.AsSpan(0, start), text, Text.AsSpan(end)), refs.ToImmutable()));
    }

    private void Remember()
    {
        _undo.Add(_state);
        _redo.Clear();
        if (_undo.Count > UndoLimit) _undo.RemoveAt(0);
    }

    private void Restore(List<State> source, List<State> destination)
    {
        if (source.Count == 0) return;
        ClearSelections();
        var previous = source[^1];
        source.RemoveAt(source.Count - 1);
        destination.Add(_state);
        Update(previous);
    }

    private void Update(State next)
    {
        var previousImages = Images;
        _state = next;
        _inputId = Guid.NewGuid();
        var currentImages = Images;
        foreach (var removed in previousImages.Except(currentImages))
        {
            var preparation = removed.Preparation;
            if (preparation is null) continue;
            removed.ResumePreparation = true;
            removed.Preparation = null;
            preparation.Cancel();
        }
        while (_undo.Count > 0 &&
               currentImages.Concat(_undo.SelectMany(state => state.References.Values)).Distinct()
                            .Sum(image => (long)(image.Prepared?.Bytes.Length ?? 0)) > 2L * UserImageInput.MaxInputImageBytes)
            _undo.RemoveAt(0);
        AdvancePasteQueue();
        Changed?.Invoke(true);
        foreach (var image in currentImages.Where(image => image.ResumePreparation))
            _ = PrepareAsync(image);
    }

    private void ClearSelections()
    {
        foreach (var selection in _selections) selection.Invalidate();
        _selections.Clear();
    }

    private void AdvancePasteQueue() =>
        _selections.FirstOrDefault(selection => selection.Valid && selection.PasteTurn is not null)
                   ?.PasteTurn?.TrySetResult();

    private sealed record State(string Text, ImmutableSortedDictionary<int, DraftImage> References);

    /// <summary>
    ///     <para>草稿的无损快照，保存文本、图片引用映射与下一图片编号。</para>
    ///     <para>A lossless draft snapshot holding text, image reference mappings and the next image number.</para>
    /// </summary>
    internal sealed record Snapshot(string Text, ImmutableSortedDictionary<int, DraftImage> References, int NextNumber);

    internal sealed record ClipboardSlice(string Text, IReadOnlyList<KeyValuePair<int, DraftImage>> References, int Generation);

    internal sealed class Selection(int start, int end)
    {
        internal int Start { get; set; } = start;
        internal int End { get; set; } = end;
        internal bool Valid { get; private set; } = true;
        internal TaskCompletionSource? PasteTurn { get; set; }

        internal void Invalidate()
        {
            Valid = false;
            PasteTurn?.TrySetResult();
        }
    }
}

internal sealed class DraftImage(
    int number, Func<CancellationToken, Task<DraftImageData>> source, UserImageAttachment? original = null)
{
    internal Guid Id { get; } = original?.Id ?? Guid.NewGuid();
    internal UserImageAttachment? Original { get; } = original;
    internal int Number { get; } = number;
    internal char Glyph => Number <= 20 ? (char)('①' + Number - 1) : '◇';
    internal string Label => $"[图{Number}]";
    internal Func<CancellationToken, Task<DraftImageData>> Source { get; } = source;
    internal DraftImageData? Prepared { get; set; }
    internal CancellationTokenSource? Preparation { get; set; }
    internal bool ResumePreparation { get; set; }
    internal bool Preparing => Preparation is not null;
    internal string? Error { get; set; }
    internal string StateLabel => Prepared is not null ? "就绪" : Preparing ? "准备中" : Error ?? "等待准备";

    internal void EnsureSameOriginal(UserImageAttachment? other)
    {
        if (other is not null &&
            Id == other.Id &&
            (Original is { } original
                ? (original with { Number = other.Number }) == other
                : Prepared?.Matches(other) == true))
            return;
        throw new InvalidDataException($"{Label} 的原图身份与历史记录冲突。");
    }
}

internal sealed record DraftImageData(
    ImmutableArray<byte> Bytes, string MimeType, string Sha256, int Width, int Height, ImmutableArray<byte> Thumbnail)
{
    internal UserImageAttachment Describe(Guid id, int number) =>
        new(id, number, MimeType, Bytes.Length, Sha256, Width, Height);

    internal bool Matches(UserImageAttachment original) =>
        Bytes.Length == original.ByteLength &&
        MimeType == original.MimeType &&
        Sha256 == original.Sha256 &&
        Width == original.Width &&
        Height == original.Height;
}
