using SkiaSharp;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views.Conversation;

internal static class ComposerImageCodec
{
    private static readonly SemaphoreSlim DecodeGate = new(1, 1);

    internal static async Task<DraftImageData> PrepareAsync(Stream stream, CancellationToken cancellationToken)
    {
        await DecodeGate.WaitAsync(cancellationToken);
        try
        {
            var bytes = await ReadBoundedAsync(stream, cancellationToken);
            return await Task.Run(() =>
            {
                var (mime, width, height, thumbnail) = Decode(bytes, 144, cancellationToken);
                var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                return new DraftImageData(ImmutableCollectionsMarshal.AsImmutableArray(bytes), mime, digest, width, height,
                                          ImmutableCollectionsMarshal.AsImmutableArray(thumbnail));
            }, cancellationToken);
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    internal static async Task<bool> CanPreviewAsync(
        byte[] bytes, UserImageAttachment image, CancellationToken cancellationToken)
    {
        await DecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var decoded = await Task.Run(() => Decode(bytes, 1600, cancellationToken), cancellationToken).ConfigureAwait(false);
            return decoded.Mime == image.MimeType && decoded.Width == image.Width && decoded.Height == image.Height;
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    internal static async Task<byte[]> PreviewAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        await DecodeGate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() => Decode(bytes, 1600, cancellationToken).Preview, cancellationToken);
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken);
                if (read == 0) break;
                if (buffer.Length + read > UserImageInput.MaxImageBytes)
                    throw new InvalidDataException("单张原图超过 10 MiB。");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
        }
    }

    private static (string Mime, int Width, int Height, byte[] Preview) Decode(
        byte[] bytes, int size, CancellationToken cancellationToken)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("无法解码图片。请选择 PNG 或 JPEG。");
        var mime = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png when IsStaticPng(bytes) => "image/png",
            SKEncodedImageFormat.Jpeg when bytes.AsSpan().EndsWith(new byte[] { 0xff, 0xd9 }) => "image/jpeg",
            _ => throw new InvalidDataException("请选择完整的静态 PNG 或 JPEG。")
        };
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (width <= 0 || height <= 0 || (long)width * height > UserImageInput.MaxImagePixels)
            throw new InvalidDataException("图片尺寸无效或超过 2,500 万像素。");
        if (codec.FrameCount > 1)
            throw new InvalidDataException("图片包含多个帧。");

        cancellationToken.ThrowIfCancellationRequested();
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(info);
        if (codec.GetPixels(info, decoded.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("图片像素数据不完整或已损坏。");
        cancellationToken.ThrowIfCancellationRequested();
        using var preview = RenderPreview(decoded, codec.EncodedOrigin, size);
        using var encoded = preview.Encode(SKEncodedImageFormat.Png, 100)
                         ?? throw new InvalidDataException("无法生成图片预览。");
        return (mime, width, height, encoded.ToArray());
    }

    private static bool IsStaticPng(ReadOnlySpan<byte> bytes)
    {
        const int signatureLength = 8;
        bytes = bytes[signatureLength..];
        while (bytes.Length >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            if (length > bytes.Length - 12) return false;
            var type = bytes.Slice(4, 4);
            if (type.SequenceEqual("acTL"u8)) return false;
            if (type.SequenceEqual("IEND"u8)) return length == 0 && bytes.Length == 12;
            bytes = bytes[((int)length + 12)..];
        }
        return false;
    }

    private static SKBitmap RenderPreview(SKBitmap source, SKEncodedOrigin origin, int size)
    {
        var (width, height) = (source.Width, source.Height);
        var swapped = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.LeftBottom or
                                SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom;
        var scale = Math.Min(1f, (float)size / Math.Max(width, height));
        var preview = new SKBitmap(Math.Max(1, (int)Math.Round((swapped ? height : width) * scale)),
                                   Math.Max(1, (int)Math.Round((swapped ? width : height) * scale)));
        using var canvas = new SKCanvas(preview);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(scale);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight :
                canvas.Translate(width, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight :
                canvas.Translate(width, height);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft :
                canvas.Translate(0, height);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop :
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop :
                canvas.Translate(height, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom :
                canvas.Translate(height, width);
                canvas.RotateDegrees(90);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.LeftBottom :
                canvas.Translate(0, width);
                canvas.RotateDegrees(-90);
                break;
        }
        canvas.DrawBitmap(source, 0, 0);
        return preview;
    }
}
