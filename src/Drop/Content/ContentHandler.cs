using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using Drop.Auth;
using Drop.Config;
using Drop.Data;
using Drop.Storage;
using Microsoft.AspNetCore.DataProtection;
using EntityTagHeaderValue = Microsoft.Net.Http.Headers.EntityTagHeaderValue;
using ContentDispositionHeaderValue = Microsoft.Net.Http.Headers.ContentDispositionHeaderValue;

namespace Drop.Content;

/// <summary>
/// Transfers the access from the application to the content. The application issues a short-lived
/// signed grant. The content then sets a cookie that is valid only for that artifact (its subdomain or its path).
/// </summary>
public sealed class ContentAuth(IDataProtectionProvider dp, DropOptions o, ContentUrls urls, Localization.Text t)
{
    public const string AuthPath = "/__drop/auth";
    private static readonly TimeSpan GrantLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromHours(12);

    private readonly ITimeLimitedDataProtector _grant = dp.CreateProtector("drop.content.grant").ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector _cookie = dp.CreateProtector("drop.content.cookie").ToTimeLimitedDataProtector();

    public string IssueGrant(string slug, string userId) => _grant.Protect($"{slug}|{userId}", GrantLifetime);

    public string GrantRedirect(string slug, string userId, string returnPath) =>
        urls.Root(slug) + AuthPath[1..] + "?t=" + Uri.EscapeDataString(IssueGrant(slug, userId)) + "&r=" + Uri.EscapeDataString(SafeReturn(returnPath));

    /// <summary>
    /// A browser accepts a Secure cookie only in a secure context (HTTPS or localhost). The real request
    /// decides, not the configuration. Else the browser ignores the cookie and a redirect loop occurs.
    /// </summary>
    private static bool Secure(HttpRequest r) => r.IsHttps || DropOptions.IsLoopbackHost(r.Host.Host);

    public string CookieName(HttpRequest r, string slug) => o.ContentMode == ContentMode.Subdomain
        ? (r.IsHttps ? "__Host-drop-v" : "drop-v")
        : $"drop-v-{slug}";

    /// <summary>
    /// The content shows in an iframe of the viewer, and in Path mode also in a CSP sandbox (opaque
    /// origin). Thus the browser can treat its requests as cross-site. The cookie must have SameSite=None
    /// (thus Secure) and Partitioned (CHIPS), else the third-party cookie rules block it. The cookie only
    /// gives read access to one artifact, thus there is no CSRF risk. Without a secure context, only Lax
    /// is possible: the page loads, but the subresources of a private artifact do not.
    /// </summary>
    private CookieOptions CookieOptions(HttpRequest r, string slug)
    {
        var secure = Secure(r);
        var c = new CookieOptions
        {
            HttpOnly = true,
            Secure = secure,
            SameSite = secure ? SameSiteMode.None : SameSiteMode.Lax,
            Path = urls.RootPath(slug),
            MaxAge = CookieLifetime,
            IsEssential = true,
        };
        // Use Partitioned only for subdomains (an iframe of a different origin or domain). In Path mode, the
        // sandboxed page (opaque origin) uses a different partition, and the browser does not send the cookie.
        if (secure && o.ContentMode == ContentMode.Subdomain)
        {
            c.Extensions.Add("Partitioned");
        }

        return c;
    }

