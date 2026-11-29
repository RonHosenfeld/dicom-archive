using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DicomArchive.Server.Services;

/// <summary>
/// Verifies the archive can actually write to its storage backend. For the local
/// backend (filesystem / NAS mount) a probe file is created and deleted, so a
/// read-only mount, a full disk or wrong ownership on a bind mount turns
/// /healthz unhealthy instead of surfacing later as failed uploads.
/// </summary>
public sealed class StorageHealthCheck(IConfiguration config, ILogger<StorageHealthCheck> logger) : IHealthCheck
{
    // Health checks are created per probe; remember the last outcome so the log
    // records each transition once instead of every 15 s probe.
    private static int _lastState; // 0 = unknown, 1 = healthy, 2 = unhealthy

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var backend = (config["STORAGE_BACKEND"] ?? "local").ToLowerInvariant();
        if (backend != "local")
            return HealthCheckResult.Healthy($"{backend} backend (write probe not performed)");

        var basePath = Path.GetFullPath(config["LOCAL_STORAGE_PATH"] ?? "./received");
        var probe = Path.Combine(basePath, $".healthcheck-{Environment.MachineName}-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(basePath);
            await File.WriteAllTextAsync(probe, "ok", ct);
            File.Delete(probe);
            if (Interlocked.Exchange(ref _lastState, 1) == 2)
                logger.LogInformation("Archive storage is writable again: {Path}", basePath);
            return HealthCheckResult.Healthy($"local storage writable: {basePath}");
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _lastState, 2) != 2)
                logger.LogCritical(
                    "Archive storage is NOT writable: {Path} ({Error}). Uploads will be rejected and /healthz is " +
                    "unhealthy. Check the mount and that it is writable by the server's uid (default 1654).",
                    basePath, ex.Message);
            return HealthCheckResult.Unhealthy(
                $"local storage not writable: {basePath} ({ex.GetType().Name}: {ex.Message}). " +
                "Check the mount and that it is owned by the server's user (default uid 1654).", ex);
        }
    }
}
