using System.Text.RegularExpressions;
using Drop.Config;

namespace Drop.Content;

/// <summary>Výsledek rozpoznání požadavku na obsah.</summary>
/// <param name="Slug">Identifikátor artefaktu, nebo null (obsahová doména bez artefaktu).</param>
/// <param name="Rest">Cesta uvnitř artefaktu, vždy začíná „/“.</param>
/// <param name="NeedsSlash">Režim Path: <c>/c/slug</c> bez lomítka, je potřeba přesměrovat na <c>/c/slug/</c>.</param>
public sealed record ContentMatch(string? Slug, string Rest, bool NeedsSlash);

/// <summary>Adresy obsahu a rozpoznání, jestli požadavek míří na obsah, nebo na aplikaci.</summary>
public sealed partial class ContentUrls(DropOptions o, IHttpContextAccessor http)
{
    private readonly string _basePath = o.ContentBaseUrl.AbsolutePath.TrimEnd('/');
    private readonly string _contentHost = o.ContentBaseUrl.Host.ToLowerInvariant();
    private readonly bool _sharesAppHost = o.ContentMode == ContentMode.Path
        && o.ContentBaseUrl.Host.Equals(o.AppUrl.Host, StringComparison.OrdinalIgnoreCase);

    public bool IsPathMode => o.ContentMode == ContentMode.Path;

    /// <summary>
    /// Origin, na kterém uživatel aplikaci právě používá. Když obsah sdílí host s aplikací (režim
    /// cest bez vlastního DROP_CONTENT_URL), bere se z požadavku, aby odkazy fungovaly přes
    /// libovolné jméno serveru (localhost, název stroje…). Jinak z konfigurace.
    /// </summary>
    public string AppOrigin() => RequestOrigin() ?? o.AppOrigin;

    private string? RequestOrigin() =>
        _sharesAppHost && http.HttpContext?.Request is { Host.HasValue: true } r ? $"{r.Scheme}://{r.Host}" : null;

    /// <summary>Kořenová adresa artefaktu, vždy s koncovým lomítkem.</summary>
    public string Root(string slug) => o.ContentMode == ContentMode.Subdomain
        ? $"{o.ContentBaseUrl.Scheme}://{slug}.{o.ContentDomain}{Port(o.ContentBaseUrl)}/"
        : $"{RequestOrigin() ?? o.ContentBaseUrl.GetLeftPart(UriPartial.Authority)}{_basePath}/{slug}/";

    /// <summary>Prohlížeč artefaktu v aplikaci (oficiální odkaz); <paramref name="inner"/> = cesta uvnitř artefaktu.</summary>
    public string Viewer(string slug, string? inner = null) =>
        $"{AppOrigin()}/v/{slug}" + (string.IsNullOrEmpty(inner) || inner == "/" ? "" : "?p=" + Uri.EscapeDataString(inner));

    /// <summary>Kdo smí obsah vložit do iframu (CSP frame-ancestors): prohlížeč aplikace.</summary>
    public string FrameAncestors() => _sharesAppHost ? "'self'" : o.AppOrigin;

    /// <summary>
    /// Odkud smí prohlížeč aplikace načíst iframe (CSP frame-src). Vždy i 'self': soukromý obsah
    /// se v iframu přesměruje přes /auth/grant v aplikaci.
    /// </summary>
    public string FrameSource() => o.ContentMode == ContentMode.Subdomain
        ? $"'self' {o.ContentBaseUrl.Scheme}://*.{o.ContentDomain}{Port(o.ContentBaseUrl)}"
        : _sharesAppHost ? "'self'" : "'self' " + o.ContentBaseUrl.GetLeftPart(UriPartial.Authority);

    /// <summary>Cesta kořene artefaktu na jeho hostu (pro Path cookies).</summary>
    public string RootPath(string slug) => o.ContentMode == ContentMode.Subdomain ? "/" : $"{_basePath}/{slug}/";

    /// <summary>URL konkrétního souboru artefaktu (cesta se escapuje po segmentech).</summary>
    public string File(string slug, string path) => Root(slug) + EscapePath(path);

    public static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    public ContentMatch? Match(HttpRequest request)
    {
        var host = request.Host.Host.ToLowerInvariant();
        var path = request.Path.Value ?? "/";
        if (path.Length == 0)
        {
            path = "/";
        }

        if (o.ContentMode == ContentMode.Subdomain)
        {
            var domain = o.ContentDomain!;
            if (host == domain)
            {
                return new ContentMatch(null, path, false);
            }

            if (!host.EndsWith("." + domain, StringComparison.Ordinal))
            {
                return null;
            }

            var label = host[..^(domain.Length + 1)];
            return new ContentMatch(SlugRegex().IsMatch(label) ? label : null, path, false);
        }

        // Režim Path: na samostatném hostu obsahu nikdy neservírovat aplikaci;
        // na sdíleném hostu rozhoduje prefix cesty (na libovolném hostu, aby fungoval i přístup přes jiné jméno).
        var onContentHost = host == _contentHost;
        if (!_sharesAppHost && !onContentHost)
        {
            return null;
        }

        if (!path.StartsWith(_basePath + "/", StringComparison.Ordinal))
        {
            return _sharesAppHost ? (path == _basePath ? new ContentMatch(null, "/", false) : null) : new ContentMatch(null, path, false);
        }

        var remainder = path[(_basePath.Length + 1)..];
        var slash = remainder.IndexOf('/');
        var slug = slash < 0 ? remainder : remainder[..slash];
        if (!SlugRegex().IsMatch(slug))
        {
            return new ContentMatch(null, "/", false);
        }

        return slash < 0
            ? new ContentMatch(slug, "/", true)
            : new ContentMatch(slug, remainder[slash..], false);
    }

    private static string Port(Uri u) => u.IsDefaultPort ? "" : $":{u.Port}";

    [GeneratedRegex("^[a-z0-9]{3,63}$")]
    private static partial Regex SlugRegex();
}
