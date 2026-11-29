using System.Security.Cryptography;
using DicomArchive.Server.Endpoints;
using FellowOakDicom;

namespace DicomArchive.Server.Services.Import;

/// <summary>A file discovered by the directory walker.</summary>
public sealed record FileWork(string FullPath, string RelPath, string DirPath, long Size, DateTime MtimeUtc);

/// <summary>Outcome of examining one file: index metadata, or why it was not indexed.</summary>
public sealed class ImportRecord(FileWork file)
{
    public FileWork File { get; } = file;

    /// <summary>parsed (→ indexed | duplicate after the write) | not_dicom | failed</summary>
    public string Status { get; set; } = "parsed";
    public string? Error { get; set; }
    public string? Sha256 { get; set; }

    public string PatientId { get; set; } = "";
    public string Issuer { get; set; } = "";
    public bool IdMissing { get; set; }
    public string? PatientName { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? Sex { get; set; }

    public string? StudyUid { get; set; }
    public DateOnly? StudyDate { get; set; }
    public string? Accession { get; set; }
    public string? StudyDescription { get; set; }
    public string? ReferringPhysician { get; set; }

    public string? SeriesUid { get; set; }
    public int? SeriesNumber { get; set; }
    public string? SeriesDescription { get; set; }
    public string? Modality { get; set; }
    public string? BodyPart { get; set; }
    public string? Laterality { get; set; }
    public string? ViewPosition { get; set; }

    public string? InstanceUid { get; set; }
    public int? InstanceNumber { get; set; }
    public string? TransferSyntax { get; set; }
    public int? Rows { get; set; }
    public int? Columns { get; set; }

    public ImportRecord Reject(string status, string error)
    {
        Status = status;
        Error = error;
        return this;
    }
}

/// <summary>
/// Reads only the DICOM header of a file (pixel data is skipped, not read), so cataloging
/// cost is dominated by file-open latency on the NAS rather than by file size.
/// </summary>
public static class DicomHeaderParser
{
    public static async Task<ImportRecord> ParseAsync(
        FileWork work, string defaultIssuer, bool computeSha256, CancellationToken ct)
    {
        var rec = new ImportRecord(work);

        if (Path.GetFileName(work.FullPath).Equals("DICOMDIR", StringComparison.OrdinalIgnoreCase))
            return rec.Reject("not_dicom", "DICOMDIR media directory");

        // Cheap signature sniff before invoking the parser: skips JPEGs, reports, etc.
        var head = new byte[DicomPart10.PrefixLength];
        int n;
        try
        {
            await using var fs = new FileStream(work.FullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            n = await fs.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return rec.Reject("failed", $"cannot read file: {ex.Message}");
        }
        var looksDicom = DicomPart10.HasPrefix(head.AsSpan(0, n)) ||
                         (n >= 4 && head[1] == 0x00 && (head[0] == 0x02 || head[0] == 0x08)); // group 0002 / 0008, no preamble
        if (!looksDicom)
            return rec.Reject("not_dicom", "no DICOM signature");

        DicomFile file;
        try
        {
            file = await DicomFile.OpenAsync(work.FullPath, FileReadOption.SkipLargeTags);
        }
        catch (Exception ex)
        {
            return rec.Reject("failed", $"unreadable DICOM: {ex.Message}");
        }

        var ds = file.Dataset;
        string? metaSopClass = null;
        try { metaSopClass = file.FileMetaInfo?.MediaStorageSOPClassUID?.UID; } catch { /* no meta */ }
        if (metaSopClass == DicomUID.MediaStorageDirectoryStorage.UID)
            return rec.Reject("not_dicom", "DICOMDIR media directory");

        rec.InstanceUid = S(ds, DicomTag.SOPInstanceUID);
        rec.StudyUid    = S(ds, DicomTag.StudyInstanceUID);
        rec.SeriesUid   = S(ds, DicomTag.SeriesInstanceUID);
        if (rec.InstanceUid is null || rec.StudyUid is null || rec.SeriesUid is null)
            return rec.Reject("failed", "missing SOP Instance / Study / Series Instance UID");

        // Same identity rules as live ingest: PatientID + issuer, per-study placeholder if absent.
        var identity = PatientIdentity.Resolve(
            S(ds, DicomTag.PatientID),
            S(ds, DicomTag.IssuerOfPatientID) ?? (string.IsNullOrWhiteSpace(defaultIssuer) ? null : defaultIssuer),
            rec.StudyUid);
        rec.PatientId   = identity.PatientId;
        rec.Issuer      = identity.Issuer;
        rec.IdMissing   = identity.Missing;
        rec.PatientName = S(ds, DicomTag.PatientName);
        rec.BirthDate   = IngestEndpoints.ParseDate(S(ds, DicomTag.PatientBirthDate));
        rec.Sex         = IngestEndpoints.NormaliseSex(S(ds, DicomTag.PatientSex));

        rec.StudyDate          = IngestEndpoints.ParseDate(S(ds, DicomTag.StudyDate));
        rec.Accession          = S(ds, DicomTag.AccessionNumber);
        rec.StudyDescription   = S(ds, DicomTag.StudyDescription);
        rec.ReferringPhysician = S(ds, DicomTag.ReferringPhysicianName);

        rec.SeriesNumber      = I(ds, DicomTag.SeriesNumber);
        rec.SeriesDescription = S(ds, DicomTag.SeriesDescription);
        rec.Modality          = S(ds, DicomTag.Modality)?.ToUpperInvariant();
        rec.BodyPart          = S(ds, DicomTag.BodyPartExamined);
        rec.Laterality        = S(ds, DicomTag.Laterality) ?? S(ds, DicomTag.ImageLaterality);
        rec.ViewPosition      = S(ds, DicomTag.ViewPosition);

        rec.InstanceNumber = I(ds, DicomTag.InstanceNumber);
        rec.Rows           = I(ds, DicomTag.Rows);
        rec.Columns        = I(ds, DicomTag.Columns);
        try { rec.TransferSyntax = file.FileMetaInfo?.TransferSyntax?.UID?.UID; } catch { /* no meta */ }

        if (computeSha256)
        {
            await using var fs = new FileStream(work.FullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            rec.Sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
        }

        return rec;
    }

    private static string? S(DicomDataset ds, DicomTag tag)
    {
        try
        {
            return ds.TryGetString(tag, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        }
        catch { return null; }
    }

    private static int? I(DicomDataset ds, DicomTag tag)
    {
        try
        {
            return ds.TryGetSingleValue<int>(tag, out var v) ? v : null;
        }
        catch { return null; }
    }
}
