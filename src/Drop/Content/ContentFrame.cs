using Drop.Auth;
using Drop.Data;

namespace Drop.Content;

/// <summary>The URL and the sandbox of the iframe with the artifact content (the viewer /v/ and the preview on the detail page).</summary>
public sealed record FrameInfo(string Url, bool Sandbox)
{
    public const string SandboxFlags =
        "allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox allow-modals allow-downloads allow-pointer-lock allow-presentation";

    public string? SandboxAttr => Sandbox ? SandboxFlags : null;
}

public sealed class ContentFrame(Store store, ContentUrls urls, ContentAuth auth)
{
    /// <param name="inner">The path in the artifact (with the query), or null for the root.</param>
    public async Task<FrameInfo> BuildAsync(ArtifactRow a, CurrentUser? me, string? inner)
    {
        var path = ContentAuth.SafeReturn(inner);

        // Private content: put the grant directly into the iframe URL. A redirect through /auth/grant in
        // the iframe needs the application cookie, and the browser possibly does not send it in a cross-site frame.
        var url = a.Visibility != Visibility.Public && me is not null
            ? auth.GrantRedirect(a.Slug, me.Id, path)
            : urls.Root(a.Slug) + path.TrimStart('/');

        // Use the sandbox only for content that can run scripts (HTML, SVG, XML, the file listing).
        // Chrome blocks its PDF viewer in a sandboxed iframe ("This page has been blocked by Chrome").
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
