using System.CommandLine;
using System.Text.Json;
using DicomTestKit.Cli;
using DicomTestKit.Imaging;
using DicomTestKit.Library;
using DicomTestKit.Net;
using DicomTestKit.Operations;
using DicomTestKit.QueryRetrieve;
using DicomTestKit.Scenarios;
using DicomTestKit.Synth;
using FellowOakDicom;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DicomTestKit.Cli.CliCommon;

namespace DicomTestKit.Web;

/// <summary>
/// `dicomtestkit ui`: a local web page over the same operations as the CLI (send, generate, scenarios,
/// query/retrieve, library) plus an embedded test PACS for receiving and previewing images.
/// Binds to 127.0.0.1 by default: the API can read local folders and has no authentication.
/// </summary>
internal static class WebUi
{
    public static Command Create()
    {
        var cmd = new Command("ui", "Open the DicomTestKit web page (send, generate, scenarios, query/retrieve, receive, library)");
        var port = new Option<int>("--port") { Description = "HTTP port", DefaultValueFactory = _ => 8090 };
        var host = new Option<string>("--host") { Description = "Bind address (default loopback only; the API is unauthenticated)", DefaultValueFactory = _ => "127.0.0.1" };
        var noPacs = new Option<bool>("--no-pacs") { Description = "Do not start the embedded receive PACS" };
        var pacsStore = new Option<string>("--pacs-store") { Description = "Where the embedded PACS keeps received files",
            DefaultValueFactory = _ => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dicomtestkit", "received") };
        var open = new Option<bool>("--open") { Description = "Open the page in the default browser" };
        foreach (var o in new Option[] { port, host, noPacs, pacsStore, open }) cmd.Options.Add(o);

        cmd.SetAction(async (pr, ct) =>
        {
            var cfg = LoadConfig(pr);
            var callingAe = CallingAeOf(pr, cfg);
            TestPacs? pacs = null;
            if (!pr.GetValue(noPacs))
            {
                var dests = new Dictionary<string, DicomTarget>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in cfg.All()) dests.TryAdd(t.AeTitle, t);
                pacs = new TestPacs(new TestPacsOptions
                {
                    AeTitle = cfg.ListenAe, Port = cfg.ListenPort, StoreDir = pr.GetValue(pacsStore), MoveDestinations = dests,
                });
                try { pacs.Start(); }
                catch (Exception ex) { Line($"Embedded PACS not started: {ex.Message}", ConsoleColor.Yellow); pacs.Dispose(); pacs = null; }
            }

            var app = Build(pr.GetValue(host)!, pr.GetValue(port), cfg, callingAe, pacs);
            await app.StartAsync(ct);
            var url = $"http://{(pr.GetValue(host) == "0.0.0.0" ? "localhost" : pr.GetValue(host))}:{pr.GetValue(port)}";
            Line($"DicomTestKit UI: {url}", ConsoleColor.Green);
            if (pacs is not null) Line($"Embedded PACS {cfg.ListenAe} on DICOM port {cfg.ListenPort}, storing to {pacs.Options.StoreDir}");
            if (pr.GetValue(host) != "127.0.0.1" && pr.GetValue(host) != "localhost")
                Line("Warning: the UI is reachable from other machines and has no authentication.", ConsoleColor.Yellow);
            if (pr.GetValue(open))
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            await app.StopAsync();
            pacs?.Dispose();
            return 0;
        });
        return cmd;
    }

    // ── Request bodies ───────────────────────────────────────────────────────

