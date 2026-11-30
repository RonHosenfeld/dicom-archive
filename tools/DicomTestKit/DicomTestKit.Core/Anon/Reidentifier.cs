using System.Globalization;
using DicomTestKit.Synth;
using FellowOakDicom;

namespace DicomTestKit.Anon;

public sealed record ReidentifyOptions
{
    /// <summary>Put every study onto this patient (e.g. to create priors for a test patient).</summary>
    public PatientIdentity? AsPatient { get; init; }
    /// <summary>Fixed date shift in days. Null = a random shift per original patient (intervals between
    /// that patient's studies are preserved).</summary>
    public int? DateShiftDays { get; init; }
    /// <summary>Shift dates so each original patient's earliest study lands on this date.</summary>
    public DateOnly? FirstStudyDate { get; init; }
    public bool KeepPrivateTags { get; init; }
    public string IdPrefix { get; init; } = "ANON";
    public string Issuer { get; init; } = "DTK";
    /// <summary>Salt for UID remapping. Same salt + same input = same output UIDs (re-sends are idempotent).</summary>
    public string Salt { get; init; } = Guid.NewGuid().ToString("N");
}

/// <summary>
/// Gives real or test DICOM a new, fake identity: consistent UID remapping across a whole send, a fake
/// patient (or a chosen test patient), new accession numbers, shifted dates, replaced person names and
/// removal of common PHI attributes (a pragmatic subset of the PS3.15 Basic Profile). Burned-in text in
/// pixels cannot be removed; files flagged BurnedInAnnotation=YES are reported.
/// </summary>
public sealed class Reidentifier
{
    private readonly ReidentifyOptions _o;
    private readonly Random _rng;
    private readonly object _gate = new();
    private readonly Dictionary<string, PatientIdentity> _patients = new();
    private readonly Dictionary<string, int> _shifts = new();
    private readonly Dictionary<string, string> _accessions = new();

    public int PrivateElementsRemoved { get; private set; }
    public HashSet<string> BurnedInAnnotationInstances { get; } = [];
    public IReadOnlyDictionary<string, PatientIdentity> Patients => _patients;

    public Reidentifier(ReidentifyOptions options, int? seed = null)
    {
        _o = options;
        _rng = seed is null ? new Random() : new Random(seed.Value);
    }

    // UI attributes that identify *kinds* of things, not instances; never remapped.
    private static readonly HashSet<DicomTag> KeepUidTags =
    [
        DicomTag.SOPClassUID, DicomTag.ReferencedSOPClassUID, DicomTag.MediaStorageSOPClassUID,
        DicomTag.TransferSyntaxUID, DicomTag.ImplementationClassUID, DicomTag.CodingSchemeUID,
        DicomTag.ReferencedSOPClassUIDInFile, DicomTag.ReferencedTransferSyntaxUIDInFile,
        DicomTag.SOPClassesInStudy, DicomTag.AffectedSOPClassUID, DicomTag.RequestedSOPClassUID,
        DicomTag.ContextGroupExtensionCreatorUID, DicomTag.MappingResourceUID, DicomTag.PrivateInformationCreatorUID,
        DicomTag.RelatedGeneralSOPClassUID, DicomTag.OriginalSpecializedSOPClassUID,
    ];

    private static readonly DicomTag[] RemoveTags =
    [
        DicomTag.PatientAddress, DicomTag.PatientTelephoneNumbers, DicomTag.OtherPatientIDsRETIRED,
        DicomTag.OtherPatientNames, DicomTag.OtherPatientIDsSequence, DicomTag.PatientBirthName,
        DicomTag.PatientMotherBirthName, DicomTag.MilitaryRank, DicomTag.BranchOfService, DicomTag.Occupation,
        DicomTag.AdditionalPatientHistory, DicomTag.PatientComments,
        DicomTag.InstitutionAddress, DicomTag.InstitutionalDepartmentName, DicomTag.ReferringPhysicianAddress,
        DicomTag.ReferringPhysicianTelephoneNumbers, DicomTag.PatientBirthTime, DicomTag.CountryOfResidence,
        DicomTag.RegionOfResidence, DicomTag.PatientInsurancePlanCodeSequence, DicomTag.PatientReligiousPreference,
        DicomTag.ResponsiblePerson, DicomTag.ResponsibleOrganization, DicomTag.PerformedProcedureStepID,
        DicomTag.RequestedProcedureID, DicomTag.ScheduledProcedureStepID, DicomTag.AdmissionID,
        DicomTag.IssuerOfAdmissionIDRETIRED, DicomTag.ImageComments, DicomTag.StudyCommentsRETIRED,
        DicomTag.DerivationDescription, DicomTag.RequestingService, DicomTag.CurrentPatientLocation,
    ];

    public void Apply(DicomFile file)
    {
        Apply(file.Dataset);
        file.FileMetaInfo.MediaStorageSOPInstanceUID = file.Dataset.GetSingleValue<DicomUID>(DicomTag.SOPInstanceUID);
    }

