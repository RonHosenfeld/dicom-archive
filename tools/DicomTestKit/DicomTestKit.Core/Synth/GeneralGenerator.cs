using FellowOakDicom;

namespace DicomTestKit.Synth;

/// <summary>CT, MR, CR, DX and breast US exams with anatomic phantoms and realistic sizes.</summary>
public static class GeneralGenerator
{
    public const string CtImage = "1.2.840.10008.5.1.4.1.1.2";
    public const string MrImage = "1.2.840.10008.5.1.4.1.1.4";
    public const string CrImage = "1.2.840.10008.5.1.4.1.1.1";
    public const string DxPresentation = "1.2.840.10008.5.1.4.1.1.1.1";
    public const string UsImage = "1.2.840.10008.5.1.4.1.1.6.1";

    public static IEnumerable<GeneratedInstance> Generate(PatientIdentity p, StudyInfo s, ExamOptions o) => o.Type switch
    {
        ExamType.CtChest => Ct(p, s, o),
        ExamType.MrBrain => Mr(p, s, o),
        ExamType.CrChest or ExamType.DxChest => Radiograph(p, s, o),
        ExamType.UsBreast => Us(p, s, o),
        _ => throw new ArgumentException($"{o.Type} is not handled by GeneralGenerator"),
    };

    private static string Uid(StudyInfo s, params object[] parts) => Uids.Derived(string.Join("|", parts), s.StudyUid);

    private static (int Rows, int Cols) Size(ExamOptions o, int rows, int cols) =>
        o.SizeOverride is { } z ? (z.Height, z.Width) : (o.ScaleDim(rows), o.ScaleDim(cols));

    private static ushort[] Pattern(ExamOptions o, int rows, int cols, int maxVal, int seed) => o.Pattern switch
    {
        PixelPattern.Smpte => TestPatterns.Smpte(rows, cols, maxVal),
        PixelPattern.Gradient => TestPatterns.Gradient(rows, cols, maxVal),
        _ => TestPatterns.Random(rows, cols, maxVal, seed),
    };

    private static DicomDataset Base(PatientIdentity p, StudyInfo s, VendorProfile v, string sopClass, string sopUid,
        string modality, string seriesUid, int seriesNo, string seriesDesc, int instanceNo, TimeOnly time)
    {
        var ds = DicomBuild.NewInstance(sopClass, sopUid, DateTime.Now);
        DicomBuild.Patient(ds, p, s.Date);
        DicomBuild.Study(ds, s);
        DicomBuild.Series(ds, s, modality, seriesUid, seriesNo, seriesDesc, time);
        DicomBuild.Equipment(ds, v);
        ds.AddOrUpdate(DicomTag.InstanceNumber, instanceNo);
        ds.AddOrUpdate(DicomTag.BurnedInAnnotation, "NO");
        return ds;
    }

    // ── CT chest: one axial series, 1.25 mm ──────────────────────────────────

