using System.ComponentModel;
using System.Text;
using Drop.Auth;
using Drop.Config;
using Drop.Content;
using Drop.Data;
using Drop.Storage;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Drop.Api;

/// <summary>One file for an MCP upload.</summary>
public sealed record McpFile(
    [property: Description("The relative path in the artifact, for example index.html or img/logo.png.")] string Path,
    [property: Description("The content: plain text, or base64 if encoding is base64.")] string Content,
    [property: Description("text (default) or base64 (for binary files such as images or PDF).")] string? Encoding = null);

/// <summary>
/// The MCP tools of drop (endpoint /mcp, Streamable HTTP, API token only). They use the same services
/// as the REST API. The descriptions tell an agent how to use drop well.
/// </summary>
[McpServerToolType]
public static class McpTools
{
    [McpServerTool(Name = "list_tags", ReadOnly = true), Description(
        "List the tags of the user with their descriptions and the number of artifacts. Call this before publish " +
        "and select the tags that fit the new artifact. The descriptions tell what each tag is for.")]
    public static async Task<object> ListTags(IHttpContextAccessor http, Store store)
    {
        var u = User(http);
        return new { tags = (await store.ListTagsAsync(u.Id)).Select(DropApi.TagDto) };
    }

    [McpServerTool(Name = "create_tag"), Description(
        "Create a tag with a description. Create a tag only if no existing tag fits and the topic will occur again. " +
        "Write a description that tells what the tag is for. A new tag name in publish also creates a tag, but without a description.")]
    public static Task<object> CreateTag(IHttpContextAccessor http, Store store,
        [Description("The tag name: 1 to 40 characters, no commas.")] string name,
        [Description("What the tag is for (one sentence).")] string description) => Run(async () =>
    {
        var u = User(http);
        var clean = TagNames.Normalize(name);
        var tag = await store.CreateTagAsync(u.Id, clean, DropApi.Description(description))
            ?? throw new DropException(409, "The tag \"{0}\" exists.", clean);
        await store.AuditAsync(u.Id, "tag.create", clean, "mcp");
        return DropApi.TagDto(tag);
    });

    [McpServerTool(Name = "publish"), Description(
        "Publish files as a new artifact and get a link to share. A folder with index.html, or one HTML file, " +
        "becomes a site; all other uploads become files to download. The default visibility is private (only the user). " +
        "Use 'users' (signed-in users) or 'public' only if the user wants to share it. Give the URL from the result to the user.")]
    public static Task<object> Publish(IHttpContextAccessor http, Store store, BlobStore blobs, DropOptions options, ArtifactService service, ContentUrls urls,
        [Description("The files of the artifact.")] McpFile[] files,
        [Description("The title. Default: the HTML <title>, the folder name or the file name.")] string? title = null,
        [Description("private (default), users or public.")] string? visibility = null,
        [Description("Tags from list_tags (a new name creates a tag).")] string[]? tags = null,
        [Description("The expiry, for example 7d or 24h. Default: no expiry.")] string? expires = null,
        [Description("The entry file, if it is not index.html.")] string? entry = null) => Run(async () =>
    {
        var u = User(http);
        using var upload = await ToUploadAsync(files, blobs, options);
        var input = ArtifactService.ParseInput(title, visibility, null, entry, expires) with
        {
            Tags = tags is null ? null : TagNames.ParseList(string.Join(',', tags)),
        };
        return DropApi.Dto(await service.CreateAsync(u, upload, input, "mcp"), urls, http.HttpContext!);
    });

    [McpServerTool(Name = "update"), Description(
        "Upload a new version of an existing artifact. The link stays the same. The new files replace all old files.")]
    public static Task<object> Update(IHttpContextAccessor http, Store store, BlobStore blobs, DropOptions options, ArtifactService service, ContentUrls urls,
        [Description("The artifact id.")] string id,
        [Description("All files of the new version.")] McpFile[] files,
        [Description("Replace the tags (optional).")] string[]? tags = null) => Run(async () =>
    {
        var u = User(http);
        var a = await DropApi.LoadManageableAsync(store, id, u);
        using var upload = await ToUploadAsync(files, blobs, options);
        var input = ArtifactService.ParseInput(null, null, null, null, null) with
        {
            Tags = tags is null ? null : TagNames.ParseList(string.Join(',', tags)),
        };
        return DropApi.Dto(await service.AddVersionAsync(u, a, upload, input, "mcp"), urls, http.HttpContext!);
    });

