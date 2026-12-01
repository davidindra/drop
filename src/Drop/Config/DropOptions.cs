using System.Globalization;
using System.Text.RegularExpressions;

namespace Drop.Config;

/// <summary>Where the application serves the content of the artifacts.</summary>
public enum ContentMode
{
    /// <summary>Each artifact on its own subdomain <c>&lt;slug&gt;.&lt;content-domain&gt;</c> (recommended).</summary>
    Subdomain,

    /// <summary>The artifacts below the path <c>&lt;content-url&gt;/&lt;slug&gt;/</c>; HTML runs in a CSP sandbox.</summary>
    Path,
}

public sealed record OidcSettings(string Issuer, string ClientId, string? ClientSecret, string Scopes);

/// <summary>One local user with a password from the configuration (operation without SSO).</summary>
public sealed record LocalUser(string UserName, string Password);

/// <summary>The configuration from the <c>DROP_*</c> environment variables.</summary>
public sealed class DropOptions
{
    public required Uri AppUrl { get; init; }
    public required ContentMode ContentMode { get; init; }

    /// <summary>The content domain in the <see cref="ContentMode.Subdomain"/> mode, for example <c>dropcontent.example.com</c>.</summary>
    public string? ContentDomain { get; init; }

    /// <summary>
    /// The base of the content URLs. In the Path mode, this is the full base (for example
    /// <c>https://drop.example.com/c</c>). In the Subdomain mode, it gives the scheme and the port for
    /// <c>&lt;slug&gt;.&lt;ContentDomain&gt;</c>.
    /// </summary>
    public required Uri ContentBaseUrl { get; init; }

    public required string DataDir { get; init; }
    public long MaxUploadBytes { get; init; } = 500L * 1024 * 1024;
    public long MaxUnpackedBytes { get; init; } = 2L * 1024 * 1024 * 1024;
    public int MaxFiles { get; init; } = 10_000;
    public TimeSpan? DefaultExpiry { get; init; }

    /// <summary>The time after a delete or an expiry, until the maintenance job removes the data.</summary>
    public TimeSpan PurgeAfter { get; init; } = TimeSpan.FromDays(30);

    /// <summary>The directory for the scheduled backups (DROP_BACKUP_DIR). Null: no scheduled backups.</summary>
    public string? BackupDir { get; init; }
    public TimeSpan BackupInterval { get; init; } = TimeSpan.FromDays(1);
    public int BackupKeep { get; init; } = 7;
    public bool DevAuth { get; init; }
    public OidcSettings? Oidc { get; init; }
    public LocalUser? Local { get; init; }
    public IReadOnlyList<string> AllowedGroups { get; init; } = [];
    public IReadOnlyList<string> AdminGroups { get; init; } = [];
    public IReadOnlyList<string> AdminUsers { get; init; } = [];

    /// <summary>The origin of the application without a trailing slash, for example <c>https://drop.example.com</c>.</summary>
    public string AppOrigin => AppUrl.GetLeftPart(UriPartial.Authority);

    public bool AppIsHttps => AppUrl.Scheme == Uri.UriSchemeHttps;

    public bool ContentIsHttps => ContentBaseUrl.Scheme == Uri.UriSchemeHttps;

