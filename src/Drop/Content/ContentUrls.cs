using System.Text.RegularExpressions;
using Drop.Config;

namespace Drop.Content;

/// <summary>The result when the application identifies a content request.</summary>
/// <param name="Slug">The identifier of the artifact, or null (the content domain without an artifact).</param>
/// <param name="Rest">The path in the artifact. It always starts with "/".</param>
/// <param name="NeedsSlash">Path mode: <c>/c/slug</c> has no trailing slash; redirect to <c>/c/slug/</c>.</param>
public sealed record ContentMatch(string? Slug, string Rest, bool NeedsSlash);

/// <summary>The content URLs, and the decision if a request is for the content or for the application.</summary>
public sealed partial class ContentUrls(DropOptions o, IHttpContextAccessor http)
{
    private readonly string _basePath = o.ContentBaseUrl.AbsolutePath.TrimEnd('/');
    private readonly string _contentHost = o.ContentBaseUrl.Host.ToLowerInvariant();
    private readonly bool _sharesAppHost = o.ContentMode == ContentMode.Path
        && o.ContentBaseUrl.Host.Equals(o.AppUrl.Host, StringComparison.OrdinalIgnoreCase);

    public bool IsPathMode => o.ContentMode == ContentMode.Path;

    /// <summary>
    /// The origin that the user uses for the application now. If the content and the application use
    /// the same host (Path mode without DROP_CONTENT_URL), the origin comes from the request. Thus the
    /// links work with each server name (localhost, the machine name…). Else it comes from the configuration.
    /// </summary>
    public string AppOrigin() => RequestOrigin() ?? o.AppOrigin;

    private string? RequestOrigin() =>
        _sharesAppHost && http.HttpContext?.Request is { Host.HasValue: true } r ? $"{r.Scheme}://{r.Host}" : null;

    /// <summary>The root URL of the artifact, always with a trailing slash.</summary>
    public string Root(string slug) => o.ContentMode == ContentMode.Subdomain
        ? $"{o.ContentBaseUrl.Scheme}://{slug}.{o.ContentDomain}{Port(o.ContentBaseUrl)}/"
        : $"{RequestOrigin() ?? o.ContentBaseUrl.GetLeftPart(UriPartial.Authority)}{_basePath}/{slug}/";

    /// <summary>The viewer of the artifact in the application (the official link); <paramref name="inner"/> is a path in the artifact.</summary>
    public string Viewer(string slug, string? inner = null) =>
        $"{AppOrigin()}/v/{slug}" + (string.IsNullOrEmpty(inner) || inner == "/" ? "" : "?p=" + Uri.EscapeDataString(inner));

    /// <summary>A share link (see <see cref="Auth.ShareLinks"/>).</summary>
    public string Share(string token) => $"{AppOrigin()}/s/{token}";

    /// <summary>Who can put the content into an iframe (CSP frame-ancestors): the viewer of the application.</summary>
    public string FrameAncestors() => _sharesAppHost ? "'self'" : o.AppOrigin;

    /// <summary>
    /// From where the application can load an iframe (CSP frame-src). Always include 'self': private
    /// content in an iframe can redirect through /auth/grant of the application.
    /// </summary>
    public string FrameSource() => o.ContentMode == ContentMode.Subdomain
        ? $"'self' {o.ContentBaseUrl.Scheme}://*.{o.ContentDomain}{Port(o.ContentBaseUrl)}"
        : _sharesAppHost ? "'self'" : "'self' " + o.ContentBaseUrl.GetLeftPart(UriPartial.Authority);

    /// <summary>The root path of the artifact on its host (for the cookie Path).</summary>
    public string RootPath(string slug) => o.ContentMode == ContentMode.Subdomain ? "/" : $"{_basePath}/{slug}/";

    /// <summary>The URL of a file in the artifact (the application escapes each path segment).</summary>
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

        // Path mode: never serve the application on a separate content host.
        // On a shared host, the path prefix decides (on each host name, thus other server names also work).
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
