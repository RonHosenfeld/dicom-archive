using System.IO.Compression;
using DicomArchive.Server.Data;
using DicomArchive.Server.Services;
using FellowOakDicom;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Endpoints;

public static class StudyEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/studies", ListStudies);
        app.MapGet("/api/studies/{studyUid}", GetStudy);
        app.MapGet("/api/studies/{studyUid}/series", GetStudySeries);
        app.MapGet("/api/series/{seriesUid}/instances", GetSeriesInstances);
        app.MapGet("/api/instances/{instanceUid}", GetInstance);
        app.MapGet("/api/instances/{instanceUid}/file", DownloadInstance);
        app.MapGet("/api/studies/{studyUid}/download", DownloadStudy);
        app.MapGet("/api/stats", GetStats);
        app.MapGet("/api/identity-conflicts", ListIdentityConflicts);
        app.MapPost("/api/identity-conflicts/{id:int}/resolve", ResolveIdentityConflict);
    }

    static async Task<IResult> ListStudies(
        ArchiveDbContext db,
        string? search = null, string? modality = null,
        string? date_from = null, string? date_to = null,
        int limit = 100, int offset = 0)
    {
        var q = db.Exams
            .Include(e => e.Patient)
            .Include(e => e.SeriesList).ThenInclude(s => s.Instances)
            .AsQueryable();

        if (!string.IsNullOrEmpty(search))
        {
            var pattern = $"%{search}%";
            q = q.Where(e =>
                EF.Functions.ILike(e.Patient.PatientId, pattern) ||
                (e.Patient.Name != null && EF.Functions.ILike(e.Patient.Name, pattern)) ||
                (e.Accession != null && EF.Functions.ILike(e.Accession, pattern)) ||
                (e.Description != null && EF.Functions.ILike(e.Description, pattern))
            );
        }
        if (!string.IsNullOrEmpty(modality))
        {
            var m = modality.ToUpper();
            q = q.Where(e => e.Modalities.Contains(m) || e.Modality == m);
        }
        if (DateOnly.TryParse(date_from, out var df))
            q = q.Where(e => e.StudyDate >= df);
        if (DateOnly.TryParse(date_to, out var dt))
            q = q.Where(e => e.StudyDate <= dt);

        var results = await q
            .OrderByDescending(e => e.StudyDate)
            .ThenByDescending(e => e.Id)
            .Skip(offset).Take(limit)
            .Select(e => new StudySummary(
                e.Id, e.StudyUid, e.StudyDate, e.Accession,
                e.Description, e.Modality,
                e.Patient.PatientId, e.Patient.Name, e.Patient.BirthDate,
                e.SeriesList.Count,
                e.SeriesList.Sum(s => s.Instances.Count),
                e.Modalities, e.Patient.Issuer, e.Patient.IdMissing,
                e.SeriesList.Sum(s => s.Instances.Count(i => i.Status == "purged")),
                e.LegalHold
            ))
            .ToListAsync();

        return Results.Ok(results);
    }

    static async Task<IResult> GetStudy(ArchiveDbContext db, string studyUid)
    {
        var exam = await db.Exams
            .Include(e => e.Patient)
            .Where(e => e.StudyUid == studyUid)
            .Select(e => new {
                e.Id, e.StudyUid, e.StudyDate, e.StudyTime, e.Accession,
                e.Description, e.Modality, e.ReferringPhysician,
                Patient = new { e.Patient.PatientId, e.Patient.Name, e.Patient.BirthDate, e.Patient.Sex },
                e.LegalHold, e.LegalHoldReason, e.LegalHoldAt,
            })
            .FirstOrDefaultAsync();
        if (exam is null) return Results.NotFound();

        // Where the study's files are: one row per (location, receiving agent, status).
        var storage = await db.Instances.AsNoTracking()
            .Where(i => i.Series.Exam.StudyUid == studyUid)
            .GroupBy(i => new { i.StorageLocationId, i.ReceivingAe, i.Status, Volume = i.BlobKey.StartsWith(StorageVolumeRegistry.Scheme) })
            .Select(g => new { g.Key.StorageLocationId, g.Key.ReceivingAe, g.Key.Status, g.Key.Volume,
                               Instances = g.Count(), Bytes = g.Sum(i => i.SizeBytes ?? 0), PurgedAt = g.Max(i => i.PurgedAt) })
            .ToListAsync();
        var names = await db.StorageLocations.AsNoTracking().ToDictionaryAsync(l => l.Id, l => new { l.Name, l.Role, l.IsDefault });
        var defaultLoc = names.FirstOrDefault(n => n.Value.IsDefault);
        return Results.Ok(new
        {
            exam.Id, exam.StudyUid, exam.StudyDate, exam.StudyTime, exam.Accession, exam.Description, exam.Modality,
            exam.ReferringPhysician, exam.Patient, exam.LegalHold, exam.LegalHoldReason, exam.LegalHoldAt,
            Storage = storage.Select(s =>
            {
                var id = s.StorageLocationId ?? (s.Volume ? null : defaultLoc.Key);
                var n = id is int i && names.TryGetValue(i, out var v) ? v : null;
                return new
                {
                    LocationId = id, Location = s.Volume ? "import volume" : n?.Name, Role = s.Volume ? "import" : n?.Role,
                    s.ReceivingAe, s.Status, s.Instances, s.Bytes, s.PurgedAt,
                };
            }),
        });
    }

    static async Task<IResult> GetStudySeries(ArchiveDbContext db, string studyUid)
    {
        var series = await db.Series
            .Include(s => s.Instances)
            .Where(s => s.Exam.StudyUid == studyUid)
            .OrderBy(s => s.SeriesNumber)
            .Select(s => new {
                s.Id, s.SeriesUid, s.SeriesNumber, s.SeriesDate,
                s.BodyPart, s.Description, s.Laterality, s.ViewPosition,
                InstanceCount = s.Instances.Count,
                PurgedCount = s.Instances.Count(i => i.Status == "purged"),
            })
            .ToListAsync();
        return Results.Ok(series);
    }

    static async Task<IResult> GetSeriesInstances(ArchiveDbContext db, string seriesUid)
    {
        var instances = await db.Instances
            .Where(i => i.Series.SeriesUid == seriesUid)
            .OrderBy(i => i.InstanceNumber)
            .ToListAsync();
        return Results.Ok(instances);
    }

    static async Task<IResult> GetInstance(ArchiveDbContext db, string instanceUid)
    {
        var inst = await db.Instances
            .Include(i => i.Series).ThenInclude(s => s.Exam)
                .ThenInclude(e => e.Patient)
            .FirstOrDefaultAsync(i => i.InstanceUid == instanceUid);
        return inst is null ? Results.NotFound() : Results.Ok(inst);
    }

    static async Task<IResult> DownloadInstance(
        ArchiveDbContext db,
        DicomArchive.Server.Services.StorageService storage,
        ILogger<Program> logger,
        string instanceUid,
        CancellationToken ct)
    {
        var inst = await db.Instances.AsNoTracking().FirstOrDefaultAsync(i => i.InstanceUid == instanceUid, ct);
        if (inst is null) return Results.NotFound();
        if (DicomBlobResults.Unavailable(inst) is { } gone) return gone;
        return await DicomBlobResults.FileAsync(storage, logger, inst.Blob(), $"{instanceUid}.dcm", ct);
    }

    /// <summary>
    /// Unresolved patient-identity inconsistencies (DOB/sex mismatch, a study claimed by
    /// two patients). Patients listed here must not be used for automatic prior routing
    /// until a person has reviewed and resolved the conflict.
    /// </summary>
    static async Task<IResult> ListIdentityConflicts(ArchiveDbContext db, bool include_resolved = false, int limit = 200)
    {
        var rows = await db.IdentityConflicts
            .Where(c => include_resolved || !c.Resolved)
            .OrderByDescending(c => c.DetectedAt)
            .Take(Math.Min(limit, 1000))
            .Select(c => new {
                c.Id, c.Field, c.ExistingValue, c.IncomingValue, c.StudyUid, c.InstanceUid,
                c.SendingAe, c.DetectedAt, c.Resolved,
                PatientId     = c.Patient != null ? c.Patient.PatientId : null,
                PatientIssuer = c.Patient != null ? c.Patient.Issuer : null,
                PatientName   = c.Patient != null ? c.Patient.Name : null,
            })
            .ToListAsync();
        return Results.Ok(rows);
    }

    static async Task<IResult> ResolveIdentityConflict(ArchiveDbContext db, int id)
    {
        var n = await db.IdentityConflicts.Where(c => c.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Resolved, true));
        return n == 0 ? Results.NotFound() : Results.Ok(new { ok = true });
    }

    static async Task DownloadStudy(
        HttpContext httpContext,
        ArchiveDbContext db,
        StorageService storage,
        string studyUid,
        bool anonymize = false)
    {
        // Only instances whose bytes are confirmed in storage (pending/failed rows have no blob).
        var seriesList = await db.Series
            .AsNoTracking()
            .Include(s => s.Instances.Where(i => i.Status == "stored"))
            .Where(s => s.Exam.StudyUid == studyUid && s.Instances.Any(i => i.Status == "stored"))
            .OrderBy(s => s.SeriesNumber)
            .ToListAsync();

        var allInstances = seriesList.SelectMany(s => s.Instances).ToList();
        if (allInstances.Count == 0)
        {
            httpContext.Response.StatusCode = 404;
            return;
        }

        // Allow sync IO for this request only — ZipArchive.Dispose writes the
        // central directory synchronously and there is no async ZipArchive API.
        // This lets us stream directly to the response instead of buffering the
        // entire ZIP in memory, which matters for large exams (100MB+).
        var syncIoFeature = httpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>();
        if (syncIoFeature is not null)
            syncIoFeature.AllowSynchronousIO = true;

        httpContext.Response.ContentType = "application/zip";
        httpContext.Response.Headers["Content-Disposition"] =
            $"attachment; filename=\"{studyUid}.zip\"";

        // Stream the ZIP directly to the response body so the browser receives
        // bytes immediately and large exams don't consume server memory.
        using var zip = new ZipArchive(httpContext.Response.Body, ZipArchiveMode.Create, leaveOpen: true);

        var seriesIndex = 0;
        foreach (var series in seriesList)
        {
            seriesIndex++;
            var seriesFolder = $"Series_{seriesIndex:D3}";
            if (!string.IsNullOrWhiteSpace(series.Description))
                seriesFolder += $"_{SanitizeFileName(series.Description)}";

            var instanceIndex = 0;
            foreach (var instance in series.Instances.OrderBy(i => i.InstanceNumber))
            {
                instanceIndex++;
                var entryName = $"{seriesFolder}/IMG_{instanceIndex:D3}.dcm";
                var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                await using var entryStream = entry.Open();

                if (anonymize)
                {
                    // Header-only edit: pixel data is read on demand from the blob while writing.
                    using var blob = await storage.GetLocalFileAsync(instance.Blob());
                    var dcmFile = await DicomFile.OpenAsync(blob.Path, FellowOakDicom.FileReadOption.ReadLargeOnDemand);
                    AnonymizationService.Anonymize(dcmFile.Dataset);
                    var anonPath = Path.Combine(Path.GetTempPath(), $"dcm_anon_{Guid.NewGuid():N}.dcm");
                    try
                    {
                        await dcmFile.SaveAsync(anonPath);
                        await using var anon = File.OpenRead(anonPath);
                        await anon.CopyToAsync(entryStream);
                    }
                    finally
                    {
                        try { File.Delete(anonPath); } catch { /* best effort */ }
                    }
                }
                else
                {
                    // Stream straight from storage, adding the Part 10 preamble to legacy blobs.
                    var (raw, length) = await storage.OpenReadAsync(instance.Blob(), httpContext.RequestAborted);
                    var (stream, _) = await DicomPart10.NormaliseAsync(raw, length, httpContext.RequestAborted);
                    await using (stream)
                        await stream.CopyToAsync(entryStream, httpContext.RequestAborted);
                }
            }
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    }

    static async Task<IResult> GetStats(ArchiveDbContext db)
    {
        var stats = new StatsResult(
            TotalPatients    : await db.Patients.LongCountAsync(),
            TotalStudies     : await db.Exams.LongCountAsync(),
            TotalSeries      : await db.Series.LongCountAsync(),
            TotalInstances   : await db.Instances.LongCountAsync(),
            TotalBytes       : await db.Instances.SumAsync(i => i.SizeBytes ?? 0),
            RoutesOk         : await db.RoutingLog.LongCountAsync(r => r.Status == "success"),
            RoutesFailed     : await db.RoutingLog.LongCountAsync(r => r.Status == "failed" || r.Status == "dead"),
            RoutesQueued     : await db.RoutingLog.LongCountAsync(r => r.Status == "queued"),
            RemotePublished  : await db.RemoteRoutingLog.LongCountAsync(r => r.Status == "published"),
            RemoteClaimed    : await db.RemoteRoutingLog.LongCountAsync(r => r.Status == "claimed"),
            RemoteDelivered  : await db.RemoteRoutingLog.LongCountAsync(r => r.Status == "delivered")
        );
        return Results.Ok(stats);
    }
}
