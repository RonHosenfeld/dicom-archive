using DicomTestKit.Anon;
using DicomTestKit.Files;
using DicomTestKit.Net;
using DicomTestKit.Scenarios;

namespace DicomTestKit.Operations;

public sealed record SendRequest
{
    public List<string> Paths { get; init; } = [];
    public DicomTarget? Target { get; init; }
    public string CallingAe { get; init; } = "DTK_SCU";
    public int Parallel { get; init; } = 4;
    public bool DryRun { get; init; }
    public bool Anonymize { get; init; }
    public string? AsPatientId { get; init; }
    public string? AsPatientName { get; init; }
    public string Issuer { get; init; } = "DTK";
    public string? FirstDate { get; init; }
    public bool KeepPrivate { get; init; }
    public int? Seed { get; init; }
    public string? OutDir { get; init; }
    public bool Verbose { get; init; } = true;
}

public sealed record StudySummary(string PatientId, string PatientName, string StudyDate, string Modalities, string Accession,
    int Series, int Instances, long Bytes, string Description, string StudyUid);

public static class SendOperation
{
    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    public static List<StudySummary> Summaries(ScanResult scan) => scan.ByStudy().Select(g =>
    {
        var f = g.First();
        return new StudySummary(f.PatientId, f.PatientName, f.StudyDate,
            string.Join("/", g.Select(x => x.Modality).Where(m => m.Length > 0).Distinct()), f.Accession,
            g.Select(x => x.SeriesUid).Distinct().Count(), g.Count(), g.Sum(x => x.Size), f.StudyDescription, f.StudyUid);
    }).ToList();

    public static async Task<int> RunAsync(SendRequest r, IOpLog log, CancellationToken ct = default)
    {
        using var scan = DicomFileScanner.Scan(r.Paths);
        foreach (var (p, reason) in scan.Skipped.Take(20)) log.Line($"  skipped {p}: {reason}", OpLevel.Detail);
        if (scan.Skipped.Count > 20) log.Line($"  ... and {scan.Skipped.Count - 20} more skipped", OpLevel.Detail);
        if (scan.Files.Count == 0) { log.Line("No DICOM files found.", OpLevel.Warn); return 1; }

        var studies = Summaries(scan);
        log.Line($"Found {scan.Files.Count} instance(s) in {studies.Count} study(ies), {Ops.FormatBytes(scan.Files.Sum(f => f.Size))}", OpLevel.Heading);
        log.Line($"{"PATIENT ID",-16} {"NAME",-24} {"DATE",-10} {"MOD",-6} {"ACCESSION",-16} {"SER",4} {"IMG",6} {"SIZE",10}  DESCRIPTION");
        foreach (var s in studies)
            log.Line($"{Trunc(s.PatientId, 16),-16} {Trunc(s.PatientName, 24),-24} {s.StudyDate,-10} {Trunc(s.Modalities, 6),-6} " +
                     $"{Trunc(s.Accession, 16),-16} {s.Series,4} {s.Instances,6} {Ops.FormatBytes(s.Bytes),10}  {s.Description}");
        if (r.DryRun) return 0;

        Reidentifier? reid = null;
        if (r.Anonymize || !string.IsNullOrWhiteSpace(r.AsPatientId))
        {
            var rng = r.Seed is { } s ? new Random(s) : new Random();
            reid = new Reidentifier(new ReidentifyOptions
            {
                AsPatient = string.IsNullOrWhiteSpace(r.AsPatientId) ? null : Ops.PatientFor(r.AsPatientId, r.AsPatientName, r.Issuer, 'F', rng),
                FirstStudyDate = string.IsNullOrWhiteSpace(r.FirstDate) ? null : DateExpr.Parse(r.FirstDate),
                KeepPrivateTags = r.KeepPrivate,
                Issuer = r.Issuer,
                Salt = r.Seed?.ToString() ?? Guid.NewGuid().ToString("N"),
            }, r.Seed);
        }

        var groups = scan.ByStudy().Select(g => (IReadOnlyList<SendItem>)g.Select(f => new SendItem(
            $"{Trunc(f.Modality, 3)} {Trunc(Path.GetFileName(f.Path), 36)}",
            () =>
            {
                var file = DicomFileScanner.OpenForSend(f.Path);
                reid?.Apply(file);
                return file;
            })).ToList()).ToList();

        int rc;
        if (r.OutDir is not null)
        {
            Ops.WriteAll(groups, r.OutDir, log, r.Verbose);
            rc = 0;
        }
        else
        {
            if (r.Target is null) throw new ArgumentException("A target or an output folder is required");
            log.Line($"Sending to {r.Target}{(reid is not null ? " (re-identified)" : "")} on up to {r.Parallel} association(s)", OpLevel.Heading);
            var contexts = scan.Files.Select(f => (f.SopClassUid, f.TransferSyntaxUid)).Distinct().ToList();
            var result = await StoreScu.SendParallelAsync(r.Target, r.CallingAe, groups, r.Parallel,
                log.InstanceProgress(r.Verbose), contexts, ct);
            log.Summarize(result, $"{studies.Count} study(ies) to {r.Target}");
            rc = result.Failed > 0 ? 1 : 0;
        }

        if (reid is not null)
        {
            foreach (var (orig, p) in reid.Patients)
                log.Line($"  patient {orig.Split('|')[0]} -> {p.PatientId} ({p.DicomName}, issuer {p.Issuer})");
            if (reid.PrivateElementsRemoved > 0 && !r.KeepPrivate)
                log.Line($"  removed {reid.PrivateElementsRemoved} private element(s); keep them with --keep-private (needed for vendor data such as Hologic private tomo)", OpLevel.Warn);
            if (reid.BurnedInAnnotationInstances.Count > 0)
                log.Line($"  WARNING: {reid.BurnedInAnnotationInstances.Count} instance(s) have BurnedInAnnotation=YES; pixel text was not removed", OpLevel.Warn);
        }
        return rc;
    }
}