    public void Apply(DicomDataset ds)
    {
        var origPatientKey = string.Join("|",
            ds.GetSingleValueOrDefault(DicomTag.PatientID, ""),
            ds.GetSingleValueOrDefault(DicomTag.IssuerOfPatientID, ""),
            ds.GetSingleValueOrDefault(DicomTag.PatientName, ""));
        var studyDate = ParseDate(ds.GetSingleValueOrDefault(DicomTag.StudyDate, ""));
        var origBirth = ParseDate(ds.GetSingleValueOrDefault(DicomTag.PatientBirthDate, ""));

        PatientIdentity patient;
        int shift;
        lock (_gate)
        {
            if (!_shifts.TryGetValue(origPatientKey, out shift))
            {
                shift = _o.DateShiftDays
                        ?? (_o.FirstStudyDate is { } first && studyDate is { } sd
                            ? first.DayNumber - sd.DayNumber
                            : -_rng.Next(30, 730));
                _shifts[origPatientKey] = shift;
            }
            if (!_patients.TryGetValue(origPatientKey, out patient!))
            {
                var sex = ds.GetSingleValueOrDefault(DicomTag.PatientSex, "F") is "M" ? 'M' : 'F';
                patient = _o.AsPatient ?? FakeIdentities.NewPatient(_rng, sex, _o.IdPrefix, _o.Issuer) with
                {
                    BirthDate = origBirth?.AddDays(shift) ?? new DateOnly(1970, 1, 1).AddDays(_rng.Next(0, 9000)),
                };
                _patients[origPatientKey] = patient;
            }
        }

        if (string.Equals(ds.GetSingleValueOrDefault(DicomTag.BurnedInAnnotation, ""), "YES", StringComparison.OrdinalIgnoreCase))
            lock (_gate) BurnedInAnnotationInstances.Add(ds.GetSingleValueOrDefault(DicomTag.SOPInstanceUID, ""));

        Walk(ds, shift, topLevel: true);

        var newStudyDate = studyDate?.AddDays(shift) ?? DateOnly.FromDateTime(DateTime.Today);
        DicomBuild.Patient(ds, patient, newStudyDate);
        if (string.IsNullOrEmpty(patient.Issuer)) ds.Remove(DicomTag.IssuerOfPatientID);

        var acc = ds.GetSingleValueOrDefault(DicomTag.AccessionNumber, "");
        if (acc.Length > 0)
            lock (_gate)
            {
                if (!_accessions.TryGetValue(acc, out var newAcc))
                    _accessions[acc] = newAcc = $"A{newStudyDate:yyMMdd}{_rng.Next(0, 100_000):00000}";
                ds.AddOrUpdate(DicomTag.AccessionNumber, newAcc);
            }
        if (ds.Contains(DicomTag.StudyID)) ds.AddOrUpdate(DicomTag.StudyID, (Math.Abs(Noise.Seed(acc, _o.Salt)) % 99999).ToString());
        if (ds.Contains(DicomTag.InstitutionName)) ds.AddOrUpdate(DicomTag.InstitutionName, DicomBuild.InstitutionName);
        if (ds.Contains(DicomTag.StationName)) ds.AddOrUpdate(DicomTag.StationName, "SYNTH01");
        if (ds.Contains(DicomTag.DeviceSerialNumber)) ds.AddOrUpdate(DicomTag.DeviceSerialNumber, "SYN00001");
        ds.AddOrUpdate(DicomTag.DeidentificationMethod, "DicomTestKit: UIDs remapped, dates shifted, names replaced");
    }

    private void Walk(DicomDataset ds, int shift, bool topLevel)
    {
        var updates = new List<(DicomVR Vr, DicomTag Tag, string[] Values)>();
        var removals = new List<DicomTag>();
        foreach (var item in ds)
        {
            var tag = item.Tag;
            if (tag.IsPrivate && !_o.KeepPrivateTags)
            {
                removals.Add(tag);
                continue;
            }
            if (RemoveTags.Contains(tag)) { removals.Add(tag); continue; }

            switch (item)
            {
                case DicomSequence seq:
                    foreach (var child in seq.Items) Walk(child, shift, topLevel: false);
                    break;
                case DicomUniqueIdentifier ui when !KeepUidTags.Contains(tag):
                {
                    var values = ui.Get<string[]>();
                    var mapped = values.Select(v => IsStandardUid(v) ? v : Uids.Derived(v, _o.Salt)).ToArray();
                    updates.Add((DicomVR.UI, tag, mapped));
                    break;
                }
                case DicomDate da:
                {
                    var values = da.Get<string[]>();
                    updates.Add((DicomVR.DA, tag, values.Select(v => ShiftDate(v, shift)).ToArray()));
                    break;
                }
                case DicomDateTime dt:
                {
                    var values = dt.Get<string[]>();
                    updates.Add((DicomVR.DT, tag, values.Select(v => v.Length >= 8 ? ShiftDate(v[..8], shift) + v[8..] : v).ToArray()));
                    break;
                }
                case DicomPersonName pn when tag != DicomTag.PatientName:
                {
                    var values = pn.Get<string[]>();
                    if (values.Length > 0 && values.Any(v => v.Length > 0))
                        updates.Add((DicomVR.PN, tag, values.Select(v =>
                            FakeIdentities.RandomPhysician(new Random(Noise.Seed(v, _o.Salt)))).ToArray()));
                    break;
                }
            }
        }
        foreach (var t in removals) { ds.Remove(t); if (t.IsPrivate) PrivateElementsRemoved++; }
        // Added through the dataset so the elements pick up its character set (standalone elements have none).
        foreach (var u in updates) ds.AddOrUpdate(u.Vr, u.Tag, u.Values);
    }

    private static bool IsStandardUid(string v) =>
        v.StartsWith("1.2.840.10008.", StringComparison.Ordinal) || DicomUID.Parse(v).Type != DicomUidType.Unknown;

    private static DateOnly? ParseDate(string s) =>
        s.Length >= 8 && DateOnly.TryParseExact(s[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static string ShiftDate(string v, int shift) =>
        ParseDate(v) is { } d && v.Length == 8 ? d.AddDays(shift).ToString("yyyyMMdd") : v;
}
