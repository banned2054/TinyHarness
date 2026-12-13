namespace TinyHarness.Core.Services.ChatCompletions;

/// <summary>
///     <para>在模型传输前校验含图请求的实际编码体积。</para>
///     <para>Checks the actual encoded size of an image request before model transport.</para>
/// </summary>
internal sealed class ModelImageBodyLimitHandler(HttpMessageHandler inner, long maxBytes = 54L * 1024 * 1024)
    : DelegatingHandler(inner)
{
    private static readonly AsyncLocal<bool> LimitImageBody = new();

    internal static IDisposable? ForRequest(bool includesImages)
    {
        if (!includesImages) return null;
        var previous = LimitImageBody.Value;
        LimitImageBody.Value = true;
        return new ImageRequestScope(previous);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (LimitImageBody.Value && request.Content is { } content)
        {
            if (content.Headers.ContentLength is null)
                try
                {
                    await content.LoadIntoBufferAsync(maxBytes, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
                {
                    throw TooLarge(ex);
                }

            if (content.Headers.ContentLength > maxBytes) throw TooLarge();
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private InvalidDataException TooLarge(Exception? inner = null) =>
        new($"The encoded image request exceeds the {maxBytes:N0}-byte request limit.", inner);

    private sealed class ImageRequestScope(bool previous) : IDisposable
    {
        public void Dispose() => LimitImageBody.Value = previous;
    }
}
