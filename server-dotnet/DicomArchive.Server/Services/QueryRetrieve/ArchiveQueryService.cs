using DicomArchive.Server.Data;
using FellowOakDicom;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services.QueryRetrieve;

public sealed record RetrieveItem(string InstanceUid, string BlobKey, long? SizeBytes, int? StorageLocationId = null)
{
    public BlobRef Blob => new(StorageLocationId, BlobKey);
}

/// <summary>
/// C-FIND and retrieve resolution over the archive index. Only stored instances are visible: a study
/// whose instances are all still pending or quarantined does not match.
/// </summary>
public sealed class ArchiveQueryService(ArchiveDbContext db, QrOptions options)
{
    private const string Stored = "stored";

    private static string? Key(DicomDataset q, DicomTag tag) =>
        q.TryGetString(tag, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    private static string? Da(DateOnly? d) => d?.ToString("yyyyMMdd");

    public async Task<List<DicomDataset>> FindAsync(QrLevel level, DicomDataset query, CancellationToken ct = default)
    {
        var rows = level switch
        {
            QrLevel.Patient => await PatientsAsync(query, ct),
            QrLevel.Study => await StudiesAsync(query, ct),
            QrLevel.Series => await SeriesAsync(query, ct),
            _ => await ImagesAsync(query, ct),
        };
        return rows.Select(r => Respond(query, r, level)).ToList();
    }

    // ── Patient ──────────────────────────────────────────────────────────────

    private IQueryable<Patient> FilterPatients(IQueryable<Patient> q, DicomDataset k) => q
        .WhereText(p => p.PatientId, Key(k, DicomTag.PatientID))
        .WhereText(p => p.Issuer, Key(k, DicomTag.IssuerOfPatientID))
        .WhereText(p => p.Name, Key(k, DicomTag.PatientName), caseInsensitive: true)
        .WhereDate(p => p.BirthDate, Key(k, DicomTag.PatientBirthDate))
        .WhereText(p => p.Sex, Key(k, DicomTag.PatientSex));

    private async Task<List<Dictionary<DicomTag, string?>>> PatientsAsync(DicomDataset k, CancellationToken ct)
    {
        var rows = await FilterPatients(db.Patients.AsNoTracking(), k)
            .Where(p => p.Exams.Any(e => e.SeriesList.Any(s => s.Instances.Any(i => i.Status == Stored))))
            .OrderBy(p => p.Name).Take(options.MaxResults)
            .Select(p => new
            {
                p.PatientId, p.Issuer, p.Name, p.BirthDate, p.Sex,
                Studies = p.Exams.Count(e => e.SeriesList.Any(s => s.Instances.Any(i => i.Status == Stored))),
                Series = p.Exams.SelectMany(e => e.SeriesList).Count(s => s.Instances.Any(i => i.Status == Stored)),
                Instances = p.Exams.SelectMany(e => e.SeriesList).SelectMany(s => s.Instances).Count(i => i.Status == Stored),
            })
            .ToListAsync(ct);
        return rows.Select(r => new Dictionary<DicomTag, string?>
        {
            [DicomTag.PatientID] = r.PatientId,
            [DicomTag.IssuerOfPatientID] = r.Issuer,
            [DicomTag.PatientName] = r.Name,
            [DicomTag.PatientBirthDate] = Da(r.BirthDate),
            [DicomTag.PatientSex] = r.Sex,
            [DicomTag.NumberOfPatientRelatedStudies] = r.Studies.ToString(),
            [DicomTag.NumberOfPatientRelatedSeries] = r.Series.ToString(),
            [DicomTag.NumberOfPatientRelatedInstances] = r.Instances.ToString(),
        }).ToList();
    }

    // ── Study ────────────────────────────────────────────────────────────────

    private IQueryable<Exam> FilterStudies(IQueryable<Exam> q, DicomDataset k)
    {
        q = q.WhereText(e => e.Patient.PatientId, Key(k, DicomTag.PatientID))
            .WhereText(e => e.Patient.Issuer, Key(k, DicomTag.IssuerOfPatientID))
            .WhereText(e => e.Patient.Name, Key(k, DicomTag.PatientName), caseInsensitive: true)
            .WhereDate(e => e.Patient.BirthDate, Key(k, DicomTag.PatientBirthDate))
            .WhereText(e => e.Patient.Sex, Key(k, DicomTag.PatientSex))
            .WhereIn(e => e.StudyUid, Key(k, DicomTag.StudyInstanceUID))
            .WhereDate(e => e.StudyDate, Key(k, DicomTag.StudyDate))
            .WhereText(e => e.Accession, Key(k, DicomTag.AccessionNumber))
            .WhereText(e => e.Description, Key(k, DicomTag.StudyDescription), caseInsensitive: true)
            .WhereText(e => e.ReferringPhysician, Key(k, DicomTag.ReferringPhysicianName), caseInsensitive: true);
        if (QrMatch.List(Key(k, DicomTag.ModalitiesInStudy)) is { } mods)
            q = q.Where(e => e.Modalities.Any(m => mods.Contains(m)) || mods.Contains(e.Modality!));
        return q.Where(e => e.SeriesList.Any(s => s.Instances.Any(i => i.Status == Stored)));
    }

    private async Task<List<Dictionary<DicomTag, string?>>> StudiesAsync(DicomDataset k, CancellationToken ct)
    {
        var rows = await FilterStudies(db.Exams.AsNoTracking(), k)
            .OrderByDescending(e => e.StudyDate).ThenBy(e => e.Id).Take(options.MaxResults)
            .Select(e => new
            {
                e.StudyUid, e.StudyDate, e.StudyTime, e.Accession, e.Description, e.ReferringPhysician, e.Modality, e.Modalities,
                e.Patient.PatientId, e.Patient.Issuer, e.Patient.Name, e.Patient.BirthDate, e.Patient.Sex,
                Series = e.SeriesList.Count(s => s.Instances.Any(i => i.Status == Stored)),
                Instances = e.SeriesList.SelectMany(s => s.Instances).Count(i => i.Status == Stored),
                SeriesModalities = e.SeriesList.Select(s => s.Modality).Distinct().ToList(),
            })
            .ToListAsync(ct);
        return rows.Select(r =>
        {
            var mods = r.Modalities.Concat(r.SeriesModalities.Where(m => m != null).Select(m => m!))
                .Append(r.Modality ?? "").Where(m => m.Length > 0).Distinct();
            return new Dictionary<DicomTag, string?>
            {
                [DicomTag.PatientID] = r.PatientId,
                [DicomTag.IssuerOfPatientID] = r.Issuer,
                [DicomTag.PatientName] = r.Name,
                [DicomTag.PatientBirthDate] = Da(r.BirthDate),
                [DicomTag.PatientSex] = r.Sex,
                [DicomTag.StudyInstanceUID] = r.StudyUid,
                [DicomTag.StudyDate] = Da(r.StudyDate),
                [DicomTag.StudyTime] = r.StudyTime,
                [DicomTag.AccessionNumber] = r.Accession,
                [DicomTag.StudyDescription] = r.Description,
                [DicomTag.ReferringPhysicianName] = r.ReferringPhysician,
                [DicomTag.ModalitiesInStudy] = string.Join('\\', mods),
                [DicomTag.NumberOfStudyRelatedSeries] = r.Series.ToString(),
                [DicomTag.NumberOfStudyRelatedInstances] = r.Instances.ToString(),
            };
        }).ToList();
    }

    // ── Series ───────────────────────────────────────────────────────────────

    private async Task<List<Dictionary<DicomTag, string?>>> SeriesAsync(DicomDataset k, CancellationToken ct)
    {
        var exams = FilterStudies(db.Exams.AsNoTracking(), k);
        var q = db.Series.AsNoTracking()
            .Where(s => exams.Contains(s.Exam))
            .WhereIn(s => s.SeriesUid, Key(k, DicomTag.SeriesInstanceUID))
            .WhereText(s => s.Modality, Key(k, DicomTag.Modality))
            .WhereText(s => s.Description, Key(k, DicomTag.SeriesDescription), caseInsensitive: true)
            .WhereText(s => s.BodyPart, Key(k, DicomTag.BodyPartExamined))
            .WhereText(s => s.Laterality, Key(k, DicomTag.Laterality))
            .Where(s => s.Instances.Any(i => i.Status == Stored));
        if (Key(k, DicomTag.SeriesNumber) is { } sn && int.TryParse(sn, out var number))
            q = q.Where(s => s.SeriesNumber == number);

        var rows = await q.OrderBy(s => s.Exam.StudyUid).ThenBy(s => s.SeriesNumber).Take(options.MaxResults)
            .Select(s => new
            {
                s.SeriesUid, s.Modality, s.SeriesNumber, s.Description, s.BodyPart, s.Laterality, s.SeriesDate,
                s.Exam.StudyUid, s.Exam.Patient.PatientId,
                Instances = s.Instances.Count(i => i.Status == Stored),
            })
            .ToListAsync(ct);
        return rows.Select(r => new Dictionary<DicomTag, string?>
        {
            [DicomTag.PatientID] = r.PatientId,
            [DicomTag.StudyInstanceUID] = r.StudyUid,
            [DicomTag.SeriesInstanceUID] = r.SeriesUid,
            [DicomTag.Modality] = r.Modality,
            [DicomTag.SeriesNumber] = r.SeriesNumber?.ToString(),
            [DicomTag.SeriesDescription] = r.Description,
            [DicomTag.BodyPartExamined] = r.BodyPart,
            [DicomTag.Laterality] = r.Laterality,
            [DicomTag.SeriesDate] = Da(r.SeriesDate),
            [DicomTag.NumberOfSeriesRelatedInstances] = r.Instances.ToString(),
        }).ToList();
    }

    // ── Image ────────────────────────────────────────────────────────────────

    private IQueryable<Instance> FilterInstances(DicomDataset k)
    {
        var exams = FilterStudies(db.Exams.AsNoTracking(), k);
        var q = db.Instances.AsNoTracking()
            .Where(i => i.Status == Stored && exams.Contains(i.Series.Exam))
            .WhereIn(i => i.Series.SeriesUid, Key(k, DicomTag.SeriesInstanceUID))
            .WhereIn(i => i.InstanceUid, Key(k, DicomTag.SOPInstanceUID))
            .WhereIn(i => i.SopClassUid, Key(k, DicomTag.SOPClassUID));
        if (Key(k, DicomTag.InstanceNumber) is { } n && int.TryParse(n, out var number))
            q = q.Where(i => i.InstanceNumber == number);
        return q;
    }

    private async Task<List<Dictionary<DicomTag, string?>>> ImagesAsync(DicomDataset k, CancellationToken ct)
    {
        var rows = await FilterInstances(k)
            .OrderBy(i => i.Series.SeriesNumber).ThenBy(i => i.InstanceNumber).Take(options.MaxResults)
            .Select(i => new
            {
                i.InstanceUid, i.InstanceNumber, i.SopClassUid, i.Rows, i.Columns,
                i.Series.SeriesUid, i.Series.Exam.StudyUid, i.Series.Exam.Patient.PatientId,
            })
            .ToListAsync(ct);
        return rows.Select(r => new Dictionary<DicomTag, string?>
        {
            [DicomTag.PatientID] = r.PatientId,
            [DicomTag.StudyInstanceUID] = r.StudyUid,
            [DicomTag.SeriesInstanceUID] = r.SeriesUid,
            [DicomTag.SOPInstanceUID] = r.InstanceUid,
            [DicomTag.SOPClassUID] = r.SopClassUid,
            [DicomTag.InstanceNumber] = r.InstanceNumber?.ToString(),
            [DicomTag.Rows] = r.Rows?.ToString(),
            [DicomTag.Columns] = r.Columns?.ToString(),
        }).ToList();
    }

    // ── Response building ────────────────────────────────────────────────────

    private static readonly DicomTag[][] UniqueKeys =
    [
        [DicomTag.PatientID],
        [DicomTag.PatientID, DicomTag.StudyInstanceUID],
        [DicomTag.StudyInstanceUID, DicomTag.SeriesInstanceUID],
        [DicomTag.StudyInstanceUID, DicomTag.SeriesInstanceUID, DicomTag.SOPInstanceUID],
    ];

    /// <summary>Returns exactly the requested keys (filled when known, empty otherwise) plus the unique keys.</summary>
    public static DicomDataset Respond(DicomDataset request, IReadOnlyDictionary<DicomTag, string?> values, QrLevel level)
    {
        var r = new DicomDataset().NotValidated();   // coerced values may exceed VR lengths; never fail a response
        r.Add(DicomTag.SpecificCharacterSet, "ISO_IR 192");
        foreach (var item in request)
        {
            var tag = item.Tag;
            if (tag == DicomTag.SpecificCharacterSet || tag == DicomTag.QueryRetrieveLevel) continue;
            if (values.TryGetValue(tag, out var v) && v is not null)
                r.AddOrUpdate(item.ValueRepresentation, tag, v.Split('\\'));
            else if (item is DicomSequence)
                r.AddOrUpdate(new DicomSequence(tag));
            else
                r.AddOrUpdate(item.ValueRepresentation, tag, Array.Empty<string>());
        }
        foreach (var tag in UniqueKeys[(int)level])
            if (values.TryGetValue(tag, out var v) && v is not null)
                r.AddOrUpdate(tag, v);
        r.AddOrUpdate(DicomTag.QueryRetrieveLevel, QrMatch.LevelString(level));
        return r;
    }

    // ── Retrieve ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Instances named by a C-MOVE / C-GET identifier. At least one unique key must be present
    /// (Patient ID, Study / Series / SOP Instance UID) so a malformed request cannot retrieve everything.
    /// </summary>
    public async Task<List<RetrieveItem>?> ResolveAsync(QrLevel level, DicomDataset id, CancellationToken ct = default)
    {
        var patientId = Key(id, DicomTag.PatientID);
        var studies = level >= QrLevel.Study ? Key(id, DicomTag.StudyInstanceUID) : null;
        var series = level >= QrLevel.Series ? Key(id, DicomTag.SeriesInstanceUID) : null;
        var sops = level >= QrLevel.Image ? Key(id, DicomTag.SOPInstanceUID) : null;
        if (patientId is null && studies is null && series is null && sops is null) return null;

        var q = db.Instances.AsNoTracking().Where(i => i.Status == Stored);
        if (patientId is not null)
        {
            q = q.Where(i => i.Series.Exam.Patient.PatientId == patientId);
            if (Key(id, DicomTag.IssuerOfPatientID) is { } issuer) q = q.Where(i => i.Series.Exam.Patient.Issuer == issuer);
        }
        q = q.WhereIn(i => i.Series.Exam.StudyUid, studies)
             .WhereIn(i => i.Series.SeriesUid, series)
             .WhereIn(i => i.InstanceUid, sops);
        return await q
            .OrderBy(i => i.Series.Exam.StudyDate).ThenBy(i => i.Series.SeriesNumber).ThenBy(i => i.InstanceNumber)
            .Select(i => new RetrieveItem(i.InstanceUid, i.BlobKey, i.SizeBytes, i.StorageLocationId))
            .ToListAsync(ct);
    }
}
