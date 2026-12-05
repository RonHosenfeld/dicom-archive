using System.Text.RegularExpressions;
using DicomArchive.Server.Data;
using DicomArchive.Server.Services;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Endpoints;

/// <summary>
/// Storage locations, per-agent storage policy, legal hold and the storage audit trail.
///
///   GET   /api/storage/locations                    locations (+ indexed usage)
///   POST  /api/storage/locations                    add a NAS folder (under STORAGE_ALLOWED_ROOTS) or Azure container
///   PATCH /api/storage/locations/{id}               description, role, status, capacity, watermarks
///   POST  /api/storage/locations/{id}/make-default  fallback location for agents without a policy
///   POST  /api/storage/locations/{id}/probe         write probe + free space
///   PUT   /api/agents/{id}/storage-policy           archive mode, location, retention, cloud relay
///   POST  /api/studies/{studyUid}/legal-hold        { hold, reason }
///   GET   /api/storage/events                       audit trail
/// </summary>
public static partial class StorageEndpoints
{
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex NameRegex();

    // Azure container naming rules: 3-63 chars, lowercase letters, digits and single hyphens.
    [GeneratedRegex("^(?!-)(?!.*--)[a-z0-9-]{3,63}(?<!-)$")]
    private static partial Regex ContainerRegex();

    public static void Map(WebApplication app)
    {
        app.MapGet  ("/api/storage/locations", ListLocations);
        app.MapPost ("/api/storage/locations", CreateLocation);
        app.MapPatch("/api/storage/locations/{id:int}", UpdateLocation);
        app.MapPost ("/api/storage/locations/{id:int}/make-default", MakeDefault);
        app.MapPost ("/api/storage/locations/{id:int}/probe", Probe);
        app.MapPut  ("/api/agents/{id:int}/storage-policy", PutAgentPolicy);
        app.MapPost ("/api/studies/{studyUid}/legal-hold", SetLegalHold);
        app.MapGet  ("/api/storage/events", ListEvents);
        app.MapGet  ("/api/storage/migrations", ListMigrations);
        app.MapPost ("/api/storage/migrations", CreateMigration);
        app.MapGet  ("/api/storage/migrations/{id:int}", GetMigration);
        app.MapGet  ("/api/storage/migrations/{id:int}/items", MigrationItems);
        app.MapPost ("/api/storage/migrations/{id:int}/pause",  (ArchiveDbContext db, int id) => SetMigrationStatus(db, id, StorageMigrationStatus.Paused,
            [StorageMigrationStatus.Queued, StorageMigrationStatus.Running]));
        app.MapPost ("/api/storage/migrations/{id:int}/resume", (ArchiveDbContext db, int id) => SetMigrationStatus(db, id, StorageMigrationStatus.Running,
            [StorageMigrationStatus.Paused]));
        app.MapPost ("/api/storage/migrations/{id:int}/cancel", (ArchiveDbContext db, int id) => SetMigrationStatus(db, id, StorageMigrationStatus.Cancelled,
            [StorageMigrationStatus.Queued, StorageMigrationStatus.Running, StorageMigrationStatus.Paused]));
        app.MapPost ("/api/storage/migrations/{id:int}/retry-failed", RetryFailed);
        app.MapGet  ("/api/storage/report", Report);
        app.MapGet  ("/api/storage/retention/preview", RetentionPreview);
        app.MapPost ("/api/storage/retention/run", (RetentionService retention) =>
        {
            if (!retention.Enabled)
                return Results.BadRequest(new { error = "Retention is disabled on this server (RETENTION_ENABLED=false)" });
            retention.Trigger();
            return Results.Accepted();
        });
    }

    public record LocationIn(
        string Name, string Kind, string? RootPath, string? AzureContainer, string? ConnectionKey,
        string Role = StorageLocationRole.Archive, long? CapacityBytes = null,
        int HighWatermarkPct = 90, int LowWatermarkPct = 80, string? Description = null);

    public record LocationPatch(
        string? Description, string? Role, string? Status, long? CapacityBytes, bool? ClearCapacity,
        int? HighWatermarkPct, int? LowWatermarkPct);

    public record LegalHoldIn(bool Hold, string? Reason);

    public record MigrationIn(
        int SourceLocationId, int TargetLocationId, string? AgentAe,
        bool DeleteSource = true, int SourceDeleteGraceMinutes = 60, int Concurrency = 4, bool DryRun = false);

    /// <summary>Location as the API shows it: config-managed rows report their effective backend.</summary>
    static object Shape(StorageLocation stored, StorageLocationRegistry registry, Dictionary<int, (long Count, long Bytes)> usage,
        Dictionary<int, List<string>> agentsByLocation)
    {
        StorageLocation eff;
        try { eff = registry.Get(stored.Id).Location; }
        catch (InvalidOperationException) { eff = stored; }   // misconfigured: show what is stored
        var u = usage.GetValueOrDefault(stored.Id);
        return new
        {
            eff.Id, eff.Name, eff.Kind, eff.RootPath, eff.AzureContainer, eff.ConnectionKey, eff.Role, eff.Status,
            eff.CapacityBytes, eff.HighWatermarkPct, eff.LowWatermarkPct, eff.IsDefault, eff.ConfigManaged,
            eff.Description, eff.CreatedAt, eff.UpdatedAt,
            InstanceCount = u.Count,
            StoredBytes   = u.Bytes,
            Agents        = agentsByLocation.GetValueOrDefault(stored.Id) ?? [],
        };
    }

