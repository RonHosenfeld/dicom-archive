using DicomTestKit.Net;
using DicomTestKit.Scenarios;
using DicomTestKit.Synth;
using FellowOakDicom;

namespace DicomTestKit.Operations;

public sealed record GenRequest
{
    public string Type { get; init; } = "mg-dbt";
    public Vendor Vendor { get; init; } = Vendor.Generic;
    public bool HologicPrivate { get; init; }
    public bool Projections { get; init; }
    public bool ForProcessing { get; init; }
    public bool NoFfdm { get; init; }
    public Scale Scale { get; init; } = Scale.Full;
    public PixelPattern Pattern { get; init; } = PixelPattern.Phantom;
    public (int Width, int Height)? Size { get; init; }
    public int? Slices { get; init; }
    public int Count { get; init; } = 1;
    public string? PatientId { get; init; }
    public string? PatientName { get; init; }
    public string Issuer { get; init; } = "DTK";
    public string Date { get; init; } = "today";
    public int? Seed { get; init; }
    public bool NewFinding { get; init; }
    public string Compress { get; init; } = "none";
    public string? OutDir { get; init; }
    public DicomTarget? Target { get; init; }
    public string CallingAe { get; init; } = "DTK_SCU";
    public int Parallel { get; init; } = 1;
    public bool DryRun { get; init; }
    public bool Verbose { get; init; } = true;
}

public static class GenOperation
{
    public static async Task<int> RunAsync(GenRequest r, IOpLog log, CancellationToken ct = default)
    {
        if (!Scenario.ExamTypes.TryGetValue(r.Type, out var type))
            throw new ArgumentException($"Unknown exam type '{r.Type}' ({string.Join(", ", Scenario.ExamTypes.Keys)})");
        var options = new ExamOptions
        {
            Type = type, Vendor = r.Vendor, HologicPrivateTomo = r.HologicPrivate, Projections = r.Projections,
            ProjectionsForProcessing = r.ForProcessing, IncludeFfdm = !r.NoFfdm, Scale = r.Scale, Pattern = r.Pattern,
            SizeOverride = r.Size, SlicesOverride = r.Slices, NewFinding = r.NewFinding,
        };
        var rng = r.Seed is { } s ? new Random(s) : new Random();
        var studyDate = DateExpr.Parse(r.Date);
        bool breast = type is ExamType.MgScreening2D or ExamType.MgScreeningDbt or ExamType.MgDiagnostic or ExamType.UsBreast;
        var sex = breast ? 'F' : (rng.Next(2) == 0 ? 'F' : 'M');

        var exams = new List<(PatientIdentity P, StudyInfo S)>();
        for (int i = 0; i < Math.Max(1, r.Count); i++)
        {
            var p = Ops.PatientFor(r.PatientId, r.PatientName, r.Issuer, sex, rng);
            exams.Add((p, ExamGenerator.NewStudy(rng, studyDate, options)));
        }

        if (r.OutDir is null && r.Target is null) throw new ArgumentException("A target or an output folder is required");
        log.Line($"{r.Type} | {options.Vendor} | scale {options.Scale} | pattern {options.Pattern} | " +
                 (r.OutDir is not null ? $"writing to {Path.GetFullPath(r.OutDir)}" : $"target {r.Target}"), OpLevel.Heading);

        if (r.DryRun)
        {
            foreach (var (p, st) in exams)
            {
                log.Line($"{p.PatientId} {p.DicomName} | {st.Date:yyyy-MM-dd} {st.Accession} {st.Description}");
                foreach (var gi in ExamGenerator.Generate(p, st, options))
                    log.Line($"  {gi.Label,-42} {gi.File.Dataset.GetString(DicomTag.SOPClassUID)}", OpLevel.Detail);
            }
            return 0;
        }

        var groups = exams.Select(e =>
        {
            log.Line($"{e.P.PatientId} {e.P.DicomName} | {e.S.Date:yyyy-MM-dd} {e.S.Accession} | {e.S.Description}");
            return (IReadOnlyList<SendItem>)ExamGenerator.Generate(e.P, e.S, options)
                .Select(gi => new SendItem(gi.Label, () => Ops.Compress(gi.File, r.Compress))).ToList();
        }).ToList();

        if (r.OutDir is not null)
        {
            Ops.WriteAll(groups, r.OutDir, log, r.Verbose);
            return 0;
        }
        var result = await StoreScu.SendParallelAsync(r.Target!, r.CallingAe, groups, r.Parallel, log.InstanceProgress(r.Verbose), ct: ct);
        log.Summarize(result, $"{exams.Count} exam(s) to {r.Target}");
        return result.Failed > 0 ? 1 : 0;
    }
}
