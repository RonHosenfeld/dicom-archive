using FellowOakDicom;

namespace DicomArchive.Server.Services;

/// <summary>
/// Applies prefix coercion (add/remove) to AccessionNumber and PatientID
/// when routing DICOM instances to a destination.
/// </summary>
public static class CoercionService
{
    private static readonly DicomTag[] CoercedTags =
    [
        DicomTag.AccessionNumber,
        DicomTag.PatientID,
    ];

    /// <summary>
    /// Coerces <paramref name="dataset"/> in place. Validation is turned off on it, because a
    /// prefix can push a value past its VR length (AccessionNumber is SH, 16 chars) and that
    /// must not fail the send. Callers pass a per-send copy opened from the stored blob, so
    /// the stored file and other datasets are unaffected.
    /// </summary>
    public static void Apply(DicomDataset dataset, string action, string prefix)
    {
        dataset.NotValidated();

        foreach (var tag in CoercedTags)
        {
            var value = dataset.GetSingleValueOrDefault(tag, "");

            // Nothing to coerce: don't invent a prefix-only value (e.g. "X_") for an
            // absent or empty AccessionNumber/PatientID, and don't add a missing tag.
            if (string.IsNullOrWhiteSpace(value))
                continue;

            var newValue = action switch
            {
                "add"    => value.StartsWith(prefix, StringComparison.Ordinal) ? value : prefix + value,
                "remove" => value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : value,
                _        => value,
            };

            if (newValue != value)
                dataset.AddOrUpdate(tag, newValue);
        }
    }
}
