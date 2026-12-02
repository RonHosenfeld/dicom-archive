using System.Text.Json;
using DicomTestKit.Hl7;
using DicomTestKit.Library;
using DicomTestKit.Net;
using DicomTestKit.Scenarios;
using DicomTestKit.Synth;

namespace DicomTestKit.Operations;

public sealed record ScenarioRequest
{
    public Scenario Scenario { get; init; } = Scenario.BuiltIn["mammo-history"];
    public int Patients { get; init; } = 1;
    public string? PatientId { get; init; }
    public string Issuer { get; init; } = "DTK";
    /// <summary>all, priors, current or none.</summary>
    public string Send { get; init; } = "all";
    public double DelaySeconds { get; init; }
    public Scale Scale { get; init; } = Scale.Full;
    public Vendor? Vendor { get; init; }
    public bool Order { get; init; }
    public bool OrderOnly { get; init; }
    public string Hl7Host { get; init; } = "localhost";
    public int Hl7Port { get; init; } = 2575;
    public double OrderLeadHours { get; init; } = 1;
    public bool IdentityVariants { get; init; }
    public string Today { get; init; } = "today";
    public int? Seed { get; init; }
    public string? ManifestPath { get; init; }
    public string? OutDir { get; init; }
    public bool DryRun { get; init; }
    public bool Verbose { get; init; }
    public string? LibraryPriors { get; init; }
    public DicomTarget? Target { get; init; }
    public string CallingAe { get; init; } = "DTK_SCU";
}

public sealed record ScenarioResult(int ExitCode, object Manifest);

public static class ScenarioOperation
{
    public static async Task<ScenarioResult> RunAsync(ScenarioRequest r, IOpLog log, CancellationToken ct = default)
    {
        var scenario = r.Scenario;
        Scenario.Validate(scenario);
        var rng = r.Seed is { } sd ? new Random(sd) : new Random();
        var anchor = DateExpr.Parse(r.Today);
        if (!string.IsNullOrWhiteSpace(r.PatientId) && r.Patients != 1)
            throw new ArgumentException("A patient ID can only be given for a single patient");
        if (r.LibraryPriors is not null) PublicLibrary.Find(r.LibraryPriors);   // validate early

        var plans = new List<PlannedPatient>();
        for (int i = 0; i < Math.Max(1, r.Patients); i++)
        {
            var p = Ops.PatientFor(r.PatientId, null, r.Issuer, scenario.Sex, rng);
            var plan = ScenarioPlanner.Plan(scenario, p, rng, anchor, (t, d) => DateExpr.Parse(t, d),
                o => o with { Scale = r.Scale, Vendor = r.Vendor ?? o.Vendor });
            plans.Add(plan);
            if (r.IdentityVariants)
                plans.AddRange(ScenarioPlanner.IdentityVariants(plan, rng, (t, d) => DateExpr.Parse(t, d), anchor));
        }

        var library = new PublicLibrary();
        string? SourceOf(PlannedExam e)
        {
            if (e.Spec.Source is { Length: > 0 } explicitSource && explicitSource != "phantom") return explicitSource;
            if (r.LibraryPriors is { } lib && !e.IsCurrent
                && PublicLibrary.Find(lib).Modality == ExamOptions.Modality(e.Options.Type)) return "library:" + lib;
            return null;
        }
        bool ShouldSend(PlannedExam e) => r.Send switch
        {
            "priors" => !e.IsCurrent,
            "current" => e.IsCurrent,
            "none" => false,
            _ => true,
        } && !(e.IsCurrent && r.OrderOnly);

        log.Line($"Scenario {scenario.Name}: {scenario.Description}", OpLevel.Heading);
        foreach (var plan in plans) PrintPlan(log, plan, ShouldSend, SourceOf);
        var sentExams = new HashSet<PlannedExam>();
        if (r.DryRun) return new ScenarioResult(0, Manifest(scenario, plans, sentExams, null));
        if (r.OutDir is null && r.Target is null) throw new ArgumentException("A target or an output folder is required");

        var total = new SendResult();
        int rc = 0;
        foreach (var plan in plans)
        {
            foreach (var exam in plan.Exams)
            {
                ct.ThrowIfCancellationRequested();
                if (exam.IsCurrent && (r.Order || r.OrderOnly) && plan.Variant is null)
                    rc |= await SendOrderAsync(r, log, plan, exam, ct);
                if (!ShouldSend(exam)) continue;

                List<SendItem> items;
                if (SourceOf(exam) is { } src && src.StartsWith("library:", StringComparison.OrdinalIgnoreCase))
                {
                    var libId = src["library:".Length..];
                    var cached = library.Pick(libId, $"{plan.Patient.PatientId}|{exam.Ordinal}")
                        ?? throw new InvalidOperationException($"Library '{libId}' is empty. Run: dicomtestkit library fetch {libId}");
                    items = LibraryExamSource.Items(cached, plan.Patient, exam.Study).Select(g => new SendItem(g.Label, () => g.File)).ToList();
                }
                else
                    items = ExamGenerator.Generate(plan.Patient, exam.Study, exam.Options).Select(g => new SendItem(g.Label, () => g.File)).ToList();

                if (r.OutDir is not null)
                {
                    Ops.WriteAll([items], r.OutDir, log, r.Verbose);
                    sentExams.Add(exam);
                    continue;
                }
                var res = await new StoreScu(r.Target!, r.CallingAe).SendAsync(items, log.InstanceProgress(r.Verbose), ct: ct);
                total.Merge(res);
                log.Line($"  {exam.Study.Date:yyyy-MM-dd} {exam.Study.Accession} {exam.Study.Description,-32} " +
                         $"{res.Sent}/{items.Count} sent, {Ops.FormatBytes(res.Bytes)}{(res.Failed > 0 ? $", {res.Failed} FAILED" : "")}",
                    res.Failed > 0 ? OpLevel.Error : OpLevel.Info);
                if (res.Failed == 0) sentExams.Add(exam);
                if (r.DelaySeconds > 0) await Task.Delay(TimeSpan.FromSeconds(r.DelaySeconds), ct);
            }
        }

        var manifest = Manifest(scenario, plans, sentExams, r.Target);
        if (r.ManifestPath is { } mpath)
        {
            File.WriteAllText(mpath, JsonSerializer.Serialize(manifest, Scenario.Json));
            log.Line($"Manifest: {Path.GetFullPath(mpath)}");
        }
        if (r.Target is not null)
        {
            log.Line($"{sentExams.Count} exam(s), {total.Sent} instance(s), {Ops.FormatBytes(total.Bytes)} sent to {r.Target}" +
                     (total.Failed > 0 ? $"; {total.Failed} failed" : ""), total.Failed > 0 ? OpLevel.Warn : OpLevel.Success);
            var current = plans.Where(p => p.Variant is null).SelectMany(p => p.Exams).Where(e => e.IsCurrent).ToList();
            if (current.Count > 0)
                log.Line($"Current exam(s): {string.Join(", ", current.Select(c => c.Study.Accession))}. Check prior selection: GET /api/prior-requests");
        }
        return new ScenarioResult(total.Failed > 0 ? 1 : rc, manifest);
    }

