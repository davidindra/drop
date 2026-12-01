using System.Security.Cryptography;
using System.Text;
using Drop.Auth;
using Drop.Config;
using Drop.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Drop.Pages;

/// <summary>
/// The sign-in page. OIDC: a redirect to the identity provider. One local user: a form with a user
/// name and a password. Development: a user selection without verification.
/// </summary>
[EnableRateLimiting(DropApp.LoginRateLimit)]
public sealed class LoginModel(DropOptions options, Store store) : PageModel
{
    public IReadOnlyList<UserRow> Users { get; private set; } = [];
    public string ReturnUrl { get; private set; } = "/";
    public bool LocalMode => options.Local is not null;
    public bool Failed { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? returnUrl)
    {
        ReturnUrl = Safe(returnUrl);
        if (options.Oidc is not null)
        {
            return Challenge(new AuthenticationProperties { RedirectUri = ReturnUrl }, Schemes.Oidc);
        }

        if (options.DevAuth)
        {
            Users = await store.ListUsersAsync("dev");
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? userId, string? name, bool admin, string? username, string? password, string? returnUrl)
    {
        ReturnUrl = Safe(returnUrl);
        if (options.Local is { } local)
        {
            if (!Matches(username, local.UserName) || !Matches(password, local.Password))
            {
                // Make each failed attempt slow. The rate limiter also limits the attempts per address.
                await Task.Delay(TimeSpan.FromSeconds(1));
                await store.AuditAsync(null, "login.failed", "local", HttpContext.Connection.RemoteIpAddress?.ToString());
                Failed = true;
                return Page();
            }

            var localUser = await store.UpsertUserAsync("local", local.UserName, local.UserName, local.UserName, null, isAdmin: true);
            await store.AuditAsync(localUser.Id, "login", "local");
            await HttpContext.SignInAsync(Schemes.Cookie, DropClaims.Principal(localUser, Schemes.Cookie));
            return Redirect(ReturnUrl);
        }

        if (!options.DevAuth)
        {
            return NotFound();
        }

        UserRow? user;
        if (userId is not null)
        {
            var existing = await store.GetUserAsync(userId);
            if (existing is null || existing.Provider != "dev")
            {
                return BadRequest();
            }

            user = await store.UpsertUserAsync("dev", existing.Subject, existing.Username, existing.Name, existing.Email, existing.IsAdmin);
        }
        else
        {
            var display = (name ?? "").Trim();
            if (display.Length == 0)
            {
                return BadRequest();
            }

            var subject = display.ToLowerInvariant();
            user = await store.UpsertUserAsync("dev", subject, subject, display, $"{subject}@dev.invalid", admin);
        }

        await store.AuditAsync(user.Id, "login", "dev");
        await HttpContext.SignInAsync(Schemes.Cookie, DropClaims.Principal(user, Schemes.Cookie));
        return Redirect(ReturnUrl);
    }

    /// <summary>Compare in constant time (the hashes have the same length), thus the time does not tell the length or the content.</summary>
    private static bool Matches(string? given, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(given ?? "")),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

    private string Safe(string? url) => !string.IsNullOrEmpty(url) && Url.IsLocalUrl(url) ? url : "/";
}
