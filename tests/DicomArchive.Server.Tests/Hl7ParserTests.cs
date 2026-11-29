using DicomArchive.Server.Services.Hl7;
using Xunit;

namespace DicomArchive.Server.Tests;

public class Hl7ParserTests
{
    private const string Orm =
        "MSH|^~\\&|RIS|HOSPA|ARCHIVE|ARCHIVE|20261128093000||ORM^O01^ORM_O01|MSG0001|P|2.3.1\r" +
        "PID|1||12345^^^HOSPA^MR~999-99-9999^^^SSA^SS||DOE^JANE^Q||19650412|F\r" +
        "ORC|NW|PL1001|FL2002||SC||^^^20261201083000||20261128092900|||1234^SMITH^JOHN\r" +
        "OBR|1|PL1001|FL2002|MAMSCR^SCREENING MAMMO BILATERAL^L||||||||||||1234^SMITH^JOHN||ACC555||||||MG\r";

    [Fact]
    public void Parses_header_fields_with_MSH_numbering()
    {
        var m = Hl7Message.Parse(Orm);
        Assert.Equal("ORM", m.MessageType);
        Assert.Equal("O01", m.TriggerEvent);
        Assert.Equal("MSG0001", m.ControlId);
        Assert.Equal("2.3.1", m.Version);
        Assert.Equal("RIS", m.SendingApplication);
        Assert.Equal("HOSPA", m.SendingFacility);
        Assert.Equal("|", m.Get("MSH-1"));
        Assert.Equal("^~\\&", m.Get("MSH-2"));
    }

    [Fact]
    public void Reads_components_repetitions_and_paths()
    {
        var m = Hl7Message.Parse(Orm);
        Assert.Equal("12345", m.Get("PID-3"));
        Assert.Equal("HOSPA", m.Get("PID-3.4"));
        Assert.Equal("MR", m.Get("PID-3[1].5"));
        Assert.Equal("999-99-9999", m.Get("PID-3[2]"));
        Assert.Equal("SS", m.Get("PID-3[2].5"));
        Assert.Null(m.Get("PID-3[3]"));
        Assert.Equal("JANE", m.Get("PID-5.2"));
        Assert.Equal("SCREENING MAMMO BILATERAL", m.Get("OBR-4.2"));
        Assert.Equal("ACC555", m.Get("OBR-18"));
        Assert.Equal("MG", m.Get("OBR-24"));
        Assert.Equal("20261201083000", m.Get("ORC-7.4"));
        Assert.Null(m.Get("OBR-99"));
        Assert.Null(m.Get("ZZZ-1"));
        Assert.Equal(2, m["PID"]!.Field(3).Repetitions.Count);
    }

    [Fact]
    public void Reads_sub_components()
    {
        var m = Hl7Message.Parse("MSH|^~\\&|A|B|C|D|20260101||ORM^O01|1|P|2.5\rPID|||123^^^HOSP&1.2.3.4&ISO^MR\r");
        Assert.Equal("HOSP", m.Get("PID-3.4.1"));
        Assert.Equal("1.2.3.4", m.Get("PID-3.4.2"));
        Assert.Equal("ISO", m.Get("PID-3.4.3"));
    }

    [Fact]
    public void Uses_the_delimiters_declared_in_MSH()
    {
        var m = Hl7Message.Parse("MSH*:!$%*APP*FAC*X*Y*2026**ORM:O01*42*P*2.5\rPID*1**777:::H1:MR!888:::H2:MR\r");
        Assert.Equal('*', m.Encoding.Field);
        Assert.Equal("ORM", m.MessageType);
        Assert.Equal("777", m.Get("PID-3"));
        Assert.Equal("H2", m.Get("PID-3[2].4"));
    }

    [Theory]
    [InlineData("A\\F\\B", "A|B")]
    [InlineData("A\\S\\B\\T\\C", "A^B&C")]
    [InlineData("A\\R\\B\\E\\C", "A~B\\C")]
    [InlineData("line1\\.br\\line2", "line1\nline2")]
    [InlineData("caf\\XE9\\", "café")]
    [InlineData("\\H\\bold\\N\\", "bold")]
    [InlineData("unterminated\\F", "unterminated\\F")]
    public void Decodes_escape_sequences(string raw, string expected)
    {
        var m = Hl7Message.Parse($"MSH|^~\\&|A|B|C|D|2026||ORM^O01|1|P|2.5\rNTE|1||{raw}\r");
        Assert.Equal(expected, m.Get("NTE-3"));
    }