    private static async Task<int> SendOrderAsync(ScenarioRequest r, IOpLog log, PlannedPatient plan, PlannedExam exam, CancellationToken ct)
    {
        var msg = OrderSender.BuildOrm(plan.Patient, exam.Study, ExamOptions.Modality(exam.Options.Type), DateTime.Now.AddHours(r.OrderLeadHours));
        try
        {
            var (code, _) = await OrderSender.SendAsync(r.Hl7Host, r.Hl7Port, msg, ct);
            var ok = code is "AA" or "CA";
            log.Line($"  HL7 ORM^O01 {exam.Study.Accession} -> {r.Hl7Host}:{r.Hl7Port}: ACK {code}", ok ? OpLevel.Success : OpLevel.Error);
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            log.Line($"  HL7 order to {r.Hl7Host}:{r.Hl7Port} failed: {ex.Message} (is HL7_ENABLED=true on the server?)", OpLevel.Error);
            return 1;
        }
    }

    private static void PrintPlan(IOpLog log, PlannedPatient plan, Func<PlannedExam, bool> willSend, Func<PlannedExam, string?> source)
    {
        var p = plan.Patient;
        log.Line($"{p.PatientId} ({p.Issuer}) {p.DicomName}, born {p.BirthDate:yyyy-MM-dd}, {p.Sex}" +
                 (plan.Variant is null ? "" : $"  [variant: {plan.Variant}]"), OpLevel.Heading);
        foreach (var e in plan.Exams)
            log.Line($"  {(e.IsCurrent ? "CURRENT" : "prior  ")} {e.Study.Date:yyyy-MM-dd} {e.Study.Accession,-14} {e.Study.Description,-32} " +
                     $"{e.Options.Vendor}{(e.Options.HologicPrivateTomo ? " private-tomo" : "")}{(e.Options.Projections ? " +proj" : "")}" +
                     $"{(e.Options.NewFinding ? " new-finding" : "")}{(source(e) is { } src ? " [" + src + "]" : "")}{(willSend(e) ? "" : "  (not sent)")}",
                willSend(e) ? OpLevel.Info : OpLevel.Detail);
    }

    public static object Manifest(Scenario s, List<PlannedPatient> plans, HashSet<PlannedExam> sent, DicomTarget? target) => new
    {
        scenario = s.Name,
        generatedAt = DateTime.Now,
        target = target?.ToString(),
        patients = plans.Select(p => new
        {
            patientId = p.Patient.PatientId,
            issuer = p.Patient.Issuer,
            name = p.Patient.DicomName,
            birthDate = p.Patient.BirthDate,
            sex = p.Patient.Sex.ToString(),
            variant = p.Variant,
            exams = p.Exams.Select(e => new
            {
                date = e.Study.Date,
                accession = e.Study.Accession,
                studyUid = e.Study.StudyUid,
                type = e.Spec.Type,
                description = e.Study.Description,
                vendor = e.Options.Vendor.ToString(),
                current = e.IsCurrent,
                sent = sent.Contains(e),
            }).ToList(),
        }).ToList(),
    };
}
