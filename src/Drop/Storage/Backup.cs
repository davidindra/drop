using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using Dapper;
using Drop.Config;
using Microsoft.Data.Sqlite;

namespace Drop.Storage;

/// <summary>The result of one backup.</summary>
public sealed record BackupResult(string Path, long Bytes, int Blobs, DateTimeOffset CreatedAt);

/// <summary>
/// Makes a backup of the data directory as one .tar.gz file and restores it.
/// The archive contains a consistent copy of the database (VACUUM INTO), the blobs that the copy uses
/// and the Data Protection keys. The keys are necessary, else the cookies and the tokens of the grants become invalid.
/// The previews are not in the archive, because drop makes them again when necessary.
/// </summary>
public static class Backup
{
    private const string DbEntry = "drop.db";

    /// <summary>Make a backup of <paramref name="dataDir"/> into the file <paramref name="target"/>.</summary>
    public static async Task<BackupResult> CreateAsync(string dataDir, string target, CancellationToken ct = default)
    {
        var dbPath = Path.Combine(dataDir, DbEntry);
        if (!File.Exists(dbPath))
        {
            throw new InvalidOperationException($"The database {dbPath} does not exist. Set DROP_DATA to the data directory.");
        }

        target = Path.GetFullPath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var snapshot = Path.Combine(Path.GetDirectoryName(target)!, $".drop-backup-{Guid.NewGuid():N}.db");
        var partial = target + ".partial";
        try
        {
            // VACUUM INTO makes a consistent copy while the application continues to write.
            await using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await c.OpenAsync(ct);
                await c.ExecuteAsync("PRAGMA busy_timeout = 30000;");
                await c.ExecuteAsync("VACUUM INTO @snapshot", new { snapshot });
            }

            // Use the blob list of the copy: the blobs that it does not use are not necessary.
            List<string> used;
            await using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                used = (await c.QueryAsync<string>("SELECT DISTINCT blob_sha256 FROM files")).AsList();
            }

            var blobs = 0;
            await using (var file = File.Create(partial))
            await using (var gz = new GZipStream(file, CompressionLevel.Fastest))
            await using (var tar = new TarWriter(gz, TarEntryFormat.Pax))
            {
                await tar.WriteEntryAsync(snapshot, DbEntry, ct);
                var keys = Path.Combine(dataDir, "keys");
                if (Directory.Exists(keys))
                {
                    foreach (var key in Directory.EnumerateFiles(keys))
                    {
                        await tar.WriteEntryAsync(key, "keys/" + Path.GetFileName(key), ct);
                    }
                }

                foreach (var sha in used)
                {
                    var path = Path.Combine(dataDir, "blobs", sha[..2], sha[2..4], sha);
                    if (!File.Exists(path))
                    {
                        // A missing blob is a problem of the data, not of the backup. Continue, but tell it.
                        Console.Error.WriteLine($"Warning: the blob {sha} is missing in the data directory.");
                        continue;
                    }

                    await tar.WriteEntryAsync(path, $"blobs/{sha[..2]}/{sha[2..4]}/{sha}", ct);
                    blobs++;
                }
            }