    [McpServerTool(Name = "list", ReadOnly = true), Description("List the artifacts of the user, the newest first.")]
    public static async Task<object> List(IHttpContextAccessor http, Store store, ContentUrls urls,
        [Description("Words to find in the titles and in the text of the content (optional). All words must occur.")] string? query = null,
        [Description("Only artifacts with all these tags (optional).")] string[]? tags = null)
    {
        var u = User(http);
        var rows = await store.ListArtifactsAsync(u.Id, query, tags is null ? null : TagNames.ParseList(string.Join(',', tags)), limit: 100);
        return new { artifacts = rows.Select(a => DropApi.Dto(a, urls, http.HttpContext!)) };
    }

    [McpServerTool(Name = "get", ReadOnly = true), Description("Get an artifact with its files and versions.")]
    public static Task<object> Get(IHttpContextAccessor http, Store store, ContentUrls urls,
        [Description("The artifact id.")] string id) => Run(async () =>
    {
        var u = User(http);
        var a = await DropApi.LoadAsync(store, id);
        if (!Access.CanView(u, a))
        {
            throw new DropException(404, "The artifact does not exist.");
        }

        var files = await store.ListFilesAsync(a.CurrentVersionId!);
        var versions = await store.ListVersionsAsync(a.Id);
        return (object)new
        {
            artifact = DropApi.Dto(a, urls, http.HttpContext!),
            files = files.Select(f => new { path = f.Path, size = f.Size, contentType = f.ContentType }),
            versions = versions.Select(v => new { number = v.Number, files = v.FileCount, size = v.TotalSize, createdAt = Clock.Iso(v.CreatedAt) }),
        };
    });

    [McpServerTool(Name = "set"), Description("Change the title, the visibility, the expiry or the tags of an artifact.")]
    public static Task<object> Set(IHttpContextAccessor http, Store store, ContentUrls urls,
        [Description("The artifact id.")] string id,
        [Description("The new title.")] string? title = null,
        [Description("private, users or public.")] string? visibility = null,
        [Description("For example 7d, or never.")] string? expires = null,
        [Description("Replace the tags.")] string[]? tags = null) => Run(async () =>
    {
        var u = User(http);
        var a = await DropApi.LoadManageableAsync(store, id, u);
        await DropApi.ApplyPatchAsync(store, u, a, new PatchArtifactRequest(title, visibility, null, null, expires, Tags: tags));
        return DropApi.Dto((await store.GetArtifactBySlugAsync(a.Slug))!, urls, http.HttpContext!);
    });

    [McpServerTool(Name = "delete", Destructive = true), Description("Delete an artifact. The link stops working.")]
    public static Task<object> Delete(IHttpContextAccessor http, Store store,
        [Description("The artifact id.")] string id) => Run(async () =>
    {
        var u = User(http);
        var a = await DropApi.LoadManageableAsync(store, id, u);
        await store.SoftDeleteArtifactAsync(a.Id);
        await store.AuditAsync(u.Id, "artifact.delete", a.Slug, "mcp");
        return (object)new { deleted = a.Slug };
    });

    [McpServerTool(Name = "share"), Description(
        "Create a share link for an artifact. The link opens the artifact also for persons without an account, " +
        "also if the artifact is private. Use it when the user wants to send the artifact to a person outside drop. " +
        "Give the URL from the result to the user. Without the parameter expires, the link has no expiry.")]
    public static Task<object> Share(IHttpContextAccessor http, Store store, ShareLinks shares, ContentUrls urls,
        [Description("The artifact id.")] string id,
        [Description("For whom or for what the link is (optional).")] string? label = null,
        [Description("The expiry, for example 24h or 7d (optional).")] string? expires = null,
        [Description("A password that the person must type (optional).")] string? password = null) => Run(async () =>
    {
        var u = User(http);
        var a = await DropApi.LoadManageableAsync(store, id, u);
        return DropApi.LinkDto(await shares.CreateAsync(u, a, label, expires, password), urls);
    });

    [McpServerTool(Name = "list_links", ReadOnly = true), Description("List the share links of an artifact.")]
    public static Task<object> ListLinks(IHttpContextAccessor http, Store store, ContentUrls urls,
        [Description("The artifact id.")] string id) => Run(async () =>
    {
        var a = await DropApi.LoadManageableAsync(store, id, User(http));
        return (object)new { links = (await store.ListShareLinksAsync(a.Id)).Select(l => DropApi.LinkDto(l, urls)) };
    });

    [McpServerTool(Name = "revoke_link", Destructive = true), Description("Revoke a share link. It stops working immediately.")]
    public static Task<object> RevokeLink(IHttpContextAccessor http, Store store,
        [Description("The artifact id.")] string id,
        [Description("The id of the share link (from list_links).")] string link) => Run(async () =>
    {
        var u = User(http);
        var a = await DropApi.LoadManageableAsync(store, id, u);
        if (!await store.DeleteShareLinkAsync(a.Id, link))
        {
            throw new DropException(404, "The share link does not exist.");
        }

        await store.AuditAsync(u.Id, "share.revoke", a.Slug, link);
        return (object)new { revoked = link };
    });

