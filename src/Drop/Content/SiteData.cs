using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Drop.Auth;
using Drop.Data;
using Drop.Storage;

namespace Drop.Content;

/// <summary>One value of the site data. Properties (not a positional record): Dapper maps the columns by name.</summary>
public sealed record DataItem
{
    public string Key { get; init; } = "";

    /// <summary>The JSON text of the value.</summary>
    public string Value { get; init; } = "";

    public long Rev { get; init; }
    public long UpdatedAt { get; init; }
    public string? UpdatedBy { get; init; }

    /// <summary>The name of the user who changed the value last, or null (a person without sign-in).</summary>
    public string? UpdatedByName { get; init; }

    public string ETag => $"\"{Rev}\"";
}

/// <summary>
/// Site data: a small key-value store (JSON values) for each artifact. A site saves its settings here,
/// thus all users of the site see the same data. The data stays when a new version comes.
/// </summary>
public sealed partial class SiteData(Db db, Store store)
{
    public const int MaxValueBytes = 64 * 1024;
    public const int MaxTotalBytes = 1024 * 1024;
    public const int MaxKeys = 1000;

    /// <summary>A key: 1 to 200 letters, digits and the characters . _ - : @ /</summary>
    public static bool IsValidKey(string? key) => key is not null && KeyRegex().IsMatch(key);

    /// <summary>
    /// Who can change the data: a signed-in user with access, and everybody for a public artifact.
    /// A person with a share link of a private artifact can only read it.
    /// </summary>
    public static bool CanWrite(CurrentUser? user, ArtifactRow a) =>
        a.Visibility == Visibility.Public || (user is not null && Access.CanView(user, a));

    public async Task<long> RevAsync(string artifactId)
    {
        await using var c = await db.OpenAsync();
        return await c.ExecuteScalarAsync<long?>("SELECT rev FROM site_data_rev WHERE artifact_id = @artifactId", new { artifactId }) ?? 0;
    }

    public async Task<(long Rev, IReadOnlyList<DataItem> Items)> ListAsync(string artifactId)
    {
        await using var c = await db.OpenAsync();
        var rev = await c.ExecuteScalarAsync<long?>("SELECT rev FROM site_data_rev WHERE artifact_id = @artifactId", new { artifactId }) ?? 0;
        var items = await c.QueryAsync<DataItem>($"{Select} WHERE d.artifact_id = @artifactId ORDER BY d.key", new { artifactId });
        return (rev, items.AsList());
    }

