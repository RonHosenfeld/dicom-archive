using System.Text.RegularExpressions;
using DicomArchive.Server.Data;
using DicomArchive.Server.Services;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Endpoints;

/// <summary>
/// Bulk catalog of pre-existing DICOM trees, in place.
///
///   POST /api/storage-volumes          register a read-only directory (must be under IMPORT_ALLOWED_ROOTS)
///   POST /api/import-jobs              crawl a volume (or a sub-path) — no copy, no routing
///   GET  /api/import-jobs/{id}         progress, rate, outcome counts
///   POST /api/import-jobs/{id}/pause | resume | cancel
///   GET  /api/import-jobs/{id}/files?status=failed   per-file outcomes
/// </summary>
public static partial class ImportEndpoints
{
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex VolumeNameRegex();

    public static void Map(WebApplication app)
    {
        app.MapGet ("/api/storage-volumes", ListVolumes);
        app.MapPost("/api/storage-volumes", CreateVolume);
        app.MapGet ("/api/import-jobs", ListJobs);
        app.MapPost("/api/import-jobs", CreateJob);
        app.MapGet ("/api/import-jobs/{id:int}", GetJob);
        app.MapPost("/api/import-jobs/{id:int}/pause",  (ArchiveDbContext db, int id) => SetStatus(db, id, "paused",    ["queued", "running"]));
        app.MapPost("/api/import-jobs/{id:int}/resume", (ArchiveDbContext db, int id) => SetStatus(db, id, "queued",    ["paused", "failed", "cancelled", "completed"]));
        app.MapPost("/api/import-jobs/{id:int}/cancel", (ArchiveDbContext db, int id) => SetStatus(db, id, "cancelled", ["queued", "running", "paused"]));
        app.MapGet ("/api/import-jobs/{id:int}/files", ListFiles);
    }

    public record VolumeIn(string Name, string RootPath, string? Description);
    public record JobIn(string Volume, string? SubPath, string? DefaultIssuer, bool ComputeSha256 = false, int Workers = 8);

    static async Task<IResult> ListVolumes(ArchiveDbContext db) =>
        Results.Ok(await db.StorageVolumes.AsNoTracking().OrderBy(v => v.Name).ToListAsync());

