using System.CommandLine;
using System.Text.Json;
using DicomTestKit.Operations;
using DicomTestKit.Scenarios;
using DicomTestKit.Synth;
using static DicomTestKit.Cli.CliCommon;

namespace DicomTestKit.Cli;

internal static class ScenarioCommand
{
    public static Command Create()
    {
        var cmd = new Command("scenario", "Create patients with exam histories (priors + current) to test routing, prior selection and orders");
        var name = new Argument<string>("scenario") { Description = "Built-in name or a scenario .json file (see --list)", DefaultValueFactory = _ => "mammo-history" };
        var list = new Option<bool>("--list") { Description = "List built-in scenarios and exit" };
        var export = new Option<bool>("--export") { Description = "Print the scenario as JSON (a starting point for your own file) and exit" };
        var patients = new Option<int>("--patients", "-n") { Description = "Number of patients", DefaultValueFactory = _ => 1 };
        var patientId = new Option<string?>("--patient-id") { Description = "Patient ID (single patient). Re-running with the same ID adds to the same history" };
        var issuer = new Option<string>("--issuer") { Description = "Issuer of Patient ID", DefaultValueFactory = _ => "DTK" };
        var send = new Option<string>("--send") { Description = "all, priors, current or none", DefaultValueFactory = _ => "all" };
        send.AcceptOnlyFromAmong("all", "priors", "current", "none");
        var delay = new Option<double>("--delay") { Description = "Seconds to wait between exams (lets routing settle)", DefaultValueFactory = _ => 0 };
        var scale = new Option<Scale>("--scale") { Description = "Full (realistic sizes), Half or Tiny", DefaultValueFactory = _ => Scale.Full };
        var vendor = new Option<Vendor?>("--vendor") { Description = "Override the vendor flavor for every exam" };
        var order = new Option<bool>("--order") { Description = "Send an HL7 ORM^O01 for the current exam (MLLP) before its images" };
        var orderOnly = new Option<bool>("--order-only") { Description = "Send the HL7 order for the current exam but not its images" };
        var hl7 = new Option<string?>("--hl7") { Description = "MLLP host:port (default from config, localhost:2575)" };
        var orderLead = new Option<double>("--order-lead-hours") { Description = "Scheduled time of the ordered exam, hours from now", DefaultValueFactory = _ => 1 };
        var variants = new Option<bool>("--identity-variants") { Description = "Also send identity edge cases: same ID/other issuer, and same ID/issuer with a different name/DOB" };
        var today = new Option<string>("--today") { Description = "Anchor date for relative offsets", DefaultValueFactory = _ => "today" };
        var seed = new Option<int?>("--seed") { Description = "Random seed (reproducible patients, accessions, UIDs)" };
        var manifest = new Option<string?>("--manifest") { Description = "Write a JSON manifest of patients/exams/UIDs here" };
        var outDir = new Option<string?>("--out", "-o") { Description = "Write files under this folder instead of sending" };
        var dryRun = new Option<bool>("--dry-run") { Description = "Show the plan only" };
        var verbose = new Option<bool>("--verbose", "-v") { Description = "Print every instance" };
        var libraryPriors = new Option<string?>("--library-priors") { Description = "Use cached public studies (dicomtestkit library) for priors of the matching modality, e.g. cmmd" };
        var to = To();
        cmd.Arguments.Add(name);
        foreach (var o in new Option[] { list, export, patients, patientId, issuer, send, delay, scale, vendor, order, orderOnly, hl7, orderLead,
                     variants, today, seed, manifest, outDir, dryRun, verbose, libraryPriors, to })
            cmd.Options.Add(o);

        cmd.SetAction(async (pr, ct) =>
        {
            if (pr.GetValue(list))
            {
                foreach (var s in Scenario.BuiltIn.Values)
                {
                    Line($"{s.Name,-16} {s.Description}");
                    Line($"{"",-16} {string.Join("  ", s.Exams.Select(e => $"{e.Offset}:{e.Type}{(e.Current ? "*" : "")}"))}", ConsoleColor.DarkGray);
                }
                Line("\n* = current exam. Use --export to get JSON for a custom scenario file.");
                return 0;
            }
            var scenario = Scenario.Load(pr.GetValue(name)!);
            if (pr.GetValue(export)) { Console.WriteLine(JsonSerializer.Serialize(scenario, Scenario.Json)); return 0; }

            var cfg = LoadConfig(pr);
            var (hl7Host, hl7Port) = ParseHostPort(pr.GetValue(hl7), cfg.Hl7Host, cfg.Hl7Port);
            var result = await ScenarioOperation.RunAsync(new ScenarioRequest
            {
                Scenario = scenario, Patients = pr.GetValue(patients), PatientId = pr.GetValue(patientId), Issuer = pr.GetValue(issuer)!,
                Send = pr.GetValue(send)!, DelaySeconds = pr.GetValue(delay), Scale = pr.GetValue(scale), Vendor = pr.GetValue(vendor),
                Order = pr.GetValue(order), OrderOnly = pr.GetValue(orderOnly), Hl7Host = hl7Host, Hl7Port = hl7Port,
                OrderLeadHours = pr.GetValue(orderLead), IdentityVariants = pr.GetValue(variants), Today = pr.GetValue(today)!,
                Seed = pr.GetValue(seed), ManifestPath = pr.GetValue(manifest), OutDir = pr.GetValue(outDir), DryRun = pr.GetValue(dryRun),
                Verbose = pr.GetValue(verbose), LibraryPriors = pr.GetValue(libraryPriors),
                Target = pr.GetValue(outDir) is null && !pr.GetValue(dryRun) ? cfg.Resolve(pr.GetValue(to)!) : null,
                CallingAe = CallingAeOf(pr, cfg),
            }, ConsoleLog, ct);
            return result.ExitCode;
        });
        return cmd;
    }

    private static (string, int) ParseHostPort(string? spec, string defHost, int defPort)
    {
        if (string.IsNullOrWhiteSpace(spec)) return (defHost, defPort);
        var i = spec.LastIndexOf(':');
        return i > 0 ? (spec[..i], int.Parse(spec[(i + 1)..])) : (spec, defPort);
    }
}