    public sealed record EchoIn(string Target);
    public sealed record ScanIn(List<string> Paths);
    public sealed record SendIn(List<string> Paths, string? Target, bool Anonymize, string? AsPatientId, string? AsPatientName,
        string? Issuer, string? FirstDate, bool KeepPrivate, int? Parallel, int? Seed, string? OutDir);
    public sealed record GenIn(string? Type, string? Vendor, bool HologicPrivate, bool Projections, bool ForProcessing, bool NoFfdm,
        string? Scale, string? Pattern, int? Count, string? PatientId, string? PatientName, string? Issuer, string? Date, int? Seed,
        bool NewFinding, string? Compress, string? OutDir, string? Target, int? Parallel);
    public sealed record ScenarioIn(string? Name, string? Json, int? Patients, string? PatientId, string? Issuer, string? Send,
        string? Scale, string? Vendor, bool Order, bool OrderOnly, string? Hl7, bool IdentityVariants, string? Today, int? Seed,
        string? LibraryPriors, string? Target, string? OutDir, bool DryRun, double? DelaySeconds);
    public sealed record FindIn(string? Target, bool PatientRoot, string? Level, string? PatientId, string? Name, string? Accession,
        string? Study, string? Series, string? Modality, string? Date, string? Description);
    public sealed record RetrieveId(string? PatientId, string? StudyUid, string? SeriesUid, string? SopUid);
    public sealed record MoveIn(string? Target, string Dest, string? Level, List<RetrieveId> Ids, bool PatientRoot);
    public sealed record GetIn(string? Target, string? Level, List<RetrieveId> Ids, string? OutDir, bool ViaMove, bool PatientRoot);
    public sealed record LibraryFetchIn(string Id, int? Studies, int? MaxStudyMb, bool AcceptLicense);

    private static T ParseEnum<T>(string? s, T fallback) where T : struct, Enum =>
        string.IsNullOrWhiteSpace(s) ? fallback : Enum.TryParse<T>(s, true, out var v) ? v
            : throw new ArgumentException($"Invalid {typeof(T).Name} '{s}'");

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static IResult Error(Exception ex) => Results.Json(new { error = ex.Message }, statusCode: 400);

    // ── App ──────────────────────────────────────────────────────────────────

