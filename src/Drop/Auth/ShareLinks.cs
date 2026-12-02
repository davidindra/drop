using System.Collections.Concurrent;
using System.Security.Cryptography;
using Drop.Data;
using Drop.Storage;
using Microsoft.AspNetCore.DataProtection;

namespace Drop.Auth;

/// <summary>
/// Share links: <c>/s/&lt;token&gt;</c> opens one artifact for a person without an account, also if the
/// artifact is private. The link can have a password and an expiry. After the link (and the password),
/// the browser gets a cookie for the viewer path <c>/v/&lt;slug&gt;</c> of this artifact only.
/// Each request examines the link again, thus a revoke or an expiry stops the access immediately.
/// </summary>
public sealed class ShareLinks(Store store, IDataProtectionProvider dp)
{
    /// <summary>The prefix of the grant subject for the content domain (else the subject is a user ID).</summary>
    public const string SubjectPrefix = "share:";

    public const string CookieName = "drop-share";
    private static readonly TimeSpan MaxCookieLifetime = TimeSpan.FromDays(7);

    private const int Iterations = 210_000;
    private const int MaxFailures = 10;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Since)> Failures = new();

    private readonly ITimeLimitedDataProtector _cookie = dp.CreateProtector("drop.share.cookie").ToTimeLimitedDataProtector();

    public async Task<ShareLinkRow> CreateAsync(CurrentUser user, ArtifactRow a, string? label, string? expires, string? password)
    {
        label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        if (label is { Length: > 100 })
        {
            label = label[..100];
        }

        if (password is { Length: > 200 })
        {
            throw new DropException(400, "The password is too long (200 characters maximum).");
        }

        var row = new ShareLinkRow
        {
            Id = Ids.New(),
            ArtifactId = a.Id,
            Token = NewToken(),
            Label = label,
            PasswordHash = string.IsNullOrEmpty(password) ? null : HashPassword(password),
            ExpiresAt = Api.DropApi.TokenExpiry(expires),
            CreatedBy = user.Id,
            CreatedAt = Clock.Now(),
        };
        await store.InsertShareLinkAsync(row);
        await store.AuditAsync(user.Id, "share.create", a.Slug, row.Id);
        return row;
    }

    /// <summary>The link for the token, if it is valid now and its artifact is live.</summary>
    public async Task<(ShareLinkRow Link, ArtifactRow Artifact)?> FindAsync(string token)
    {
        if (token.Length is < 10 or > 64 || await store.GetShareLinkByTokenAsync(token) is not { } link)
        {
            return null;
        }

        var now = Clock.Now();
        var a = await store.GetArtifactByIdAsync(link.ArtifactId);
        return link.IsExpired(now) || a is null || !a.IsLive(now) || a.CurrentVersionId is null ? null : (link, a);
    }

    /// <summary>A valid share link for this artifact from the grant subject, or null.</summary>
    public async Task<ShareLinkRow?> FromSubjectAsync(string? subject, ArtifactRow a)
    {
        if (subject is null || !subject.StartsWith(SubjectPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var link = await store.GetShareLinkAsync(subject[SubjectPrefix.Length..]);
        return link is not null && link.ArtifactId == a.Id && !link.IsExpired(Clock.Now()) ? link : null;
    }

    /// <summary>A valid share link for this artifact from the viewer cookie, or null.</summary>
    public async Task<ShareLinkRow?> FromCookieAsync(HttpContext ctx, ArtifactRow a)
    {
        var value = ctx.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        string payload;
        try
        {
            payload = _cookie.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }

        var parts = payload.Split('|', 2);
        return parts.Length == 2 && parts[1] == a.Slug ? await FromSubjectAsync(SubjectPrefix + parts[0], a) : null;
    }

    /// <summary>Give the browser the access to the viewer of the artifact and count the use of the link.</summary>
    public async Task OpenAsync(HttpContext ctx, ShareLinkRow link, ArtifactRow a)
    {
        var lifetime = MaxCookieLifetime;
        if (link.ExpiresAt is { } e)
        {
            var left = Clock.ToDate(e) - DateTimeOffset.UtcNow;
            lifetime = left < lifetime ? left : lifetime;
        }

        // The path limits the cookie to the viewer of this artifact (/v/<slug> and its files).
        ctx.Response.Cookies.Append(CookieName, _cookie.Protect($"{link.Id}|{a.Slug}", lifetime), new CookieOptions
        {
            HttpOnly = true,
            Secure = ctx.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = $"/v/{a.Slug}",
            MaxAge = lifetime,
            IsEssential = true,
        });
        await store.TouchShareLinkAsync(link.Id);
        await store.AuditAsync(null, "share.open", a.Slug, link.Label is null ? link.Id : $"{link.Id} ({link.Label})");
    }

    /// <summary>
    /// Examine the password. After <see cref="MaxFailures"/> wrong passwords in <see cref="FailureWindow"/>,
    /// the link refuses all passwords until the window ends. This stops a fast guess of the password.
    /// </summary>
    public static PasswordResult CheckPassword(ShareLinkRow link, string? password)
    {
        var now = DateTimeOffset.UtcNow;
        if (Failures.TryGetValue(link.Id, out var f) && now - f.Since < FailureWindow && f.Count >= MaxFailures)
        {
            return PasswordResult.TooManyAttempts;
        }

        if (!string.IsNullOrEmpty(password) && VerifyPassword(password, link.PasswordHash!))
        {
            Failures.TryRemove(link.Id, out _);
            return PasswordResult.Correct;
        }

        Failures.AddOrUpdate(link.Id, _ => (1, now), (_, old) => now - old.Since < FailureWindow ? (old.Count + 1, old.Since) : (1, now));
        return PasswordResult.Wrong;
    }

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations))
        {
            return false;
        }

        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(parts[2]), iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>A random token with 143 bits (24 characters from 62).</summary>
    private static string NewToken()
    {
        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        return string.Create(24, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
            }
        });
    }
}

public enum PasswordResult
{
    Correct,
    Wrong,
    TooManyAttempts,
}
