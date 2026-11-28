using System.Text;
using System.Text.RegularExpressions;
using DicomArchive.Server.Data;
using DicomArchive.Server.Services.Hl7;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Endpoints;

/// <summary>
/// HL7 orders over HTTP and order visibility.
///   POST /api/hl7/messages        raw ER7 message body (for interface engines that post over HTTP); returns the ACK
///   GET  /api/hl7/messages[/{id}] message log (raw text only on the single-message view)
///   GET  /api/orders              orders and what happened to their priors
///   GET/POST/DELETE /api/procedure-map   procedure code / description → modality
/// </summary>
public static class Hl7Endpoints
{
    public record MappingIn(string? ProcedureCode, string? DescriptionPattern, string Modality);

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/hl7/messages", Receive);
        app.MapGet ("/api/hl7/messages", ListMessages);
        app.MapGet ("/api/hl7/messages/{id:long}", GetMessage);
        app.MapGet ("/api/orders", ListOrders);
        app.MapGet ("/api/procedure-map", (ArchiveDbContext db) => db.ProcedureModalityMap.AsNoTracking().OrderBy(m => m.Id).ToListAsync());
        app.MapPost("/api/procedure-map", AddMapping);
        app.MapDelete("/api/procedure-map/{id:int}", async (ArchiveDbContext db, int id) =>
            await db.ProcedureModalityMap.Where(m => m.Id == id).ExecuteDeleteAsync() > 0 ? Results.NoContent() : Results.NotFound());
    }

    static async Task<IResult> Receive(HttpContext ctx, Hl7Options options, Hl7OrderService handler, CancellationToken ct)
    {
        if (!options.Enabled)
            return Results.Problem("HL7 interface is disabled (HL7_ENABLED=false)", statusCode: 503);
        if (!options.IsAllowed(ctx.Connection.RemoteIpAddress))
            return Results.Problem("Sender not allowed (HL7_ALLOWED_IPS)", statusCode: 403);

        using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
        var raw = await reader.ReadToEndAsync(ct);
        if (raw.Length > options.MaxMessageBytes)
            return Results.Problem("Message too large", statusCode: 413);

        var ack = await handler.HandleAsync(raw, "http", ctx.Connection.RemoteIpAddress?.ToString(), ct);
        return Results.Text(ack, "x-application/hl7-v2+er7", Encoding.UTF8);
    }

    static async Task<IResult> ListMessages(ArchiveDbContext db, string? status = null, int limit = 100)
    {
        var q = db.Hl7Messages.AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(status)) q = q.Where(m => m.Status == status);
        return Results.Ok(await q.OrderByDescending(m => m.Id).Take(Math.Min(limit, 1000))
            .Select(m => new { m.Id, m.ReceivedAt, m.Transport, m.RemoteAddress, m.SendingApplication,
                               m.SendingFacility, m.MessageType, m.ControlId, m.Status, m.AckCode, m.Error })
            .ToListAsync());
    }

    static async Task<IResult> GetMessage(ArchiveDbContext db, long id)
    {
        var m = await db.Hl7Messages.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        return m is null ? Results.NotFound() : Results.Ok(m);
    }

    static async Task<IResult> ListOrders(ArchiveDbContext db, string? status = null, string? mrn = null,
        string? accession = null, int limit = 100)
    {
        var q = db.Orders.AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(status))    q = q.Where(o => o.Status == status);
        if (!string.IsNullOrEmpty(mrn))       q = q.Where(o => o.PatientMrn == mrn);
        if (!string.IsNullOrEmpty(accession)) q = q.Where(o => o.Accession == accession);
        var orders = await q.OrderByDescending(o => o.UpdatedAt).Take(Math.Min(limit, 1000)).ToListAsync();

        var keys = orders.Select(o => "ORDER:" + o.OrderKey).ToList();
        var requests = await db.PriorRouteRequests.AsNoTracking()
            .Where(r => keys.Contains(r.TriggerKey))
            .Select(r => new { r.TriggerKey, r.Id, r.Status, r.NotBefore, r.PriorsSelected, r.InstancesQueued, r.Detail,
                               Destination = r.Destination != null ? r.Destination.Name : null })
            .ToListAsync();

        return Results.Ok(orders.Select(o => new
        {
            o.Id, o.OrderKey, o.Accession, o.PatientMrn, o.PatientIssuer, o.PatientName, o.ProcedureCode,
            o.ProcedureDescription, o.Modality, o.ScheduledAt, o.Status, o.OrderControl, o.StudyUid, o.Detail,
            o.CreatedAt, o.UpdatedAt,
            PriorRequests = requests.Where(r => r.TriggerKey == "ORDER:" + o.OrderKey)
                .Select(r => new { r.Id, r.Destination, r.Status, r.NotBefore, r.PriorsSelected, r.InstancesQueued, r.Detail }),
        }));
    }

    static async Task<IResult> AddMapping(ArchiveDbContext db, MappingIn body)
    {
        var modality = body.Modality?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(modality)) return Results.BadRequest(new { error = "modality is required" });
        if (string.IsNullOrWhiteSpace(body.ProcedureCode) == string.IsNullOrWhiteSpace(body.DescriptionPattern))
            return Results.BadRequest(new { error = "give exactly one of procedure_code or description_pattern" });
        if (!string.IsNullOrWhiteSpace(body.DescriptionPattern))
        {
            try { _ = new Regex(body.DescriptionPattern); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = $"description_pattern: {ex.Message}" }); }
        }
        var code = body.ProcedureCode?.Trim();
        if (code is not null && await db.ProcedureModalityMap.AnyAsync(m => m.ProcedureCode != null && m.ProcedureCode.ToUpper() == code.ToUpper()))
            return Results.Conflict(new { error = $"procedure_code '{code}' is already mapped" });

        var row = new ProcedureModalityMapping
        {
            ProcedureCode = code, DescriptionPattern = body.DescriptionPattern?.Trim(),
            Modality = modality, CreatedAt = DateTime.UtcNow,
        };
        db.ProcedureModalityMap.Add(row);
        await db.SaveChangesAsync();
        return Results.Created($"/api/procedure-map/{row.Id}", row);
    }
}
