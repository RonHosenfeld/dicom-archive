using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services;

/// <summary>
/// Moves instances between storage locations, one migration at a time:
/// <list type="number">
/// <item>Copy each instance (id-ordered batches, a few in parallel) and verify the bytes written
///   against the indexed SHA-256.</item>
/// <item>Repoint the instance row — conditionally, so an instance that changed meanwhile (re-send,
///   purge) is left alone.</item>
/// <item>Record the source copy; it is deleted after the grace period, so readers that resolved the
///   old location just before the repoint (WADO, routing, C-MOVE) can finish. Exams under legal
///   hold keep their source copy.</item>
/// </list>
/// Progress is checkpointed (cursor) so a restart resumes where it stopped. When the cursor reaches
/// the end, one sweep pass picks up instances that were re-sent into the source mid-run.
/// </summary>
public sealed class StorageMigrationService(
    IServiceScopeFactory scopes, ILogger<StorageMigrationService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private const int BatchSize = 200;
    private const int DeleteBatchSize = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A migration marked running when the server stopped simply continues from its cursor.
        while (!stoppingToken.IsCancellationRequested)
        {
            var busy = false;
            try
            {
                busy |= await RunNextBatchAsync(stoppingToken);
                busy |= await DeleteDueSourcesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Storage migration error");
            }

            if (!busy)
            {
                try { await Task.Delay(Interval, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>Copies one batch of the oldest active migration. Returns true if work was done.</summary>
    private async Task<bool> RunNextBatchAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<StorageService>();
        var registry = scope.ServiceProvider.GetRequiredService<StorageLocationRegistry>();

        var m = await db.StorageMigrations
            .Where(x => x.Status == StorageMigrationStatus.Queued || x.Status == StorageMigrationStatus.Running)
            .OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
        if (m is null) return false;

        registry.Reload();
        var source = registry.Get(m.SourceLocationId);
        var target = registry.Get(m.TargetLocationId);
        if (StoragePolicy.ValidateMigration(LocationInfo.From(source.Location), LocationInfo.From(target.Location)) is { } invalid)
        {
            await FinishAsync(db, m, StorageMigrationStatus.Failed, invalid, ct);
            return true;
        }

        if (m.Status == StorageMigrationStatus.Queued)
        {
            var (count, bytes) = await CountAsync(db, m, source.Location.IsDefault, ct);
            m.Status = StorageMigrationStatus.Running;
            m.StartedAt ??= DateTime.UtcNow;
            m.TotalInstances = count;
            m.TotalBytes = bytes;
            m.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await StorageAudit.LogAsync(db, StorageAudit.MigrationStarted, m.Actor, agentAe: m.AgentAe,
                locationId: m.TargetLocationId, migrationId: m.Id, instances: (int)Math.Min(count, int.MaxValue), bytes: bytes,
                detail: $"{source.Location.Name} → {target.Location.Name}", ct: ct);
            logger.LogInformation("Storage migration {Id}: {Source} → {Target}, {Count} instance(s), {Bytes} bytes",
                m.Id, source.Location.Name, target.Location.Name, count, bytes);
        }

        // Instances that failed in this run are not retried by the sweep (resume the migration to retry them).
        var failedIds = m.SweepDone || m.CursorInstanceId > 0
            ? await db.StorageMigrationItems.Where(i => i.MigrationId == m.Id && i.Status == "failed")
                .Select(i => i.InstanceId).ToListAsync(ct)
            : [];

        var batch = await Candidates(db, m, source.Location.IsDefault)
            .Where(i => i.Id > m.CursorInstanceId && !failedIds.Contains(i.Id))
            .OrderBy(i => i.Id)
            .Select(i => new Candidate(i.Id, i.BlobKey, i.Sha256, i.SizeBytes, i.Series.Exam.LegalHold))
            .Take(BatchSize)
            .ToListAsync(ct);

        if (batch.Count == 0)
        {
            if (!m.SweepDone)
            {
                // Sweep: rewind once to catch instances re-sent into the source behind the cursor.
                m.SweepDone = true;
                m.CursorInstanceId = 0;
                m.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return true;
            }
            await FinishAsync(db, m, StorageMigrationStatus.Completed,
                m.FailedInstances > 0 ? $"{m.FailedInstances} instance(s) failed; see the migration's failures" : null, ct);
            return true;
        }

        var outcomes = new System.Collections.Concurrent.ConcurrentBag<(Candidate C, StoredBlob? Stored, string? Error)>();
        await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(m.Concurrency, 1, 32), CancellationToken = ct },
            async (c, token) =>
            {
                try
                {
                    var stored = await storage.CopyAsync(
                        new BlobRef(m.SourceLocationId, c.BlobKey), new BlobRef(m.TargetLocationId, c.BlobKey),
                        c.Sha256, c.SizeBytes, token);
                    outcomes.Add((c, stored, null));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    outcomes.Add((c, null, $"{ex.GetType().Name}: {ex.Message}"));
                }
            });

        foreach (var (c, stored, error) in outcomes)
        {
            if (stored is null)
            {
                db.StorageMigrationItems.Add(new StorageMigrationItem
                {
                    MigrationId = m.Id, InstanceId = c.Id, SourceBlobKey = c.BlobKey, Status = "failed",
                    Error = error, MovedAt = DateTime.UtcNow,
                });
                m.FailedInstances++;
                m.LastError = error;
                continue;
            }

            // Repoint only if the row still points at the copy we just made.
            var sourceId = m.SourceLocationId;
            var isDefault = source.Location.IsDefault;
            var repointed = await db.Instances
                .Where(i => i.Id == c.Id && i.Status == "stored" && i.BlobKey == c.BlobKey &&
                            (i.StorageLocationId == sourceId || (isDefault && i.StorageLocationId == null)))
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.StorageLocationId, m.TargetLocationId), ct);

            if (repointed == 0)
            {
                // Changed under us (re-sent elsewhere, purged…): drop our copy unless it is now the live one.
                var live = await db.Instances.AsNoTracking().Where(i => i.Id == c.Id)
                    .Select(i => new { i.StorageLocationId, i.BlobKey, i.Status }).FirstOrDefaultAsync(ct);
                if (live is null || live.StorageLocationId != m.TargetLocationId || live.BlobKey != c.BlobKey)
                    try { await storage.DeleteAsync(new BlobRef(m.TargetLocationId, c.BlobKey), ct); } catch { /* best effort */ }
                continue;
            }

            m.CopiedInstances++;
            m.CopiedBytes += stored.Bytes;
            db.StorageMigrationItems.Add(new StorageMigrationItem
            {
                MigrationId = m.Id, InstanceId = c.Id, SourceBlobKey = c.BlobKey,
                Status = !m.DeleteSource || c.LegalHold ? "source_kept" : "source_pending",
                Error = c.LegalHold && m.DeleteSource ? "legal hold" : null,
                MovedAt = DateTime.UtcNow,
            });
        }

        m.CursorInstanceId = batch[^1].Id;
        m.UpdatedAt = DateTime.UtcNow;
        // Only changed columns are written, so a pause / cancel set through the API meanwhile is kept.
        await db.SaveChangesAsync(ct);
        return true;
    }

    private sealed record Candidate(int Id, string BlobKey, string? Sha256, long? SizeBytes, bool LegalHold);

    private static IQueryable<Instance> Candidates(ArchiveDbContext db, StorageMigration m, bool sourceIsDefault)
    {
        var sourceId = m.SourceLocationId;
        var q = db.Instances.AsNoTracking().Where(i =>
            i.Status == "stored" &&
            !i.BlobKey.StartsWith(StorageVolumeRegistry.Scheme) &&
            (i.StorageLocationId == sourceId || (sourceIsDefault && i.StorageLocationId == null)));
        if (m.AgentAe is { } ae) q = q.Where(i => i.ReceivingAe == ae);
        return q;
    }

    public static async Task<(long Count, long Bytes)> CountAsync(ArchiveDbContext db, StorageMigration m, bool sourceIsDefault, CancellationToken ct)
    {
        var r = await Candidates(db, m, sourceIsDefault)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.LongCount(), Bytes = g.Sum(i => i.SizeBytes ?? 0) })
            .FirstOrDefaultAsync(ct);
        return (r?.Count ?? 0, r?.Bytes ?? 0);
    }

    private static async Task FinishAsync(ArchiveDbContext db, StorageMigration m, string status, string? error, CancellationToken ct)
    {
        m.Status = status;
        m.FinishedAt = DateTime.UtcNow;
        m.UpdatedAt = DateTime.UtcNow;
        if (error is not null) m.LastError = error;
        await db.SaveChangesAsync(ct);
        await StorageAudit.LogAsync(db, StorageAudit.MigrationFinished, m.Actor, agentAe: m.AgentAe,
            locationId: m.TargetLocationId, migrationId: m.Id,
            instances: (int)Math.Min(m.CopiedInstances, int.MaxValue), bytes: m.CopiedBytes,
            detail: $"{status}; {m.CopiedInstances} moved, {m.FailedInstances} failed{(error is null ? "" : $" — {error}")}", ct: ct);
    }

    /// <summary>Deletes source copies whose grace period has passed. Returns true if any were processed.</summary>
    private async Task<bool> DeleteDueSourcesAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<StorageService>();

        var now = DateTime.UtcNow;
        var due = await (
            from item in db.StorageMigrationItems
            join mig in db.StorageMigrations on item.MigrationId equals mig.Id
            where item.Status == "source_pending" && mig.Status != StorageMigrationStatus.Cancelled
            select new { Item = item, mig.SourceLocationId, mig.TargetLocationId, mig.SourceDeleteGraceMinutes })
            .OrderBy(x => x.Item.MovedAt)
            .Take(DeleteBatchSize)
            .ToListAsync(ct);
        due = due.Where(x => x.Item.MovedAt.AddMinutes(x.SourceDeleteGraceMinutes) <= now).ToList();
        if (due.Count == 0) return false;

        var deletedByMigration = new Dictionary<int, int>();
        foreach (var d in due)
        {
            // Never delete what an instance points at now (e.g. it was re-sent back into the source).
            var live = await db.Instances.AsNoTracking().Where(i => i.Id == d.Item.InstanceId)
                .Select(i => new { i.StorageLocationId, i.BlobKey, Hold = i.Series.Exam.LegalHold }).FirstOrDefaultAsync(ct);
            if (live is not null && live.StorageLocationId == d.SourceLocationId && live.BlobKey == d.Item.SourceBlobKey)
            {
                d.Item.Status = "source_kept";
                d.Item.Error = "instance points at the source again";
                continue;
            }
            if (live?.Hold == true)
            {
                d.Item.Status = "source_kept";
                d.Item.Error = "legal hold";
                continue;
            }
            try
            {
                await storage.DeleteAsync(new BlobRef(d.SourceLocationId, d.Item.SourceBlobKey), ct);
                d.Item.Status = "source_deleted";
                d.Item.DeletedAt = DateTime.UtcNow;
                deletedByMigration[d.Item.MigrationId] = deletedByMigration.GetValueOrDefault(d.Item.MigrationId) + 1;
            }
            catch (Exception ex)
            {
                // Leave it pending; retried next cycle. Common cause: NAS temporarily unavailable.
                d.Item.Error = $"{ex.GetType().Name}: {ex.Message}";
                logger.LogWarning("Migration {Id}: could not delete source copy {Key}: {Error}",
                    d.Item.MigrationId, d.Item.SourceBlobKey, ex.Message);
            }
        }
        await db.SaveChangesAsync(ct);

        foreach (var (id, n) in deletedByMigration)
        {
            await db.StorageMigrations.Where(x => x.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.SourceDeleted, x => x.SourceDeleted + n), ct);
            await StorageAudit.LogAsync(db, StorageAudit.MigrationSourceDeleted, migrationId: id, instances: n, ct: ct);
        }
        // Only report "busy" when every due item was handled, so persistent delete errors don't spin.
        return deletedByMigration.Values.Sum() == due.Count && due.Count == DeleteBatchSize;
    }
}
