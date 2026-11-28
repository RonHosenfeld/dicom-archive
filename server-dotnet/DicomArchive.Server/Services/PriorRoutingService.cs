using System.Text.RegularExpressions;
using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services;

/// <summary>
/// Turns prior-route requests into queued sends.
///
///   current study first matches a prior-enabled rule ─┐
///   HL7 order (not_before = scheduled − lead) ────────┼─▶ prior_route_requests (pending)
///   operator (POST /api/studies/{uid}/route-priors) ──┘            │
///                                                                  ▼  PriorRoutingService
///        safety checks ─▶ select N most recent qualifying priors ─▶ enqueue
///                                                     direct: routing_log rows, priority 200
///                                                     remote: one published study route each
///                                                                  │
///                                    prior_route_items (audit: what was sent for which exam)
///
/// Safety: priors are only sent for a patient with a real PatientID and no unresolved
/// identity conflicts — a wrong-patient prior is worse than a missing one.
/// </summary>
public sealed class PriorRoutingService(
    IDbContextFactory<ArchiveDbContext> dbFactory,
    RoutingOptions options,
    ILogger<PriorRoutingService> logger)
{
    public const int PriorPriority = 200;
    private const int ClaimBatch = 20;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>Processes pending requests; returns how many were handled.</summary>
    public async Task<int> ProcessPendingAsync(CancellationToken ct = default)
    {
        List<int> ids;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            // A request left 'processing' by a crash goes back to pending.
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE prior_route_requests SET status = 'pending'
                WHERE status = 'processing' AND processed_at < NOW() - INTERVAL '10 minutes'
                """, ct);
            ids = await db.Database.SqlQueryRaw<int>("""
                UPDATE prior_route_requests SET status = 'processing', processed_at = NOW()
                WHERE id IN (SELECT id FROM prior_route_requests
                             WHERE status = 'pending' AND (not_before IS NULL OR not_before <= NOW())
                             ORDER BY created_at LIMIT {0} FOR UPDATE SKIP LOCKED)
                RETURNING id AS "Value"
                """, ClaimBatch).ToListAsync(ct);
        }

        foreach (var id in ids)
        {
            try
            {
                await ProcessOneAsync(id, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Prior request {Id} failed", id);
                await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
                await db.PriorRouteRequests.Where(r => r.Id == id).ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, "failed")
                    .SetProperty(r => r.Detail, ex.Message)
                    .SetProperty(r => r.ProcessedAt, DateTime.UtcNow), CancellationToken.None);
            }
        }
        return ids.Count;
    }

    /// <summary>
    /// Runs one request as a single transaction through the configured execution strategy
    /// (Aspire enables retries); each attempt gets a fresh context.
    /// </summary>
    private async Task ProcessOneAsync(int id, CancellationToken ct)
    {
        await using var probe = await dbFactory.CreateDbContextAsync(ct);
        await probe.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await ProcessOneCoreAsync(id, db, ct);
        });
    }

    private async Task ProcessOneCoreAsync(int id, ArchiveDbContext db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var req = await db.PriorRouteRequests
            .Include(r => r.Rule).Include(r => r.Destination).Include(r => r.Patient)
            .FirstAsync(r => r.Id == id, ct);

        async Task Finish(string status, string detail)
        {
            req.Status = status;
            req.Detail = detail;
            req.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            logger.LogInformation("Prior request {Id} ({Trigger}) {Status}: {Detail}", id, req.TriggerKey, status, detail);
        }

        var rule = req.Rule;
        var dest = req.Destination;
        if (rule is null || dest is null) { await Finish("skipped", "rule or destination was deleted"); return; }
        if (!dest.Enabled)                 { await Finish("skipped", $"destination '{dest.Name}' is disabled"); return; }
        if (req.Patient is null)           { await Finish("skipped", "patient not found"); return; }

        // ── Safety ──────────────────────────────────────────────────────────
        if (req.Patient.IdMissing)
        {
            await Finish("skipped", "patient has no Patient ID — priors cannot be matched safely");
            return;
        }
        var openConflicts = await db.IdentityConflicts.CountAsync(c => c.PatientId == req.PatientId && !c.Resolved, ct);
        if (openConflicts > 0)
        {
            await Finish("skipped",
                $"patient has {openConflicts} unresolved identity conflict(s) — review at /api/identity-conflicts, then retry");
            return;
        }

        // ── Selection ───────────────────────────────────────────────────────
        var count = rule.PriorCount ?? 0;
        if (count <= 0) { await Finish("skipped", "rule no longer requests priors"); return; }

        var modalities = await PriorModalitiesAsync(db, rule, req.TriggerStudyUid, req.TriggerModality, ct);
        var refDate = req.ReferenceDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly? minDate = rule.PriorMaxAgeYears is > 0 ? refDate.AddYears(-rule.PriorMaxAgeYears.Value) : null;
        var trigger = req.TriggerStudyUid ?? "";
        // An order's own exam may already be in the archive by the time the request runs;
        // it is the current exam, never one of its priors.
        var excludeAccession = req.TriggerType == "order" ? req.TriggerAccession : null;

        var candidates = await db.Exams.AsNoTracking()
            .Where(e => e.PatientId == req.PatientId && e.StudyUid != trigger
                     && (excludeAccession == null || e.Accession == null || e.Accession != excludeAccession)
                     && e.StudyDate != null && e.StudyDate <= refDate
                     && (minDate == null || e.StudyDate >= minDate)
                     && e.Modalities.Any(m => modalities.Contains(m))
                     && e.SeriesList.Any(s => s.Instances.Any(i => i.Status == "stored")))
            .OrderByDescending(e => e.StudyDate).ThenByDescending(e => e.Id)
            .Select(e => new { e.StudyUid, e.StudyDate, e.Description, e.Modalities })
            .Take(500)
            .ToListAsync(ct);

        var priors = candidates
            .Where(c => DescriptionMatches(rule, c.Description))
            .Take(count)
            .ToList();

        if (priors.Count == 0)
        {
            await Finish("skipped",
                $"no qualifying priors ({string.Join("/", modalities)}, on or before {refDate:yyyy-MM-dd}" +
                (minDate is { } md ? $", since {md:yyyy-MM-dd}" : "") + ")");
            return;
        }

        // ── Enqueue ─────────────────────────────────────────────────────────
        var resendDays = options.PriorResendAfter.TotalDays;
        int rank = 0, totalQueued = 0;
        foreach (var p in priors)
        {
            rank++;
            var item = new PriorRouteItem
            {
                RequestId = req.Id, Rank = rank, PriorStudyUid = p.StudyUid,
                PriorStudyDate = p.StudyDate, Description = p.Description, Modalities = p.Modalities,
            };

            if (dest.RoutingMode == "remote")
            {
                var recentlyDelivered = await db.RemoteRoutingLog.AnyAsync(r =>
                    r.StudyUid == p.StudyUid && r.DestinationId == dest.Id &&
                    (r.Status == "waiting" || r.Status == "published" || r.Status == "claimed" ||
                     (r.Status == "delivered" && r.CompletedAt > DateTime.UtcNow.AddDays(-resendDays))), ct);
                if (recentlyDelivered)
                {
                    item.Action = "already_delivered";
                }
                else
                {
                    var n = await RouterService.ExecuteAsync(db, """
                        INSERT INTO remote_routing_log
                            (study_uid, rule_id, destination_id, remote_agent_ae, status,
                             instance_count, published_at, last_instance_at)
                        SELECT @p0, @p1, @p2, @p3, 'published', COUNT(i.id), NOW(), NOW()
                        FROM instances i
                        JOIN series s ON s.id = i.series_id
                        JOIN exams  e ON e.id = s.exam_id
                        WHERE e.study_uid = @p0 AND i.status = 'stored'
                        HAVING COUNT(i.id) > 0
                        ON CONFLICT (study_uid, destination_id) WHERE status IN ('waiting', 'published', 'claimed')
                        DO NOTHING
                        """, p.StudyUid, rule.Id, dest.Id, dest.RemoteAgentAe);
                    item.Action = n > 0 ? "published" : "already_delivered";
                }
            }
            else
            {
                // One row per stored instance not already queued, in flight, or sent recently.
                item.InstancesQueued = await RouterService.ExecuteAsync(db, """
                    INSERT INTO routing_log (instance_id, rule_id, destination_id, status, queued_at, priority)
                    SELECT i.id, @p1, @p2, 'queued', NOW(), @p3
                    FROM instances i
                    JOIN series s ON s.id = i.series_id
                    JOIN exams  e ON e.id = s.exam_id
                    WHERE e.study_uid = @p0 AND i.status = 'stored'
                      AND NOT EXISTS (
                          SELECT 1 FROM routing_log rl
                          WHERE rl.instance_id = i.id AND rl.destination_id = @p2
                            AND (rl.status IN ('queued', 'sending', 'failed')
                                 OR (rl.status = 'success' AND rl.sent_at > NOW() - make_interval(days => @p4))))
                    """, p.StudyUid, rule.Id, dest.Id, PriorPriority, (int)resendDays);
                var stored = await db.Instances.CountAsync(i => i.Series.Exam.StudyUid == p.StudyUid && i.Status == "stored", ct);
                item.InstancesAlreadySent = stored - item.InstancesQueued;
                item.Action = item.InstancesQueued > 0 ? "queued" : "already_sent";
                totalQueued += item.InstancesQueued;
            }
            db.PriorRouteItems.Add(item);
        }

        req.PriorsSelected = priors.Count;
        req.InstancesQueued = totalQueued;
        var anythingNew = db.ChangeTracker.Entries<PriorRouteItem>()
            .Any(e => e.Entity.Action is "queued" or "published");
        await Finish(anythingNew ? "queued" : "satisfied",
            $"{priors.Count} prior(s) for {dest.Name}: " +
            string.Join(", ", priors.Select(p => $"{p.StudyDate:yyyy-MM-dd} {string.Join("+", p.Modalities)}")));
    }

    /// <summary>Rule's prior modalities; else its match modality; else the trigger study's modalities.</summary>
    private static async Task<List<string>> PriorModalitiesAsync(
        ArchiveDbContext db, RoutingRule rule, string? triggerStudyUid, string? triggerModality, CancellationToken ct)
    {
        if (rule.PriorModalities is { Count: > 0 } explicitMods)
            return explicitMods.Select(m => m.Trim().ToUpperInvariant()).Where(m => m != "").Distinct().ToList();
        if (!string.IsNullOrEmpty(rule.MatchModality))
            return [rule.MatchModality];
        if (triggerStudyUid is null)
            return triggerModality is null ? [] : [triggerModality];   // order: the ordered modality
        var mods = await db.Exams.Where(e => e.StudyUid == triggerStudyUid).Select(e => e.Modalities).FirstOrDefaultAsync(ct);
        return mods?.Where(m => m is not ("SR" or "KO" or "PR" or "DOC" or "OT")).ToList() ?? [];
    }

    private bool DescriptionMatches(RoutingRule rule, string? description)
    {
        if (string.IsNullOrEmpty(rule.PriorDescriptionPattern)) return true;
        try
        {
            return Regex.IsMatch(description ?? "", rule.PriorDescriptionPattern, RegexOptions.IgnoreCase, RegexTimeout);
        }
        catch (Exception ex) when (ex is RegexMatchTimeoutException or ArgumentException)
        {
            logger.LogError("Rule {Rule} prior pattern '{Pattern}' could not be evaluated: {Error} — treating as no match",
                rule.Name, rule.PriorDescriptionPattern, ex.Message);
            return false;
        }
    }
}
