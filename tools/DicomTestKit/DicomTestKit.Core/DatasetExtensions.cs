using FellowOakDicom;

namespace DicomTestKit;

public static class DatasetExtensions
{
    /// <summary>The attribute as a string, or "" when absent or empty. (fo-dicom's GetString throws for absent tags.)</summary>
    public static string Str(this DicomDataset ds, DicomTag tag) =>
        ds.TryGetString(tag, out var v) ? v ?? "" : "";

    /// <summary>The attribute as a string, or null when absent or empty.</summary>
    public static string? StrOrNull(this DicomDataset ds, DicomTag tag) =>
        ds.TryGetString(tag, out var v) && !string.IsNullOrEmpty(v) ? v : null;

    /// <summary>Flat keyword -> value view (for JSON output).</summary>
    public static Dictionary<string, string> ToKeywordMap(this DicomDataset ds) =>
        ds.OfType<DicomElement>().ToDictionary(
            e => e.Tag.DictionaryEntry.Keyword is { Length: > 0 } kw ? kw : e.Tag.ToString(),
            e => ds.Str(e.Tag));
}
