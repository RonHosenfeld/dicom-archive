using DicomTestKit.Net;
using FellowOakDicom;
using FellowOakDicom.Network;
using FellowOakDicom.Network.Client.Advanced.Association;
using FellowOakDicom.Network.Client.Advanced.Connection;

namespace DicomTestKit.QueryRetrieve;

public sealed record RetrieveProgress(int Completed, int Failed, int Warnings, int? Remaining);

public sealed class RetrieveResult
{
    public int Completed, Failed, Warnings;
    public string FinalStatus = "";
    public bool Ok;
    public List<string> Files { get; } = [];
    public TimeSpan Elapsed;
    /// <summary>C-STORE sub-operations that arrived after the final C-GET response (peer ordering problem).</summary>
    public int StoresAfterFinal;
}

/// <summary>C-FIND / C-MOVE / C-GET SCU (Study Root by default, Patient Root optional).</summary>
public static class QrScu
{
    private static readonly DicomTransferSyntax[] Uncompressed =
        [DicomTransferSyntax.ExplicitVRLittleEndian, DicomTransferSyntax.ImplicitVRLittleEndian];

    public static DicomDataset DefaultKeys(QrLevel level)
    {
        var ds = new DicomDataset { { DicomTag.QueryRetrieveLevel, QueryMatcher.LevelString(level) } };
        void Empty(params DicomTag[] tags) { foreach (var t in tags) ds.AddOrUpdate(t, Array.Empty<string>()); }
        switch (level)
        {
            case QrLevel.Patient:
                Empty(DicomTag.PatientName, DicomTag.PatientID, DicomTag.IssuerOfPatientID, DicomTag.PatientBirthDate,
                    DicomTag.PatientSex, DicomTag.NumberOfPatientRelatedStudies);
                break;
            case QrLevel.Study:
                Empty(DicomTag.PatientName, DicomTag.PatientID, DicomTag.IssuerOfPatientID, DicomTag.PatientBirthDate,
                    DicomTag.StudyInstanceUID, DicomTag.StudyDate, DicomTag.StudyTime, DicomTag.AccessionNumber,
                    DicomTag.StudyDescription, DicomTag.ModalitiesInStudy, DicomTag.ReferringPhysicianName,
                    DicomTag.NumberOfStudyRelatedSeries, DicomTag.NumberOfStudyRelatedInstances);
                break;
            case QrLevel.Series:
                Empty(DicomTag.PatientID, DicomTag.StudyInstanceUID, DicomTag.SeriesInstanceUID, DicomTag.Modality,
                    DicomTag.SeriesNumber, DicomTag.SeriesDescription, DicomTag.BodyPartExamined, DicomTag.Laterality,
                    DicomTag.NumberOfSeriesRelatedInstances);
                break;
            default:
                Empty(DicomTag.PatientID, DicomTag.StudyInstanceUID, DicomTag.SeriesInstanceUID, DicomTag.SOPInstanceUID,
                    DicomTag.SOPClassUID, DicomTag.InstanceNumber, DicomTag.NumberOfFrames);
                break;
        }
        return ds;
    }

    private static DicomUID FindModel(bool patientRoot) => patientRoot
        ? DicomUID.PatientRootQueryRetrieveInformationModelFind : DicomUID.StudyRootQueryRetrieveInformationModelFind;
    private static DicomUID MoveModel(bool patientRoot) => patientRoot
        ? DicomUID.PatientRootQueryRetrieveInformationModelMove : DicomUID.StudyRootQueryRetrieveInformationModelMove;
    private static DicomUID GetModel(bool patientRoot) => patientRoot
        ? DicomUID.PatientRootQueryRetrieveInformationModelGet : DicomUID.StudyRootQueryRetrieveInformationModelGet;

