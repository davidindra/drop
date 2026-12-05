using Drop.Api;
using Drop.Auth;
using Drop.Content;
using Drop.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

public sealed class ArtifactModel(Store store, ContentUrls urls, ContentFrame frames, ShareLinks shares, SiteData data) : PageModel
{
    /// <summary>The share links (only for a person who can manage the artifact).</summary>
    public IReadOnlyList<ShareLinkRow> Links { get; private set; } = [];

    public ArtifactRow A { get; private set; } = null!;
    public IReadOnlyList<FileRow> Files { get; private set; } = [];
    public IReadOnlyList<VersionRow> Versions { get; private set; } = [];
    public bool CanManage { get; private set; }

    /// <summary>Only the owner can see and change the tags (also not an admin).</summary>
    public bool IsOwner { get; private set; }
    public string ContentUrl { get; private set; } = "";
    public string ViewerUrl { get; private set; } = "";
    public FrameInfo? Frame { get; private set; }
    public IReadOnlyList<(string Day, long Views)> ViewDays { get; private set; } = [];
    public long ViewTotal { get; private set; }

    /// <summary>The descriptions of the own tags, for the tooltip of a tag badge.</summary>
    public IReadOnlyDictionary<string, string> TagDescriptions { get; private set; } = new Dictionary<string, string>();

    /// <summary>The tooltip of a tag badge: the description, or null if the tag has none.</summary>
    public string? TagTitle(string tag) => TagDescriptions.TryGetValue(tag, out var d) && d.Length > 0 ? d : null;
    public string? FileUrl { get; private set; }

    /// <summary>The site data (see <see cref="SiteData"/>): only for a site, or if data exists.</summary>
    public IReadOnlyList<DataItem> Data { get; private set; } = [];
    public ContentUrls Urls => urls;

    public async Task<IActionResult> OnGetAsync(string slug)
    {
        var me = CurrentUser.Require(HttpContext);
        var a = await store.GetArtifactBySlugAsync(slug);
        if (a is null || !Access.CanView(me, a))
        {
            return NotFound();
        }

        A = a;
        CanManage = Access.CanManage(me, a);
        IsOwner = me.Id == a.OwnerId;
        ContentUrl = urls.Root(a.Slug);
        ViewerUrl = urls.Viewer(a.Slug);
        FileUrl = a.FileCount == 1 && a.EntryPath is not null ? urls.File(a.Slug, a.EntryPath) : null;
        Files = a.CurrentVersionId is null ? [] : await store.ListFilesAsync(a.CurrentVersionId);
        Versions = await store.ListVersionsAsync(a.Id);
        (ViewDays, ViewTotal) = await store.ViewsAsync(a.Id);
        if (CanManage)
        {
            Links = await store.ListShareLinksAsync(a.Id);
        }

        if (IsOwner && a.Tags.Count > 0)
        {
            TagDescriptions = (await store.ListTagsAsync(me.Id)).ToDictionary(t => t.Name, t => t.Description, StringComparer.OrdinalIgnoreCase);
        }
        Data = (await data.ListAsync(a.Id)).Items;
        Frame = a.Kind == Kind.Site && a.IsLive(Clock.Now()) && a.CurrentVersionId is not null ? await frames.BuildAsync(a, me, null) : null;
        return Page();
    }

    public async Task<IActionResult> OnPostSettingsAsync(string slug, string? title, string? visibility, string? expires, string? returnTo)
    {
        var me = CurrentUser.Require(HttpContext);
        var a = await DropApi.LoadManageableAsync(store, slug, me);
        await DropApi.ApplyPatchAsync(store, me, a,
            new PatchArtifactRequest(title, visibility, null, null, string.IsNullOrEmpty(expires) ? null : expires));
        // from the viewer /v/ back to the viewer (only the local path of this artifact)
        return Redirect(returnTo == $"/v/{slug}" ? returnTo : $"/a/{slug}");
    }

    public async Task<IActionResult> OnPostShareAsync(string slug, string? label, string? expires, string? password)
    {
        var me = CurrentUser.Require(HttpContext);
        var a = await DropApi.LoadManageableAsync(store, slug, me);
        var link = await shares.CreateAsync(me, a, label, expires, password);
        return Redirect($"/a/{slug}?shared={link.Id}#links");
    }

    public async Task<IActionResult> OnPostUnshareAsync(string slug, string id)
    {
        var me = CurrentUser.Require(HttpContext);
        var a = await DropApi.LoadManageableAsync(store, slug, me);
        if (await store.DeleteShareLinkAsync(a.Id, id))
        {
            await store.AuditAsync(me.Id, "share.revoke", a.Slug, id);
        }

        return Redirect($"/a/{slug}#links");
    }

    public async Task<IActionResult> OnPostRestoreAsync(string slug, int number, [FromServices] ArtifactService service)
    {
        var me = CurrentUser.Require(HttpContext);
        var a = await DropApi.LoadManageableAsync(store, slug, me);
        await service.RestoreVersionAsync(me, a, number);
        return Redirect($"/a/{slug}?restored={number}");
    }

    public async Task<IActionResult> OnPostTagsAsync(string slug, string? tags, string? returnTo)
    {
        var me = CurrentUser.Require(HttpContext);
        var a = await DropApi.LoadManageableAsync(store, slug, me);
        await DropApi.ApplyPatchAsync(store, me, a, new PatchArtifactRequest(null, null, null, null, null, Tags: [tags ?? ""]));
        return Redirect(returnTo == $"/v/{slug}" ? returnTo : $"/a/{slug}");
    }

    /// <summary>All site data as a JSON file (key → value).</summary>
    public async Task<IActionResult> OnGetDataAsync(string slug)
    {
        var a = await DropApi.LoadViewableAsync(store, slug, CurrentUser.Require(HttpContext));
        var json = SiteData.ToJsonObject((await data.ListAsync(a.Id)).Items);
        return File(System.Text.Encoding.UTF8.GetBytes(json), "application/json", $"{a.Slug}-data.json");
    }

    public async Task<IActionResult> OnPostClearDataAsync(string slug)
    {
        var me = CurrentUser.Require(HttpContext);
        await data.ClearAsync(await DropApi.LoadManageableAsync(store, slug, me), me);
        return Redirect($"/a/{slug}#data");
    }

    public async Task<IActionResult> OnPostDeleteAsync(string slug)
    {
        var me = CurrentUser.Require(HttpContext);
        var a = await DropApi.LoadManageableAsync(store, slug, me);
        await store.SoftDeleteArtifactAsync(a.Id);
        await store.AuditAsync(me.Id, "artifact.delete", a.Slug);
        return Redirect("/");
    }
}
