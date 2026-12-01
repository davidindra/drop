using System.Globalization;
using System.Text.RegularExpressions;

namespace Drop.Config;

/// <summary>Kde se servíruje obsah artefaktů.</summary>
public enum ContentMode
{
    /// <summary>Každý artefakt na vlastní subdoméně <c>&lt;slug&gt;.&lt;content-domain&gt;</c> (doporučeno).</summary>
    Subdomain,

    /// <summary>Artefakty pod cestou <c>&lt;content-url&gt;/&lt;slug&gt;/</c>; HTML běží v CSP sandboxu.</summary>
    Path,
}

public sealed record OidcSettings(string Issuer, string ClientId, string? ClientSecret, string Scopes);

/// <summary>Konfigurace z proměnných prostředí <c>DROP_*</c>.</summary>
public sealed class DropOptions
{
    public required Uri AppUrl { get; init; }
    public required ContentMode ContentMode { get; init; }

    /// <summary>Doména pro obsah v režimu <see cref="ContentMode.Subdomain"/>, např. <c>dropcontent.example.com</c>.</summary>
    public string? ContentDomain { get; init; }

    /// <summary>
    /// Základ adres obsahu. V režimu Path je to celá báze (např. <c>https://drop.example.com/c</c>),
    /// v režimu Subdomain schéma a port pro <c>&lt;slug&gt;.&lt;ContentDomain&gt;</c>.
    /// </summary>
    public required Uri ContentBaseUrl { get; init; }

    public required string DataDir { get; init; }
    public long MaxUploadBytes { get; init; } = 500L * 1024 * 1024;
    public long MaxUnpackedBytes { get; init; } = 2L * 1024 * 1024 * 1024;
    public int MaxFiles { get; init; } = 10_000;
    public TimeSpan? DefaultExpiry { get; init; }
    public bool DevAuth { get; init; }
    public OidcSettings? Oidc { get; init; }
    public IReadOnlyList<string> AllowedGroups { get; init; } = [];
    public IReadOnlyList<string> AdminGroups { get; init; } = [];
    public IReadOnlyList<string> AdminUsers { get; init; } = [];

    /// <summary>Origin aplikace bez koncového lomítka, např. <c>https://drop.example.com</c>.</summary>
    public string AppOrigin => AppUrl.GetLeftPart(UriPartial.Authority);

    public bool AppIsHttps => AppUrl.Scheme == Uri.UriSchemeHttps;

    public bool ContentIsHttps => ContentBaseUrl.Scheme == Uri.UriSchemeHttps;

    /// <summary>Prohlížeč považuje obsah za „secure context“ (HTTPS nebo localhost), takže přijme Secure cookies.</summary>
    public bool ContentSecureContext => ContentIsHttps || IsLoopbackHost(ContentBaseUrl.Host);

    public bool AppSecureContext => AppIsHttps || IsLoopbackHost(AppUrl.Host);

    public static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || host == "127.0.0.1" || host == "[::1]" || host == "::1";

