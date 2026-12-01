using Drop.Auth;
using Drop.Data;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

public sealed class IndexModel(Store store) : PageModel
{
    public CurrentUser? Me { get; private set; }
    public IReadOnlyList<ArtifactRow> Artifacts { get; private set; } = [];
    public bool All { get; private set; }
    public string? Q { get; private set; }

    /// <summary>The tag filter (all tags must match). Tags are private, thus the filter finds only own artifacts.</summary>
    public IReadOnlyList<string> Tags { get; private set; } = [];

    public async Task OnGetAsync(bool all = false, string? q = null, string[]? tag = null)
    {
        Me = CurrentUser.From(User);
        if (Me is null)
        {
            return;
        }

        Tags = TagNames.ParseList(string.Join(',', tag ?? []));
        All = all && Me.IsAdmin && Tags.Count == 0;
        Q = q;
        Artifacts = await store.ListArtifactsAsync(All ? null : Me.Id, q, Tags);
    }

    /// <summary>The URL of the list with the current filter, changed by one tag.</summary>
    public string FilterUrl(string? add = null, string? remove = null)
    {
        var tags = Tags.Where(t => !t.Equals(remove, StringComparison.OrdinalIgnoreCase)).ToList();
        if (add is not null && !tags.Contains(add, StringComparer.OrdinalIgnoreCase))
        {
            tags.Add(add);
        }

        var parts = tags.Select(t => "tag=" + Uri.EscapeDataString(t)).ToList();
        if (!string.IsNullOrEmpty(Q))
        {
            parts.Add("q=" + Uri.EscapeDataString(Q));
        }

        return "/" + (parts.Count > 0 ? "?" + string.Join('&', parts) : "");
    }
}
