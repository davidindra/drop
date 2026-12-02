using Dapper;
using Microsoft.Data.Sqlite;

namespace Drop.Data;

/// <summary>The database queries. Each method opens its own connection (Microsoft.Data.Sqlite keeps a pool).</summary>
public sealed class Store(Db db)
{
    private const string ArtifactSelect = """
        SELECT a.*, u.name AS owner_name, v.number AS version_number, v.file_count, v.total_size, v.entry_path,
               (SELECT group_concat(name, char(31)) FROM (
                    SELECT t.name FROM artifact_tags x JOIN tags t ON t.id = x.tag_id WHERE x.artifact_id = a.id ORDER BY t.name)) AS tag_list
        FROM artifacts a
        JOIN users u ON u.id = a.owner_id
        LEFT JOIN versions v ON v.id = a.current_version_id
        """;

    // ---- users ----

    public async Task<UserRow?> GetUserAsync(string id)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<UserRow>("SELECT * FROM users WHERE id = @id", new { id });
    }

    public async Task<IReadOnlyList<UserRow>> ListUsersAsync(string? provider = null)
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<UserRow>(
            "SELECT * FROM users WHERE @provider IS NULL OR provider = @provider ORDER BY COALESCE(last_login_at, created_at) DESC",
            new { provider });
        return rows.AsList();
    }

    /// <summary>Create or update the user with the given (provider, subject) and record the sign-in.</summary>
    public async Task<UserRow> UpsertUserAsync(string provider, string subject, string? username, string? name, string? email, bool isAdmin)
    {
        await using var c = await db.OpenAsync();
        var now = Clock.Now();
        await c.ExecuteAsync("""
            INSERT INTO users (id, provider, subject, username, name, email, is_admin, created_at, last_login_at)
            VALUES (@id, @provider, @subject, @username, @name, @email, @isAdmin, @now, @now)
            ON CONFLICT (provider, subject) DO UPDATE SET
                username = excluded.username, name = excluded.name, email = excluded.email,
                is_admin = excluded.is_admin, last_login_at = excluded.last_login_at
            """,
            new { id = Ids.New(), provider, subject, username, name, email, isAdmin, now });
        return await c.QuerySingleAsync<UserRow>(
            "SELECT * FROM users WHERE provider = @provider AND subject = @subject", new { provider, subject });
    }

    /// <summary>Set the profile picture of a user (WebP), or remove it with null. Returns the new avatar_at.</summary>
    public async Task<long?> SetAvatarAsync(string userId, byte[]? image)
    {
        await using var c = await db.OpenAsync();
        if (image is null)
        {
            await c.ExecuteAsync("""
                DELETE FROM user_avatars WHERE user_id = @userId;
                UPDATE users SET avatar_at = NULL WHERE id = @userId;
                """, new { userId });
            return null;
        }

        var now = Clock.Now();
        await c.ExecuteAsync("""
            INSERT INTO user_avatars (user_id, image) VALUES (@userId, @image)
                ON CONFLICT (user_id) DO UPDATE SET image = excluded.image;
            UPDATE users SET avatar_at = @now WHERE id = @userId;
            """, new { userId, image, now });
        return now;
    }

    public async Task<byte[]?> GetAvatarAsync(string userId)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<byte[]>("SELECT image FROM user_avatars WHERE user_id = @userId", new { userId });
    }

    // ---- share links ----

    public async Task InsertShareLinkAsync(ShareLinkRow l)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("""
            INSERT INTO share_links (id, artifact_id, token, label, password_hash, expires_at, created_by, created_at)
            VALUES (@Id, @ArtifactId, @Token, @Label, @PasswordHash, @ExpiresAt, @CreatedBy, @CreatedAt)
            """, l);
    }

    public async Task<IReadOnlyList<ShareLinkRow>> ListShareLinksAsync(string artifactId)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<ShareLinkRow>(
            "SELECT * FROM share_links WHERE artifact_id = @artifactId ORDER BY created_at DESC", new { artifactId })).AsList();
    }

    public async Task<ShareLinkRow?> GetShareLinkAsync(string id)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<ShareLinkRow>("SELECT * FROM share_links WHERE id = @id", new { id });
    }

    public async Task<ShareLinkRow?> GetShareLinkByTokenAsync(string token)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<ShareLinkRow>("SELECT * FROM share_links WHERE token = @token", new { token });
    }

    public async Task<bool> DeleteShareLinkAsync(string artifactId, string id)
    {
        await using var c = await db.OpenAsync();
        return await c.ExecuteAsync("DELETE FROM share_links WHERE id = @id AND artifact_id = @artifactId", new { id, artifactId }) > 0;
    }

    public async Task TouchShareLinkAsync(string id)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("UPDATE share_links SET uses = uses + 1, last_used_at = @now WHERE id = @id", new { id, now = Clock.Now() });
    }

    // ---- API tokens ----

    public async Task InsertTokenAsync(TokenRow t)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("""
            INSERT INTO api_tokens (id, user_id, name, token_hash, prefix, created_at, expires_at)
            VALUES (@Id, @UserId, @Name, @TokenHash, @Prefix, @CreatedAt, @ExpiresAt)
            """, t);
    }

    public async Task<(TokenRow Token, UserRow User)?> FindTokenAsync(string hash)
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<TokenRow, UserRow, (TokenRow, UserRow)>("""
            SELECT t.*, u.* FROM api_tokens t JOIN users u ON u.id = t.user_id WHERE t.token_hash = @hash
            """, (t, u) => (t, u), new { hash }, splitOn: "id");
        var list = rows.AsList();
        return list.Count == 0 ? null : list[0];
    }

    public async Task TouchTokenAsync(string id)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(
            "UPDATE api_tokens SET last_used_at = @now WHERE id = @id AND (last_used_at IS NULL OR last_used_at < @now - 60000)",
            new { id, now = Clock.Now() });
    }

    public async Task<IReadOnlyList<TokenRow>> ListTokensAsync(string userId)
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<TokenRow>(
            "SELECT * FROM api_tokens WHERE user_id = @userId ORDER BY revoked_at IS NOT NULL, created_at DESC", new { userId });
        return rows.AsList();
    }

    public async Task<bool> RevokeTokenAsync(string userId, string id)
    {
        await using var c = await db.OpenAsync();
        return await c.ExecuteAsync(
            "UPDATE api_tokens SET revoked_at = @now WHERE id = @id AND user_id = @userId AND revoked_at IS NULL",
            new { id, userId, now = Clock.Now() }) > 0;
    }

    // ---- artifacts ----

    public async Task<ArtifactRow?> GetArtifactBySlugAsync(string slug)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<ArtifactRow>(
            ArtifactSelect + " WHERE a.slug = @slug AND a.deleted_at IS NULL", new { slug });
    }

    public async Task<ArtifactRow?> GetArtifactByIdAsync(string id)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<ArtifactRow>(
            ArtifactSelect + " WHERE a.id = @id AND a.deleted_at IS NULL", new { id });
    }

    /// <param name="tags">Only artifacts with all these tags (empty or null = no filter).</param>
    public async Task<IReadOnlyList<ArtifactRow>> ListArtifactsAsync(string? ownerId, string? search, IReadOnlyList<string>? tags = null, int limit = 500)
    {
        await using var c = await db.OpenAsync();
        var like = string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim() + "%";
        // The search finds the words in the title and in the content (the full-text index).
        var match = Content.SearchIndex.MatchQuery(search);
        var tagNames = tags?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        var rows = await c.QueryAsync<ArtifactRow>(ArtifactSelect + """
             WHERE a.deleted_at IS NULL
               AND (@ownerId IS NULL OR a.owner_id = @ownerId)
               AND (@like IS NULL OR a.title LIKE @like OR a.slug LIKE @like
                    OR (@match IS NOT NULL AND a.id IN (SELECT artifact_id FROM search_text WHERE search_text MATCH @match)))
               AND (@tagCount = 0 OR (SELECT COUNT(*) FROM artifact_tags x JOIN tags t ON t.id = x.tag_id
                                      WHERE x.artifact_id = a.id AND t.name IN @tagNames) = @tagCount)
             ORDER BY a.updated_at DESC
             LIMIT @limit
            """, new { ownerId, like, match, limit, tagNames, tagCount = tagNames.Length });
        return rows.AsList();
    }

    // ---- tags ----

    /// <summary>The tags of one user, with the number of live artifacts for each tag.</summary>
    public async Task<IReadOnlyList<TagRow>> ListTagsAsync(string ownerId)
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<TagRow>("""
            SELECT t.*,
                   (SELECT COUNT(*) FROM artifact_tags x JOIN artifacts a ON a.id = x.artifact_id
                    WHERE x.tag_id = t.id AND a.deleted_at IS NULL) AS count
            FROM tags t WHERE t.owner_id = @ownerId
            ORDER BY t.name
            """, new { ownerId });
        return rows.AsList();
    }

    public async Task<TagRow?> GetTagAsync(string ownerId, string name)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<TagRow>("SELECT * FROM tags WHERE owner_id = @ownerId AND name = @name", new { ownerId, name });
    }

    /// <summary>Create a tag of a user. Return null if the user has a tag with the same name (any case).</summary>
    public async Task<TagRow?> CreateTagAsync(string ownerId, string name, string description)
    {
        await using var c = await db.OpenAsync();
        var now = Clock.Now();
        var created = await c.ExecuteAsync("""
            INSERT INTO tags (id, owner_id, name, description, created_at, updated_at)
            VALUES (@id, @ownerId, @name, @description, @now, @now) ON CONFLICT (owner_id, name) DO NOTHING
            """, new { id = Ids.New(), ownerId, name, description, now });
        return created == 0 ? null : await GetTagAsync(ownerId, name);
    }

    public async Task UpdateTagAsync(string id, string? name, string? description)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("""
            UPDATE tags SET name = COALESCE(@name, name), description = COALESCE(@description, description), updated_at = @now
            WHERE id = @id
            """, new { id, name, description, now = Clock.Now() });
    }

    public async Task DeleteTagAsync(string id)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("DELETE FROM tags WHERE id = @id", new { id });
    }

    /// <summary>
    /// Replace the tags of an artifact with tags of its owner. Create the tags that the owner does not
    /// have yet (with an empty description).
    /// </summary>
    public async Task SetArtifactTagsAsync(string artifactId, string ownerId, IReadOnlyList<string> names)
    {
        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var now = Clock.Now();
        await c.ExecuteAsync("DELETE FROM artifact_tags WHERE artifact_id = @artifactId", new { artifactId }, tx);
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await c.ExecuteAsync("""
                INSERT INTO tags (id, owner_id, name, description, created_at, updated_at)
                VALUES (@id, @ownerId, @name, '', @now, @now) ON CONFLICT (owner_id, name) DO NOTHING
                """, new { id = Ids.New(), ownerId, name, now }, tx);
            await c.ExecuteAsync("""
                INSERT INTO artifact_tags (artifact_id, tag_id) SELECT @artifactId, id FROM tags WHERE owner_id = @ownerId AND name = @name
                """, new { artifactId, ownerId, name }, tx);
        }

        await tx.CommitAsync();
    }

    // ---- view statistics ----

    public async Task CountViewAsync(string artifactId)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("""
            INSERT INTO artifact_views (artifact_id, day, views) VALUES (@artifactId, @day, 1)
            ON CONFLICT (artifact_id, day) DO UPDATE SET views = views + 1
            """, new { artifactId, day = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) });
    }

    /// <summary>The views per day of the last <paramref name="days"/> days (oldest first, with zero days) and the total.</summary>
    public async Task<(IReadOnlyList<(string Day, long Views)> Days, long Total)> ViewsAsync(string artifactId, int days = 30)
    {
        await using var c = await db.OpenAsync();
        var rows = (await c.QueryAsync<(string Day, long Views)>(
            "SELECT day, views FROM artifact_views WHERE artifact_id = @artifactId", new { artifactId })).ToList();
        var byDay = rows.ToDictionary(r => r.Day, r => r.Views);
        var today = DateTime.UtcNow.Date;
        var list = Enumerable.Range(0, days).Select(i => today.AddDays(i - days + 1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
            .Select(d => (d, byDay.GetValueOrDefault(d))).ToList();
        return (list, rows.Sum(r => r.Views));
    }

    public sealed class ViewedArtifact
    {
        public string Slug { get; set; } = "";
        public string Title { get; set; } = "";
        public string? OwnerName { get; set; }
        public long Views { get; set; }
    }

    /// <summary>The artifacts with the most views in the last 30 days (admin overview).</summary>
    public async Task<IReadOnlyList<ViewedArtifact>> MostViewedAsync(int limit = 10)
    {
        await using var c = await db.OpenAsync();
        var since = DateTime.UtcNow.Date.AddDays(-29).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var rows = await c.QueryAsync<ViewedArtifact>("""
            SELECT a.slug, a.title, u.name AS owner_name, SUM(v.views) AS views
            FROM artifact_views v JOIN artifacts a ON a.id = v.artifact_id JOIN users u ON u.id = a.owner_id
            WHERE v.day >= @since AND a.deleted_at IS NULL
            GROUP BY a.id ORDER BY views DESC LIMIT @limit
            """, new { since, limit });
        return rows.AsList();
    }

    // ---- admin overview ----

    // Classes with setters: Dapper maps the SQLite column types (Int64) to them, but not to record constructors.
    public sealed class UserStats
    {
        public string Id { get; set; } = "";
        public string Provider { get; set; } = "";
        public string? Username { get; set; }
        public string? Name { get; set; }
        public bool IsAdmin { get; set; }
        public long? LastLoginAt { get; set; }
        public long CreatedAt { get; set; }
        public long Artifacts { get; set; }
        public long Size { get; set; }
    }

    public sealed class Totals
    {
        public long Users { get; set; }
        public long Artifacts { get; set; }
        public long Removed { get; set; }
        public long Versions { get; set; }
        public long Files { get; set; }
    }

    public async Task<IReadOnlyList<UserStats>> UserStatsAsync()
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<UserStats>("""
            SELECT u.id, u.provider, u.username, u.name, u.is_admin AS IsAdmin, u.last_login_at AS LastLoginAt, u.created_at AS CreatedAt,
                   COUNT(a.id) AS Artifacts, COALESCE(SUM(v.total_size), 0) AS Size
            FROM users u
            LEFT JOIN artifacts a ON a.owner_id = u.id AND a.deleted_at IS NULL
            LEFT JOIN versions v ON v.id = a.current_version_id
            GROUP BY u.id
            ORDER BY Size DESC, u.created_at
            """);
        return rows.AsList();
    }

    public async Task<Totals> TotalsAsync()
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleAsync<Totals>("""
            SELECT (SELECT COUNT(*) FROM users) AS Users,
                   (SELECT COUNT(*) FROM artifacts WHERE deleted_at IS NULL) AS Artifacts,
                   (SELECT COUNT(*) FROM artifacts WHERE deleted_at IS NOT NULL) AS Removed,
                   (SELECT COUNT(*) FROM versions) AS Versions,
                   (SELECT COUNT(*) FROM files) AS Files
            """);
    }

    public async Task<bool> SlugExistsAsync(SqliteConnection c, string slug) =>
        await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM artifacts WHERE slug = @slug", new { slug }) > 0;

    public async Task<IReadOnlyList<VersionRow>> ListVersionsAsync(string artifactId)
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<VersionRow>(
            "SELECT * FROM versions WHERE artifact_id = @artifactId ORDER BY number DESC", new { artifactId });
        return rows.AsList();
    }

    public async Task<VersionRow?> GetVersionAsync(string artifactId, int number)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<VersionRow>(
            "SELECT * FROM versions WHERE artifact_id = @artifactId AND number = @number", new { artifactId, number });
    }

    public async Task<IReadOnlyList<FileRow>> ListFilesAsync(string versionId)
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<FileRow>(
            "SELECT * FROM files WHERE version_id = @versionId ORDER BY path", new { versionId });
        return rows.AsList();
    }

    public async Task<FileRow?> GetFileAsync(string versionId, string path)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<FileRow>(
            "SELECT * FROM files WHERE version_id = @versionId AND path = @path", new { versionId, path });
    }

    public async Task UpdateArtifactAsync(string id, string? title, string? visibility, long? expiresAt, bool clearExpiry)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("""
            UPDATE artifacts SET
                title = COALESCE(@title, title),
                visibility = COALESCE(@visibility, visibility),
                expires_at = CASE WHEN @clearExpiry THEN NULL ELSE COALESCE(@expiresAt, expires_at) END,
                updated_at = @now
            WHERE id = @id
            """, new { id, title, visibility, expiresAt, clearExpiry, now = Clock.Now() });
    }

    public async Task UpdateEntryAsync(string versionId, string entry)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("UPDATE versions SET entry_path = @entry WHERE id = @versionId", new { versionId, entry });
    }

    public async Task SetKindAsync(string artifactId, string kind)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("UPDATE artifacts SET kind = @kind, kind_locked = 1 WHERE id = @artifactId", new { artifactId, kind });
    }

    public async Task SoftDeleteArtifactAsync(string id)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("UPDATE artifacts SET deleted_at = @now WHERE id = @id", new { id, now = Clock.Now() });
    }

    public async Task AuditAsync(string? userId, string action, string? target, string? detail = null)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(
            "INSERT INTO audit (at, user_id, action, target, detail) VALUES (@now, @userId, @action, @target, @detail)",
            new { now = Clock.Now(), userId, action, target, detail });
    }

    public sealed class AuditEntry
    {
        public long Id { get; set; }
        public long At { get; set; }
        public string? UserId { get; set; }
        public string? UserName { get; set; }
        public string Action { get; set; } = "";
        public string? Target { get; set; }
        public string? Detail { get; set; }
    }

    /// <summary>The audit log, the newest first. <paramref name="before"/> is the ID of the last entry of the previous page.</summary>
    /// <param name="group">The first part of the action ("login", "artifact", "share", …), or null for all.</param>
    public async Task<IReadOnlyList<AuditEntry>> ListAuditAsync(string? userId, string? group, long? before, int limit)
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<AuditEntry>("""
            SELECT x.id, x.at, x.user_id, COALESCE(u.name, u.username) AS user_name, x.action, x.target, x.detail
            FROM audit x LEFT JOIN users u ON u.id = x.user_id
            WHERE (@userId IS NULL OR x.user_id = @userId)
              AND (@group IS NULL OR x.action = @group OR x.action LIKE @group || '.%')
              AND (@before IS NULL OR x.id < @before)
            ORDER BY x.id DESC LIMIT @limit
            """, new { userId, group, before, limit });
        return rows.AsList();
    }

    public Task<SqliteConnection> OpenAsync() => db.OpenAsync();
}

public static class Ids
{
    public static string New() => Guid.CreateVersion7().ToString("N");
}
