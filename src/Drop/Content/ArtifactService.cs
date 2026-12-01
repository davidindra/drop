using System.Security.Cryptography;
using Dapper;
using Drop.Auth;
using Drop.Config;
using Drop.Data;
using Drop.Storage;

namespace Drop.Content;

/// <param name="Tags">The tags of the owner to set (null = no change).</param>
public sealed record ArtifactInput(string? Title, string? Visibility, string? Kind, string? Entry, TimeSpan? ExpiresIn, bool NeverExpire, bool? Spa = null, IReadOnlyList<string>? Tags = null);

/// <summary>Creates artifacts and versions. Finds the kind (site or files) and the entry file.</summary>
public sealed class ArtifactService(Store store, BlobStore blobs, DropOptions options, Localization.Text t)
{
    private const string SlugAlphabet = "abcdefghijkmnpqrstuvwxyz23456789";
    private const int SlugLength = 10;

    /// <summary>Read the options from the upload fields or the query (title, visibility, kind, entry, expires).</summary>
    public static ArtifactInput InputFrom(UploadSet set) => ParseInput(
        set.Field("title"), set.Field("visibility"), set.Field("kind"), set.Field("entry"), set.Field("expires") ?? set.Field("expires_in"))
        with { Spa = ParseSpa(set.Field("spa"), set.Field("routing")), Tags = TagField(set.Field("tags"), set.Field("tag")) };

    /// <summary>Tags from "tags=a,b" or "tag=a" (more tag fields give "a,b"); null if no field is given.</summary>
    public static IReadOnlyList<string>? TagField(string? tags, string? tag) =>
        tags is null && tag is null ? null : TagNames.ParseList(string.Join(',', new[] { tags, tag }.Where(x => x is not null)));

    /// <summary>SPA mode from <c>spa=1</c> or <c>routing=spa</c> (the artifact-server CLI used the second form).</summary>
    public static bool? ParseSpa(string? spa, string? routing = null) =>
        routing is not null ? routing.Equals("spa", StringComparison.OrdinalIgnoreCase)
        : spa is null ? null
        : UploadReader.IsTrue(spa);

    public static ArtifactInput ParseInput(string? title, string? visibility, string? kind, string? entry, string? expires)
    {
        string? vis = null;
        if (visibility is not null)
        {
            vis = Visibility.Parse(visibility) ?? throw new DropException(400, "The visibility must be private, users or public.");
        }

        string? k = null;
        if (kind is not null && !kind.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            k = Kind.Parse(kind) ?? throw new DropException(400, "The kind must be site, files or auto.");
        }

        TimeSpan? exp = null;
        var never = false;
        if (expires is not null)
        {
            if (expires.Equals("never", StringComparison.OrdinalIgnoreCase) || expires == "0")
            {
                never = true;
            }
            else
            {
                exp = DropOptions.ParseDuration(expires) ?? throw new DropException(400, "For expires, use a value such as 24h, 7d, 2w or never.");
            }
        }

        if (title is { Length: > 200 })
        {
            title = title[..200];
        }

        return new ArtifactInput(title, vis, k, entry?.Trim('/'), exp, never);
    }

    public async Task<ArtifactRow> CreateAsync(CurrentUser user, UploadSet upload, ArtifactInput input, string via)
    {
        var paths = upload.Items.Select(i => i.Path).ToList();
        var (kind, entry) = Detect(paths, input.Kind, input.Entry);
        var title = input.Title ?? DefaultTitle(upload, kind, entry);
        var now = Clock.Now();
        long? expiresAt = input.NeverExpire ? null
            : input.ExpiresIn is { } e ? now + (long)e.TotalMilliseconds
            : options.DefaultExpiry is { } d ? now + (long)d.TotalMilliseconds
            : null;

        CommitBlobs(upload);
        await using var c = await store.OpenAsync();
        string slug;
        do
        {
            slug = NewSlug();
        }
        while (await store.SlugExistsAsync(c, slug));

        var artifactId = Ids.New();
        var versionId = Ids.New();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("""
            INSERT INTO artifacts (id, slug, owner_id, title, kind, kind_locked, visibility, current_version_id, created_at, updated_at, expires_at, spa)
            VALUES (@artifactId, @slug, @owner, @title, @kind, @locked, @visibility, NULL, @now, @now, @expiresAt, @spa)
            """, new { artifactId, slug, owner = user.Id, title, kind, locked = input.Kind is not null, visibility = input.Visibility ?? Visibility.Private, now, expiresAt, spa = input.Spa ?? false }, tx);
        await InsertVersionAsync(c, tx, artifactId, versionId, 1, entry, upload, user, via, now);
        await tx.CommitAsync();
        if (input.Tags is { Count: > 0 } tags)
        {
            await store.SetArtifactTagsAsync(artifactId, user.Id, tags);
        }

        await store.AuditAsync(user.Id, "artifact.create", slug, $"{upload.Items.Count} files, {via}");
        return (await store.GetArtifactBySlugAsync(slug))!;
    }

