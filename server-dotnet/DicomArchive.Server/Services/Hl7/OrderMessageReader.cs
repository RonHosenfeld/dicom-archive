namespace DicomArchive.Server.Services.Hl7;

/// <summary>Patient identity from PID, translated to the archive's (PatientID, issuer) key.</summary>
public sealed record OrderPatient(
    string Mrn, string Issuer, string? AssigningAuthority, string? Name, DateOnly? BirthDate, string? Sex);

/// <summary>One ORC (+ OBR / TQ1 / IPC) group.</summary>
public sealed record OrderInfo
{
    public string Control { get; init; } = "";          // ORC-1: NW, XO, CA, SC, DC, …
    public string? OrderStatus { get; init; }           // ORC-5: SC, IP, CM, CA, HD, …
    public string? PlacerNumber { get; init; }
    public string? FillerNumber { get; init; }
    public string? Accession { get; init; }
    public string? ProcedureCode { get; init; }
    public string? ProcedureDescription { get; init; }
    public string? ModalityHint { get; init; }          // IPC-5 (OMI)
    public string? DiagnosticSection { get; init; }     // OBR-24
    public DateTimeOffset? ScheduledAt { get; init; }
    public string? StudyUid { get; init; }              // IPC-3 (OMI)
    public string? OrderingProvider { get; init; }
    /// <summary>Stable identity of the order: accession, else filler, else placer number.</summary>
    public string? Key => Accession ?? FillerNumber ?? PlacerNumber;
}

public sealed record OrderBatch(OrderPatient Patient, IReadOnlyList<OrderInfo> Orders);

/// <summary>
/// Reads imaging orders from ORM^O01, OMG^O19 and OMI^O23. Field locations that vary by
/// RIS vendor (accession number, assigning-authority → issuer) come from <see cref="Hl7Options"/>.
/// Throws <see cref="Hl7FormatException"/> for content that cannot be used (→ ACK AE).
/// </summary>
public static class OrderMessageReader
{
    public static readonly IReadOnlySet<string> SupportedTypes = new HashSet<string> { "ORM^O01", "OMG^O19", "OMI^O23" };

    public static bool IsSupported(Hl7Message m) => SupportedTypes.Contains($"{m.MessageType}^{m.TriggerEvent}");

    public static OrderBatch Read(Hl7Message msg, Hl7Options options)
    {
        var pid = msg["PID"] ?? throw new Hl7FormatException("Order message has no PID segment");
        var patient = ReadPatient(pid, options);

        var orders = new List<OrderInfo>();
        foreach (var group in Groups(msg))
            orders.Add(ReadOrder(group, options));
        if (orders.Count == 0)
            throw new Hl7FormatException("Order message has no ORC/OBR order group");
        return new OrderBatch(patient, orders);
    }

    private static OrderPatient ReadPatient(Hl7Segment pid, Hl7Options options)
    {
        // PID-3 may repeat (MRN, enterprise ID, SSN…): prefer the identifier typed "MR".
        var ids = pid.Field(3).Repetitions.Where(r => !string.IsNullOrWhiteSpace(r.Value)).ToList();
        if (ids.Count == 0 && !string.IsNullOrWhiteSpace(pid[2]))
            ids = [pid.Field(2)];                                    // PID-2, deprecated external ID
        if (ids.Count == 0)
            throw new Hl7FormatException("PID-3 (patient identifier) is empty");

        var mr = ids.FindIndex(r => string.Equals(r.Component(5), "MR", StringComparison.OrdinalIgnoreCase));
        var id = ids[mr >= 0 ? mr : 0];
        var authority = id.Component(4, 1) ?? id.Component(4, 2);
        var issuer = authority is not null && options.IssuerMap.TryGetValue(authority, out var mapped)
            ? mapped
            : authority ?? options.DefaultIssuer;

        var family = pid.Field(5).Component(1);
        var given  = pid.Field(5).Component(2);
        var name = family is null ? null : given is null ? family : $"{family}^{given}";

        var sex = pid[8]?.Trim().ToUpperInvariant();
        return new OrderPatient(id.Value!.Trim(), issuer.Trim(), authority, name,
            Hl7DateTime.ParseDate(pid[7]), sex is "M" or "F" or "O" ? sex : null);
    }

    /// <summary>Splits the message into order groups: each ORC plus the OBR/TQ1/IPC/NTE that follow it.</summary>
    private static IEnumerable<List<Hl7Segment>> Groups(Hl7Message msg)
    {
        List<Hl7Segment>? current = null;
        foreach (var seg in msg.Segments)
        {
            switch (seg.Id)
            {
                case "ORC":
                    if (current is not null) yield return current;
                    current = [seg];
                    break;
                case "OBR" when current is not null && current.Any(s => s.Id == "OBR"):
                    yield return current;                             // OBR without its own ORC
                    current = [seg];
                    break;
                case "OBR" or "TQ1" or "IPC" or "NTE" or "ZDS":
                    (current ??= []).Add(seg);
                    break;
            }
        }
        if (current is not null && current.Any(s => s.Id is "ORC" or "OBR")) yield return current;
    }

    private static OrderInfo ReadOrder(List<Hl7Segment> g, Hl7Options options)
    {
        string? Get(string path) => Hl7Path.Get(g, path);

        var accession = options.AccessionFields.Select(Get).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var scheduled = new[] { "TQ1-7", "OBR-27.4", "ORC-7.4", "OBR-36", "OBR-7" }
            .Select(p => Hl7DateTime.Parse(Get(p), options.TimeZone))
            .FirstOrDefault(v => v is not null);

        var provFamily = Get("ORC-12.2") ?? Get("OBR-16.2");
        var provGiven  = Get("ORC-12.3") ?? Get("OBR-16.3");

        return new OrderInfo
        {
            Control              = (Get("ORC-1") ?? "NW").Trim().ToUpperInvariant(),
            OrderStatus          = Get("ORC-5")?.Trim().ToUpperInvariant(),
            PlacerNumber         = Get("ORC-2") ?? Get("OBR-2"),
            FillerNumber         = Get("ORC-3") ?? Get("OBR-3"),
            Accession            = accession?.Trim(),
            ProcedureCode        = Get("OBR-4.1") ?? Get("IPC-7.1"),
            ProcedureDescription = Get("OBR-4.2") ?? Get("IPC-7.2") ?? Get("OBR-4.1"),
            ModalityHint         = Get("IPC-5")?.Trim().ToUpperInvariant(),
            DiagnosticSection    = Get("OBR-24")?.Trim().ToUpperInvariant(),
            ScheduledAt          = scheduled,
            StudyUid             = Get("IPC-3"),
            OrderingProvider     = provFamily is null ? null : provGiven is null ? provFamily : $"{provFamily}^{provGiven}",
        };
    }
}
