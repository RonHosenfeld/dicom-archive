using DicomArchive.Server.Services.QueryRetrieve;
using FellowOakDicom;
using Xunit;

namespace DicomArchive.Server.Tests;

public class QueryRetrieveTests
{
    [Theory]
    [InlineData("", null, null)]
    [InlineData("*", null, null)]
    [InlineData("SMITH", "SMITH", false)]
    [InlineData("SM*TH?", "SM%TH_", true)]
    [InlineData("50%_off*", @"50\%\_off%", true)]
    public void Text_patterns(string input, string? pattern, bool? like)
    {
        var m = QrMatch.Text(input);
        if (pattern is null) { Assert.Null(m); return; }
        Assert.Equal(like, m!.Value.Like);
        Assert.Equal(pattern, m.Value.Pattern);
        Assert.Equal(input, m.Value.Exact);
    }

    [Fact]
    public void Date_ranges()
    {
        Assert.Null(QrMatch.DateRange(""));
        Assert.Equal((new DateOnly(2024, 5, 1), new DateOnly(2024, 5, 1)), QrMatch.DateRange("20240501"));
        Assert.Equal((new DateOnly(2024, 1, 1), (DateOnly?)null), QrMatch.DateRange("20240101-"));
        Assert.Equal(((DateOnly?)null, new DateOnly(2024, 12, 31)), QrMatch.DateRange("-20241231"));
        Assert.Equal((new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)), QrMatch.DateRange("20240101-20241231"));
        Assert.Throws<FormatException>(() => QrMatch.DateRange("2024-01"));
    }

    [Fact]
    public void Lists_and_levels()
    {
        Assert.Equal(["1.2", "1.3"], QrMatch.List(@"1.2\1.3")!);
        Assert.Null(QrMatch.List(""));
        Assert.Equal(QrLevel.Image, QrMatch.ParseLevel("image"));
        Assert.Null(QrMatch.ParseLevel("FOO"));
    }

    [Fact]
    public void Response_contains_requested_keys_only_plus_unique_keys()
    {
        var request = new DicomDataset
        {
            { DicomTag.QueryRetrieveLevel, "STUDY" },
            { DicomTag.PatientName, "" },
            { DicomTag.StudyDescription, "" },
            { DicomTag.ModalitiesInStudy, "" },
        };
        var values = new Dictionary<DicomTag, string?>
        {
            [DicomTag.PatientID] = "P1",
            [DicomTag.StudyInstanceUID] = "1.2.3",
            [DicomTag.PatientName] = "Doe^Jane",
            [DicomTag.ModalitiesInStudy] = @"MG\US",
            [DicomTag.AccessionNumber] = "NOT_REQUESTED",
        };
        var r = ArchiveQueryService.Respond(request, values, QrLevel.Study);
        Assert.Equal("STUDY", r.GetString(DicomTag.QueryRetrieveLevel));
        Assert.Equal("Doe^Jane", r.GetString(DicomTag.PatientName));
        Assert.Equal(["MG", "US"], r.GetValues<string>(DicomTag.ModalitiesInStudy));
        Assert.True(r.Contains(DicomTag.StudyDescription));          // requested but unknown -> present, empty
        Assert.Equal("", r.GetSingleValueOrDefault(DicomTag.StudyDescription, ""));
        Assert.Equal("1.2.3", r.GetString(DicomTag.StudyInstanceUID)); // unique keys always returned
        Assert.Equal("P1", r.GetString(DicomTag.PatientID));
        Assert.False(r.Contains(DicomTag.AccessionNumber));           // not requested
    }
}
