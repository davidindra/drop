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

    public async Task OnGetAsync(bool all = false, string? q = null)
    {
        Me = CurrentUser.From(User);
        if (Me is null)
        {
            return;
        }

        All = all && Me.IsAdmin;
        Q = q;
        Artifacts = await store.ListArtifactsAsync(All ? null : Me.Id, q);
    }
}