            File.Move(partial, target, overwrite: true);
            return new BackupResult(target, new FileInfo(target).Length, blobs, DateTimeOffset.UtcNow);
        }
        finally
        {
            BlobStore.TryDelete(snapshot);
            BlobStore.TryDelete(partial);
        }
    }

    /// <summary>
    /// Restore a backup into <paramref name="dataDir"/>. Stop the application before the restore.
    /// If the directory has a database, the restore replaces it only if <paramref name="force"/> is true.
    /// </summary>
    public static async Task<int> RestoreAsync(string archive, string dataDir, bool force, CancellationToken ct = default)
    {
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, DbEntry);
        if (File.Exists(dbPath) && !force)
        {
            throw new InvalidOperationException($"The database {dbPath} exists. Stop drop and use --force to replace the data.");
        }

        // Extract into a temporary directory first. Thus a bad archive does not change the data.
        var staging = Path.Combine(dataDir, $"restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var count = 0;
            await using (var file = File.OpenRead(archive))
            await using (var gz = new GZipStream(file, CompressionMode.Decompress))
            await using (var tar = new TarReader(gz))
            {
                while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
                {
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    {
                        continue;
                    }

                    if (!IsPermittedEntry(entry.Name))
                    {
                        throw new InvalidOperationException($"The archive contains the unexpected entry \"{entry.Name}\". It is not a drop backup.");
                    }

                    var dest = Path.Combine(staging, entry.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await entry.ExtractToFileAsync(dest, overwrite: true, ct);
                    count++;
                }
            }

            var newDb = Path.Combine(staging, DbEntry);
            if (!File.Exists(newDb))
            {
                throw new InvalidOperationException("The archive does not contain drop.db. It is not a drop backup.");
            }

            await using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = newDb, Pooling = false }.ToString()))
            {
                var check = await c.ExecuteScalarAsync<string>("PRAGMA integrity_check");
                if (check != "ok")
                {
                    throw new InvalidOperationException($"The database in the archive is damaged: {check}");
                }
            }

            // Replace the database and the keys. Keep the blobs that are in the directory: they have names
            // from their content, thus they do not conflict. The maintenance job removes the unused blobs.
            foreach (var old in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            {
                BlobStore.TryDelete(old);
            }

            File.Move(newDb, dbPath);
            var keys = Path.Combine(dataDir, "keys");
            if (Directory.Exists(Path.Combine(staging, "keys")))
            {
                if (Directory.Exists(keys))
                {
                    Directory.Delete(keys, recursive: true);
                }

                Directory.Move(Path.Combine(staging, "keys"), keys);
            }

            var stagedBlobs = Path.Combine(staging, "blobs");
            if (Directory.Exists(stagedBlobs))
            {
                foreach (var blob in Directory.EnumerateFiles(stagedBlobs, "*", SearchOption.AllDirectories))
                {
                    var dest = Path.Combine(dataDir, "blobs", Path.GetRelativePath(stagedBlobs, blob));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Move(blob, dest, overwrite: true);
                }
            }

            return count;
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>Only the entries that <see cref="CreateAsync"/> writes. This also stops paths outside the data directory.</summary>
    private static bool IsPermittedEntry(string name)
    {
        var parts = name.Split('/');
        static bool Plain(string p) => p.Length > 0 && p.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.') && p != "." && p != "..";
        return parts switch
        {
            [DbEntry] => true,
            ["keys", var k] => Plain(k),
            ["blobs", var a, var b, var sha] => a.Length == 2 && b.Length == 2 && sha.All(char.IsAsciiHexDigitLower) && sha.StartsWith(a + b, StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>The file name of a scheduled backup, for example drop-backup-20260101-030000.tar.gz.</summary>
    public static string FileName(DateTimeOffset time) =>
        "drop-backup-" + time.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".tar.gz";
}

/// <summary>
/// Makes a backup into <see cref="DropOptions.BackupDir"/> at regular intervals and keeps the newest
/// <see cref="DropOptions.BackupKeep"/> files. It does nothing if DROP_BACKUP_DIR is not set.
/// </summary>
public sealed class ScheduledBackup(DropOptions options, ILogger<ScheduledBackup> logger) : BackgroundService
{
    public BackupResult? Last { get; private set; }
    public string? LastError { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.BackupDir is not { } dir)
        {
            return;
        }

        Last = LatestExisting(dir);
        while (!stoppingToken.IsCancellationRequested)
        {
            // Wait until the interval after the last backup. Thus a restart does not make a new backup each time.
            var due = (Last?.CreatedAt ?? DateTimeOffset.MinValue) + options.BackupInterval - DateTimeOffset.UtcNow;
            await Task.Delay(due > TimeSpan.FromMinutes(5) ? due : TimeSpan.FromMinutes(5), stoppingToken);
            try
            {
                var target = Path.Combine(dir, Backup.FileName(DateTimeOffset.UtcNow));
                Last = await Backup.CreateAsync(options.DataDir, target, stoppingToken);
                LastError = null;
                logger.LogInformation("Backup {Path}: {Bytes} bytes, {Blobs} blobs", Last.Path, Last.Bytes, Last.Blobs);
                foreach (var old in Directory.EnumerateFiles(dir, "drop-backup-*.tar.gz").Order(StringComparer.Ordinal).SkipLast(options.BackupKeep))
                {
                    BlobStore.TryDelete(old);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LastError = e.Message;
                logger.LogError(e, "The backup failed");
                // Try again after one hour, not immediately.
                Last = new BackupResult("", 0, 0, DateTimeOffset.UtcNow - options.BackupInterval + TimeSpan.FromHours(1));
            }
        }
    }

    private static BackupResult? LatestExisting(string dir)
    {
        if (!Directory.Exists(dir) || Directory.EnumerateFiles(dir, "drop-backup-*.tar.gz").Order(StringComparer.Ordinal).LastOrDefault() is not { } path)
        {
            return null;
        }

        var info = new FileInfo(path);
        return new BackupResult(path, info.Length, 0, info.LastWriteTimeUtc);
    }
}
