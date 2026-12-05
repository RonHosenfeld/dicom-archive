using System.Data;
using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore.Storage;
using DicomArchive.Server.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Endpoints;

/// <summary>
/// 3-step ingest handshake endpoints used by edge agents.
/// Replaces the old /internal/* endpoints. All calls require X-Api-Key auth.
/// </summary>
public static class IngestEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/ingest")
            .RequireAuthorization("AgentPolicy");

        group.MapPost("/prepare", Prepare);
        // DBT / multi-frame objects routinely exceed Kestrel's 30 MB default body limit.
        // MAX_UPLOAD_BYTES (default 10 GiB) is applied to this endpoint only.
        var maxUploadBytes = app.Configuration.GetValue<long?>("MAX_UPLOAD_BYTES") ?? 10L * 1024 * 1024 * 1024;
        group.MapPut("/upload/{instanceId:int}", Upload)
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(maxUploadBytes));
        group.MapPost("/confirm", Confirm);

        // Keep register/heartbeat under /ingest — agents need these too
        group.MapPost("/register",  Register);
        group.MapPost("/heartbeat", Heartbeat);

        // Study/instance download endpoints for remote agents
        group.MapGet("/studies/{studyUid}/instances", ListStudyInstances);
        group.MapGet("/instances/{instanceUid}/download", DownloadInstance);

        // Remote routing: polling + acknowledgment
        group.MapGet("/pending-routes", PendingRoutes);
        group.MapPost("/remote-routing/{id:int}/ack", AckRemoteRouting);
        group.MapPost("/remote-routing/{id:int}/fail", FailRemoteRouting);

        // Manual routing (used by UI, does not require agent auth)
        app.MapPost("/api/route/instance/{instanceUid}/to/{destId:int}", RouteInstance);
        app.MapPost("/api/route/study/{studyUid}/to/{destId:int}",       RouteStudy);

        // Remote routing log (used by UI)
        app.MapGet("/api/remote-routing-log", RemoteRoutingLog);
    }

    /// <summary>
    /// Executes an INSERT ... ON CONFLICT ... RETURNING id and returns the id.
    /// Uses raw ADO.NET because EF Core's SqlQueryRaw cannot compose over
    /// non-composable SQL (INSERT/UPDATE with RETURNING).
    /// </summary>
    private static async Task<int> UpsertReturningIdAsync(ArchiveDbContext db, string sql, params object?[] parameters)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();

        for (int i = 0; i < parameters.Length; i++)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = $"p{i}";
            p.Value = parameters[i] ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt32(result);
    }

    /// <summary>Runs a query and returns the first row's values (DBNull → null), or null if no row.</summary>
    private static async Task<object?[]?> QueryRowAsync(ArchiveDbContext db, string sql, params object?[] parameters)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = $"p{i}";
            p.Value = parameters[i] ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        var row = new object?[reader.FieldCount];
        for (int i = 0; i < row.Length; i++)
        {
            if (reader.IsDBNull(i)) continue;
            // Npgsql surfaces PostgreSQL 'date' as DateTime via GetValue; normalise to DateOnly.
            row[i] = reader.GetDataTypeName(i) == "date"
                ? reader.GetFieldValue<DateOnly>(i)
                : reader.GetValue(i);
        }
        return row;
    }

    /// <summary>
    /// Records a patient-identity inconsistency once per (patient, study, field).
    /// Unresolved conflicts are surfaced at GET /api/identity-conflicts and must
    /// exclude the patient from automatic prior selection.
    /// </summary>
    private static async Task RecordIdentityConflictAsync(ArchiveDbContext db, ILogger logger,
        int patientId, PrepareRequest body, string field, string existing, string incoming)
    {
        var inserted = await UpsertReturningIdAsync(db, """
            WITH ins AS (
                INSERT INTO patient_identity_conflicts
                    (patient_id, study_uid, instance_uid, field, existing_value, incoming_value, sending_ae)
                VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6)
                ON CONFLICT (patient_id, study_uid, field) DO NOTHING
                RETURNING 1)
            SELECT COUNT(*) FROM ins
            """, patientId, body.StudyUid ?? "", body.InstanceUid, field, existing, incoming, body.SendingAe);
        if (inserted > 0)
            logger.LogWarning(
                "Patient identity conflict on {Field} for patients.id={PatientId} study={StudyUid}: existing '{Existing}' vs incoming '{Incoming}'",
                field, patientId, body.StudyUid, existing, incoming);
    }

    // ── Step 1: Prepare ────────────────────────────────────────────────────────

    static async Task<IResult> Prepare(
        ArchiveDbContext db,
        StorageLocationRegistry locations,
        HttpRequest request,
        ILogger<Program> logger,
        [FromBody] PrepareRequest body)
    {
        if (string.IsNullOrEmpty(body.InstanceUid))
            return Results.BadRequest(new { ok = false, error = "Missing instance_uid" });

        var existing = await db.Instances.AsNoTracking()
            .Where(i => i.InstanceUid == body.InstanceUid)
            .Select(i => new { i.Id, i.Status, i.Sha256, i.BlobKey, i.StorageLocationId })
            .FirstOrDefaultAsync();

        // ── Storage target: the receiving agent's policy (see StoragePolicy.ChooseTarget) ──
        var agentLocationId = await db.Agents.AsNoTracking()
            .Where(a => a.AeTitle == body.AeTitle)
            .Select(a => a.StorageLocationId)
            .FirstOrDefaultAsync();
        var defaultEntry = locations.Default;
        var agentEntry = TryGetLocation(locations, agentLocationId, logger);
        var existingEntry = existing is { Status: "stored" } && !StorageVolumeRegistry.IsVolumeKey(existing.BlobKey)
            ? TryGetLocation(locations, existing.StorageLocationId ?? defaultEntry.Location.Id, logger)
            : null;
        var chosen = StoragePolicy.ChooseTarget(
            agentEntry is null ? null : LocationInfo.From(agentEntry.Location),
            LocationInfo.From(defaultEntry.Location),
            existingEntry is null ? null : LocationInfo.From(existingEntry.Location));
        if (agentEntry is { Writable: false } && chosen.Id != agentEntry.Location.Id)
            logger.LogWarning("Prepare: agent {Ae}'s storage location '{Name}' is {Status}; writing {Uid} to '{Target}'",
                body.AeTitle, agentEntry.Location.Name, agentEntry.Location.Status, body.InstanceUid, chosen.Name);

        // Duplicate send of an identical, already-stored object (modality re-send,
        // agent retry after a lost confirm response): nothing to upload, nothing to route.
        if (!string.IsNullOrEmpty(body.Sha256))
        {
            if (existing is { Status: "stored" } &&
                string.Equals(existing.Sha256, body.Sha256, StringComparison.OrdinalIgnoreCase) &&
                (existingEntry is null || chosen.Id == existingEntry.Location.Id))   // not a cache → archive promotion
            {
                logger.LogInformation("Prepare: instance {Uid} already stored with identical SHA-256 — skipping upload",
                    body.InstanceUid);
                return Results.Ok(new
                {
                    ok             = true,
                    already_stored = true,
                    instance_id    = existing.Id,
                    blob_key       = existing.BlobKey,
                });
            }
        }

        // Use raw SQL upserts — safe under concurrent requests from parallel workers.

        // ── Resolve patient identity (PatientID + issuer; never merge missing IDs) ──
        var identity = PatientIdentity.Resolve(body);
        var birthDate = ParseDate(body.PatientBirthDate);
        var sex = NormaliseSex(body.PatientSex);

        // Read what we already know so identity conflicts can be flagged for review.
        var known = await QueryRowAsync(db, """
            SELECT id, birth_date, sex FROM patients WHERE patient_id = @p0 AND issuer = @p1
            """, identity.PatientId, identity.Issuer);

        // ── Upsert patient ──
        var patientId = await UpsertReturningIdAsync(db, """
            INSERT INTO patients (patient_id, issuer, name, birth_date, sex, id_missing, created_at)
            VALUES (@p0, @p1, @p2, @p3, @p4, @p5, NOW())
            ON CONFLICT (patient_id, issuer) DO UPDATE
                SET name       = COALESCE(EXCLUDED.name, patients.name),
                    birth_date = COALESCE(patients.birth_date, EXCLUDED.birth_date),
                    sex        = COALESCE(patients.sex, EXCLUDED.sex)
            RETURNING id
            """, identity.PatientId, identity.Issuer, body.PatientName,
                 (object?)birthDate ?? DBNull.Value, (object?)sex ?? DBNull.Value, identity.Missing);

        if (known is not null && !identity.Missing)
        {
            if (known[1] is DateOnly kb && birthDate is { } ib && kb != ib)
                await RecordIdentityConflictAsync(db, logger, patientId, body, "birth_date", kb.ToString("yyyy-MM-dd"), ib.ToString("yyyy-MM-dd"));
            var ks = known[2] as string;
            if (!string.IsNullOrWhiteSpace(ks) && sex is not null && !string.Equals(ks.Trim(), sex, StringComparison.OrdinalIgnoreCase))
                await RecordIdentityConflictAsync(db, logger, patientId, body, "sex", ks.Trim(), sex);
        }

        // ── Upsert exam ──
        // modality   = primary modality: the first *image* modality seen (SR/KO/PR/DOC/OT
        //              never pin it, so a CAD report arriving first no longer mislabels a study)
        // modalities = every modality present in the study (ModalitiesInStudy)
        var modality = (body.Modality ?? "").Trim().ToUpperInvariant();
        var examRow = await QueryRowAsync(db, """
            INSERT INTO exams (patient_id, study_uid, study_date, modality, modalities,
                               accession, description, referring_physician, created_at)
            VALUES (@p0, @p1, @p2, NULLIF(@p3, ''),
                    CASE WHEN @p3 = '' THEN '{}'::text[] ELSE ARRAY[@p3] END,
                    @p4, @p5, @p6, NOW())
            ON CONFLICT (study_uid) DO UPDATE
                SET study_date          = COALESCE(EXCLUDED.study_date, exams.study_date),
                    accession           = COALESCE(EXCLUDED.accession, exams.accession),
                    description         = COALESCE(EXCLUDED.description, exams.description),
                    referring_physician = COALESCE(EXCLUDED.referring_physician, exams.referring_physician),
                    modality            = CASE
                        WHEN EXCLUDED.modality IS NULL THEN exams.modality
                        WHEN exams.modality IS NULL THEN EXCLUDED.modality
                        WHEN exams.modality IN ('SR','KO','PR','DOC','OT')
                             AND EXCLUDED.modality NOT IN ('SR','KO','PR','DOC','OT') THEN EXCLUDED.modality
                        ELSE exams.modality END,
                    modalities          = ARRAY(SELECT DISTINCT m
                                                FROM unnest(exams.modalities || EXCLUDED.modalities) AS m
                                                ORDER BY m)
            RETURNING id, patient_id
            """, patientId, body.StudyUid ?? "",
                 (object?)ParseDate(body.StudyDate) ?? DBNull.Value,
                 modality,
                 (object?)body.AccessionNumber ?? DBNull.Value,
                 (object?)body.StudyDescription ?? DBNull.Value,
                 (object?)body.ReferringPhysician ?? DBNull.Value);
        var examId = Convert.ToInt32(examRow![0]);

        // The study already belongs to a different patient: never silently re-home it,
        // but flag it — a wrong-patient study must not be selected as someone's prior.
        var examPatientId = Convert.ToInt32(examRow[1]);
        if (examPatientId != patientId)
            await RecordIdentityConflictAsync(db, logger, examPatientId, body, "study_patient",
                $"patients.id={examPatientId}", $"patients.id={patientId} ({identity.PatientId}^{identity.Issuer})");

        // ── Link the study to its HL7 order (same accession, same patient) ──
        // Marks the order completed and releases any order-triggered prior request that is
        // still waiting for its lead time: the exam is here, priors are needed now.
        if (!string.IsNullOrWhiteSpace(body.AccessionNumber))
        {
            await db.Database.ExecuteSqlRawAsync("""
                WITH o AS (
                    UPDATE orders
                    SET study_uid = {0}, updated_at = NOW(),
                        status = CASE WHEN status IN ('scheduled', 'in_progress', 'held') THEN 'completed' ELSE status END
                    WHERE accession = {1} AND patient_id = {2} AND study_uid IS NULL
                    RETURNING order_key)
                UPDATE prior_route_requests r SET not_before = NOW()
                FROM o
                WHERE r.trigger_key = 'ORDER:' || o.order_key AND r.status = 'pending' AND r.not_before > NOW()
                """, body.StudyUid ?? "", body.AccessionNumber.Trim(), patientId);
        }

        // ── Upsert series ──
        var seriesId = await UpsertReturningIdAsync(db, """
            INSERT INTO series (exam_id, series_uid, body_part, modality,
                                series_number, description, laterality, view_position, created_at)
            VALUES (@p0, @p1, @p2, NULLIF(@p3, ''), @p4, @p5, @p6, @p7, NOW())
            ON CONFLICT (series_uid) DO UPDATE
                SET body_part      = COALESCE(EXCLUDED.body_part, series.body_part),
                    modality       = COALESCE(series.modality, EXCLUDED.modality),
                    series_number  = COALESCE(EXCLUDED.series_number, series.series_number),
                    description    = COALESCE(EXCLUDED.description, series.description),
                    laterality     = COALESCE(EXCLUDED.laterality, series.laterality),
                    view_position  = COALESCE(EXCLUDED.view_position, series.view_position)
            RETURNING id
            """, examId, body.SeriesUid ?? "", body.BodyPart, modality,
                 (object?)body.SeriesNumber ?? DBNull.Value,
                 (object?)body.SeriesDescription ?? DBNull.Value,
                 (object?)body.Laterality ?? DBNull.Value,
                 (object?)body.ViewPosition ?? DBNull.Value);

        // ── Build blob key ──
        var studyDate = body.StudyDate ?? "UNKNOWN";
        var blobKey = $"{studyDate}/{body.StudyUid}/{body.SeriesUid}/{body.InstanceUid}.dcm";

        // ── Upsert instance (status=pending) ──
        var instanceId = await UpsertReturningIdAsync(db, """
            INSERT INTO instances (series_id, instance_uid, blob_key, size_bytes, sha256,
                                   sending_ae, receiving_ae, received_at, status,
                                   instance_number, transfer_syntax, rows, columns, sop_class_uid,
                                   storage_location_id)
            VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, NOW(), 'pending', @p7, @p8, @p9, @p10, @p11, @p12)
            ON CONFLICT (instance_uid) DO UPDATE
                SET status          = 'pending',
                    sha256          = EXCLUDED.sha256,
                    blob_key        = EXCLUDED.blob_key,
                    storage_location_id = EXCLUDED.storage_location_id,
                    -- Remember a stored copy that this re-send moves, so confirm can delete it.
                    prev_storage_location_id = CASE
                        WHEN instances.status = 'stored'
                         AND (instances.storage_location_id IS DISTINCT FROM EXCLUDED.storage_location_id
                              OR instances.blob_key <> EXCLUDED.blob_key)
                         AND instances.blob_key NOT LIKE 'volume://%'
                        THEN instances.storage_location_id ELSE instances.prev_storage_location_id END,
                    prev_blob_key = CASE
                        WHEN instances.status = 'stored'
                         AND (instances.storage_location_id IS DISTINCT FROM EXCLUDED.storage_location_id
                              OR instances.blob_key <> EXCLUDED.blob_key)
                         AND instances.blob_key NOT LIKE 'volume://%'
                        THEN instances.blob_key ELSE instances.prev_blob_key END,
                    instance_number = COALESCE(EXCLUDED.instance_number, instances.instance_number),
                    transfer_syntax = COALESCE(EXCLUDED.transfer_syntax, instances.transfer_syntax),
                    rows            = COALESCE(EXCLUDED.rows, instances.rows),
                    columns         = COALESCE(EXCLUDED.columns, instances.columns),
                    sop_class_uid   = COALESCE(EXCLUDED.sop_class_uid, instances.sop_class_uid)
            RETURNING id
            """, seriesId, body.InstanceUid, blobKey,
                 (object?)body.FileSizeBytes ?? DBNull.Value,
                 body.Sha256,
                 body.SendingAe,
                 body.AeTitle,
                 (object?)body.InstanceNumber ?? DBNull.Value,
                 (object?)body.TransferSyntax ?? DBNull.Value,
                 (object?)body.Rows ?? DBNull.Value,
                 (object?)body.Columns ?? DBNull.Value,
                 (object?)body.SopClassUid ?? DBNull.Value,
                 chosen.Id);

        // ── Build upload URL ──
        // Return a server-proxied upload URL. The agent PUTs the file here; the server
        // writes it to blob storage. This avoids Docker networking issues with SAS URLs
        // and works with any storage backend (local, Azure, S3).
        var scheme = request.Scheme;
        var host = request.Host;
        var uploadUrl = $"{scheme}://{host}/ingest/upload/{instanceId}";
        var expiresAt = DateTime.UtcNow.AddMinutes(30).ToString("o");

        logger.LogInformation("Prepare: instance {Uid} → blob {Key}", body.InstanceUid, blobKey);

        return Results.Ok(new
        {
            ok                    = true,
            instance_id           = instanceId,
            blob_key              = blobKey,
            upload_url            = uploadUrl,
            upload_url_expires_at = expiresAt,
        });
    }

    static StorageLocationRegistry.Entry? TryGetLocation(StorageLocationRegistry locations, int? id, ILogger logger)
    {
        if (id is null) return null;
        try { return locations.Get(id); }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning("Storage location {Id} unavailable: {Error}", id, ex.Message);
            return null;
        }
    }

    // ── Step 2: Upload (server-proxied) ────────────────────────────────────────

    static async Task<IResult> Upload(
        ArchiveDbContext db,
        StorageService storage,
        ILogger<Program> logger,
        int instanceId,
        HttpRequest request,
        CancellationToken ct)
    {
        var instance = await db.Instances.FindAsync([instanceId], ct);
        if (instance is null)
            return Results.NotFound(new { ok = false, error = "Instance not found" });

        if (string.IsNullOrEmpty(instance.BlobKey))
            return Results.BadRequest(new { ok = false, error = "Instance has no blob_key — call /prepare first" });

        StoredBlob stored;
        try
        {
            // Hash is computed over the bytes the server actually writes; the blob is
            // only committed if it matches the SHA-256 / size declared at /prepare.
            stored = await storage.StoreFromStreamAsync(
                instance.Blob(), request.Body, instance.Sha256, instance.SizeBytes, ct);
        }
        catch (BlobIntegrityException ex)
        {
            logger.LogWarning("Upload rejected for instance {Id}: {Error}", instanceId, ex.Message);
            return Results.UnprocessableEntity(new { ok = false, error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            // Target location not writable / misconfigured: the agent keeps the file staged and retries.
            logger.LogError("Upload failed for instance {Id}: {Error}", instanceId, ex.Message);
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        instance.Sha256    = stored.Sha256;
        instance.SizeBytes = stored.Bytes;
        instance.Status    = "uploaded";
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Upload: instance {Id} verified ({Bytes} bytes, sha256 {Sha}) → {Key}",
            instanceId, stored.Bytes, stored.Sha256, instance.BlobKey);

        return Results.Ok(new { ok = true, sha256 = stored.Sha256, size_bytes = stored.Bytes });
    }

    // ── Step 3: Confirm ────────────────────────────────────────────────────────

    static async Task<IResult> Confirm(
        ArchiveDbContext db,
        RouterService router,
        RoutingQueueSignal queueSignal,
        StorageService storage,
        ILogger<Program> logger,
        [FromBody] ConfirmRequest body)
    {
        var instance = await db.Instances
            .Include(i => i.Series)
            .ThenInclude(s => s.Exam)
            .FirstOrDefaultAsync(i => i.Id == body.InstanceId);

        if (instance is null)
            return Results.NotFound(new { ok = false, error = "Instance not found" });

        // instance.Sha256 is now the server-computed hash of the stored bytes (set by Upload)
        if (!string.IsNullOrEmpty(body.Sha256) &&
            !string.IsNullOrEmpty(instance.Sha256) &&
            !string.Equals(instance.Sha256, body.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new { ok = false, error = "SHA-256 mismatch" });
        }

        // Idempotent: an agent retrying a confirm whose response was lost must not
        // trigger a second round of routing.
        if (instance.Status == "stored")
            return Results.Ok(new { ok = true, routes_queued = 0, already_stored = true });

        if (instance.Status != "uploaded")
            return Results.Conflict(new { ok = false,
                error = $"Instance is '{instance.Status}' — upload has not been verified; re-upload before confirming" });

        instance.Status = "stored";
        if (!string.IsNullOrEmpty(instance.BlobKey))
            instance.BlobUri = storage.GetBlobUri(instance.Blob());

        // A re-send that moved the instance (new location or key): drop the superseded copy.
        if (instance.PrevBlobKey is { Length: > 0 } prevKey)
        {
            var prev = new BlobRef(instance.PrevStorageLocationId, prevKey);
            if (prev != instance.Blob())
            {
                try
                {
                    await storage.DeleteAsync(prev);
                    logger.LogInformation("Confirm: removed superseded copy of {Uid} at {Prev}", instance.InstanceUid, prev);
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Confirm: could not remove superseded copy {Prev} of {Uid}: {Error}",
                        prev, instance.InstanceUid, ex.Message);
                }
            }
            instance.PrevStorageLocationId = null;
            instance.PrevBlobKey = null;
        }
        await db.SaveChangesAsync();

        // ── Trigger routing engine ──
        int queued;
        try
        {
            queued = await router.EvaluateAndQueueAsync(
                instance.Id,
                instance.Series?.Modality ?? instance.Series?.Exam?.Modality ?? "",
                instance.SendingAe             ?? "",
                instance.ReceivingAe           ?? "",
                instance.Series?.BodyPart      ?? "",
                instance.Series?.Exam?.StudyUid         ?? "",
                instance.Series?.Exam?.Description      ?? "",
                instance.Series?.Exam?.ReferringPhysician ?? "",
                instance.Series?.Exam?.Modalities
            );
        }
        catch (Exception ex)
        {
            // Routing must not be silently skipped: roll the instance back to 'uploaded'
            // so the agent's retry re-runs confirm (and therefore rule evaluation).
            logger.LogError(ex, "Routing evaluation failed for instance {Id} — confirm will be retried", instance.Id);
            instance.Status = "uploaded";
            await db.SaveChangesAsync();
            return Results.Problem("Routing evaluation failed; retry confirm", statusCode: 503);
        }

        if (queued > 0)
            queueSignal.Notify();

        logger.LogInformation("Confirm: instance {Id} stored, {Routes} route(s) queued",
            instance.Id, queued);

        return Results.Ok(new { ok = true, routes_queued = queued });
    }

    // ── Register / Heartbeat ───────────────────────────────────────────────────

    static async Task<IResult> Register(
        ArchiveDbContext db,
        [FromBody] AgentRegistration? body,
        ILogger<Program> logger)
    {
        if (body?.AeTitle is null) return Results.BadRequest("Missing body or ae_title");
        var ae = body.AeTitle.ToUpper();

        var agent = await db.Agents.FirstOrDefaultAsync(a => a.AeTitle == ae);
        if (agent is null)
        {
            agent = new Agent { AeTitle = ae, FirstSeen = DateTime.UtcNow };
            db.Agents.Add(agent);
        }

        agent.Host           = body.Host;
        agent.ListenPort     = body.ListenPort     ?? agent.ListenPort;
        agent.StorageBackend = body.StorageBackend ?? agent.StorageBackend;
        agent.Version        = body.Version        ?? agent.Version;
        agent.LastSeen       = DateTime.UtcNow;

        await db.SaveChangesAsync();
        logger.LogInformation("Agent registered: [{AeTitle}] from {Host}", ae, body.Host);

        var config = new Dictionary<string, int>();
        if (agent.ConfigInstanceConcurrency is int ic) config["instance_concurrency"] = ic;

        return Results.Ok(new { ok = true, agent, config });
    }

    static async Task<IResult> Heartbeat(ArchiveDbContext db, [FromBody] AgentHeartbeat? body, ILogger<Program> logger)
    {
        if (body?.AeTitle is null) return Results.BadRequest("Missing body or ae_title");
        var ae = body.AeTitle.ToUpper();
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.AeTitle == ae);

        if (agent is null)
        {
            agent = new Agent { AeTitle = ae, FirstSeen = DateTime.UtcNow };
            db.Agents.Add(agent);
        }

        agent.LastSeen          = DateTime.UtcNow;
        agent.InstancesReceived += body.InstancesDelta;
        if (body.StagingBacklog is { } backlog)
        {
            agent.StagingBacklog       = backlog;
            agent.StagingOldestSeconds = body.StagingOldestSeconds ?? 0;
            if (backlog > 0)
                logger.LogWarning("Agent [{Ae}] has {Backlog} staged instance(s) not yet stored (oldest {Age}s)",
                    ae, backlog, agent.StagingOldestSeconds);
        }
        if (body.StagingFreeBytes is { } free)
        {
            agent.StagingFreeBytes  = free;
            agent.StagingTotalBytes = body.StagingTotalBytes;
        }
        await db.SaveChangesAsync();

        var config = new Dictionary<string, int>();
        if (agent.ConfigInstanceConcurrency is int ic) config["instance_concurrency"] = ic;

        return Results.Ok(new { ok = true, config });
    }

    // ── Pending routes (polling endpoint for remote agents) ─────────────────────

    static async Task<IResult> PendingRoutes(
        ArchiveDbContext db,
        ILogger<Program> logger,
        [FromQuery(Name = "agent_ae")] string? agentAe)
    {
        if (string.IsNullOrEmpty(agentAe))
            return Results.BadRequest(new { error = "Missing agent_ae query parameter" });

        var ae = agentAe.ToUpper();

        // Atomically claim up to 5 published entries for this agent using raw ADO.NET
        // (EF Core's SqlQueryRaw cannot handle UPDATE ... RETURNING)
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();

        var claimedIds = new List<int>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE remote_routing_log
                SET status = 'claimed', claimed_at = NOW()
                WHERE id IN (
                    SELECT id FROM remote_routing_log
                    WHERE remote_agent_ae = @p0 AND status = 'published'
                      -- Cloud relay agents only see routes once the study is staged in Azure.
                      AND (relay_staged_at IS NOT NULL
                           OR NOT EXISTS (SELECT 1 FROM agents a WHERE a.ae_title = @p0
                                          AND a.cloud_relay_enabled AND a.relay_location_id IS NOT NULL))
                    ORDER BY published_at
                    LIMIT 5
                    FOR UPDATE SKIP LOCKED
                )
                RETURNING id
                """;
            var p = cmd.CreateParameter();
            p.ParameterName = "p0";
            p.Value = ae;
            cmd.Parameters.Add(p);

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                claimedIds.Add(reader.GetInt32(0));
        }

        if (claimedIds.Count == 0)
            return Results.Ok(Array.Empty<object>());

        // Fetch destination details for the claimed entries
        var entries = await db.RemoteRoutingLog
            .Include(r => r.Destination)
            .Where(r => claimedIds.Contains(r.Id))
            .ToListAsync();

        var result = entries.Select(e => new
        {
            id = e.Id,
            study_uid = e.StudyUid,
            destination_id = e.DestinationId,
            destination_ae_title = e.Destination?.AeTitle,
            destination_host = e.Destination?.Host,
            destination_port = e.Destination?.Port ?? 104,
            instance_count = e.InstanceCount,
            relay = e.RelayStagedAt is not null,
        }).ToList();

        logger.LogInformation("Agent {Ae} claimed {Count} pending route(s)", ae, result.Count);
        return Results.Ok(result);
    }

    // ── Study download for remote agents ────────────────────────────────────────

    static async Task<IResult> ListStudyInstances(ArchiveDbContext db, StorageLocationRegistry registry, string studyUid,
        [FromQuery(Name = "route_id")] int? routeId, CancellationToken ct)
    {
        // Cloud relay: the staged snapshot, each with a direct Azure download URL and the
        // SHA-256 of exactly the bytes the agent will receive.
        if (routeId is int rid && await RelayStagingService.DownloadUrlsAsync(db, registry, rid, ct) is { } relayed)
        {
            var meta = await db.Instances.AsNoTracking()
                .Where(i => i.Series.Exam.StudyUid == studyUid)
                .Select(i => new { i.InstanceUid, SeriesUid = i.Series.SeriesUid, Modality = i.Series.Modality ?? i.Series.Exam.Modality })
                .ToDictionaryAsync(i => i.InstanceUid, ct);
            return Results.Ok(relayed.Select(kv => new
            {
                instance_uid = kv.Key,
                size_bytes = kv.Value.Size,
                sha256 = kv.Value.Sha256,
                download_url = kv.Value.Url,
                download_sha256 = kv.Value.Sha256,
                series_uid = meta.GetValueOrDefault(kv.Key)?.SeriesUid,
                modality = meta.GetValueOrDefault(kv.Key)?.Modality,
            }));
        }

        var instances = await db.Instances
            .Where(i => i.Series.Exam.StudyUid == studyUid && i.Status == "stored")
            .Select(i => new
            {
                instance_uid = i.InstanceUid,
                blob_key = i.BlobKey,
                size_bytes = i.SizeBytes,
                sha256 = i.Sha256,
                series_uid = i.Series.SeriesUid,
                modality = i.Series.Modality ?? i.Series.Exam.Modality,
            })
            .ToListAsync();

        return Results.Ok(instances);
    }

    static async Task<IResult> DownloadInstance(
        ArchiveDbContext db,
        DicomArchive.Server.Services.StorageService storage,
        ILogger<Program> logger,
        string instanceUid,
        CancellationToken ct,
        [FromQuery(Name = "destination_id")] int? destinationId = null)
    {
        var instance = await db.Instances.AsNoTracking()
            .FirstOrDefaultAsync(i => i.InstanceUid == instanceUid && i.Status == "stored", ct);
        if (instance is null) return Results.NotFound(new { error = "Instance not found" });

        // Coercion rewrites header values, so a coercing destination can't take the stored
        // bytes as-is. Everything else streams straight from storage.
        if (destinationId is int destId)
        {
            var dest = await db.AeDestinations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == destId, ct);
            if (dest is not null && !string.IsNullOrEmpty(dest.CoercionAction) && !string.IsNullOrEmpty(dest.CoercionPrefix))
                return await CoercedDownloadAsync(storage, logger, instance.Blob(), instanceUid,
                    dest.CoercionAction, dest.CoercionPrefix, ct);
        }

        return await DicomBlobResults.FileAsync(storage, logger, instance.Blob(), $"{instanceUid}.dcm", ct);
    }

    /// <summary>
    /// Writes a coerced copy to a temp file (large pixel data is read on demand, never held in
    /// memory) and streams it; the temp file is deleted when the response stream closes.
    /// </summary>
    static async Task<IResult> CoercedDownloadAsync(
        DicomArchive.Server.Services.StorageService storage, ILogger logger, BlobRef blobRef,
        string instanceUid, string action, string prefix, CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"dcm_coerced_{Guid.NewGuid():N}.dcm");
        try
        {
            using (var blob = await storage.GetLocalFileAsync(blobRef, ct))
            {
                var dicomFile = await FellowOakDicom.DicomFile.OpenAsync(
                    blob.Path, FellowOakDicom.FileReadOption.ReadLargeOnDemand);
                CoercionService.Apply(dicomFile.Dataset, action, prefix);
                await dicomFile.SaveAsync(tmp);
            }

            var stream = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            return Results.Stream(stream, "application/dicom", $"{instanceUid}.dcm");
        }
        catch (FileNotFoundException ex)
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            logger.LogError("Indexed blob is missing from storage: {Blob} ({Error})", blobRef, ex.Message);
            return Results.Problem($"Stored file for this instance is missing ({blobRef.Key})", statusCode: 404);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    // ── Remote routing acknowledgment ────────────────────────────────────────────

    static async Task<IResult> AckRemoteRouting(
        ArchiveDbContext db, int id, ILogger<Program> logger)
    {
        var entry = await db.RemoteRoutingLog.FindAsync(id);
        if (entry is null) return Results.NotFound(new { error = "Remote routing entry not found" });

        entry.Status = "delivered";
        entry.CompletedAt = DateTime.UtcNow;
        entry.InstancesDelivered = entry.InstanceCount;
        await db.SaveChangesAsync();

        // Instances arrived while the agent was delivering — route the study again
        // once it is stable (the active-route unique index is free now).
        if (entry.ResendAfterAck)
        {
            db.RemoteRoutingLog.Add(new RemoteRoutingLogEntry
            {
                StudyUid       = entry.StudyUid,
                RuleId         = entry.RuleId,
                DestinationId  = entry.DestinationId,
                RemoteAgentAe  = entry.RemoteAgentAe,
                Status         = "waiting",
                LastInstanceAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            logger.LogInformation("Remote route {Id}: late instances arrived during delivery — study re-queued", id);
        }

        logger.LogInformation("Remote route {Id} acknowledged as delivered (study={StudyUid})", id, entry.StudyUid);
        return Results.Ok(new { ok = true });
    }

    public record RemoteFailure(string? Error, int? Delivered);

    /// <summary>
    /// The agent could not deliver every instance. The route stays claimed, so the stale-claim
    /// reset re-publishes it after 5 minutes (a natural back-off); the error is kept for the UI.
    /// </summary>
    static async Task<IResult> FailRemoteRouting(ArchiveDbContext db, int id, [FromBody] RemoteFailure? body, ILogger<Program> logger)
    {
        var entry = await db.RemoteRoutingLog.FindAsync(id);
        if (entry is null) return Results.NotFound(new { error = "Remote routing entry not found" });
        entry.LastError = body?.Error is { Length: > 0 } e ? e[..Math.Min(e.Length, 2000)] : "delivery failed";
        if (body?.Delivered is int n) entry.InstancesDelivered = n;
        await db.SaveChangesAsync();
        logger.LogWarning("Remote route {Id} (study {Study}) failed on agent {Agent}: {Error}",
            id, entry.StudyUid, entry.RemoteAgentAe, entry.LastError);
        return Results.Ok(new { ok = true });
    }

    // ── Remote routing log ───────────────────────────────────────────────────────

    static async Task<IResult> RemoteRoutingLog(ArchiveDbContext db, int limit = 50)
    {
        var log = await db.RemoteRoutingLog
            .Include(r => r.Destination)
            .Include(r => r.Rule)
            .OrderByDescending(r => r.PublishedAt)
            .Take(Math.Min(limit, 200))
            .Select(r => new
            {
                r.Id, r.StudyUid, r.RemoteAgentAe, r.Status,
                r.InstanceCount, r.InstancesDelivered,
                r.LastError, r.PublishedAt, r.CompletedAt,
                DestinationName = r.Destination != null ? r.Destination.Name : null,
                RuleName = r.Rule != null ? r.Rule.Name : null,
            })
            .ToListAsync();
        return Results.Ok(log);
    }

    // ── Manual routing (unchanged, no auth required) ───────────────────────────

    static async Task<IResult> RouteInstance(
        RouterService router, RoutingQueueSignal queueSignal, string instanceUid, int destId)
    {
        var (ok, error) = await router.RouteInstanceAsync(instanceUid, destId);
        if (!ok) return Results.NotFound(new { ok = false, error });
        queueSignal.Notify();
        return Results.Ok(new { ok = true, message = $"Routing {instanceUid} queued" });
    }

    static async Task<IResult> RouteStudy(
        RouterService router, RoutingQueueSignal queueSignal, string studyUid, int destId)
    {
        var (ok, error, queued) = await router.RouteStudyAsync(studyUid, destId);
        if (!ok) return Results.NotFound(new { ok = false, error });
        queueSignal.Notify();
        return Results.Ok(new { ok = true, queued, message = $"Routing study {studyUid} queued" });
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    internal static string? NormaliseSex(string? val)
    {
        var v = val?.Trim().ToUpperInvariant();
        return v is "M" or "F" or "O" ? v : null;
    }

    internal static DateOnly? ParseDate(string? val)
    {
        if (string.IsNullOrEmpty(val) || val.Length != 8) return null;
        if (int.TryParse(val[..4], out var y) &&
            int.TryParse(val[4..6], out var m) &&
            int.TryParse(val[6..8], out var d))
        {
            try { return new DateOnly(y, m, d); }
            catch { return null; }
        }
        return null;
    }
}

// ── Request DTOs ──────────────────────────────────────────────────────────────

public record PrepareRequest
{
    public string? AeTitle { get; init; }
    public string? SendingAe { get; init; }
    public string? PatientId { get; init; }
    public string? PatientName { get; init; }
    /// <summary>(0010,0021) Issuer of Patient ID, or the agent's DEFAULT_PATIENT_ID_ISSUER.</summary>
    public string? IssuerOfPatientId { get; init; }
    public string? PatientBirthDate { get; init; }
    public string? PatientSex { get; init; }
    public string? StudyUid { get; init; }
    public string? StudyDate { get; init; }
    public string? SeriesUid { get; init; }
    public string? InstanceUid { get; init; }
    public string? Modality { get; init; }
    public string? BodyPart { get; init; }
    public long? FileSizeBytes { get; init; }
    public string? Sha256 { get; init; }
    // Exam-level
    public string? StudyDescription { get; init; }
    public string? AccessionNumber { get; init; }
    public string? ReferringPhysician { get; init; }
    // Series-level
    public int? SeriesNumber { get; init; }
    public string? SeriesDescription { get; init; }
    public string? Laterality { get; init; }
    public string? ViewPosition { get; init; }
    // Instance-level
    public int? InstanceNumber { get; init; }
    public string? TransferSyntax { get; init; }
    public int? Rows { get; init; }
    public int? Columns { get; init; }
    public string? SopClassUid { get; init; }
}

public record ConfirmRequest
{
    public int InstanceId { get; init; }
    public string? Sha256 { get; init; }
}


/// <summary>
/// The archive's patient key: PatientID qualified by its issuer (assigning authority).
/// Instances without a usable PatientID get a per-study placeholder so unrelated
/// studies are never merged into one "UNKNOWN" patient.
/// </summary>
public readonly record struct PatientIdentity(string PatientId, string Issuer, bool Missing)
{
    public const string MissingIssuerPrefix = "urn:missing-patient-id:";

    public static PatientIdentity Resolve(PrepareRequest body) =>
        Resolve(body.PatientId, body.IssuerOfPatientId, body.StudyUid ?? body.InstanceUid);

    /// <summary>Shared by live ingest and the bulk importer so both file patients identically.</summary>
    public static PatientIdentity Resolve(string? patientId, string? issuer, string? studyUid)
    {
        var pid = patientId?.Trim();
        if (string.IsNullOrEmpty(pid) || pid.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase))
            return new("UNKNOWN", MissingIssuerPrefix + (studyUid ?? ""), true);
        return new(pid, issuer?.Trim() ?? "", false);
    }
}
