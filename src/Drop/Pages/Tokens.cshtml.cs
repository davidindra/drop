using Drop.Api;
using Drop.Auth;
using Drop.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

public sealed class TokensModel(Store store, TokenService tokens) : PageModel
{
    public IReadOnlyList<TokenRow> Tokens { get; private set; } = [];
    public string? NewToken { get; private set; }
    public string? NewTokenName { get; private set; }

    public async Task OnGetAsync() => Tokens = await store.ListTokensAsync(Me().Id);

    public async Task<IActionResult> OnPostCreateAsync(string? name, string? expires)
    {
        var me = Me();
        var (row, plain) = await tokens.CreateAsync(me.Id, DropApi.TokenName(name), DropApi.TokenExpiry(expires));
        NewToken = plain;
        NewTokenName = row.Name;
        Tokens = await store.ListTokensAsync(me.Id);
        return Page();
    }

    public async Task<IActionResult> OnPostRevokeAsync(string id)
    {
        var me = Me();
        if (await store.RevokeTokenAsync(me.Id, id))
        {
            await store.AuditAsync(me.Id, "token.revoke", id);
        }

        return Redirect("/access/tokens");
    }

    private CurrentUser Me()
    {
        var me = CurrentUser.Require(HttpContext);
        return me.ViaCookie ? me : throw new Storage.DropException(403, "Tokens can be managed only in the web user interface, not with an API token.");
    }
}
