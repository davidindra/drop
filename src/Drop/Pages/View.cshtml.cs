using Drop.Auth;
using Drop.Content;
using Drop.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

/// <summary>The artifact viewer: the application bar and the content (the official link to share).</summary>
public sealed class ViewModel(Store store, ContentUrls urls, ContentFrame frames, Storage.BlobStore blobs, ShareLinks shares, Localization.Text t) : PageModel
{
    public ArtifactRow A { get; private set; } = null!;
    public CurrentUser? Me { get; private set; }
    public bool CanManage { get; private set; }
    public string FrameUrl { get; private set; } = "";
    public string ShareUrl { get; private set; } = "";
    public string? DownloadUrl { get; private set; }

    /// <summary>The link preview data for chat applications (only for a public artifact).</summary>
    public OpenGraph? OpenGraph { get; private set; }

    /// <summary>The person has access only through a share link (no sign-in, or a user without access).</summary>
    public bool ViaShare { get; private set; }

    /// <summary>
    /// Use the iframe sandbox only for content that can run scripts (HTML, SVG, XML, the file listing).
    /// Chrome blocks its PDF viewer in a sandboxed iframe ("This page has been blocked by Chrome").
    /// </summary>
    public bool Sandbox { get; private set; } = true;

    /// <summary>A "files" artifact without a specified path: a custom view instead of the iframe.</summary>
    public bool FilesMode { get; private set; }
    public IReadOnlyList<ViewFile> Files { get; private set; } = [];
    public long TotalSize { get; private set; }

    /// <summary>A text file contains a Mermaid diagram: the page loads the Mermaid script.</summary>
    public bool HasMermaid { get; private set; }
    public string ZipUrl => $"/v/{A.Slug}/zip" + VersionQuery;

    /// <summary>An older version that the viewer shows, or null for the current version.</summary>
    public VersionRow? Version { get; private set; }

    private string VersionQuery => Version is null ? "" : $"?ver={Version.Number}";

    private const int TextPreviewBytes = 200 * 1024;

    public async Task<IActionResult> OnGetAsync(string slug, string? p, int? version)
    {
        var a = await store.GetArtifactBySlugAsync(slug);
        if (a is null || !a.IsLive(Clock.Now()) || a.CurrentVersionId is null)
        {
            return NotFound();
        }

        Me = CurrentUser.From(User);
        ShareLinkRow? share = null;
        if (!Access.CanView(Me, a) && (share = await shares.FromCookieAsync(HttpContext, a)) is null)
        {
            return Me is null ? Challenge() : NotFound();
        }

        A = a;
        ViaShare = share is not null;
        CanManage = Me is not null && Access.CanManage(Me, a);

        // Count the view, but not the views of the owner. A preload of the browser and a link preview robot do not count.
        if (Me?.Id != a.OwnerId && Request.Headers["Sec-Purpose"].ToString() is not ("prefetch" or "prerender") && !OpenGraph.IsPreviewBot(Request))
        {
            await store.CountViewAsync(a.Id);
        }
        // A person with a share link copies the share link: the viewer link does not work for this person.
        ShareUrl = share is not null ? urls.Share(share.Token) : urls.Viewer(a.Slug);
        if (a.Visibility == Visibility.Public)
        {
            var image = await OpenGraph.FirstImageAsync(store, a);
            OpenGraph = new OpenGraph(a.Title, OpenGraph.Describe(a, t), urls.Viewer(a.Slug),
                image is null ? null : $"{urls.AppOrigin()}/v/{a.Slug}/t/{ContentUrls.EscapePath(image.Path)}");
        }

        // An older version: from ?version=<n>, or from a content path /__drop/v/<n>/… (a redirect of a direct navigation).
        if (version is null && p is not null && p.StartsWith(ContentHandler.VersionPrefix, StringComparison.Ordinal)
            && int.TryParse(p[ContentHandler.VersionPrefix.Length..].Split('/')[0], out var fromPath))
        {
            version = fromPath;
        }

        if (version is { } number && number != a.VersionNumber)
        {
            Version = await store.GetVersionAsync(a.Id, number);
            if (Version is null)
            {
                return NotFound();
            }
        }

        if (a.Kind == Kind.Files && string.IsNullOrEmpty(p))
        {
            var files = await store.ListFilesAsync(Version?.Id ?? a.CurrentVersionId);
            // only one PDF: the PDF viewer in the iframe is better than a card
            FilesMode = !(files.Count == 1 && FileKinds.Of(files[0].ContentType, files[0].Path) == FileCategory.Pdf);
            if (FilesMode)
            {
                Files = files.Select(f => ToViewFile(a.Slug, f)).ToList();
                HasMermaid = Files.Any(f => Previews.HasMermaid(f.Preview?.Html));
                if (HasMermaid)
                {
                    // Mermaid puts &lt;style&gt; elements into the SVG of a diagram. Scripts stay limited to this origin.
                    Response.Headers.ContentSecurityPolicy = Response.Headers.ContentSecurityPolicy.ToString()
                        .Replace("style-src 'self'", "style-src 'self' 'unsafe-inline'", StringComparison.Ordinal);
                }
                TotalSize = files.Sum(f => f.Size);
                DownloadUrl = files.Count == 1 ? Files[0].DownloadUrl : null;
                return Page();
            }
        }

        var frame = await frames.BuildAsync(a, Me, p, Version, share);
        FrameUrl = frame.Url;
        Sandbox = frame.Sandbox;

        var (count, entry) = Version is null ? (a.FileCount, a.EntryPath) : (Version.FileCount, Version.EntryPath);
        if (count == 1 && entry is not null)
        {
            DownloadUrl = $"/v/{a.Slug}/f/{ContentUrls.EscapePath(entry)}?download=1" + (Version is null ? "" : $"&ver={Version.Number}");
        }

        return Page();
    }