    private static WebApplication Build(string host, int port, TargetConfig cfg, string callingAe, TestPacs? pacs)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://{host}:{port}");
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.PropertyNameCaseInsensitive = true;
        });
        var app = builder.Build();
        var jobs = new JobManager();
        DicomTarget Target(string? spec, string fallback = "archive") => cfg.Resolve(Blank(spec) ?? fallback);

        app.MapGet("/", () =>
        {
            var stream = typeof(WebUi).Assembly.GetManifestResourceStream("index.html")!;
            return Results.Stream(stream, "text/html; charset=utf-8");
        });

        app.MapGet("/api/info", () => Results.Json(new
        {
            callingAe,
            config = cfg.LoadedFrom,
            targets = cfg.All().Select(t => new { t.Name, t.AeTitle, t.Host, t.Port }),
            examTypes = Scenario.ExamTypes.Keys,
            vendors = Enum.GetNames<Vendor>(),
            scales = Enum.GetNames<Scale>(),
            patterns = Enum.GetNames<PixelPattern>(),
            scenarios = Scenario.BuiltIn.Values.Select(s => new
            {
                s.Name, s.Description,
                exams = s.Exams.Select(e => new { e.Offset, e.Type, e.Current, e.NewFinding }),
                json = JsonSerializer.Serialize(s, Scenario.Json),
            }),
            library = LibraryInfo(),
            hl7 = $"{cfg.Hl7Host}:{cfg.Hl7Port}",
            localPacs = pacs is null ? null : new { ae = pacs.Options.AeTitle, port = pacs.Options.Port, storeDir = pacs.Options.StoreDir },
        }));

        app.MapPost("/api/echo", async (EchoIn body) =>
        {
            try
            {
                var t = Target(body.Target);
                var (ok, msg, el) = await StoreScu.EchoAsync(t, callingAe);
                return Results.Json(new { ok, message = msg, ms = (int)el.TotalMilliseconds, target = t.ToString() });
            }
            catch (Exception ex) { return Error(ex); }
        });

        app.MapPost("/api/scan", (ScanIn body) =>
        {
            try
            {
                using var scan = Files.DicomFileScanner.Scan(body.Paths.Where(p => !string.IsNullOrWhiteSpace(p)));
                return Results.Json(new
                {
                    files = scan.Files.Count, bytes = scan.Files.Sum(f => f.Size),
                    skipped = scan.Skipped.Count, skippedExamples = scan.Skipped.Take(10).Select(s => $"{s.Path}: {s.Reason}"),
                    studies = SendOperation.Summaries(scan),
                });
            }
            catch (Exception ex) { return Error(ex); }
        });

        app.MapPost("/api/jobs/send", (SendIn b) => Try(() =>
        {
            var req = new SendRequest
            {
                Paths = b.Paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList(), Anonymize = b.Anonymize,
                AsPatientId = Blank(b.AsPatientId), AsPatientName = Blank(b.AsPatientName), Issuer = Blank(b.Issuer) ?? "DTK",
                FirstDate = Blank(b.FirstDate), KeepPrivate = b.KeepPrivate, Parallel = b.Parallel ?? 4, Seed = b.Seed,
                OutDir = Blank(b.OutDir), Target = Blank(b.OutDir) is null ? Target(b.Target) : null, CallingAe = callingAe,
            };
            return jobs.Start("send", $"Send {string.Join(", ", req.Paths)}", async (job, ct) => (await SendOperation.RunAsync(req, job, ct), null));
        }));

        app.MapPost("/api/jobs/gen", (GenIn b) => Try(() =>
        {
            var req = new GenRequest
            {
                Type = Blank(b.Type) ?? "mg-dbt", Vendor = ParseEnum(b.Vendor, Vendor.Generic), HologicPrivate = b.HologicPrivate,
                Projections = b.Projections, ForProcessing = b.ForProcessing, NoFfdm = b.NoFfdm,
                Scale = ParseEnum(b.Scale, Scale.Full), Pattern = ParseEnum(b.Pattern, PixelPattern.Phantom),
                Count = b.Count ?? 1, PatientId = Blank(b.PatientId), PatientName = Blank(b.PatientName),
                Issuer = Blank(b.Issuer) ?? "DTK", Date = Blank(b.Date) ?? "today", Seed = b.Seed, NewFinding = b.NewFinding,
                Compress = Blank(b.Compress) ?? "none", OutDir = Blank(b.OutDir),
                Target = Blank(b.OutDir) is null ? Target(b.Target) : null, CallingAe = callingAe, Parallel = b.Parallel ?? 1,
            };
            return jobs.Start("gen", $"Generate {req.Count} × {req.Type}", async (job, ct) => (await GenOperation.RunAsync(req, job, ct), null));
        }));

        app.MapPost("/api/jobs/scenario", (ScenarioIn b) => Try(() =>
        {
            var scenario = Blank(b.Json) is { } json
                ? JsonSerializer.Deserialize<Scenario>(json, Scenario.Json) ?? throw new ArgumentException("Empty scenario JSON")
                : Scenario.Load(Blank(b.Name) ?? "mammo-history");
            var (hl7Host, hl7Port) = (cfg.Hl7Host, cfg.Hl7Port);
            if (Blank(b.Hl7) is { } h)
            {
                var i = h.LastIndexOf(':');
                (hl7Host, hl7Port) = i > 0 ? (h[..i], int.Parse(h[(i + 1)..])) : (h, cfg.Hl7Port);
            }
            var req = new ScenarioRequest
            {
                Scenario = scenario, Patients = b.Patients ?? 1, PatientId = Blank(b.PatientId), Issuer = Blank(b.Issuer) ?? "DTK",
                Send = Blank(b.Send) ?? "all", Scale = ParseEnum(b.Scale, Scale.Full),
                Vendor = Blank(b.Vendor) is null ? null : ParseEnum(b.Vendor, Vendor.Generic),
                Order = b.Order, OrderOnly = b.OrderOnly, Hl7Host = hl7Host, Hl7Port = hl7Port,
                IdentityVariants = b.IdentityVariants, Today = Blank(b.Today) ?? "today", Seed = b.Seed,
                LibraryPriors = Blank(b.LibraryPriors), OutDir = Blank(b.OutDir), DryRun = b.DryRun, DelaySeconds = b.DelaySeconds ?? 0,
                Target = Blank(b.OutDir) is null && !b.DryRun ? Target(b.Target) : null, CallingAe = callingAe,
            };
            return jobs.Start("scenario", $"Scenario {scenario.Name}{(b.DryRun ? " (plan)" : "")}", async (job, ct) =>
            {
                var r = await ScenarioOperation.RunAsync(req, job, ct);
                return (r.ExitCode, r.Manifest);
            });
        }));

        app.MapPost("/api/find", async (FindIn b) =>
        {
            try
            {
                var (level, q) = new FindFilters
                {
                    Level = Blank(b.Level) ?? "study", PatientId = Blank(b.PatientId), Name = Blank(b.Name), Accession = Blank(b.Accession),
                    Study = Blank(b.Study), Series = Blank(b.Series), Modality = Blank(b.Modality), Date = Blank(b.Date),
                    Description = Blank(b.Description),
                }.Build();
                var target = Target(b.Target, "archive-qr");
                var rows = await QrScu.FindAsync(target, callingAe, q, b.PatientRoot);
                return Results.Json(new
                {
                    level = QueryMatcher.LevelString(level),
                    target = target.ToString(),
                    rows = rows.Select(r => r.ToKeywordMap()),
                });
            }
            catch (Exception ex) { return Error(ex); }
        });

        List<DicomDataset> Ids(string? level, List<RetrieveId> ids)
        {
            var l = QueryMatcher.ParseLevel(Blank(level) ?? "study");
            return ids.Select(i => QrScu.Identifier(l, Blank(i.PatientId), Blank(i.StudyUid), Blank(i.SeriesUid), Blank(i.SopUid))).ToList();
        }

        app.MapPost("/api/jobs/move", (MoveIn b) => Try(() =>
        {
            var target = Target(b.Target, "archive-qr");
            var ids = Ids(b.Level, b.Ids);
            return jobs.Start("move", $"C-MOVE {ids.Count} item(s) -> {b.Dest}", async (job, ct) =>
            {
                int rc = 0;
                foreach (var id in ids)
                {
                    var r = await QrScu.MoveAsync(target, callingAe, b.Dest, id, b.PatientRoot,
                        new Reporter<RetrieveProgress>(p => { }), ct);
                    job.Line($"{Describe(id)} -> {b.Dest}: {r.FinalStatus}, {r.Completed} completed, {r.Failed} failed ({r.Elapsed.TotalSeconds:0.0}s)",
                        r.Ok && r.Failed == 0 ? OpLevel.Success : OpLevel.Error);
                    if (!r.Ok || r.Failed > 0) rc = 1;
                }
                return (rc, null);
            });
        }));

        app.MapPost("/api/jobs/get", (GetIn b) => Try(() =>
        {
            var target = Target(b.Target, "archive-qr");
            var ids = Ids(b.Level, b.Ids);
            var outDir = Path.GetFullPath(Blank(b.OutDir) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dicomtestkit", "retrieved"));
            if (b.ViaMove && pacs is null) throw new ArgumentException("Retrieve via C-MOVE needs the embedded PACS (start the UI without --no-pacs)");
            return jobs.Start("get", $"{(b.ViaMove ? "C-MOVE here" : "C-GET")} {ids.Count} item(s)", async (job, ct) =>
            {
                int rc = 0;
                foreach (var id in ids)
                {
                    var r = b.ViaMove
                        ? await QrScu.MoveAsync(target, callingAe, pacs!.Options.AeTitle, id, b.PatientRoot, null, ct)
                        : await QrScu.GetAsync(target, callingAe, id, outDir, b.PatientRoot, null, ct);
                    job.Line($"{Describe(id)}: {r.FinalStatus}, {r.Completed} completed, {r.Failed} failed ({r.Elapsed.TotalSeconds:0.0}s)",
                        r.Ok && r.Failed == 0 ? OpLevel.Success : OpLevel.Error);
                    if (!r.Ok || r.Failed > 0) rc = 1;
                }
                job.Line(b.ViaMove ? $"Received into the embedded PACS ({pacs!.Options.StoreDir}); see the Receive tab" : $"Files under {outDir}");
                return (rc, null);
            });
        }));

        app.MapGet("/api/library", () => Results.Json(LibraryInfo()));
        app.MapPost("/api/jobs/library-fetch", (LibraryFetchIn b) => Try(() =>
        {
            var entry = PublicLibrary.Find(b.Id);
            if (entry.NonCommercial && !b.AcceptLicense)
                throw new ArgumentException($"{entry.Collection} is licensed for non-commercial use only; tick 'I accept the license'");
            return jobs.Start("library", $"Fetch {entry.Id}", async (job, ct) =>
            {
                var meta = await new PublicLibrary().FetchAsync(entry, b.Studies ?? entry.DefaultStudies,
                    b.MaxStudyMb ?? entry.DefaultMaxStudyMb, 1, m => job.Line(m), ct);
                job.Line($"{meta.Studies.Count} study(ies) cached. License: {meta.License}. Cite: {meta.CollectionUri}", OpLevel.Success);
                return (0, null);
            });
        }));

        app.MapGet("/api/jobs", () => Results.Json(jobs.All.Select(j => j.Summary())));
        app.MapGet("/api/jobs/{id}", (string id, int? since) => jobs.Get(id) is { } j
            ? Results.Json(new { job = j.Summary(), lines = j.Since(since ?? 0), result = j.Result })
            : Results.NotFound());
        app.MapPost("/api/jobs/{id}/cancel", (string id) =>
        {
            jobs.Get(id)?.Cancel.Cancel();
            return Results.Json(new { ok = true });
        });

        // Embedded receive PACS
        app.MapGet("/api/pacs/status", () => pacs is null ? Results.Json(new { enabled = false }) : Results.Json(new
        {
            enabled = true, ae = pacs.Options.AeTitle, port = pacs.Options.Port, storeDir = pacs.Options.StoreDir,
            totalReceived = pacs.TotalReceived, totalBytes = pacs.TotalBytes, stored = pacs.Index.Count,
        }));
        app.MapGet("/api/pacs/received", (long? since) => pacs is null ? Results.Json(Array.Empty<object>())
            : Results.Json(pacs.Since(since ?? 0).Select(PacsCommand.Entry)));
        app.MapGet("/api/pacs/studies", () => pacs is null ? Results.Json(Array.Empty<object>()) : Results.Json(PacsCommand.Studies(pacs)));
        app.MapGet("/api/pacs/instances", (string study) => pacs is null ? Results.Json(Array.Empty<object>()) : Results.Json(
            pacs.Index.Snapshot().Where(i => i.Get(DicomTag.StudyInstanceUID) == study)
                .OrderBy(i => int.TryParse(i.Get(DicomTag.SeriesNumber), out var n) ? n : 0)
                .Select(i => new
                {
                    sop = i.Sop, modality = i.Get(DicomTag.Modality), series = i.Get(DicomTag.SeriesDescription),
                    seriesNumber = i.Get(DicomTag.SeriesNumber), frames = i.Get(DicomTag.NumberOfFrames), bytes = i.Bytes,
                    sopClass = DicomUID.Parse(i.Get(DicomTag.SOPClassUID)).Name,
                })));
        app.MapGet("/api/pacs/preview/{sop}", (string sop, int? frame, int? size) =>
        {
            var inst = pacs?.Index.Snapshot().FirstOrDefault(i => i.Sop == sop);
            if (inst?.Path is null || !File.Exists(inst.Path)) return Results.NotFound();
            try
            {
                var ds = DicomFile.Open(inst.Path).Dataset;
                return Results.Bytes(PngPreview.Render(ds, frame ?? -1, Math.Clamp(size ?? 900, 64, 2048)), "image/png");
            }
            catch (Exception ex) { return Error(ex); }
        });
        app.MapPost("/api/pacs/clear", () => { pacs?.Clear(); return Results.Json(new { ok = true }); });

        return app;

        IResult Try(Func<Job> start)
        {
            try { return Results.Json(start().Summary()); }
            catch (Exception ex) { return Error(ex); }
        }
    }

    private static object LibraryInfo()
    {
        var lib = new PublicLibrary();
        return new
        {
            root = lib.Root,
            entries = PublicLibrary.Catalog.Select(c =>
            {
                var meta = lib.Load(c.Id);
                return new
                {
                    c.Id, c.Collection, c.Title, c.Notes, c.Modality, c.NonCommercial, c.DefaultStudies,
                    path = lib.EntryDir(c.Id),
                    cachedStudies = meta?.Studies.Count ?? 0,
                    cachedBytes = meta?.Studies.Sum(s => s.Bytes) ?? 0,
                    license = meta?.License, licenseUri = meta?.LicenseUri, citation = meta?.CollectionUri,
                };
            }),
        };
    }

    private static string Describe(DicomDataset id) =>
        string.Join(" ", new[] { DicomTag.QueryRetrieveLevel, DicomTag.PatientID, DicomTag.StudyInstanceUID, DicomTag.SeriesInstanceUID }
            .Where(id.Contains).Select(t => id.Str(t)));
}
