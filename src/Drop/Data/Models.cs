namespace Drop.Data;

public static class Visibility
{
    public const string Private = "private";
    public const string Users = "users";
    public const string Public = "public";

    public static string? Parse(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "private" or "owner" or "me" => Private,
        "users" or "account" or "login" or "internal" => Users,
        "public" or "anyone" => Public,
        _ => null,
    };

    public static string Label(string v) => v switch
    {
        Private => "only me",
        Users => "signed-in users",
        Public => "public",
        _ => v,
    };
}

public static class Kind
{
    public const string Site = "site";
    public const string Files = "files";

    public static string? Parse(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "site" or "web" or "html" => Site,
        "files" or "file" => Files,
        _ => null,
    };
}

public sealed class UserRow
{
    public string Id { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Username { get; set; }
    public string? Name { get; set; }
    public string? Email { get; set; }
    public bool IsAdmin { get; set; }
    public long CreatedAt { get; set; }
    public long? LastLoginAt { get; set; }

    /// <summary>The time of the last change of the profile picture; null if the user has no picture.</summary>
    public long? AvatarAt { get; set; }

    public string DisplayName => Name ?? Username ?? Email ?? Subject;
}

/// <summary>A share link /s/&lt;token&gt; to one artifact.</summary>
public sealed class ShareLinkRow
{
    public string Id { get; set; } = "";
    public string ArtifactId { get; set; } = "";
    public string Token { get; set; } = "";
    public string? Label { get; set; }
    public string? PasswordHash { get; set; }
    public long? ExpiresAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public long CreatedAt { get; set; }
    public long? LastUsedAt { get; set; }
    public long Uses { get; set; }

    public bool HasPassword => PasswordHash is not null;

    public bool IsExpired(long now) => ExpiresAt is { } e && e <= now;
}

public sealed class TokenRow
{
    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string Prefix { get; set; } = "";
    public long CreatedAt { get; set; }
    public long? LastUsedAt { get; set; }
    public long? ExpiresAt { get; set; }
    public long? RevokedAt { get; set; }
}

public sealed class ArtifactRow
{
    public string Id { get; set; } = "";
    public string Slug { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool KindLocked { get; set; }
    public string Visibility { get; set; } = "";
    public string? CurrentVersionId { get; set; }
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public long? ExpiresAt { get; set; }
    public long? DeletedAt { get; set; }

    // from the JOINs
    public string? OwnerName { get; set; }
    public int? VersionNumber { get; set; }
    public int? FileCount { get; set; }
    public long? TotalSize { get; set; }
    public string? EntryPath { get; set; }
    public string? TagList { get; set; }

    /// <summary>The tag names, sorted by name.</summary>
    public IReadOnlyList<string> Tags => string.IsNullOrEmpty(TagList) ? [] : TagList.Split('\u001f');

    public bool IsLive(long now) => DeletedAt is null && (ExpiresAt is null || ExpiresAt > now);
}

/// <summary>A tag of one user. Each user has own tags; the name is unique for the user (any case).</summary>
public sealed class TagRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }

    // from the list query
    public long Count { get; set; }
}

/// <summary>The rules for tag names.</summary>
public static class TagNames
{
    public const int MaxLength = 40;

    /// <summary>Split a comma-separated list and normalize each name. Throw an exception for a name that is not valid.</summary>
    public static IReadOnlyList<string> ParseList(string? list) =>
        string.IsNullOrWhiteSpace(list) ? [] : list.Split(',').Select(n => n.Trim()).Where(n => n.Length > 0).Select(Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static string Normalize(string name)
    {
        var clean = System.Text.RegularExpressions.Regex.Replace(name.Trim(), @"\s+", " ");
        if (clean.Length == 0 || clean.Length > MaxLength || clean.Any(char.IsControl) || clean.Contains(','))
        {
            throw new Storage.DropException(400, "A tag name must have 1 to {0} characters and no commas.", MaxLength);
        }

        return clean;
    }
}

public sealed class VersionRow
{
    public string Id { get; set; } = "";
    public string ArtifactId { get; set; } = "";
    public int Number { get; set; }
    public string? EntryPath { get; set; }
    public int FileCount { get; set; }
    public long TotalSize { get; set; }
    public long CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public string CreatedVia { get; set; } = "";
}

public sealed class FileRow
{
    public string VersionId { get; set; } = "";
    public string Path { get; set; } = "";
    public string BlobSha256 { get; set; } = "";
    public long Size { get; set; }
    public string ContentType { get; set; } = "";
}

public static class Clock
{
    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static DateTimeOffset ToDate(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    public static string Iso(long ms) => ToDate(ms).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    public static string? Iso(long? ms) => ms is null ? null : Iso(ms.Value);
}
