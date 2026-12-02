using System.CommandLine;
using DicomTestKit.Library;
using static DicomTestKit.Cli.CliCommon;

namespace DicomTestKit.Cli;

internal static class LibraryCommand
{
    public static Command Create()
    {
        var cmd = new Command("library", "Cache real, de-identified public studies (TCIA) to send or use in scenarios");

        var list = new Command("list", "Show the catalog and what is cached");
        list.SetAction(_ =>
        {
            var lib = new PublicLibrary();
            Line($"Cache: {lib.Root}\n");
            foreach (var c in PublicLibrary.Catalog)
            {
                var meta = lib.Load(c.Id);
                var cached = meta is null ? "not fetched"
                    : $"{meta.Studies.Count} study(ies), {FormatBytes(meta.Studies.Sum(s => s.Bytes))}";
                Line($"{c.Id,-10} {c.Title}", ConsoleColor.Cyan);
                Line($"{"",-10} {c.Notes}");
                Line($"{"",-10} TCIA collection {c.Collection}{(c.NonCommercial ? " — NON-COMMERCIAL license" : "")}; cached: {cached}");
                if (meta?.License is { } license) Line($"{"",-10} License: {license} ({meta.LicenseUri}); cite {meta.CollectionUri}", ConsoleColor.DarkGray);
            }
            Line("\nFetch:  dicomtestkit library fetch cmmd --studies 4");
            Line("Send:   dicomtestkit send ~/.dicomtestkit/library/cmmd --anonymize --to archive");
            Line("Priors: dicomtestkit scenario mammo-history --library-priors cmmd");
            return 0;
        });

        var fetch = new Command("fetch", "Download studies from a catalog entry into the cache");
        var id = new Argument<string>("id") { Description = string.Join(", ", PublicLibrary.Catalog.Select(c => c.Id)) };
        var studies = new Option<int?>("--studies", "-n") { Description = "Total studies to have cached for this entry" };
        var maxMb = new Option<int?>("--max-study-mb") { Description = "Skip studies larger than this" };
        var seed = new Option<int>("--seed") { Description = "Which studies get picked", DefaultValueFactory = _ => 1 };
        var accept = new Option<bool>("--accept-license") { Description = "Required for non-commercial collections: confirms your use is permitted" };
        fetch.Arguments.Add(id);
        foreach (var o in new Option[] { studies, maxMb, seed, accept }) fetch.Options.Add(o);
        fetch.SetAction(async (pr, ct) =>
        {
            var entry = PublicLibrary.Find(pr.GetValue(id)!);
            if (entry.NonCommercial && !pr.GetValue(accept))
            {
                Line($"{entry.Collection} is licensed CC BY-NC 4.0 (non-commercial use only). " +
                     "Re-run with --accept-license if your use is permitted.", ConsoleColor.Yellow);
                return 1;
            }
            var lib = new PublicLibrary();
            var meta = await lib.FetchAsync(entry, pr.GetValue(studies) ?? entry.DefaultStudies,
                pr.GetValue(maxMb) ?? entry.DefaultMaxStudyMb, pr.GetValue(seed), m => Line(m), ct);
            Line($"\n{entry.Id}: {meta.Studies.Count} study(ies) cached under {lib.EntryDir(entry.Id)}", ConsoleColor.Green);
            Line($"License: {meta.License} ({meta.LicenseUri}). Cite: {meta.CollectionUri}");
            return 0;
        });

        var path = new Command("path", "Print the cache folder of an entry (for `send`)");
        var pid = new Argument<string>("id");
        path.Arguments.Add(pid);
        path.SetAction(pr => { Console.WriteLine(new PublicLibrary().EntryDir(PublicLibrary.Find(pr.GetValue(pid)!).Id)); return 0; });

        cmd.Subcommands.Add(list);
        cmd.Subcommands.Add(fetch);
        cmd.Subcommands.Add(path);
        return cmd;
    }
}
