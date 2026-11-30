using DicomTestKit.Anon;
using DicomTestKit.Files;
using DicomTestKit.Synth;
using FellowOakDicom;

namespace DicomTestKit.Library;

/// <summary>
/// Turns a cached public study into an exam for a test patient: re-identified onto the patient, dated
/// on the planned exam date, and stamped with the planned Study Instance UID, accession and description,
/// so scenario manifests and C-FIND results line up with what was sent.
/// </summary>
public static class LibraryExamSource
{
    public static List<GeneratedInstance> Items(CachedStudy study, PatientIdentity patient, StudyInfo plannedStudy)
    {
        var scan = DicomFileScanner.Scan([study.Path]);
        var reid = new Reidentifier(new ReidentifyOptions
        {
            AsPatient = patient,
            FirstStudyDate = plannedStudy.Date,
            Issuer = patient.Issuer,
            Salt = plannedStudy.StudyUid,   // unique UIDs per use of the same library study
        });
        return scan.Files.Select(f => new GeneratedInstance(Prepare(f.Path, reid, plannedStudy),
            $"{f.Modality} {Path.GetFileNameWithoutExtension(f.Path)[^Math.Min(12, Path.GetFileNameWithoutExtension(f.Path).Length)..]} (library)")).ToList();
    }

    // Headers are read now; pixel data stays on disk until the C-STORE streams it (ReadLargeOnDemand).
    private static DicomFile Prepare(string path, Reidentifier reid, StudyInfo s)
    {
        var file = DicomFileScanner.OpenForSend(path);
        reid.Apply(file);
        var ds = file.Dataset;
        ds.AddOrUpdate(DicomTag.StudyInstanceUID, s.StudyUid);
        ds.AddOrUpdate(DicomTag.AccessionNumber, s.Accession);
        ds.AddOrUpdate(DicomTag.StudyDescription, s.Description);
        ds.AddOrUpdate(DicomTag.StudyDate, s.Date.ToString("yyyyMMdd"));
        ds.AddOrUpdate(DicomTag.ReferringPhysicianName, s.ReferringPhysician);
        return file;
    }
}