    public async Task<DataItem?> GetAsync(string artifactId, string key)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<DataItem>($"{Select} WHERE d.artifact_id = @artifactId AND d.key = @key", new { artifactId, key });
    }

    private const string Select = """
        SELECT d.key AS Key, d.value AS Value, d.rev AS Rev, d.updated_at AS UpdatedAt, d.updated_by AS UpdatedBy,
               COALESCE(u.name, u.username) AS UpdatedByName
        FROM site_data d LEFT JOIN users u ON u.id = d.updated_by
        """;

    /// <summary>
    /// Save a value. <paramref name="ifMatch"/> is the If-Match header: the save occurs only if the value
    /// did not change (an ETag), or if it exists (*). <paramref name="ifNoneMatch"/> * saves only a new key.
    /// Thus two users cannot overwrite the change of the other user without a notice.
    /// </summary>
    public async Task<DataItem> SetAsync(ArtifactRow a, string key, string json, CurrentUser? user, string? ifMatch = null, string? ifNoneMatch = null)
    {
        if (!IsValidKey(key))
        {
            throw new DropException(400, "The key is not valid. Use 1 to 200 letters, digits and the characters . _ - : @ /");
        }

        var value = NormalizeJson(json);
        if (System.Text.Encoding.UTF8.GetByteCount(value) > MaxValueBytes)
        {
            throw new DropException(413, "A value can have a maximum of {0} kB.", MaxValueBytes / 1024);
        }

        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var old = await c.QuerySingleOrDefaultAsync<(long Rev, long Size)?>(
            "SELECT rev, length(CAST(value AS BLOB)) FROM site_data WHERE artifact_id = @Id AND key = @key", new { a.Id, key }, tx);
        CheckPreconditions(old?.Rev, ifMatch, ifNoneMatch);

        var (count, total) = await c.QuerySingleAsync<(long Count, long Total)>(
            "SELECT count(*), COALESCE(sum(length(CAST(value AS BLOB))), 0) FROM site_data WHERE artifact_id = @Id", new { a.Id }, tx);
        if (old is null && count >= MaxKeys)
        {
            throw new DropException(413, "The site data can have a maximum of {0} keys.", MaxKeys);
        }

        if (total - (old?.Size ?? 0) + System.Text.Encoding.UTF8.GetByteCount(value) > MaxTotalBytes)
        {
            throw new DropException(413, "The site data can have a maximum of {0} kB.", MaxTotalBytes / 1024);
        }

        var rev = await NextRevAsync(c, tx, a.Id);
        await c.ExecuteAsync("""
            INSERT INTO site_data (artifact_id, key, value, rev, updated_at, updated_by) VALUES (@Id, @key, @value, @rev, @now, @userId)
            ON CONFLICT (artifact_id, key) DO UPDATE SET value = excluded.value, rev = excluded.rev,
                updated_at = excluded.updated_at, updated_by = excluded.updated_by
            """, new { a.Id, key, value, rev, now = Clock.Now(), userId = user?.Id }, tx);
        await tx.CommitAsync();
        await store.AuditAsync(user?.Id, "data.set", a.Slug, key);
        return new DataItem { Key = key, Value = value, Rev = rev, UpdatedAt = Clock.Now(), UpdatedBy = user?.Id, UpdatedByName = user?.Name };
    }

    /// <summary>Delete a value. False if the key does not exist.</summary>
    public async Task<bool> DeleteAsync(ArtifactRow a, string key, CurrentUser? user, string? ifMatch = null)
    {
        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var old = await c.ExecuteScalarAsync<long?>("SELECT rev FROM site_data WHERE artifact_id = @Id AND key = @key", new { a.Id, key }, tx);
        if (old is null)
        {
            return false;
        }

        CheckPreconditions(old, ifMatch, null);
        await c.ExecuteAsync("DELETE FROM site_data WHERE artifact_id = @Id AND key = @key", new { a.Id, key }, tx);
        await NextRevAsync(c, tx, a.Id);
        await tx.CommitAsync();
        await store.AuditAsync(user?.Id, "data.delete", a.Slug, key);
        return true;
    }

    /// <summary>Delete all data of the artifact. Returns the number of deleted keys.</summary>
    public async Task<int> ClearAsync(ArtifactRow a, CurrentUser user)
    {
        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var n = await c.ExecuteAsync("DELETE FROM site_data WHERE artifact_id = @Id", new { a.Id }, tx);
        if (n > 0)
        {
            await NextRevAsync(c, tx, a.Id);
        }

        await tx.CommitAsync();
        if (n > 0)
        {
            await store.AuditAsync(user.Id, "data.clear", a.Slug, n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return n;
    }

    /// <summary>
    /// Read the JSON value from the request body. A JSON content type is necessary: a different site can
    /// send it only after a CORS preflight, and drop does not permit that.
    /// </summary>
    public static async Task<string> ReadBodyAsync(HttpRequest req, CancellationToken ct)
    {
        if (req.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
        {
            throw new DropException(415, "Send the value as JSON (Content-Type: application/json).");
        }

        // Characters, not bytes: the exact limit check is in SetAsync.
        const int maxChars = MaxValueBytes * 2;
        if (req.ContentLength > maxChars)
        {
            throw new DropException(413, "A value can have a maximum of {0} kB.", MaxValueBytes / 1024);
        }

        using var reader = new StreamReader(req.Body, System.Text.Encoding.UTF8);
        var buffer = new char[maxChars + 1];
        var n = await reader.ReadBlockAsync(buffer, ct);
        return n > maxChars
            ? throw new DropException(413, "A value can have a maximum of {0} kB.", MaxValueBytes / 1024)
            : new string(buffer, 0, n);
    }

    /// <summary>All data as one JSON object (key → value), for a download or for the API.</summary>
    public static string ToJsonObject(IEnumerable<DataItem> items) =>
        "{" + string.Join(",", items.Select(i => JsonSerializer.Serialize(i.Key) + ":" + i.Value)) + "}";

    private static async Task<long> NextRevAsync(Microsoft.Data.Sqlite.SqliteConnection c, System.Data.Common.DbTransaction tx, string artifactId) =>
        await c.ExecuteScalarAsync<long>("""
            INSERT INTO site_data_rev (artifact_id, rev) VALUES (@artifactId, 1)
            ON CONFLICT (artifact_id) DO UPDATE SET rev = rev + 1
            RETURNING rev
            """, new { artifactId }, tx);

    private static void CheckPreconditions(long? currentRev, string? ifMatch, string? ifNoneMatch)
    {
        if (!string.IsNullOrEmpty(ifNoneMatch) && ifNoneMatch.Trim() == "*" && currentRev is not null)
        {
            throw new DropException(412, "The key exists already.");
        }

        if (string.IsNullOrEmpty(ifMatch))
        {
            return;
        }

        var tags = ifMatch.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var ok = currentRev is not null && tags.Any(t => t == "*" || t.Replace("W/", "") == $"\"{currentRev}\"");
        if (!ok)
        {
            throw new DropException(412, "The value changed after you read it. Read it again.");
        }
    }

    /// <summary>The value must be valid JSON. Keep it compact: the limits count the bytes.</summary>
    private static string NormalizeJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(doc.RootElement, Compact);
        }
        catch (JsonException)
        {
            throw new DropException(400, "The value is not valid JSON.");
        }
    }

    // Keep the letters as they are (not \uXXXX): the limits count the bytes. The responses are JSON, not HTML.
    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"^[\p{L}\p{N}._\-:@/]{1,200}$")]
    private static partial Regex KeyRegex();
}