    static async Task<Dictionary<int, (long Count, long Bytes)>> UsageAsync(ArchiveDbContext db, CancellationToken ct)
    {
        var defaultId = await db.StorageLocations.Where(l => l.IsDefault).Select(l => (int?)l.Id).FirstOrDefaultAsync(ct);
        var rows = await db.Instances.AsNoTracking()
            .Where(i => i.Status == "stored" && !i.BlobKey.StartsWith(StorageVolumeRegistry.Scheme))
            .GroupBy(i => i.StorageLocationId)
            .Select(g => new { Id = g.Key, Count = g.LongCount(), Bytes = g.Sum(i => i.SizeBytes ?? 0) })
            .ToListAsync(ct);
        var map = new Dictionary<int, (long, long)>();
        foreach (var r in rows)
        {
            var id = r.Id ?? defaultId;
            if (id is null) continue;
            var cur = map.GetValueOrDefault(id.Value);
            map[id.Value] = (cur.Item1 + r.Count, cur.Item2 + r.Bytes);
        }
        return map;
    }

    static async Task<Dictionary<int, List<string>>> AgentsByLocationAsync(ArchiveDbContext db, CancellationToken ct)
    {
        var defaultId = await db.StorageLocations.Where(l => l.IsDefault).Select(l => (int?)l.Id).FirstOrDefaultAsync(ct);
        var agents = await db.Agents.AsNoTracking().Select(a => new { a.AeTitle, a.StorageLocationId, a.RelayLocationId, a.CloudRelayEnabled }).ToListAsync(ct);
        var map = new Dictionary<int, List<string>>();
        foreach (var a in agents)
        {
            if ((a.StorageLocationId ?? defaultId) is int id)
                (map.TryGetValue(id, out var l) ? l : map[id] = []).Add(a.AeTitle);
            if (a.CloudRelayEnabled && a.RelayLocationId is int rid)
                (map.TryGetValue(rid, out var r) ? r : map[rid] = []).Add($"{a.AeTitle} (relay)");
        }
        return map;
    }

    static async Task<IResult> ListLocations(ArchiveDbContext db, StorageLocationRegistry registry, CancellationToken ct)
    {
        var rows = await db.StorageLocations.AsNoTracking().OrderByDescending(l => l.IsDefault).ThenBy(l => l.Name).ToListAsync(ct);
        var usage = await UsageAsync(db, ct);
        var agents = await AgentsByLocationAsync(db, ct);
        return Results.Ok(rows.Select(r => Shape(r, registry, usage, agents)));
    }

    static string? ValidateWatermarks(int high, int low) =>
        high is < 1 or > 99 || low is < 1 or > 99 || low >= high
            ? "Watermarks must be 1-99 with low_watermark_pct below high_watermark_pct"
            : null;