    public async Task<ArtifactRow> AddVersionAsync(CurrentUser user, ArtifactRow artifact, UploadSet upload, ArtifactInput input, string via)
    {
        var paths = upload.Items.Select(i => i.Path).ToList();
        var requestedKind = input.Kind ?? (artifact.KindLocked ? artifact.Kind : null);
        var (kind, entry) = Detect(paths, requestedKind, input.Entry);
        var now = Clock.Now();

        CommitBlobs(upload);
        await using var c = await store.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var number = await c.ExecuteScalarAsync<int>(
            "SELECT COALESCE(MAX(number), 0) + 1 FROM versions WHERE artifact_id = @id", new { id = artifact.Id }, tx);
        var versionId = Ids.New();
        await InsertVersionAsync(c, tx, artifact.Id, versionId, number, entry, upload, user, via, now);
        await c.ExecuteAsync("""
            UPDATE artifacts SET kind = @kind, kind_locked = kind_locked OR @locked, title = COALESCE(@title, title),
                visibility = COALESCE(@visibility, visibility), spa = COALESCE(@spa, spa), updated_at = @now
            WHERE id = @id
            """, new { id = artifact.Id, kind, locked = input.Kind is not null, title = input.Title, visibility = input.Visibility, spa = input.Spa, now }, tx);
        await tx.CommitAsync();

        if (input.Tags is { } tags)
        {
            if (user.Id != artifact.OwnerId)
            {
                throw new DropException(403, "Only the owner can change the tags.");
            }

            await store.SetArtifactTagsAsync(artifact.Id, artifact.OwnerId, tags);
        }

        await store.AuditAsync(user.Id, "artifact.version", artifact.Slug, $"v{number}, {upload.Items.Count} files, {via}");
        return (await store.GetArtifactBySlugAsync(artifact.Slug))!;
    }

    /// <summary>
    /// Restore an older version: make a new version with the same files. The older versions stay,
    /// thus a restore can also be undone.
    /// </summary>
    public async Task<ArtifactRow> RestoreVersionAsync(CurrentUser user, ArtifactRow artifact, int number)
    {
        var old = await store.GetVersionAsync(artifact.Id, number) ?? throw new DropException(404, "The version does not exist.");
        var now = Clock.Now();
        await using var c = await store.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var next = await c.ExecuteScalarAsync<int>(
            "SELECT COALESCE(MAX(number), 0) + 1 FROM versions WHERE artifact_id = @id", new { id = artifact.Id }, tx);
        var versionId = Ids.New();
        await c.ExecuteAsync("""
            INSERT INTO versions (id, artifact_id, number, entry_path, file_count, total_size, created_at, created_by, created_via)
            VALUES (@versionId, @artifactId, @next, @EntryPath, @FileCount, @TotalSize, @now, @user, 'restore')
            """, new { versionId, artifactId = artifact.Id, next, old.EntryPath, old.FileCount, old.TotalSize, now, user = user.Id }, tx);
        await c.ExecuteAsync("""
            INSERT INTO files (version_id, path, blob_sha256, size, content_type)
            SELECT @versionId, path, blob_sha256, size, content_type FROM files WHERE version_id = @oldId
            """, new { versionId, oldId = old.Id }, tx);
        await c.ExecuteAsync("UPDATE artifacts SET current_version_id = @versionId, updated_at = @now WHERE id = @id",
            new { versionId, now, id = artifact.Id }, tx);
        await tx.CommitAsync();
        await store.AuditAsync(user.Id, "artifact.restore", artifact.Slug, $"v{number} -> v{next}");
        return (await store.GetArtifactBySlugAsync(artifact.Slug))!;
    }

    private void CommitBlobs(UploadSet upload)
    {
        foreach (var item in upload.Items)
        {
            blobs.Commit(item.Blob);
        }
    }

