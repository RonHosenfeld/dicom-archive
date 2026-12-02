using System.CommandLine;
using DicomTestKit.Operations;
using DicomTestKit.Scenarios;
using DicomTestKit.Synth;
using static DicomTestKit.Cli.CliCommon;

namespace DicomTestKit.Cli;

internal static class GenCommand
{
    // --modality kept for compatibility with the old send_dicom.py
    private static readonly Dictionary<string, string> ModalityAlias = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MG"] = "mg-2d", ["CT"] = "ct-chest", ["MR"] = "mr-brain", ["CR"] = "cr-chest", ["DX"] = "dx-chest", ["US"] = "us-breast",
    };

    public static Command Create()
    {
        var cmd = new Command("gen", "Generate realistic synthetic exams and send them (or write them with --out)");
        var type = new Option<string>("--type") { Description = $"Exam type: {string.Join(", ", Scenario.ExamTypes.Keys)}", DefaultValueFactory = _ => "mg-dbt" };
        type.AcceptOnlyFromAmong([.. Scenario.ExamTypes.Keys]);
        var modality = new Option<string?>("--modality") { Description = "Shortcut: MG, CT, MR, CR, DX, US (overrides --type)" };
        var vendor = new Option<Vendor>("--vendor") { Description = "Equipment flavor: Generic or Hologic", DefaultValueFactory = _ => Vendor.Generic };
        var hologicPrivate = new Option<bool>("--hologic-private") { Description = "Hologic: send tomo as Secondary Capture with private frame data (older software)" };
        var projections = new Option<bool>("--projections") { Description = "DBT: include the tomo projection set (~15 frames per view)" };
        var forProcessing = new Option<bool>("--for-processing") { Description = "Projections as For Processing (raw)" };
        var noFfdm = new Option<bool>("--no-ffdm") { Description = "DBT: omit conventional 2D (tomo + synthesized 2D only)" };
        var scale = new Option<Scale>("--scale") { Description = "Full (realistic sizes), Half, or Tiny (fast smoke tests)", DefaultValueFactory = _ => Scale.Full };
        var pattern = new Option<PixelPattern>("--pattern") { Description = "Phantom, Smpte, Gradient or Random", DefaultValueFactory = _ => PixelPattern.Phantom };
        var size = new Option<string?>("--size") { Description = "Override image size WxH" };
        var slices = new Option<int?>("--slices") { Description = "Override slices (CT/MR/DBT) or images (US)" };
        var count = new Option<int>("--count", "-n") { Description = "Number of exams", DefaultValueFactory = _ => 1 };
        var patientId = new Option<string?>("--patient-id") { Description = "Use this patient ID (same ID => same name/DOB/anatomy every run)" };
        var patientName = new Option<string?>("--patient-name") { Description = "Patient name, Family^Given" };
        var issuer = new Option<string>("--issuer") { Description = "Issuer of Patient ID", DefaultValueFactory = _ => "DTK" };
        var date = new Option<string>("--date") { Description = "Study date: today, 2024-05-01, or relative like -1y", DefaultValueFactory = _ => "today" };
        var seed = new Option<int?>("--seed") { Description = "Random seed for reproducible patients/UIDs" };
        var newFinding = new Option<bool>("--new-finding") { Description = "Add a new lesion compared with earlier exams" };
        var compress = new Option<string>("--compress") { Description = "none or rle", DefaultValueFactory = _ => "none" };
        var outDir = new Option<string?>("--out", "-o") { Description = "Write .dcm files under this folder instead of sending" };
        var parallel = new Option<int>("--parallel", "-p") { Description = "Exams sent concurrently", DefaultValueFactory = _ => 1 };
        var dryRun = new Option<bool>("--dry-run") { Description = "List what would be generated without rendering pixels" };
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Only print failures and the summary" };
        var to = To();

        foreach (var o in new Option[] { type, modality, vendor, hologicPrivate, projections, forProcessing, noFfdm, scale,
                     pattern, size, slices, count, patientId, patientName, issuer, date, seed, newFinding, compress, outDir,
                     parallel, dryRun, quiet, to })
            cmd.Options.Add(o);

        cmd.SetAction(async (pr, ct) =>
        {
            var cfg = LoadConfig(pr);
            var typeKey = pr.GetValue(modality) is { } m
                ? ModalityAlias.GetValueOrDefault(m) ?? throw new ArgumentException($"Unknown modality {m}")
                : pr.GetValue(type)!;
            return await GenOperation.RunAsync(new GenRequest
            {
                Type = typeKey, Vendor = pr.GetValue(vendor), HologicPrivate = pr.GetValue(hologicPrivate),
                Projections = pr.GetValue(projections), ForProcessing = pr.GetValue(forProcessing), NoFfdm = pr.GetValue(noFfdm),
                Scale = pr.GetValue(scale), Pattern = pr.GetValue(pattern), Size = ParseSize(pr.GetValue(size)),
                Slices = pr.GetValue(slices), Count = pr.GetValue(count), PatientId = pr.GetValue(patientId),
                PatientName = pr.GetValue(patientName), Issuer = pr.GetValue(issuer)!, Date = pr.GetValue(date)!,
                Seed = pr.GetValue(seed), NewFinding = pr.GetValue(newFinding), Compress = pr.GetValue(compress)!,
                OutDir = pr.GetValue(outDir),
                Target = pr.GetValue(outDir) is null ? cfg.Resolve(pr.GetValue(to)!) : null,
                CallingAe = CallingAeOf(pr, cfg), Parallel = pr.GetValue(parallel), DryRun = pr.GetValue(dryRun),
                Verbose = !pr.GetValue(quiet),
            }, ConsoleLog, ct);
        });
        return cmd;
    }
}
