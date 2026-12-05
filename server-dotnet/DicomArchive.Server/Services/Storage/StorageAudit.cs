using DicomArchive.Server.Data;

namespace DicomArchive.Server.Services;

/// <summary>Writes the storage audit trail (<c>storage_events</c>).</summary>
public static class StorageAudit
{
    public const string PolicyChanged   = "policy_changed";
    public const string LocationCreated = "location_created";
    public const string LocationChanged = "location_changed";
    public const string MigrationStarted   = "migration_started";
    public const string MigrationFinished  = "migration_finished";
    public const string MigrationSourceDeleted = "migration_source_deleted";
    public const string Purged          = "purged";
    public const string LegalHoldSet    = "legal_hold_set";
    public const string LegalHoldCleared = "legal_hold_cleared";

    public static async Task LogAsync(ArchiveDbContext db, string ev, string? actor = null,
        string? agentAe = null, int? locationId = null, int? migrationId = null, string? studyUid = null,
        int? instances = null, long? bytes = null, string? detail = null, CancellationToken ct = default)
    {
        db.StorageEvents.Add(new StorageEvent
        {
            At = DateTime.UtcNow, Event = ev, Actor = actor, AgentAe = agentAe, LocationId = locationId,
            MigrationId = migrationId, StudyUid = studyUid, Instances = instances, Bytes = bytes, Detail = detail,
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Who made a change through the (unauthenticated) management API: best available identity.</summary>
    public static string ActorOf(HttpContext ctx) =>
        ctx.User.Identity?.Name is { Length: > 0 } name
            ? name
            : $"ui@{ctx.Connection.RemoteIpAddress}";
}
