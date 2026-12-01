using Drop.Auth;
using Drop.Content;
using Drop.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

/// <summary>Prohlížeč artefaktu: lišta aplikace a obsah v iframu (oficiální sdílený odkaz).</summary>
public sealed class ViewModel(Store store, ContentUrls urls, ContentFrame frames) : PageModel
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
        var frame = await frames.BuildAsync(a, Me, p);
        FrameUrl = frame.Url;
        Sandbox = frame.Sandbox;

        if (a.FileCount == 1 && a.EntryPath is not null)
        {
            DownloadUrl = urls.File(a.Slug, a.EntryPath) + "?download=1";
        }

        return Page();
    }
}
