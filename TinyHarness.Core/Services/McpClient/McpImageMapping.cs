using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>显式 MCP 图片契约及对应工具声明的已验证限制。</para>
///     <para>An explicit MCP image contract and the validated limits of the selected tool's declaration.</para>
/// </summary>
internal sealed class McpImageMapping
{
    internal const int MaximumEncodedRequestBytes = 12 * 1024 * 1024;
    internal const int MaximumOriginalBytes = 8 * 1024 * 1024;
    private const int MaximumQuestionBytes = 24 * 1024;

    private readonly string[] _mimeTypes;
    private readonly int _minimumImages;
    private readonly int _maximumImages;
    private readonly int _minimumQuestionLength;
    private readonly int _maximumQuestionLength;
    private readonly int _maximumDataLength;
    private readonly int _maximumLabelLength;

    private McpImageMapping(string name, string[] mimeTypes, int minimumImages, int maximumImages,
                            int minimumQuestionLength, int maximumQuestionLength, int maximumDataLength,
                            int maximumLabelLength)
    {
        Name = name;
        _mimeTypes = mimeTypes;
        _minimumImages = minimumImages;
        _maximumImages = maximumImages;
        _minimumQuestionLength = minimumQuestionLength;
        _maximumQuestionLength = maximumQuestionLength;
        _maximumDataLength = maximumDataLength;
        _maximumLabelLength = maximumLabelLength;
    }

    internal string Name { get; }
    internal int MinimumImages => _minimumImages;
    internal int MaximumImages => _maximumImages;

