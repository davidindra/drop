using Drop.Auth;
using Drop.Content;
using Drop.Data;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

public sealed class IndexModel(Store store, SearchIndex search) : PageModel
{
    public CurrentUser? Me { get; private set; }
    public IReadOnlyList<ArtifactRow> Artifacts { get; private set; } = [];
    public bool All { get; private set; }
    public string? Q { get; private set; }

    /// <summary>The place in the content where the search found the words, for each artifact (empty without a search).</summary>
    public IReadOnlyDictionary<string, SearchHit> Hits { get; private set; } = new Dictionary<string, SearchHit>();

    /// <summary>The tag filter (all tags must match). Tags are private, thus the filter finds only own artifacts.</summary>
    public IReadOnlyList<string> Tags { get; private set; } = [];

    /// <summary>The descriptions of the own tags, for the tooltip of a tag badge.</summary>
    public IReadOnlyDictionary<string, string> TagDescriptions { get; private set; } = new Dictionary<string, string>();

    /// <summary>The tooltip of a tag badge: the description, or null if the tag has none.</summary>
    public string? TagTitle(string tag) => TagDescriptions.TryGetValue(tag, out var d) && d.Length > 0 ? d : null;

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
        Hits = await search.SnippetsAsync(q, Artifacts.Select(a => a.Id).ToList());
        TagDescriptions = (await store.ListTagsAsync(Me.Id)).ToDictionary(t => t.Name, t => t.Description, StringComparer.OrdinalIgnoreCase);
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
