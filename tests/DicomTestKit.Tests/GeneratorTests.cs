using DicomTestKit.Anon;
using DicomTestKit.QueryRetrieve;
using DicomTestKit.Synth;
using FellowOakDicom;

namespace DicomTestKit.Tests;

public class GeneratorTests
{
    private static List<DicomFile> Gen(ExamOptions o, int seed = 1)
    {
        var rng = new Random(seed);
        var p = FakeIdentities.NewPatient(rng);
        var s = ExamGenerator.NewStudy(rng, new DateOnly(2025, 3, 4), o);
        return ExamGenerator.Generate(p, s, o).Select(g => g.File).ToList();
    }

    private static void AssertPixelsConsistent(DicomDataset ds)
    {
        int frames = ds.GetSingleValueOrDefault(DicomTag.NumberOfFrames, 1);
        int rows = ds.GetSingleValue<int>(DicomTag.Rows), cols = ds.GetSingleValue<int>(DicomTag.Columns);
        int bytesPerPixel = ds.GetSingleValue<int>(DicomTag.BitsAllocated) / 8;
        long expected = (long)frames * rows * cols * bytesPerPixel;
        Assert.Equal(expected + (expected & 1), ds.GetDicomItem<DicomElement>(DicomTag.PixelData).Buffer.Size);
    }

    [Theory]
    [InlineData(ExamType.MgScreening2D, 4)]
    [InlineData(ExamType.MgScreeningDbt, 12)]
    [InlineData(ExamType.MgDiagnostic, 5)]
    [InlineData(ExamType.CrChest, 2)]
    [InlineData(ExamType.DxChest, 2)]
    [InlineData(ExamType.UsBreast, 3)]
    [InlineData(ExamType.CtChest, 20)]
    [InlineData(ExamType.MrBrain, 18)]
    public void Generates_expected_instances_with_required_attributes(ExamType type, int expected)
    {
        var files = Gen(new ExamOptions { Type = type, Scale = Scale.Tiny });
        Assert.Equal(expected, files.Count);
        Assert.Single(files.Select(f => f.Dataset.GetString(DicomTag.StudyInstanceUID)).Distinct());
        Assert.Equal(files.Count, files.Select(f => f.Dataset.GetString(DicomTag.SOPInstanceUID)).Distinct().Count());
        foreach (var f in files)
        {
            var ds = f.Dataset;
            foreach (var tag in new[] { DicomTag.SOPClassUID, DicomTag.PatientID, DicomTag.PatientName, DicomTag.StudyDate,
                         DicomTag.AccessionNumber, DicomTag.Modality, DicomTag.SeriesInstanceUID, DicomTag.Rows })
                Assert.False(string.IsNullOrEmpty(ds.GetString(tag)), $"{tag} missing on {ds.GetString(DicomTag.SeriesDescription)}");
            Assert.Equal(ExamOptions.Modality(type), ds.GetString(DicomTag.Modality));
            AssertPixelsConsistent(ds);
        }
    }

    [Fact]
    public void Dbt_has_consistent_functional_groups_and_mammo_tags()
    {
        var files = Gen(new ExamOptions { Type = ExamType.MgScreeningDbt, Scale = Scale.Tiny, Projections = true });
        Assert.Equal(16, files.Count);
        var tomo = files.Where(f => f.Dataset.GetString(DicomTag.SOPClassUID) == MammoGenerator.BreastTomo).ToList();
        Assert.Equal(4, tomo.Count);
        foreach (var t in tomo)
        {
            var ds = t.Dataset;
            int frames = ds.GetSingleValue<int>(DicomTag.NumberOfFrames);
            Assert.True(frames > 1);
            Assert.Equal(frames, ds.GetSequence(DicomTag.PerFrameFunctionalGroupsSequence).Items.Count);
            Assert.Single(ds.GetSequence(DicomTag.SharedFunctionalGroupsSequence).Items);
            Assert.Contains(ds.GetString(DicomTag.ImageLaterality), new[] { "L", "R" });
            Assert.Contains(ds.GetString(DicomTag.ViewPosition), new[] { "CC", "MLO" });
            Assert.Equal(ds.GetString(DicomTag.ImageLaterality), ds.GetString(DicomTag.Laterality));
        }
        Assert.Equal(4, files.Count(f => f.Dataset.GetString(DicomTag.SOPClassUID) == MammoGenerator.BreastProjectionPresentation));
        Assert.Equal(4, files.Count(f => f.Dataset.GetValues<string>(DicomTag.ImageType).Contains("GENERATED_2D")));
    }

