using DicomArchive.Server.Data;

namespace DicomArchive.Server.Services;

/// <summary>A location as the policy rules see it (pure data, for testability).</summary>
public sealed record LocationInfo(int Id, string Name, string Kind, string Role, string Status)
{
    public bool Writable => Status == StorageLocationStatus.Active;
    public static LocationInfo From(StorageLocation l) => new(l.Id, l.Name, l.Kind, l.Role, l.Status);
}

/// <summary>Requested storage policy for one agent.</summary>
public sealed record AgentStoragePolicyIn(
    string ArchiveMode,
    int? StorageLocationId,
    int? RetentionDays,
    bool PurgeRequiresDelivery = true,
    bool CloudRelayEnabled = false,
    int? RelayLocationId = null);

/// <summary>
/// Pure rules for per-agent storage: validating a policy, and choosing where an incoming
/// instance is written.
/// </summary>
public static class StoragePolicy
{
    public const int MaxRetentionDays = 36500;

    /// <summary>Returns an error message, or null when the policy is valid.</summary>
    /// <param name="location">The chosen write location (null = default location).</param>
    /// <param name="defaultLocation">The default location.</param>
    /// <param name="relay">The chosen relay location, when one is given.</param>
    public static string? Validate(AgentStoragePolicyIn p, LocationInfo? location, LocationInfo defaultLocation, LocationInfo? relay)
    {
        if (p.ArchiveMode is not (AgentArchiveMode.Permanent or AgentArchiveMode.Cache))
            return "archive_mode must be 'permanent' or 'cache'";
        if (p.StorageLocationId is not null && location is null)
            return $"Storage location {p.StorageLocationId} does not exist";

        var target = location ?? defaultLocation;
        if (!target.Writable)
            return $"Storage location '{target.Name}' is {target.Status}; choose an active location";

        if (p.ArchiveMode == AgentArchiveMode.Permanent)
        {
            if (target.Role != StorageLocationRole.Archive)
                return $"A permanent-archive agent must write to an archive location ('{target.Name}' is a {target.Role} location)";
            if (p.RetentionDays is not null)
                return "retention_days applies only to cache agents";
        }
        else
        {
            if (location is null || target.Role != StorageLocationRole.Cache)
                return "A cache agent must write to a location whose role is 'cache' (exams there are purged by retention)";
            if (p.RetentionDays is < 0 or > MaxRetentionDays)
                return $"retention_days must be between 0 and {MaxRetentionDays}";
        }

        if (p.CloudRelayEnabled)
        {
            if (p.RelayLocationId is null || relay is null)
                return "Cloud relay needs a relay location";
            if (relay.Role != StorageLocationRole.Relay || relay.Kind != StorageLocationKind.Azure)
                return $"'{relay.Name}' is not an Azure location with role 'relay'";
            if (!relay.Writable)
                return $"Relay location '{relay.Name}' is {relay.Status}";
        }
        return null;
    }

    /// <summary>Returns an error message, or null when instances may be migrated from source to target.</summary>
    public static string? ValidateMigration(LocationInfo source, LocationInfo target)
    {
        if (source.Id == target.Id)
            return "Source and target must be different locations";
        if (source.Role == StorageLocationRole.Relay || target.Role == StorageLocationRole.Relay)
            return "Relay locations hold transient copies and cannot be migrated";
        if (!target.Writable)
            return $"Target location '{target.Name}' is {target.Status}";
        if (source.Role == StorageLocationRole.Archive && target.Role != StorageLocationRole.Archive)
            return "Archived instances can only move to another archive location (moving them to a cache would let retention purge them)";
        return null;
    }

    /// <summary>
    /// Where an incoming instance is written.
    /// <list type="bullet">
    /// <item>New instance: the agent's location if it is writable, else the default location.</item>
    /// <item>An already-stored instance stays where it is (a corrected re-send overwrites in place),
    /// unless it sits in a cache and a permanent agent re-sends it — then it is promoted.</item>
    /// <item>An archived instance is never demoted into a cache.</item>
    /// </list>
    /// </summary>
    /// <param name="agentLocation">The receiving agent's configured location (null = none / unregistered).</param>
    /// <param name="existing">Location of the already-stored copy, when there is one.</param>
    public static LocationInfo ChooseTarget(LocationInfo? agentLocation, LocationInfo defaultLocation, LocationInfo? existing)
    {
        var target = agentLocation is { Writable: true } ? agentLocation : defaultLocation;
        if (existing is null) return target;

        if (existing.Role == StorageLocationRole.Archive && target.Role != StorageLocationRole.Archive)
            return existing.Writable ? existing : defaultLocation;      // never demote
        if (existing.Role == StorageLocationRole.Cache && target.Role == StorageLocationRole.Archive)
            return target;                                              // promote
        return existing.Writable ? existing : target;
    }
}