    private static async Task InsertVersionAsync(
        System.Data.Common.DbConnection c, System.Data.Common.DbTransaction tx, string artifactId, string versionId, int number,
        string? entry, UploadSet upload, CurrentUser user, string via, long now)
    {
        await c.ExecuteAsync("""
            INSERT INTO versions (id, artifact_id, number, entry_path, file_count, total_size, created_at, created_by, created_via)
            VALUES (@versionId, @artifactId, @number, @entry, @count, @size, @now, @user, @via)
            """, new { versionId, artifactId, number, entry, count = upload.Items.Count, size = upload.Items.Sum(i => i.Blob.Size), now, user = user.Id, via }, tx);
        await c.ExecuteAsync(
            "INSERT INTO files (version_id, path, blob_sha256, size, content_type) VALUES (@versionId, @Path, @Sha, @Size, @Type)",
            upload.Items.Select(i => new { versionId, i.Path, Sha = i.Blob.Sha256, i.Blob.Size, Type = ContentTypes.For(i.Path) }), tx);
        await c.ExecuteAsync("UPDATE artifacts SET current_version_id = @versionId WHERE id = @artifactId", new { versionId, artifactId }, tx);
    }

    /// <summary>
    /// The kind and the entry file. Site: <c>index.html</c> in the root, or one HTML file only.
    /// Files: all other uploads. If there is only one file, it is the entry (the root URL redirects to it).
    /// </summary>
    public static (string Kind, string? Entry) Detect(IReadOnlyList<string> paths, string? kind, string? entry)
    {
        if (entry is not null)
        {
            if (!paths.Contains(entry, StringComparer.Ordinal))
            {
                throw new DropException(400, "The entry file \"{0}\" is not in the upload.", entry);
            }

            return (kind ?? (ContentTypes.IsHtml(entry) ? Kind.Site : Kind.Files), entry);
        }

        var index = paths.FirstOrDefault(p => p.Equals("index.html", StringComparison.OrdinalIgnoreCase) || p.Equals("index.htm", StringComparison.OrdinalIgnoreCase));
        if (kind == Kind.Files)
        {
            return (Kind.Files, paths.Count == 1 ? paths[0] : null);
        }

        if (index is not null)
        {
            return (Kind.Site, index);
        }

        if (paths.Count == 1)
        {
            return (kind ?? (ContentTypes.IsHtml(paths[0]) ? Kind.Site : Kind.Files), paths[0]);
        }

        var htmls = paths.Where(p => !p.Contains('/') && ContentTypes.IsHtml(p)).ToList();
        if (kind == Kind.Site)
        {
            return (Kind.Site, htmls.Count > 0 ? htmls[0] : null);
        }

        return (Kind.Files, null);
    }

    /// <summary>The title if the user gave none: the &lt;title&gt; of the site, the folder name or the file name.</summary>
    private string DefaultTitle(UploadSet upload, string kind, string? entry)
    {
        if (kind == Kind.Site && entry is not null && HtmlTitle(upload.Items.First(i => i.Path == entry).Blob.TempPath) is { } htmlTitle)
        {
            return htmlTitle;
        }

        if (upload.Items.Count == 1)
        {
            return Path.GetFileName(upload.Items[0].Path);
        }

        if (upload.StrippedRoot is not null)
        {
            return upload.StrippedRoot;
        }

        if (kind == Kind.Site)
        {
            var date = DateTime.UtcNow.ToString(t.Lang == "cs" ? "d. M. yyyy" : "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            return t.Format("Site {0}", date);
        }

        var first = Path.GetFileName(upload.Items.OrderBy(i => i.Path, StringComparer.Ordinal).First().Path);
        var rest = upload.Items.Count - 1;
        return first + " " + t.Plural(rest, "and {0} more", "and {0} more");
    }

    private static string? HtmlTitle(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            var buf = new char[64 * 1024];
            var n = reader.ReadBlock(buf, 0, buf.Length);
            var m = System.Text.RegularExpressions.Regex.Match(new string(buf, 0, n), @"<title[^>]*>(.*?)</title>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
            if (!m.Success)
            {
                return null;
            }

            var title = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(m.Groups[1].Value, @"\s+", " ")).Trim();
            return title.Length == 0 ? null : title[..Math.Min(title.Length, 200)];
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string NewSlug()
    {
        Span<char> chars = stackalloc char[SlugLength];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = SlugAlphabet[RandomNumberGenerator.GetInt32(SlugAlphabet.Length)];
        }

        return new string(chars);
    }
}