    [Fact]
    public void Escape_round_trip()
    {
        var e = Hl7Encoding.Default;
        const string text = "a|b^c&d~e\\f";
        Assert.Equal(text, Hl7Escape.Decode(Hl7Escape.Encode(text, e), e));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void Accepts_any_segment_terminator(string terminator)
    {
        var m = Hl7Message.Parse(Orm.Replace("\r", terminator));
        Assert.Equal(4, m.Segments.Count);
        Assert.Equal("ACC555", m.Get("OBR-18"));
    }

    [Fact]
    public void Strips_MLLP_framing_and_whitespace()
    {
        var m = Hl7Message.Parse("\v" + Orm + "\x1c\r");
        Assert.Equal("MSG0001", m.ControlId);
    }

    [Fact]
    public void Explicit_null_reads_as_null()
    {
        var m = Hl7Message.Parse("MSH|^~\\&|A|B|C|D|2026||ORM^O01|1|P|2.5\rPID|1||\"\"\r");
        Assert.True(m["PID"]!.Field(3).IsExplicitNull);
        Assert.Null(m.Get("PID-3"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("PID|1||123")]
    [InlineData("MSH")]
    [InlineData("MSH|^~\\&|A\rpid|lowercase")]
    [InlineData("MSH|^~\\&|A\rPIDX|bad id")]
    public void Rejects_malformed_messages(string text)
    {
        Assert.Throws<Hl7FormatException>(() => Hl7Message.Parse(text));
    }

    [Fact]
    public void Multiple_segments_of_the_same_type()
    {
        var m = Hl7Message.Parse(Orm + "ORC|NW|PL1002\rOBR|2|PL1002||USBR^US BREAST\r");
        Assert.Equal(2, m.All("OBR").Count());
        Assert.Equal("USBR", m.All("OBR").Last()[4]);
    }

    [Fact]
    public void Parses_dates_and_times()
    {
        var utc = TimeZoneInfo.Utc;
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero), Hl7DateTime.Parse("20261201083000", utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.FromHours(-5)), Hl7DateTime.Parse("202612010830-0500", utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), Hl7DateTime.Parse("20261201", utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 30, 15, 500, TimeSpan.FromHours(1)), Hl7DateTime.Parse("20261201083015.5+0100", utc));
        Assert.Equal(new DateOnly(1965, 4, 12), Hl7DateTime.ParseDate("19650412"));
        Assert.Null(Hl7DateTime.Parse("2026131", utc));       // odd length
        Assert.Null(Hl7DateTime.Parse("20261301", utc));      // month 13
        Assert.Null(Hl7DateTime.Parse("", utc));
        Assert.Null(Hl7DateTime.Parse("20261201+05", utc));   // bad offset
    }

    [Fact]
    public void Dates_without_offset_use_the_configured_zone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(-6), "test", "test");
        Assert.Equal(TimeSpan.FromHours(-6), Hl7DateTime.Parse("202612010830", zone)!.Value.Offset);
    }

    [Fact]
    public void Builds_acknowledgements()
    {
        var m = Hl7Message.Parse(Orm);
        var ack = Hl7Message.Parse(Hl7Ack.Build(m, "AA"));
        Assert.Equal("ACK", ack.MessageType);
        Assert.Equal("O01", ack.TriggerEvent);
        Assert.Equal("AA", ack.Get("MSA-1"));
        Assert.Equal("MSG0001", ack.Get("MSA-2"));
        Assert.Equal("RIS", ack.Get("MSH-5"));
        Assert.Equal("2.3.1", ack.Version);
        Assert.Null(ack["ERR"]);

        var err = Hl7Message.Parse(Hl7Ack.Build(m, "AE", "Missing PID|segment"));
        Assert.Equal("AE", err.Get("MSA-1"));
        Assert.Equal("Missing PID|segment", err.Get("MSA-3"));
        Assert.NotNull(err["ERR"]);

        var noIncoming = Hl7Message.Parse(Hl7Ack.Build(null, "AE", "unparseable"));
        Assert.Equal("AE", noIncoming.Get("MSA-1"));
    }
}
