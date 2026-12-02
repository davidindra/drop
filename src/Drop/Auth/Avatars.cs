using SkiaSharp;

namespace Drop.Auth;

/// <summary>
/// Gets the profile picture from the OIDC claim "picture" and makes a small square WebP copy.
/// The claim can be a URL (http or https) or a data: URI. Only raster images are accepted:
/// a decode with SkiaSharp also removes all content that is not the image (for example, scripts in SVG).
/// </summary>
public static class Avatars
{
    public const int Size = 128;
    private const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>The image as WebP, or null if the claim does not give a usable raster image.</summary>
    public static async Task<byte[]?> LoadAsync(string picture, HttpClient http, CancellationToken ct) =>
        (await TryLoadAsync(picture, null, http, ct)).Image;

    /// <summary>
    /// Get the image as WebP. If there is no image, <c>Problem</c> tells why; the log shows it to the administrator.
    /// A relative URL (Authentik sends one for its default picture) is resolved against <paramref name="baseUri"/>.
    /// </summary>
    public static async Task<(byte[]? Image, string? Problem)> TryLoadAsync(string picture, Uri? baseUri, HttpClient http, CancellationToken ct)
    {
        byte[]? raw;
        if (picture.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = picture.IndexOf(',', StringComparison.Ordinal);
            if (comma < 0 || !picture[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            {
                return (null, $"a data: URI without base64 ({Describe(picture)})");
            }

            try
            {
                raw = Convert.FromBase64String(picture[(comma + 1)..]);
            }
            catch (FormatException)
            {
                return (null, "a data: URI with bad base64");
            }
        }
        else if (Resolve(picture, baseUri) is { } uri)
        {
            using var res = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode)
            {
                return (null, $"HTTP {(int)res.StatusCode} from {uri.GetLeftPart(UriPartial.Path)}");
            }

            if (res.Content.Headers.ContentLength > MaxBytes)
            {
                return (null, "the image is too large");
            }

            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int n;
            while ((n = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + n > MaxBytes)
                {
                    return (null, "the image is too large");
                }

                buffer.Write(chunk, 0, n);
            }

            raw = buffer.ToArray();
        }
        else
        {
            return (null, $"not a URL or a data: URI ({Describe(picture)})");
        }

        if (raw.Length is 0 or > MaxBytes)
        {
            return (null, "the image is empty or too large");
        }

        return Normalize(raw) is { } image
            ? (image, null)
            : (null, $"not a raster image ({Describe(picture)}); for example, SVG is not accepted");
    }

    private static Uri? Resolve(string picture, Uri? baseUri)
    {
        if (!Uri.TryCreate(picture, UriKind.RelativeOrAbsolute, out var uri))
        {
            return null;
        }

        if (!uri.IsAbsoluteUri)
        {
            if (baseUri is null || !picture.StartsWith('/'))
            {
                return null;
            }

            uri = new Uri(baseUri, uri);
        }

        return uri.Scheme is "http" or "https" ? uri : null;
    }

    /// <summary>The start of the claim for the log. A data: URI can be very long.</summary>
    private static string Describe(string picture) => picture.Length <= 60 ? picture : picture[..60] + "...";

    /// <summary>Crop the center square, resize it to <see cref="Size"/> and encode it as WebP.</summary>
    public static byte[]? Normalize(byte[] raw)
    {
        // SKBitmap.Decode throws for an unknown format; SKCodec gives null.
        using var data = SKData.CreateCopy(raw);
        using var codec = SKCodec.Create(data);
        if (codec is null)
        {
            return null;
        }

        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null || bitmap.Width == 0 || bitmap.Height == 0)
        {
            return null;
        }

        var side = Math.Min(bitmap.Width, bitmap.Height);
        var source = SKRectI.Create((bitmap.Width - side) / 2, (bitmap.Height - side) / 2, side, side);
        using var square = new SKBitmap();
        if (!bitmap.ExtractSubset(square, source))
        {
            return null;
        }

        using var resized = square.Resize(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKCubicResampler.Mitchell));
        if (resized is null)
        {
            return null;
        }

        using var image = SKImage.FromBitmap(resized);
        using var webp = image.Encode(SKEncodedImageFormat.Webp, 85);
        return webp?.ToArray();
    }
}
