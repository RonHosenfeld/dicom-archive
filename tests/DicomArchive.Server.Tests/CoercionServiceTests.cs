using DicomArchive.Server.Services;
using FellowOakDicom;
using Xunit;

namespace DicomArchive.Server.Tests;

public class CoercionServiceTests
{
    private static DicomDataset Dataset(string accession, string patientId) => new()
    {
        { DicomTag.AccessionNumber, accession },
        { DicomTag.PatientID, patientId },
    };

    [Theory]
    [InlineData("add",    "X_", "ACC1",   "PID1",   "X_ACC1", "X_PID1")]
    [InlineData("add",    "X_", "X_ACC1", "X_PID1", "X_ACC1", "X_PID1")]  // already prefixed: unchanged
    [InlineData("remove", "X_", "X_ACC1", "X_PID1", "ACC1",   "PID1")]
    [InlineData("remove", "X_", "ACC1",   "PID1",   "ACC1",   "PID1")]    // no prefix to remove
    [InlineData("other",  "X_", "ACC1",   "PID1",   "ACC1",   "PID1")]    // unknown action: no-op
    public void Applies_prefix_to_accession_and_patient_id(
        string action, string prefix, string accession, string patientId, string wantAccession, string wantPatientId)
    {
        var ds = Dataset(accession, patientId);

        CoercionService.Apply(ds, action, prefix);

        Assert.Equal(wantAccession, ds.GetSingleValue<string>(DicomTag.AccessionNumber));
        Assert.Equal(wantPatientId, ds.GetSingleValue<string>(DicomTag.PatientID));
    }

    [Fact]
    public void Prefix_that_exceeds_the_VR_length_does_not_throw()
    {
        // AccessionNumber is SH (max 16 chars); 16 + prefix would fail validation.
        var ds = Dataset("ACC-20261125-001", "PID1");

        CoercionService.Apply(ds, "add", "SITE_A_");

        Assert.Equal("SITE_A_ACC-20261125-001", ds.GetSingleValue<string>(DicomTag.AccessionNumber));
    }
}
