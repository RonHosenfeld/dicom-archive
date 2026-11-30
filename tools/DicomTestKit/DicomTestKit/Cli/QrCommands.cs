using System.CommandLine;
using System.Text.Json;
using DicomTestKit.Net;
using DicomTestKit.QueryRetrieve;
using FellowOakDicom;
using static DicomTestKit.Cli.CliCommon;

namespace DicomTestKit.Cli;

internal static class QrCommands
{
    // Shared query filters
    private sealed class Filters
    {
        public readonly Option<string> Level = new("--level", "-l") { Description = "patient, study, series or image", DefaultValueFactory = _ => "study" };
        public readonly Option<string?> PatientId = new("--patient-id") { Description = "Patient ID (wildcards * ? allowed)" };
        public readonly Option<string?> Name = new("--name") { Description = "Patient name, e.g. 'Smith*'" };
        public readonly Option<string?> Accession = new("--accession") { Description = "Accession number" };
        public readonly Option<string?> Study = new("--study") { Description = "Study Instance UID(s), backslash separated" };
        public readonly Option<string?> Series = new("--series") { Description = "Series Instance UID" };
        public readonly Option<string?> Modality = new("--modality", "-m") { Description = "Modality (ModalitiesInStudy at study level)" };
        public readonly Option<string?> Date = new("--date") { Description = "Study date or range: 20240101-20241231, -1y- (since a year ago), 2024-05-01" };
        public readonly Option<string?> Description = new("--description") { Description = "Study description, e.g. '*TOMO*'" };
        public readonly Option<string[]> Keys = new("--key", "-k") { Description = "Extra key KEYWORD=value or (gggg,eeee)=value; KEYWORD alone adds a return key", AllowMultipleArgumentsPerToken = true };
        public readonly Option<bool> PatientRoot = new("--patient-root") { Description = "Use the Patient Root information model (default: Study Root)" };

        public void AddTo(Command c)
        {
            foreach (var o in new Option[] { Level, PatientId, Name, Accession, Study, Series, Modality, Date, Description, Keys, PatientRoot })
                c.Options.Add(o);
        }

        public (QrLevel Level, DicomDataset Query) Build(ParseResult pr) => new FindFilters
        {
            Level = pr.GetValue(Level)!, PatientId = pr.GetValue(PatientId), Name = pr.GetValue(Name),
            Accession = pr.GetValue(Accession), Study = pr.GetValue(Study), Series = pr.GetValue(Series),
            Modality = pr.GetValue(Modality), Date = pr.GetValue(Date), Description = pr.GetValue(Description),
            Keys = pr.GetValue(Keys) ?? [],
        }.Build();
    }

