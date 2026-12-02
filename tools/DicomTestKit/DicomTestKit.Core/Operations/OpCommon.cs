using DicomTestKit.Net;
using DicomTestKit.Synth;
using FellowOakDicom;
using FellowOakDicom.Imaging.Codec;

namespace DicomTestKit.Operations;

public enum OpLevel { Info, Detail, Heading, Success, Warn, Error }

/// <summary>Where operations report progress: the console for the CLI, a job log for the web UI.</summary>
public interface IOpLog
{
    void Line(string text, OpLevel level = OpLevel.Info);
}

/// <summary>Helpers shared by the CLI and the web UI.</summary>
public static class Ops
{
    public static string FormatBytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{b / 1024.0:0} KB",
        _ => $"{b} B",
    };

    public static IProgress<SendProgress> InstanceProgress(this IOpLog log, bool verbose) => new Reporter<SendProgress>(p =>
    {
        var who = p.Worker.Length > 0 ? $"[{p.Worker}] " : "";
        if (p.Error is null)
        {
            if (verbose) log.Line($"  {who}{p.Label,-42} OK   {FormatBytes(p.Bytes),10}", OpLevel.Detail);
        }
        else log.Line($"  {who}{p.Label,-42} FAIL {p.Error}", OpLevel.Error);
    });

    public static void Summarize(this IOpLog log, SendResult r, string what)
    {
        log.Line($"{what}: {r.Sent} sent, {r.Failed} failed{(r.Warnings > 0 ? $", {r.Warnings} with warnings" : "")} — " +
                 $"{FormatBytes(r.Bytes)} in {r.Elapsed.TotalSeconds:0.0}s ({r.MegabytesPerSecond:0.0} MB/s)",
            r.Failed > 0 ? OpLevel.Warn : OpLevel.Success);
        foreach (var (status, n) in r.StatusCounts.OrderByDescending(kv => kv.Value))
            log.Line($"  {n,6} × {status}", OpLevel.Detail);
    }

    /// <summary>A stable fake patient for a given ID: the same ID always yields the same name and birth date.</summary>
    public static PatientIdentity PatientFor(string? id, string? name, string issuer, char sex, Random rng)
    {
        PatientIdentity p = string.IsNullOrWhiteSpace(id)
            ? FakeIdentities.NewPatient(rng, sex, issuer: issuer)
            : FakeIdentities.NewPatient(new Random(Noise.Seed(id, issuer)), sex, issuer: issuer)
                with { PatientId = id.Trim(), Seed = Noise.Seed(id.Trim(), issuer) };
        if (string.IsNullOrWhiteSpace(name)) return p;
        var parts = name.Split('^', 2);
        return p with { FamilyName = parts[0], GivenName = parts.Length > 1 ? parts[1] : "" };
    }

    /// <summary>Optional lossless compression of an outgoing object (none / rle).</summary>
    public static DicomFile Compress(DicomFile file, string? mode)
    {
        if (string.IsNullOrEmpty(mode) || mode.Equals("none", StringComparison.OrdinalIgnoreCase)) return file;
        var ts = mode.ToLowerInvariant() switch
        {
            "rle" => DicomTransferSyntax.RLELossless,
            _ => throw new ArgumentException($"Unsupported compression '{mode}' (supported: none, rle)"),
        };
        if (!file.Dataset.Contains(DicomTag.PixelData)) return file;
        return new DicomTranscoder(file.Dataset.InternalTransferSyntax, ts).Transcode(file);
    }

    /// <summary>Writes an object to root/PatientID/Date_Accession/NNN_Series/SOP.dcm.</summary>
    public static string SaveUnder(DicomFile file, string root)
    {
        var ds = file.Dataset;
        static string Clean(string v) => string.Concat(v.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch == ' ' ? '_' : ch));
        var dir = Path.Combine(root,
            Clean(ds.GetSingleValueOrDefault(DicomTag.PatientID, "NOID")),
            Clean($"{ds.GetSingleValueOrDefault(DicomTag.StudyDate, "")}_{ds.GetSingleValueOrDefault(DicomTag.AccessionNumber, "")}"),
            Clean($"{ds.GetSingleValueOrDefault(DicomTag.SeriesNumber, 0):000}_{ds.GetSingleValueOrDefault(DicomTag.SeriesDescription, "")}"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Clean(ds.GetSingleValueOrDefault(DicomTag.SOPInstanceUID, Guid.NewGuid().ToString())) + ".dcm");
        file.Save(path);
        return path;
    }

    public static (int Files, long Bytes) WriteAll(IEnumerable<IReadOnlyList<SendItem>> groups, string outRoot, IOpLog log, bool verbose)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int n = 0; long bytes = 0;
        foreach (var item in groups.SelectMany(g => g))
        {
            var path = SaveUnder(item.Open(), outRoot);
            var len = new FileInfo(path).Length;
            bytes += len; n++;
            if (verbose) log.Line($"  {item.Label,-42} {FormatBytes(len),10}  {Path.GetRelativePath(outRoot, path)}", OpLevel.Detail);
        }
        log.Line($"Wrote {n} file(s), {FormatBytes(bytes)} in {sw.Elapsed.TotalSeconds:0.0}s to {Path.GetFullPath(outRoot)}", OpLevel.Success);
        return (n, bytes);
    }
}

/// <summary>IProgress that runs the handler synchronously (Progress&lt;T&gt; posts to the thread pool and reorders lines).</summary>
public sealed class Reporter<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