    private ViewFile ToViewFile(string slug, FileRow f)
    {
        var url = $"/v/{slug}/f/{ContentUrls.EscapePath(f.Path)}" + VersionQuery;
        var join = VersionQuery.Length > 0 ? "&" : "?";
        var cat = FileKinds.Of(f.ContentType, f.Path);
        string? text = null;
        var truncated = false;
        if (cat == FileCategory.Text)
        {
            using var fs = System.IO.File.OpenRead(blobs.PathFor(f.BlobSha256));
            var limit = Previews.ReadLimit(f.Path);
            var buf = new byte[Math.Min(f.Size, limit)];
            var n = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
            text = System.Text.Encoding.UTF8.GetString(buf, 0, n);
            truncated = f.Size > limit;
        }

        var preview = text is null ? null : Previews.For(text, f.Path, slug, truncated);
        var code = text is not null && preview is null ? CodeHighlight.ToHtml(Previews.PrettyJson(text, f.Path, truncated) ?? text, f.Path) : null;
        // A notebook is large because of the images: the raw text is not necessary on the page.
        if (preview is not null && Notebook.IsNotebook(f.Path))
        {
            text = null;
        }

        return new ViewFile(f.Path, f.Size, f.ContentType.Split(';')[0], cat, url, url + join + "download=1",
            urls.Viewer(slug, (Version is null ? "/" : $"{ContentHandler.VersionPrefix}{Version.Number}/") + ContentUrls.EscapePath(f.Path)), text, truncated, preview, code,
            $"/v/{slug}/t/{ContentUrls.EscapePath(f.Path)}" + VersionQuery);
    }
}

/// <param name="ViewerUrl">The file alone in the viewer (an iframe with the content), for example for a PDF.</param>
/// <param name="Preview">The rendered preview (Markdown, notebook, table, diagram), or null for other text.</param>
/// <param name="ThumbnailUrl">A small preview for the gallery (images only).</param>
/// <param name="Code">The source code with syntax highlighting, or null.</param>
public sealed record ViewFile(string Path, long Size, string ContentType, FileCategory Category, string Url, string DownloadUrl,
    string ViewerUrl, string? Text, bool Truncated, Preview? Preview, string? Code, string ThumbnailUrl)
{
    public string Name => System.IO.Path.GetFileName(Path);
}
