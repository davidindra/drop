using System.IO.Compression;
using Drop.Auth;
using Drop.Content;
using Drop.Data;
using Drop.Storage;
using Microsoft.Net.Http.Headers;

namespace Drop.Api;

/// <summary>
/// Soubory artefaktu servírované z originu aplikace pro prohlížeč /v/ (galerie, přehrávače,
/// stahování). Inline jen pasivní typy (obrázky, video, zvuk), ostatní jako příloha; vždy s CSP
/// sandbox, takže se tu žádný skript nespustí. Výhoda: platí přihlášení aplikace, nezávisí na
/// cookie obsahové domény.
/// </summary>
public static class ViewerFiles
{
    private const string Csp = "default-src 'none'; img-src 'self' data:; media-src 'self'; style-src 'unsafe-inline'; sandbox";

    public static void MapViewerFiles(this WebApplication app)
    {
        app.MapGet("/v/{slug}/f/{**path}", FileAsync).AllowAnonymous();
        app.MapGet("/v/{slug}/zip", ZipAsync).AllowAnonymous();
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
                // média a archivy se už nekomprimují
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
