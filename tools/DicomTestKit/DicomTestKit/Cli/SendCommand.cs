using System.CommandLine;
using DicomTestKit.Operations;
using static DicomTestKit.Cli.CliCommon;

namespace DicomTestKit.Cli;

internal static class SendCommand
{
    public static Command Create()
    {
        var cmd = new Command("send", "Send local DICOM files, folders (recursive), .zip archives or DICOMDIR media");
        var paths = new Argument<string[]>("paths") { Description = "Files, folders, .zip or DICOMDIR", Arity = ArgumentArity.OneOrMore };
        var parallel = new Option<int>("--parallel", "-p") { Description = "Concurrent associations (studies are split across them)", DefaultValueFactory = _ => 4 };
        var dryRun = new Option<bool>("--dry-run") { Description = "Scan and list studies without sending" };
        var anonymize = new Option<bool>("--anonymize", "-a") { Description = "Re-identify: fake patient, new UIDs/accessions, shifted dates, PHI removed" };
        var asId = new Option<string?>("--as-patient-id") { Description = "Re-identify onto this test patient ID (implies --anonymize); same ID => same demographics as `gen --patient-id`" };
        var asName = new Option<string?>("--as-patient-name") { Description = "Name for --as-patient-id, Family^Given" };
        var issuer = new Option<string>("--issuer") { Description = "Issuer of Patient ID for re-identified data", DefaultValueFactory = _ => "DTK" };
        var firstDate = new Option<string?>("--first-date") { Description = "Shift dates so each patient's earliest study falls on this date (e.g. -3y)" };
        var keepPrivate = new Option<bool>("--keep-private") { Description = "Keep private tags when re-identifying (needed for vendor data such as Hologic private tomo)" };
        var seed = new Option<int?>("--seed") { Description = "Seed for re-identification: the same seed and input give the same UIDs and identities" };
        var outDir = new Option<string?>("--out", "-o") { Description = "Write (re-identified) copies under this folder instead of sending" };
        var quiet = new Option<bool>("--quiet", "-q") { Description = "Only print failures and the summary" };
        var to = To();
        cmd.Arguments.Add(paths);
        foreach (var o in new Option[] { parallel, dryRun, anonymize, asId, asName, issuer, firstDate, keepPrivate, seed, outDir, quiet, to })
            cmd.Options.Add(o);

        cmd.SetAction(async (pr, ct) =>
        {
            var cfg = LoadConfig(pr);
            return await SendOperation.RunAsync(new SendRequest
            {
                Paths = [.. pr.GetValue(paths)!], Parallel = pr.GetValue(parallel), DryRun = pr.GetValue(dryRun),
                Anonymize = pr.GetValue(anonymize), AsPatientId = pr.GetValue(asId), AsPatientName = pr.GetValue(asName),
                Issuer = pr.GetValue(issuer)!, FirstDate = pr.GetValue(firstDate), KeepPrivate = pr.GetValue(keepPrivate),
                Seed = pr.GetValue(seed), OutDir = pr.GetValue(outDir),
                Target = pr.GetValue(outDir) is null && !pr.GetValue(dryRun) ? cfg.Resolve(pr.GetValue(to)!) : null,
                CallingAe = CallingAeOf(pr, cfg), Verbose = !pr.GetValue(quiet),
            }, ConsoleLog, ct);
        });
        return cmd;
    }
}
