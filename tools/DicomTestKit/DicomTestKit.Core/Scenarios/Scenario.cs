using System.Text.Json;
using System.Text.Json.Serialization;
using DicomTestKit.Synth;

namespace DicomTestKit.Scenarios;

/// <summary>One exam in a patient timeline. Offsets are relative to the scenario's "today".</summary>
public sealed record ScenarioExam
{
    /// <summary>today, -1y, -6m, -30d, -1y2m, or an absolute yyyy-MM-dd.</summary>
    public string Offset { get; init; } = "today";
    /// <summary>mg-2d, mg-dbt, mg-diag, us-breast, ct-chest, mr-brain, cr-chest, dx-chest</summary>
    public string Type { get; init; } = "mg-dbt";
    /// <summary>The study being "read" now; its priors are every earlier exam. Exactly one per scenario.</summary>
    public bool Current { get; init; }
    public bool NewFinding { get; init; }
    public Vendor? Vendor { get; init; }
    public bool? Projections { get; init; }
    public bool? HologicPrivate { get; init; }
    public bool? NoFfdm { get; init; }
    /// <summary>Overrides the default study description.</summary>
    public string? Description { get; init; }
    /// <summary>Minutes after 08:00 on the exam day (orders same-day exams, e.g. diagnostic MG then US).</summary>
    public int? MinuteOfDay { get; init; }
    /// <summary>"phantom" (default) or "library:&lt;catalog-id&gt;" to use a cached public study.</summary>
    public string? Source { get; init; }
}

public sealed record Scenario
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public char Sex { get; init; } = 'F';
    public List<ScenarioExam> Exams { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static Scenario Load(string nameOrPath)
    {
        if (BuiltIn.TryGetValue(nameOrPath, out var s)) return s;
        if (!File.Exists(nameOrPath))
            throw new FileNotFoundException(
                $"No built-in scenario or file named '{nameOrPath}'. Built-in: {string.Join(", ", BuiltIn.Keys)}");
        var loaded = JsonSerializer.Deserialize<Scenario>(File.ReadAllText(nameOrPath), Json)
                     ?? throw new InvalidDataException($"{nameOrPath} is empty");
        Validate(loaded);
        return loaded with { Name = string.IsNullOrEmpty(loaded.Name) ? Path.GetFileNameWithoutExtension(nameOrPath) : loaded.Name };
    }

    public static void Validate(Scenario s)
    {
        if (s.Exams.Count == 0) throw new InvalidDataException("Scenario has no exams");
        if (s.Exams.Count(e => e.Current) > 1) throw new InvalidDataException("At most one exam may be marked current");
        foreach (var e in s.Exams)
            if (!ExamTypes.ContainsKey(e.Type)) throw new InvalidDataException($"Unknown exam type '{e.Type}'");
    }

    public static readonly IReadOnlyDictionary<string, ExamType> ExamTypes = new Dictionary<string, ExamType>(StringComparer.OrdinalIgnoreCase)
    {
        ["mg-2d"] = ExamType.MgScreening2D,
        ["mg-dbt"] = ExamType.MgScreeningDbt,
        ["mg-diag"] = ExamType.MgDiagnostic,
        ["us-breast"] = ExamType.UsBreast,
        ["ct-chest"] = ExamType.CtChest,
        ["mr-brain"] = ExamType.MrBrain,
        ["cr-chest"] = ExamType.CrChest,
        ["dx-chest"] = ExamType.DxChest,
    };

    public static readonly IReadOnlyDictionary<string, Scenario> BuiltIn = new Dictionary<string, Scenario>(StringComparer.OrdinalIgnoreCase)
    {
        ["mammo-history"] = new()
        {
            Name = "mammo-history",
            Description = "Breast imaging history: 2D screening, DBT screenings, a diagnostic work-up with US, and a current DBT screening",
            Exams =
            [
                new() { Offset = "-4y", Type = "mg-2d" },
                new() { Offset = "-3y", Type = "mg-dbt" },
                new() { Offset = "-2y", Type = "mg-diag", NewFinding = true, MinuteOfDay = 60 },
                new() { Offset = "-2y", Type = "us-breast", MinuteOfDay = 120 },
                new() { Offset = "-1y", Type = "mg-dbt" },
                new() { Offset = "today", Type = "mg-dbt", Current = true },
            ],
        },
        ["mammo-callback"] = new()
        {
            Name = "mammo-callback",
            Description = "Two normal DBT screenings, then a screening with a new finding and a diagnostic callback (current)",
            Exams =
            [
                new() { Offset = "-2y", Type = "mg-dbt" },
                new() { Offset = "-1y", Type = "mg-dbt" },
                new() { Offset = "-3w", Type = "mg-dbt", NewFinding = true },
                new() { Offset = "today", Type = "mg-diag", NewFinding = true, Current = true },
            ],
        },
        ["hologic-history"] = new()
        {
            Name = "hologic-history",
            Description = "Hologic-style site: older exams with private Secondary Capture tomo, current with standard DBT objects and projections",
            Exams =
            [
                new() { Offset = "-3y", Type = "mg-dbt", Vendor = Synth.Vendor.Hologic, HologicPrivate = true },
                new() { Offset = "-2y", Type = "mg-dbt", Vendor = Synth.Vendor.Hologic, HologicPrivate = true },
                new() { Offset = "-1y", Type = "mg-dbt", Vendor = Synth.Vendor.Hologic },
                new() { Offset = "today", Type = "mg-dbt", Vendor = Synth.Vendor.Hologic, Projections = true, Current = true },
            ],
        },
        ["chest-history"] = new()
        {
            Name = "chest-history",
            Description = "Chest radiographs and a prior CT, with a current CT chest (tests modality-filtered prior rules)",
            Sex = 'M',
            Exams =
            [
                new() { Offset = "-3y", Type = "cr-chest" },
                new() { Offset = "-2y", Type = "ct-chest" },
                new() { Offset = "-1y", Type = "dx-chest" },
                new() { Offset = "-2m", Type = "dx-chest" },
                new() { Offset = "today", Type = "ct-chest", Current = true },
            ],
        },
        ["mixed-history"] = new()
        {
            Name = "mixed-history",
            Description = "Breast imaging plus unrelated chest and brain studies (tests description/modality prior filters)",
            Exams =
            [
                new() { Offset = "-5y", Type = "mr-brain" },
                new() { Offset = "-3y", Type = "mg-2d" },
                new() { Offset = "-2y", Type = "cr-chest" },
                new() { Offset = "-1y", Type = "mg-dbt" },
                new() { Offset = "-6m", Type = "ct-chest" },
                new() { Offset = "today", Type = "mg-dbt", Current = true },
            ],
        },
    };
}

