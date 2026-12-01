using System.Formats.Tar;
using System.IO.Compression;
using Drop.Config;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Drop.Storage;

public sealed record UploadItem(string Path, TempBlob Blob);

/// <summary>The content of one upload: the files in temporary storage and the text fields of the form.</summary>
public sealed class UploadSet : IDisposable
{
    public List<UploadItem> Items { get; } = [];
    public Dictionary<string, string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The common root folder that was removed from the paths (for example <c>dist</c>).</summary>
    public string? StrippedRoot { get; set; }

    public string? Field(string name) =>
        Fields.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    public void Dispose()
    {
        foreach (var item in Items)
        {
            if (File.Exists(item.Blob.TempPath))
            {
                BlobStore.TryDelete(item.Blob.TempPath);
            }
        }
    }
}

/// <summary>Read an upload from an HTTP request: multipart, zip, tar(.gz) or one file in the body.</summary>
public sealed class UploadReader(BlobStore blobs, DropOptions options)
{
    private const int MaxFieldLength = 64 * 1024;

    public async Task<UploadSet> ReadAsync(HttpRequest request, string? rawFileName, CancellationToken ct)
    {
        var set = new UploadSet();
        try
        {
            foreach (var (k, v) in request.Query)
            {
                set.Fields[k] = v.ToString();
            }

            var budget = new UploadBudget(options.MaxUnpackedBytes, options.MaxFiles);
            var contentType = request.ContentType ?? "";
            var raw = new List<(string Name, TempBlob Blob)>();

            if (contentType.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            {
                await ReadMultipartAsync(request, set, raw, budget, ct);
            }
            else
            {
                var media = contentType.Split(';')[0].Trim().ToLowerInvariant();
                var archive = media switch
                {
                    "application/zip" or "application/x-zip-compressed" => ".zip",
                    "application/gzip" or "application/x-gzip" or "application/x-gtar" or "application/x-tgz" => ".tar.gz",
                    "application/x-tar" => ".tar",
                    _ => null,
                };
                var blob = await blobs.WriteTempAsync(request.Body, budget, ct);
                if (blob.Size == 0 && archive is null && rawFileName is null)
                {
                    BlobStore.TryDelete(blob.TempPath);
                    throw new DropException(400, "The request body is empty. Send multipart/form-data, a zip, a tar.gz or a file.");
                }

                if (archive is not null)
                {
                    await ExtractAsync(blob, archive, set, budget, ct);
                }
                else
                {
                    var name = rawFileName ?? set.Field("filename")
                        ?? throw new DropException(400, "A file in the request body must have a name: use /api/v1/put/{{name}} or ?filename=.");
                    raw.Add((name, blob));
                }
            }

            var unpack = IsTrue(set.Field("unpack"));
            foreach (var (name, blob) in raw)
            {
                var archive = ArchiveKind(name);
                if (unpack && archive is not null && raw.Count == 1)
                {
                    await ExtractAsync(blob, archive, set, budget, ct);
                    continue;
                }

                var path = PathRules.Sanitize(name);
                if (path is null)
                {
                    BlobStore.TryDelete(blob.TempPath);
                    continue;
                }

                budget.ConsumeFile();
                set.Items.Add(new UploadItem(path, blob));
            }

            if (set.Items.Count == 0)
            {
                throw new DropException(400, "The upload contains no files.");
            }

            PathRules.StripCommonRoot(set);
            var dup = set.Items.GroupBy(i => i.Path, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (dup is not null)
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

    private async Task ReadMultipartAsync(HttpRequest request, UploadSet set, List<(string, TempBlob)> raw, UploadBudget budget, CancellationToken ct)
    {
        var boundary = HeaderUtilities.RemoveQuotes(MediaTypeHeaderValue.Parse(request.ContentType).Boundary).Value;
        if (string.IsNullOrEmpty(boundary))
        {
            throw new DropException(400, "The multipart/form-data request has no boundary.");
        }

        var reader = new MultipartReader(boundary, request.Body);
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(ct)) is not null)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd))
            {
                continue;
            }

            if (cd.IsFileDisposition())
            {
                var name = cd.FileNameStar.HasValue ? cd.FileNameStar.Value : HeaderUtilities.RemoveQuotes(cd.FileName).Value;
                var blob = await blobs.WriteTempAsync(section.Body, budget, ct);
                if (string.IsNullOrEmpty(name))
                {
                    BlobStore.TryDelete(blob.TempPath);
                    continue;
                }

                raw.Add((name!, blob));
            }
            else if (cd.IsFormDisposition())
            {
                var key = HeaderUtilities.RemoveQuotes(cd.Name).Value ?? "";
                using var sr = new StreamReader(section.Body);
                var buf = new char[MaxFieldLength + 1];
                var n = await sr.ReadBlockAsync(buf, ct);
                if (n > MaxFieldLength)
                {
                    throw new DropException(400, "The field \"{0}\" is too long.", key);
                }

                set.Fields[key] = new string(buf, 0, n);
            }
        }
    }

    private async Task ExtractAsync(TempBlob archive, string kind, UploadSet set, UploadBudget budget, CancellationToken ct)
    {
        try
        {
            if (kind == ".zip")
            {
                await ExtractZipAsync(archive.TempPath, set, budget, ct);
            }
            else
            {
                await ExtractTarAsync(archive.TempPath, kind == ".tar.gz", set, budget, ct);
            }
        }
        catch (InvalidDataException e)
        {
            throw new DropException(400, "The archive cannot be read: {0}", e.Message);
        }
        finally
        {
            BlobStore.TryDelete(archive.TempPath);
        }
    }

    private async Task ExtractZipAsync(string path, UploadSet set, UploadBudget budget, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                continue; // a directory
            }

            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000)
            {
                continue; // symlink
            }

            await AddEntryAsync(entry.FullName, () => entry.Open(), set, budget, ct);
        }
    }

    private async Task ExtractTarAsync(string path, bool gzip, UploadSet set, UploadBudget budget, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        Stream stream = gzip ? new GZipStream(fs, CompressionMode.Decompress) : fs;
        await using (stream)
        {
            var reader = new TarReader(stream);
            TarEntry? entry;
            while ((entry = await reader.GetNextEntryAsync(copyData: false, ct)) is not null)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile)
                    || entry.DataStream is null)
                {
                    continue; // directories, links, devices…
                }

                var data = entry.DataStream;
                await AddEntryAsync(entry.Name, () => data, set, budget, ct);
            }
        }
    }

    private async Task AddEntryAsync(string name, Func<Stream> open, UploadSet set, UploadBudget budget, CancellationToken ct)
    {
        var p = PathRules.Sanitize(name);
        if (p is null)
        {
            return;
        }

        budget.ConsumeFile();
        await using var s = open();
        var blob = await blobs.WriteTempAsync(s, budget, ct);
        set.Items.Add(new UploadItem(p, blob));
    }

    private static string? ArchiveKind(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.EndsWith(".zip", StringComparison.Ordinal))
        {
            return ".zip";
        }

        if (n.EndsWith(".tar.gz", StringComparison.Ordinal) || n.EndsWith(".tgz", StringComparison.Ordinal))
        {
            return ".tar.gz";
        }

        return n.EndsWith(".tar", StringComparison.Ordinal) ? ".tar" : null;
    }

    public static bool IsTrue(string? v) =>
        v is not null && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("on", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase));
}

