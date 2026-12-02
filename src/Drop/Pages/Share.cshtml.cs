using Drop.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Drop.Pages;

/// <summary>
/// A share link /s/&lt;token&gt;. Without a password, it opens the viewer immediately.
/// With a password, it shows a form first. The page does not show the title before the password is correct.
/// </summary>
[EnableRateLimiting(DropApp.LoginRateLimit)]
public sealed class ShareModel(ShareLinks shares) : PageModel
{
    public bool Invalid { get; private set; }
    public bool WrongPassword { get; private set; }
    public bool TooManyAttempts { get; private set; }

    public async Task<IActionResult> OnGetAsync(string token)
    {
        if (await shares.FindAsync(token) is not var (link, a))
        {
            return NotValid();
        }

        if (link.HasPassword)
        {
            return Page();
        }

        await shares.OpenAsync(HttpContext, link, a);
        return Redirect($"/v/{a.Slug}");
    }

    public async Task<IActionResult> OnPostAsync(string token, string? password)
    {
        if (await shares.FindAsync(token) is not var (link, a))
        {
            return NotValid();
        }

        if (link.HasPassword)
        {
            switch (ShareLinks.CheckPassword(link, password))
            {
                case PasswordResult.TooManyAttempts:
                    TooManyAttempts = true;
                    Response.StatusCode = 429;
                    return Page();
                case PasswordResult.Wrong:
                    WrongPassword = true;
                    return Page();
            }
        }

        await shares.OpenAsync(HttpContext, link, a);
        return Redirect($"/v/{a.Slug}");
    }

    private PageResult NotValid()
    {
        Invalid = true;
        Response.StatusCode = 404;
        return Page();
    }
}
