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
    }

    private static async Task<ArtifactRow?> LoadAsync(HttpContext ctx, Store store, string slug)
    {
        var a = await store.GetArtifactBySlugAsync(slug);
        return a is null || !a.IsLive(Clock.Now()) || a.CurrentVersionId is null || !Access.CanView(CurrentUser.From(ctx.User), a) ? null : a;
    }

    private static async Task<IResult> FileAsync(HttpContext ctx, string slug, string path, bool? download, Store store, BlobStore blobs)
    {
        var a = await LoadAsync(ctx, store, slug);
        var file = a is null ? null : await store.GetFileAsync(a.CurrentVersionId!, path);
        if (file is null)
        {
            return Results.NotFound();
        }

        var h = ctx.Response.Headers;
        h.ContentSecurityPolicy = Csp;
        h.CacheControl = a!.Visibility == Visibility.Public ? "no-cache" : "private, no-cache";
        var inline = download != true && FileKinds.IsPassive(FileKinds.Of(file.ContentType, file.Path));
        if (!inline)
        {
            h.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = Path.GetFileName(file.Path) }.ToString();
        }

        return Results.File(blobs.PathFor(file.BlobSha256), inline ? file.ContentType : file.ContentType.Split(';')[0],
            entityTag: new EntityTagHeaderValue($"\"{file.BlobSha256}\""), enableRangeProcessing: true);
    }

    /// <summary>A small preview of an image for the gallery. If no preview is necessary, redirect to the original.</summary>
    private static async Task<IResult> ThumbnailAsync(HttpContext ctx, string slug, string path, Store store, Thumbnails thumbnails)
    {
        var a = await LoadAsync(ctx, store, slug);
        var file = a is null ? null : await store.GetFileAsync(a.CurrentVersionId!, path);
        if (file is null || FileKinds.Of(file.ContentType, file.Path) != FileCategory.Image)
        {
            return Results.NotFound();
        }

        var thumb = await thumbnails.GetAsync(file, ctx.RequestAborted);
        if (thumb is null)
        {
            return Results.Redirect($"/v/{slug}/f/{ContentUrls.EscapePath(file.Path)}");
        }

        ctx.Response.Headers.ContentSecurityPolicy = Csp;
        ctx.Response.Headers.CacheControl = a!.Visibility == Visibility.Public ? "no-cache" : "private, no-cache";
        return Results.File(thumb, "image/webp", entityTag: new EntityTagHeaderValue($"\"{file.BlobSha256}-t\""));
    }

    private static async Task<IResult> ZipAsync(HttpContext ctx, string slug, Store store, BlobStore blobs)
    {
        var a = await LoadAsync(ctx, store, slug);
        if (a is null)
        {
            return Results.NotFound();
        }

        var tmp = blobs.NewTempPath();
        await using (var fs = new FileStream(tmp, FileMode.CreateNew))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var f in await store.ListFilesAsync(a.CurrentVersionId!))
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