    public static Command Find()
    {
        var cmd = new Command("find", "C-FIND: query a PACS or the archive's Q/R service");
        var f = new Filters(); f.AddTo(cmd);
        var to = To("archive-qr"); cmd.Options.Add(to);
        var json = new Option<bool>("--json") { Description = "Print results as JSON" }; cmd.Options.Add(json);
        cmd.SetAction(async (pr, ct) =>
        {
            var cfg = LoadConfig(pr);
            var target = cfg.Resolve(pr.GetValue(to)!);
            var (level, q) = f.Build(pr);
            var results = await QrScu.FindAsync(target, CallingAeOf(pr, cfg), q, pr.GetValue(f.PatientRoot), ct);
            if (pr.GetValue(json))
            {
                var rows = results.Select(r => r.ToKeywordMap());
                Console.WriteLine(JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            PrintTable(level, results);
            Line($"\n{results.Count} {QueryMatcher.LevelString(level).ToLower()}(s) from {target}");
            return 0;
        });
        return cmd;
    }

    private static void PrintTable(QrLevel level, List<DicomDataset> rows)
    {
        string G(DicomDataset d, DicomTag t) => d.Str(t);
        switch (level)
        {
            case QrLevel.Patient:
                Line($"{"PATIENT ID",-16} {"ISSUER",-8} {"NAME",-28} {"BIRTH",-9} {"SEX",-3} {"STUDIES",7}");
                foreach (var r in rows)
                    Line($"{G(r, DicomTag.PatientID),-16} {G(r, DicomTag.IssuerOfPatientID),-8} {G(r, DicomTag.PatientName),-28} {G(r, DicomTag.PatientBirthDate),-9} {G(r, DicomTag.PatientSex),-3} {G(r, DicomTag.NumberOfPatientRelatedStudies),7}");
                break;
            case QrLevel.Study:
                Line($"{"PATIENT ID",-14} {"NAME",-22} {"DATE",-8} {"ACCESSION",-15} {"MODS",-7} {"SER",4} {"IMG",5}  {"DESCRIPTION",-32} STUDY UID");
                foreach (var r in rows.OrderBy(r => G(r, DicomTag.PatientID)).ThenByDescending(r => G(r, DicomTag.StudyDate)))
                    Line($"{G(r, DicomTag.PatientID),-14} {Cut(G(r, DicomTag.PatientName), 22),-22} {G(r, DicomTag.StudyDate),-8} {G(r, DicomTag.AccessionNumber),-15} " +
                         $"{Cut(G(r, DicomTag.ModalitiesInStudy), 7),-7} {G(r, DicomTag.NumberOfStudyRelatedSeries),4} {G(r, DicomTag.NumberOfStudyRelatedInstances),5}  " +
                         $"{Cut(G(r, DicomTag.StudyDescription), 32),-32} {G(r, DicomTag.StudyInstanceUID)}");
                break;
            case QrLevel.Series:
                Line($"{"NO",4} {"MOD",-4} {"LAT",-3} {"IMG",5}  {"DESCRIPTION",-40} SERIES UID");
                foreach (var r in rows.OrderBy(r => int.TryParse(G(r, DicomTag.SeriesNumber), out var n) ? n : 0))
                    Line($"{G(r, DicomTag.SeriesNumber),4} {G(r, DicomTag.Modality),-4} {G(r, DicomTag.Laterality),-3} {G(r, DicomTag.NumberOfSeriesRelatedInstances),5}  " +
                         $"{Cut(G(r, DicomTag.SeriesDescription), 40),-40} {G(r, DicomTag.SeriesInstanceUID)}");
                break;
            default:
                Line($"{"NO",5} {"FRAMES",6}  {"SOP CLASS",-48} SOP INSTANCE UID");
                foreach (var r in rows.OrderBy(r => int.TryParse(G(r, DicomTag.InstanceNumber), out var n) ? n : 0))
                {
                    var cls = G(r, DicomTag.SOPClassUID);
                    var name = cls.Length > 0 ? DicomUID.Parse(cls).Name : "";
                    Line($"{G(r, DicomTag.InstanceNumber),5} {G(r, DicomTag.NumberOfFrames),6}  {Cut(name == "Unknown" ? cls : name, 48),-48} {G(r, DicomTag.SOPInstanceUID)}");
                }
                break;
        }
    }

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    private static IProgress<RetrieveProgress> RetrieveConsole() => new DicomTestKit.Operations.Reporter<RetrieveProgress>(p =>
    {
        if (Console.IsOutputRedirected) return;   // only the final line when piped/logged
        lock (Console.Out)
            Console.Write($"\r  completed {p.Completed}, failed {p.Failed}, remaining {p.Remaining?.ToString() ?? "?"}      ");
    });

    /// <summary>Retrieve identifiers: explicit --study/--series/--patient-id, or every match of the find filters.</summary>
    private static async Task<List<DicomDataset>> IdentifiersAsync(ParseResult pr, Filters f, DicomTarget target, string callingAe, CancellationToken ct)
    {
        var (level, q) = f.Build(pr);
        // A study UID alone (most common) needs no query.
        if (level == QrLevel.Study && pr.GetValue(f.Study) is { Length: > 0 } uids && pr.GetValue(f.Series) is null)
            return uids.Split('\\', StringSplitOptions.RemoveEmptyEntries)
                .Select(u => QrScu.Identifier(QrLevel.Study, studyUid: u.Trim())).ToList();
        return FindFilters.Identifiers(level, await QrScu.FindAsync(target, callingAe, q, pr.GetValue(f.PatientRoot), ct));
    }

    public static Command Move()
    {
        var cmd = new Command("move", "C-MOVE: ask a PACS to send matching studies/series to a destination AE");
        var f = new Filters(); f.AddTo(cmd);
        var to = To("archive-qr"); cmd.Options.Add(to);
        var dest = new Option<string>("--dest", "-d") { Description = "Destination AE title (must be known to the PACS)", Required = true };
        cmd.Options.Add(dest);
        cmd.SetAction(async (pr, ct) =>
        {
            var cfg = LoadConfig(pr);
            var target = cfg.Resolve(pr.GetValue(to)!);
            var callingAe = CallingAeOf(pr, cfg);
            var ids = await IdentifiersAsync(pr, f, target, callingAe, ct);
            if (ids.Count == 0) { Line("Nothing matched.", ConsoleColor.Yellow); return 1; }
            int rc = 0;
            foreach (var id in ids)
            {
                Line($"C-MOVE {Describe(id)} -> {pr.GetValue(dest)}");
                var r = await QrScu.MoveAsync(target, callingAe, pr.GetValue(dest)!, id, pr.GetValue(f.PatientRoot), RetrieveConsole(), ct);
                Console.WriteLine();
                Line($"  {r.FinalStatus}: {r.Completed} completed, {r.Failed} failed, {r.Warnings} warnings ({r.Elapsed.TotalSeconds:0.0}s)",
                    r.Ok && r.Failed == 0 ? ConsoleColor.Green : ConsoleColor.Red);
                if (!r.Ok || r.Failed > 0) rc = 1;
            }
            return rc;
        });
        return cmd;
    }

    public static Command Get()
    {
        var cmd = new Command("get", "Retrieve matching studies into a local folder (C-GET, or C-MOVE to a temporary local SCP with --via-move)");
        var f = new Filters(); f.AddTo(cmd);
        var to = To("archive-qr"); cmd.Options.Add(to);
        var outDir = new Option<string>("--out", "-o") { Description = "Folder for retrieved files", DefaultValueFactory = _ => "retrieved" };
        var viaMove = new Option<bool>("--via-move") { Description = "Use C-MOVE to a temporary local Store SCP (listenAe/listenPort from config) instead of C-GET" };
        cmd.Options.Add(outDir); cmd.Options.Add(viaMove);
        cmd.SetAction(async (pr, ct) =>
        {
            var cfg = LoadConfig(pr);
            var target = cfg.Resolve(pr.GetValue(to)!);
            var callingAe = CallingAeOf(pr, cfg);
            var ids = await IdentifiersAsync(pr, f, target, callingAe, ct);
            if (ids.Count == 0) { Line("Nothing matched.", ConsoleColor.Yellow); return 1; }
            var root = Path.GetFullPath(pr.GetValue(outDir)!);
            TestPacs? local = null;
            if (pr.GetValue(viaMove))
            {
                local = new TestPacs(new TestPacsOptions { AeTitle = cfg.ListenAe, Port = cfg.ListenPort, StoreDir = root });
                local.Start();
                Line($"Local Store SCP {cfg.ListenAe} on :{cfg.ListenPort} (the PACS must know this AE as a move destination)");
            }
            int rc = 0;
            try
            {
                foreach (var id in ids)
                {
                    Line($"{(local is null ? "C-GET" : "C-MOVE")} {Describe(id)}");
                    var r = local is null
                        ? await QrScu.GetAsync(target, callingAe, id, root, pr.GetValue(f.PatientRoot), RetrieveConsole(), ct)
                        : await QrScu.MoveAsync(target, callingAe, cfg.ListenAe, id, pr.GetValue(f.PatientRoot), RetrieveConsole(), ct);
                    Console.WriteLine();
                    Line($"  {r.FinalStatus}: {r.Completed} completed, {r.Failed} failed ({r.Elapsed.TotalSeconds:0.0}s)",
                        r.Ok && r.Failed == 0 ? ConsoleColor.Green : ConsoleColor.Red);
                    if (r.StoresAfterFinal > 0)
                        Line($"  note: {r.StoresAfterFinal} C-STORE sub-operation(s) arrived after the final C-GET response", ConsoleColor.Yellow);
                    if (!r.Ok || r.Failed > 0) rc = 1;
                }
            }
            finally { local?.Dispose(); }
            Line($"Files under {root}");
            return rc;
        });
        return cmd;
    }

    private static string Describe(DicomDataset id) =>
        string.Join(" ", new[] { DicomTag.QueryRetrieveLevel, DicomTag.PatientID, DicomTag.StudyInstanceUID, DicomTag.SeriesInstanceUID, DicomTag.SOPInstanceUID }
            .Where(id.Contains).Select(t => id.Str(t)));
}
