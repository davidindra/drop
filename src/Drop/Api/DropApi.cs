using Drop.Auth;
using Drop.Content;
using Drop.Data;
using Drop.Storage;
using Microsoft.AspNetCore.Antiforgery;

namespace Drop.Api;

public sealed record PatchArtifactRequest(string? Title, string? Visibility, string? Entry, string? Kind, string? Expires, string[]? Tags = null);

public sealed record TagRequest(string? Name, string? Description);

public sealed record CreateTokenRequest(string? Name, string? Expires);
public sealed record CreateShareLinkRequest(string? Label, string? Expires, string? Password);

public static class DropApi
{
    public const string CsrfHeader = "X-Drop-CSRF";

    public static void MapDropApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").RequireAuthorization().AddEndpointFilter(CsrfFilter);

        api.MapGet("/me", (HttpContext ctx) =>
        {
            var u = CurrentUser.Require(ctx);
            return Results.Json(new { id = u.Id, name = u.Name, admin = u.IsAdmin });
        });

        api.MapGet("/artifacts", async (HttpContext ctx, Store store, ContentUrls urls, string? q, bool? all, string[]? tag) =>
        {
            var u = CurrentUser.Require(ctx);
            var tags = TagNames.ParseList(string.Join(',', tag ?? []));
            // A tag filter finds only own artifacts: the tags of other users are not visible.
            var rows = await store.ListArtifactsAsync(all == true && u.IsAdmin && tags.Count == 0 ? null : u.Id, q, tags);
            return Results.Json(new { artifacts = rows.Select(a => Dto(a, urls, ctx)) });
        });

        api.MapPost("/artifacts", async (HttpContext ctx, UploadReader reader, ArtifactService svc, ContentUrls urls) =>
        {
            var u = CurrentUser.Require(ctx);
            using var upload = await reader.ReadAsync(ctx.Request, null, ctx.RequestAborted);
            var a = await svc.CreateAsync(u, upload, ArtifactService.InputFrom(upload), u.ViaCookie ? "web" : "api");
            return Results.Json(Dto(a, urls, ctx), statusCode: 201);
        });