    [Fact]
    public void Patient_orientation_matches_laterality_and_view()
    {
        var files = Gen(new ExamOptions { Type = ExamType.MgScreening2D, Scale = Scale.Tiny });
        var byView = files.ToDictionary(f => f.Dataset.GetString(DicomTag.ImageLaterality) + f.Dataset.GetString(DicomTag.ViewPosition),
            f => string.Join("\\", f.Dataset.GetValues<string>(DicomTag.PatientOrientation)));
        Assert.Equal("A\\R", byView["LCC"]);
        Assert.Equal("P\\L", byView["RCC"]);
        Assert.Equal("A\\FR", byView["LMLO"]);
        Assert.Equal("P\\FL", byView["RMLO"]);
    }

    [Fact]
    public void Hologic_private_tomo_carries_frames_in_private_sequence()
    {
        var files = Gen(new ExamOptions
        {
            Type = ExamType.MgScreeningDbt, Scale = Scale.Tiny, Vendor = Vendor.Hologic, HologicPrivateTomo = true,
        });
        var sc = files.Where(f => f.Dataset.GetString(DicomTag.SOPClassUID) == MammoGenerator.SecondaryCapture).ToList();
        Assert.Equal(4, sc.Count);
        var ds = sc[0].Dataset;
        Assert.Equal("HOLOGIC, Inc.", ds.GetString(DicomTag.Manufacturer));
        Assert.Contains("Tomosynthesis Reconstruction", ds.GetString(DicomTag.SeriesDescription));
        var seqTag = ds.GetPrivateTag(new DicomTag(0x7E01, 0x0010, MammoGenerator.HologicCreator));
        var items = ds.GetSequence(seqTag).Items;
        Assert.True(items.Count > 1);
        AssertPixelsConsistent(ds);
        Assert.Contains(files, f => f.Dataset.GetString(DicomTag.SeriesDescription).EndsWith("C-View"));
    }

    [Fact]
    public void Same_seed_same_output_and_same_patient_same_anatomy()
    {
        var a = Gen(new ExamOptions { Type = ExamType.MgScreening2D, Scale = Scale.Tiny }, seed: 9);
        var b = Gen(new ExamOptions { Type = ExamType.MgScreening2D, Scale = Scale.Tiny }, seed: 9);
        Assert.Equal(a.Select(f => f.Dataset.GetString(DicomTag.SOPInstanceUID)), b.Select(f => f.Dataset.GetString(DicomTag.SOPInstanceUID)));
        Assert.Equal(a[0].Dataset.GetDicomItem<DicomElement>(DicomTag.PixelData).Buffer.Data,
                     b[0].Dataset.GetDicomItem<DicomElement>(DicomTag.PixelData).Buffer.Data);

        var anatomy1 = BreastAnatomy.Create(1234, 'L');
        var anatomy2 = BreastAnatomy.Create(1234, 'L').ForExam(3, addNewFinding: false);
        Assert.Equal(anatomy1.Seed, anatomy2.Seed);
        Assert.Equal(anatomy1.Findings.Count, anatomy2.Findings.Count);
        Assert.Equal(anatomy1.Findings.Count + 1, anatomy1.ForExam(1, addNewFinding: true).Findings.Count);
    }

