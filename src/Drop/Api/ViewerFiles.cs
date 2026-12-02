using System.IO.Compression;
using Drop.Auth;
using Drop.Content;
using Drop.Data;
using Drop.Storage;
using Microsoft.Net.Http.Headers;

namespace Drop.Api;

/// <summary>
/// Serves the artifact files from the application origin for the viewer /v/ (gallery, players,
/// downloads). Only passive types (images, video, audio) go inline; all other types go as an
/// attachment. The CSP sandbox is always set, thus no script can run here. The advantage: the
/// application sign-in applies, and the content domain cookie is not necessary.
/// </summary>
public static class ViewerFiles
{
    private const string Csp = "default-src 'none'; img-src 'self' data:; media-src 'self'; style-src 'unsafe-inline'; sandbox";

    public static void MapViewerFiles(this WebApplication app)
    {
        app.MapGet("/v/{slug}/f/{**path}", FileAsync).AllowAnonymous();
        app.MapGet("/v/{slug}/zip", ZipAsync).AllowAnonymous();
        app.MapGet("/v/{slug}/t/{**path}", ThumbnailAsync).AllowAnonymous();
        app.MapGet("/v/{slug}/state", StateAsync).AllowAnonymous();
        app.MapGet("/s/{token}/image", ShareImageAsync).AllowAnonymous();
    }

    /// <summary>
    /// The preview image of a share link for chat applications (the robot has no cookie). Only for a link
    /// without a password: the image is a part of the content.
    /// </summary>
    private static async Task<IResult> ShareImageAsync(HttpContext ctx, string token, ShareLinks shares, Store store, BlobStore blobs, Thumbnails thumbnails)
    {
        if (await shares.FindAsync(token) is not var (link, a) || link.HasPassword
            || await Pages.OpenGraph.FirstImageAsync(store, a) is not { } file)
        {
            return Results.NotFound();
        }

        ctx.Response.Headers.ContentSecurityPolicy = Csp;
        ctx.Response.Headers.CacheControl = "private, max-age=300";
        var thumb = await thumbnails.GetAsync(file, ctx.RequestAborted);
        return thumb is not null
            ? Results.File(thumb, "image/webp")
            : Results.File(blobs.PathFor(file.BlobSha256), file.ContentType);
    }

    /// <summary>The current version number. The viewer asks for it at intervals and tells about a newer version.</summary>
    private static async Task<IResult> StateAsync(HttpContext ctx, string slug, Store store)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        return await LoadAsync(ctx, store, slug) is { } a
            ? Results.Json(new { version = a.VersionNumber, updatedAt = Clock.Iso(a.UpdatedAt) })
            : Results.NotFound();
    }

    private static async Task<ArtifactRow?> LoadAsync(HttpContext ctx, Store store, string slug)
    {
        var a = await store.GetArtifactBySlugAsync(slug);
        if (a is null || !a.IsLive(Clock.Now()) || a.CurrentVersionId is null)
        {
            return null;
        }

        // A user with access, or a person who opened a share link (the cookie of the viewer path).
        return Access.CanView(CurrentUser.From(ctx.User), a)
            || await ctx.RequestServices.GetRequiredService<ShareLinks>().FromCookieAsync(ctx, a) is not null
            ? a : null;
    }

    /// <summary>The version ID: the current version, or an older version from <c>?ver=&lt;number&gt;</c>.</summary>
    private static async Task<string?> VersionIdAsync(Store store, ArtifactRow a, int? ver) =>
        ver is { } n ? (await store.GetVersionAsync(a.Id, n))?.Id : a.CurrentVersionId;

    private static async Task<IResult> FileAsync(HttpContext ctx, string slug, string path, string? download, int? ver, Store store, BlobStore blobs)
    {
        var a = await LoadAsync(ctx, store, slug);
        var versionId = a is null ? null : await VersionIdAsync(store, a, ver);
        var file = versionId is null ? null : await store.GetFileAsync(versionId, path);
        if (file is null)
        {
            return Results.NotFound();
        }

        var h = ctx.Response.Headers;
        h.ContentSecurityPolicy = Csp;
        h.CacheControl = a!.Visibility == Visibility.Public ? "no-cache" : "private, no-cache";
        // ?download, ?download=1 and ?download=true all mean a download (the viewer uses ?download=1)
        var asDownload = download is not null && download != "0" && !download.Equals("false", StringComparison.OrdinalIgnoreCase);
        var inline = !asDownload && FileKinds.IsPassive(FileKinds.Of(file.ContentType, file.Path));
        if (!inline)
        {
            h.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = Path.GetFileName(file.Path) }.ToString();
        }

        return Results.File(blobs.PathFor(file.BlobSha256), inline ? file.ContentType : file.ContentType.Split(';')[0],
            entityTag: new EntityTagHeaderValue($"\"{file.BlobSha256}\""), enableRangeProcessing: true);
    }

    /// <summary>A small preview of an image for the gallery. If no preview is necessary, redirect to the original.</summary>
    private static async Task<IResult> ThumbnailAsync(HttpContext ctx, string slug, string path, int? ver, Store store, Thumbnails thumbnails)
    {
        var a = await LoadAsync(ctx, store, slug);
        var versionId = a is null ? null : await VersionIdAsync(store, a, ver);
        var file = versionId is null ? null : await store.GetFileAsync(versionId, path);
        if (file is null || FileKinds.Of(file.ContentType, file.Path) != FileCategory.Image)
        {
            return Results.NotFound();
        }

        var thumb = await thumbnails.GetAsync(file, ctx.RequestAborted);
        if (thumb is null)
        {
            return Results.Redirect($"/v/{slug}/f/{ContentUrls.EscapePath(file.Path)}" + (ver is { } n ? $"?ver={n}" : ""));
        }

        ctx.Response.Headers.ContentSecurityPolicy = Csp;
        ctx.Response.Headers.CacheControl = a!.Visibility == Visibility.Public ? "no-cache" : "private, no-cache";
        return Results.File(thumb, "image/webp", entityTag: new EntityTagHeaderValue($"\"{file.BlobSha256}-t\""));
    }

    private static async Task<IResult> ZipAsync(HttpContext ctx, string slug, int? ver, Store store, BlobStore blobs)
    {
        var a = await LoadAsync(ctx, store, slug);
        var versionId = a is null ? null : await VersionIdAsync(store, a, ver);
        if (a is null || versionId is null)
        {
            return Results.NotFound();
        }

        var tmp = blobs.NewTempPath();
        await using (var fs = new FileStream(tmp, FileMode.CreateNew))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var f in await store.ListFilesAsync(versionId))
            {
                // do not compress media and archives again
                var level = FileKinds.IsPassive(FileKinds.Of(f.ContentType, f.Path)) || f.ContentType.Contains("zip") || f.ContentType == "application/pdf"
                    ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
                zip.CreateEntryFromFile(blobs.PathFor(f.BlobSha256), f.Path, level);
            }
        }

        ctx.Response.RegisterForDispose(new TempFile(tmp));
        var name = string.Concat(a.Title.Split(Path.GetInvalidFileNameChars())).Trim();
        return Results.File(tmp, "application/zip", (name.Length == 0 ? a.Slug : name) + ".zip");
    }

    private sealed class TempFile(string path) : IDisposable
    {
        public void Dispose() => BlobStore.TryDelete(path);
    }
}
