using System.CommandLine;
using DicomTestKit.Net;
using static DicomTestKit.Cli.CliCommon;

namespace DicomTestKit.Cli;

internal static class BasicCommands
{
    public static Command Targets()
    {
        var cmd = new Command("targets", "List named DICOM targets (built-in Aspire defaults plus dicomtestkit.json)");
        var echo = new Option<bool>("--echo") { Description = "C-ECHO each target and show reachability" };
        cmd.Options.Add(echo);
        cmd.SetAction(async (pr, ct) =>
        {
            var cfg = LoadConfig(pr);
            Line(cfg.LoadedFrom is null ? "Config: built-in defaults (no dicomtestkit.json found)" : $"Config: {cfg.LoadedFrom}");
            Line($"Calling AE: {CallingAeOf(pr, cfg)}   Local SCP: {cfg.ListenAe}:{cfg.ListenPort}");
            Line("");
            Line($"{"NAME",-14} {"AE TITLE",-16} {"HOST",-22} {"PORT",6}{(pr.GetValue(echo) ? "  ECHO" : "")}");
            foreach (var t in cfg.All())
            {
                var status = "";
                if (pr.GetValue(echo))
                {
                    var (ok, msg, el) = await StoreScu.EchoAsync(t, CallingAeOf(pr, cfg), ct);
                    status = ok ? $"  ok ({el.TotalMilliseconds:0} ms)" : $"  -- {msg}";
                }
                Line($"{t.Name,-14} {t.AeTitle,-16} {t.Host,-22} {t.Port,6}{status}");
            }
            return 0;
        });
        return cmd;
    }

    public static Command Preview()
    {
        var cmd = new Command("preview", "Render a frame of a DICOM file to PNG (quick visual check without a viewer)");
        var file = new Argument<string>("file") { Description = "DICOM file" };
        var frame = new Option<int>("--frame", "-f") { Description = "Frame index (default: middle frame)", DefaultValueFactory = _ => -1 };
        var output = new Option<string?>("--out", "-o") { Description = "PNG path (default: <file>.png)" };
        var size = new Option<int>("--max-size") { Description = "Longest edge in pixels", DefaultValueFactory = _ => 1024 };
        cmd.Arguments.Add(file);
        cmd.Options.Add(frame); cmd.Options.Add(output); cmd.Options.Add(size);
        cmd.SetAction(pr =>
        {
            var path = pr.GetValue(file)!;
            var ds = FellowOakDicom.DicomFile.Open(path).Dataset;
            var png = Imaging.PngPreview.Render(ds, pr.GetValue(frame), pr.GetValue(size));
            var dest = pr.GetValue(output) ?? path + ".png";
            File.WriteAllBytes(dest, png);
            Line($"{dest} (frame {(pr.GetValue(frame) < 0 ? Imaging.PngPreview.FrameCount(ds) / 2 : pr.GetValue(frame))} of {Imaging.PngPreview.FrameCount(ds)})");
            return 0;
        });
        return cmd;
    }

    public static Command Echo()
    {
        var cmd = new Command("echo", "C-ECHO a DICOM target");
        var to = new Argument<string>("target") { Description = "Target name or AE@host:port", DefaultValueFactory = _ => "archive" };
        var count = new Option<int>("--count", "-n") { Description = "Number of echoes", DefaultValueFactory = _ => 1 };
        cmd.Arguments.Add(to);
        cmd.Options.Add(count);
        cmd.SetAction(async (pr, ct) =>
        {
            var cfg = LoadConfig(pr);
            var target = cfg.Resolve(pr.GetValue(to)!);
            int failures = 0;
            for (int i = 0; i < pr.GetValue(count); i++)
            {
                var (ok, msg, el) = await StoreScu.EchoAsync(target, CallingAeOf(pr, cfg), ct);
                Line($"{target}: {msg} ({el.TotalMilliseconds:0} ms)", ok ? ConsoleColor.Green : ConsoleColor.Red);
                if (!ok) failures++;
            }
            return failures == 0 ? 0 : 1;
        });
        return cmd;
    }
}