public static class PathRules
{
    private static readonly HashSet<string> JunkNames = new(StringComparer.OrdinalIgnoreCase) { ".DS_Store", "Thumbs.db", "desktop.ini" };

    /// <summary>
    /// Normalize a relative path from an upload. Return <c>null</c> for unwanted files (.DS_Store, __MACOSX).
    /// Throw an exception for a dangerous path (<c>..</c>, control characters, the reserved <c>__drop</c>).
    /// </summary>
    public static string? Sanitize(string raw)
    {
        var segments = raw.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        foreach (var s in segments)
        {
            if (s == "..")
            {
                throw new DropException(400, "The path \"{0}\" is not permitted (it contains ..).", raw);
            }

            if (s.Any(char.IsControl) || s.Length > 255)
            {
                throw new DropException(400, "The path \"{0}\" is not permitted.", raw);
            }
        }

        var clean = segments.Where(s => s != ".").ToArray();
        if (clean.Length == 0 || clean.Any(s => s.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase)) || JunkNames.Contains(clean[^1]))
        {
            return null;
        }

        if (clean[0].Equals("__drop", StringComparison.OrdinalIgnoreCase))
        {
            throw new DropException(400, "The path __drop is reserved.");
        }

        var result = string.Join('/', clean);
        if (result.Length > 1024)
        {
            throw new DropException(400, "The file path is too long.");
        }

        return result;
    }

    /// <summary>If all files are in one common folder (dist/…), remove the folder from the paths.</summary>
    public static void StripCommonRoot(UploadSet set)
    {
        if (set.Items.Count == 0 || set.Items.Any(i => !i.Path.Contains('/')))
        {
            return;
        }

        var first = set.Items[0].Path[..set.Items[0].Path.IndexOf('/')];
        if (set.Items.Any(i => !i.Path.StartsWith(first + "/", StringComparison.Ordinal)))
        {
            return;
        }

        for (var i = 0; i < set.Items.Count; i++)
        {
            set.Items[i] = set.Items[i] with { Path = set.Items[i].Path[(first.Length + 1)..] };
        }

        set.StrippedRoot = first;
        StripCommonRoot(set); // dist/build/… → also the next level
        set.StrippedRoot = first;
    }
}
