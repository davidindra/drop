using Drop.Auth;
using Drop.Data;

namespace Drop.Content;

/// <summary>Adresa a sandbox iframu s obsahem artefaktu (prohlížeč /v/ i náhled na detailu).</summary>
public sealed record FrameInfo(string Url, bool Sandbox)
{
    public const string SandboxFlags =
        "allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox allow-modals allow-downloads allow-pointer-lock allow-presentation";

    public string? SandboxAttr => Sandbox ? SandboxFlags : null;
}

public sealed class ContentFrame(Store store, ContentUrls urls, ContentAuth auth)
{
    /// <param name="inner">Cesta uvnitř artefaktu (včetně query), nebo null pro kořen.</param>
    public async Task<FrameInfo> BuildAsync(ArtifactRow a, CurrentUser? me, string? inner)
    {
        var path = ContentAuth.SafeReturn(inner);

        // Soukromý obsah: grant rovnou v adrese iframu. Přesměrování přes /auth/grant uvnitř iframu
        // by potřebovalo cookie aplikace, kterou prohlížeč v cross-site rámci nemusí poslat.
        var url = a.Visibility != Visibility.Public && me is not null
            ? auth.GrantRedirect(a.Slug, me.Id, path)
            : urls.Root(a.Slug) + path.TrimStart('/');

        // Sandbox jen pro obsah, který může spouštět skripty (HTML, SVG, XML, výpis souborů).
        // Chrome v sandboxovaném iframu zablokuje prohlížeč PDF („blokováno prohlížečem Chrome“).
        var target = path.Split('?', 2)[0].TrimStart('/');
        if (target.Length == 0 && a.EntryPath is not null && (a.Kind == Kind.Site || a.FileCount == 1))
        {
            target = a.EntryPath;
        }
        else if (target.Length > 0 && target.EndsWith('/'))
        {
            target += "index.html";
        }

        var file = target.Length == 0 || a.CurrentVersionId is null
            ? null
            : await store.GetFileAsync(a.CurrentVersionId, Uri.UnescapeDataString(target));
        return new FrameInfo(url, file is null || ContentTypes.IsActiveDocument(file.ContentType));
    }
}
