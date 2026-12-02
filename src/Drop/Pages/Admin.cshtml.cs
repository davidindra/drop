using Drop.Auth;
using Drop.Config;
using Drop.Data;
using Drop.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Drop.Pages;

/// <summary>The admin overview: users, artifacts, disk usage and the maintenance job.</summary>
public sealed class AdminModel(Store store, DropOptions options, Maintenance maintenance, ScheduledBackup backup) : PageModel
{
    public IReadOnlyList<Store.UserStats> Users { get; private set; } = [];
    public Store.Totals Totals { get; private set; } = new();
    public IReadOnlyList<ArtifactRow> Largest { get; private set; } = [];
    public IReadOnlyList<Store.ViewedArtifact> MostViewed { get; private set; } = [];
    public IReadOnlyList<Store.AuditEntry> Recent { get; private set; } = [];
    public long BlobBytes { get; private set; }
    public long ThumbBytes { get; private set; }
    public long DbBytes { get; private set; }
    public Maintenance Maintenance => maintenance;
    public ScheduledBackup Backup => backup;
    public DropOptions Options => options;

    public async Task<IActionResult> OnGetAsync()
    {
        if (CurrentUser.From(User) is not { IsAdmin: true })
        {
            return NotFound();
        }

        Users = await store.UserStatsAsync();
        Totals = await store.TotalsAsync();
        Largest = (await store.ListArtifactsAsync(null, null)).OrderByDescending(a => a.TotalSize ?? 0).Take(10).ToList();
        MostViewed = await store.MostViewedAsync();
        Recent = await store.ListAuditAsync(null, null, null, 8);
        BlobBytes = DirectorySize(Path.Combine(options.DataDir, "blobs"));
        ThumbBytes = DirectorySize(Path.Combine(options.DataDir, "thumbs"));
        DbBytes = Directory.EnumerateFiles(options.DataDir, "drop.db*").Sum(f => new FileInfo(f).Length);
        return Page();
    }

    public async Task<IActionResult> OnPostMaintenanceAsync()
    {
        if (CurrentUser.From(User) is not { IsAdmin: true } me)
        {
            return NotFound();
        }

        var r = await maintenance.RunAsync(HttpContext.RequestAborted);
        await store.AuditAsync(me.Id, "maintenance.run", null, $"{r.PurgedArtifacts} artifacts, {r.DeletedBlobs} blobs");
        return Redirect($"/admin?purged={r.PurgedArtifacts}&blobs={r.DeletedBlobs}&bytes={r.FreedBytes}");
    }

    private static long DirectorySize(string dir) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;
}
