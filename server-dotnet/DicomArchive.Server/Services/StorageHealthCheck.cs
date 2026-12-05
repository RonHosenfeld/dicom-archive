using DicomArchive.Server.Data;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DicomArchive.Server.Services;

/// <summary>
/// Verifies the archive can actually write to every active storage location (a probe file
/// or blob is created and deleted), so a read-only mount, a full disk, wrong ownership on a
/// bind mount or a bad Azure credential turns /healthz unhealthy instead of surfacing later
/// as failed uploads.
/// </summary>
public sealed class StorageHealthCheck(StorageLocationRegistry locations, ILogger<StorageHealthCheck> logger) : IHealthCheck
{
    // Health checks are created per probe; remember each location's last outcome so the
    // log records each transition once instead of every 15 s probe.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> LastState = new();

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        locations.Reload();
        var failures = new List<string>();
        var ok = new List<string>();

        foreach (var entry in locations.All.Where(e => e.Location.Status == StorageLocationStatus.Active))
        {
            var loc = entry.Location;
            var probe = await entry.Store.ProbeAsync(ct);
            var where = loc.Kind == StorageLocationKind.Azure ? $"azure:{loc.AzureContainer}" : loc.RootPath;
            var previous = LastState.TryGetValue(loc.Id, out var p) ? p : (bool?)null;
            LastState[loc.Id] = probe.Writable;

            if (probe.Writable)
            {
                ok.Add($"{loc.Name} ({where})");
                if (previous == false)
                    logger.LogInformation("Storage location '{Name}' is writable again: {Where}", loc.Name, where);
            }
            else
            {
                failures.Add($"{loc.Name} ({where}): {probe.Error}");
                if (previous != false)
                    logger.LogCritical(
                        "Storage location '{Name}' is NOT writable: {Where} ({Error}). Uploads targeting it will be " +
                        "rejected and stay staged on the agents. Check the mount / share permissions for the server's " +
                        "account, or the Azure connection setting.", loc.Name, where, probe.Error);
            }
        }

        return failures.Count == 0
            ? HealthCheckResult.Healthy($"storage writable: {string.Join(", ", ok)}")
            : HealthCheckResult.Unhealthy($"storage not writable: {string.Join("; ", failures)}");
    }
}
