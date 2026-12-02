using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Drop.Data;
using Drop.Storage;

namespace Drop.Content;

/// <summary>One place where a search found the words: the file and a short part of its text.</summary>
/// <param name="Snippet">The text with the found words between <see cref="SearchIndex.MarkStart"/> and <see cref="SearchIndex.MarkEnd"/>.</param>
public sealed record SearchHit(string ArtifactId, string Path, string Snippet);

/// <summary>
/// The full-text index of the content (SQLite FTS5). It contains the text of the current version of
/// each artifact: text files, HTML without the tags, and the cells of Jupyter notebooks.
/// A new version replaces the text immediately. At the start, the job indexes the artifacts that
/// are not in the index yet (for example the artifacts from before this feature).
/// </summary>
public sealed partial class SearchIndex(Db db, BlobStore blobs, ILogger<SearchIndex> logger) : BackgroundService
{
    public const char MarkStart = '\u0002';
    public const char MarkEnd = '\u0003';

    // Limits stop a large text upload from making the index (and the database file) very large.
    private const int MaxCharsPerFile = 512 * 1024;
    private const int MaxCharsPerArtifact = 4 * 1024 * 1024;
    private const int MaxFiles = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        try
        {
            await using var c = await db.OpenAsync();
            var ids = (await c.QueryAsync<string>("""
                SELECT a.id FROM artifacts a LEFT JOIN search_state s ON s.artifact_id = a.id
                WHERE a.deleted_at IS NULL AND a.current_version_id IS NOT NULL
                  AND (s.version_id IS NULL OR s.version_id <> a.current_version_id)
                """)).AsList();
            foreach (var id in ids)
            {
                stoppingToken.ThrowIfCancellationRequested();
                await IndexAsync(id);
            }

            if (ids.Count > 0)
            {
                logger.LogInformation("Search: indexed {Count} artifacts", ids.Count);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "The search index job failed");
        }
    }

    /// <summary>Put the text of the current version of the artifact into the index. An error does not stop the upload.</summary>
    public async Task IndexAsync(string artifactId)
    {
        try
        {
            await using var c = await db.OpenAsync();
            var versionId = await c.ExecuteScalarAsync<string?>(
                "SELECT current_version_id FROM artifacts WHERE id = @artifactId AND deleted_at IS NULL", new { artifactId });
            var files = versionId is null ? [] : (await c.QueryAsync<FileRow>(
                "SELECT * FROM files WHERE version_id = @versionId ORDER BY path", new { versionId })).AsList();

            var texts = new List<(string Path, string Body)>();
            var total = 0;
            foreach (var f in files.Take(MaxFiles))
            {
                if (total >= MaxCharsPerArtifact)
                {
                    break;
                }

                var body = Extract(f, Math.Min(MaxCharsPerFile, MaxCharsPerArtifact - total));
                if (!string.IsNullOrWhiteSpace(body))
                {
                    texts.Add((f.Path, body));
                    total += body.Length;
                }
            }

            await using var tx = await c.BeginTransactionAsync();
            await c.ExecuteAsync("DELETE FROM search_text WHERE artifact_id = @artifactId", new { artifactId }, tx);
            await c.ExecuteAsync("INSERT INTO search_text (artifact_id, path, body) VALUES (@artifactId, @Path, @Body)",
                texts.Select(t => new { artifactId, t.Path, t.Body }), tx);
            if (versionId is not null)
            {
                await c.ExecuteAsync("""
                    INSERT INTO search_state (artifact_id, version_id) VALUES (@artifactId, @versionId)
                    ON CONFLICT (artifact_id) DO UPDATE SET version_id = excluded.version_id
                    """, new { artifactId, versionId }, tx);
            }

            await tx.CommitAsync();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Search: the index of the artifact {Id} failed", artifactId);
        }
    }

    /// <summary>
    /// The FTS5 query for the text that a user typed: all words must occur, each word also as a prefix.
    /// The words go in quotes, thus the FTS5 operators in the text have no effect. Null if there is no word.
    /// </summary>
    public static string? MatchQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var words = WordSplit().Split(text).Select(w => w.Replace("\"", "", StringComparison.Ordinal)).Where(w => w.Length > 0).Take(10).ToList();
        return words.Count == 0 ? null : string.Join(' ', words.Select(w => $"\"{w}\"*"));
    }

    /// <summary>The best place of the match in each of the given artifacts.</summary>
    public async Task<IReadOnlyDictionary<string, SearchHit>> SnippetsAsync(string? text, IReadOnlyCollection<string> artifactIds)
    {
        var match = MatchQuery(text);
        if (match is null || artifactIds.Count == 0)
        {
            return new Dictionary<string, SearchHit>();
        }

        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<(string ArtifactId, string Path, string Snippet)>($"""
            SELECT artifact_id, path, snippet(search_text, 2, '{MarkStart}', '{MarkEnd}', '…', 14)
            FROM search_text WHERE search_text MATCH @match AND artifact_id IN @artifactIds
            ORDER BY rank
            """, new { match, artifactIds });
        var hits = new Dictionary<string, SearchHit>();
        foreach (var r in rows)
        {
            hits.TryAdd(r.ArtifactId, new SearchHit(r.ArtifactId, r.Path, r.Snippet));
        }

        return hits;
    }

    /// <summary>The snippet as HTML: the text is encoded, the found words are in &lt;mark&gt;.</summary>
    public static string SnippetHtml(string snippet) =>
        WebUtility.HtmlEncode(Regex.Replace(snippet, @"\s+", " "))
            .Replace(MarkStart.ToString(), "<mark>", StringComparison.Ordinal)
            .Replace(MarkEnd.ToString(), "</mark>", StringComparison.Ordinal);

    private string? Extract(FileRow f, int maxChars)
    {
        var media = f.ContentType.Split(';')[0].Trim();
        var notebook = f.Path.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase);
        if (!notebook && FileKinds.Of(f.ContentType, f.Path) != FileCategory.Text)
        {
            return null;
        }

        var path = blobs.PathFor(f.BlobSha256);
        if (!File.Exists(path))
        {
            return null;
        }

        if (notebook)
        {
            return f.Size > 50 * 1024 * 1024 ? null : Truncate(NotebookText(path), maxChars);
        }

        var text = ReadStart(path, maxChars);
        if (text.Contains('\0'))
        {
            return null; // a binary file with a text extension
        }

        return media is "text/html" or "application/xhtml+xml" ? HtmlText(text) : text;
    }

    private static string ReadStart(string path, int maxChars)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buf = new char[maxChars];
        var n = reader.ReadBlock(buf, 0, buf.Length);
        return new string(buf, 0, n);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>The visible text of an HTML page: without scripts, styles and tags.</summary>
    public static string HtmlText(string html)
    {
        var s = ScriptOrStyle().Replace(html, " ");
        s = Tag().Replace(s, " ");
        return Regex.Replace(WebUtility.HtmlDecode(s), @"\s+", " ").Trim();
    }

    /// <summary>The source of all cells and the text outputs of a Jupyter notebook.</summary>
    private static string NotebookText(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var doc = JsonDocument.Parse(fs);
            var sb = new StringBuilder();
            if (!doc.RootElement.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array)
            {
                return "";
            }

            foreach (var cell in cells.EnumerateArray())
            {
                if (cell.TryGetProperty("source", out var source))
                {
                    sb.AppendLine(Notebook.JoinText(source));
                }
            }

            return sb.ToString();
        }
        catch (JsonException)
        {
            return "";
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WordSplit();

    [GeneratedRegex(@"<(script|style|noscript|template)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptOrStyle();

    [GeneratedRegex(@"<!--.*?-->|<[^>]*>", RegexOptions.Singleline)]
    private static partial Regex Tag();
}
