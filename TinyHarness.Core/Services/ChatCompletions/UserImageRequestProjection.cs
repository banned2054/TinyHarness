using TinyHarness.Core.Models.ChatCompletions;

namespace TinyHarness.Core.Services.ChatCompletions;

/// <summary>
///     <para>依据当前目标选择普通模型请求中的原图，并按引用次序展开。</para>
///     <para>Selects originals for the current model target and expands them in reference order.</para>
/// </summary>
internal sealed class UserImageRequestProjection(
    long modelEpoch, Func<UserImageAttachment, CancellationToken, Task<byte[]>> readOriginal,
    IReadOnlySet<Guid>? excludedInputs = null)
{
    internal const long MaxEncodedImageBytes = 48L * 1024 * 1024;
    internal bool Accepts(ChatMessage message) =>
        message.Role == ChatRole.User && message.ImageInput is { } fact && fact.ModelEpoch == modelEpoch &&
        excludedInputs?.Contains(fact.Input.Id) != true;

    internal static ChatMessage ForModel(ChatMessage message, UserImageRequestProjection? projection) =>
        message.ImageInput is null || projection?.Accepts(message) == true
            ? message
            : message with
            {
                Content = message.Content + "\n[Images in this message were not sent with this request.]",
                ImageInput = null
            };

    internal int EstimateTokens(ChatMessage message)
    {
        if (!Accepts(message) || message.ImageInput is not { } fact) return 0;
        var tokens = 0;
        foreach (var image in ReferencedImages(fact.Input))
            // 供应商计费不同，按分块面积提供保守估值。
            tokens += EstimateImageTokens(image);
        return tokens;
    }

    internal static int EstimateImageTokens(UserImageAttachment image) =>
        256 + 128 * ((image.Width + 255) / 256) * ((image.Height + 255) / 256);

    internal long EstimateEncodedBytes(ChatMessage message) =>
        Accepts(message) && message.ImageInput is { } fact
            ? ReferencedImages(fact.Input).Sum(image => image.Base64Bytes)
            : 0;

    internal static void ValidateImageBytes(IEnumerable<UserImageInput> inputs, long retainedBytes = 0)
    {
        var encodedBytes = retainedBytes;
        foreach (var input in inputs)
        foreach (var image in ReferencedImages(input))
        {
            encodedBytes += image.Base64Bytes;
            if (encodedBytes > MaxEncodedImageBytes)
                throw new InvalidDataException($"{image.Label} exceeds the request's encoded image limit of " +
                                               $"{MaxEncodedImageBytes:N0} bytes.");
        }
    }

    private static IEnumerable<UserImageAttachment> ReferencedImages(UserImageInput input)
    {
        var images = input.Attachments.ToDictionary(image => image.Id);
        foreach (var part in input.Parts)
            if (part.AttachmentId is { } id)
                yield return images[id];
    }

    internal async Task<IReadOnlyDictionary<int, IReadOnlyList<ProjectedUserContent>>?> BuildAsync(
        IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        ValidateImageBytes(messages.Where(Accepts).Select(message => message.ImageInput!.Input));
        Dictionary<int, IReadOnlyList<ProjectedUserContent>>? output = null;
        var loaded = new Dictionary<(Guid Input, Guid Image), ProjectedUserContent.Image>();
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (!Accepts(message)) continue;

            var input = message.ImageInput!.Input;
            var images = input.Attachments.ToDictionary(image => image.Id);
            var parts = new List<ProjectedUserContent>(input.Parts.Length);
            foreach (var part in input.Parts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (part.AttachmentId is not { } id)
                {
                    parts.Add(new ProjectedUserContent.Text(part.Text!));
                    continue;
                }

                var key = (input.Id, id);
                if (!loaded.TryGetValue(key, out var item))
                {
                    var image = images[id];
                    item = new ProjectedUserContent.Image(await readOriginal(image, cancellationToken)
                                                               .ConfigureAwait(false), image.MimeType);
                    loaded.Add(key, item);
                }
                parts.Add(item);
            }

            (output ??= []).Add(index, parts);
        }
        return output;
    }
}
