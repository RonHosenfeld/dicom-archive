using System.Text.RegularExpressions;
using FellowOakDicom;

namespace DicomTestKit.QueryRetrieve;

public enum QrLevel { Patient, Study, Series, Image }

/// <summary>
/// DICOM C-FIND attribute matching (PS3.4 C.2.2.2): universal (empty), single value, wildcard (* ?),
/// UID list (backslash separated), and date/time range (A-B, -B, A-). Comparison is case-insensitive
/// for names, as most PACS do.
/// </summary>
public static class QueryMatcher
{
    public static QrLevel ParseLevel(string? s) => (s ?? "").Trim().ToUpperInvariant() switch
    {
        "PATIENT" => QrLevel.Patient,
        "STUDY" => QrLevel.Study,
        "SERIES" => QrLevel.Series,
        "IMAGE" or "INSTANCE" => QrLevel.Image,
        _ => throw new ArgumentException($"Unknown Query/Retrieve level '{s}'"),
    };

    public static string LevelString(QrLevel l) => l switch
    {
        QrLevel.Patient => "PATIENT", QrLevel.Study => "STUDY", QrLevel.Series => "SERIES", _ => "IMAGE",
    };

    /// <summary>Attributes that identify a level.</summary>
    public static DicomTag UniqueKey(QrLevel l) => l switch
    {
        QrLevel.Patient => DicomTag.PatientID,
        QrLevel.Study => DicomTag.StudyInstanceUID,
        QrLevel.Series => DicomTag.SeriesInstanceUID,
        _ => DicomTag.SOPInstanceUID,
    };

    public static bool Matches(string? candidate, string pattern, DicomVR vr)
    {
        pattern = pattern.Trim();
        if (pattern.Length == 0 || pattern == "*") return true;
        candidate = (candidate ?? "").Trim();

        if (vr == DicomVR.UI)
            return pattern.Split('\\').Any(p => p.Trim() == candidate);

        if ((vr == DicomVR.DA || vr == DicomVR.TM || vr == DicomVR.DT) && pattern.Contains('-'))
        {
            var parts = pattern.Split('-', 2);
            var lo = parts[0].Trim(); var hi = parts[1].Trim();
            if (candidate.Length == 0) return false;
            var c = Normalize(candidate, vr);
            return (lo.Length == 0 || string.CompareOrdinal(c, Normalize(lo, vr)) >= 0)
                && (hi.Length == 0 || string.CompareOrdinal(c, Normalize(hi, vr, upper: true)) <= 0);
        }

        if (pattern.Contains('\\'))
            return pattern.Split('\\').Any(p => Matches(candidate, p, vr));

        if (pattern.Contains('*') || pattern.Contains('?'))
        {
            var rx = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            return Regex.IsMatch(candidate, rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        if (vr == DicomVR.PN)
            return string.Equals(candidate.TrimEnd('^'), pattern.TrimEnd('^'), StringComparison.OrdinalIgnoreCase);
        return string.Equals(candidate, pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string v, DicomVR vr, bool upper = false)
    {
        v = v.Replace(":", "").Replace(".", "").Trim();
        if (vr == DicomVR.TM) return v.PadRight(6, upper ? '9' : '0')[..6];
        if (vr == DicomVR.DT) return v.PadRight(14, upper ? '9' : '0')[..14];
        return v;
    }
}
