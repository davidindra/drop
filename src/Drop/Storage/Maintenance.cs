using Dapper;
using Drop.Config;
using Drop.Data;

namespace Drop.Storage;

/// <summary>The result of one maintenance run.</summary>
public sealed record MaintenanceResult(int PurgedArtifacts, int DeletedBlobs, long FreedBytes, int DeletedTempFiles);

/// <summary>
/// Removes data that nobody can use any more. A delete in the user interface only marks an artifact;
/// this job removes it after <see cref="DropOptions.PurgeAfter"/>. Then it removes the blobs and
/// the previews that no file uses, and old temporary files.
/// </summary>
public sealed class Maintenance(Db db, DropOptions options, ILogger<Maintenance> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    // A blob is written before its database rows. Keep new blobs, else a running upload loses them.
    private static readonly TimeSpan BlobGrace = TimeSpan.FromHours(1);
    private static readonly TimeSpan TempGrace = TimeSpan.FromDays(1);
    private static readonly SemaphoreSlim Running = new(1, 1);

    public DateTimeOffset? LastRun { get; private set; }
    public MaintenanceResult? LastResult { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Do not slow down the start of the application.
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "The maintenance run failed");
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }

    public async Task<MaintenanceResult> RunAsync(CancellationToken ct = default)
    {
        await Running.WaitAsync(ct);
        try
        {
            var purged = await PurgeArtifactsAsync();
            var (blobCount, freed) = DeleteUnusedBlobs(await UsedBlobsAsync(), ct);
            var temp = DeleteOldTempFiles();
            var result = new MaintenanceResult(purged, blobCount, freed, temp);
            LastRun = DateTimeOffset.UtcNow;
            LastResult = result;
            if (purged + blobCount + temp > 0)
            {
                logger.LogInformation("Maintenance: purged {Artifacts} artifacts, deleted {Blobs} blobs ({Bytes} bytes) and {Temp} temporary files",
                    purged, blobCount, freed, temp);
            }

            return result;
        }
        finally
        {
            Running.Release();
        }
    }

    private async Task<int> PurgeArtifactsAsync()
    {
        var limit = Clock.Now() - (long)options.PurgeAfter.TotalMilliseconds;
        await using var c = await db.OpenAsync();
        var ids = (await c.QueryAsync<string>(
            "SELECT id FROM artifacts WHERE (deleted_at IS NOT NULL AND deleted_at < @limit) OR (expires_at IS NOT NULL AND expires_at < @limit)",
            new { limit })).AsList();
        foreach (var id in ids)
        {
            await using var tx = await c.BeginTransactionAsync();
            await c.ExecuteAsync("DELETE FROM files WHERE version_id IN (SELECT id FROM versions WHERE artifact_id = @id)", new { id }, tx);
            await c.ExecuteAsync("UPDATE artifacts SET current_version_id = NULL WHERE id = @id", new { id }, tx);
            await c.ExecuteAsync("DELETE FROM versions WHERE artifact_id = @id", new { id }, tx);
            // Other tables with an artifact_id use ON DELETE CASCADE.
            await c.ExecuteAsync("DELETE FROM artifacts WHERE id = @id", new { id }, tx);
            await tx.CommitAsync();
        }

        return ids.Count;
    }

    private async Task<HashSet<string>> UsedBlobsAsync()
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<string>("SELECT DISTINCT blob_sha256 FROM files")).ToHashSet(StringComparer.Ordinal);
    }

    private (int Count, long Bytes) DeleteUnusedBlobs(HashSet<string> used, CancellationToken ct)
    {
        var root = Path.Combine(options.DataDir, "blobs");
        var thumbs = Path.Combine(options.DataDir, "thumbs");
        var count = 0;
        long bytes = 0;
        if (!Directory.Exists(root))
        {
            return (0, 0);
        }

        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var sha = Path.GetFileName(path);
            var info = new FileInfo(path);
            if (used.Contains(sha) || DateTime.UtcNow - info.LastWriteTimeUtc < BlobGrace)
            {
                continue;
            }

            bytes += info.Length;
            BlobStore.TryDelete(path);
            count++;
            var thumbDir = Path.Combine(thumbs, sha[..Math.Min(2, sha.Length)]);
            if (Directory.Exists(thumbDir))
            {
                foreach (var thumb in Directory.EnumerateFiles(thumbDir, sha + "-*"))
                {
                    BlobStore.TryDelete(thumb);
                }
            }
        }

        return (count, bytes);
    }

    private int DeleteOldTempFiles()
    {
        var dir = Path.Combine(options.DataDir, "tmp");
        if (!Directory.Exists(dir))
        {
            return 0;
        }

        var count = 0;
        foreach (var path in Directory.EnumerateFiles(dir))
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TempGrace)
            {
                BlobStore.TryDelete(path);
                count++;
            }
        }

        return count;
    }
}
