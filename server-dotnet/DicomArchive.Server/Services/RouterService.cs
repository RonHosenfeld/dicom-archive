using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.RegularExpressions;
using DicomArchive.Server.Data;
using FellowOakDicom;
using FellowOakDicom.Network;
using FellowOakDicom.Network.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DicomArchive.Server.Services;

/// <summary>
/// Evaluates routing rules against ingested instances and sends matching
/// images to destination AEs via DICOM C-STORE SCU.
///
/// Direct routes (routing_log, one row per instance × destination)
///   queued ──claim (SKIP LOCKED, lease)──▶ sending ──▶ success
///                                             │
///                                             ├─▶ failed (next_attempt_at = now + backoff) ──▶ re-claimed later
///                                             └─▶ dead   (attempt budget exhausted; manual resend)
///   A 'sending' row whose lease expires (server crash) is returned to 'queued'.
///
/// Remote routes (remote_routing_log, one row per study × destination)
///   waiting (bumped on every new instance) ──stable for N s──▶ published ──agent claims──▶ claimed ──ack──▶ delivered
///   Late instances re-open the study: published → waiting, or flag a resend after the in-flight delivery is acked.
///
/// OpenTelemetry activities are created for every routing operation so the
/// full pipeline is visible in the Aspire dashboard.
/// </summary>
public class RouterService(
    IDbContextFactory<ArchiveDbContext> dbFactory,
    StorageService storage,
    RoutingOptions options,
    ILogger<RouterService> logger)
{
    private static readonly ActivitySource ActivitySource = new("DicomArchive.Router");
    private static readonly SemaphoreSlim ProcessLock = new(1, 1);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public const int BatchSize = 100;
    private const int MaxParallelDestinations = 4;

    // ── Rule evaluation ───────────────────────────────────────────────────────

    public async Task<int> EvaluateAndQueueAsync(
        int instanceId, string modality, string sendingAe,
        string receivingAe, string bodyPart,
        string studyUid = "", string studyDescription = "", string referringPhysician = "",
        IReadOnlyCollection<string>? studyModalities = null)
    {
        // A rule's modality matches the instance's own (series) modality or any modality
        // in its study, so a CAD SR / KO in an MG study travels with the MG rule, and MG
        // images still match when a non-image object happened to arrive first.
        var modalities = (studyModalities ?? []).Append(modality).Where(m => m != "").Distinct().ToArray();

        using var activity = ActivitySource.StartActivity("EvaluateRules");
        activity?.SetTag("instance.id",    instanceId);
        activity?.SetTag("instance.modality", modality);
        activity?.SetTag("instance.sending_ae", sendingAe);
        activity?.SetTag("instance.receiving_ae", receivingAe);

        await using var db = await dbFactory.CreateDbContextAsync();

        // Phase 1: SQL-level exact-match filtering
        var candidateRules = await db.RoutingRules
            .Where(r => r.Enabled && r.OnReceive)
            .Where(r => r.MatchModality    == null || modalities.Contains(r.MatchModality))
            .Where(r => r.MatchAeTitle     == null || r.MatchAeTitle     == sendingAe)
            .Where(r => r.MatchReceivingAe == null || r.MatchReceivingAe == receivingAe)
            .Where(r => r.MatchBodyPart    == null || r.MatchBodyPart    == bodyPart)
            .OrderBy(r => r.Priority)
            .Include(r => r.RuleDestinations)
                .ThenInclude(rd => rd.Destination)
            .ToListAsync();

        // Phase 2: Apply regex patterns in C# (cannot be evaluated in SQL)
        var matchedRules = candidateRules.Where(r =>
            PatternMatches(r, r.MatchDescriptionPattern, studyDescription) &&
            PatternMatches(r, r.MatchReferringPattern,   referringPhysician)).ToList();

        var matchingDestinations = matchedRules
            .SelectMany(r => r.RuleDestinations
                .Where(rd => rd.Destination.Enabled)
                .Select(rd => new {
                    Rule = r,
                    RuleId = r.Id,
                    RuleName = r.Name,
                    rd.DestinationId,
                    rd.Destination,
                }))
            .ToList();

        if (matchingDestinations.Count == 0)
        {
            logger.LogInformation("No on-receive rules matched instance {Id} (modality={Modality}, sendingAe={SendingAe}, receivingAe={ReceivingAe})",
                instanceId, modality, sendingAe, receivingAe);
            return 0;
        }

        logger.LogInformation("Matched {Count} destination(s) for instance {Id}: {Destinations}",
            matchingDestinations.Count, instanceId,
            string.Join(", ", matchingDestinations.Select(d => $"{d.Destination.Name}[mode={d.Destination.RoutingMode}]")));

        // One transaction for every routing decision about this instance: per-instance
        // routes, study-level first-match actions and prior requests commit together.
        // Run through the execution strategy (Aspire enables retries), with a fresh context
        // per attempt so a retried attempt never re-adds tracked entities.
        var queued = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var wdb = await dbFactory.CreateDbContextAsync();
            await using var tx = await wdb.Database.BeginTransactionAsync();

            // Agents confirm a study's instances in parallel. Serialise routing decisions per
            // study so first-match actions (catch-up, prior requests) and per-instance routes
            // see each other's rows instead of racing — otherwise an object can be queued twice.
            if (!string.IsNullOrEmpty(studyUid))
                await ExecuteAsync(wdb, "SELECT pg_advisory_xact_lock(hashtextextended(@p0, 0))", studyUid);

            int queued = 0;
            foreach (var match in matchingDestinations)
            {
                queued += await OnFirstStudyMatchAsync(wdb, match.Rule, match.Destination, studyUid, instanceId);

                if (match.Destination.RoutingMode == "remote")
                {
                    if (string.IsNullOrEmpty(studyUid)) continue;

                    // Study-level route that waits for the study to stop growing before it is
                    // published (see PromoteStableRemoteRoutesAsync). Every instance bumps
                    // last_instance_at; the partial unique index guarantees one active row
                    // per study × destination even with parallel confirms.
                    await ExecuteAsync(wdb, """
                        INSERT INTO remote_routing_log
                            (study_uid, rule_id, destination_id, remote_agent_ae, status, last_instance_at)
                        VALUES (@p0, @p1, @p2, @p3, 'waiting', NOW())
                        ON CONFLICT (study_uid, destination_id) WHERE status IN ('waiting', 'published', 'claimed')
                        DO UPDATE SET
                            last_instance_at = NOW(),
                            status           = CASE WHEN remote_routing_log.status = 'published'
                                                    THEN 'waiting' ELSE remote_routing_log.status END,
                            resend_after_ack = remote_routing_log.resend_after_ack
                                               OR remote_routing_log.status = 'claimed'
                        """, studyUid, match.RuleId, match.DestinationId, match.Destination.RemoteAgentAe);

                    logger.LogInformation(
                        "Remote route pending stability: study={StudyUid} → agent={Agent} dest={DestId} (rule: {Rule})",
                        studyUid, match.Destination.RemoteAgentAe, match.DestinationId, match.RuleName);
                }
                else
                {
                    // Skip if this instance is already queued / in flight for the destination
                    // (e.g. it was just queued by a companion catch-up or another rule).
                    var added = await ExecuteAsync(wdb, """
                        INSERT INTO routing_log (instance_id, rule_id, destination_id, status, queued_at, priority)
                        SELECT @p0, @p1, @p2, 'queued', NOW(), 100
                        WHERE NOT EXISTS (SELECT 1 FROM routing_log
                                          WHERE instance_id = @p0 AND destination_id = @p2
                                            AND status IN ('queued', 'sending', 'failed'))
                        """, instanceId, match.RuleId, match.DestinationId);
                    if (added == 0) continue;
                    logger.LogInformation(
                        "Queued route: instance={Id} → dest={DestId} (rule: {Rule})",
                        instanceId, match.DestinationId, match.RuleName);
                }
                queued++;
            }

            await wdb.SaveChangesAsync();
            await tx.CommitAsync();
            return queued;
        });

        activity?.SetTag("routes.queued", queued);
        return queued;
    }

    /// <summary>
    /// Study-level actions that run exactly once per study × rule × destination, the first
    /// time the rule matches any instance of the study:
    ///  1. catch-up — companion objects (SR/KO/PR/DOC/OT) that arrived before the first
    ///     matching image are queued too (direct destinations; remote routes are study-level);
    ///  2. a prior-route request if the rule asks for priors (processed by PriorRoutingService).
    /// Returns the number of extra routes queued.
    /// </summary>
    private async Task<int> OnFirstStudyMatchAsync(
        ArchiveDbContext db, RoutingRule rule, AeDestination dest, string studyUid, int instanceId)
    {
        if (string.IsNullOrEmpty(studyUid)) return 0;

        var first = await ExecuteAsync(db, """
            INSERT INTO study_rule_matches (study_uid, rule_id, destination_id)
            VALUES (@p0, @p1, @p2) ON CONFLICT DO NOTHING
            """, studyUid, rule.Id, dest.Id);
        if (first == 0) return 0;

        var extra = 0;
        if (dest.RoutingMode != "remote")
        {
            extra = await ExecuteAsync(db, """
                INSERT INTO routing_log (instance_id, rule_id, destination_id, status, queued_at, priority)
                SELECT i.id, @p1, @p2, 'queued', NOW(), 100
                FROM instances i
                JOIN series s ON s.id = i.series_id
                JOIN exams  e ON e.id = s.exam_id
                WHERE e.study_uid = @p0 AND i.status = 'stored' AND i.id <> @p3
                  AND COALESCE(s.modality, '') IN ('SR', 'KO', 'PR', 'DOC', 'OT')
                  AND NOT EXISTS (SELECT 1 FROM routing_log rl
                                  WHERE rl.instance_id = i.id AND rl.destination_id = @p2)
                """, studyUid, rule.Id, dest.Id, instanceId);
            if (extra > 0)
                logger.LogInformation("Catch-up: {Count} companion object(s) of study {StudyUid} queued for dest {DestId}",
                    extra, studyUid, dest.Id);
        }

        if (rule.PriorCount is > 0)
        {
            var created = await ExecuteAsync(db, """
                INSERT INTO prior_route_requests
                    (trigger_type, trigger_key, trigger_study_uid, trigger_accession,
                     patient_id, reference_date, rule_id, destination_id)
                SELECT 'study', e.study_uid, e.study_uid, e.accession,
                       e.patient_id, COALESCE(e.study_date, CURRENT_DATE), @p1, @p2
                FROM exams e WHERE e.study_uid = @p0
                ON CONFLICT (trigger_key, rule_id, destination_id) DO NOTHING
                """, studyUid, rule.Id, dest.Id);
            if (created > 0)
                logger.LogInformation("Prior request created: study={StudyUid} rule={Rule} dest={DestId} (up to {N} priors)",
                    studyUid, rule.Name, dest.Id, rule.PriorCount);
        }
        return extra;
    }

    private bool PatternMatches(RoutingRule rule, string? pattern, string value)
    {
        if (string.IsNullOrEmpty(pattern)) return true;
        try
        {
            return Regex.IsMatch(value, pattern, RegexOptions.IgnoreCase, RegexTimeout);
        }
        catch (Exception ex) when (ex is RegexMatchTimeoutException or ArgumentException)
        {
            // A bad or pathological pattern must not break ingest for every instance.
            logger.LogError("Rule {Rule} pattern '{Pattern}' could not be evaluated: {Error} — treating as no match",
                rule.Name, pattern, ex.Message);
            return false;
        }
    }

    // ── Queue maintenance ─────────────────────────────────────────────────────

    /// <summary>Returns orphaned 'sending' rows (lease expired, e.g. after a crash) to the queue.</summary>
    public async Task<int> ResetExpiredSendLeasesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await ExecuteAsync(db, """
            UPDATE routing_log SET status = 'queued', claimed_at = NULL
            WHERE status = 'sending'
              AND (claimed_at IS NULL OR claimed_at < NOW() - make_interval(secs => @p0))
            """, options.SendLease.TotalSeconds);
        if (n > 0) logger.LogWarning("Re-queued {Count} route(s) whose send lease expired", n);
        return n;
    }

    /// <summary>Publishes remote routes for studies that have stopped receiving instances.</summary>
    public async Task<int> PromoteStableRemoteRoutesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await ExecuteAsync(db, """
            UPDATE remote_routing_log r
            SET status = 'published', published_at = NOW(),
                instance_count = (
                    SELECT COUNT(*) FROM instances i
                    JOIN series s ON s.id = i.series_id
                    JOIN exams  e ON e.id = s.exam_id
                    WHERE e.study_uid = r.study_uid AND i.status = 'stored')
            WHERE r.status = 'waiting'
              AND r.last_instance_at < NOW() - make_interval(secs => @p0)
            """, options.RemoteStability.TotalSeconds);
        if (n > 0) logger.LogInformation("Published {Count} stable remote route(s)", n);
        return n;
    }

    // ── Queue processing ──────────────────────────────────────────────────────

    /// <summary>
    /// Claims and sends a batch of due routing entries. Returns the number claimed.
    /// The in-process semaphore avoids redundant work inside one server; the
    /// SKIP LOCKED claim makes it safe to run several server instances.
    /// </summary>
    public async Task<int> ProcessQueueAsync(CancellationToken ct = default)
    {
        if (!await ProcessLock.WaitAsync(0, ct)) return 0; // skip if already running
        try
        {
            return await ProcessQueueCoreAsync(ct);
        }
        finally
        {
            ProcessLock.Release();
        }
    }

    private async Task<int> ProcessQueueCoreAsync(CancellationToken ct)
    {
        List<int> claimed;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            claimed = await QueryIdsAsync(db, """
                UPDATE routing_log SET status = 'sending', claimed_at = NOW()
                WHERE id IN (
                    SELECT rl.id FROM routing_log rl
                    JOIN ae_destinations d ON d.id = rl.destination_id AND d.enabled
                    WHERE rl.status IN ('queued', 'failed')
                      AND (rl.next_attempt_at IS NULL OR rl.next_attempt_at <= NOW())
                    ORDER BY rl.priority, rl.queued_at
                    LIMIT @p0
                    FOR UPDATE OF rl SKIP LOCKED)
                RETURNING id
                """, BatchSize);
        }

        if (claimed.Count == 0) return 0;
        logger.LogInformation("Claimed {Count} route(s) for sending", claimed.Count);

        Dictionary<int, List<int>> byDestination;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            byDestination = (await db.RoutingLog.AsNoTracking()
                    .Where(rl => claimed.Contains(rl.Id))
                    .Select(rl => new { rl.Id, rl.DestinationId })
                    .ToListAsync(ct))
                .GroupBy(x => x.DestinationId ?? 0)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());
        }

        await Parallel.ForEachAsync(byDestination,
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelDestinations, CancellationToken = ct },
            async (group, token) =>
            {
                try
                {
                    await SendToDestinationAsync(group.Value, token);
                }
                catch (Exception ex)
                {
                    // Rows stay 'sending' and are re-queued when their lease expires.
                    logger.LogError(ex, "Unexpected error sending batch to destination {DestId}", group.Key);
                }
            });

        return claimed.Count;
    }

    /// <summary>
    /// Sends claimed entries for one destination in bounded chunks (files and bytes),
    /// one association per chunk, renewing the lease on the remainder as it goes.
    /// </summary>
    private async Task SendToDestinationAsync(List<int> entryIds, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var entries = await db.RoutingLog
            .Include(rl => rl.Instance)
            .Include(rl => rl.Destination)
            .Where(rl => entryIds.Contains(rl.Id))
            .OrderBy(rl => rl.Priority).ThenBy(rl => rl.QueuedAt)
            .ToListAsync(ct);
        if (entries.Count == 0) return;

        var dest = entries[0].Destination!;
        using var activity = ActivitySource.StartActivity("SendBatch");
        activity?.SetTag("dest.ae_title", dest.AeTitle);
        activity?.SetTag("dest.host", dest.Host);
        activity?.SetTag("dest.port", dest.Port);
        activity?.SetTag("batch.count", entries.Count);

        // An instance that was deleted can never be sent; one that is mid re-ingest
        // (status pending/uploaded) is retried later with normal backoff.
        foreach (var bad in entries.Where(e => e.Instance is null || e.Instance.Status != "stored").ToList())
        {
            if (bad.Instance is null)
            {
                bad.Status    = "dead";
                bad.Attempts++;
                bad.LastError = "Instance no longer exists";
                bad.ClaimedAt = null;
            }
            else
            {
                RecordFailure(bad, $"Instance status is '{bad.Instance.Status}' (not yet stored)");
            }
            entries.Remove(bad);
        }
        await db.SaveChangesAsync(ct);

        logger.LogInformation(
            "Sending {Count} instance(s) → {DestName} [{AeTitle}@{Host}:{Port}]",
            entries.Count, dest.Name, dest.AeTitle, dest.Host, dest.Port);

        var chunks = Chunk(entries).ToList();
        for (int c = 0; c < chunks.Count; c++)
        {
            // Keep the lease fresh for everything not yet sent.
            var remaining = chunks.Skip(c).SelectMany(x => x).Select(e => e.Id).ToList();
            await db.RoutingLog.Where(rl => remaining.Contains(rl.Id) && rl.Status == "sending")
                .ExecuteUpdateAsync(s => s.SetProperty(rl => rl.ClaimedAt, DateTime.UtcNow), ct);

            await SendChunkAsync(db, dest, chunks[c], ct);
        }
    }

    private IEnumerable<List<RoutingLogEntry>> Chunk(List<RoutingLogEntry> entries)
    {
        var chunk = new List<RoutingLogEntry>();
        long bytes = 0;
        foreach (var e in entries)
        {
            var size = e.Instance?.SizeBytes ?? 0;
            if (chunk.Count > 0 &&
                (chunk.Count >= options.MaxFilesPerAssociation || bytes + size > options.MaxBytesPerAssociation))
            {
                yield return chunk;
                chunk = [];
                bytes = 0;
            }
            chunk.Add(e);
            bytes += size;
        }
        if (chunk.Count > 0) yield return chunk;
    }

    private async Task SendChunkAsync(ArchiveDbContext db, AeDestination dest,
        List<RoutingLogEntry> chunk, CancellationToken ct)
    {
        // Local backend: fo-dicom reads the stored file in place, and with ReadLargeOnDemand
        // pixel data is streamed from disk during the C-STORE rather than loaded up front.
        // Remote backends download to a temp file that is removed after the chunk.
        var prepared = new List<(RoutingLogEntry Entry, DicomFile File, LocalBlobFile Blob)>();
        try
        {
            foreach (var entry in chunk)
            {
                try
                {
                    var blob = await storage.GetLocalFileAsync(entry.Instance!.BlobKey);
                    try
                    {
                        var dicomFile = await DicomFile.OpenAsync(blob.Path, FileReadOption.ReadLargeOnDemand);

                        // Coercion edits header values in memory only; the stored file is
                        // untouched and pixel data still streams from disk on send.
                        if (!string.IsNullOrEmpty(dest.CoercionAction) && !string.IsNullOrEmpty(dest.CoercionPrefix))
                            CoercionService.Apply(dicomFile.Dataset, dest.CoercionAction, dest.CoercionPrefix);

                        prepared.Add((entry, dicomFile, blob));
                    }
                    catch
                    {
                        blob.Dispose();
                        throw;
                    }
                }
                catch (Exception ex)
                {
                    RecordFailure(entry, $"Prepare failed: {ex.Message}");
                    logger.LogError(ex, "  ✗ Failed to prepare {InstanceUid}", entry.Instance!.InstanceUid);
                }
            }
            await db.SaveChangesAsync(ct);

            if (prepared.Count == 0) return;

            var results = await CStoreBatchAsync(
                prepared.Select(p => p.File).ToList(),
                dest.AeTitle, dest.Host, dest.Port);

            for (int i = 0; i < prepared.Count; i++)
            {
                var entry = prepared[i].Entry;
                var (ok, error) = results[i];
                if (ok)
                {
                    entry.Attempts++;
                    entry.Status        = "success";
                    entry.LastError     = null;
                    entry.SentAt        = DateTime.UtcNow;
                    entry.ClaimedAt     = null;
                    entry.NextAttemptAt = null;
                    logger.LogInformation("  ✓ Sent {InstanceUid} → {DestName}", entry.Instance!.InstanceUid, dest.Name);
                }
                else
                {
                    RecordFailure(entry, error);
                }
            }
            await db.SaveChangesAsync(CancellationToken.None); // never lose a recorded outcome
        }
        finally
        {
            foreach (var (_, _, blob) in prepared)
                blob.Dispose();
        }
    }

    private void RecordFailure(RoutingLogEntry entry, string? error)
    {
        entry.Attempts++;
        entry.LastError = error;
        entry.ClaimedAt = null;
        entry.SentAt    = null;
        if (entry.Attempts >= options.MaxAttempts)
        {
            entry.Status        = "dead";
            entry.NextAttemptAt = null;
            logger.LogError("  ✗ Route {Id} ({InstanceUid}) is dead after {Attempts} attempts: {Error}",
                entry.Id, entry.Instance?.InstanceUid, entry.Attempts, error);
        }
        else
        {
            var delay = options.BackoffFor(entry.Attempts);
            entry.Status        = "failed";
            entry.NextAttemptAt = DateTime.UtcNow + delay;
            logger.LogWarning("  ✗ Route {Id} ({InstanceUid}) failed (attempt {Attempts}/{Max}), retry in {Delay}: {Error}",
                entry.Id, entry.Instance?.InstanceUid, entry.Attempts, options.MaxAttempts, delay, error);
        }
    }

    // ── Manual routing (enqueue only; the queue processor does the sending) ───

    public async Task<(bool Ok, string? Error)> RouteInstanceAsync(string instanceUid, int destinationId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var instance = await db.Instances
            .Include(i => i.Series).ThenInclude(s => s.Exam)
            .FirstOrDefaultAsync(i => i.InstanceUid == instanceUid);
        if (instance is null) return (false, "Instance not found");

        var dest = await db.AeDestinations.FindAsync(destinationId);
        if (dest is null) return (false, "Destination not found");

        if (dest.RoutingMode == "remote")
        {
            var studyUid = instance.Series?.Exam?.StudyUid ?? "";
            if (string.IsNullOrEmpty(studyUid))
                return (false, "Instance has no study UID");
            return await PublishRemoteNowAsync(db, studyUid, dest) > 0
                ? (true, null)
                : (false, "Study has no stored instances");
        }

        db.RoutingLog.Add(new RoutingLogEntry
        {
            InstanceId    = instance.Id,
            DestinationId = destinationId,
            Status        = "queued",
            QueuedAt      = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Ok, string? Error, int Queued)> RouteStudyAsync(string studyUid, int destinationId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var dest = await db.AeDestinations.FindAsync(destinationId);
        if (dest is null) return (false, "Destination not found", 0);

        if (dest.RoutingMode == "remote")
        {
            return await PublishRemoteNowAsync(db, studyUid, dest) > 0
                ? (true, null, 1)
                : (false, "Study not found or has no stored instances", 0);
        }

        // One set-based insert for the whole study — no per-instance round trips.
        var queued = await ExecuteAsync(db, """
            INSERT INTO routing_log (instance_id, destination_id, status, queued_at)
            SELECT i.id, @p1, 'queued', NOW()
            FROM instances i
            JOIN series s ON s.id = i.series_id
            JOIN exams  e ON e.id = s.exam_id
            WHERE e.study_uid = @p0 AND i.status = 'stored'
            """, studyUid, destinationId);

        if (queued == 0) return (false, "Study not found or has no stored instances", 0);
        logger.LogInformation("Manual route: study={StudyUid} → dest={DestId}, {Count} instance(s) queued",
            studyUid, destinationId, queued);
        return (true, null, queued);
    }

    /// <summary>Manual remote route: the operator asserts the study is complete, so publish immediately.</summary>
    private async Task<int> PublishRemoteNowAsync(ArchiveDbContext db, string studyUid, AeDestination dest)
    {
        var n = await ExecuteAsync(db, """
            INSERT INTO remote_routing_log
                (study_uid, destination_id, remote_agent_ae, status, instance_count, published_at, last_instance_at)
            SELECT @p0, @p1, @p2, 'published', COUNT(i.id), NOW(), NOW()
            FROM instances i
            JOIN series s ON s.id = i.series_id
            JOIN exams  e ON e.id = s.exam_id
            WHERE e.study_uid = @p0 AND i.status = 'stored'
            HAVING COUNT(i.id) > 0
            ON CONFLICT (study_uid, destination_id) WHERE status IN ('waiting', 'published', 'claimed')
            DO UPDATE SET status = CASE WHEN remote_routing_log.status = 'claimed'
                                        THEN 'claimed' ELSE 'published' END,
                          published_at = NOW()
            """, studyUid, dest.Id, dest.RemoteAgentAe);

        logger.LogInformation("Manual remote route: study={StudyUid} → agent={Agent} dest={DestId} ({Rows} row)",
            studyUid, dest.RemoteAgentAe, dest.Id, n);
        return n;
    }

    // ── C-STORE SCU ───────────────────────────────────────────────────────────

    /// <summary>
    /// Sends multiple DICOM files on a single association to reduce TCP overhead.
    /// Returns one result per file in the same order as the input list.
    /// </summary>
    private async Task<List<(bool Ok, string? Error)>> CStoreBatchAsync(
        List<DicomFile> files, string aeTitle, string host, int port)
    {
        var results = new (bool Ok, string? Error)[files.Count];
        // Default all to failure in case association fails before any response
        for (int i = 0; i < results.Length; i++)
            results[i] = (false, "No response");

        var client = DicomClientFactory.Create(host, port, false, "ARCHIVE_SCU", aeTitle);
        client.NegotiateAsyncOps();

        for (int i = 0; i < files.Count; i++)
        {
            var index = i; // capture for closure
            var request = new DicomCStoreRequest(files[i]);
            request.OnResponseReceived = (req, response) =>
            {
                results[index] = response.Status == DicomStatus.Success
                    ? (true, null)
                    : (false, $"C-STORE status: {response.Status}");
            };
            await client.AddRequestAsync(request);
        }

        try
        {
            await client.SendAsync();
        }
        catch (Exception ex)
        {
            // Mark any entries that didn't get a response as association failure
            for (int i = 0; i < results.Length; i++)
            {
                if (!results[i].Ok && results[i].Error == "No response")
                    results[i] = (false, $"Association failed: {ex.Message}");
            }
        }

        return results.ToList();
    }

    // ── C-ECHO (connectivity test) ────────────────────────────────────────────

    public async Task<(bool Ok, string Message)> EchoAsync(
        string aeTitle, string host, int port)
    {
        using var activity = ActivitySource.StartActivity("CEcho");
        activity?.SetTag("dest.ae_title", aeTitle);
        activity?.SetTag("dest.host",     host);
        activity?.SetTag("dest.port",     port);

        try
        {
            var client = DicomClientFactory.Create(host, port, false, "ARCHIVE_SCU", aeTitle);
            var echoRequest = new DicomCEchoRequest();
            bool success = false;
            echoRequest.OnResponseReceived = (req, response) =>
            {
                success = response.Status == DicomStatus.Success;
            };
            await client.AddRequestAsync(echoRequest);
            await client.SendAsync();
            return success
                ? (true,  "C-ECHO success")
                : (false, "C-ECHO returned non-success status");
        }
        catch (Exception ex)
        {
            return (false, $"Association failed — {ex.Message}");
        }
    }

    // ── Raw SQL helpers (UPDATE … RETURNING / ON CONFLICT are not composable in EF) ─

    private static async Task<DbCommand> CommandAsync(ArchiveDbContext db, string sql, object?[] parameters)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = $"p{i}";
            p.Value = parameters[i] ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    internal static async Task<int> ExecuteAsync(ArchiveDbContext db, string sql, params object?[] parameters)
    {
        await using var cmd = await CommandAsync(db, sql, parameters);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<List<int>> QueryIdsAsync(ArchiveDbContext db, string sql, params object?[] parameters)
    {
        await using var cmd = await CommandAsync(db, sql, parameters);
        var ids = new List<int>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            ids.Add(reader.GetInt32(0));
        return ids;
    }
}