    [Fact]
    public void Reidentifier_remaps_consistently_and_removes_phi()
    {
        var files = Gen(new ExamOptions { Type = ExamType.MgScreening2D, Scale = Scale.Tiny });
        foreach (var f in files)
        {
            f.Dataset.AddOrUpdate(DicomTag.PatientAddress, "1 Real Street");
            f.Dataset.AddOrUpdate(DicomTag.OperatorsName, "Real^Operator");
            f.Dataset.Add(new DicomLongString(f.Dataset.GetPrivateTag(new DicomTag(0x0029, 0x0010, "ACME")), "secret"));
        }
        var origStudy = files[0].Dataset.GetString(DicomTag.StudyInstanceUID);
        var origPatient = files[0].Dataset.GetString(DicomTag.PatientID);
        var origSeries = files.Select(f => f.Dataset.GetString(DicomTag.SeriesInstanceUID)).ToList();

        var reid = new Reidentifier(new ReidentifyOptions { Salt = "x", FirstStudyDate = new DateOnly(2020, 1, 1) }, seed: 3);
        foreach (var f in files) reid.Apply(f);
        foreach (var f in files) f.Save(new MemoryStream());   // replaced elements must serialise (character set applied)

        var newStudies = files.Select(f => f.Dataset.GetString(DicomTag.StudyInstanceUID)).Distinct().ToList();
        Assert.Single(newStudies);
        Assert.NotEqual(origStudy, newStudies[0]);
        Assert.Single(files.Select(f => f.Dataset.GetString(DicomTag.PatientID)).Distinct());
        Assert.NotEqual(origPatient, files[0].Dataset.GetString(DicomTag.PatientID));
        Assert.Equal("20200101", files[0].Dataset.GetString(DicomTag.StudyDate));
        Assert.All(files, f =>
        {
            Assert.False(f.Dataset.Contains(DicomTag.PatientAddress));
            Assert.NotEqual("Real^Operator", f.Dataset.GetString(DicomTag.OperatorsName));
            Assert.DoesNotContain(f.Dataset, i => i.Tag.IsPrivate);
            Assert.Equal(f.Dataset.GetString(DicomTag.SOPInstanceUID), f.FileMetaInfo.MediaStorageSOPInstanceUID.UID);
            Assert.Equal(MammoGenerator.MgForPresentation, f.Dataset.GetString(DicomTag.SOPClassUID)); // class UIDs untouched
        });
        Assert.Equal(origSeries.Count, files.Select(f => f.Dataset.GetString(DicomTag.SeriesInstanceUID)).Distinct().Count());
        Assert.Equal(4, reid.PrivateElementsRemoved / 2);   // creator + element per file
    }

    [Theory]
    [InlineData("Smith^Jane", "smi*", "PN", true)]
    [InlineData("Smith^Jane", "Sm?th^Jane", "PN", true)]
    [InlineData("Smith^Jane", "Jones*", "PN", false)]
    [InlineData("20240115", "20240101-20240131", "DA", true)]
    [InlineData("20240215", "20240101-20240131", "DA", false)]
    [InlineData("20240215", "20240201-", "DA", true)]
    [InlineData("20240215", "-20240201", "DA", false)]
    [InlineData("1.2.3", "1.2.4\\1.2.3", "UI", true)]
    [InlineData("MG", "", "CS", true)]
    [InlineData("MG", "CT\\MG", "CS", true)]
    public void Query_matching(string value, string pattern, string vr, bool expected) =>
        Assert.Equal(expected, QueryMatcher.Matches(value, pattern, DicomVR.Parse(vr)));
}

public class IndexTests
{
    [Fact]
    public void Missing_optional_attributes_read_as_empty_and_find_still_works()
    {
        var ds = new DicomDataset
        {
            { DicomTag.PatientID, "P1" }, { DicomTag.StudyInstanceUID, "1.2" }, { DicomTag.SeriesInstanceUID, "1.2.3" },
            { DicomTag.SOPInstanceUID, "1.2.3.4" }, { DicomTag.Modality, "MG" },
        };
        var inst = new IndexedInstance
        {
            Seq = 1, ReceivedAt = DateTime.UtcNow, CallingAe = "X", Bytes = 1, Path = null,
            Header = InstanceIndex.ExtractHeader(ds),
        };
        Assert.Equal("", inst.Get(DicomTag.NumberOfFrames));
        var index = new InstanceIndex();
        index.Add(inst);
        var q = QrScu.DefaultKeys(QrLevel.Image);
        q.AddOrUpdate(DicomTag.StudyInstanceUID, "1.2");
        var r = Assert.Single(index.Find(q, QrLevel.Image));
        Assert.Equal("1.2.3.4", r.Str(DicomTag.SOPInstanceUID));
        Assert.Equal("", r.Str(DicomTag.NumberOfFrames));
        Assert.Equal("", new DicomDataset().Str(DicomTag.PatientName));
    }
}