        api.MapGet("/artifacts/{slug}", async (HttpContext ctx, string slug, Store store, ContentUrls urls) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadAsync(store, slug);
            if (!Access.CanView(u, a))
            {
                throw new DropException(404, "The artifact does not exist.");
            }

            var files = await store.ListFilesAsync(a.CurrentVersionId!);
            var versions = await store.ListVersionsAsync(a.Id);
            // Only a person who can manage the artifact sees the view statistics.
            object? views = null;
            if (Access.CanManage(u, a))
            {
                var (days, total) = await store.ViewsAsync(a.Id);
                views = new { total, last7Days = days.TakeLast(7).Sum(d => d.Views), last30Days = days.Sum(d => d.Views) };
            }

            return Results.Json(new
            {
                artifact = Dto(a, urls, ctx),
                views,
                files = files.Select(f => new { path = f.Path, size = f.Size, contentType = f.ContentType, url = urls.File(a.Slug, f.Path) }),
                versions = versions.Select(v => new { number = v.Number, files = v.FileCount, size = v.TotalSize, entry = v.EntryPath, createdAt = Clock.Iso(v.CreatedAt), via = v.CreatedVia }),
            });
        });

        api.MapPut("/artifacts/{slug}", async (HttpContext ctx, string slug, Store store, UploadReader reader, ArtifactService svc, ContentUrls urls) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadManageableAsync(store, slug, u);
            using var upload = await reader.ReadAsync(ctx.Request, null, ctx.RequestAborted);
            var updated = await svc.AddVersionAsync(u, a, upload, ArtifactService.InputFrom(upload), u.ViaCookie ? "web" : "api");
            return Results.Json(Dto(updated, urls, ctx));
        });

        api.MapPost("/artifacts/{slug}/versions/{number:int}/restore", async (HttpContext ctx, string slug, int number, Store store, ArtifactService svc, ContentUrls urls) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadManageableAsync(store, slug, u);
            return Results.Json(Dto(await svc.RestoreVersionAsync(u, a, number), urls, ctx));
        });

        api.MapGet("/artifacts/{slug}/links", async (HttpContext ctx, string slug, Store store, ContentUrls urls) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadManageableAsync(store, slug, u);
            return Results.Json(new { links = (await store.ListShareLinksAsync(a.Id)).Select(l => LinkDto(l, urls)) });
        });

        api.MapPost("/artifacts/{slug}/links", async (HttpContext ctx, string slug, CreateShareLinkRequest body, Store store, ShareLinks shares, ContentUrls urls) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadManageableAsync(store, slug, u);
            return Results.Json(LinkDto(await shares.CreateAsync(u, a, body.Label, body.Expires, body.Password), urls), statusCode: 201);
        });

        api.MapDelete("/artifacts/{slug}/links/{id}", async (HttpContext ctx, string slug, string id, Store store) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadManageableAsync(store, slug, u);
            if (!await store.DeleteShareLinkAsync(a.Id, id))
            {
                throw new DropException(404, "The share link does not exist.");
            }

            await store.AuditAsync(u.Id, "share.revoke", a.Slug, id);
            return Results.NoContent();
        });

        api.MapPatch("/artifacts/{slug}", async (HttpContext ctx, string slug, PatchArtifactRequest body, Store store, ContentUrls urls) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadManageableAsync(store, slug, u);
            await ApplyPatchAsync(store, u, a, body);
            return Results.Json(Dto((await store.GetArtifactBySlugAsync(slug))!, urls, ctx));
        });

        api.MapDelete("/artifacts/{slug}", async (HttpContext ctx, string slug, Store store) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadManageableAsync(store, slug, u);
            await store.SoftDeleteArtifactAsync(a.Id);
            await store.AuditAsync(u.Id, "artifact.delete", a.Slug);
            return Results.NoContent();
        });

        // Quick upload of one file (like filebin): curl -T file …/api/v1/put/file
        api.MapMethods("/put/{filename}", ["PUT", "POST"], async (HttpContext ctx, string filename, UploadReader reader, ArtifactService svc, ContentUrls urls) =>
        {
            var u = CurrentUser.Require(ctx);
            using var upload = await reader.ReadAsync(ctx.Request, filename, ctx.RequestAborted);
            var a = await svc.CreateAsync(u, upload, ArtifactService.InputFrom(upload), u.ViaCookie ? "web" : "api");
            return Results.Json(Dto(a, urls, ctx), statusCode: 201);
        });

        // Site data (see SiteData): the same rules as on the content domain of the site.
        api.MapGet("/artifacts/{slug}/data", async (HttpContext ctx, string slug, Store store, SiteData data) =>
        {
            var a = await LoadViewableAsync(store, slug, CurrentUser.Require(ctx));
            var (rev, items) = await data.ListAsync(a.Id);
            ctx.Response.ContentType = "application/json; charset=utf-8";
            var meta = System.Text.Json.JsonSerializer.Serialize(items.Select(DataItemDto), JsonOptions);
            await ctx.Response.WriteAsync($$"""{"rev":{{rev}},"data":{{SiteData.ToJsonObject(items)}},"items":{{meta}}}""");
        });

        api.MapGet("/artifacts/{slug}/data/{**key}", async (HttpContext ctx, string slug, string key, Store store, SiteData data) =>
        {
            var a = await LoadViewableAsync(store, slug, CurrentUser.Require(ctx));
            var item = await data.GetAsync(a.Id, key) ?? throw new DropException(404, "The key does not exist.");
            ctx.Response.Headers.ETag = item.ETag;
            return Results.Text(item.Value, "application/json; charset=utf-8");
        });

        api.MapPut("/artifacts/{slug}/data/{**key}", async (HttpContext ctx, string slug, string key, Store store, SiteData data) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadViewableAsync(store, slug, u);
            var value = await SiteData.ReadBodyAsync(ctx.Request, ctx.RequestAborted);
            var saved = await data.SetAsync(a, key, value, u, ctx.Request.Headers.IfMatch, ctx.Request.Headers.IfNoneMatch);
            ctx.Response.Headers.ETag = saved.ETag;
            return Results.Json(DataItemDto(saved));
        });

        api.MapDelete("/artifacts/{slug}/data/{**key}", async (HttpContext ctx, string slug, string key, Store store, SiteData data) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadViewableAsync(store, slug, u);
            return await data.DeleteAsync(a, key, u, ctx.Request.Headers.IfMatch)
                ? Results.NoContent()
                : throw new DropException(404, "The key does not exist.");
        });

        api.MapDelete("/artifacts/{slug}/data", async (HttpContext ctx, string slug, Store store, SiteData data) =>
        {
            var u = CurrentUser.Require(ctx);
            var a = await LoadManageableAsync(store, slug, u);
            return Results.Json(new { deleted = await data.ClearAsync(a, u) });
        });

        api.MapGet("/tags", async (HttpContext ctx, Store store) =>
        {
            var u = CurrentUser.Require(ctx);
            return Results.Json(new { tags = (await store.ListTagsAsync(u.Id)).Select(TagDto) });
        });

        api.MapPost("/tags", async (HttpContext ctx, TagRequest body, Store store) =>
        {
            var u = CurrentUser.Require(ctx);
            var name = TagNames.Normalize(body.Name ?? "");
            var tag = await store.CreateTagAsync(u.Id, name, Description(body.Description))
                ?? throw new DropException(409, "The tag \"{0}\" exists.", name);
            await store.AuditAsync(u.Id, "tag.create", name);
            return Results.Json(TagDto(tag), statusCode: 201);
        });

        api.MapPatch("/tags/{name}", async (HttpContext ctx, string name, TagRequest body, Store store) =>
        {
            var u = CurrentUser.Require(ctx);
            var tag = await store.GetTagAsync(u.Id, name) ?? throw new DropException(404, "The tag does not exist.");
            var newName = body.Name is null ? null : TagNames.Normalize(body.Name);
            if (newName is not null && !newName.Equals(tag.Name, StringComparison.OrdinalIgnoreCase) && await store.GetTagAsync(u.Id, newName) is not null)
            {
                throw new DropException(409, "The tag \"{0}\" exists.", newName);
            }

            await store.UpdateTagAsync(tag.Id, newName, body.Description is null ? null : Description(body.Description));
            await store.AuditAsync(u.Id, "tag.update", tag.Name, newName);
            return Results.Json(TagDto((await store.GetTagAsync(u.Id, newName ?? tag.Name))!));
        });

        api.MapDelete("/tags/{name}", async (HttpContext ctx, string name, Store store) =>
        {
            var u = CurrentUser.Require(ctx);
            var tag = await store.GetTagAsync(u.Id, name) ?? throw new DropException(404, "The tag does not exist.");
            await store.DeleteTagAsync(tag.Id);
            await store.AuditAsync(u.Id, "tag.delete", tag.Name);
            return Results.NoContent();
        });

        api.MapGet("/tokens", async (HttpContext ctx, Store store) =>
        {
            var u = RequireCookieUser(ctx);
            var rows = await store.ListTokensAsync(u.Id);
            return Results.Json(new
            {
                tokens = rows.Select(t => new
                {
                    id = t.Id, name = t.Name, prefix = t.Prefix, createdAt = Clock.Iso(t.CreatedAt),
                    lastUsedAt = Clock.Iso(t.LastUsedAt), expiresAt = Clock.Iso(t.ExpiresAt), revoked = t.RevokedAt is not null,
                }),
            });
        });

        api.MapPost("/tokens", async (HttpContext ctx, CreateTokenRequest body, TokenService tokens) =>
        {
            var u = RequireCookieUser(ctx);
            var (row, plain) = await tokens.CreateAsync(u.Id, TokenName(body.Name), TokenExpiry(body.Expires));
            return Results.Json(new { id = row.Id, name = row.Name, token = plain, expiresAt = Clock.Iso(row.ExpiresAt) }, statusCode: 201);
        });

        api.MapDelete("/tokens/{id}", async (HttpContext ctx, string id, Store store) =>
        {
            var u = RequireCookieUser(ctx);
            if (!await store.RevokeTokenAsync(u.Id, id))
            {
                throw new DropException(404, "The token does not exist.");
            }

            await store.AuditAsync(u.Id, "token.revoke", id);
            return Results.NoContent();
        });
    }

    public static async Task ApplyPatchAsync(Store store, CurrentUser u, ArtifactRow a, PatchArtifactRequest body)
    {
        var input = ArtifactService.ParseInput(body.Title?.Trim(), body.Visibility, body.Kind, body.Entry, body.Expires);
        if (body.Title is not null && string.IsNullOrWhiteSpace(body.Title))
        {
            throw new DropException(400, "The title must not be empty.");
        }

        long? expiresAt = input.ExpiresIn is { } e ? Clock.Now() + (long)e.TotalMilliseconds : null;
        await store.UpdateArtifactAsync(a.Id, input.Title, input.Visibility, expiresAt, input.NeverExpire);
        if (input.Entry is not null)
        {
            if (await store.GetFileAsync(a.CurrentVersionId!, input.Entry) is null)
            {
                throw new DropException(400, "The file \"{0}\" is not in the current version.", input.Entry);
            }

            await store.UpdateEntryAsync(a.CurrentVersionId!, input.Entry);
        }

        if (input.Kind is not null)
        {
            await store.SetKindAsync(a.Id, input.Kind);
        }

        if (body.Tags is { } tags)
        {
            // Tags are private to the owner: also an admin cannot see or change them.
            if (u.Id != a.OwnerId)
            {
                throw new DropException(403, "Only the owner can change the tags.");
            }

            await store.SetArtifactTagsAsync(a.Id, a.OwnerId, TagNames.ParseList(string.Join(',', tags)));
        }

        await store.AuditAsync(u.Id, "artifact.update", a.Slug,
            string.Join(", ", new[] { input.Title is null ? null : "title", input.Visibility, input.Entry, input.Kind, body.Expires }.Where(x => x is not null)));
    }

    public static object TagDto(TagRow t) => new { name = t.Name, description = t.Description, artifacts = t.Count, createdAt = Clock.Iso(t.CreatedAt) };

    public static string Description(string? d) => (d ?? "").Trim() is var s && s.Length > 500 ? s[..500] : (d ?? "").Trim();

    public static string TokenName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "token" : name.Trim()[..Math.Min(name.Trim().Length, 100)];

    public static object LinkDto(ShareLinkRow l, ContentUrls urls) => new
    {
        id = l.Id, url = urls.Share(l.Token), label = l.Label, password = l.HasPassword,
        expiresAt = Clock.Iso(l.ExpiresAt), expired = l.IsExpired(Clock.Now()),
        createdAt = Clock.Iso(l.CreatedAt), uses = l.Uses, lastUsedAt = Clock.Iso(l.LastUsedAt),
    };

    public static long? TokenExpiry(string? expires)
    {
        if (string.IsNullOrWhiteSpace(expires) || expires.Equals("never", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var d = Config.DropOptions.ParseDuration(expires) ?? throw new DropException(400, "For expires, use a value such as 30d, 1w or never.");
        return Clock.Now() + (long)d.TotalMilliseconds;
    }

    private static CurrentUser RequireCookieUser(HttpContext ctx)
    {
        var u = CurrentUser.Require(ctx);
        return u.ViaCookie ? u : throw new DropException(403, "Tokens can be managed only in the web user interface, not with an API token.");
    }

    public static async Task<ArtifactRow> LoadAsync(Store store, string slug)
    {
        var a = await store.GetArtifactBySlugAsync(slug);
        return a is null || !a.IsLive(Clock.Now()) ? throw new DropException(404, "The artifact does not exist.") : a;
    }

    public static async Task<ArtifactRow> LoadViewableAsync(Store store, string slug, CurrentUser u)
    {
        var a = await LoadAsync(store, slug);
        return Access.CanView(u, a) ? a : throw new DropException(404, "The artifact does not exist.");
    }

    public static object DataItemDto(DataItem i) => new
    {
        key = i.Key, size = System.Text.Encoding.UTF8.GetByteCount(i.Value), rev = i.Rev,
        updatedAt = Clock.Iso(i.UpdatedAt), updatedBy = i.UpdatedByName,
    };

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static async Task<ArtifactRow> LoadManageableAsync(Store store, string slug, CurrentUser u)
    {
        var a = await store.GetArtifactBySlugAsync(slug);
        if (a is null || !Access.CanView(u, a))
        {
            throw new DropException(404, "The artifact does not exist.");
        }

        return Access.CanManage(u, a) ? a : throw new DropException(403, "Only the author can change the artifact.");
    }

    public static object Dto(ArtifactRow a, ContentUrls urls, HttpContext ctx)
    {
        var origin = urls.AppOrigin();
        return new
        {
            id = a.Slug,
            title = a.Title,
            kind = a.Kind,
            visibility = a.Visibility,
            url = urls.Viewer(a.Slug),
            contentUrl = urls.Root(a.Slug),
            fileUrl = a.FileCount == 1 && a.EntryPath is not null ? urls.File(a.Slug, a.EntryPath) : null,
            manageUrl = $"{origin}/a/{a.Slug}",
            owner = a.OwnerName,
            version = a.VersionNumber,
            files = a.FileCount,
            size = a.TotalSize,
            entry = a.EntryPath,
            // tags are private to the owner of the artifact
            tags = CurrentUser.From(ctx.User)?.Id == a.OwnerId ? a.Tags : null,
            createdAt = Clock.Iso(a.CreatedAt),
            updatedAt = Clock.Iso(a.UpdatedAt),
            expiresAt = Clock.Iso(a.ExpiresAt),
        };
    }

    /// <summary>
    /// A request with the sign-in cookie (from the web user interface) must send the antiforgery token in a
    /// header. Else a different site can forge it (the artifact content is same-site). API tokens are exempt.
    /// </summary>
    private static async ValueTask<object?> CsrfFilter(EndpointFilterInvocationContext ic, EndpointFilterDelegate next)
    {
        var ctx = ic.HttpContext;
        var m = ctx.Request.Method;
        if (!HttpMethods.IsGet(m) && !HttpMethods.IsHead(m) && CurrentUser.From(ctx.User) is { ViaCookie: true })
        {
            if (string.IsNullOrEmpty(ctx.Request.Headers[CsrfHeader]))
            {
                throw new DropException(400, "The header {0} is missing.", CsrfHeader);
            }

            try
            {
                await ctx.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(ctx);
            }
            catch (AntiforgeryValidationException)
            {
                throw new DropException(400, "The CSRF token is not valid. Reload the page.");
            }
        }

        return await next(ic);
    }
}