    public static async Task<List<DicomDataset>> FindAsync(DicomTarget target, string callingAe, DicomDataset query,
        bool patientRoot = false, CancellationToken ct = default)
    {
        using var connection = await StoreScu.OpenConnectionAsync(target, TimeSpan.FromSeconds(10), ct);
        var req = new AdvancedDicomClientAssociationRequest { CallingAE = callingAe, CalledAE = target.AeTitle };
        req.PresentationContexts.Add(FindModel(patientRoot), Uncompressed);
        using var assoc = await connection.OpenAssociationAsync(req, ct);
        var find = new DicomCFindRequest(FindModel(patientRoot), DicomPriority.Medium) { Dataset = query };
        var results = new List<DicomDataset>();
        await foreach (var resp in assoc.SendCFindRequestAsync(find, ct))
        {
            if (resp.Status.State == DicomState.Pending && resp.HasDataset) results.Add(resp.Dataset);
            else if (resp.Status.State is DicomState.Failure or DicomState.Cancel)
                throw new InvalidOperationException($"C-FIND failed: {resp.Status}");
        }
        await assoc.ReleaseAsync(ct);
        return results;
    }

    public static DicomDataset Identifier(QrLevel level, string? patientId = null, string? studyUid = null,
        string? seriesUid = null, string? sopUid = null)
    {
        var ds = new DicomDataset { { DicomTag.QueryRetrieveLevel, QueryMatcher.LevelString(level) } };
        if (patientId is not null) ds.Add(DicomTag.PatientID, patientId);
        if (studyUid is not null) ds.Add(DicomTag.StudyInstanceUID, studyUid);
        if (seriesUid is not null) ds.Add(DicomTag.SeriesInstanceUID, seriesUid);
        if (sopUid is not null) ds.Add(DicomTag.SOPInstanceUID, sopUid);
        return ds;
    }

    public static async Task<RetrieveResult> MoveAsync(DicomTarget target, string callingAe, string destinationAe,
        DicomDataset identifier, bool patientRoot = false, IProgress<RetrieveProgress>? progress = null, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var connection = await StoreScu.OpenConnectionAsync(target, TimeSpan.FromSeconds(10), ct);
        var req = new AdvancedDicomClientAssociationRequest { CallingAE = callingAe, CalledAE = target.AeTitle };
        req.PresentationContexts.Add(MoveModel(patientRoot), Uncompressed);
        using var assoc = await connection.OpenAssociationAsync(req, ct);
        var move = new DicomCMoveRequest(destinationAe, "") { Dataset = identifier };
        move.Command.AddOrUpdate(DicomTag.AffectedSOPClassUID, MoveModel(patientRoot));
        var result = new RetrieveResult();
        await foreach (var resp in assoc.SendCMoveRequestAsync(move, ct))
        {
            result.Completed = resp.Completed; result.Failed = resp.Failures; result.Warnings = resp.Warnings;
            if (resp.Status.State == DicomState.Pending)
                progress?.Report(new RetrieveProgress(resp.Completed, resp.Failures, resp.Warnings, resp.Remaining));
            else
            {
                result.FinalStatus = resp.Status.ToString();
                result.Ok = resp.Status.State is DicomState.Success or DicomState.Warning;
            }
        }
        await assoc.ReleaseAsync(ct);
        result.Elapsed = sw.Elapsed;
        return result;
    }