    /// <summary>The browser treats the content as a secure context (HTTPS or localhost), thus it accepts Secure cookies.</summary>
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
            throw new InvalidOperationException("DROP_APP_URL must be an origin only (scheme, host, port), without a path.");
        }

        var contentDomain = Get(c, "DROP_CONTENT_DOMAIN")?.Trim().TrimStart('.').ToLowerInvariant();
        var contentUrlRaw = Get(c, "DROP_CONTENT_URL");
        ContentMode mode;
        Uri contentBase;
        if (!string.IsNullOrEmpty(contentDomain))
        {
            if (contentUrlRaw is not null)
            {
                throw new InvalidOperationException("Set DROP_CONTENT_DOMAIN (subdomains) or DROP_CONTENT_URL (paths), not the two.");
            }

            if (!Regex.IsMatch(contentDomain, @"^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$|^localhost$"))
            {
                throw new InvalidOperationException($"DROP_CONTENT_DOMAIN \"{contentDomain}\" is not a valid domain.");
            }

            if (contentDomain == appUrl.Host.ToLowerInvariant())
            {
                throw new InvalidOperationException("DROP_CONTENT_DOMAIN must not be the same as the host of the application.");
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
                throw new InvalidOperationException("DROP_CONTENT_URL must contain a path, for example https://drop.example.com/c");
            }

            if (!string.IsNullOrEmpty(contentBase.Query))
            {
                throw new InvalidOperationException("DROP_CONTENT_URL must not contain a query.");
            }
        }

        var devAuth = ParseBool(Get(c, "DROP_DEV_AUTH"));
        OidcSettings? oidc = null;
        var issuer = Get(c, "DROP_OIDC_ISSUER");
        if (!string.IsNullOrEmpty(issuer))
        {
            var clientId = Get(c, "DROP_OIDC_CLIENT_ID")
                ?? throw new InvalidOperationException("DROP_OIDC_CLIENT_ID is missing.");
            var secret = ReadSecret(c, "DROP_OIDC_CLIENT_SECRET");
            oidc = new OidcSettings(issuer, clientId, secret, Get(c, "DROP_OIDC_SCOPES") ?? "openid profile email");
        }

        LocalUser? local = null;
        var userName = Get(c, "DROP_USER");
        var password = ReadSecret(c, "DROP_PASSWORD");
        if (userName is not null || password is not null)
        {
            if (userName is null || password is null)
            {
                throw new InvalidOperationException("Set DROP_USER and DROP_PASSWORD (or DROP_PASSWORD_FILE) together.");
            }

            if (password.Length < 8)
            {
                throw new InvalidOperationException("DROP_PASSWORD must have at least 8 characters.");
            }

            local = new LocalUser(userName, password);
        }

        var modes = (devAuth ? 1 : 0) + (oidc is not null ? 1 : 0) + (local is not null ? 1 : 0);
        if (modes > 1)
        {
            throw new InvalidOperationException("Use only one sign-in method: DROP_OIDC_ISSUER, DROP_USER/DROP_PASSWORD or DROP_DEV_AUTH.");
        }

        if (modes == 0)
        {
            throw new InvalidOperationException(
                "No sign-in method is set: set DROP_OIDC_ISSUER (and CLIENT_ID/SECRET), or DROP_USER and DROP_PASSWORD for one local user, or DROP_DEV_AUTH=true for local development.");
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
                : ParseDuration(Get(c, "DROP_DEFAULT_EXPIRY")!) ?? throw new InvalidOperationException("DROP_DEFAULT_EXPIRY: the duration is not valid (for example 7d, 24h)."),
            PurgeAfter = Get(c, "DROP_PURGE_AFTER") is { } purge
                ? ParseDuration(purge) ?? throw new InvalidOperationException("DROP_PURGE_AFTER: the duration is not valid (for example 30d).")
                : TimeSpan.FromDays(30),
            BackupDir = string.IsNullOrEmpty(Get(c, "DROP_BACKUP_DIR")) ? null : Path.GetFullPath(Get(c, "DROP_BACKUP_DIR")!),
            BackupInterval = Get(c, "DROP_BACKUP_EVERY") is { } every
                ? ParseDuration(every) ?? throw new InvalidOperationException("DROP_BACKUP_EVERY: the duration is not valid (for example 1d, 12h).")
                : TimeSpan.FromDays(1),
            BackupKeep = Get(c, "DROP_BACKUP_KEEP") is { } keep
                ? int.TryParse(keep, CultureInfo.InvariantCulture, out var k) && k > 0 ? k : throw new InvalidOperationException("DROP_BACKUP_KEEP: give a number larger than 0.")
                : 7,
            DevAuth = devAuth,
            Oidc = oidc,
            Local = local,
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
            throw new InvalidOperationException($"{name} \"{raw}\" is not a valid http(s) URL.");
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
            throw new InvalidOperationException($"{name}: the size \"{v}\" is not valid (for example 500MB).");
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

    /// <summary>A duration such as <c>30m</c>, <c>12h</c>, <c>7d</c>, <c>2w</c>; <c>null</c> if it is not valid.</summary>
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