    /// <summary>
    ///     <para>仅接受已实现的结构和约束，避免忽略会改变实际参数合法性的关键字。</para>
    ///     <para>Accepts the implemented shapes and constraints so keywords affecting argument validity are honored.</para>
    /// </summary>
    internal static McpImageMapping Bind(string name, JsonObject schema)
    {
        if (name is not ("image-v1" or "images-v1"))
            throw new InvalidDataException("The selected MCP image mapping is unsupported.");

        var single = name == "image-v1";
        var imageField = single ? "image" : "images";
        var fields = ObjectFields(schema, "$", ["question", imageField]);
        var question = Field(fields, "question");
        RequireType(question, "string", "question", "minLength", "maxLength");
        var minimumQuestion = Math.Max(1, Limit(question, "minLength", 0));
        var maximumQuestion = Limit(question, "maxLength", int.MaxValue);
        RequireRange(minimumQuestion, maximumQuestion, "question");

        var image = Field(fields, imageField);
        var minimum = 1;
        var maximum = 1;
        if (!single)
        {
            RequireType(image, "array", imageField, "items", "minItems", "maxItems");
            minimum = Math.Max(1, Limit(image, "minItems", 0));
            maximum = Math.Min(UserImageInput.MaxAttachments, Limit(image, "maxItems", int.MaxValue));
            RequireRange(minimum, maximum, imageField);
            image = Field(image, "items");
        }

        var imageFields = ObjectFields(image, imageField, single ? ["mimeType", "data"] : ["label", "mimeType", "data"]);
        var mime = Field(imageFields, "mimeType");
        RequireType(mime, "string", "mimeType", "enum");
        string[] types = ["image/png", "image/jpeg"];
        if (mime.TryGetPropertyValue("enum", out var allowed))
        {
            if (allowed is not JsonArray values ||
                values.Count == 0 ||
                values.Any(value => value is not JsonValue literal || !literal.TryGetValue<string>(out _)))
                throw new InvalidDataException("The MCP image schema has an invalid MIME enum.");

            var declared = values.Select(value => value!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            types = types.Where(declared.Contains).ToArray();
            if (types.Length == 0)
                throw new InvalidDataException("The MCP tool accepts no supported image MIME type.");
        }

        var data = Field(imageFields, "data");
        RequireType(data, "string", "data", "maxLength");
        var maximumData = Limit(data, "maxLength", int.MaxValue);
        RequireRange(4, maximumData, "data");
        var maximumLabel = int.MaxValue;
        if (!single)
        {
            var label = Field(imageFields, "label");
            RequireType(label, "string", "label", "maxLength");
            maximumLabel = Limit(label, "maxLength", int.MaxValue);
            RequireRange(1, maximumLabel, "label");
        }

        return new McpImageMapping(name, types, minimum, maximum, minimumQuestion, maximumQuestion,
                                   maximumData, maximumLabel);
    }

    /// <summary>
    ///     <para>冻结准确的外发文字与原件清单，先用元数据检查限制。</para>
    ///     <para>Freezes the exact outbound text and image manifest, checking limits from metadata first.</para>
    /// </summary>
    internal McpImagePayload Freeze(string question, IReadOnlyList<McpImageSelection> images,
                                    Func<McpImageSelection, CancellationToken, Task<byte[]>> readOriginal)
    {
        if (images.Count < _minimumImages || images.Count > _maximumImages)
            throw new InvalidDataException($"The selected MCP tool requires {_minimumImages}–{_maximumImages} images.");

        if (ImageObservationText.ContainsImagePayload(question))
            throw new InvalidDataException("The outbound MCP question contains image data or an image URL.");
        var questionLength = question.EnumerateRunes().Count();
        if (string.IsNullOrWhiteSpace(question) ||
            questionLength < _minimumQuestionLength ||
            questionLength > _maximumQuestionLength ||
            Encoding.UTF8.GetByteCount(question) > MaximumQuestionBytes)
            throw new InvalidDataException("The outbound question exceeds the limits of the selected MCP image tool.");

        long totalBytes = 0;
        var references = new HashSet<(Guid InputId, Guid AttachmentId)>();
        foreach (var image in images)
        {
            if (image.InputId == Guid.Empty ||
                image.Attachment.Id == Guid.Empty ||
                !references.Add((image.InputId, image.Attachment.Id)))
                throw new InvalidDataException("MCP image references must have distinct committed input and attachment identities.");
            if (!_mimeTypes.Contains(image.Attachment.MimeType, StringComparer.Ordinal))
                throw new InvalidDataException("The selected MCP tool does not accept an image's MIME type.");
            if (string.IsNullOrWhiteSpace(image.Label) ||
                image.Label.Any(char.IsControl) ||
                ImageObservationText.ContainsImagePayload(image.Label) ||
                image.Label.EnumerateRunes().Count() > _maximumLabelLength ||
                Encoding.UTF8.GetByteCount(image.Label) > 256)
                throw new InvalidDataException("An image label exceeds the limits of the selected MCP tool.");
            if (image.Attachment.ByteLength <= 0 ||
                image.Attachment.Base64Bytes > _maximumDataLength ||
                (totalBytes += image.Attachment.ByteLength) > MaximumOriginalBytes)
                throw new InvalidDataException("The selected images exceed the MCP image data limit.");
        }

        return new McpImagePayload(Name, question, [.. images], readOriginal);
    }

    private static JsonObject ObjectFields(JsonObject schema, string path, string[] fields)
    {
        RequireType(schema, "object", path, "properties", "required", "additionalProperties");
        if (schema.TryGetPropertyValue("additionalProperties", out var additional) &&
            (additional is not JsonValue value || !value.TryGetValue<bool>(out _)))
            throw new InvalidDataException($"The MCP image schema at {path} has unsupported additional properties.");

        var properties = Field(schema, "properties");
        if (schema["required"] is not JsonArray required ||
            required.Count != fields.Length ||
            !fields.All(field => required.Any(entry => entry is JsonValue name &&
                                                       name.TryGetValue<string>(out var text) && text == field)))
            throw new InvalidDataException($"The MCP image schema at {path} must require exactly {string.Join(", ", fields)}.");
        return properties;
    }

    private static JsonObject Field(JsonObject fields, string name) =>
        fields[name] as JsonObject ?? throw new InvalidDataException($"The MCP image schema is missing the object '{name}'.");

    private static void RequireType(JsonObject schema, string type, string path, params string[] constraints)
    {
        if (schema["type"] is not JsonValue value || !value.TryGetValue<string>(out var text) || text != type)
            throw new InvalidDataException($"The MCP image schema at {path} must declare type '{type}'.");

        if (schema.Any(entry => entry.Key is not ("type" or "description" or "title" or "$schema" or "$comment") &&
                                !constraints.Contains(entry.Key, StringComparer.Ordinal)))
            throw new InvalidDataException($"The MCP image schema at {path} contains an unsupported constraint.");
    }

    private static int Limit(JsonObject schema, string key, int fallback) =>
        !schema.TryGetPropertyValue(key, out var node) ? fallback :
        node is JsonValue value && value.TryGetValue<int>(out var limit) && limit >= 0 ? limit :
        throw new InvalidDataException($"The MCP image schema has an invalid '{key}' limit.");

    private static void RequireRange(int minimum, int maximum, string path)
    {
        if (minimum > maximum) throw new InvalidDataException($"The MCP image schema at {path} permits no supported value.");
    }
}

internal sealed record McpImageSelection(Guid InputId, string Label, UserImageAttachment Attachment);

/// <summary>
///     <para>宿主冻结的图片外发清单，原件只在准备发送时读取及编码。</para>
///     <para>A host-frozen image manifest. Originals are read and encoded when preparing to send.</para>
/// </summary>
internal sealed record McpImagePayload(
    string Mapping, string Question, ImmutableArray<McpImageSelection> Images,
    Func<McpImageSelection, CancellationToken, Task<byte[]>> ReadOriginal)
{
    internal async Task<McpImageArguments> EncodeAsync(CancellationToken cancellationToken)
    {
        var images = new JsonArray();
        var encoded = new string[Images.Length];
        for (var index = 0; index < Images.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = Images[index];
            var image = item.Attachment;
            var bytes = await ReadOriginal(item, cancellationToken).ConfigureAwait(false);
            if (bytes.Length != image.ByteLength ||
                Convert.ToHexStringLower(SHA256.HashData(bytes)) != image.Sha256)
                throw new InvalidDataException("An approved image no longer matches the original.");

            encoded[index] = Convert.ToBase64String(bytes);
            var value = new JsonObject { ["mimeType"] = image.MimeType, ["data"] = encoded[index] };
            if (Mapping == "images-v1") value["label"] = item.Label;
            images.Add((JsonNode)value);
        }

        var single = Mapping == "image-v1";
        using var question = JsonDocument.Parse(JsonValue.Create(Question)!.ToJsonString());
        using var payload = JsonDocument.Parse((single ? images[0]! : images).ToJsonString(WireJson));
        return new McpImageArguments(new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["question"] = question.RootElement.Clone(),
            [single ? "image" : "images"] = payload.RootElement.Clone()
        }, encoded);
    }

    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}

/// <summary>
///     <para>仅供 MCP 出站使用的参数以及本次请求中可识别的原样图片回显。</para>
///     <para>Wire-only MCP arguments and recognizable verbatim image echoes from this request.</para>
/// </summary>
internal sealed record McpImageArguments(Dictionary<string, JsonElement> Parameters, string[] EncodedImages)
{
    internal bool ContainsImageEcho(string text)
    {
        if (ImageObservationText.ContainsImagePayload(text) ||
            EncodedImages.Any(image => text.Contains(image, StringComparison.Ordinal))) return true;
        if (!text.Contains('\\')) return false;

        var unescaped = text.Replace("\\u002B", "+", StringComparison.OrdinalIgnoreCase)
                            .Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase)
                            .Replace("\\/", "/", StringComparison.Ordinal)
                            .Replace("\\u003D", "=", StringComparison.OrdinalIgnoreCase);
        return ImageObservationText.ContainsImagePayload(unescaped) ||
               EncodedImages.Any(image => unescaped.Contains(image, StringComparison.Ordinal));
    }
}