    public static DropOptions FromConfiguration(IConfiguration c)
    {
        var appUrl = ParseUrl(Get(c, "DROP_APP_URL") ?? "http://localhost:8080", "DROP_APP_URL");
        if (appUrl.AbsolutePath != "/" || !string.IsNullOrEmpty(appUrl.Query))
        {
            throw new InvalidOperationException("DROP_APP_URL musí být jen origin (schéma, host, port), bez cesty.");
        }

        var contentDomain = Get(c, "DROP_CONTENT_DOMAIN")?.Trim().TrimStart('.').ToLowerInvariant();
        var contentUrlRaw = Get(c, "DROP_CONTENT_URL");
        ContentMode mode;
        Uri contentBase;
        if (!string.IsNullOrEmpty(contentDomain))
        {
            if (contentUrlRaw is not null)
            {
                throw new InvalidOperationException("Nastav buď DROP_CONTENT_DOMAIN (subdomény), nebo DROP_CONTENT_URL (cesty), ne obojí.");
            }

            if (!Regex.IsMatch(contentDomain, @"^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$|^localhost$"))
            {
                throw new InvalidOperationException($"DROP_CONTENT_DOMAIN „{contentDomain}“ není platná doména.");
            }

            if (contentDomain == appUrl.Host.ToLowerInvariant())
            {
                throw new InvalidOperationException("DROP_CONTENT_DOMAIN nesmí být stejná jako host aplikace.");
            }

            mode = ContentMode.Subdomain;
            var port = appUrl.IsDefaultPort ? "" : $":{appUrl.Port}";
            contentBase = new Uri($"{appUrl.Scheme}://{contentDomain}{port}/");
        }
        else
        {
            mode = ContentMode.Path;
            contentBase = ParseUrl(contentUrlRaw ?? $"{appUrl.GetLeftPart(UriPartial.Authority)}/c", "DROP_CONTENT_URL");
            if (contentBase.AbsolutePath.TrimEnd('/').Length == 0)
            {
                throw new InvalidOperationException("DROP_CONTENT_URL musí obsahovat cestu, např. https://drop.example.com/c");
            }

            if (!string.IsNullOrEmpty(contentBase.Query))
            {
                throw new InvalidOperationException("DROP_CONTENT_URL nesmí obsahovat query.");
            }
        }

        var devAuth = ParseBool(Get(c, "DROP_DEV_AUTH"));
        OidcSettings? oidc = null;
        var issuer = Get(c, "DROP_OIDC_ISSUER");
        if (!string.IsNullOrEmpty(issuer))
        {
            var clientId = Get(c, "DROP_OIDC_CLIENT_ID")
                ?? throw new InvalidOperationException("Chybí DROP_OIDC_CLIENT_ID.");
            var secret = ReadSecret(c, "DROP_OIDC_CLIENT_SECRET");
            oidc = new OidcSettings(issuer, clientId, secret, Get(c, "DROP_OIDC_SCOPES") ?? "openid profile email");
        }

        if (devAuth && oidc is not null)
        {
            throw new InvalidOperationException("DROP_DEV_AUTH a DROP_OIDC_ISSUER nejdou kombinovat.");
        }

        if (!devAuth && oidc is null)
        {
            throw new InvalidOperationException(
                "Není nastavené přihlášení: nastav DROP_OIDC_ISSUER (+ CLIENT_ID/SECRET), nebo pro lokální vývoj DROP_DEV_AUTH=true.");
        }

        return new DropOptions
        {
            AppUrl = appUrl,
            ContentMode = mode,
            ContentDomain = mode == ContentMode.Subdomain ? contentDomain : null,
            ContentBaseUrl = contentBase,
            DataDir = Path.GetFullPath(Get(c, "DROP_DATA") ?? "data"),
            MaxUploadBytes = ParseSize(Get(c, "DROP_MAX_UPLOAD"), 500L * 1024 * 1024, "DROP_MAX_UPLOAD"),
            MaxUnpackedBytes = ParseSize(Get(c, "DROP_MAX_UNPACKED"), 2L * 1024 * 1024 * 1024, "DROP_MAX_UNPACKED"),
            MaxFiles = int.Parse(Get(c, "DROP_MAX_FILES") ?? "10000", CultureInfo.InvariantCulture),
            DefaultExpiry = string.IsNullOrEmpty(Get(c, "DROP_DEFAULT_EXPIRY"))
                ? null
                : ParseDuration(Get(c, "DROP_DEFAULT_EXPIRY")!) ?? throw new InvalidOperationException("DROP_DEFAULT_EXPIRY: neplatná doba (např. 7d, 24h)."),
            DevAuth = devAuth,
            Oidc = oidc,
            AllowedGroups = ParseList(Get(c, "DROP_ALLOWED_GROUPS")),
            AdminGroups = ParseList(Get(c, "DROP_ADMIN_GROUPS")),
            AdminUsers = ParseList(Get(c, "DROP_ADMIN_USERS")),
        };
    }

    private static string? Get(IConfiguration c, string key)
    {
        var v = c[key];
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    private static string? ReadSecret(IConfiguration c, string key)
    {
        var direct = Get(c, key);
        if (direct is not null)
        {
            return direct;
        }

        var file = Get(c, key + "_FILE");
        return file is null ? null : File.ReadAllText(file).Trim();
    }

    private static Uri ParseUrl(string raw, string name)
    {
        if (!Uri.TryCreate(raw.TrimEnd('/') + "/", UriKind.Absolute, out var u)
            || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"{name} „{raw}“ není platná http(s) adresa.");
        }

        return u;
    }

    private static bool ParseBool(string? v) =>
        v is not null && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<string> ParseList(string? v) =>
        v is null ? [] : v.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static long ParseSize(string? v, long fallback, string name)
    {
        if (v is null)
        {
            return fallback;
        }

        var m = Regex.Match(v.Trim(), @"^(\d+(?:\.\d+)?)\s*([kmgt]?)i?b?$", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            throw new InvalidOperationException($"{name}: neplatná velikost „{v}“ (např. 500MB).");
        }

        var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var mult = m.Groups[2].Value.ToLowerInvariant() switch
        {
            "k" => 1024d,
            "m" => 1024d * 1024,
            "g" => 1024d * 1024 * 1024,
            "t" => 1024d * 1024 * 1024 * 1024,
            _ => 1d,
        };
        return (long)(n * mult);
    }

    /// <summary>Doba jako <c>30m</c>, <c>12h</c>, <c>7d</c>, <c>2w</c>; <c>null</c>, když nejde přečíst.</summary>
    public static TimeSpan? ParseDuration(string v)
    {
        var m = Regex.Match(v.Trim(), @"^(\d+)\s*([mhdw])$", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            return null;
        }

        var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value.ToLowerInvariant() switch
        {
            "m" => TimeSpan.FromMinutes(n),
            "h" => TimeSpan.FromHours(n),
            "d" => TimeSpan.FromDays(n),
            _ => TimeSpan.FromDays(7 * n),
        };
    }
}
