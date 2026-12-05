namespace DicomArchive.Server.Services;

/// <summary>One exam's instances that one cache agent stored in one cache location.</summary>
public sealed record PurgeCandidate(
    string AgentAe, int LocationId, int ExamId, string StudyUid,
    DateTime LastReceived, int Instances, long Bytes,
    int PendingRoutes, int DeadRoutes, int DeliveredRoutes,
    bool RemoteRouteActive, bool RemoteDelivered, bool LegalHold);

/// <summary>Why an exam may not be purged yet (None = eligible).</summary>
public enum PurgeBlock
{
    None,
    /// <summary>Routes still queued, sending or retrying.</summary>
    PendingRoutes,
    /// <summary>A remote (agent-pulled) route has not been acknowledged yet.</summary>
    RemoteRoutePending,
    /// <summary>A route gave up (dead): needs an operator before the only copy is removed.</summary>
    DeadRoutes,
    /// <summary>Policy requires delivery to at least one destination, and none happened.</summary>
    NotDelivered,
    LegalHold,
}

public sealed record AgentRetention(int? RetentionDays, bool PurgeRequiresDelivery);

/// <summary>Space used in a cache location against its limit (capacity quota or disk size).</summary>
public sealed record LocationUsage(int LocationId, long UsedBytes, long CapacityBytes, int HighWatermarkPct, int LowWatermarkPct)
{
    public double UsedPct => CapacityBytes <= 0 ? 0 : 100.0 * UsedBytes / CapacityBytes;
    public bool AboveHigh => CapacityBytes > 0 && UsedPct >= HighWatermarkPct;
    public long BytesToFree => CapacityBytes <= 0 ? 0 : Math.Max(0, UsedBytes - CapacityBytes * LowWatermarkPct / 100);
}

public enum PurgeReason { Age, Capacity }

public sealed record PurgeDecision(PurgeCandidate Candidate, PurgeReason Reason);

public sealed record RetentionPlan(
    IReadOnlyList<PurgeDecision> Purge,
    IReadOnlyList<(PurgeCandidate Candidate, PurgeBlock Block)> Blocked,
    IReadOnlyList<int> LocationsStillAboveHigh);

/// <summary>
/// Pure retention rules for cache agents: which exams are safe to purge, and which of them to
/// purge now by age (retention days) or by capacity (oldest first, from above the high
/// watermark down to the low watermark).
/// </summary>
public static class RetentionPlanner
{
    public static PurgeBlock Gate(PurgeCandidate c, bool requiresDelivery)
    {
        if (c.LegalHold) return PurgeBlock.LegalHold;
        if (c.PendingRoutes > 0) return PurgeBlock.PendingRoutes;
        if (c.RemoteRouteActive) return PurgeBlock.RemoteRoutePending;
        if (c.DeadRoutes > 0) return PurgeBlock.DeadRoutes;
        if (requiresDelivery && c.DeliveredRoutes == 0 && !c.RemoteDelivered) return PurgeBlock.NotDelivered;
        return PurgeBlock.None;
    }

    /// <param name="policies">Retention per agent AE (agents not listed are never purged).</param>
    /// <param name="usage">Capacity state per cache location (locations not listed have no capacity trigger).</param>
    public static RetentionPlan Plan(
        IEnumerable<PurgeCandidate> candidates,
        IReadOnlyDictionary<string, AgentRetention> policies,
        IReadOnlyDictionary<int, LocationUsage> usage,
        DateTime now)
    {
        var purge = new List<PurgeDecision>();
        var blocked = new List<(PurgeCandidate, PurgeBlock)>();
        var eligible = new List<PurgeCandidate>();

        foreach (var c in candidates)
        {
            if (!policies.TryGetValue(c.AgentAe, out var policy)) continue;
            var ageDue = policy.RetentionDays is { } days && c.LastReceived <= now.AddDays(-days);
            var block = Gate(c, policy.PurgeRequiresDelivery);
            if (block != PurgeBlock.None)
            {
                // Only worth reporting when retention would otherwise purge it now.
                if (ageDue || (usage.TryGetValue(c.LocationId, out var u) && u.AboveHigh))
                    blocked.Add((c, block));
                continue;
            }
            if (ageDue)
                purge.Add(new PurgeDecision(c, PurgeReason.Age));
            else
                eligible.Add(c);
        }

        var stillAbove = new List<int>();
        foreach (var u in usage.Values.Where(u => u.AboveHigh))
        {
            var toFree = u.BytesToFree - purge.Where(p => p.Candidate.LocationId == u.LocationId).Sum(p => p.Candidate.Bytes);
            foreach (var c in eligible.Where(c => c.LocationId == u.LocationId).OrderBy(c => c.LastReceived).ThenBy(c => c.ExamId))
            {
                if (toFree <= 0) break;
                purge.Add(new PurgeDecision(c, PurgeReason.Capacity));
                toFree -= c.Bytes;
            }
            if (toFree > 0) stillAbove.Add(u.LocationId);
        }

        return new RetentionPlan(purge, blocked, stillAbove);
    }
}
