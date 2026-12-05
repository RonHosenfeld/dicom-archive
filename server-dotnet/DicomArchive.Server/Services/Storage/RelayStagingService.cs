using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services;

/// <summary>
/// Cloud relay for remote routing. For agents with <c>cloud_relay_enabled</c>, each published
/// remote route is first staged in the agent's Azure relay container
/// (<c>relay/{routeId}/{instanceUid}.dcm</c>, Part 10, destination coercion already applied);
/// only then can the agent claim it. The agent downloads the files straight from Azure with
/// short-lived read SAS URLs, so image bytes never cross the server's uplink.
///
/// Relay copies are removed when the route is acknowledged, or when the route ends any other
/// way (superseded, deleted). An Azure lifecycle rule on the container is the backstop.
/// </summary>
public sealed class RelayStagingService(IServiceScopeFactory scopes, ILogger<RelayStagingService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan DownloadUrlTtl = TimeSpan.FromHours(2);

    public static string KeyFor(int routeId, string instanceUid) => $"relay/{routeId}/{instanceUid}.dcm";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await StagePendingAsync(scope.ServiceProvider, stoppingToken);
                await CleanupAsync(scope.ServiceProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Relay staging error"); }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task StagePendingAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ArchiveDbContext>();
        var retryBefore = DateTime.UtcNow - RetryAfter;
        var relayAgents = await db.Agents.AsNoTracking()
            .Where(a => a.CloudRelayEnabled && a.RelayLocationId != null)
            .ToDictionaryAsync(a => a.AeTitle, a => a.RelayLocationId!.Value, ct);
        if (relayAgents.Count == 0) return;
        var aes = relayAgents.Keys.ToList();

        var routes = await db.RemoteRoutingLog
            .Include(r => r.Destination)
            .Where(r => r.Status == "published" && r.RelayStagedAt == null && aes.Contains(r.RemoteAgentAe!) &&
                        (r.RelayAttemptedAt == null || r.RelayAttemptedAt < retryBefore))
            .OrderBy(r => r.PublishedAt).Take(5).ToListAsync(ct);

        foreach (var route in routes)
        {
            route.RelayAttemptedAt = DateTime.UtcNow;
            try
            {
                var (count, bytes) = await StageAsync(sp, route, relayAgents[route.RemoteAgentAe!], ct);
                route.RelayLocationId = relayAgents[route.RemoteAgentAe!];
                route.RelayStagedAt = DateTime.UtcNow;
                route.RelayError = null;
                logger.LogInformation("Relay: staged route {Id} (study {Study}) for {Agent}: {Count} instance(s), {Bytes} bytes",
                    route.Id, route.StudyUid, route.RemoteAgentAe, count, bytes);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                route.RelayError = $"{ex.GetType().Name}: {ex.Message}";
                logger.LogWarning("Relay: staging route {Id} failed (retry in {Retry}): {Error}", route.Id, RetryAfter, ex.Message);
            }
            await db.SaveChangesAsync(ct);
        }
    }

    private static async Task<(int Count, long Bytes)> StageAsync(
        IServiceProvider sp, RemoteRoutingLogEntry route, int relayLocationId, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ArchiveDbContext>();
        var storage = sp.GetRequiredService<StorageService>();
        var registry = sp.GetRequiredService<StorageLocationRegistry>();
        var relay = registry.Get(relayLocationId);
        if (!relay.Writable)
            throw new InvalidOperationException($"Relay location '{relay.Location.Name}' is {relay.Location.Status}");

        var dest = route.Destination;
        var coerce = dest is not null && !string.IsNullOrEmpty(dest.CoercionAction) && !string.IsNullOrEmpty(dest.CoercionPrefix);
        var instances = await db.Instances.AsNoTracking()
            .Where(i => i.Series.Exam.StudyUid == route.StudyUid && i.Status == "stored")
            .ToListAsync(ct);
        var done = await db.RelayItems.Where(r => r.RouteId == route.Id).Select(r => r.InstanceUid).ToListAsync(ct);

        long bytes = 0;
        foreach (var inst in instances.Where(i => !done.Contains(i.InstanceUid)))
        {
            var key = KeyFor(route.Id, inst.InstanceUid);
            StoredBlob stored;
            if (coerce)
            {
                var tmp = Path.Combine(Path.GetTempPath(), $"dcm_relay_{Guid.NewGuid():N}.dcm");
                try
                {
                    using (var blob = await storage.GetLocalFileAsync(inst.Blob(), ct))
                    {
                        var file = await FellowOakDicom.DicomFile.OpenAsync(blob.Path, FellowOakDicom.FileReadOption.ReadLargeOnDemand);
                        CoercionService.Apply(file.Dataset, dest!.CoercionAction!, dest.CoercionPrefix!);
                        await file.SaveAsync(tmp);
                    }
                    await using var fs = File.OpenRead(tmp);
                    stored = await relay.Store.WriteAsync(key, fs, null, null, ct);
                }
                finally { try { File.Delete(tmp); } catch { /* best effort */ } }
            }
            else
            {
                // Part 10 normalised, so what the agent receives matches the server-proxied download.
                var (raw, length) = await storage.OpenReadAsync(inst.Blob(), ct);
                var (stream, _) = await DicomPart10.NormaliseAsync(raw, length, ct);
                await using (stream)
                    stored = await relay.Store.WriteAsync(key, stream, null, null, ct);
            }

            db.RelayItems.Add(new RelayItem
            {
                RouteId = route.Id, LocationId = relayLocationId, InstanceUid = inst.InstanceUid,
                BlobKey = key, Sha256 = stored.Sha256, SizeBytes = stored.Bytes, CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);   // per instance: a retry resumes where it stopped
            bytes += stored.Bytes;
        }
        return (instances.Count, bytes);
    }

    /// <summary>Removes relay copies of routes that are no longer active (delivered, superseded, deleted).</summary>
    private async Task CleanupAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ArchiveDbContext>();
        var storage = sp.GetRequiredService<StorageService>();
        var activeIds = db.RemoteRoutingLog
            .Where(r => r.Status == "waiting" || r.Status == "published" || r.Status == "claimed")
            .Select(r => r.Id);
        var stale = await db.RelayItems.Where(i => !activeIds.Contains(i.RouteId))
            .OrderBy(i => i.Id).Take(500).ToListAsync(ct);
        foreach (var item in stale)
        {
            try
            {
                await storage.DeleteAsync(new BlobRef(item.LocationId, item.BlobKey), ct);
                db.RelayItems.Remove(item);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Relay: could not delete {Key}: {Error}", item.BlobKey, ex.Message);
            }
        }
        if (stale.Count > 0) await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Download URLs for a staged route: one per instance with the SHA-256 the agent must verify.
    /// Null when the route is not relayed (or the relay cannot issue SAS URLs).
    /// </summary>
    public static async Task<Dictionary<string, (string Url, string Sha256, long Size)>?> DownloadUrlsAsync(
        ArchiveDbContext db, StorageLocationRegistry registry, int routeId, CancellationToken ct)
    {
        var route = await db.RemoteRoutingLog.AsNoTracking().FirstOrDefaultAsync(r => r.Id == routeId, ct);
        if (route?.RelayStagedAt is null || route.RelayLocationId is null) return null;
        var store = registry.Get(route.RelayLocationId).Store;
        var items = await db.RelayItems.AsNoTracking().Where(i => i.RouteId == routeId).ToListAsync(ct);
        var map = new Dictionary<string, (string, string, long)>();
        foreach (var i in items)
        {
            if (store.TryGenerateReadUrl(i.BlobKey, DownloadUrlTtl) is not { } sas) return null;
            map[i.InstanceUid] = (sas.Url, i.Sha256, i.SizeBytes);
        }
        return map;
    }
}
