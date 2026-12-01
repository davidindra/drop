using Drop.Api;
using Drop.Auth;
using Drop.Data;
using Drop.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

/// <summary>The tags of the current user: list, create, change the description or the name, delete.</summary>
public sealed class TagsModel(Store store) : PageModel
{
    public IReadOnlyList<TagRow> Tags { get; private set; } = [];

    public async Task OnGetAsync() => Tags = await store.ListTagsAsync(CurrentUser.Require(HttpContext).Id);

    public async Task<IActionResult> OnPostCreateAsync(string? name, string? description)
    {
        var me = CurrentUser.Require(HttpContext);
        var clean = TagNames.Normalize(name ?? "");
        _ = await store.CreateTagAsync(me.Id, clean, DropApi.Description(description))
            ?? throw new DropException(409, "The tag \"{0}\" exists.", clean);
        await store.AuditAsync(me.Id, "tag.create", clean);
        return Redirect("/tags");
    }

    public async Task<IActionResult> OnPostUpdateAsync(string id, string? name, string? description)
    {
        var me = CurrentUser.Require(HttpContext);
        var tag = (await store.ListTagsAsync(me.Id)).FirstOrDefault(t => t.Id == id) ?? throw new DropException(404, "The tag does not exist.");
        var newName = TagNames.Normalize(name ?? tag.Name);
        if (!newName.Equals(tag.Name, StringComparison.OrdinalIgnoreCase) && await store.GetTagAsync(me.Id, newName) is not null)
        {
            throw new DropException(409, "The tag \"{0}\" exists.", newName);
        }

        await store.UpdateTagAsync(tag.Id, newName, DropApi.Description(description));
        await store.AuditAsync(me.Id, "tag.update", tag.Name, newName);
        return Redirect("/tags");
    }

    public async Task<IActionResult> OnPostDeleteAsync(string id)
    {
        var me = CurrentUser.Require(HttpContext);
        var tag = (await store.ListTagsAsync(me.Id)).FirstOrDefault(t => t.Id == id) ?? throw new DropException(404, "The tag does not exist.");
        await store.DeleteTagAsync(tag.Id);
        await store.AuditAsync(me.Id, "tag.delete", tag.Name);
        return Redirect("/tags");
    }
}
