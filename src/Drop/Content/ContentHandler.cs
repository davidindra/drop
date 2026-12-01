using System.Net;
using System.Text;
using Drop.Auth;
using Drop.Config;
using Drop.Data;
using Drop.Storage;
using Microsoft.AspNetCore.DataProtection;
using EntityTagHeaderValue = Microsoft.Net.Http.Headers.EntityTagHeaderValue;
using ContentDispositionHeaderValue = Microsoft.Net.Http.Headers.ContentDispositionHeaderValue;

namespace Drop.Content;

/// <summary>
/// Předání oprávnění z aplikace na obsah: aplikace vydá krátkodobý podepsaný grant, obsah z něj
/// nastaví cookie platnou jen pro daný artefakt (jeho subdoménu, nebo jeho cestu).
/// </summary>
public sealed class ContentAuth(IDataProtectionProvider dp, DropOptions o, ContentUrls urls)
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
    /// Prohlížeč přijme Secure cookie jen v „secure contextu“ (HTTPS nebo localhost). Rozhoduje
    /// skutečný požadavek, ne konfigurace: jinak by cookie zahodil a vznikla by smyčka přesměrování.
    /// </summary>
    private static bool Secure(HttpRequest r) => r.IsHttps || DropOptions.IsLoopbackHost(r.Host.Host);

    public string CookieName(HttpRequest r, string slug) => o.ContentMode == ContentMode.Subdomain
        ? (r.IsHttps ? "__Host-drop-v" : "drop-v")
        : $"drop-v-{slug}";

    /// <summary>
    /// Obsah se zobrazuje v iframu prohlížeče aplikace a v režimu Path navíc v CSP sandboxu
    /// (opaque origin), takže jeho požadavky můžou být pro prohlížeč cross-site. Cookie proto
    /// potřebuje SameSite=None (a tím Secure) a Partitioned (CHIPS), aby ji neblokovalo omezení
    /// cookies třetích stran. Cookie jen čte jeden artefakt, CSRF tu nehrozí. Bez secure contextu
    /// zbývá Lax: stránka se načte, podzdroje soukromého artefaktu ne.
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
        // Partitioned jen u subdomén (iframe jiného originu, případně jiné domény). V režimu Path by
        // sandboxovaná stránka (opaque origin) padla do jiného oddílu a cookie by se jí neposlala.
        if (secure && o.ContentMode == ContentMode.Subdomain)
        {
            c.Extensions.Add("Partitioned");
        }

        return c;
    }

    /// <summary>ID uživatele z cookie obsahu, pokud je platná pro tento artefakt.</summary>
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
            await ContentHandler.WriteTextAsync(ctx, 400, "Odkaz pro přístup je neplatný nebo prošlý. Otevři artefakt znovu.");
            return;
        }

        var parts = payload.Split('|', 2);
        if (parts.Length != 2 || parts[0] != slug)
        {
            await ContentHandler.WriteTextAsync(ctx, 400, "Odkaz pro přístup patří jinému artefaktu.");
            return;
        }

        ctx.Response.Cookies.Append(CookieName(ctx.Request, slug), _cookie.Protect($"{slug}|{parts[1]}", CookieLifetime), CookieOptions(ctx.Request, slug));
        ctx.Response.Redirect(urls.Root(slug) + SafeReturn(ctx.Request.Query["r"].ToString()).TrimStart('/'));
    }

    /// <summary>Návratová cesta smí být jen relativní uvnitř artefaktu.</summary>
    public static string SafeReturn(string? r) =>
        string.IsNullOrEmpty(r) || r[0] != '/' || r.StartsWith("//", StringComparison.Ordinal) || r.Contains('\\') ? "/" : r;
}