    private static IEnumerable<GeneratedInstance> Ct(PatientIdentity p, StudyInfo s, ExamOptions o)
    {
        var v = VendorProfile.For(Vendor.Generic);
        var (rows, cols) = Size(o, 512, 512);
        int slices = o.SlicesOverride ?? o.ScaleCount(250, 20);
        double thick = 1.25, spacing = 350.0 / cols;
        var series = Uid(s, "ct", "series");
        var frameOfRef = Uid(s, "ct", "for");
        var seed = Noise.Seed(p.Seed, "ct");
        var time = s.Time.AddMinutes(2);
        for (int i = 0; i < slices; i++)
        {
            int idx = i;
            var ds = Base(p, s, v, CtImage, Uid(s, "ct", i), "CT", series, 2, "AXIAL 1.25mm", i + 1, time);
            ds.AddOrUpdate(DicomTag.ImageType, "ORIGINAL", "PRIMARY", "AXIAL");
            ds.AddOrUpdate(DicomTag.BodyPartExamined, "CHEST");
            ds.AddOrUpdate(DicomTag.PatientPosition, "HFS");
            ds.AddOrUpdate(DicomTag.KVP, "120");
            ds.AddOrUpdate(DicomTag.SliceThickness, DicomBuild.Ds(thick));
            ds.AddOrUpdate(DicomTag.FrameOfReferenceUID, frameOfRef);
            ds.AddOrUpdate(DicomTag.PositionReferenceIndicator, "");
            ds.AddOrUpdate(DicomTag.ImageOrientationPatient, 1m, 0m, 0m, 0m, 1m, 0m);
            double z = -i * thick;
            ds.AddOrUpdate(DicomTag.ImagePositionPatient, (decimal)(-175.0), (decimal)(-175.0), (decimal)z);
            ds.AddOrUpdate(DicomTag.SliceLocation, DicomBuild.Ds(z));
            ds.AddOrUpdate(DicomTag.PixelSpacing, (decimal)Math.Round(spacing, 4), (decimal)Math.Round(spacing, 4));
            ds.AddOrUpdate(DicomTag.RescaleIntercept, "-1024");
            ds.AddOrUpdate(DicomTag.RescaleSlope, "1");
            ds.AddOrUpdate(DicomTag.RescaleType, "HU");
            DicomBuild.Window(ds, 40, 400);
            DicomBuild.Pixels(ds, rows, cols, 16, 12, 1, new LazyFrameBuffer(1, rows * cols * 2, _ =>
                LazyFrameBuffer.ToBytes(o.Pattern == PixelPattern.Phantom
                    ? BodyPhantom.CtChest(rows, cols, (float)idx / Math.Max(1, slices - 1), seed, idx)
                    : Pattern(o, rows, cols, 4095, seed + idx))));
            yield return new GeneratedInstance(DicomBuild.NewFile(ds), $"CT slice {i + 1}/{slices}");
        }
    }

    // ── MR brain: T1, T2, FLAIR axial series ─────────────────────────────────

    private static IEnumerable<GeneratedInstance> Mr(PatientIdentity p, StudyInfo s, ExamOptions o)
    {
        var v = VendorProfile.For(Vendor.Generic);
        var (rows, cols) = Size(o, 256, 256);
        int slices = o.SlicesOverride ?? o.ScaleCount(24, 6);
        double thick = 5.0, spacing = 230.0 / cols;
        var frameOfRef = Uid(s, "mr", "for");
        var seed = Noise.Seed(p.Seed, "mr");
        var seqs = new[]
        {
            (Name: "AX T1", Tr: 500.0, Te: 12.0, Invert: false, No: 3),
            (Name: "AX T2", Tr: 4000.0, Te: 100.0, Invert: true, No: 4),
            (Name: "AX FLAIR", Tr: 9000.0, Te: 120.0, Invert: false, No: 5),
        };
        const int maxVal = 4095;
        var time = s.Time;
        foreach (var q in seqs)
        {
            time = time.AddMinutes(4);
            var series = Uid(s, "mr", q.Name);
            for (int i = 0; i < slices; i++)
            {
                int idx = i; var seqDef = q;
                var ds = Base(p, s, v, MrImage, Uid(s, "mr", q.Name, i), "MR", series, q.No, q.Name, i + 1, time);
                ds.AddOrUpdate(DicomTag.ImageType, "ORIGINAL", "PRIMARY", "M", "ND");
                ds.AddOrUpdate(DicomTag.BodyPartExamined, "BRAIN");
                ds.AddOrUpdate(DicomTag.PatientPosition, "HFS");
                ds.AddOrUpdate(DicomTag.ScanningSequence, q.Name.Contains("FLAIR") ? "IR" : "SE");
                ds.AddOrUpdate(DicomTag.SequenceVariant, "NONE");
                ds.AddOrUpdate(DicomTag.ScanOptions, "");
                ds.AddOrUpdate(DicomTag.MRAcquisitionType, "2D");
                ds.AddOrUpdate(DicomTag.RepetitionTime, DicomBuild.Ds(q.Tr));
                ds.AddOrUpdate(DicomTag.EchoTime, DicomBuild.Ds(q.Te));
                ds.AddOrUpdate(DicomTag.EchoTrainLength, 1);
                ds.AddOrUpdate(DicomTag.MagneticFieldStrength, "1.5");
                ds.AddOrUpdate(DicomTag.SliceThickness, DicomBuild.Ds(thick));
                ds.AddOrUpdate(DicomTag.FrameOfReferenceUID, frameOfRef);
                ds.AddOrUpdate(DicomTag.PositionReferenceIndicator, "");
                ds.AddOrUpdate(DicomTag.ImageOrientationPatient, 1m, 0m, 0m, 0m, 1m, 0m);
                ds.AddOrUpdate(DicomTag.ImagePositionPatient, (decimal)(-115.0), (decimal)(-115.0), (decimal)(i * thick));
                ds.AddOrUpdate(DicomTag.SliceLocation, DicomBuild.Ds(i * thick));
                ds.AddOrUpdate(DicomTag.PixelSpacing, (decimal)Math.Round(spacing, 4), (decimal)Math.Round(spacing, 4));
                DicomBuild.Window(ds, maxVal * 0.45, maxVal * 0.9);
                DicomBuild.Pixels(ds, rows, cols, 16, 12, 1, new LazyFrameBuffer(1, rows * cols * 2, _ =>
                {
                    if (o.Pattern != PixelPattern.Phantom) return LazyFrameBuffer.ToBytes(Pattern(o, rows, cols, maxVal, seed + idx));
                    var px = BodyPhantom.MrBrain(rows, cols, (float)idx / Math.Max(1, slices - 1), seed, idx, maxVal);
                    if (seqDef.Invert)
                        for (int k = 0; k < px.Length; k++)
                            if (px[k] > maxVal * 0.05) px[k] = (ushort)Math.Clamp(maxVal * 0.95 - px[k], 0, maxVal);
                    return LazyFrameBuffer.ToBytes(px);
                }));
                yield return new GeneratedInstance(DicomBuild.NewFile(ds), $"MR {q.Name} {i + 1}/{slices}");
            }
        }
    }

