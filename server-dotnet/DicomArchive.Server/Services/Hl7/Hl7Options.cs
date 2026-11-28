using System.Net;

namespace DicomArchive.Server.Services.Hl7;

/// <summary>HL7 order interface settings (environment / appsettings).</summary>
public sealed record Hl7Options
{
    /// <summary>HL7_ENABLED — the MLLP listener and POST /api/hl7/messages are off unless true.</summary>
    public bool Enabled { get; init; }
    /// <summary>HL7_LISTEN_PORT — MLLP port (default 2575).</summary>
    public int Port { get; init; } = 2575;
    /// <summary>HL7_ALLOWED_IPS — comma-separated sender addresses; empty = any.</summary>
    public IReadOnlySet<IPAddress> AllowedIps { get; init; } = new HashSet<IPAddress>();
    /// <summary>HL7_ISSUER_MAP — "HOSPA=SITE_A,HOSPB=SITE_B": PID-3 assigning authority → archive issuer.</summary>
    public IReadOnlyDictionary<string, string> IssuerMap { get; init; } = new Dictionary<string, string>();
    /// <summary>HL7_DEFAULT_ISSUER — issuer when PID-3 carries no assigning authority.</summary>
    public string DefaultIssuer { get; init; } = "";
    /// <summary>HL7_ACCESSION_FIELDS — where the accession number is, first non-empty wins.</summary>
    public IReadOnlyList<string> AccessionFields { get; init; } = ["IPC-1", "OBR-18", "ORC-3", "OBR-3"];
    /// <summary>HL7_PRIOR_LEAD_HOURS — priors are sent this long before the scheduled time (default 12).</summary>
    public double PriorLeadHours { get; init; } = 12;
    /// <summary>HL7_TIMEZONE — IANA zone for HL7 times without an offset (default: server local).</summary>
    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Local;
    public int MaxMessageBytes { get; init; } = 1024 * 1024;

    public static Hl7Options FromConfiguration(IConfiguration c)
    {
        static IEnumerable<string> List(string? v) =>
            (v ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var accession = List(c["HL7_ACCESSION_FIELDS"]).ToList();
        foreach (var path in accession)
            if (!Hl7Path.IsValid(path))
                throw new InvalidOperationException($"HL7_ACCESSION_FIELDS: invalid field path '{path}'");

        var tz = c["HL7_TIMEZONE"];
        return new Hl7Options
        {
            Enabled         = c.GetValue("HL7_ENABLED", false),
            Port            = c.GetValue("HL7_LISTEN_PORT", 2575),
            AllowedIps      = List(c["HL7_ALLOWED_IPS"]).Select(IPAddress.Parse).Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToHashSet(),
            IssuerMap       = List(c["HL7_ISSUER_MAP"]).Select(p => p.Split('=', 2))
                                .Where(p => p.Length == 2)
                                .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase),
            DefaultIssuer   = c["HL7_DEFAULT_ISSUER"]?.Trim() ?? "",
            AccessionFields = accession.Count > 0 ? accession : ["IPC-1", "OBR-18", "ORC-3", "OBR-3"],
            PriorLeadHours  = c.GetValue("HL7_PRIOR_LEAD_HOURS", 12.0),
            TimeZone        = string.IsNullOrWhiteSpace(tz) ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(tz),
        };
    }

    public bool IsAllowed(IPAddress? remote)
    {
        if (AllowedIps.Count == 0) return true;
        if (remote is null) return false;
        return AllowedIps.Contains(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote);
    }
}
