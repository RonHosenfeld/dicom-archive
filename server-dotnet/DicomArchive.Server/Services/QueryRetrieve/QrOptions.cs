namespace DicomArchive.Server.Services.QueryRetrieve;

/// <summary>Query/Retrieve SCP settings (flat config keys, like the rest of the server).</summary>
public sealed record QrOptions
{
    /// <summary>QR_ENABLED: the C-FIND / C-MOVE / C-GET listener is off unless true.</summary>
    public bool Enabled { get; init; }
    /// <summary>QR_AE_TITLE (default ARCHIVE_QR). Also the calling AE for C-MOVE sub-operations.</summary>
    public string AeTitle { get; init; } = "ARCHIVE_QR";
    /// <summary>QR_LISTEN_PORT (default 11120).</summary>
    public int Port { get; init; } = 11120;
    /// <summary>QR_MAX_RESULTS: C-FIND responses per query (default 500).</summary>
    public int MaxResults { get; init; } = 500;
    /// <summary>QR_ALLOWED_CALLING_AES: comma-separated calling AE titles; empty = any.</summary>
    public IReadOnlySet<string> AllowedCallingAes { get; init; } = new HashSet<string>();
    /// <summary>Instances per C-MOVE sub-association (default 25).</summary>
    public int MoveBatchSize { get; init; } = 25;

    public static QrOptions FromConfiguration(IConfiguration c) => new()
    {
        Enabled = c.GetValue("QR_ENABLED", false),
        AeTitle = string.IsNullOrWhiteSpace(c["QR_AE_TITLE"]) ? "ARCHIVE_QR" : c["QR_AE_TITLE"]!.Trim(),
        Port = c.GetValue("QR_LISTEN_PORT", 11120),
        MaxResults = Math.Max(1, c.GetValue("QR_MAX_RESULTS", 500)),
        AllowedCallingAes = (c["QR_ALLOWED_CALLING_AES"] ?? "")
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase),
        MoveBatchSize = Math.Clamp(c.GetValue("QR_MOVE_BATCH_SIZE", 25), 1, 500),
    };

    public bool IsCallingAeAllowed(string callingAe) =>
        AllowedCallingAes.Count == 0 || AllowedCallingAes.Contains(callingAe.Trim());
}
