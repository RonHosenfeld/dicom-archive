using System.Data;
using System.Data.Common;
using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services;

/// <summary>
/// Purges cache agents' exams by age (retention days) and by capacity (watermarks), only when
/// safe (see <see cref="RetentionPlanner.Gate"/>). Index rows are kept with status 'purged'.
///
/// Runs every <c>RETENTION_INTERVAL_MINUTES</c> (default 60) and on demand (<see cref="Trigger"/>).
/// Set <c>RETENTION_ENABLED=false</c> to stop all automatic purging (preview still works).
/// </summary>
public sealed class RetentionService(
    IServiceScopeFactory scopes, IConfiguration config, ILogger<RetentionService> logger) : BackgroundService
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    public DateTime? LastRunAt { get; private set; }
    public string? LastRunSummary { get; private set; }
    public bool Enabled => !string.Equals(config["RETENTION_ENABLED"], "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Requests an immediate run.</summary>
    public void Trigger()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { /* already pending */ }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, config.GetValue("RETENTION_INTERVAL_MINUTES", 60)));
        // Let startup (schema, registry) settle before the first pass.
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (Enabled)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await RunAsync(scope.ServiceProvider, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogError(ex, "Retention run failed"); }
            }
            try { await _wake.WaitAsync(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public sealed record PlanContext(
        RetentionPlan Plan,
        IReadOnlyList<PurgeCandidate> Candidates,
        IReadOnlyDictionary<int, LocationUsage> Usage,
        IReadOnlyDictionary<string, AgentRetention> Policies);

    /// <summary>Works out what retention would purge right now, without changing anything.</summary>
    public static async Task<PlanContext> BuildPlanAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<ArchiveDbContext>();
        var registry = services.GetRequiredService<StorageLocationRegistry>();
        registry.Reload();

        var cacheAgents = await db.Agents.AsNoTracking()
            .Where(a => a.ArchiveMode == AgentArchiveMode.Cache)
            .Select(a => new { a.AeTitle, a.RetentionDays, a.PurgeRequiresDelivery })
            .ToListAsync(ct);
        var policies = cacheAgents.ToDictionary(a => a.AeTitle, a => new AgentRetention(a.RetentionDays, a.PurgeRequiresDelivery));
        var cacheLocations = registry.All.Where(e => e.Location.Role == StorageLocationRole.Cache).ToList();
        if (policies.Count == 0 || cacheLocations.Count == 0)
            return new PlanContext(new RetentionPlan([], [], []), [], new Dictionary<int, LocationUsage>(), policies);

        var locIds = cacheLocations.Select(e => e.Location.Id).ToArray();
        var candidates = await LoadCandidatesAsync(db, locIds, policies.Keys.ToArray(), ct);

        var usage = new Dictionary<int, LocationUsage>();
        foreach (var e in cacheLocations)
        {
            var loc = e.Location;
            if (loc.CapacityBytes is { } cap)
            {
                var used = await db.Instances.Where(i => i.StorageLocationId == loc.Id && i.Status == "stored")
                    .SumAsync(i => i.SizeBytes ?? 0, ct);
                usage[loc.Id] = new LocationUsage(loc.Id, used, cap, loc.HighWatermarkPct, loc.LowWatermarkPct);
            }
            else
            {
                // No quota: the disk itself is the limit (local / NAS only).
                var probe = await e.Store.ProbeAsync(ct);
                if (probe is { TotalBytes: { } total, FreeBytes: { } free })
                    usage[loc.Id] = new LocationUsage(loc.Id, total - free, total, loc.HighWatermarkPct, loc.LowWatermarkPct);
            }
        }

        var plan = RetentionPlanner.Plan(candidates, policies, usage, DateTime.UtcNow);
        return new PlanContext(plan, candidates, usage, policies);
    }

    private static async Task<List<PurgeCandidate>> LoadCandidatesAsync(
        ArchiveDbContext db, int[] locationIds, string[] agentAes, CancellationToken ct)
    {
        const string sql = """
            WITH grp AS (
                SELECT i.receiving_ae, i.storage_location_id, s.exam_id,
                       MAX(i.received_at) AS last_received, COUNT(*) AS n,
                       SUM(COALESCE(i.size_bytes, 0)) AS bytes, array_agg(i.id) AS ids
                FROM instances i JOIN series s ON s.id = i.series_id
                WHERE i.status = 'stored'
                  AND i.storage_location_id = ANY(@locs)
                  AND i.receiving_ae = ANY(@aes)
                GROUP BY 1, 2, 3
            )
            SELECT g.receiving_ae, g.storage_location_id, g.exam_id, e.study_uid, g.last_received, g.n, g.bytes,
                   (SELECT COUNT(*) FROM routing_log rl WHERE rl.instance_id = ANY(g.ids) AND rl.status IN ('queued','sending','failed')),
                   (SELECT COUNT(*) FROM routing_log rl WHERE rl.instance_id = ANY(g.ids) AND rl.status = 'dead'),
                   (SELECT COUNT(*) FROM routing_log rl WHERE rl.instance_id = ANY(g.ids) AND rl.status = 'success'),
                   EXISTS (SELECT 1 FROM remote_routing_log r WHERE r.study_uid = e.study_uid AND r.status IN ('waiting','published','claimed')),
                   EXISTS (SELECT 1 FROM remote_routing_log r WHERE r.study_uid = e.study_uid AND r.status = 'delivered'),
                   e.legal_hold
            FROM grp g JOIN exams e ON e.id = g.exam_id
            """;
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        Add(cmd, "locs", locationIds);
        Add(cmd, "aes", agentAes);

        var list = new List<PurgeCandidate>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new PurgeCandidate(
                AgentAe: r.GetString(0), LocationId: r.GetInt32(1), ExamId: r.GetInt32(2), StudyUid: r.GetString(3),
                LastReceived: r.IsDBNull(4) ? DateTime.MinValue : r.GetFieldValue<DateTime>(4),
                Instances: (int)r.GetInt64(5), Bytes: Convert.ToInt64(r.GetValue(6)),
                PendingRoutes: (int)r.GetInt64(7), DeadRoutes: (int)r.GetInt64(8), DeliveredRoutes: (int)r.GetInt64(9),
                RemoteRouteActive: r.GetBoolean(10), RemoteDelivered: r.GetBoolean(11), LegalHold: r.GetBoolean(12)));
        }
        return list;
    }

    private static void Add(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    /// <summary>Plans and executes one retention pass.</summary>
    public async Task RunAsync(IServiceProvider services, CancellationToken ct)
    {
        var ctx = await BuildPlanAsync(services, ct);
        var db = services.GetRequiredService<ArchiveDbContext>();
        var storage = services.GetRequiredService<StorageService>();

        int exams = 0, instances = 0, failed = 0;
        long bytes = 0;
        foreach (var d in ctx.Plan.Purge)
        {
            if (ct.IsCancellationRequested) break;
            var (n, b, f) = await PurgeExamAsync(db, storage, d, ct);
            if (n > 0) { exams++; instances += n; bytes += b; }
            failed += f;
        }

        foreach (var locId in ctx.Plan.LocationsStillAboveHigh)
            logger.LogWarning("Cache location {Id} is above its high watermark and nothing more is safe to purge " +
                              "(see the Storage page for blocked exams)", locId);

        LastRunAt = DateTime.UtcNow;
        LastRunSummary = $"{exams} exam(s), {instances} instance(s), {bytes} bytes purged; " +
                         $"{ctx.Plan.Blocked.Count} blocked; {failed} delete failure(s)";
        if (exams > 0 || failed > 0)
            logger.LogInformation("Retention: {Summary}", LastRunSummary);
    }

    /// <summary>
    /// Purges one exam's instances for one cache agent. Each instance is re-checked atomically
    /// (still stored here, nothing routing it, no newer arrival), marked 'purging', its file
    /// deleted, then marked 'purged'. If the delete fails the instance goes back to 'stored'.
    /// </summary>
    private async Task<(int Instances, long Bytes, int Failed)> PurgeExamAsync(
        ArchiveDbContext db, StorageService storage, PurgeDecision d, CancellationToken ct)
    {
        var c = d.Candidate;
        var claimed = await db.Database.SqlQueryRaw<ClaimedRow>("""
            UPDATE instances i SET status = 'purging'
            FROM series s
            WHERE s.id = i.series_id AND s.exam_id = {0}
              AND i.status = 'stored' AND i.storage_location_id = {1} AND i.receiving_ae = {2}
              AND i.received_at <= {3}
              AND NOT EXISTS (SELECT 1 FROM routing_log rl WHERE rl.instance_id = i.id
                              AND rl.status IN ('queued','sending','failed'))
              AND NOT EXISTS (SELECT 1 FROM exams e WHERE e.id = s.exam_id AND e.legal_hold)
            RETURNING i.id AS "Id", i.blob_key AS "BlobKey", i.size_bytes AS "SizeBytes"
            """, c.ExamId, c.LocationId, c.AgentAe, c.LastReceived).ToListAsync(ct);
        if (claimed.Count == 0) return (0, 0, 0);

        var purged = new List<int>();
        var restore = new List<int>();
        long bytes = 0;
        foreach (var row in claimed)
        {
            try
            {
                await storage.DeleteAsync(new BlobRef(c.LocationId, row.BlobKey), ct);
                purged.Add(row.Id);
                bytes += row.SizeBytes ?? 0;
            }
            catch (Exception ex)
            {
                restore.Add(row.Id);
                logger.LogWarning("Retention: could not delete {Key} in location {Loc}: {Error}", row.BlobKey, c.LocationId, ex.Message);
            }
        }

        var now = DateTime.UtcNow;
        if (purged.Count > 0)
            await db.Instances.Where(i => purged.Contains(i.Id) && i.Status == "purging")
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, "purged").SetProperty(i => i.PurgedAt, now), ct);
        if (restore.Count > 0)
            await db.Instances.Where(i => restore.Contains(i.Id) && i.Status == "purging")
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, "stored"), ct);

        if (purged.Count > 0)
            await StorageAudit.LogAsync(db, StorageAudit.Purged, "retention", agentAe: c.AgentAe, locationId: c.LocationId,
                studyUid: c.StudyUid, instances: purged.Count, bytes: bytes,
                detail: d.Reason == PurgeReason.Age ? "retention period elapsed" : "cache above high watermark", ct: ct);
        return (purged.Count, bytes, restore.Count);
    }

    private sealed record ClaimedRow(int Id, string BlobKey, long? SizeBytes);

    /// <summary>
    /// Instances left in 'purging' by a crash mid-purge: the file may or may not still exist.
    /// Called on startup; restores those whose file is still there and completes the rest.
    /// </summary>
    public static async Task RecoverInterruptedAsync(IServiceProvider services, ILogger logger, CancellationToken ct = default)
    {
        var db = services.GetRequiredService<ArchiveDbContext>();
        var storage = services.GetRequiredService<StorageService>();
        var stuck = await db.Instances.Where(i => i.Status == "purging")
            .Select(i => new { i.Id, i.StorageLocationId, i.BlobKey }).ToListAsync(ct);
        foreach (var s in stuck)
        {
            bool exists;
            try { exists = await storage.ExistsAsync(new BlobRef(s.StorageLocationId, s.BlobKey), ct); }
            catch { exists = true; }   // can't tell: keep the instance
            await db.Instances.Where(i => i.Id == s.Id && i.Status == "purging")
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.Status, exists ? "stored" : "purged")
                                          .SetProperty(i => i.PurgedAt, exists ? null : DateTime.UtcNow), ct);
        }
        if (stuck.Count > 0)
            logger.LogInformation("Retention: recovered {Count} instance(s) left mid-purge", stuck.Count);
    }
}
