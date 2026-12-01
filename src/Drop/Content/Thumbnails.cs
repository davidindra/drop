using Drop.Config;
using Drop.Data;
using Drop.Storage;
using SkiaSharp;

namespace Drop.Content;

/// <summary>
/// Makes small preview images (WebP) for the gallery of the viewer. A preview is made at the first
/// request and kept in <c>data/thumbs</c> by the SHA-256 of the original. The lightbox and the
/// download continue to use the original file.
/// </summary>
public sealed class Thumbnails(DropOptions options, BlobStore blobs, ILogger<Thumbnails> logger)
{
    /// <summary>The longest side of a preview in pixels (the gallery tiles are approximately 200-300 px wide).</summary>
    public const int MaxSize = 640;

    private const int Quality = 80;

    // Decoding large photos uses much CPU and memory. Two parallel jobs are sufficient.
    private static readonly SemaphoreSlim Gate = new(2);

    private readonly string _dir = Path.Combine(options.DataDir, "thumbs");

    /// <summary>
    /// The path of the preview file, or null if no preview is necessary or possible
    /// (SVG, a small image, an unknown format). Then use the original.
    /// </summary>
    public async Task<string?> GetAsync(FileRow file, CancellationToken ct)
    {
        if (file.ContentType.StartsWith("image/svg", StringComparison.Ordinal))
        {
            return null;
        }

        var target = Path.Combine(_dir, file.BlobSha256[..2], $"{file.BlobSha256}-{MaxSize}.webp");
        var none = target + ".none";
        if (File.Exists(target))
        {
            return target;
        }

        if (File.Exists(none))
        {
            return null;
        }

        await Gate.WaitAsync(ct);
        try
        {
            if (File.Exists(target))
            {
                return target;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var tmp = blobs.NewTempPath();
            bool made;
            try
            {
                made = Render(blobs.PathFor(file.BlobSha256), tmp);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Cannot make a preview of {Path}", file.Path);
                made = false;
            }

            if (!made)
            {
                BlobStore.TryDelete(tmp);
                await File.WriteAllBytesAsync(none, [], ct); // do not try again for this blob
                return null;
            }

            File.Move(tmp, target, overwrite: true);
            return target;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Decode, scale, rotate (EXIF) and encode one preview. Return false if it is not necessary.</summary>
    private static bool Render(string source, string destination)
    {
        using var codec = SKCodec.Create(source);
        if (codec is null)
        {
            return false;
        }

        var info = codec.Info;
        var longest = Math.Max(info.Width, info.Height);
        if (longest <= MaxSize)
        {
            return false; // the original is already small
        }

        // The codec can decode a JPEG at a lower scale. This is much faster than a full decode.
        var scale = (float)MaxSize / longest;
        var decodeSize = codec.GetScaledDimensions(scale);
        var decodeInfo = new SKImageInfo(decodeSize.Width, decodeSize.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, decoded.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            return false;
        }

        var width = Math.Max(1, (int)Math.Round(info.Width * scale));
        var height = Math.Max(1, (int)Math.Round(info.Height * scale));
        using var resized = decodeSize.Width == width && decodeSize.Height == height
            ? decoded.Copy()
            : decoded.Resize(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKCubicResampler.Mitchell));
        if (resized is null)
        {
            return false;
        }

        using var oriented = Orient(resized, codec.EncodedOrigin);
        using var image = SKImage.FromBitmap(oriented);
        using var data = image.Encode(SKEncodedImageFormat.Webp, Quality);
        if (data is null)
        {
            return false;
        }

        using var fs = File.Create(destination);
        data.SaveTo(fs);
        return true;
    }

    /// <summary>Apply the EXIF orientation. Phone cameras keep many photos rotated with this flag.</summary>
    private static SKBitmap Orient(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        var (degrees, mirror) = origin switch
        {
            SKEncodedOrigin.TopRight => (0, true),
            SKEncodedOrigin.BottomRight => (180, false),
            SKEncodedOrigin.BottomLeft => (180, true),
            SKEncodedOrigin.LeftTop => (90, true),
            SKEncodedOrigin.RightTop => (90, false),
            SKEncodedOrigin.RightBottom => (270, true),
            SKEncodedOrigin.LeftBottom => (270, false),
            _ => (0, false),
        };
        if (degrees == 0 && !mirror)
        {
            return bitmap.Copy();
        }

        var swap = degrees is 90 or 270;
        var result = new SKBitmap(swap ? bitmap.Height : bitmap.Width, swap ? bitmap.Width : bitmap.Height, bitmap.ColorType, bitmap.AlphaType);
        using var canvas = new SKCanvas(result);
        canvas.Translate(result.Width / 2f, result.Height / 2f);
        canvas.RotateDegrees(degrees);
        if (mirror)
        {
            canvas.Scale(-1, 1);
        }

        canvas.Translate(-bitmap.Width / 2f, -bitmap.Height / 2f);
        canvas.DrawBitmap(bitmap, 0, 0);
        return result;
    }
}
