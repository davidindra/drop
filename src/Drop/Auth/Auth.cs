using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Drop.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Drop.Auth;

public static class Schemes
{
    public const string Smart = "smart";
    public const string Cookie = "cookie";
    public const string Token = "token";
    public const string Oidc = "oidc";
}

public static class DropClaims
{
    public const string UserId = "uid";
    public const string Name = "name";
    public const string Admin = "admin";
    public const string Avatar = "avatar";

    public static ClaimsPrincipal Principal(UserRow user, string authenticationType)
    {
        var claims = new List<Claim>
        {
            new(UserId, user.Id),
            new(Name, user.DisplayName),
        };
        if (user.IsAdmin)
        {
            claims.Add(new Claim(Admin, "1"));
        }

        if (user.AvatarAt is { } avatar)
        {
            claims.Add(new Claim(Avatar, avatar.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType, Name, "role"));
    }
}

/// <summary>The signed-in user of the current request.</summary>
public sealed record CurrentUser(string Id, string Name, bool IsAdmin, bool ViaCookie, string? AvatarVersion = null)
{
    /// <summary>The URL of the profile picture, or null if the user has no picture.</summary>
    public string? AvatarUrl => AvatarVersion is null ? null : $"/avatar/{Id}?v={AvatarVersion}";

    /// <summary>The initial of the name, for users without a picture.</summary>
    public string Initial => string.IsNullOrEmpty(Name) ? "?" : char.ToUpperInvariant(Name[0]).ToString();

    public static CurrentUser? From(ClaimsPrincipal principal)
    {
        if (principal.Identity is not { IsAuthenticated: true } identity)
        {
            return null;
        }

        var id = principal.FindFirstValue(DropClaims.UserId);
        if (id is null)
        {
            return null;
        }

        return new CurrentUser(
            id,
            principal.FindFirstValue(DropClaims.Name) ?? id,
            principal.HasClaim(DropClaims.Admin, "1"),
            identity.AuthenticationType == Schemes.Cookie,
            principal.FindFirstValue(DropClaims.Avatar));
    }

    public static CurrentUser FromRow(UserRow u, bool viaCookie) => new(u.Id, u.DisplayName, u.IsAdmin, viaCookie,
        u.AvatarAt?.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static CurrentUser Require(HttpContext ctx) =>
        From(ctx.User) ?? throw new Storage.DropException(401, "You are not signed in.");
}

public static class Access
{
    public static bool CanView(CurrentUser? user, ArtifactRow a) => a.Visibility switch
    {
        Visibility.Public => true,
        Visibility.Users => user is not null,
        _ => user is not null && (user.Id == a.OwnerId || user.IsAdmin),
    };

    public static bool CanManage(CurrentUser user, ArtifactRow a) => user.Id == a.OwnerId || user.IsAdmin;
}

/// <summary>Personal API tokens <c>drop_…</c>. The database keeps only their SHA-256.</summary>
public sealed class TokenService(Store store)
{
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    public const string Prefix = "drop_";

    public async Task<(TokenRow Row, string Plain)> CreateAsync(string userId, string name, long? expiresAt)
    {
        var sb = new StringBuilder(Prefix);
        for (var i = 0; i < 43; i++)
        {
            sb.Append(Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]);
        }

        var plain = sb.ToString();
        var row = new TokenRow
        {
            Id = Ids.New(),
            UserId = userId,
            Name = name,
            TokenHash = Hash(plain),
            Prefix = plain[..(Prefix.Length + 6)],
            CreatedAt = Clock.Now(),
            ExpiresAt = expiresAt,
        };
        await store.InsertTokenAsync(row);
        await store.AuditAsync(userId, "token.create", row.Id, name);
        return (row, plain);
    }

    public async Task<UserRow?> ValidateAsync(string plain)
    {
        if (!plain.StartsWith(Prefix, StringComparison.Ordinal) || plain.Length > 200)
        {
            return null;
        }

        var found = await store.FindTokenAsync(Hash(plain));
        if (found is not { } f || f.Token.RevokedAt is not null || (f.Token.ExpiresAt is { } e && e <= Clock.Now()))
        {
            return null;
        }

        await store.TouchTokenAsync(f.Token.Id);
        return f.User;
    }

    /// <summary>The token from the <c>Authorization: Bearer …</c> header, or null.</summary>
    public static string? FromHeader(HttpRequest request)
    {
        var h = request.Headers.Authorization.ToString();
        return h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? h[7..].Trim() : null;
    }

    private static string Hash(string plain) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plain)));
}

public sealed class TokenAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, TokenService tokens, Localization.Text t)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string NeedAuth = "Sign in or send an API token (Authorization: Bearer drop_…).";
    public const string NoPermission = "You do not have permission.";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var plain = TokenService.FromHeader(Request);
        if (plain is null)
        {
            return AuthenticateResult.NoResult();
        }

        var user = await tokens.ValidateAsync(plain);
        return user is null
            ? AuthenticateResult.Fail("The token is not valid or it is revoked.")
            : AuthenticateResult.Success(new AuthenticationTicket(DropClaims.Principal(user, Schemes.Token), Schemes.Token));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = 401;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"drop\"";
        await Response.WriteAsJsonAsync(new { error = t[NeedAuth] });
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = 403;
        await Response.WriteAsJsonAsync(new { error = t[NoPermission] });
    }
}
