using DicomArchive.Server.Data;
using DicomArchive.Server.Services;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Endpoints;

/// <summary>
/// Minimal WADO-RS endpoints — enough for OHIF Viewer compatibility.
/// </summary>
public static class WadoEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet(
            "/wado/studies/{studyUid}/series/{seriesUid}/instances/{instanceUid}",
            RetrieveInstance);

        app.MapGet(
            "/wado/studies/{studyUid}/series/{seriesUid}/instances/{instanceUid}/metadata",
            Metadata);
    }

    static async Task<IResult> RetrieveInstance(
        HttpContext ctx, ArchiveDbContext db, StorageService storage, ILogger<Program> logger,
        string studyUid, string seriesUid, string instanceUid, CancellationToken ct)
    {
        var inst = await db.Instances.AsNoTracking()
            .FirstOrDefaultAsync(i => i.InstanceUid == instanceUid && i.Status == "stored", ct);
        if (inst is null) return Results.NotFound();

        // Streamed: memory use is constant regardless of object size (DBT can be GBs).
        return await DicomBlobResults.MultipartAsync(ctx, storage, logger, inst.BlobKey, ct);
    }

    static async Task<IResult> Metadata(
        ArchiveDbContext db,
        string studyUid, string seriesUid, string instanceUid)
    {
        var inst = await db.Instances
            .Include(i => i.Series).ThenInclude(s => s.Exam)
                .ThenInclude(e => e.Patient)
            .FirstOrDefaultAsync(i => i.InstanceUid == instanceUid);

        return inst is null ? Results.NotFound() : Results.Ok(inst);
    }
}
