using DicomArchive.Server.Services.Hl7;
using Xunit;

namespace DicomArchive.Server.Tests;

public class OrderMessageReaderTests
{
    private static readonly Hl7Options Options = new()
    {
        IssuerMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["HOSPA"] = "SITE_A" },
        DefaultIssuer = "SITE_DEFAULT",
        TimeZone = TimeZoneInfo.Utc,
    };

    private static OrderBatch Read(string text, Hl7Options? o = null) =>
        OrderMessageReader.Read(Hl7Message.Parse(text), o ?? Options);

    private const string Msh = "MSH|^~\\&|RIS|HOSPA|ARCHIVE|ARCHIVE|20261128093000||ORM^O01|M1|P|2.3.1\r";

    [Fact]
    public void Orm_O01_patient_and_order()
    {
        var b = Read(Msh +
            "PID|1||999-99-9999^^^SSA^SS~12345^^^HOSPA^MR||DOE^JANE^Q||19650412|f\r" +
            "ORC|NW|PL1|FL2||SC||^^^20261201083000||20261128092900|||77^SMITH^JOHN\r" +
            "OBR|1|PL1|FL2|MAMSCR^SCREENING MAMMO BILATERAL||||||||||||||ACC555||||||MG\r");

        Assert.Equal("12345", b.Patient.Mrn);                 // the MR repetition, not the SSN
        Assert.Equal("SITE_A", b.Patient.Issuer);             // HOSPA mapped to the DICOM issuer
        Assert.Equal("HOSPA", b.Patient.AssigningAuthority);
        Assert.Equal("DOE^JANE", b.Patient.Name);
        Assert.Equal(new DateOnly(1965, 4, 12), b.Patient.BirthDate);
        Assert.Equal("F", b.Patient.Sex);

        var o = Assert.Single(b.Orders);
        Assert.Equal("NW", o.Control);
        Assert.Equal("SC", o.OrderStatus);
        Assert.Equal("ACC555", o.Accession);                  // OBR-18 (no IPC in ORM)
        Assert.Equal("ACC555", o.Key);
        Assert.Equal("PL1", o.PlacerNumber);
        Assert.Equal("FL2", o.FillerNumber);
        Assert.Equal("MAMSCR", o.ProcedureCode);
        Assert.Equal("SCREENING MAMMO BILATERAL", o.ProcedureDescription);
        Assert.Equal("MG", o.DiagnosticSection);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero), o.ScheduledAt);  // ORC-7.4
        Assert.Equal("SMITH^JOHN", o.OrderingProvider);
    }

    [Fact]
    public void Omi_O23_uses_IPC_and_TQ1()
    {
        var b = Read(Msh.Replace("ORM^O01", "OMI^O23") +
            "PID|1||555^^^OTHERHOSP^MR||ROE^ANN||19700101|F\r" +
            "ORC|NW|PL9|FL9\r" +
            "TQ1|1||||||20261205140000-0500\r" +
            "OBR|1|PL9|FL9|USBRL^US BREAST LEFT\r" +
            "IPC|ACC-IPC|RP1|1.2.840.999.1|SPS1|US\r");

        Assert.Equal("OTHERHOSP", b.Patient.Issuer);          // unmapped authority is used as-is
        var o = Assert.Single(b.Orders);
        Assert.Equal("ACC-IPC", o.Accession);                 // IPC-1 wins over everything
        Assert.Equal("US", o.ModalityHint);
        Assert.Equal("1.2.840.999.1", o.StudyUid);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 14, 0, 0, TimeSpan.FromHours(-5)), o.ScheduledAt);
    }

    [Fact]
    public void Default_issuer_when_PID3_has_no_authority()
    {
        var b = Read(Msh + "PID|1||4711||X^Y\rORC|NW|P1\rOBR|1|P1||C1^Desc\r");
        Assert.Equal("SITE_DEFAULT", b.Patient.Issuer);
        Assert.Equal("P1", Assert.Single(b.Orders).Key);      // no accession/filler: placer number
    }

    [Fact]
    public void Multiple_order_groups_and_OBR_without_ORC()
    {
        var b = Read(Msh + "PID|1||1^^^HOSPA^MR\r" +
                     "ORC|NW|P1\rOBR|1|P1||A^Mammo||||||||||||||ACC1\r" +
                     "OBR|2|P2||B^US Breast||||||||||||||ACC2\r" +
                     "ORC|CA|P3\rOBR|3|P3||C^CT||||||||||||||ACC3\r");
        Assert.Equal(["ACC1", "ACC2", "ACC3"], b.Orders.Select(o => o.Accession).ToArray());
        Assert.Equal("CA", b.Orders[2].Control);
    }

    [Fact]
    public void Accession_field_precedence_is_configurable()
    {
        var text = Msh + "PID|1||1^^^HOSPA^MR\rORC|NW|P1|F1\rOBR|1|P1|F1|A^Mammo||||||||||||||OBR18|OBR19\r";
        Assert.Equal("OBR18", Assert.Single(Read(text).Orders).Accession);
        var o = Options with { AccessionFields = ["OBR-19"] };
        Assert.Equal("OBR19", Assert.Single(Read(text, o).Orders).Accession);
        o = Options with { AccessionFields = ["OBR-20"] };
        Assert.Equal("F1", Assert.Single(Read(text, o).Orders).Key);   // falls back to filler
    }

    [Fact]
    public void Scheduled_time_fallbacks()
    {
        var o = Assert.Single(Read(Msh + "PID|1||1^^^HOSPA^MR\rORC|NW|P1\rOBR|1|P1||A^B|||20261210090000\r").Orders);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero), o.ScheduledAt);    // OBR-7
        var none = Assert.Single(Read(Msh + "PID|1||1^^^HOSPA^MR\rORC|NW|P1\rOBR|1|P1||A^B\r").Orders);
        Assert.Null(none.ScheduledAt);
    }

    [Theory]
    [InlineData("ORC|NW|P1\rOBR|1|P1||A^B\r", "no PID")]
    [InlineData("PID|1||\rORC|NW|P1\rOBR|1|P1||A^B\r", "PID-3")]
    [InlineData("PID|1||1^^^HOSPA^MR\r", "no ORC/OBR")]
    public void Unusable_orders_raise_format_errors(string body, string expected)
    {
        var ex = Assert.Throws<Hl7FormatException>(() => Read(Msh + body));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Supported_message_types()
    {
        Assert.True(OrderMessageReader.IsSupported(Hl7Message.Parse(Msh)));
        Assert.False(OrderMessageReader.IsSupported(Hl7Message.Parse(Msh.Replace("ORM^O01", "ADT^A08"))));
    }
}
