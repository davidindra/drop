using Dapper;
using Microsoft.Data.Sqlite;

namespace Drop.Data;

/// <summary>The database queries. Each method opens its own connection (Microsoft.Data.Sqlite keeps a pool).</summary>
public sealed class Store(Db db)
{
    private const string ArtifactSelect = """
        SELECT a.*, u.name AS owner_name, v.number AS version_number, v.file_count, v.total_size, v.entry_path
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

    public async Task<IReadOnlyList<ArtifactRow>> ListArtifactsAsync(string? ownerId, string? search, int limit = 500)
    {
        await using var c = await db.OpenAsync();
        var like = string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim() + "%";
        var rows = await c.QueryAsync<ArtifactRow>(ArtifactSelect + """
             WHERE a.deleted_at IS NULL
               AND (@ownerId IS NULL OR a.owner_id = @ownerId)
               AND (@like IS NULL OR a.title LIKE @like OR a.slug LIKE @like)
             ORDER BY a.updated_at DESC
             LIMIT @limit
            """, new { ownerId, like, limit });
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

    public async Task UpdateArtifactAsync(string id, string? title, string? visibility, long? expiresAt, bool clearExpiry, bool? spa = null)
    {
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("""
            UPDATE artifacts SET
                title = COALESCE(@title, title),
                visibility = COALESCE(@visibility, visibility),
                expires_at = CASE WHEN @clearExpiry THEN NULL ELSE COALESCE(@expiresAt, expires_at) END,
                spa = COALESCE(@spa, spa),
                updated_at = @now
            WHERE id = @id
            """, new { id, title, visibility, expiresAt, clearExpiry, spa, now = Clock.Now() });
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

    public Task<SqliteConnection> OpenAsync() => db.OpenAsync();
}

public static class Ids
{
    public static string New() => Guid.CreateVersion7().ToString("N");
}
