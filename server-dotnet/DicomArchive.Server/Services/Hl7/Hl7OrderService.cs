using System.Text.RegularExpressions;
using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services.Hl7;

/// <summary>
/// Handles one inbound HL7 message end to end and returns the ACK to send back.
///
///   raw ──parse──▶ hl7_messages (stored first) ──▶ duplicate? / supported type?
///                                                     │
///         OrderMessageReader ──▶ per order: modality ─┤ procedure map / IPC-5 / OBR-24
///                                patient   ───────────┤ (patient_id, issuer); DOB / sex check
///                                orders row ──────────┤ NW / XO / CA / HD / SC → status
///                                prior requests ──────┘ create · reschedule · cancel
///                                                         (PriorRoutingService sends them
///                                                          when not_before is reached)
/// ACK: AA processed (also duplicates and ignored types) · AE unusable content ·
///      AR system problem — the sender should retry.
/// </summary>
public sealed class Hl7OrderService(
    IDbContextFactory<ArchiveDbContext> dbFactory,
    Hl7Options options,
    RoutingQueueSignal queueSignal,
    ILogger<Hl7OrderService> logger)
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> DicomModalities =
        ["MG", "US", "CT", "MR", "CR", "DX", "NM", "PT", "XA", "RF", "OT", "BMD", "IO", "PX", "RG", "ES", "OP", "SM", "XC", "OCT", "IVUS"];

    public async Task<string> HandleAsync(string raw, string transport, string? remote, CancellationToken ct = default)
    {
        Hl7Message msg;
        try
        {
            msg = Hl7Message.Parse(raw);
        }
        catch (Hl7FormatException ex)
        {
            await TryLogUnparseableAsync(raw, transport, remote, ex.Message);
            logger.LogWarning("HL7 message from {Remote} rejected: {Error}", remote, ex.Message);
            return Hl7Ack.Build(null, "AE", ex.Message);
        }

        long logId;
        try
        {
            logId = await LogAsync(raw, transport, remote, msg, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not store HL7 message {ControlId}", msg.ControlId);
            return Hl7Ack.Build(msg, "AR", "Archive is temporarily unable to store the message; please retry");
        }

        try
        {
            if (await IsDuplicateAsync(msg, logId, ct))
                return await FinishAsync(logId, msg, "duplicate", "AA", "Duplicate message (already processed)");

            if (!OrderMessageReader.IsSupported(msg))
                return await FinishAsync(logId, msg, "ignored", "AA",
                    $"Message type {msg.MessageType}^{msg.TriggerEvent} is not handled; ignored");

            var batch = OrderMessageReader.Read(msg, options);
            var summary = await ProcessAsync(batch, msg, logId, ct);
            queueSignal.Notify();
            logger.LogInformation("HL7 {Type} {ControlId} from {Facility}: {Summary}",
                $"{msg.MessageType}^{msg.TriggerEvent}", msg.ControlId, msg.SendingFacility, summary);
            return await FinishAsync(logId, msg, "processed", "AA", null, summary);
        }
        catch (Hl7FormatException ex)
        {
            logger.LogWarning("HL7 {ControlId} not usable: {Error}", msg.ControlId, ex.Message);
            return await FinishAsync(logId, msg, "error", "AE", ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "HL7 {ControlId} processing failed", msg.ControlId);
            return await FinishAsync(logId, msg, "error", "AR", "Archive could not process the message; please retry");
        }
    }

    // ── Processing ────────────────────────────────────────────────────────────

    private async Task<string> ProcessAsync(OrderBatch batch, Hl7Message msg, long logId, CancellationToken ct)
    {
        await using var probe = await dbFactory.CreateDbContextAsync(ct);
        return await probe.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            var map = await db.ProcedureModalityMap.AsNoTracking().OrderBy(m => m.Id).ToListAsync(ct);
            var rules = await db.RoutingRules.AsNoTracking()
                .Include(r => r.RuleDestinations).ThenInclude(rd => rd.Destination)
                .Where(r => r.Enabled && r.OnOrder && r.PriorCount > 0)
                .OrderBy(r => r.Priority).ThenBy(r => r.Id)
                .ToListAsync(ct);

            var p = batch.Patient;
            var patient = await db.Patients.AsNoTracking()
                .FirstOrDefaultAsync(x => x.PatientId == p.Mrn && x.Issuer == p.Issuer, ct);
            var facility = msg.SendingFacility ?? "";
            var summaries = new List<string>();

            foreach (var o in batch.Orders)
            {
                if (o.Key is null)
                {
                    summaries.Add("order without accession / placer / filler number skipped");
                    continue;
                }

                var orderKey = $"{facility}|{o.Key}";
                var order = await db.Orders.FirstOrDefaultAsync(x => x.OrderKey == orderKey, ct);
                if (order is null)
                {
                    order = new ImagingOrder { OrderKey = orderKey, CreatedAt = DateTime.UtcNow };
                    db.Orders.Add(order);
                }

                order.SendingFacility      = facility;
                order.Accession            = o.Accession ?? order.Accession;
                order.PlacerNumber         = o.PlacerNumber ?? order.PlacerNumber;
                order.FillerNumber         = o.FillerNumber ?? order.FillerNumber;
                order.PatientMrn           = p.Mrn;
                order.PatientIssuer        = p.Issuer;
                order.PatientName          = p.Name ?? order.PatientName;
                order.BirthDate            = p.BirthDate ?? order.BirthDate;
                order.Sex                  = p.Sex ?? order.Sex;
                order.PatientId            = patient?.Id;
                order.ProcedureCode        = o.ProcedureCode ?? order.ProcedureCode;
                order.ProcedureDescription = o.ProcedureDescription ?? order.ProcedureDescription;
                order.Modality             = ResolveModality(o, map) ?? order.Modality;
                order.OrderingProvider     = o.OrderingProvider ?? order.OrderingProvider;
                order.ScheduledAt          = o.ScheduledAt?.UtcDateTime ?? order.ScheduledAt;
                order.StudyUid             = o.StudyUid ?? order.StudyUid;
                order.OrderControl         = o.Control;
                order.Status               = NextStatus(order.Status, o);
                order.LastMessageId        = logId;
                order.UpdatedAt            = DateTime.UtcNow;

                string detail;
                if (patient is null)
                {
                    detail = $"patient {p.Mrn}^{p.Issuer} has no archived studies — no priors";
                }
                else if (order.Status is "cancelled" or "held")
                {
                    var n = await RouterService.ExecuteAsync(db, """
                        UPDATE prior_route_requests
                        SET status = 'cancelled', detail = @p1, processed_at = NOW()
                        WHERE trigger_key = @p0 AND status = 'pending'
                        """, "ORDER:" + orderKey, $"order {order.Status} ({o.Control})");
                    detail = $"order {order.Status}; {n} pending prior request(s) cancelled";
                }
                else if (order.Status == "scheduled")
                {
                    await CheckIdentityAsync(db, patient, p, orderKey, facility);
                    detail = await RequestPriorsAsync(db, rules, order, patient.Id);
                }
                else
                {
                    detail = $"order {order.Status}";
                }

                order.Detail = detail;
                summaries.Add($"{o.Key}: {detail}");
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return string.Join("; ", summaries);
        });
    }

    /// <summary>Creates (or reschedules) one prior request per matching on-order rule × destination.</summary>
    private async Task<string> RequestPriorsAsync(
        ArchiveDbContext db, List<RoutingRule> rules, ImagingOrder order, int patientId)
    {
        var now = DateTime.UtcNow;
        var notBefore = order.ScheduledAt is { } s ? s.AddHours(-options.PriorLeadHours) : now;
        if (notBefore < now) notBefore = now;
        var refDate = order.ScheduledAt is { } sched
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(sched, DateTimeKind.Utc), options.TimeZone))
            : DateOnly.FromDateTime(now);

        int matched = 0, requested = 0;
        foreach (var rule in rules)
        {
            // An order has no sending / receiving AE or body part yet: rules that depend on
            // them cannot be evaluated and are not applied to orders.
            if (!string.IsNullOrEmpty(rule.MatchAeTitle) || !string.IsNullOrEmpty(rule.MatchReceivingAe) ||
                !string.IsNullOrEmpty(rule.MatchBodyPart))
                continue;
            if (rule.MatchModality is not null && rule.MatchModality != order.Modality) continue;
            if (!PatternMatches(rule.MatchDescriptionPattern, order.ProcedureDescription)) continue;
            if (!PatternMatches(rule.MatchReferringPattern, order.OrderingProvider)) continue;

            foreach (var rd in rule.RuleDestinations.Where(rd => rd.Destination.Enabled))
            {
                matched++;
                requested += await RouterService.ExecuteAsync(db, """
                    INSERT INTO prior_route_requests
                        (trigger_type, trigger_key, trigger_accession, trigger_modality, patient_id,
                         reference_date, rule_id, destination_id, not_before, status, created_at)
                    VALUES ('order', @p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, 'pending', NOW())
                    ON CONFLICT (trigger_key, rule_id, destination_id) DO UPDATE
                        SET not_before       = EXCLUDED.not_before,
                            reference_date   = EXCLUDED.reference_date,
                            trigger_modality = EXCLUDED.trigger_modality,
                            patient_id       = EXCLUDED.patient_id,
                            status           = 'pending',
                            detail           = NULL
                        WHERE prior_route_requests.status IN ('pending', 'cancelled')
                    """, "ORDER:" + order.OrderKey, order.Accession, order.Modality, patientId,
                         refDate, rule.Id, rd.DestinationId, notBefore);
            }
        }

        if (matched == 0)
            return $"no on-order rule matches ({order.Modality ?? "unknown modality"}: {order.ProcedureDescription})";
        return $"{requested} of {matched} prior request(s) pending, due {notBefore:yyyy-MM-dd HH:mm} UTC";
    }

    /// <summary>
    /// The RIS and the archive must agree on who the patient is before priors are sent:
    /// a DOB / sex mismatch is recorded as an identity conflict, which blocks prior routing.
    /// </summary>
    private static async Task CheckIdentityAsync(ArchiveDbContext db, Patient patient, OrderPatient p,
        string orderKey, string facility)
    {
        async Task Conflict(string field, string existing, string incoming) =>
            await RouterService.ExecuteAsync(db, """
                INSERT INTO patient_identity_conflicts
                    (patient_id, study_uid, field, existing_value, incoming_value, sending_ae)
                VALUES (@p0, @p1, @p2, @p3, @p4, @p5)
                ON CONFLICT (patient_id, study_uid, field) DO NOTHING
                """, patient.Id, "ORDER:" + orderKey, field, existing, incoming, "HL7:" + facility);

        if (patient.BirthDate is { } kb && p.BirthDate is { } ib && kb != ib)
            await Conflict("birth_date", kb.ToString("yyyy-MM-dd"), ib.ToString("yyyy-MM-dd"));
        var ks = patient.Sex?.Trim();
        if (!string.IsNullOrEmpty(ks) && p.Sex is not null && !string.Equals(ks, p.Sex, StringComparison.OrdinalIgnoreCase))
            await Conflict("sex", ks, p.Sex);
    }

    // ── Rules for order status and modality ──────────────────────────────────

    /// <summary>ORC-1 order control (and ORC-5 order status) → archive order status.</summary>
    public static string NextStatus(string current, OrderInfo o)
    {
        static string? FromOrderStatus(string? s) => s switch
        {
            "CA" or "DC" => "cancelled",
            "CM"         => "completed",
            "IP"         => "in_progress",
            "HD"         => "held",
            "SC"         => "scheduled",
            _            => null,
        };

        return o.Control switch
        {
            "CA" or "OC" or "DC" or "CR" or "DR" or "OD" => "cancelled",
            "HD" or "OH"                                 => "held",
            "RL" or "OR"                                 => "scheduled",
            "SC"                                         => FromOrderStatus(o.OrderStatus) ?? current,
            _ /* NW, XO, XX, … */                        => FromOrderStatus(o.OrderStatus) ?? "scheduled",
        };
    }

    /// <summary>IPC-5 → procedure-code map → OBR-24 (if a DICOM modality) → description patterns.</summary>
    public static string? ResolveModality(OrderInfo o, IReadOnlyList<ProcedureModalityMapping> map)
    {
        if (!string.IsNullOrWhiteSpace(o.ModalityHint)) return o.ModalityHint;

        if (o.ProcedureCode is { } code)
        {
            var byCode = map.FirstOrDefault(m => m.ProcedureCode is not null &&
                                                 string.Equals(m.ProcedureCode, code, StringComparison.OrdinalIgnoreCase));
            if (byCode is not null) return byCode.Modality;
        }

        if (o.DiagnosticSection is { } dss && DicomModalities.Contains(dss)) return dss;

        var desc = o.ProcedureDescription ?? "";
        foreach (var m in map.Where(m => m.DescriptionPattern is not null))
        {
            try
            {
                if (Regex.IsMatch(desc, m.DescriptionPattern!, RegexOptions.IgnoreCase, RegexTimeout))
                    return m.Modality;
            }
            catch (Exception ex) when (ex is RegexMatchTimeoutException or ArgumentException) { /* skip bad row */ }
        }
        return null;
    }

    private static bool PatternMatches(string? pattern, string? value)
    {
        if (string.IsNullOrEmpty(pattern)) return true;
        try { return Regex.IsMatch(value ?? "", pattern, RegexOptions.IgnoreCase, RegexTimeout); }
        catch (Exception ex) when (ex is RegexMatchTimeoutException or ArgumentException) { return false; }
    }

    // ── Message log ──────────────────────────────────────────────────────────

    private async Task<long> LogAsync(string raw, string transport, string? remote, Hl7Message msg, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = new Hl7MessageLog
        {
            ReceivedAt = DateTime.UtcNow, Transport = transport, RemoteAddress = remote,
            SendingApplication = msg.SendingApplication, SendingFacility = msg.SendingFacility,
            MessageType = $"{msg.MessageType}^{msg.TriggerEvent}", ControlId = msg.ControlId,
            Status = "received", Raw = raw,
        };
        db.Hl7Messages.Add(row);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    private async Task TryLogUnparseableAsync(string raw, string transport, string? remote, string error)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            db.Hl7Messages.Add(new Hl7MessageLog
            {
                ReceivedAt = DateTime.UtcNow, Transport = transport, RemoteAddress = remote,
                Status = "error", AckCode = "AE", Error = error, Raw = raw,
            });
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not store unparseable HL7 message");
        }
    }

    private async Task<bool> IsDuplicateAsync(Hl7Message msg, long logId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(msg.ControlId)) return false;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var facility = msg.SendingFacility;
        return await db.Hl7Messages.AnyAsync(m => m.Id != logId && m.ControlId == msg.ControlId &&
                                                  m.SendingFacility == facility &&
                                                  (m.Status == "processed" || m.Status == "ignored"), ct);
    }

    private async Task<string> FinishAsync(long logId, Hl7Message msg, string status, string ackCode,
        string? error, string? summary = null)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            await db.Hl7Messages.Where(m => m.Id == logId).ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, status)
                .SetProperty(m => m.AckCode, ackCode)
                .SetProperty(m => m.Error, error ?? summary));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not update HL7 message {Id}", logId);
        }
        return Hl7Ack.Build(msg, ackCode, error);
    }
}