    static async Task<IResult> CreateVolume(ArchiveDbContext db, StorageVolumeRegistry registry,
        IConfiguration config, VolumeIn body)
    {
        if (!VolumeNameRegex().IsMatch(body.Name ?? ""))
            return Results.BadRequest(new { error = "name must be 1-64 characters: letters, digits, '-' or '_'" });

        // The API is not authenticated: only directories an administrator has explicitly
        // allowed (server configuration) can be exposed through the archive.
        var allowed = (config["IMPORT_ALLOWED_ROOTS"] ?? "")
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .ToList();
        if (allowed.Count == 0)
            return Results.BadRequest(new { error = "Bulk import is disabled: set IMPORT_ALLOWED_ROOTS on the server" });

        if (string.IsNullOrWhiteSpace(body.RootPath) || !Path.IsPathFullyQualified(body.RootPath))
            return Results.BadRequest(new { error = "root_path must be an absolute path" });
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(body.RootPath));
        if (!allowed.Any(a => root == a || root.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            return Results.BadRequest(new { error = $"root_path must be inside one of IMPORT_ALLOWED_ROOTS ({string.Join(", ", allowed)})" });
        if (!Directory.Exists(root))
            return Results.BadRequest(new { error = $"Directory not found or not readable by the server: {root}" });

        if (await db.StorageVolumes.AnyAsync(v => v.Name == body.Name))
            return Results.Conflict(new { error = $"Volume '{body.Name}' already exists" });

        var volume = new StorageVolume { Name = body.Name!, RootPath = root, Description = body.Description, CreatedAt = DateTime.UtcNow };
        db.StorageVolumes.Add(volume);
        await db.SaveChangesAsync();
        registry.Reload();
        return Results.Created($"/api/storage-volumes/{volume.Id}", volume);
    }

    static async Task<IResult> CreateJob(ArchiveDbContext db, JobIn body)
    {
        var volume = await db.StorageVolumes.FirstOrDefaultAsync(v => v.Name == body.Volume);
        if (volume is null) return Results.NotFound(new { error = $"Volume '{body.Volume}' not found" });

        var sub = (body.SubPath ?? "").Replace('\\', '/').Trim('/');
        var start = Path.GetFullPath(Path.Combine(volume.RootPath, sub));
        if (!start.StartsWith(Path.GetFullPath(volume.RootPath), StringComparison.Ordinal))
            return Results.BadRequest(new { error = "sub_path escapes the volume root" });
        if (!Directory.Exists(start))
            return Results.BadRequest(new { error = $"sub_path not found: {sub}" });

        var job = new ImportJob
        {
            VolumeId      = volume.Id,
            SubPath       = sub,
            DefaultIssuer = body.DefaultIssuer?.Trim() ?? "",
            ComputeSha256 = body.ComputeSha256,
            Workers       = Math.Clamp(body.Workers, 1, 64),
            Status        = "queued",
            CreatedAt     = DateTime.UtcNow,
        };
        db.ImportJobs.Add(job);
        await db.SaveChangesAsync();
        return Results.Created($"/api/import-jobs/{job.Id}", Shape(job, volume.Name));
    }

    static async Task<IResult> ListJobs(ArchiveDbContext db, int limit = 50)
    {
        var jobs = await db.ImportJobs.AsNoTracking().Include(j => j.Volume)
            .OrderByDescending(j => j.Id).Take(Math.Min(limit, 500)).ToListAsync();
        return Results.Ok(jobs.Select(j => Shape(j, j.Volume.Name)));
    }

    static async Task<IResult> GetJob(ArchiveDbContext db, int id)
    {
        var job = await db.ImportJobs.AsNoTracking().Include(j => j.Volume).FirstOrDefaultAsync(j => j.Id == id);
        return job is null ? Results.NotFound() : Results.Ok(Shape(job, job.Volume.Name));
    }

    static async Task<IResult> SetStatus(ArchiveDbContext db, int id, string status, string[] from)
    {
        var n = await db.ImportJobs.Where(j => j.Id == id && from.Contains(j.Status))
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, status).SetProperty(j => j.UpdatedAt, DateTime.UtcNow));
        if (n == 0)
        {
            var current = await db.ImportJobs.Where(j => j.Id == id).Select(j => j.Status).FirstOrDefaultAsync();
            return current is null
                ? Results.NotFound()
                : Results.Conflict(new { error = $"Job is '{current}'; cannot change to '{status}'" });
        }
        return Results.Ok(new { ok = true, status });
    }

    static async Task<IResult> ListFiles(ArchiveDbContext db, int id, string? status = null, int limit = 200, long after_id = 0)
    {
        var q = db.ImportFiles.AsNoTracking().Where(f => f.JobId == id && f.Id > after_id);
        if (!string.IsNullOrEmpty(status)) q = q.Where(f => f.Status == status);
        var rows = await q.OrderBy(f => f.Id).Take(Math.Min(limit, 5000))
            .Select(f => new { f.Id, f.RelPath, f.SizeBytes, f.Status, f.InstanceUid, f.Error, f.ProcessedAt })
            .ToListAsync();
        return Results.Ok(rows);
    }

    private static object Shape(ImportJob j, string volumeName)
    {
        var processed = j.FilesIndexed + j.FilesDuplicate + j.FilesNotDicom + j.FilesFailed;
        var end = j.FinishedAt ?? (j.Status == "running" ? DateTime.UtcNow : j.UpdatedAt);
        var seconds = j.StartedAt is { } s && end is { } e ? Math.Max((e - s).TotalSeconds, 1) : (double?)null;
        return new
        {
            j.Id, Volume = volumeName, j.SubPath, j.DefaultIssuer, j.ComputeSha256, j.Workers, j.Status,
            j.FilesSeen, j.FilesSkipped, j.FilesIndexed, j.FilesDuplicate, j.FilesNotDicom, j.FilesFailed,
            j.BytesIndexed, FilesProcessed = processed,
            FilesPerSecond = seconds is { } sec ? Math.Round(processed / sec, 1) : (double?)null,
            j.CurrentPath, j.LastError, j.CreatedAt, j.StartedAt, j.FinishedAt, j.UpdatedAt,
        };
    }
}
