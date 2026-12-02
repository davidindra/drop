using Drop.Auth;
using Drop.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

/// <summary>The audit log for admins: sign-ins, uploads, changes, share links and tokens.</summary>
public sealed class AdminAuditModel(Store store) : PageModel
{
    public const int PageSize = 100;

    public IReadOnlyList<Store.AuditEntry> Entries { get; private set; } = [];
    public IReadOnlyList<UserRow> Users { get; private set; } = [];
    public string? UserId { get; private set; }
    public string? Group { get; private set; }

    /// <summary>The URL of the next (older) page, or null if this is the last page.</summary>
    public string? OlderUrl { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? user, string? group, long? before)
    {
        if (CurrentUser.From(User) is not { IsAdmin: true })
        {
            return NotFound();
        }

        UserId = string.IsNullOrEmpty(user) ? null : user;
        Group = AuditLabels.Groups.Any(g => g.Group == group) ? group : null;
        Users = await store.ListUsersAsync();
        Entries = await store.ListAuditAsync(UserId, Group, before, PageSize);
        if (Entries.Count == PageSize)
        {
            OlderUrl = Url(UserId, Group) + (UserId is null && Group is null ? "?" : "&") + "before=" + Entries[^1].Id;
        }

        return Page();
    }

    public static string Url(string? user, string? group)
    {
        var q = new List<string>();
        if (user is not null)
        {
            q.Add("user=" + Uri.EscapeDataString(user));
        }

        if (group is not null)
        {
            q.Add("group=" + group);
        }

        return "/admin/audit" + (q.Count > 0 ? "?" + string.Join('&', q) : "");
    }
}
