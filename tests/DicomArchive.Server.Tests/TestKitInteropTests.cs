using DicomArchive.Server.Services.Hl7;
using DicomTestKit.Hl7;
using DicomTestKit.Synth;
using Xunit;

namespace DicomArchive.Server.Tests;

/// <summary>The DicomTestKit tools must produce input the server accepts.</summary>
public class TestKitInteropTests
{
    [Fact]
    public void Toolkit_orm_is_read_by_the_server()
    {
        var rng = new Random(1);
        var patient = FakeIdentities.NewPatient(rng, issuer: "DTK");
        var study = FakeIdentities.NewStudy(rng, new DateOnly(2026, 12, 1), "MG SCREENING BILATERAL W TOMO", "MGSCRDBT");
        var text = OrderSender.BuildOrm(patient, study, "MG", new DateTime(2026, 12, 1, 9, 30, 0));

        var batch = OrderMessageReader.Read(Hl7Message.Parse(text), new Hl7Options { TimeZone = TimeZoneInfo.Utc });

        Assert.Equal(patient.PatientId, batch.Patient.Mrn);
        Assert.Equal("DTK", batch.Patient.Issuer);
        Assert.Equal(patient.DicomName, batch.Patient.Name);
        Assert.Equal(patient.BirthDate, batch.Patient.BirthDate);
        var order = Assert.Single(batch.Orders);
        Assert.Equal("NW", order.Control);
        Assert.Equal(study.Accession, order.Accession);
        Assert.Equal("MGSCRDBT", order.ProcedureCode);
        Assert.Equal("MG SCREENING BILATERAL W TOMO", order.ProcedureDescription);
        Assert.Equal("MG", order.DiagnosticSection);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero), order.ScheduledAt);
        Assert.Equal(study.ReferringPhysician, order.OrderingProvider);
    }
}
