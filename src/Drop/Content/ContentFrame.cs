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
    /// <param name="version">An older version, or null for the current version.</param>
    /// <param name="share">The share link that gives the access, if the person has no access as a user.</param>
    public async Task<FrameInfo> BuildAsync(ArtifactRow a, CurrentUser? me, string? inner, VersionRow? version = null, ShareLinkRow? share = null)
    {
        var path = ContentAuth.SafeReturn(inner);
        if (version is not null && !path.StartsWith(ContentHandler.VersionPrefix, StringComparison.Ordinal))
        {
            path = $"{ContentHandler.VersionPrefix}{version.Number}{path}";
        }

        // Private content: put the grant directly into the iframe URL. A redirect through /auth/grant in
        // the iframe needs the application cookie, and the browser possibly does not send it in a cross-site frame.
        var subject = share is not null ? ShareLinks.SubjectPrefix + share.Id : me?.Id;
        var url = a.Visibility != Visibility.Public && subject is not null
            ? auth.GrantRedirect(a.Slug, subject, path)
            : urls.Root(a.Slug) + path.TrimStart('/');

        // Use the sandbox only for content that can run scripts (HTML, SVG, XML, the file listing).
        // Chrome blocks its PDF viewer in a sandboxed iframe ("This page has been blocked by Chrome").
        var target = path.Split('?', 2)[0];
        var versionId = a.CurrentVersionId;
        var entryPath = a.EntryPath;
        var fileCount = a.FileCount;
        if (target.StartsWith(ContentHandler.VersionPrefix, StringComparison.Ordinal))
        {
            var after = target[ContentHandler.VersionPrefix.Length..];
            var slash = after.IndexOf('/');
            version ??= slash > 0 && int.TryParse(after[..slash], out var n) ? await store.GetVersionAsync(a.Id, n) : null;
            target = slash > 0 ? after[slash..] : "/";
            if (version is not null)
            {
                (versionId, entryPath, fileCount) = (version.Id, version.EntryPath, version.FileCount);
            }
        }

        target = target.TrimStart('/');
        if (target.Length == 0 && entryPath is not null && (a.Kind == Kind.Site || fileCount == 1))
        {
            target = entryPath;
        }
        else if (target.Length > 0 && target.EndsWith('/'))
        {
            target += "index.html";
        }

        var file = target.Length == 0 || versionId is null
            ? null
            : await store.GetFileAsync(versionId, Uri.UnescapeDataString(target));
        return new FrameInfo(url, file is null || ContentTypes.IsActiveDocument(file.ContentType));
    }
}
