using System.Text.RegularExpressions;
using DicomTestKit.Scenarios;
using FellowOakDicom;

namespace DicomTestKit.QueryRetrieve;

/// <summary>Friendly C-FIND filters (shared by the CLI and the web UI) turned into an identifier.</summary>
public sealed record FindFilters
{
    public string Level { get; init; } = "study";
    public string? PatientId { get; init; }
    public string? Name { get; init; }
    public string? Accession { get; init; }
    public string? Study { get; init; }
    public string? Series { get; init; }
    public string? Modality { get; init; }
    /// <summary>A date or range: 20240101-20241231, -1y- (since a year ago), 2024-05-01.</summary>
    public string? Date { get; init; }
    public string? Description { get; init; }
    /// <summary>Extra keys: KEYWORD=value, (gggg,eeee)=value, or KEYWORD alone for a return key.</summary>
    public IReadOnlyList<string> Keys { get; init; } = [];

    public (QrLevel Level, DicomDataset Query) Build()
    {
        var level = QueryMatcher.ParseLevel(Level);
        var q = QrScu.DefaultKeys(level);
        void Set(DicomTag t, string? v) { if (!string.IsNullOrWhiteSpace(v)) q.AddOrUpdate(t, v.Trim()); }
        Set(DicomTag.PatientID, PatientId);
        Set(DicomTag.PatientName, Name);
        Set(DicomTag.AccessionNumber, Accession);
        Set(DicomTag.StudyInstanceUID, Study);
        Set(DicomTag.SeriesInstanceUID, Series);
        Set(DicomTag.StudyDescription, Description);
        if (!string.IsNullOrWhiteSpace(Modality))
            q.AddOrUpdate(level is QrLevel.Study or QrLevel.Patient ? DicomTag.ModalitiesInStudy : DicomTag.Modality, Modality.Trim());
        if (!string.IsNullOrWhiteSpace(Date)) q.AddOrUpdate(DicomTag.StudyDate, DateRange(Date));
        foreach (var k in Keys)
        {
            var eq = k.IndexOf('=');
            var tag = ResolveTag(eq >= 0 ? k[..eq] : k);
            q.AddOrUpdate(DicomDictionary.Default[tag].ValueRepresentations[0], tag, eq >= 0 ? k[(eq + 1)..] : "");
        }
        return (level, q);
    }

    public static DicomTag ResolveTag(string s)
    {
        s = s.Trim();
        foreach (var entry in DicomDictionary.Default)
            if (string.Equals(entry.Keyword, s, StringComparison.OrdinalIgnoreCase)) return entry.Tag;
        return DicomTag.Parse(s);
    }

    /// <summary>"-1y-" -> "20251130-", "-2y--1y" -> a range, single dates normalised to yyyyMMdd.</summary>
    public static string DateRange(string s)
    {
        s = s.Trim();
        if (Regex.IsMatch(s, @"^\d{8}(-\d{8})?$|^-\d{8}$|^\d{8}-$")) return s;
        for (int i = 1; i < s.Length; i++)   // the '-' separating two dates (not a leading relative sign)
        {
            if (s[i] != '-') continue;
            var left = s[..i]; var right = s[(i + 1)..];
            if (TryDate(left, out var l) && (right.Length == 0 || TryDate(right, out _)))
                return $"{l}-{(right.Length == 0 ? "" : Fmt(right))}";
        }
        return Fmt(s);
        static bool TryDate(string x, out string v) { try { v = Fmt(x); return true; } catch { v = ""; return false; } }
        static string Fmt(string x) => DateExpr.Parse(x).ToString("yyyyMMdd");
    }

    /// <summary>Retrieve identifiers for every match of a find (or directly from study UIDs).</summary>
    public static List<DicomDataset> Identifiers(QrLevel level, IEnumerable<DicomDataset> matches) =>
        matches.Select(m => QrScu.Identifier(level,
            patientId: level == QrLevel.Patient ? m.StrOrNull(DicomTag.PatientID) : null,
            studyUid: level >= QrLevel.Study ? m.StrOrNull(DicomTag.StudyInstanceUID) : null,
            seriesUid: level >= QrLevel.Series ? m.StrOrNull(DicomTag.SeriesInstanceUID) : null,
            sopUid: level >= QrLevel.Image ? m.StrOrNull(DicomTag.SOPInstanceUID) : null)).ToList();
}
