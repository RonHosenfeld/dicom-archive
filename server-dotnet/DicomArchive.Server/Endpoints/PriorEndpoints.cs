using DicomArchive.Server.Data;
using DicomArchive.Server.Services;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Endpoints;

/// <summary>
/// Prior routing visibility and control.
///   GET  /api/prior-requests                     what was (or was not) sent, and why
///   POST /api/prior-requests/{id}/retry          re-run selection (e.g. after resolving a conflict)
///   POST /api/studies/{studyUid}/route-priors    send priors for a study now, using a rule's settings
/// </summary>
public static class PriorEndpoints
{
    public record RoutePriorsIn(int RuleId);

    public static void Map(WebApplication app)
    {
        app.MapGet ("/api/prior-requests", List);
        app.MapPost("/api/prior-requests/{id:int}/retry", Retry);
        app.MapPost("/api/studies/{studyUid}/route-priors", RouteNow);
    }

    static async Task<IResult> List(ArchiveDbContext db, string? status = null, string? study_uid = null, int limit = 100)
    {
        var q = db.PriorRouteRequests.AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(status))    q = q.Where(r => r.Status == status);
        if (!string.IsNullOrEmpty(study_uid)) q = q.Where(r => r.TriggerStudyUid == study_uid);

        var rows = await q.OrderByDescending(r => r.Id).Take(Math.Min(limit, 500))
            .Select(r => new
            {
                r.Id, r.TriggerType, r.TriggerStudyUid, r.TriggerAccession, r.ReferenceDate,
                r.Status, r.PriorsSelected, r.InstancesQueued, r.Detail, r.CreatedAt, r.ProcessedAt,
                PatientId       = r.Patient != null ? r.Patient.PatientId : null,
                PatientIssuer   = r.Patient != null ? r.Patient.Issuer : null,
                RuleName        = r.Rule != null ? r.Rule.Name : null,
                DestinationName = r.Destination != null ? r.Destination.Name : null,
                Priors = r.Items.OrderBy(i => i.Rank).Select(i => new
                {
                    i.Rank, i.PriorStudyUid, i.PriorStudyDate, i.Description, i.Modalities,
                    i.Action, i.InstancesQueued, i.InstancesAlreadySent,
                }).ToList(),
            })
            .ToListAsync();
        return Results.Ok(rows);
    }

    static async Task<IResult> Retry(ArchiveDbContext db, RoutingQueueSignal signal, int id)
    {
        var req = await db.PriorRouteRequests.FirstOrDefaultAsync(r => r.Id == id);
        if (req is null) return Results.NotFound();
        if (req.Status is "pending" or "processing")
            return Results.Conflict(new { error = $"Request is already '{req.Status}'" });

        // Items are an audit of the previous attempt; already-queued sends are not duplicated
        // because selection skips instances queued, in flight or sent recently.
        await db.PriorRouteItems.Where(i => i.RequestId == id).ExecuteDeleteAsync();
        req.Status = "pending";
        req.Detail = null;
        req.PriorsSelected = 0;
        req.InstancesQueued = 0;
        await db.SaveChangesAsync();
        signal.Notify();
        return Results.Ok(new { ok = true });
    }

    static async Task<IResult> RouteNow(ArchiveDbContext db, RoutingQueueSignal signal, string studyUid, RoutePriorsIn body)
    {
        var exam = await db.Exams.AsNoTracking().FirstOrDefaultAsync(e => e.StudyUid == studyUid);
        if (exam is null) return Results.NotFound(new { error = "Study not found" });

        var rule = await db.RoutingRules.AsNoTracking()
            .Include(r => r.RuleDestinations)
            .FirstOrDefaultAsync(r => r.Id == body.RuleId);
        if (rule is null) return Results.NotFound(new { error = "Rule not found" });
        if (rule.PriorCount is not > 0)
            return Results.BadRequest(new { error = $"Rule '{rule.Name}' has no prior settings (prior_count)" });

        // Manual requests are never de-duplicated against earlier ones: the operator asked.
        var key = $"MANUAL:{studyUid}:{Guid.NewGuid():N}";
        foreach (var rd in rule.RuleDestinations)
        {
            db.PriorRouteRequests.Add(new PriorRouteRequest
            {
                TriggerType     = "manual",
                TriggerKey      = key,
                TriggerStudyUid = studyUid,
                TriggerAccession = exam.Accession,
                PatientId       = exam.PatientId,
                ReferenceDate   = exam.StudyDate ?? DateOnly.FromDateTime(DateTime.UtcNow),
                RuleId          = rule.Id,
                DestinationId   = rd.DestinationId,
                Status          = "pending",
                CreatedAt       = DateTime.UtcNow,
            });
        }
        await db.SaveChangesAsync();
        signal.Notify();
        return Results.Ok(new { ok = true, requests = rule.RuleDestinations.Count });
    }
}
