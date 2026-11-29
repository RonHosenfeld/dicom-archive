using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services;

/// <summary>
/// Background service that drives the routing queue.
///
/// Each cycle (every 30 s, or immediately when <see cref="RoutingQueueSignal"/> is
/// notified by an endpoint):
///   1. re-queue direct routes whose send lease expired (crash recovery)
///   2. reset stale remote-agent claims
///   3. publish remote routes for studies that have become stable
///   4. select and enqueue priors for pending prior-route requests
///   5. drain due direct routes in batches (current exams before priors)
///
/// Uses IServiceScopeFactory to create a fresh scope per run — BackgroundService
/// is Singleton, so it cannot directly inject Scoped services like RouterService.
/// </summary>
public class QueueProcessorService(
    IServiceScopeFactory scopeFactory,
    RoutingQueueSignal signal,
    ILogger<QueueProcessorService> logger) : BackgroundService
{
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Queue processor started (interval: {Interval}s, wakes on demand)",
            IdleInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await signal.WaitAsync(IdleInterval, stoppingToken);

                await using (var scope = scopeFactory.CreateAsyncScope())
                {
                    var router = scope.ServiceProvider.GetRequiredService<RouterService>();
                    await router.ResetExpiredSendLeasesAsync(stoppingToken);
                    await ResetStaleRemoteClaims(scope.ServiceProvider, stoppingToken);
                    await router.PromoteStableRemoteRoutesAsync(stoppingToken);
                    // Turn prior-route requests into queued sends before draining the queue
                    await scope.ServiceProvider.GetRequiredService<PriorRoutingService>()
                        .ProcessPendingAsync(stoppingToken);
                }

                int processed;
                do
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var router = scope.ServiceProvider.GetRequiredService<RouterService>();
                    processed = await router.ProcessQueueAsync(stoppingToken);

                    if (processed > 0)
                        logger.LogInformation("Queue processor: processed {Count} entries", processed);

                } while (processed >= RouterService.BatchSize && !stoppingToken.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Queue processor error");
            }
        }

        logger.LogInformation("Queue processor stopped");
    }

    private async Task ResetStaleRemoteClaims(IServiceProvider services, CancellationToken ct)
    {
        try
        {
            var db = services.GetRequiredService<ArchiveDbContext>();
            var reset = await db.Database.ExecuteSqlRawAsync("""
                UPDATE remote_routing_log SET status = 'published', claimed_at = NULL
                WHERE status = 'claimed' AND claimed_at < NOW() - INTERVAL '5 minutes'
                """, ct);
            if (reset > 0)
                logger.LogInformation("Reset {Count} stale remote routing claim(s)", reset);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error resetting stale claims");
        }
    }
}
