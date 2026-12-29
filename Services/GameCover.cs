using SkiaSharp;

namespace NerdHub.Services;

internal static class GameCover
{
    internal const int MaxUploadBytes = 8 * 1024 * 1024;
    private const int MaxPixels = 24_000_000;
    private const int MaxInputSide = 8192;
    private const int MaxOutputSide = 1280;

    internal sealed record Result(byte[] Bytes, int Width, int Height);
    internal static Result Encode(Stream input, long length, CancellationToken token,
        string? expectedMime = null, string[]? allowedDimensions = null, int maxOutputSide = MaxOutputSide)
    {
        if (length <= 0 || length > MaxUploadBytes)
            throw new InvalidDataException("Choose a cover image up to 8 MB.");

        token.ThrowIfCancellationRequested();
        using var codec = SKCodec.Create(input);
        if (codec is null || codec.EncodedFormat is not
            (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp))
            throw new InvalidDataException("Choose a JPEG, PNG, or WebP cover image.");

        var width = codec.Info.Width;
        var height = codec.Info.Height;
        if (expectedMime != null && expectedMime != "image/" + codec.EncodedFormat.ToString().ToLowerInvariant())
            throw new InvalidDataException("The image format does not match its content type.");
        var swapsAxes = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        if (allowedDimensions != null && (swapsAxes ||
            !allowedDimensions.Contains(FormattableString.Invariant($"{width}x{height}"))))
            throw new InvalidDataException("The image has the wrong dimensions for this slot.");
        if (width is < 1 or > MaxInputSide || height is < 1 or > MaxInputSide || (long)width * height > MaxPixels)
            throw new InvalidDataException("Cover images must be under 8,193 pixels per side and at most 24 megapixels.");
        if (codec.FrameCount > 1)
            throw new InvalidDataException("Choose a still image for the game cover.");

        using var colorSpace = SKColorSpace.CreateSrgb();
        using var source = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace));
        if (codec.GetPixels(source.Info, source.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("The cover image could not be decoded.");

        token.ThrowIfCancellationRequested();
        var orientedWidth = swapsAxes ? height : width;
        var orientedHeight = swapsAxes ? width : height;
        var scale = Math.Min(1f, (float)maxOutputSide / Math.Max(orientedWidth, orientedHeight));
        var targetWidth = Math.Max(1, (int)MathF.Round(orientedWidth * scale));
        var targetHeight = Math.Max(1, (int)MathF.Round(orientedHeight * scale));
        using var cover = new SKBitmap(new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace));
        using (var canvas = new SKCanvas(cover))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale((float)targetWidth / orientedWidth, (float)targetHeight / orientedHeight);
            canvas.Concat(Orientation(codec.EncodedOrigin, width, height));
            canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKCubicResampler.Mitchell));
        }

        using var encoded = cover.Encode(SKEncodedImageFormat.Webp, 82);
        if (encoded == null) throw new InvalidDataException("The cover image could not be converted to WebP.");
        return new(encoded.ToArray(), targetWidth, targetHeight);
    }

    private static SKMatrix Orientation(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopRight => new(-1, 0, width, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new(-1, 0, width, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new(1, 0, 0, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new(0, -1, height, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new(0, -1, height, -1, 0, width, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new(0, 1, 0, -1, 0, width, 0, 0, 1),
        _ => SKMatrix.Identity
    };
}