    // ── CR / DX chest: PA + lateral ──────────────────────────────────────────

    private static IEnumerable<GeneratedInstance> Radiograph(PatientIdentity p, StudyInfo s, ExamOptions o)
    {
        bool dx = o.Type == ExamType.DxChest;
        var v = VendorProfile.For(Vendor.Generic);
        var (rows, cols) = dx ? Size(o, 3072, 2560) : Size(o, 2500, 2048);
        double spacing = (dx ? 0.139 : 0.168) * (dx ? 2560.0 : 2048.0) / cols;
        const int bits = 12, maxVal = 4095;
        var seed = Noise.Seed(p.Seed, "chest");
        var views = new[] { (Pos: "PA", No: 1), (Pos: "LL", No: 2) };
        var time = s.Time;
        foreach (var view in views)
        {
            time = time.AddMinutes(1);
            var vw = view;
            var ds = Base(p, s, v, dx ? DxPresentation : CrImage, Uid(s, "xr", view.Pos),
                dx ? "DX" : "CR", Uid(s, "xr", view.Pos, "series"), view.No, $"CHEST {view.Pos}", 1, time);
            ds.AddOrUpdate(DicomTag.ImageType, "ORIGINAL", "PRIMARY");
            ds.AddOrUpdate(DicomTag.BodyPartExamined, "CHEST");
            ds.AddOrUpdate(DicomTag.ViewPosition, view.Pos);
            ds.AddOrUpdate(DicomTag.PatientOrientation, view.Pos == "PA" ? "R" : "A", "F");
            ds.AddOrUpdate(DicomTag.KVP, view.Pos == "PA" ? "120" : "125");
            ds.AddOrUpdate(DicomTag.ImagerPixelSpacing, (decimal)Math.Round(spacing, 4), (decimal)Math.Round(spacing, 4));
            ds.AddOrUpdate(DicomTag.PixelSpacing, (decimal)Math.Round(spacing, 4), (decimal)Math.Round(spacing, 4));
            ds.AddOrUpdate(DicomTag.DistanceSourceToDetector, "1800");
            if (dx)
            {
                ds.AddOrUpdate(DicomTag.PresentationIntentType, "FOR PRESENTATION");
                ds.AddOrUpdate(DicomTag.DetectorType, "SCINTILLATOR");
                ds.AddOrUpdate(DicomTag.PixelIntensityRelationship, "LOG");
                ds.AddOrUpdate(DicomTag.PixelIntensityRelationshipSign, (short)1);
                ds.AddOrUpdate(DicomTag.PresentationLUTShape, "IDENTITY");
                ds.AddOrUpdate(DicomTag.RescaleIntercept, "0");
                ds.AddOrUpdate(DicomTag.RescaleSlope, "1");
                ds.AddOrUpdate(DicomTag.RescaleType, "US");
            }
            DicomBuild.Window(ds, maxVal * 0.5, maxVal * 0.85);
            DicomBuild.Pixels(ds, rows, cols, 16, bits, 1, new LazyFrameBuffer(1, rows * cols * 2, _ =>
                LazyFrameBuffer.ToBytes(o.Pattern == PixelPattern.Phantom
                    ? BodyPhantom.ChestRadiograph(rows, cols, seed + vw.No, maxVal)
                    : Pattern(o, rows, cols, maxVal, seed + vw.No))));
            yield return new GeneratedInstance(DicomBuild.NewFile(ds), $"Chest {view.Pos}");
        }
    }

