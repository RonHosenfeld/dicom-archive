using System.CommandLine;
using System.Globalization;
using DicomTestKit.Net;
using DicomTestKit.Synth;
using DicomTestKit.Scenarios;
using DicomTestKit.Operations;

namespace DicomTestKit.Cli;

internal static class CliCommon
{
    public static readonly Option<string?> Config = new("--config")
    {
        Description = "Path to a dicomtestkit.json target file (default: ./dicomtestkit.json, then ~/.dicomtestkit/config.json)",
        Recursive = true,
    };

    public static Option<string> To(string defaultTarget = "archive") => new("--to", "-t")
    {
        Description = "Target: a name from `dicomtestkit targets` or AE@host:port",
        DefaultValueFactory = _ => defaultTarget,
    };

    public static readonly Option<string?> CallingAe = new("--calling-ae")
    {
        Description = "Calling AE title (default from config, DTK_SCU)",
        Recursive = true,
    };

    public static TargetConfig LoadConfig(ParseResult pr) => TargetConfig.Load(pr.GetValue(Config));

    public static string CallingAeOf(ParseResult pr, TargetConfig cfg) => pr.GetValue(CallingAe) ?? cfg.CallingAe;

    private static readonly Lock ConsoleLock = new();

    public static void Line(string text, ConsoleColor? color = null)
    {
        lock (ConsoleLock)
        {
            if (color is { } c) Console.ForegroundColor = c;
            Console.WriteLine(text);
            if (color is not null) Console.ResetColor();
        }
    }

    public static string FormatBytes(long b) => Ops.FormatBytes(b);

    /// <summary>Console implementation of the operations log.</summary>
    public static readonly IOpLog ConsoleLog = new ConsoleOpLog();

    private sealed class ConsoleOpLog : IOpLog
    {
        public void Line(string text, OpLevel level = OpLevel.Info)
        {
            if (level == OpLevel.Heading) CliCommon.Line("");
            CliCommon.Line(text, level switch
            {
                OpLevel.Detail => ConsoleColor.DarkGray,
                OpLevel.Heading => ConsoleColor.Cyan,
                OpLevel.Success => ConsoleColor.Green,
                OpLevel.Warn => ConsoleColor.Yellow,
                OpLevel.Error => ConsoleColor.Red,
                _ => null,
            });
        }
    }

    public static DateOnly ParseDate(string s, DateOnly? relativeTo = null) => DateExpr.Parse(s, relativeTo);

    public static (int Width, int Height)? ParseSize(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var parts = s.ToLowerInvariant().Split('x');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var w) || !int.TryParse(parts[1], out var h) || w <= 0 || h <= 0)
            throw new FormatException($"Invalid size '{s}' (expected WxH, e.g. 512x512)");
        return (w, h);
    }
}