    /// <summary>
    /// C-GET into <paramref name="outDir"/>. SOP classes for the SCP-role contexts are discovered with an
    /// IMAGE-level C-FIND first (falls back to common image classes if the peer does not answer).
    /// </summary>
    public static async Task<RetrieveResult> GetAsync(DicomTarget target, string callingAe, DicomDataset identifier,
        string outDir, bool patientRoot = false, IProgress<RetrieveProgress>? progress = null, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Directory.CreateDirectory(outDir);
        var sopClasses = await DiscoverSopClassesAsync(target, callingAe, identifier, patientRoot, ct);
        var result = new RetrieveResult();
        bool finalSeen = false;
        var handlers = new AdvancedDicomClientConnectionRequestHandlers
        {
            OnCStoreRequest = async request =>
            {
                try
                {
                    if (finalSeen) Interlocked.Increment(ref result.StoresAfterFinal);
                    var ds = request.Dataset;
                    var path = Path.Combine(outDir,
                        ds.GetSingleValueOrDefault(DicomTag.StudyInstanceUID, "study"),
                        ds.GetSingleValueOrDefault(DicomTag.SeriesInstanceUID, "series"),
                        ds.GetSingleValueOrDefault(DicomTag.SOPInstanceUID, Guid.NewGuid().ToString()) + ".dcm");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await request.File.SaveAsync(path);
                    lock (result.Files) result.Files.Add(path);
                    return new DicomCStoreResponse(request, DicomStatus.Success);
                }
                catch
                {
                    return new DicomCStoreResponse(request, DicomStatus.ProcessingFailure);
                }
            },
        };
        using var connection = await StoreScu.OpenConnectionAsync(target, TimeSpan.FromSeconds(10), ct, handlers);
        var req = new AdvancedDicomClientAssociationRequest { CallingAE = callingAe, CalledAE = target.AeTitle };
        req.PresentationContexts.Add(GetModel(patientRoot), Uncompressed);
        foreach (var sop in sopClasses.Take(100))
            req.PresentationContexts.Add(sop, false, true, Uncompressed);
        using var assoc = await connection.OpenAssociationAsync(req, ct);
        var get = new DicomCGetRequest("") { Dataset = identifier };
        get.Command.AddOrUpdate(DicomTag.AffectedSOPClassUID, GetModel(patientRoot));
        await foreach (var r in assoc.SendRequestAsync(get, ct))
        {
            if (r is not DicomCGetResponse resp) continue;
            result.Completed = resp.Completed; result.Failed = resp.Failures; result.Warnings = resp.Warnings;
            if (resp.Status.State == DicomState.Pending)
                progress?.Report(new RetrieveProgress(resp.Completed, resp.Failures, resp.Warnings, resp.Remaining));
            else
            {
                finalSeen = true;
                result.FinalStatus = resp.Status.ToString();
                result.Ok = resp.Status.State is DicomState.Success or DicomState.Warning;
            }
        }
        await assoc.ReleaseAsync(ct);
        result.Elapsed = sw.Elapsed;
        return result;
    }

    private static async Task<List<DicomUID>> DiscoverSopClassesAsync(DicomTarget target, string callingAe,
        DicomDataset identifier, bool patientRoot, CancellationToken ct)
    {
        try
        {
            var q = DefaultKeys(QrLevel.Image);
            foreach (var t in new[] { DicomTag.PatientID, DicomTag.StudyInstanceUID, DicomTag.SeriesInstanceUID, DicomTag.SOPInstanceUID })
                if (identifier.TryGetString(t, out var v) && v.Length > 0) q.AddOrUpdate(t, v);
            var found = await FindAsync(target, callingAe, q, patientRoot, ct);
            var uids = found.Select(r => r.GetSingleValueOrDefault(DicomTag.SOPClassUID, ""))
                .Where(u => u.Length > 0).Distinct().Select(DicomUID.Parse).ToList();
            if (uids.Count > 0) return uids;
        }
        catch { /* fall through to defaults */ }
        return
        [
            DicomUID.DigitalMammographyXRayImageStorageForPresentation, DicomUID.DigitalMammographyXRayImageStorageForProcessing,
            DicomUID.Parse("1.2.840.10008.5.1.4.1.1.13.1.3"), DicomUID.Parse("1.2.840.10008.5.1.4.1.1.13.1.4"),
            DicomUID.Parse("1.2.840.10008.5.1.4.1.1.13.1.5"), DicomUID.SecondaryCaptureImageStorage,
            DicomUID.CTImageStorage, DicomUID.MRImageStorage, DicomUID.ComputedRadiographyImageStorage,
            DicomUID.DigitalXRayImageStorageForPresentation, DicomUID.UltrasoundImageStorage,
            DicomUID.UltrasoundMultiFrameImageStorage, DicomUID.EnhancedCTImageStorage, DicomUID.EnhancedMRImageStorage,
        ];
    }
}