/// <summary>A scenario resolved for one patient: identities, dates, accessions, UIDs.</summary>
public sealed record PlannedExam(int Ordinal, ScenarioExam Spec, ExamOptions Options, StudyInfo Study)
{
    public bool IsCurrent => Spec.Current;
}

public sealed record PlannedPatient(PatientIdentity Patient, List<PlannedExam> Exams, string? Variant = null);

public static class ScenarioPlanner
{
    public delegate DateOnly DateParser(string text, DateOnly today);

    /// <summary>
    /// Plan exams for one patient. Exams are ordered chronologically; the newest is treated as current
    /// when none is marked. Anatomy evolves with each exam (same breast, small changes).
    /// </summary>
    public static PlannedPatient Plan(Scenario s, PatientIdentity patient, Random rng, DateOnly today,
        DateParser parseDate, Func<ExamOptions, ExamOptions>? customize = null)
    {
        var ordered = s.Exams
            .Select((e, i) => (Exam: e, Date: parseDate(e.Offset, today), Index: i))
            .OrderBy(x => x.Date).ThenBy(x => x.Exam.MinuteOfDay ?? 0).ThenBy(x => x.Index)
            .ToList();
        bool anyCurrent = ordered.Any(x => x.Exam.Current);
        var planned = new List<PlannedExam>();
        for (int i = 0; i < ordered.Count; i++)
        {
            var (e, date, _) = ordered[i];
            var spec = !anyCurrent && i == ordered.Count - 1 ? e with { Current = true } : e;
            var options = new ExamOptions
            {
                Type = Scenario.ExamTypes[spec.Type],
                Vendor = spec.Vendor ?? Vendor.Generic,
                Projections = spec.Projections ?? false,
                HologicPrivateTomo = spec.HologicPrivate ?? false,
                IncludeFfdm = !(spec.NoFfdm ?? false),
                NewFinding = spec.NewFinding,
                ExamOrdinal = i,
            };
            if (customize is not null) options = customize(options) with { ExamOrdinal = i };
            var study = ExamGenerator.NewStudy(rng, date, options);
            if (spec.MinuteOfDay is { } m) study = study with { Time = new TimeOnly(8, 0).AddMinutes(m) };
            if (spec.Description is { Length: > 0 } d) study = study with { Description = d };
            planned.Add(new PlannedExam(i, spec, options, study));
        }
        return new PlannedPatient(patient, planned);
    }

    /// <summary>
    /// Identity edge cases for the archive's identity handling: the same Patient ID under another issuer,
    /// and the same ID + issuer with a different name / birth date (should raise an identity conflict).
    /// </summary>
    public static IEnumerable<PlannedPatient> IdentityVariants(PlannedPatient p, Random rng, DateParser parseDate, DateOnly today)
    {
        var prior = p.Exams.FirstOrDefault(e => !e.IsCurrent) ?? p.Exams[0];
        StudyInfo NewStudy() => ExamGenerator.NewStudy(rng, prior.Study.Date.AddDays(-30), prior.Options);

        yield return new PlannedPatient(p.Patient with { Issuer = p.Patient.Issuer + "_OTHER" },
            [prior with { Study = NewStudy() }], "same ID, different issuer (a different patient)");
        yield return new PlannedPatient(p.Patient with
            {
                GivenName = p.Patient.GivenName + "X",
                BirthDate = p.Patient.BirthDate.AddYears(1),
            },
            [prior with { Study = NewStudy() }], "same ID and issuer, different name and birth date (identity conflict)");
    }
}
