using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace TinyHarness.Core.Models.ChatCompletions;

/// <summary>
///     <para>用户输入中的一个文字块或附件引用。引用次序独立于图号。</para>
///     <para>A text block or attachment reference in user input. Reference order is independent of image numbering.</para>
/// </summary>
internal sealed record UserInputPart(string? Text, Guid? AttachmentId)
{
    internal static UserInputPart FromText(string text) => new(text, null);
    internal static UserInputPart FromImage(Guid id) => new(null, id);
}

/// <summary>
///     <para>原图身份和验证信息，供日志和历史展示使用。</para>
///     <para>Original image identity and validation metadata for journaling and history display.</para>
/// </summary>
internal sealed record UserImageAttachment(
    Guid Id, int Number, string MimeType, int ByteLength, string Sha256, int Width, int Height)
{
    [JsonIgnore]
    internal string Label => $"[图{Number.ToString(CultureInfo.InvariantCulture)}]";

    [JsonIgnore]
    internal long Base64Bytes => 4L * ((ByteLength + 2L) / 3);
}

/// <summary>
///     <para>同一次含图输入的有序内容和原图清单，可脱离原件用于历史读取。</para>
///     <para>Ordered content and original-image manifest for a single input, readable without image files.</para>
/// </summary>
internal sealed record UserImageInput(
    Guid Id, ImmutableArray<UserInputPart> Parts, ImmutableArray<UserImageAttachment> Attachments)
{
    internal const int MaxImageBytes = 10 * 1024 * 1024;
    internal const long MaxImagePixels = 25_000_000;
    internal const int MaxInputImageBytes = 32 * 1024 * 1024;
    internal const int MaxAttachments = 8;
    internal const int MaxReferences = 16;

    /// <summary>
    ///     <para>验证附件闭合、图号及限额，并生成兼容文字投影。</para>
    ///     <para>Validates references, numbering and limits, and returns the compatibility text projection.</para>
    /// </summary>
    internal string ValidateAndGetText()
    {
        if (Id == Guid.Empty || Parts.IsDefaultOrEmpty || Attachments.IsDefaultOrEmpty)
            throw new InvalidDataException("An image input must have an identity, content and attachments.");
        if (Attachments.Length > MaxAttachments)
            throw new InvalidDataException($"An input may contain at most {MaxAttachments} distinct images.");
        if (Parts.Length > MaxReferences * 2 + 1)
            throw new InvalidDataException("The image input contains too many content blocks.");

        var attachments = new Dictionary<Guid, UserImageAttachment>();
        var numbers = new HashSet<int>();
        long originalBytes = 0;
        foreach (var image in Attachments)
        {
            if (image is null ||
                image.Id == Guid.Empty ||
                image.Number <= 0 ||
                !attachments.TryAdd(image.Id, image) ||
                !numbers.Add(image.Number))
                throw new InvalidDataException("Image identities and display numbers must be valid and unique.");
            if (image.MimeType is not ("image/png" or "image/jpeg") ||
                image.Sha256 is not { Length: 64 } ||
                image.Sha256.Any(c => !char.IsAsciiHexDigitLower(c)))
                throw new InvalidDataException($"{image.Label} has an invalid MIME type or SHA-256 digest.");
            if (image.ByteLength is <= 0 or > MaxImageBytes)
                throw new InvalidDataException($"{image.Label} exceeds the {MaxImageBytes:N0}-byte per-image limit or is empty.");
            if (image.Width <= 0 || image.Height <= 0 || (long)image.Width * image.Height > MaxImagePixels)
                throw new InvalidDataException($"{image.Label} has invalid dimensions or exceeds {MaxImagePixels:N0} pixels.");
            originalBytes += image.ByteLength;
            if (originalBytes > MaxInputImageBytes)
                throw new InvalidDataException($"{image.Label} brings the input above the {MaxInputImageBytes:N0}-byte original image limit.");
        }

        var text = new StringBuilder();
        var seen = new HashSet<Guid>();
        var references = 0;
        var previousWasText = false;
        foreach (var part in Parts)
        {
            if (part is { Text: { Length: > 0 } value, AttachmentId: null } && !previousWasText)
            {
                text.Append(value);
                previousWasText = true;
                continue;
            }
            if (part is not { Text: null, AttachmentId: { } id } || !attachments.TryGetValue(id, out var image))
                throw new InvalidDataException("An image input has an invalid text block or unresolved attachment reference.");

            if (++references > MaxReferences)
                throw new InvalidDataException($"{image.Label} exceeds the limit of {MaxReferences} image references per input.");
            seen.Add(id);
            text.Append(image.Label);
            previousWasText = false;
        }

        if (seen.Count != attachments.Count)
            throw new InvalidDataException("An image input contains an unreferenced attachment.");
        return text.ToString();
    }

    /// <summary>
    ///     <para>比较两次日志投影的结构及次序。</para>
    ///     <para>Compares the structure and order of two journal projections.</para>
    /// </summary>
    internal bool Matches(UserImageInput other) =>
        Id == other.Id && Parts.SequenceEqual(other.Parts) && Attachments.SequenceEqual(other.Attachments);
}