    [McpServerTool(Name = "data_get", ReadOnly = true), Description(
        "Read the site data of an artifact: a key-value store (JSON values) that the scripts of a site use " +
        "through /__drop/data.js (for example the saved settings of a generator). Without a key, get all keys and values.")]
    public static Task<object> DataGet(IHttpContextAccessor http, Store store, SiteData data,
        [Description("The artifact id.")] string id,
        [Description("The key (optional).")] string? key = null) => Run(async () =>
    {
        var a = await DropApi.LoadViewableAsync(store, id, User(http));
        if (key is not null)
        {
            var item = await data.GetAsync(a.Id, key) ?? throw new DropException(404, "The key does not exist.");
            return (object)new { key, value = System.Text.Json.JsonDocument.Parse(item.Value).RootElement, updatedAt = Clock.Iso(item.UpdatedAt), updatedBy = item.UpdatedByName };
        }

        var (rev, items) = await data.ListAsync(a.Id);
        return new
        {
            rev,
            items = items.Select(i => new { key = i.Key, value = System.Text.Json.JsonDocument.Parse(i.Value).RootElement, updatedAt = Clock.Iso(i.UpdatedAt), updatedBy = i.UpdatedByName }),
        };
    });

    [McpServerTool(Name = "data_set"), Description(
        "Save a value in the site data of an artifact. The site sees the new value immediately. " +
        "Keep the format that the site expects: read the value with data_get first.")]
    public static Task<object> DataSet(IHttpContextAccessor http, Store store, SiteData data,
        [Description("The artifact id.")] string id,
        [Description("The key: letters, digits and . _ - : @ /")] string key,
        [Description("The value as JSON text, for example {\"rows\":5} or \"text\".")] string value) => Run(async () =>
    {
        var u = User(http);
        var a = await DropApi.LoadViewableAsync(store, id, u);
        return DropApi.DataItemDto(await data.SetAsync(a, key, value, u));
    });

    [McpServerTool(Name = "data_delete", Destructive = true), Description("Delete a key from the site data of an artifact.")]
    public static Task<object> DataDelete(IHttpContextAccessor http, Store store, SiteData data,
        [Description("The artifact id.")] string id,
        [Description("The key.")] string key) => Run(async () =>
    {
        var u = User(http);
        var a = await DropApi.LoadViewableAsync(store, id, u);
        return await data.DeleteAsync(a, key, u) ? new { deleted = key } : throw new DropException(404, "The key does not exist.");
    });

    private static CurrentUser User(IHttpContextAccessor http) =>
        CurrentUser.From(http.HttpContext?.User ?? new()) ?? throw new McpException("Not signed in.");

    /// <summary>Give the message of a <see cref="DropException"/> to the agent (else the SDK hides it).</summary>
    private static async Task<object> Run(Func<Task<object>> action)
    {
        try
        {
            return await action();
        }
        catch (DropException e)
        {
            throw new McpException(e.Message);
        }
    }

    private static async Task<UploadSet> ToUploadAsync(McpFile[] files, BlobStore blobs, DropOptions options)
    {
        if (files is null || files.Length == 0)
        {
            throw new McpException("Give at least one file.");
        }

        var set = new UploadSet();
        try
        {
            var budget = new UploadBudget(options.MaxUnpackedBytes, options.MaxFiles);
            foreach (var f in files)
            {
                var path = PathRules.Sanitize(f.Path) ?? throw new DropException(400, "The path \"{0}\" is not permitted.", f.Path);
                byte[] bytes;
                try
                {
                    bytes = string.Equals(f.Encoding, "base64", StringComparison.OrdinalIgnoreCase)
                        ? Convert.FromBase64String(f.Content)
                        : Encoding.UTF8.GetBytes(f.Content ?? "");
                }
                catch (FormatException)
                {
                    throw new DropException(400, "The content of \"{0}\" is not valid base64.", f.Path);
                }

                budget.ConsumeFile();
                using var ms = new MemoryStream(bytes);
                set.Items.Add(new UploadItem(path, await blobs.WriteTempAsync(ms, budget, CancellationToken.None)));
            }

            if (set.Items.GroupBy(i => i.Path, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } dup)
            {
                throw new DropException(400, "The file \"{0}\" occurs more than one time in the upload.", dup.Key);
            }

            return set;
        }
        catch
        {
            set.Dispose();
            throw;
        }
    }
}
