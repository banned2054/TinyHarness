using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;

namespace TinyHarness.Core.Services.Session;

internal sealed record ImageObservationSource(SessionImageInputFact Fact, UserImageAttachment Image)
{
    internal string Reference => ReferenceFor(Fact.Input.Id, Image.Id);
    internal static string ReferenceFor(Guid input, Guid image) => $"{input:N}/{image:N}";
}

internal sealed record ImageObservationSelection(
    ImmutableArray<ImageObservationSource> Sources, string Question, string? Background, string SourceText,
    bool SourceContainsImagePayload)
{
    internal const int MaxQuestion = 1024;
    internal const int MaxBackground = 2048;
    internal const int MaxSourceText = 4096;
    internal const int MaxArgumentBytes = 8192;
    internal const string Policy = "vision-model/original-v1";

    internal static ImageObservationSelection Parse(
        string json, IReadOnlyDictionary<string, ImageObservationSource> visible, ChatMessage? current,
        Func<string, bool> containsCredential)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxArgumentBytes)
            throw new InvalidDataException("inspect_media arguments exceed the 8192-byte limit.");

        using var document = ParseArguments(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("inspect_media arguments must be an object.");
        ImageObservationText.ValidateArguments(document.RootElement, containsCredential);

        var sources = ImmutableArray.CreateBuilder<ImageObservationSource>();
        var seenFields = new HashSet<string>(StringComparer.Ordinal);
        var seenRefs = new HashSet<string>(StringComparer.Ordinal);
        string? question = null;
        string? background = null;
        foreach (var field in document.RootElement.EnumerateObject())
        {
            if (!seenFields.Add(field.Name)) throw new InvalidDataException("Duplicate inspect_media argument.");
            switch (field.Name)
            {
                case "attachments" when field.Value.ValueKind == JsonValueKind.Array:
                    foreach (var item in field.Value.EnumerateArray())
                    {
                        if (sources.Count >= UserImageInput.MaxAttachments ||
                            item.ValueKind != JsonValueKind.String ||
                            item.GetString() is not { } id ||
                            !seenRefs.Add(id) ||
                            !visible.TryGetValue(id, out var source))
                            throw new InvalidDataException("Select 1–8 distinct image references from the current request.");
                        sources.Add(source);
                    }
                    break;
                case "question":
                    question = FieldText(field.Value, MaxQuestion);
                    break;
                case "context":
                    background = FieldText(field.Value, MaxBackground);
                    break;
                default:
                    throw new InvalidDataException("Unknown or invalid inspect_media argument.");
            }
        }
        if (sources.Count == 0 || string.IsNullOrWhiteSpace(question))
            throw new InvalidDataException("inspect_media requires image references and a non-empty question.");

        return Build(sources.ToImmutable(), question, background, current);
    }

    private static JsonDocument ParseArguments(string json)
    {
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed inspect_media JSON arguments.", ex);
        }
    }

    internal static ImageObservationSelection PreRead(SessionImageInputFact fact)
    {
        var sources = fact.Input.Parts.Where(part => part.AttachmentId.HasValue)
                          .Select(part => part.AttachmentId!.Value).Distinct()
                          .Select(id => new ImageObservationSource(fact, fact.Input.Attachments.Single(image => image.Id == id)))
                          .ToImmutableArray();
        var userText = string.Concat(fact.Input.Parts.Select(part => part.Text));
        var question = string.IsNullOrWhiteSpace(userText)
            ? "Describe the visible objects, layout, readable text and uncertainties."
            : "Observe the images to answer the user's question in the source text.";
        return Build(sources, question, null, null);
    }

    private static string FieldText(JsonElement value, int limit)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text || text.Length > limit)
            throw new InvalidDataException($"inspect_media text must be a string up to {limit} characters.");
        return text.Trim();
    }

    private static ImageObservationSelection Build(
        ImmutableArray<ImageObservationSource> sources, string question, string? background, ChatMessage? current)
    {
        var text = new StringBuilder();
        var sourceContainsImagePayload = false;
        var currentInput = current?.ImageInput?.Input;
        if (currentInput is not null)
        {
            if (sources.All(source => source.Fact.Input.Id != currentInput.Id))
            {
                var questionText = string.Concat(currentInput.Parts.Select(part => part.Text ?? "[unselected image]"));
                if (currentInput.Parts.Any(part => !string.IsNullOrWhiteSpace(part.Text)))
                    text.AppendLine("Current user question:").AppendLine(Excerpt(questionText, 1024, keepEnd: true));
            }
        }
        else if (current?.Content is { Length: > 0 } content)
        {
            text.AppendLine("Current user question:").AppendLine(Excerpt(content, 1024));
        }

        foreach (var group in sources.GroupBy(source => source.Fact.Input.Id).OrderByDescending(group => group.Key == currentInput?.Id))
        {
            var input = group.First().Fact.Input;
            var selected = group.ToDictionary(source => source.Image.Id);
            var isCurrent = currentInput?.Id == input.Id;
            var perTextLimit = isCurrent ? Math.Min(512, 2048 / Math.Max(1, input.Parts.Count(part => part.Text is not null))) : 512;
            text.AppendLine(isCurrent ? $"Current user image input {input.Id:N}:" : $"User image input {input.Id:N}:");
            for (var index = 0; index < input.Parts.Length; index++)
            {
                var part = input.Parts[index];
                if (part.AttachmentId is { } id)
                {
                    text.Append(selected.TryGetValue(id, out var source)
                        ? $"[{source.Image.Label} {source.Reference}]" : "[unselected image]");
                    continue;
                }

                var previous = index > 0 ? input.Parts[index - 1].AttachmentId : null;
                var next = index + 1 < input.Parts.Length ? input.Parts[index + 1].AttachmentId : null;
                var left = previous is { } before && selected.ContainsKey(before);
                var right = next is { } after && selected.ContainsKey(after);
                text.Append(isCurrent || left || right
                    ? Excerpt(part.Text!, perTextLimit, keepEnd: !left)
                    : "[text omitted]");
            }
            text.AppendLine();
        }
        return new ImageObservationSelection(sources, question, background, Bound(text.ToString(), MaxSourceText),
                                             sourceContainsImagePayload);

        string Excerpt(string value, int limit, bool keepEnd = false)
        {
            sourceContainsImagePayload |= ImageObservationText.ContainsImagePayload(value);
            return Bound(value, limit, keepEnd);
        }
    }

    internal static string Bound(string value, int limit, bool keepEnd = false)
    {
        if (value.Length <= limit) return value;
        const string omitted = "[… omitted …]";
        var count = limit - omitted.Length;
        if (keepEnd)
        {
            if (char.IsLowSurrogate(value[^count])) count--;
            return omitted + value[^count..];
        }
        if (char.IsHighSurrogate(value[count - 1])) count--;
        return value[..count] + omitted;
    }
}
