using System.CommandLine;
using DicomTestKit.Net;
using DicomTestKit.QueryRetrieve;
using FellowOakDicom;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static DicomTestKit.Cli.CliCommon;

namespace DicomTestKit.Cli;

/// <summary>
/// `dicomtestkit pacs`: a test PACS (Storage + Q/R SCP). Replaces tools/test-pacs/test_pacs.py and keeps
/// its environment variables (AE_TITLE, LISTEN_PORT, HTTP_PORT) and HTTP API (/status, /received, /clear),
/// which the archive server's /api/test-pacs endpoints proxy.
/// </summary>
internal static class PacsCommand
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    public static Command Create()
    {
        var cmd = new Command("pacs", "Run a test PACS: stores/logs everything it receives, answers C-ECHO, C-FIND, C-MOVE and C-GET");
        var ae = new Option<string>("--ae") { Description = "AE title (env AE_TITLE)", DefaultValueFactory = _ => Env("AE_TITLE") ?? "TEST_PACS" };
        var port = new Option<int>("--port") { Description = "DICOM port (env LISTEN_PORT)", DefaultValueFactory = _ => int.Parse(Env("LISTEN_PORT") ?? "10104") };
        var httpPort = new Option<int>("--http-port") { Description = "HTTP status/feed port, 0 = off (env HTTP_PORT)", DefaultValueFactory = _ => int.Parse(Env("HTTP_PORT") ?? "18080") };
        var store = new Option<string?>("--store-dir") { Description = "Keep received files here (enables C-MOVE/C-GET; env STORE_DIR). Omit for log-only", DefaultValueFactory = _ => Env("STORE_DIR") };
        var moveDest = new Option<string[]>("--move-dest") { Description = "Extra C-MOVE destination AE@host:port (repeatable). Config targets are always known", AllowMultipleArgumentsPerToken = true };
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Do not log each received instance" };
        foreach (var o in new Option[] { ae, port, httpPort, store, moveDest, quiet }) cmd.Options.Add(o);

        cmd.SetAction(async (pr, ct) =>
        {
            var cfg = LoadConfig(pr);
            var dests = new Dictionary<string, DicomTarget>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in cfg.All()) dests.TryAdd(t.AeTitle, t);
            foreach (var spec in pr.GetValue(moveDest) ?? []) { var t = cfg.Resolve(spec); dests[t.AeTitle] = t; }
            if (Env("MOVE_DESTINATIONS") is { } envDests)   // "AE@host:port,AE2@host:port"
                foreach (var spec in envDests.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                { var t = cfg.Resolve(spec); dests[t.AeTitle] = t; }

            var options = new TestPacsOptions
            {
                AeTitle = pr.GetValue(ae)!, Port = pr.GetValue(port), StoreDir = pr.GetValue(store) is { } d ? Path.GetFullPath(d) : null,
                MoveDestinations = dests,
            };
            using var pacs = new TestPacs(options);
            pacs.Log += m => Line($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | INFO    | {m}");
            if (!pr.GetValue(quiet))
                pacs.Received += e => Line(
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | INFO    | C-STORE #{e.Seq} | Patient: {e.Instance.Get(DicomTag.PatientName)} ({e.Instance.Get(DicomTag.PatientID)}) | " +
                    $"Study: {e.Instance.Get(DicomTag.StudyInstanceUID)} | SOP: {e.Instance.Sop} | Modality: {e.Instance.Get(DicomTag.Modality)} | " +
                    $"{e.Instance.Get(DicomTag.SeriesDescription)} | {FormatBytes(e.Instance.Bytes)} | from {e.CallingAe}");
            pacs.Start();

            Line($"Test PACS {options.AeTitle} listening on DICOM :{options.Port}" +
                 (pr.GetValue(httpPort) > 0 ? $", HTTP :{pr.GetValue(httpPort)}" : "") +
                 (options.StoreDir is null ? " (log-only: C-MOVE/C-GET unavailable)" : $", storing to {options.StoreDir}"));
            Line($"C-MOVE destinations: {string.Join(", ", dests.Keys.Order())}");

            if (pr.GetValue(httpPort) > 0)
            {
                var app = BuildHttp(pacs, pr.GetValue(httpPort));
                await app.StartAsync(ct);
                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                await app.StopAsync();
            }
            else
            {
                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            }
            return 0;
        });
        return cmd;
    }

    internal static object Entry(ReceivedEvent e) => new
    {
        seq = e.Seq,
        timestamp = e.Timestamp.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        patient_name = e.Instance.Get(DicomTag.PatientName),
        patient_id = e.Instance.Get(DicomTag.PatientID),
        study_uid = e.Instance.Get(DicomTag.StudyInstanceUID),
        series_uid = e.Instance.Get(DicomTag.SeriesInstanceUID),
        sop_uid = e.Instance.Sop,
        sop_class_uid = e.Instance.Get(DicomTag.SOPClassUID),
        modality = e.Instance.Get(DicomTag.Modality),
        accession = e.Instance.Get(DicomTag.AccessionNumber),
        study_date = e.Instance.Get(DicomTag.StudyDate),
        study_description = e.Instance.Get(DicomTag.StudyDescription),
        series_description = e.Instance.Get(DicomTag.SeriesDescription),
        bytes = e.Instance.Bytes,
        calling_ae = e.CallingAe,
    };

    internal static object Studies(TestPacs pacs) => pacs.Index.Snapshot()
        .GroupBy(i => i.Get(DicomTag.StudyInstanceUID))
        .Select(g => new
        {
            study_uid = g.Key,
            patient_id = g.First().Get(DicomTag.PatientID),
            patient_name = g.First().Get(DicomTag.PatientName),
            study_date = g.First().Get(DicomTag.StudyDate),
            accession = g.First().Get(DicomTag.AccessionNumber),
            description = g.First().Get(DicomTag.StudyDescription),
            modalities = g.Select(i => i.Get(DicomTag.Modality)).Distinct().ToArray(),
            series = g.Select(i => i.Get(DicomTag.SeriesInstanceUID)).Distinct().Count(),
            instances = g.Count(),
            bytes = g.Sum(i => i.Bytes),
            last_received = g.Max(i => i.ReceivedAt),
        })
        .OrderByDescending(s => s.last_received)
        .ToList();

    private static WebApplication BuildHttp(TestPacs pacs, int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers.AccessControlAllowOrigin = "*";
            ctx.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
            ctx.Response.Headers.AccessControlAllowHeaders = "Content-Type";
            if (HttpMethods.IsOptions(ctx.Request.Method)) { ctx.Response.StatusCode = 204; return; }
            await next();
        });
        app.MapGet("/status", () => Results.Json(new
        {
            ae_title = pacs.Options.AeTitle,
            uptime_seconds = Math.Round((DateTime.UtcNow - pacs.StartedAt).TotalSeconds, 1),
            total_received = pacs.TotalReceived,
            buffer_size = pacs.Since(0).Count,
            total_bytes = pacs.TotalBytes,
            stored_instances = pacs.Index.Count,
            store_dir = pacs.Options.StoreDir,
            dicom_port = pacs.Options.Port,
        }));
        app.MapGet("/received", (long? since_seq) => Results.Json(pacs.Since(since_seq ?? 0).Select(Entry)));
        app.MapGet("/studies", () => Results.Json(Studies(pacs)));
        app.MapPost("/clear", () => { pacs.Clear(); return Results.Json(new { ok = true }); });
        return app;
    }
}