    /// <summary>The user ID from the content cookie, if the cookie is valid for this artifact.</summary>
    public string? ReadCookie(HttpContext ctx, string slug)
    {
        var value = ctx.Request.Cookies[CookieName(ctx.Request, slug)];
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            var parts = _cookie.Unprotect(value).Split('|', 2);
            return parts.Length == 2 && parts[0] == slug ? parts[1] : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    public async Task ConsumeGrantAsync(HttpContext ctx, string slug)
    {
        string payload;
        try
        {
            payload = _grant.Unprotect(ctx.Request.Query["t"].ToString());
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            await ContentHandler.WriteTextAsync(ctx, 400, t["The access link is not valid or it has expired. Open the artifact again."]);
            return;
        }

        var parts = payload.Split('|', 2);
        if (parts.Length != 2 || parts[0] != slug)
        {
            await ContentHandler.WriteTextAsync(ctx, 400, t["The access link is for a different artifact."]);
            return;
        }

        ctx.Response.Cookies.Append(CookieName(ctx.Request, slug), _cookie.Protect($"{slug}|{parts[1]}", CookieLifetime), CookieOptions(ctx.Request, slug));
        ctx.Response.Redirect(urls.Root(slug) + SafeReturn(ctx.Request.Query["r"].ToString()).TrimStart('/'));
    }

    /// <summary>The return path must be a relative path in the artifact.</summary>
    public static string SafeReturn(string? r) =>
        string.IsNullOrEmpty(r) || r[0] != '/' || r.StartsWith("//", StringComparison.Ordinal) || r.Contains('\\') ? "/" : r;
}

/// <summary>Serves the requests for the artifact content (a separate pipeline branch, outside of the application).</summary>
public sealed class ContentHandler(
    DropOptions o, ContentUrls urls, ContentAuth auth, Store store, BlobStore blobs, TokenService tokens, ShareLinks shares, SiteData data, Localization.Text t)
{
    public const string DataPath = "/__drop/data";
    public const string MePath = "/__drop/me";
    public const string DataScriptPath = "/__drop/data.js";

    private const string Sandbox =
        "sandbox allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-modals allow-downloads allow-pointer-lock allow-presentation";

    public async Task HandleAsync(HttpContext ctx, ContentMatch m)
    {
        var h = ctx.Response.Headers;
        h.XContentTypeOptions = "nosniff";
        h["Referrer-Policy"] = "no-referrer";

        if (m.Slug is null)
        {
            await WriteTextAsync(ctx, 404, t["Not found."]);
            return;
        }

        if (m.NeedsSlash)
        {
            ctx.Response.StatusCode = 301;
            h.Location = urls.Root(m.Slug) + ctx.Request.QueryString;
            return;
        }

        if (m.Rest == DataScriptPath)
        {
            h.CacheControl = "no-cache";
            await Results.Bytes(DataScript.Value, "text/javascript; charset=utf-8").ExecuteAsync(ctx);
            return;
        }

        if (m.Rest == MePath || m.Rest == DataPath || m.Rest.StartsWith(DataPath + "/", StringComparison.Ordinal))
        {
            await HandleDataAsync(ctx, m.Slug, m.Rest);
            return;
        }

        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
        {
            await WriteTextAsync(ctx, 405, t["The artifact content is read-only."]);
            return;
        }

        if (m.Rest == ContentAuth.AuthPath)
        {
            await auth.ConsumeGrantAsync(ctx, m.Slug);
            return;
        }

        // Only the drop viewer can embed the content.
        h.ContentSecurityPolicy = "frame-ancestors " + urls.FrameAncestors();

        // A direct navigation in the browser (not an iframe, not a subresource, not curl): go to the viewer with the bar.
        var download = ctx.Request.Query.ContainsKey("download");
        if (!download && IsTopLevelNavigation(ctx.Request))
        {
            // An image link with target="_blank" opens a new tab without history. In the viewer, the
            // image is in the iframe and the user cannot go back. Show the image itself in the main
            // window: the browser fits it to the window, and the user closes the tab to go back.
            var file = m.Rest.TrimStart('/');
            if (file.Length > 0 && !m.Rest.StartsWith(VersionPrefix, StringComparison.Ordinal)
                && FileKinds.Of(ContentTypes.For(file), file) == FileCategory.Image)
            {
                ctx.Response.Redirect($"{urls.AppOrigin()}/v/{m.Slug}/f/{ContentUrls.EscapePath(file)}");
                return;
            }

            var inner = m.Rest + ctx.Request.QueryString;
            ctx.Response.Redirect(urls.Viewer(m.Slug, inner == "/" ? null : inner));
            return;
        }

        var artifact = await store.GetArtifactBySlugAsync(m.Slug);
        if (artifact is null || !artifact.IsLive(Clock.Now()) || artifact.CurrentVersionId is null)
        {
            await WriteTextAsync(ctx, 404, t["The artifact does not exist, or it was deleted, or it has expired."]);
            return;
        }

        if (artifact.Visibility != Visibility.Public)
        {
            var (viewer, share) = await ResolveViewerAsync(ctx, artifact);
            if (viewer is null && share is null)
            {
                if (TokenService.FromHeader(ctx.Request) is not null)
                {
                    await WriteTextAsync(ctx, 401, t["The API token is not valid."]);
                    return;
                }

                ctx.Response.Redirect($"{urls.AppOrigin()}/auth/grant?slug={m.Slug}&r={Uri.EscapeDataString(m.Rest + ctx.Request.QueryString)}");
                return;
            }

            if (share is null && !Access.CanView(viewer, artifact))
            {
                await WriteTextAsync(ctx, 403, t["You do not have access to this artifact."]);
                return;
            }

            h.CacheControl = "private, no-cache";
        }
        else
        {
            h.CacheControl = "no-cache";
        }

        // An older version: /__drop/v/<number>/<path>. Relative links in the version stay below this prefix.
        var rest = m.Rest;
        VersionRow? version = null;
        if (rest.StartsWith(VersionPrefix, StringComparison.Ordinal))
        {
            var after = rest[VersionPrefix.Length..];
            var slash = after.IndexOf('/');
            if (slash < 0)
            {
                ctx.Response.StatusCode = 301;
                h.Location = urls.Root(m.Slug) + VersionPrefix[1..] + after + "/";
                return;
            }

            if (!int.TryParse(after[..slash], out var number) || (version = await store.GetVersionAsync(artifact.Id, number)) is null)
            {
                await WriteTextAsync(ctx, 404, t["The version does not exist."]);
                return;
            }

            rest = after[slash..];
        }

        await ServeAsync(ctx, artifact, rest, version);
    }

    /// <summary>The path prefix for an older version of an artifact.</summary>
    public const string VersionPrefix = "/__drop/v/";

    /// <summary>The root URL of a version: the artifact root for the current version, else with the version prefix.</summary>
    private string VersionRoot(string slug, VersionRow? version) =>
        urls.Root(slug) + (version is null ? "" : $"{VersionPrefix[1..]}{version.Number}/");

    /// <summary>A navigation of the main window (Fetch Metadata). Browsers without these headers and API clients get no redirect.</summary>
    public static bool IsTopLevelNavigation(HttpRequest r) =>
        r.Headers["Sec-Fetch-Dest"] == "document" && r.Headers["Sec-Fetch-Mode"] == "navigate";

    private static void AddCsp(HttpContext ctx, string directive)
    {
        var existing = ctx.Response.Headers.ContentSecurityPolicy.ToString();
        ctx.Response.Headers.ContentSecurityPolicy = string.IsNullOrEmpty(existing) ? directive : directive + "; " + existing;
    }

    private static readonly Lazy<byte[]> DataScript = new(() =>
    {
        using var s = typeof(ContentHandler).Assembly.GetManifestResourceStream("Drop.content.data.js")!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    });

    /// <summary>
    /// The site data API on the content origin: GET/PUT/DELETE /__drop/data/&lt;key&gt;, GET /__drop/data
    /// (all, ?since=&lt;rev&gt; for a watch) and GET /__drop/me. The content cookie of the artifact gives
    /// the access, thus a site can use only its own data.
    /// </summary>
    private async Task HandleDataAsync(HttpContext ctx, string slug, string rest)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        try
        {
            // In the path mode, all sites share one origin and run in a sandbox (an opaque origin).
            // Then the API cannot make sure that a request comes from the site itself.
            if (urls.IsPathMode && TokenService.FromHeader(ctx.Request) is null)
            {
                throw new DropException(501, "Site data needs a content domain with subdomains (DROP_CONTENT_DOMAIN).");
            }

            var a = await store.GetArtifactBySlugAsync(slug);
            if (a is null || !a.IsLive(Clock.Now()) || a.CurrentVersionId is null)
            {
                throw new DropException(404, "The artifact does not exist.");
            }

            var (user, share) = await ResolveViewerAsync(ctx, a);
            if (!Access.CanView(user, a) && share is null)
            {
                throw user is null
                    ? new DropException(401, "Open the site again: your access has expired.")
                    : new DropException(403, "You do not have access to this artifact.");
            }

            var req = ctx.Request;
            var read = HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method);
            if (rest == MePath)
            {
                await WriteJsonAsync(ctx, 200, new { user = user is null ? null : new { name = user.Name }, canWrite = SiteData.CanWrite(user, a) });
                return;
            }

            var key = rest.Length > DataPath.Length + 1 ? rest[(DataPath.Length + 1)..] : null;
            if (read && key is null)
            {
                var since = long.TryParse(req.Query["since"], out var s) ? s : (long?)null;
                if (since is not null && await data.RevAsync(a.Id) == since)
                {
                    await WriteJsonAsync(ctx, 200, new { rev = since });
                    return;
                }

                var (rev, items) = await data.ListAsync(a.Id);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsync($$"""{"rev":{{rev}},"data":{{SiteData.ToJsonObject(items)}}}""");
                return;
            }

            if (read)
            {
                var item = await data.GetAsync(a.Id, key!) ?? throw new DropException(404, "The key does not exist.");
                ctx.Response.Headers.ETag = item.ETag;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsync(item.Value);
                return;
            }

            if (key is null || !(HttpMethods.IsPut(req.Method) || HttpMethods.IsDelete(req.Method)))
            {
                throw new DropException(405, "Use GET, PUT or DELETE with a key.");
            }

            RequireSameOrigin(ctx, slug);
            if (!SiteData.CanWrite(user, a))
            {
                throw new DropException(403, "You can only read the data of this site.");
            }

            if (HttpMethods.IsDelete(req.Method))
            {
                if (!await data.DeleteAsync(a, key, user, req.Headers.IfMatch))
                {
                    throw new DropException(404, "The key does not exist.");
                }

                ctx.Response.StatusCode = 204;
                return;
            }

            var value = await SiteData.ReadBodyAsync(req, ctx.RequestAborted);
            var saved = await data.SetAsync(a, key, value, user, req.Headers.IfMatch, req.Headers.IfNoneMatch);
            ctx.Response.Headers.ETag = saved.ETag;
            await WriteJsonAsync(ctx, 200, new { key = saved.Key, rev = saved.Rev });
        }
        catch (DropException e)
        {
            await WriteJsonAsync(ctx, e.Status, new { error = t.Format(e.Template, e.Args) });
        }
    }

    /// <summary>
    /// The sites of drop are same-site (subdomains of one domain), thus the browser sends the cookie also
    /// with a request from a different artifact. A change must come from the origin of the artifact itself.
    /// API clients (curl) send no Fetch Metadata and no Origin.
    /// </summary>
    private void RequireSameOrigin(HttpContext ctx, string slug)
    {
        var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        var origin = ctx.Request.Headers.Origin.ToString();
        var own = urls.Root(slug).TrimEnd('/');
        if ((site.Length > 0 && site != "same-origin") || (origin.Length > 0 && !origin.Equals(own, StringComparison.OrdinalIgnoreCase)))
        {
            throw new DropException(403, "Only the site itself can change its data.");
        }
    }

    private static async Task WriteJsonAsync(HttpContext ctx, int status, object value)
    {
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(value);
    }

    /// <summary>The user (API token or content cookie), or the share link from the content cookie.</summary>
    private async Task<(CurrentUser? User, ShareLinkRow? Share)> ResolveViewerAsync(HttpContext ctx, ArtifactRow a)
    {
        var token = TokenService.FromHeader(ctx.Request);
        if (token is not null)
        {
            var u = await tokens.ValidateAsync(token);
            return (u is null ? null : CurrentUser.FromRow(u, viaCookie: false), null);
        }

        var subject = auth.ReadCookie(ctx, a.Slug);
        if (subject is null)
        {
            return (null, null);
        }

        if (subject.StartsWith(ShareLinks.SubjectPrefix, StringComparison.Ordinal))
        {
            return (null, await shares.FromSubjectAsync(subject, a));
        }

        var user = await store.GetUserAsync(subject);
        return (user is null ? null : CurrentUser.FromRow(user, viaCookie: false), null);
    }

    private async Task ServeAsync(HttpContext ctx, ArtifactRow a, string rest, VersionRow? version)
    {
        var versionId = version?.Id ?? a.CurrentVersionId!;
        var entryPath = version is null ? a.EntryPath : version.EntryPath;
        var fileCount = version?.FileCount ?? a.FileCount;
        var root = VersionRoot(a.Slug, version);
        var path = rest.TrimStart('/');

        if (path.Length == 0)
        {
            if (a.Kind == Kind.Site && entryPath is not null)
            {
                path = entryPath;
            }
            else if (entryPath is not null && fileCount == 1)
            {
                ctx.Response.Redirect(root + ContentUrls.EscapePath(entryPath) + ctx.Request.QueryString);
                return;
            }
            else
            {
                await WriteListingAsync(ctx, a, await store.ListFilesAsync(versionId));
                return;
            }
        }
        else if (path.EndsWith('/'))
        {
            path += "index.html";
        }

        var file = await store.GetFileAsync(versionId, path);
        if (file is null)
        {
            var trimmed = path.TrimEnd('/');
            if (!path.EndsWith("index.html", StringComparison.Ordinal) && await store.GetFileAsync(versionId, trimmed + "/index.html") is not null)
            {
                ctx.Response.StatusCode = 301;
                ctx.Response.Headers.Location = root + ContentUrls.EscapePath(trimmed) + "/";
                return;
            }

            // A site with its own 404.html gets it. Else a page navigation to a path without a file
            // extension shows the entry file: a single-page application does its routing in the browser.
            // This is the rule of Cloudflare Pages; thus the user does not have to select an "SPA mode".
            if (a.Kind == Kind.Site)
            {
                if (await store.GetFileAsync(versionId, "404.html") is { } notFound)
                {
                    await SendFileAsync(ctx, notFound, 404);
                    return;
                }

                if (entryPath is not null && !Path.HasExtension(trimmed) && IsPageNavigation(ctx.Request)
                    && await store.GetFileAsync(versionId, entryPath) is { } entryFile)
                {
                    await SendFileAsync(ctx, entryFile, 200);
                    return;
                }
            }

            await WriteTextAsync(ctx, 404, t["The artifact does not contain this file."]);
            return;
        }

        if (FileKinds.Of(file.ContentType, file.Path) == FileCategory.Image)
        {
            // The same URL gives a page or the image: the cache must keep the two responses apart.
            ctx.Response.Headers.Vary = "Sec-Fetch-Dest";
            if (ctx.Request.Headers["Sec-Fetch-Dest"] == "iframe" && !ctx.Request.Query.ContainsKey("download"))
            {
                await WriteImagePageAsync(ctx, file, root);
                return;
            }
        }

        await SendFileAsync(ctx, file, 200);
    }

    /// <summary>
    /// A link in a site can open an image in the viewer iframe. A mobile browser fits an image to the
    /// screen only in the main window: in an iframe, it shows the image at full size, thus the user sees
    /// only a part of it. This page fits the image to the width. A tap shows the full size and back.
    /// </summary>
    private async Task WriteImagePageAsync(HttpContext ctx, FileRow file, string root)
    {
        var nonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        var csp = $"default-src 'none'; img-src 'self'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'";
        AddCsp(ctx, urls.IsPathMode ? Sandbox + "; " + csp : csp);
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentType = "text/html; charset=utf-8";
        var name = WebUtility.HtmlEncode(Path.GetFileName(file.Path));
        var src = WebUtility.HtmlEncode(Uri.EscapeDataString(Path.GetFileName(file.Path)));
        var back = WebUtility.HtmlEncode(t["Back"]);
        root = JavaScriptEncoder.Default.Encode(root);
        await ctx.Response.WriteAsync($$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{name}}</title><style nonce="{{nonce}}">
            html,body{margin:0;background:#0e1116}
            body{display:flex;align-items:center;justify-content:center;min-height:100vh}
            img{display:block;max-width:100%;max-height:100vh;width:auto;height:auto;cursor:zoom-in}
            body.full{display:block}body.full img{max-width:none;max-height:none;cursor:zoom-out}
            button{position:fixed;left:12px;top:12px;z-index:1;font:600 15px/1 system-ui,sans-serif;color:#fff;background:rgb(0 0 0 / .6);border:1px solid rgb(255 255 255 / .3);border-radius:999px;padding:10px 16px;cursor:pointer}
            </style></head><body><button type="button">← {{back}}</button><img src="{{src}}" alt="{{name}}"><script nonce="{{nonce}}">
            const img = document.querySelector("img");
            // The image page replaced the site page in the iframe: go back to it.
            // Without history (a new tab), go to the start page of the site.
            const back = () => history.length > 1 ? history.back() : location.assign("{{root}}");
            document.querySelector("button").addEventListener("click", back);
            addEventListener("keydown", (e) => { if (e.key === "Escape") back(); });
            img.addEventListener("click", (e) => {
              // Keep the point under the finger in view when the image changes its size.
              const r = img.getBoundingClientRect(), fx = (e.clientX - r.left) / r.width, fy = (e.clientY - r.top) / r.height;
              document.body.classList.toggle("full");
              const n = img.getBoundingClientRect();
              scrollTo(scrollX + n.left + fx * n.width - e.clientX, scrollY + n.top + fy * n.height - e.clientY);
            });
            </script></body></html>
            """);
    }

    /// <summary>A request for a page (not a script, an image or a fetch). Old browsers do not send Sec-Fetch-Dest; then use Accept.</summary>
    private static bool IsPageNavigation(HttpRequest request)
    {
        var dest = request.Headers["Sec-Fetch-Dest"].ToString();
        return dest.Length > 0
            ? dest is "document" or "iframe"
            : request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    private async Task SendFileAsync(HttpContext ctx, FileRow file, int status)
    {
        var h = ctx.Response.Headers;
        if (urls.IsPathMode && ContentTypes.IsActiveDocument(file.ContentType))
        {
            AddCsp(ctx, Sandbox);
        }

        if (file.ContentType == "application/octet-stream" || ctx.Request.Query.ContainsKey("download"))
        {
            h.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = Path.GetFileName(file.Path) }.ToString();
        }

        var physical = blobs.PathFor(file.BlobSha256);
        if (status != 200)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = file.ContentType;
            await ctx.Response.SendFileAsync(physical);
            return;
        }

        await Results.File(physical, file.ContentType, entityTag: new EntityTagHeaderValue($"\"{file.BlobSha256}\""), enableRangeProcessing: true)
            .ExecuteAsync(ctx);
    }

    private async Task WriteListingAsync(HttpContext ctx, ArtifactRow a, IReadOnlyList<FileRow> files)
    {
        if (urls.IsPathMode)
        {
            AddCsp(ctx, Sandbox);
        }

        var sb = new StringBuilder();
        var title = WebUtility.HtmlEncode(a.Title);
        sb.Append("<!doctype html><html lang=\"").Append(t.Lang).Append("\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
          .Append("<title>").Append(title).Append("</title><style>")
          .Append("body{font:15px/1.5 system-ui,sans-serif;max-width:860px;margin:2rem auto;padding:0 1rem;color:#1d2330;background:#fff}")
          .Append("@media(prefers-color-scheme:dark){body{color:#e4e8f0;background:#14171d}a{color:#8ab4ff}td{border-color:#2a2f3a!important}}")
          .Append("table{width:100%;border-collapse:collapse}td{padding:.4rem .5rem;border-bottom:1px solid #e3e6ec}td.s{text-align:right;white-space:nowrap;color:#7a8394}")
          .Append("h1{font-size:1.3rem}p{color:#7a8394}</style></head><body>")
          .Append("<h1>").Append(title).Append("</h1><p>").Append(t.Plural(files.Count, "{0} file", "{0} files")).Append(" · ").Append(t.Size(files.Sum(f => f.Size))).Append("</p><table>");
        foreach (var f in files)
        {
            // a new tab: the file (for example a PDF) opens in the viewer /v/ without the sandbox of the listing
            sb.Append("<tr><td><a target=\"_blank\" rel=\"noopener\" href=\"").Append(WebUtility.HtmlEncode(ContentUrls.EscapePath(f.Path))).Append("\">")
              .Append(WebUtility.HtmlEncode(f.Path)).Append("</a></td><td class=\"s\">").Append(t.Size(f.Size)).Append("</td></tr>");
        }

        sb.Append("</table></body></html>");
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(sb.ToString());
    }

    public static async Task WriteTextAsync(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync(message + "\n");
    }
}

public static class Format
{
    public static string Size(long bytes, bool decimalComma = false)
    {
        string[] units = ["B", "kB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }

        return i == 0 ? $"{bytes} B" : v.ToString(v < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture).Replace('.', decimalComma ? ',' : '.') + " " + units[i];
    }
}
