using Drop.Auth;
using Drop.Config;
using Drop.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

public sealed class LoginModel(DropOptions options, Store store) : PageModel
{
    public IReadOnlyList<UserRow> Users { get; private set; } = [];
    public string ReturnUrl { get; private set; } = "/";

    public async Task<IActionResult> OnGetAsync(string? returnUrl)
    {
        ReturnUrl = Safe(returnUrl);
        if (options.Oidc is not null)
        {
            return Challenge(new AuthenticationProperties { RedirectUri = ReturnUrl }, Schemes.Oidc);
        }

        Users = await store.ListUsersAsync("dev");
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? userId, string? name, bool admin, string? returnUrl)
    {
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
        return Redirect(Safe(returnUrl));
    }

    private string Safe(string? url) => !string.IsNullOrEmpty(url) && Url.IsLocalUrl(url) ? url : "/";
}