    // ── Breast ultrasound: a handful of 8-bit frames ─────────────────────────

    private static IEnumerable<GeneratedInstance> Us(PatientIdentity p, StudyInfo s, ExamOptions o)
    {
        var v = VendorProfile.For(Vendor.Generic);
        var (rows, cols) = Size(o, 600, 800);
        int images = o.SlicesOverride ?? o.ScaleCount(8, 3);
        char side = o.DiagnosticSide ?? BreastAnatomy.WorkupSide(p.Seed);
        var series = Uid(s, "us", "series");
        var seed = Noise.Seed(p.Seed, "us", side);
        var time = s.Time;
        for (int i = 0; i < images; i++)
        {
            int idx = i;
            time = time.Add(TimeSpan.FromSeconds(40));
            var ds = Base(p, s, v, UsImage, Uid(s, "us", i), "US", series, 1, $"{side} BREAST", i + 1, time);
            ds.AddOrUpdate(DicomTag.ImageType, "ORIGINAL", "PRIMARY", "SMALL PART");
            ds.AddOrUpdate(DicomTag.BodyPartExamined, "BREAST");
            ds.AddOrUpdate(DicomTag.Laterality, side.ToString());
            ds.AddOrUpdate(DicomTag.ImageLaterality, side.ToString());
            ds.AddOrUpdate(DicomTag.ImageComments, $"{side} {(i % 2 == 0 ? "RAD" : "ARAD")} {1 + i % 12}:00 3CMFN");
            DicomBuild.Pixels(ds, rows, cols, 8, 8, 1, new LazyFrameBuffer(1, rows * cols, _ =>
                o.Pattern == PixelPattern.Phantom
                    ? BodyPhantom.BreastUltrasound(rows, cols, seed, idx)
                    : Array.ConvertAll(Pattern(o, rows, cols, 255, seed + idx), x => (byte)x)));
            yield return new GeneratedInstance(DicomBuild.NewFile(ds), $"US {side} image {i + 1}/{images}");
        }
    }
}

/// <summary>Entry point for generating any exam type.</summary>
public static class ExamGenerator
{
    public static StudyInfo NewStudy(Random rng, DateOnly date, ExamOptions o) =>
        FakeIdentities.NewStudy(rng, date, ExamOptions.Describe(o.Type), ExamOptions.ProcedureCode(o.Type));

    public static IEnumerable<GeneratedInstance> Generate(PatientIdentity p, StudyInfo s, ExamOptions o) =>
        ExamOptions.Modality(o.Type) == "MG"
            ? MammoGenerator.Generate(p, s, o)
            : GeneralGenerator.Generate(p, s, o);
}
