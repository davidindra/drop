using Drop.Auth;
using Drop.Content;
using Drop.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

/// <summary>Prohlížeč artefaktu: lišta aplikace a obsah v iframu (oficiální sdílený odkaz).</summary>
public sealed class ViewModel(Store store, ContentUrls urls, ContentFrame frames, Storage.BlobStore blobs) : PageModel
{
    public ArtifactRow A { get; private set; } = null!;
    public CurrentUser? Me { get; private set; }
    public bool CanManage { get; private set; }
    public string FrameUrl { get; private set; } = "";
    public string ShareUrl { get; private set; } = "";
    public string? DownloadUrl { get; private set; }

    /// <summary>
    /// Sandbox iframu jen pro obsah, který může spouštět skripty (HTML, SVG, XML, výpis souborů).
    /// Chrome v sandboxovaném iframu zablokuje prohlížeč PDF („blokováno prohlížečem Chrome“).
    /// </summary>
    public bool Sandbox { get; private set; } = true;

    /// <summary>Artefakt typu „soubory“ bez konkrétní cesty: vlastní zobrazení místo iframu.</summary>
    public bool FilesMode { get; private set; }
    public IReadOnlyList<ViewFile> Files { get; private set; } = [];
    public long TotalSize { get; private set; }
    public string ZipUrl => $"/v/{A.Slug}/zip";

    private const int TextPreviewBytes = 200 * 1024;

    public async Task<IActionResult> OnGetAsync(string slug, string? p)
    {
        var a = await store.GetArtifactBySlugAsync(slug);
        if (a is null || !a.IsLive(Clock.Now()) || a.CurrentVersionId is null)
        {
            return NotFound();
        }

        Me = CurrentUser.From(User);
        if (!Access.CanView(Me, a))
        {
            return Me is null ? Challenge() : NotFound();
        }

        A = a;
        CanManage = Me is not null && Access.CanManage(Me, a);
        ShareUrl = urls.Viewer(a.Slug);
        if (a.Kind == Kind.Files && string.IsNullOrEmpty(p))
        {
            var files = await store.ListFilesAsync(a.CurrentVersionId);
            // jediné PDF: prohlížeč PDF v iframu je lepší než karta
            FilesMode = !(files.Count == 1 && FileKinds.Of(files[0].ContentType, files[0].Path) == FileCategory.Pdf);
            if (FilesMode)
            {
                Files = files.Select(f => ToViewFile(a.Slug, f)).ToList();
                TotalSize = files.Sum(f => f.Size);
                DownloadUrl = files.Count == 1 ? Files[0].DownloadUrl : null;
                return Page();
            }
        }

        var frame = await frames.BuildAsync(a, Me, p);
        FrameUrl = frame.Url;
        Sandbox = frame.Sandbox;

        if (a.FileCount == 1 && a.EntryPath is not null)
        {
            DownloadUrl = $"/v/{a.Slug}/f/{ContentUrls.EscapePath(a.EntryPath)}?download=1";
        }

        return Page();
    }

    private ViewFile ToViewFile(string slug, FileRow f)
    {
        var url = $"/v/{slug}/f/{ContentUrls.EscapePath(f.Path)}";
        var cat = FileKinds.Of(f.ContentType, f.Path);
        string? text = null;
        var truncated = false;
        if (cat == FileCategory.Text)
        {
            using var fs = System.IO.File.OpenRead(blobs.PathFor(f.BlobSha256));
            var buf = new byte[Math.Min(f.Size, TextPreviewBytes)];
            var n = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
            text = System.Text.Encoding.UTF8.GetString(buf, 0, n);
            truncated = f.Size > TextPreviewBytes;
        }

        return new ViewFile(f.Path, f.Size, f.ContentType.Split(';')[0], cat, url, url + "?download=1",
            urls.Viewer(slug, "/" + ContentUrls.EscapePath(f.Path)), text, truncated);
    }
}

/// <param name="ViewerUrl">Soubor samostatně v prohlížeči (iframe s obsahem), např. pro PDF.</param>
public sealed record ViewFile(string Path, long Size, string ContentType, FileCategory Category, string Url, string DownloadUrl,
    string ViewerUrl, string? Text, bool Truncated)
{
    public string Name => System.IO.Path.GetFileName(Path);
}
