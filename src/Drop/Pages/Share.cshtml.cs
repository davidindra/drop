using Drop.Auth;
using Drop.Content;
using Drop.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Drop.Pages;

/// <summary>
/// A share link /s/&lt;token&gt;. Without a password, it opens the viewer immediately.
/// With a password, it shows a form first. The page does not show the title before the password is correct.
/// </summary>
[EnableRateLimiting(DropApp.LoginRateLimit)]
public sealed class ShareModel(ShareLinks shares, Store store, ContentUrls urls, Localization.Text t) : PageModel
{
    /// <summary>A link preview robot of a chat application: it gets the preview data only.</summary>
    public bool ForBot { get; private set; }

    /// <summary>The title of the artifact for the robot page (null for a link with a password).</summary>
    public string? PreviewTitle { get; private set; }

    public bool Invalid { get; private set; }
    public bool WrongPassword { get; private set; }
    public bool TooManyAttempts { get; private set; }

    public async Task<IActionResult> OnGetAsync(string token)
    {
        if (await shares.FindAsync(token) is not var (link, a))
        {
            return NotValid();
        }

        if (OpenGraph.IsPreviewBot(Request))
        {
            // Do not open the link: the robot must not use it, and it cannot keep the cookie.
            ForBot = true;
            OpenGraph og;
            if (link.HasPassword)
            {
                og = new OpenGraph(t["Protected link"], t["The person who shared this link set a password."], urls.Share(token));
            }
            else
            {
                PreviewTitle = a.Title;
                var image = await OpenGraph.FirstImageAsync(store, a);
                og = new OpenGraph(a.Title, OpenGraph.Describe(a, t), urls.Share(token), image is null ? null : urls.Share(token) + "/image");
            }

            ViewData["OpenGraph"] = og;
            return Page();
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
