using FellowOakDicom;

namespace DicomTestKit.QueryRetrieve;

public sealed class IndexedInstance
{
    public required long Seq { get; init; }
    public required DateTime ReceivedAt { get; init; }
    public required string CallingAe { get; init; }
    public required long Bytes { get; init; }
    /// <summary>Stored file, or null when the receiver is running in log-only mode.</summary>
    public string? Path { get; init; }
    public required DicomDataset Header { get; init; }

    public string Get(DicomTag tag) => Header.Str(tag);
    public string Sop => Get(DicomTag.SOPInstanceUID);
}

/// <summary>
/// In-memory index of received instances with C-FIND semantics at PATIENT / STUDY / SERIES / IMAGE level,
/// including the computed attributes viewers commonly ask for (ModalitiesInStudy, Number of ... Related ...).
/// </summary>
public sealed class InstanceIndex
{
    public static readonly DicomTag[] PatientTags =
        [DicomTag.PatientName, DicomTag.PatientID, DicomTag.IssuerOfPatientID, DicomTag.PatientBirthDate, DicomTag.PatientSex];
    public static readonly DicomTag[] StudyTags =
        [DicomTag.StudyInstanceUID, DicomTag.StudyDate, DicomTag.StudyTime, DicomTag.AccessionNumber, DicomTag.StudyDescription,
         DicomTag.ReferringPhysicianName, DicomTag.StudyID];
    public static readonly DicomTag[] SeriesTags =
        [DicomTag.SeriesInstanceUID, DicomTag.Modality, DicomTag.SeriesNumber, DicomTag.SeriesDescription, DicomTag.SeriesDate,
         DicomTag.BodyPartExamined, DicomTag.Laterality];
    public static readonly DicomTag[] ImageTags =
        [DicomTag.SOPInstanceUID, DicomTag.SOPClassUID, DicomTag.InstanceNumber, DicomTag.NumberOfFrames, DicomTag.ViewPosition,
         DicomTag.ImageLaterality, DicomTag.Rows, DicomTag.Columns];

    private static readonly HashSet<DicomTag> Computed =
    [
        DicomTag.ModalitiesInStudy, DicomTag.SOPClassesInStudy,
        DicomTag.NumberOfPatientRelatedStudies, DicomTag.NumberOfPatientRelatedSeries, DicomTag.NumberOfPatientRelatedInstances,
        DicomTag.NumberOfStudyRelatedSeries, DicomTag.NumberOfStudyRelatedInstances, DicomTag.NumberOfSeriesRelatedInstances,
    ];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, IndexedInstance> _bySop = new();

    public int Count { get { lock (_gate) return _bySop.Count; } }

    public static DicomDataset ExtractHeader(DicomDataset ds)
    {
        var h = new DicomDataset();
        foreach (var tag in PatientTags.Concat(StudyTags).Concat(SeriesTags).Concat(ImageTags))
            if (ds.TryGetString(tag, out var v)) h.AddOrUpdate(tag, v);
        if (!h.Contains(DicomTag.Laterality) && ds.TryGetString(DicomTag.ImageLaterality, out var il)) h.AddOrUpdate(DicomTag.Laterality, il);
        return h;
    }

    public void Add(IndexedInstance i) { lock (_gate) _bySop[i.Sop] = i; }
    public void Clear() { lock (_gate) _bySop.Clear(); }
    public List<IndexedInstance> Snapshot() { lock (_gate) return _bySop.Values.ToList(); }

    private static IEnumerable<DicomTag> LevelTags(QrLevel level) => level switch
    {
        QrLevel.Patient => PatientTags,
        QrLevel.Study => PatientTags.Concat(StudyTags),
        QrLevel.Series => PatientTags.Concat(StudyTags).Concat(SeriesTags),
        _ => PatientTags.Concat(StudyTags).Concat(SeriesTags).Concat(ImageTags),
    };

    private static string GroupKey(IndexedInstance i, QrLevel level) => level switch
    {
        QrLevel.Patient => i.Get(DicomTag.PatientID) + "|" + i.Get(DicomTag.IssuerOfPatientID),
        QrLevel.Study => i.Get(DicomTag.StudyInstanceUID),
        QrLevel.Series => i.Get(DicomTag.SeriesInstanceUID),
        _ => i.Sop,
    };

