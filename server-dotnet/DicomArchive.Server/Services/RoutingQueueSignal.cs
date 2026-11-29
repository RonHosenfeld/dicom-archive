namespace DicomArchive.Server.Services;

/// <summary>
/// Tunables for the routing engine, read once from configuration.
/// </summary>
public sealed record RoutingOptions
{
    /// <summary>Attempts before a direct route becomes 'dead'. Default 30 ≈ 24 h with the backoff below.</summary>
    public int MaxAttempts { get; init; } = 30;

    /// <summary>First retry delay; doubles per attempt up to <see cref="MaxBackoff"/>.</summary>
    public TimeSpan BaseBackoff { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromHours(1);

    /// <summary>A 'sending' row whose lease is older than this is assumed orphaned (crash) and re-queued.</summary>
    public TimeSpan SendLease { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>A study must receive no new instances for this long before a remote route is published.</summary>
    public TimeSpan RemoteStability { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>Upper bound on files / bytes sent over one association (bounds temp disk use).</summary>
    public int MaxFilesPerAssociation { get; init; } = 50;
    public long MaxBytesPerAssociation { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>A prior already delivered to a destination within this window is not sent again.</summary>
    public TimeSpan PriorResendAfter { get; init; } = TimeSpan.FromDays(30);

    public TimeSpan BackoffFor(int attempts)
    {
        var exp = Math.Min(attempts - 1, 20);
        var delay = TimeSpan.FromTicks(BaseBackoff.Ticks * (1L << Math.Max(exp, 0)));
        return delay > MaxBackoff ? MaxBackoff : delay;
    }

    public static RoutingOptions FromConfiguration(IConfiguration c) => new()
    {
        MaxAttempts     = c.GetValue("ROUTING_MAX_ATTEMPTS", 30),
        RemoteStability = TimeSpan.FromSeconds(c.GetValue("REMOTE_STABILITY_SECONDS", 120)),
        SendLease       = TimeSpan.FromMinutes(c.GetValue("ROUTING_SEND_LEASE_MINUTES", 15)),
        PriorResendAfter = TimeSpan.FromDays(c.GetValue("PRIOR_RESEND_AFTER_DAYS", 30)),
    };
}

/// <summary>
/// Singleton wake-up signal for <see cref="QueueProcessorService"/>. Endpoints call
/// <see cref="Notify"/> after queuing work instead of running the queue on a
/// fire-and-forget task that outlives the request's DI scope.
/// </summary>
public sealed class RoutingQueueSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        // Collapse bursts: at most one pending wake-up.
        if (_signal.CurrentCount == 0)
            try { _signal.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>Waits for a notification or the timeout, whichever comes first.</summary>
    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}
