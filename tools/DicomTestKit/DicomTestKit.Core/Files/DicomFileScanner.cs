using System.Collections.Concurrent;
using System.IO.Compression;
using FellowOakDicom;

namespace DicomTestKit.Files;

public sealed record ScannedFile(
    string Path, long Size, string SopClassUid, string SopInstanceUid, string TransferSyntaxUid,
    string StudyUid, string SeriesUid, string PatientId, string PatientName, string Modality,
    string StudyDate, string StudyDescription, string Accession, int? SeriesNumber, int? InstanceNumber);

public sealed class ScanResult : IDisposable
{
    public List<ScannedFile> Files { get; } = [];
    public List<(string Path, string Reason)> Skipped { get; } = [];
    public List<string> TempDirectories { get; } = [];

    public IEnumerable<IGrouping<string, ScannedFile>> ByStudy() =>
        Files.GroupBy(f => f.StudyUid).OrderBy(g => g.First().PatientId).ThenBy(g => g.First().StudyDate);

    public void Dispose()
    {
        foreach (var d in TempDirectories)
            try { Directory.Delete(d, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>
/// Finds DICOM files under files, folders (recursive), .zip archives and DICOMDIR media, reading headers
/// only. Non-DICOM files are skipped with a reason. Zip archives are extracted to a fresh temp folder
/// (removed when the ScanResult is disposed).
/// </summary>
public static class DicomFileScanner
{
    private const string MediaStorageDirectory = "1.2.840.10008.1.3.10";

    public static ScanResult Scan(IEnumerable<string> inputs, int maxDegree = 8)
    {
        var result = new ScanResult();
        var candidates = new List<string>();
        foreach (var input in inputs) Expand(input, candidates, result);

        var found = new ConcurrentBag<ScannedFile>();
        var skipped = new ConcurrentBag<(string, string)>();
        Parallel.ForEach(candidates, new ParallelOptions { MaxDegreeOfParallelism = maxDegree }, path =>
        {
            var (file, reason) = TryRead(path);
            if (file is not null) found.Add(file);
            else skipped.Add((path, reason!));
        });
        result.Files.AddRange(found.OrderBy(f => f.StudyUid).ThenBy(f => f.SeriesNumber ?? 0)
            .ThenBy(f => f.SeriesUid).ThenBy(f => f.InstanceNumber ?? 0).ThenBy(f => f.Path));
        result.Skipped.AddRange(skipped.OrderBy(s => s.Item1));
        return result;
    }

    private static void Expand(string input, List<string> into, ScanResult result)
    {
        var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(
            input.StartsWith("~/") ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), input[2..]) : input));
        if (Directory.Exists(path))
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", new EnumerationOptions
                     { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }))
            {
                if (f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ExtractZip(f, into, result);
                else into.Add(f);
            }
        }
        else if (File.Exists(path))
        {
            if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ExtractZip(path, into, result);
            else if (Path.GetFileName(path).Equals("DICOMDIR", StringComparison.OrdinalIgnoreCase))
                Expand(Path.GetDirectoryName(path)!, into, result);   // referenced files live under the same root
            else into.Add(path);
        }
        else result.Skipped.Add((input, "not found"));
    }

    private static void ExtractZip(string zip, List<string> into, ScanResult result)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dicomtestkit-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        result.TempDirectories.Add(dir);
        try
        {
            ZipFile.ExtractToDirectory(zip, dir);   // rejects entries that escape the target directory
            Expand(dir, into, result);
        }
        catch (Exception ex)
        {
            result.Skipped.Add((zip, $"zip extraction failed: {ex.Message}"));
        }
    }

    public static (ScannedFile? File, string? Reason) TryRead(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length < 132) return (null, "too small");
            var df = DicomFile.Open(path, FileReadOption.SkipLargeTags);
            var ds = df.Dataset;
            var sop = df.FileMetaInfo.MediaStorageSOPClassUID?.UID
                      ?? ds.GetSingleValueOrDefault<DicomUID?>(DicomTag.SOPClassUID, null)?.UID ?? "";
            if (sop == MediaStorageDirectory) return (null, "DICOMDIR (index only)");
            var iuid = ds.GetSingleValueOrDefault(DicomTag.SOPInstanceUID, "");
            var study = ds.GetSingleValueOrDefault(DicomTag.StudyInstanceUID, "");
            if (string.IsNullOrEmpty(iuid) || string.IsNullOrEmpty(study)) return (null, "missing SOP Instance / Study UID");
            return (new ScannedFile(
                path, info.Length, sop, iuid, ds.InternalTransferSyntax.UID.UID,
                study, ds.GetSingleValueOrDefault(DicomTag.SeriesInstanceUID, ""),
                ds.GetSingleValueOrDefault(DicomTag.PatientID, ""),
                ds.GetSingleValueOrDefault(DicomTag.PatientName, ""),
                ds.GetSingleValueOrDefault(DicomTag.Modality, ""),
                ds.GetSingleValueOrDefault(DicomTag.StudyDate, ""),
                ds.GetSingleValueOrDefault(DicomTag.StudyDescription, ""),
                ds.GetSingleValueOrDefault(DicomTag.AccessionNumber, ""),
                ds.TryGetSingleValue(DicomTag.SeriesNumber, out int sn) ? sn : null,
                ds.TryGetSingleValue(DicomTag.InstanceNumber, out int inum) ? inum : null), null);
        }
        catch (Exception ex)
        {
            return (null, ex is DicomFileException or DicomDataException ? "not DICOM" : ex.Message);
        }
    }

    /// <summary>Open a scanned file for sending; pixel data is read lazily from disk.</summary>
    public static DicomFile OpenForSend(string path) => DicomFile.Open(path, FileReadOption.ReadLargeOnDemand);
}