    static async Task<IResult> CreateLocation(HttpContext ctx, ArchiveDbContext db, StorageLocationRegistry registry,
        IConfiguration config, LocationIn body, CancellationToken ct)
    {
        if (!NameRegex().IsMatch(body.Name ?? ""))
            return Results.BadRequest(new { error = "name must be 1-64 characters: letters, digits, '-' or '_'" });
        var kind = (body.Kind ?? "").Trim().ToLowerInvariant();
        if (!StorageLocationKind.All.Contains(kind))
            return Results.BadRequest(new { error = "kind must be 'local' or 'azure'" });
        var role = (body.Role ?? "").Trim().ToLowerInvariant();
        if (!StorageLocationRole.All.Contains(role))
            return Results.BadRequest(new { error = "role must be 'archive', 'cache' or 'relay'" });
        if (role == StorageLocationRole.Relay && kind != StorageLocationKind.Azure)
            return Results.BadRequest(new { error = "A relay location must be an Azure container" });
        if (ValidateWatermarks(body.HighWatermarkPct, body.LowWatermarkPct) is { } wmError)
            return Results.BadRequest(new { error = wmError });
        if (body.CapacityBytes is <= 0)
            return Results.BadRequest(new { error = "capacity_bytes must be positive (or omitted)" });
        if (await db.StorageLocations.AnyAsync(l => l.Name == body.Name, ct))
            return Results.Conflict(new { error = $"Location '{body.Name}' already exists" });

        var loc = new StorageLocation
        {
            Name = body.Name!, Kind = kind, Role = role, Status = StorageLocationStatus.Active,
            CapacityBytes = body.CapacityBytes, HighWatermarkPct = body.HighWatermarkPct, LowWatermarkPct = body.LowWatermarkPct,
            Description = body.Description, CreatedAt = DateTime.UtcNow,
        };

        IBlobStore store;
        if (kind == StorageLocationKind.Local)
        {
            // The API is not authenticated: the server writes (and later deletes) files only
            // under folders an administrator has explicitly allowed in server configuration.
            var allowed = (config["STORAGE_ALLOWED_ROOTS"] ?? "")
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
                .ToList();
            if (allowed.Count == 0)
                return Results.BadRequest(new { error = "Adding NAS / folder locations is disabled: set STORAGE_ALLOWED_ROOTS on the server" });
            if (string.IsNullOrWhiteSpace(body.RootPath) || !Path.IsPathFullyQualified(body.RootPath))
                return Results.BadRequest(new { error = "root_path must be an absolute path (e.g. D:\\Dicom or \\\\nas\\share\\dicom)" });
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(body.RootPath));
            if (!allowed.Any(a => root == a || root.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                return Results.BadRequest(new { error = $"root_path must be inside one of STORAGE_ALLOWED_ROOTS ({string.Join(", ", allowed)})" });
            if (await db.StorageLocations.AnyAsync(l => l.RootPath == root, ct))
                return Results.Conflict(new { error = $"Another location already uses {root}" });
            loc.RootPath = root;
            store = new LocalBlobStore(root);
        }
        else
        {
            var container = (body.AzureContainer ?? "").Trim();
            if (!ContainerRegex().IsMatch(container))
                return Results.BadRequest(new { error = "azure_container must be 3-63 lowercase letters, digits or hyphens" });
            var key = string.IsNullOrWhiteSpace(body.ConnectionKey) ? null : body.ConnectionKey.Trim();
            if (registry.ResolveAzureConnectionString(key) is null)
                return Results.BadRequest(new { error = key is null
                    ? "No default Azure connection on the server (ConnectionStrings:blobs or AZURE_STORAGE_CONNECTION_STRING)"
                    : $"Server setting '{key}' (holding the Azure connection string) is not configured" });
            loc.AzureContainer = container;
            loc.ConnectionKey = key;
            store = new AzureBlobStore(() => registry.CreateContainerClient(key, container));
        }

        // Refuse a location the server cannot actually write to.
        var probe = await store.ProbeAsync(ct);
        if (!probe.Writable)
            return Results.BadRequest(new { error = $"The server cannot write to this location: {probe.Error}" });

        db.StorageLocations.Add(loc);
        await db.SaveChangesAsync(ct);
        registry.Reload();
        await StorageAudit.LogAsync(db, StorageAudit.LocationCreated, StorageAudit.ActorOf(ctx), locationId: loc.Id,
            detail: $"{loc.Name}: {kind} {loc.RootPath ?? loc.AzureContainer}, role {role}", ct: ct);
        return Results.Created($"/api/storage/locations/{loc.Id}", loc);
    }

    static async Task<IResult> UpdateLocation(HttpContext ctx, ArchiveDbContext db, StorageLocationRegistry registry,
        int id, LocationPatch body, CancellationToken ct)
    {
        var loc = await db.StorageLocations.FindAsync([id], ct);
        if (loc is null) return Results.NotFound();
        var changes = new List<string>();

        var agentsWriting = await db.Agents.Where(a => a.StorageLocationId == id || (loc.IsDefault && a.StorageLocationId == null))
            .Select(a => a.AeTitle).ToListAsync(ct);
        var agentsRelaying = await db.Agents.Where(a => a.CloudRelayEnabled && a.RelayLocationId == id)
            .Select(a => a.AeTitle).ToListAsync(ct);

        if (body.Role is { } role && role != loc.Role)
        {
            role = role.Trim().ToLowerInvariant();
            if (!StorageLocationRole.All.Contains(role))
                return Results.BadRequest(new { error = "role must be 'archive', 'cache' or 'relay'" });
            if (loc.IsDefault)
                return Results.BadRequest(new { error = "The default location must stay an archive location" });
            if (agentsWriting.Count > 0 || agentsRelaying.Count > 0)
                return Results.BadRequest(new { error = $"Location is in use by agent(s) {string.Join(", ", agentsWriting.Concat(agentsRelaying))}; repoint them first" });
            if (role == StorageLocationRole.Relay && loc.Kind != StorageLocationKind.Azure)
                return Results.BadRequest(new { error = "A relay location must be an Azure container" });
            changes.Add($"role {loc.Role} → {role}");
            loc.Role = role;
        }

        if (body.Status is { } status && status != loc.Status)
        {
            status = status.Trim().ToLowerInvariant();
            if (!StorageLocationStatus.All.Contains(status))
                return Results.BadRequest(new { error = "status must be 'active', 'read_only' or 'retired'" });
            if (loc.IsDefault && status != StorageLocationStatus.Active)
                return Results.BadRequest(new { error = "The default location must stay active; make another location the default first" });
            if (status != StorageLocationStatus.Active && (agentsWriting.Count > 0 || agentsRelaying.Count > 0))
                return Results.BadRequest(new { error = $"Agent(s) {string.Join(", ", agentsWriting.Concat(agentsRelaying))} still write here; repoint them first" });
            if (status == StorageLocationStatus.Retired)
            {
                var remaining = await db.Instances.CountAsync(i => i.StorageLocationId == id && i.Status != "purged", ct);
                if (remaining > 0)
                    return Results.BadRequest(new { error = $"{remaining} instance(s) still live here; migrate them before retiring the location" });
            }
            changes.Add($"status {loc.Status} → {status}");
            loc.Status = status;
        }

        if (body.ClearCapacity == true) { loc.CapacityBytes = null; changes.Add("capacity cleared"); }
        else if (body.CapacityBytes is { } cap)
        {
            if (cap <= 0) return Results.BadRequest(new { error = "capacity_bytes must be positive" });
            loc.CapacityBytes = cap; changes.Add($"capacity {cap} bytes");
        }

        var high = body.HighWatermarkPct ?? loc.HighWatermarkPct;
        var low = body.LowWatermarkPct ?? loc.LowWatermarkPct;
        if (ValidateWatermarks(high, low) is { } wmError) return Results.BadRequest(new { error = wmError });
        if (high != loc.HighWatermarkPct || low != loc.LowWatermarkPct) changes.Add($"watermarks {low}%/{high}%");
        loc.HighWatermarkPct = high;
        loc.LowWatermarkPct = low;
        if (body.Description is not null) loc.Description = body.Description;

        loc.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        registry.Reload();
        if (changes.Count > 0)
            await StorageAudit.LogAsync(db, StorageAudit.LocationChanged, StorageAudit.ActorOf(ctx), locationId: id,
                detail: $"{loc.Name}: {string.Join(", ", changes)}", ct: ct);
        return Results.Ok(loc);
    }

    static async Task<IResult> MakeDefault(HttpContext ctx, ArchiveDbContext db, StorageLocationRegistry registry, int id, CancellationToken ct)
    {
        var loc = await db.StorageLocations.FindAsync([id], ct);
        if (loc is null) return Results.NotFound();
        if (loc.IsDefault) return Results.Ok(loc);
        if (loc.Role != StorageLocationRole.Archive || loc.Status != StorageLocationStatus.Active)
            return Results.BadRequest(new { error = "The default location must be an active archive location" });

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Agents without an explicit location followed the old default: pin them to it, so
        // changing the default never silently moves where an existing agent writes.
        var oldDefault = await db.StorageLocations.FirstAsync(l => l.IsDefault, ct);
        await db.Agents.Where(a => a.StorageLocationId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.StorageLocationId, oldDefault.Id), ct);
        await db.StorageLocations.Where(l => l.IsDefault)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.IsDefault, false), ct);
        await db.StorageLocations.Where(l => l.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.IsDefault, true), ct);
        await tx.CommitAsync(ct);
        registry.Reload();
        await StorageAudit.LogAsync(db, StorageAudit.LocationChanged, StorageAudit.ActorOf(ctx), locationId: id,
            detail: $"default location {oldDefault.Name} → {loc.Name}", ct: ct);
        return Results.Ok(new { ok = true });
    }

    static async Task<IResult> Probe(StorageLocationRegistry registry, int id, CancellationToken ct)
    {
        registry.Reload();
        StorageLocationRegistry.Entry entry;
        try { entry = registry.Get(id); }
        catch (InvalidOperationException ex) { return Results.NotFound(new { error = ex.Message }); }
        return Results.Ok(await entry.Store.ProbeAsync(ct));
    }

    static async Task<IResult> PutAgentPolicy(HttpContext ctx, ArchiveDbContext db, StorageLocationRegistry registry,
        int id, AgentStoragePolicyIn body, CancellationToken ct)
    {
        var agent = await db.Agents.FindAsync([id], ct);
        if (agent is null) return Results.NotFound();

        registry.Reload();
        LocationInfo? Info(int? locId)
        {
            if (locId is null) return null;
            try { return LocationInfo.From(registry.Get(locId).Location); }
            catch (InvalidOperationException) { return null; }
        }
        var policy = body with { ArchiveMode = (body.ArchiveMode ?? "").Trim().ToLowerInvariant() };
        var error = StoragePolicy.Validate(policy, Info(policy.StorageLocationId),
            LocationInfo.From(registry.Default.Location), Info(policy.RelayLocationId));
        if (error is not null) return Results.BadRequest(new { error });

        var before = Describe(agent, registry);
        agent.ArchiveMode = policy.ArchiveMode;
        agent.StorageLocationId = policy.StorageLocationId;
        agent.RetentionDays = policy.ArchiveMode == AgentArchiveMode.Cache ? policy.RetentionDays : null;
        agent.PurgeRequiresDelivery = policy.PurgeRequiresDelivery;
        agent.CloudRelayEnabled = policy.CloudRelayEnabled;
        agent.RelayLocationId = policy.CloudRelayEnabled ? policy.RelayLocationId : null;
        agent.PolicyUpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var after = Describe(agent, registry);
        if (after != before)
            await StorageAudit.LogAsync(db, StorageAudit.PolicyChanged, StorageAudit.ActorOf(ctx), agentAe: agent.AeTitle,
                locationId: agent.StorageLocationId, detail: $"{before} → {after}", ct: ct);
        return Results.Ok(agent);
    }

    static string Describe(Agent a, StorageLocationRegistry registry)
    {
        string Name(int? id)
        {
            try { return registry.Get(id).Location.Name; }
            catch (InvalidOperationException) { return $"#{id}"; }
        }
        var s = $"{a.ArchiveMode} @ {Name(a.StorageLocationId)}";
        if (a.ArchiveMode == AgentArchiveMode.Cache)
            s += $", retention {(a.RetentionDays is { } d ? $"{d}d" : "capacity only")}, {(a.PurgeRequiresDelivery ? "after delivery" : "delivery not required")}";
        if (a.CloudRelayEnabled) s += $", relay via {Name(a.RelayLocationId)}";
        return s;
    }

    static async Task<IResult> SetLegalHold(HttpContext ctx, ArchiveDbContext db, string studyUid, LegalHoldIn body, CancellationToken ct)
    {
        var exam = await db.Exams.FirstOrDefaultAsync(e => e.StudyUid == studyUid, ct);
        if (exam is null) return Results.NotFound();
        if (body.Hold && string.IsNullOrWhiteSpace(body.Reason))
            return Results.BadRequest(new { error = "A reason is required to place a legal hold" });
        if (exam.LegalHold == body.Hold) return Results.Ok(new { exam.StudyUid, exam.LegalHold, exam.LegalHoldReason, exam.LegalHoldAt });

        exam.LegalHold = body.Hold;
        exam.LegalHoldReason = body.Hold ? body.Reason!.Trim() : null;
        exam.LegalHoldAt = body.Hold ? DateTime.UtcNow : null;
        await db.SaveChangesAsync(ct);
        await StorageAudit.LogAsync(db, body.Hold ? StorageAudit.LegalHoldSet : StorageAudit.LegalHoldCleared,
            StorageAudit.ActorOf(ctx), studyUid: studyUid, detail: body.Reason, ct: ct);
        return Results.Ok(new { exam.StudyUid, exam.LegalHold, exam.LegalHoldReason, exam.LegalHoldAt });
    }

    static async Task<IResult> ListEvents(ArchiveDbContext db, string? @event, string? agent, string? study,
        int limit = 200, string? format = null, CancellationToken ct = default)
    {
        var q = db.StorageEvents.AsNoTracking();
        if (!string.IsNullOrEmpty(@event)) q = q.Where(e => e.Event == @event);
        if (!string.IsNullOrEmpty(agent)) q = q.Where(e => e.AgentAe == agent);
        if (!string.IsNullOrEmpty(study)) q = q.Where(e => e.StudyUid == study);
        var rows = await q.OrderByDescending(e => e.Id).Take(Math.Clamp(limit, 1, 10000)).ToListAsync(ct);

        if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
        {
            static string Csv(object? v)
            {
                var s = v switch { null => "", DateTime d => d.ToString("o"), _ => v.ToString() ?? "" };
                return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
            }
            var sb = new System.Text.StringBuilder("id,at,event,actor,agent_ae,location_id,migration_id,study_uid,instances,bytes,detail\n");
            foreach (var e in rows)
                sb.AppendJoin(",", new object?[] { e.Id, e.At, e.Event, e.Actor, e.AgentAe, e.LocationId, e.MigrationId, e.StudyUid, e.Instances, e.Bytes, e.Detail }
                    .Select(Csv)).Append('\n');
            return Results.Text(sb.ToString(), "text/csv");
        }
        return Results.Ok(rows);
    }

    // ── Migrations ────────────────────────────────────────────────────────────

    static async Task<IResult> ListMigrations(ArchiveDbContext db, int limit = 50, CancellationToken ct = default) =>
        Results.Ok(await db.StorageMigrations.AsNoTracking().OrderByDescending(m => m.Id)
            .Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct));

    static async Task<IResult> GetMigration(ArchiveDbContext db, int id, CancellationToken ct)
    {
        var m = await db.StorageMigrations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (m is null) return Results.NotFound();
        var pendingDeletes = await db.StorageMigrationItems.CountAsync(i => i.MigrationId == id && i.Status == "source_pending", ct);
        var kept = await db.StorageMigrationItems.CountAsync(i => i.MigrationId == id && i.Status == "source_kept", ct);
        return Results.Ok(new { migration = m, source_pending_delete = pendingDeletes, source_kept = kept });
    }

    static async Task<IResult> MigrationItems(ArchiveDbContext db, int id, string status = "failed", int limit = 200, CancellationToken ct = default) =>
        Results.Ok(await db.StorageMigrationItems.AsNoTracking()
            .Where(i => i.MigrationId == id && i.Status == status)
            .OrderBy(i => i.Id).Take(Math.Clamp(limit, 1, 5000)).ToListAsync(ct));

    /// <summary>
    /// Plans (dry_run) or queues a migration. The dry run reports what would move and whether the
    /// target has room, without changing anything.
    /// </summary>
    static async Task<IResult> CreateMigration(HttpContext ctx, ArchiveDbContext db, StorageLocationRegistry registry,
        MigrationIn body, CancellationToken ct)
    {
        registry.Reload();
        StorageLocationRegistry.Entry source, target;
        try { source = registry.Get(body.SourceLocationId); target = registry.Get(body.TargetLocationId); }
        catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        if (StoragePolicy.ValidateMigration(LocationInfo.From(source.Location), LocationInfo.From(target.Location)) is { } invalid)
            return Results.BadRequest(new { error = invalid });
        if (body.SourceDeleteGraceMinutes is < 0 or > 10080)
            return Results.BadRequest(new { error = "source_delete_grace_minutes must be between 0 and 10080 (7 days)" });
        var agentAe = string.IsNullOrWhiteSpace(body.AgentAe) ? null : body.AgentAe.Trim();

        var active = await db.StorageMigrations.AnyAsync(m =>
            (m.Status == StorageMigrationStatus.Queued || m.Status == StorageMigrationStatus.Running || m.Status == StorageMigrationStatus.Paused) &&
            (m.SourceLocationId == body.SourceLocationId || m.TargetLocationId == body.SourceLocationId), ct);

        var plan = new StorageMigration
        {
            SourceLocationId = body.SourceLocationId, TargetLocationId = body.TargetLocationId, AgentAe = agentAe,
            DeleteSource = body.DeleteSource, SourceDeleteGraceMinutes = body.SourceDeleteGraceMinutes,
            Concurrency = Math.Clamp(body.Concurrency, 1, 32), Actor = StorageAudit.ActorOf(ctx),
            Status = StorageMigrationStatus.Queued, CreatedAt = DateTime.UtcNow,
        };
        var (count, bytes) = await StorageMigrationService.CountAsync(db, plan, source.Location.IsDefault, ct);
        var probe = await target.Store.ProbeAsync(ct);
        var room = probe.FreeBytes is { } free ? free >= bytes : (bool?)null;

        // Agents still writing into the source keep adding instances there after the migration.
        var defaultId = registry.Default.Location.Id;
        var stillWriting = await db.Agents
            .Where(a => (a.StorageLocationId ?? defaultId) == body.SourceLocationId && (agentAe == null || a.AeTitle == agentAe))
            .Select(a => a.AeTitle).ToListAsync(ct);

        var summary = new
        {
            source = source.Location.Name, target = target.Location.Name, agent_ae = agentAe,
            instances = count, bytes,
            target_free_bytes = probe.FreeBytes, target_writable = probe.Writable, target_has_room = room,
            agents_still_writing_to_source = stillWriting,
            conflicting_migration = active,
        };
        if (body.DryRun) return Results.Ok(summary);

        if (active)
            return Results.Conflict(new { error = "Another migration involving the source location is still active" });
        if (!probe.Writable)
            return Results.BadRequest(new { error = $"Target is not writable: {probe.Error}" });
        if (room == false)
            return Results.BadRequest(new { error = $"Target has {probe.FreeBytes} bytes free; {bytes} needed" });

        db.StorageMigrations.Add(plan);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/storage/migrations/{plan.Id}", new { migration = plan, plan = summary });
    }

    static async Task<IResult> SetMigrationStatus(ArchiveDbContext db, int id, string status, string[] from)
    {
        var m = await db.StorageMigrations.FindAsync(id);
        if (m is null) return Results.NotFound();
        if (!from.Contains(m.Status))
            return Results.Conflict(new { error = $"Migration is {m.Status}" });
        m.Status = status;
        m.UpdatedAt = DateTime.UtcNow;
        if (status == StorageMigrationStatus.Cancelled) m.FinishedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return Results.Ok(m);
    }

    /// <summary>Re-runs a finished migration over whatever is still in its source (failed instances included).</summary>
    static async Task<IResult> RetryFailed(ArchiveDbContext db, int id, CancellationToken ct)
    {
        var m = await db.StorageMigrations.FindAsync([id], ct);
        if (m is null) return Results.NotFound();
        if (m.Status is not (StorageMigrationStatus.Completed or StorageMigrationStatus.Failed))
            return Results.Conflict(new { error = $"Migration is {m.Status}" });
        await db.StorageMigrationItems.Where(i => i.MigrationId == id && i.Status == "failed").ExecuteDeleteAsync(ct);
        m.FailedInstances = 0;
        m.LastError = null;
        m.CursorInstanceId = 0;
        m.SweepDone = false;
        m.Status = StorageMigrationStatus.Running;
        m.FinishedAt = null;
        m.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(m);
    }

    // ── Retention ─────────────────────────────────────────────────────────────

    /// <summary>What a retention pass would purge right now, and what is blocked and why.</summary>
    static async Task<IResult> RetentionPreview(IServiceProvider services, RetentionService retention, int limit = 500, CancellationToken ct = default)
    {
        var ctx = await RetentionService.BuildPlanAsync(services, ct);
        object Row(PurgeCandidate c) => new
        {
            c.AgentAe, c.LocationId, c.StudyUid, c.LastReceived, c.Instances, c.Bytes,
            c.PendingRoutes, c.DeadRoutes, c.DeliveredRoutes, c.RemoteRouteActive, c.RemoteDelivered, c.LegalHold,
        };
        return Results.Ok(new
        {
            enabled = retention.Enabled,
            last_run_at = retention.LastRunAt,
            last_run_summary = retention.LastRunSummary,
            purge_count = ctx.Plan.Purge.Count,
            purge_bytes = ctx.Plan.Purge.Sum(p => p.Candidate.Bytes),
            purge = ctx.Plan.Purge.Take(limit).Select(p => new { reason = p.Reason.ToString().ToLowerInvariant(), exam = Row(p.Candidate) }),
            blocked_count = ctx.Plan.Blocked.Count,
            blocked_by_reason = ctx.Plan.Blocked.GroupBy(b => b.Block).ToDictionary(g => ToSnake(g.Key), g => g.Count()),
            blocked = ctx.Plan.Blocked.Take(limit).Select(b => new { reason = ToSnake(b.Block), exam = Row(b.Candidate) }),
            locations = ctx.Usage.Values.Select(u => new
            {
                location_id = u.LocationId, used_bytes = u.UsedBytes, capacity_bytes = u.CapacityBytes,
                used_pct = Math.Round(u.UsedPct, 1), high_watermark_pct = u.HighWatermarkPct, low_watermark_pct = u.LowWatermarkPct,
                above_high = u.AboveHigh,
                still_above_high_after_purge = ctx.Plan.LocationsStillAboveHigh.Contains(u.LocationId),
            }),
        });
    }

    static string ToSnake(PurgeBlock b) => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(b.ToString());

    // ── Report ────────────────────────────────────────────────────────────────

    static async Task<List<object?[]>> RowsAsync(ArchiveDbContext db, string sql, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        var rows = new List<object?[]>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var row = new object?[r.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    static long L(object? v) => v is null ? 0 : Convert.ToInt64(v);

    /// <summary>
    /// Everything the Storage page shows: per-location capacity and health, per-agent archive
    /// status and usage, retention outcome, active migrations, and alerts.
    /// </summary>
    static async Task<IResult> Report(IServiceProvider services, ArchiveDbContext db, StorageLocationRegistry registry,
        RetentionService retention, CancellationToken ct)
    {
        registry.Reload();
        var defaultId = registry.Default.Location.Id;
        var now = DateTime.UtcNow;
        var alerts = new List<object>();
        void Alert(string level, string message, string? agent = null, int? location = null) =>
            alerts.Add(new { level, message, agent, location_id = location });

        // Per (agent, location, status) totals. NULL location = default (volume:// imports excluded).
        var totals = await RowsAsync(db, """
            SELECT i.receiving_ae, COALESCE(i.storage_location_id, 0), i.status, COUNT(*), SUM(COALESCE(i.size_bytes, 0)),
                   MIN(i.received_at), MAX(i.received_at), COUNT(DISTINCT s.exam_id)
            FROM instances i JOIN series s ON s.id = i.series_id
            WHERE i.status IN ('stored', 'purged') AND i.blob_key NOT LIKE 'volume://%'
            GROUP BY 1, 2, 3
            """, ct);
        var growth = await RowsAsync(db, """
            SELECT receiving_ae, COALESCE(storage_location_id, 0), SUM(COALESCE(size_bytes, 0))
            FROM instances
            WHERE received_at >= NOW() - INTERVAL '30 days' AND status IN ('stored', 'purged')
              AND blob_key NOT LIKE 'volume://%'
            GROUP BY 1, 2
            """, ct);
        int Loc(object? v) => (int)L(v) is var id && id != 0 ? id : defaultId;

        var plan = await RetentionService.BuildPlanAsync(services, ct);
        var lastPurge = await db.StorageEvents.Where(e => e.Event == StorageAudit.Purged && e.AgentAe != null)
            .GroupBy(e => e.AgentAe!).Select(g => new { Ae = g.Key, At = g.Max(e => e.At) })
            .ToDictionaryAsync(x => x.Ae, x => x.At, ct);
        var agents = await db.Agents.AsNoTracking().OrderBy(a => a.AeTitle).ToListAsync(ct);

        // ── Locations ──
        var locations = new List<object>();
        foreach (var e in registry.All.OrderByDescending(e => e.Location.IsDefault).ThenBy(e => e.Location.Name))
        {
            var l = e.Location;
            var probe = l.Status == StorageLocationStatus.Retired ? null : await e.Store.ProbeAsync(ct);
            var mine = totals.Where(t => Loc(t[1]) == l.Id).ToList();
            var storedBytes = mine.Where(t => (string?)t[2] == "stored").Sum(t => L(t[4]));
            var storedCount = mine.Where(t => (string?)t[2] == "stored").Sum(t => L(t[3]));
            var purgedCount = mine.Where(t => (string?)t[2] == "purged").Sum(t => L(t[3]));
            var perDay = growth.Where(g => Loc(g[1]) == l.Id).Sum(g => L(g[2])) / 30.0;

            // Limit: the quota if set, else the disk (local / NAS).
            long? used = null, limit = null;
            if (l.CapacityBytes is { } cap) { used = storedBytes; limit = cap; }
            else if (probe is { TotalBytes: { } total, FreeBytes: { } free }) { used = total - free; limit = total; }
            double? usedPct = limit is > 0 ? Math.Round(100.0 * used!.Value / limit.Value, 1) : null;
            double? daysToHigh = limit is > 0 && perDay > 0 && l.Role != StorageLocationRole.Relay
                ? Math.Max(0, Math.Round((limit.Value * l.HighWatermarkPct / 100.0 - used!.Value) / perDay, 1))
                : null;

            if (l.Status == StorageLocationStatus.Active && probe is { Writable: false })
                Alert("critical", $"Location '{l.Name}' is not writable: {probe.Error}", location: l.Id);
            if (usedPct is { } pct && pct >= l.HighWatermarkPct)
            {
                if (l.Role == StorageLocationRole.Cache)
                {
                    if (plan.Plan.LocationsStillAboveHigh.Contains(l.Id))
                        Alert("critical", $"Cache '{l.Name}' is {pct}% full and not enough is safe to purge (see blocked exams)", location: l.Id);
                }
                else Alert("critical", $"Location '{l.Name}' is {pct}% full (high watermark {l.HighWatermarkPct}%)", location: l.Id);
            }
            else if (l.Role == StorageLocationRole.Archive && daysToHigh is < 30)
                Alert("warning", $"Archive '{l.Name}' reaches its high watermark in about {daysToHigh} days at the 30-day ingest rate", location: l.Id);

            locations.Add(new
            {
                l.Id, l.Name, l.Kind, l.Role, l.Status, l.IsDefault, l.ConfigManaged, l.RootPath, l.AzureContainer,
                l.CapacityBytes, l.HighWatermarkPct, l.LowWatermarkPct, l.Description,
                StoredInstances = storedCount, StoredBytes = storedBytes, PurgedInstances = purgedCount,
                Writable = probe?.Writable, ProbeError = probe?.Error, FreeBytes = probe?.FreeBytes, TotalBytes = probe?.TotalBytes,
                UsedBytes = used, LimitBytes = limit, UsedPct = usedPct,
                GrowthBytesPerDay = Math.Round(perDay), DaysToHighWatermark = daysToHigh,
                Agents = agents.Where(a => (a.StorageLocationId ?? defaultId) == l.Id).Select(a => a.AeTitle)
                    .Concat(agents.Where(a => a.CloudRelayEnabled && a.RelayLocationId == l.Id).Select(a => $"{a.AeTitle} (relay)")),
            });
        }

        // ── Agents ──
        string? NameOf(int? id) { try { return registry.Get(id).Location.Name; } catch (InvalidOperationException) { return null; } }
        var agentRows = new List<object>();
        foreach (var a in agents)
        {
            var mine = totals.Where(t => (string?)t[0] == a.AeTitle).ToList();
            var stored = mine.Where(t => (string?)t[2] == "stored").ToList();
            var purged = mine.Where(t => (string?)t[2] == "purged").ToList();
            var perDay = growth.Where(g => (string?)g[0] == a.AeTitle).Sum(g => L(g[2])) / 30.0;
            var due = plan.Plan.Purge.Where(p => p.Candidate.AgentAe == a.AeTitle).ToList();
            var blocked = plan.Plan.Blocked.Where(b => b.Candidate.AgentAe == a.AeTitle)
                .GroupBy(b => b.Block).ToDictionary(g => ToSnake(g.Key), g => g.Count());
            var online = a.LastSeen >= now.AddMinutes(-3);

            // Instances outside the agent's current location (e.g. after a policy change): candidates for a migration.
            var target = a.StorageLocationId ?? defaultId;
            // Cache agents' instances promoted into an archive (re-sent by a permanent agent) belong there.
            bool Promoted(int loc) => a.ArchiveMode == AgentArchiveMode.Cache &&
                registry.All.Any(e => e.Location.Id == loc && e.Location.Role == StorageLocationRole.Archive);
            var elsewhere = stored.Where(t => Loc(t[1]) != target && !Promoted(Loc(t[1])))
                .GroupBy(t => Loc(t[1])).Select(g => new { location_id = g.Key, location = NameOf(g.Key), instances = g.Sum(t => L(t[3])), bytes = g.Sum(t => L(t[4])) })
                .ToList();

            if (a.ArchiveMode == AgentArchiveMode.Cache)
            {
                if (blocked.TryGetValue(ToSnake(PurgeBlock.DeadRoutes), out var dead))
                    Alert("warning", $"{dead} exam(s) from {a.AeTitle} are past retention but have dead routes; fix or re-route them so the cache can be purged", agent: a.AeTitle);
                if (blocked.TryGetValue(ToSnake(PurgeBlock.NotDelivered), out var nd))
                    Alert("warning", $"{nd} exam(s) from {a.AeTitle} are past retention but were never delivered to a destination", agent: a.AeTitle);
                var loc = registry.All.FirstOrDefault(e => e.Location.Id == target);
                if (a.RetentionDays is null && loc is not null && loc.Location.CapacityBytes is null && loc.Location.Kind == StorageLocationKind.Azure)
                    Alert("warning", $"Cache agent {a.AeTitle} has no retention period and its Azure location has no capacity set: nothing will ever be purged", agent: a.AeTitle);
            }
            if (a.ArchiveMode == AgentArchiveMode.Permanent && elsewhere.Count > 0)
                Alert("info", $"{elsewhere.Sum(x => x.instances)} instance(s) from {a.AeTitle} are stored outside its current archive location; run a migration to consolidate", agent: a.AeTitle);
            if (online && a.StagingFreeBytes is { } sf && a.StagingTotalBytes is > 0 &&
                (sf < 5L * 1024 * 1024 * 1024 || sf * 10 < a.StagingTotalBytes))
                Alert("critical", $"Agent {a.AeTitle} staging disk is low: {sf / (1024 * 1024)} MB free", agent: a.AeTitle);
            if (a.StagingBacklog > 0 && a.StagingOldestSeconds > 3600)
                Alert("warning", $"Agent {a.AeTitle} has {a.StagingBacklog} instance(s) staged for over an hour (not yet stored on the server)", agent: a.AeTitle);

            agentRows.Add(new
            {
                a.Id, a.AeTitle, Online = online, a.LastSeen,
                a.ArchiveMode, LocationId = target, Location = NameOf(target),
                a.RetentionDays, a.PurgeRequiresDelivery, a.CloudRelayEnabled, a.RelayLocationId,
                RelayLocation = a.CloudRelayEnabled ? NameOf(a.RelayLocationId) : null, a.PolicyUpdatedAt,
                StoredExams = stored.Sum(t => L(t[7])), StoredInstances = stored.Sum(t => L(t[3])), StoredBytes = stored.Sum(t => L(t[4])),
                OldestStored = stored.Select(t => t[5] as DateTime?).Min(), NewestStored = stored.Select(t => t[6] as DateTime?).Max(),
                PurgedInstances = purged.Sum(t => L(t[3])), PurgedBytes = purged.Sum(t => L(t[4])),
                LastPurgeAt = lastPurge.TryGetValue(a.AeTitle, out var lp) ? lp : (DateTime?)null,
                GrowthBytesPerDay = Math.Round(perDay),
                PurgeDueExams = due.Count, PurgeDueBytes = due.Sum(p => p.Candidate.Bytes),
                BlockedByReason = blocked,
                StoredElsewhere = elsewhere,
                a.StagingBacklog, a.StagingOldestSeconds, a.StagingFreeBytes, a.StagingTotalBytes,
            });
        }

        var migrations = await db.StorageMigrations.AsNoTracking()
            .Where(m => m.Status == StorageMigrationStatus.Queued || m.Status == StorageMigrationStatus.Running ||
                        m.Status == StorageMigrationStatus.Paused || m.FinishedAt >= now.AddDays(-7))
            .OrderByDescending(m => m.Id).ToListAsync(ct);
        foreach (var m in migrations.Where(m => m.FailedInstances > 0))
            Alert("warning", $"Migration #{m.Id} has {m.FailedInstances} failed instance(s): {m.LastError}");
        if (!retention.Enabled && agents.Any(a => a.ArchiveMode == AgentArchiveMode.Cache))
            Alert("warning", "Retention is disabled (RETENTION_ENABLED=false): cache agents are not being purged");

        return Results.Ok(new
        {
            generated_at = now,
            locations,
            agents = agentRows,
            retention = new { enabled = retention.Enabled, last_run_at = retention.LastRunAt, last_run_summary = retention.LastRunSummary,
                              due_exams = plan.Plan.Purge.Count, due_bytes = plan.Plan.Purge.Sum(p => p.Candidate.Bytes),
                              blocked_exams = plan.Plan.Blocked.Count },
            migrations,
            alerts,
        });
    }
}