/// <summary>Obsluha požadavků na obsah artefaktů (vlastní větev pipeline, mimo aplikaci).</summary>
public sealed class ContentHandler(
    DropOptions o, ContentUrls urls, ContentAuth auth, Store store, BlobStore blobs, TokenService tokens)
{
    private const string Sandbox =
        "sandbox allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-modals allow-downloads allow-pointer-lock allow-presentation";

    public async Task HandleAsync(HttpContext ctx, ContentMatch m)
    {
        var h = ctx.Response.Headers;
        h.XContentTypeOptions = "nosniff";
        h["Referrer-Policy"] = "no-referrer";

        if (m.Slug is null)
        {
            await WriteTextAsync(ctx, 404, "Nenalezeno.");
            return;
        }

        if (m.NeedsSlash)
        {
            ctx.Response.StatusCode = 301;
            h.Location = urls.Root(m.Slug) + ctx.Request.QueryString;
            return;
        }

        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
        {
            await WriteTextAsync(ctx, 405, "Obsah artefaktu je jen ke čtení.");
            return;
        }

        if (m.Rest == ContentAuth.AuthPath)
        {
            await auth.ConsumeGrantAsync(ctx, m.Slug);
            return;
        }

        // Obsah smí být vložený jen do prohlížeče dropu.
        h.ContentSecurityPolicy = "frame-ancestors " + urls.FrameAncestors();

        // Přímé otevření v prohlížeči (ne v iframu, ne podzdroj, ne curl) → prohlížeč s lištou.
        var download = ctx.Request.Query.ContainsKey("download");
        if (!download && IsTopLevelNavigation(ctx.Request))
        {
            var inner = m.Rest + ctx.Request.QueryString;
            ctx.Response.Redirect(urls.Viewer(m.Slug, inner == "/" ? null : inner));
            return;
        }

        var artifact = await store.GetArtifactBySlugAsync(m.Slug);
        if (artifact is null || !artifact.IsLive(Clock.Now()) || artifact.CurrentVersionId is null)
        {
            await WriteTextAsync(ctx, 404, "Artefakt neexistuje, byl smazán, nebo vypršel.");
            return;
        }

        if (artifact.Visibility != Visibility.Public)
        {
            var viewer = await ResolveViewerAsync(ctx, m.Slug);
            if (viewer is null)
            {
                if (TokenService.FromHeader(ctx.Request) is not null)
                {
                    await WriteTextAsync(ctx, 401, "Neplatný API token.");
                    return;
                }

                ctx.Response.Redirect($"{urls.AppOrigin()}/auth/grant?slug={m.Slug}&r={Uri.EscapeDataString(m.Rest + ctx.Request.QueryString)}");
                return;
            }

            if (!Access.CanView(viewer, artifact))
            {
                await WriteTextAsync(ctx, 403, "K tomuto artefaktu nemáš přístup.");
                return;
            }

            h.CacheControl = "private, no-cache";
        }
        else
        {
            h.CacheControl = "no-cache";
        }

        await ServeAsync(ctx, artifact, m.Rest);
    }

    /// <summary>Navigace hlavního okna (Fetch Metadata). Prohlížeče bez těchto hlaviček a API klienti se nepřesměrují.</summary>
    public static bool IsTopLevelNavigation(HttpRequest r) =>
        r.Headers["Sec-Fetch-Dest"] == "document" && r.Headers["Sec-Fetch-Mode"] == "navigate";

    private static void AddCsp(HttpContext ctx, string directive)
    {
        var existing = ctx.Response.Headers.ContentSecurityPolicy.ToString();
        ctx.Response.Headers.ContentSecurityPolicy = string.IsNullOrEmpty(existing) ? directive : directive + "; " + existing;
    }

    private async Task<CurrentUser?> ResolveViewerAsync(HttpContext ctx, string slug)
    {
        var token = TokenService.FromHeader(ctx.Request);
        if (token is not null)
        {
            var u = await tokens.ValidateAsync(token);
            return u is null ? null : CurrentUser.FromRow(u, viaCookie: false);
        }

        var userId = auth.ReadCookie(ctx, slug);
        if (userId is null)
        {
            return null;
        }

        var user = await store.GetUserAsync(userId);
        return user is null ? null : CurrentUser.FromRow(user, viaCookie: false);
    }

    private async Task ServeAsync(HttpContext ctx, ArtifactRow a, string rest)
    {
        var versionId = a.CurrentVersionId!;
        var path = rest.TrimStart('/');

        if (path.Length == 0)
        {
            if (a.Kind == Kind.Site && a.EntryPath is not null)
            {
                path = a.EntryPath;
            }
            else if (a.EntryPath is not null && a.FileCount == 1)
            {
                ctx.Response.Redirect(urls.File(a.Slug, a.EntryPath) + ctx.Request.QueryString);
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
                ctx.Response.Headers.Location = urls.Root(a.Slug) + ContentUrls.EscapePath(trimmed) + "/";
                return;
            }

            var notFound = a.Kind == Kind.Site ? await store.GetFileAsync(versionId, "404.html") : null;
            if (notFound is not null)
            {
                await SendFileAsync(ctx, notFound, 404);
                return;
            }

            await WriteTextAsync(ctx, 404, "Soubor v artefaktu není.");
            return;
        }

        await SendFileAsync(ctx, file, 200);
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
        sb.Append("<!doctype html><html lang=\"cs\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
          .Append("<title>").Append(title).Append("</title><style>")
          .Append("body{font:15px/1.5 system-ui,sans-serif;max-width:860px;margin:2rem auto;padding:0 1rem;color:#1d2330;background:#fff}")
          .Append("@media(prefers-color-scheme:dark){body{color:#e4e8f0;background:#14171d}a{color:#8ab4ff}td{border-color:#2a2f3a!important}}")
          .Append("table{width:100%;border-collapse:collapse}td{padding:.4rem .5rem;border-bottom:1px solid #e3e6ec}td.s{text-align:right;white-space:nowrap;color:#7a8394}")
          .Append("h1{font-size:1.3rem}p{color:#7a8394}</style></head><body>")
          .Append("<h1>").Append(title).Append("</h1><p>").Append(files.Count).Append(" souborů · ").Append(Format.Size(files.Sum(f => f.Size))).Append("</p><table>");
        foreach (var f in files)
        {
            // nová karta: soubor (např. PDF) se otevře v prohlížeči /v/ bez sandboxu výpisu
            sb.Append("<tr><td><a target=\"_blank\" rel=\"noopener\" href=\"").Append(WebUtility.HtmlEncode(ContentUrls.EscapePath(f.Path))).Append("\">")
              .Append(WebUtility.HtmlEncode(f.Path)).Append("</a></td><td class=\"s\">").Append(Format.Size(f.Size)).Append("</td></tr>");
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
    public static string Size(long bytes)
    {
        string[] units = ["B", "kB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }

        return i == 0 ? $"{bytes} B" : v.ToString(v < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture).Replace('.', ',') + " " + units[i];
    }
}