    public List<DicomDataset> Find(DicomDataset query, QrLevel level, int limit = 1000)
    {
        var allowed = LevelTags(level).ToHashSet();
        var keys = query.OfType<DicomElement>()
            .Where(e => allowed.Contains(e.Tag) && e.Count > 0 && !string.IsNullOrWhiteSpace(query.GetString(e.Tag)))
            .Select(e => (e.Tag, e.ValueRepresentation, Pattern: query.GetString(e.Tag)))
            .ToList();
        var modalitiesFilter = query.TryGetString(DicomTag.ModalitiesInStudy, out var mis) && !string.IsNullOrWhiteSpace(mis)
            ? mis.Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;

        var all = Snapshot();
        var matched = all.Where(i => keys.All(k => QueryMatcher.Matches(i.Get(k.Tag), k.Pattern, k.ValueRepresentation)));
        var results = new List<DicomDataset>();
        foreach (var group in matched.GroupBy(i => GroupKey(i, level)))
        {
            var first = group.First();
            // Computed attributes use the whole entity, not just matching instances.
            var key = group.Key;
            var entity = all.Where(i => GroupKey(i, level) == key).ToList();
            var modalities = entity.Select(i => i.Get(DicomTag.Modality)).Where(m => m.Length > 0).Distinct().ToArray();
            if (modalitiesFilter is not null && !modalities.Any(m => modalitiesFilter.Contains(m, StringComparer.OrdinalIgnoreCase)))
                continue;

            var r = new DicomDataset();
            foreach (var item in query)
            {
                var tag = item.Tag;
                if (tag == DicomTag.SpecificCharacterSet || tag == DicomTag.QueryRetrieveLevel) continue;
                if (Computed.Contains(tag))
                {
                    AddComputed(r, tag, entity, modalities);
                    continue;
                }
                if (allowed.Contains(tag) && first.Header.TryGetString(tag, out var v)) r.AddOrUpdate(tag, v);
                else if (item is DicomSequence) r.AddOrUpdate(new DicomSequence(tag));
                else r.AddOrUpdate(item.ValueRepresentation, tag, Array.Empty<string>());
            }
            foreach (var t in UniqueKeysFor(level))
                if (first.Header.TryGetString(t, out var uv)) r.AddOrUpdate(t, uv);
            r.AddOrUpdate(DicomTag.QueryRetrieveLevel, QueryMatcher.LevelString(level));
            results.Add(r);
            if (results.Count >= limit) break;
        }
        return results;
    }

    private static IEnumerable<DicomTag> UniqueKeysFor(QrLevel level) => level switch
    {
        QrLevel.Patient => [DicomTag.PatientID],
        QrLevel.Study => [DicomTag.PatientID, DicomTag.StudyInstanceUID],
        QrLevel.Series => [DicomTag.StudyInstanceUID, DicomTag.SeriesInstanceUID],
        _ => [DicomTag.StudyInstanceUID, DicomTag.SeriesInstanceUID, DicomTag.SOPInstanceUID],
    };

    private static void AddComputed(DicomDataset r, DicomTag tag, List<IndexedInstance> entity, string[] modalities)
    {
        int Distinct(DicomTag t) => entity.Select(i => i.Get(t)).Distinct().Count();
        if (tag == DicomTag.ModalitiesInStudy) r.AddOrUpdate(tag, modalities);
        else if (tag == DicomTag.SOPClassesInStudy) r.AddOrUpdate(tag, entity.Select(i => i.Get(DicomTag.SOPClassUID)).Distinct().ToArray());
        else if (tag == DicomTag.NumberOfPatientRelatedStudies) r.AddOrUpdate(tag, Distinct(DicomTag.StudyInstanceUID));
        else if (tag == DicomTag.NumberOfPatientRelatedSeries || tag == DicomTag.NumberOfStudyRelatedSeries) r.AddOrUpdate(tag, Distinct(DicomTag.SeriesInstanceUID));
        else r.AddOrUpdate(tag, entity.Count);
    }

    /// <summary>Instances referenced by a C-MOVE / C-GET identifier.</summary>
    public List<IndexedInstance> Resolve(DicomDataset identifier, QrLevel level)
    {
        var filters = new List<(DicomTag Tag, string Pattern, DicomVR Vr)>();
        void Add(DicomTag t, DicomVR vr)
        {
            if (identifier.TryGetString(t, out var v) && !string.IsNullOrWhiteSpace(v)) filters.Add((t, v, vr));
        }
        Add(DicomTag.PatientID, DicomVR.LO);
        if (level >= QrLevel.Study) Add(DicomTag.StudyInstanceUID, DicomVR.UI);
        if (level >= QrLevel.Series) Add(DicomTag.SeriesInstanceUID, DicomVR.UI);
        if (level >= QrLevel.Image) Add(DicomTag.SOPInstanceUID, DicomVR.UI);
        if (filters.Count == 0) return [];
        return Snapshot().Where(i => filters.All(f => QueryMatcher.Matches(i.Get(f.Tag), f.Pattern, f.Vr)))
            .OrderBy(i => i.Get(DicomTag.StudyInstanceUID)).ThenBy(i => i.Get(DicomTag.SeriesNumber).PadLeft(6, '0'))
            .ThenBy(i => i.Get(DicomTag.InstanceNumber).PadLeft(6, '0')).ToList();
    }
}
