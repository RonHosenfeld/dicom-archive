using FellowOakDicom;
using FellowOakDicom.IO.Buffer;

namespace DicomTestKit.Synth;

/// <summary>
/// Generates mammography exams: FFDM, Breast Tomosynthesis (enhanced multi-frame), synthesized 2D,
/// tomo projections, and a Hologic-style flavor (vendor naming plus optional private Secondary Capture
/// tomo, as older Hologic software sends). The Hologic flavor approximates the real layout for routing
/// and viewer testing; it is not a byte-exact reproduction of any vendor's objects.
/// </summary>
public static class MammoGenerator
{
    public const string MgForPresentation = "1.2.840.10008.5.1.4.1.1.1.2";
    public const string MgForProcessing = "1.2.840.10008.5.1.4.1.1.1.2.1";
    public const string BreastTomo = "1.2.840.10008.5.1.4.1.1.13.1.3";
    public const string BreastProjectionPresentation = "1.2.840.10008.5.1.4.1.1.13.1.4";
    public const string BreastProjectionProcessing = "1.2.840.10008.5.1.4.1.1.13.1.5";
    public const string SecondaryCapture = "1.2.840.10008.5.1.4.1.1.7";
    public const string HologicCreator = "HOLOGIC, Inc.";

    private sealed record View(char Lat, string Pos, int Index);

    // Standard screening order.
    private static readonly View[] ScreeningViews =
        [new('R', "CC", 1), new('L', "CC", 2), new('R', "MLO", 3), new('L', "MLO", 4)];

    private enum TwoD { Ffdm, Synthesized, Spot, Magnification }

    // Full-scale geometry (Selenia Dimensions-like).
    private const int FfdmRows = 4096, FfdmCols = 3328;
    private const double FfdmSpacing = 0.065;
    private const int TomoRows = 2457, TomoCols = 1996;
    private const double TomoSpacing = 0.1;
    private const int ProjRows = 2048, ProjCols = 1664, ProjFrames = 15;
    private const double ProjSpacing = 0.14;

    public static IEnumerable<GeneratedInstance> Generate(PatientIdentity p, StudyInfo s, ExamOptions o)
    {
        var vendor = VendorProfile.For(o.Vendor);
        var newSide = BreastAnatomy.WorkupSide(p.Seed);
        BreastAnatomy Anatomy(char lat) =>
            BreastAnatomy.Create(p.Seed, lat).ForExam(o.ExamOrdinal, o.NewFinding && lat == newSide);

        var t = s.Time;
        TimeOnly Next() => t = t.AddMinutes(1);
        var ctx = new Ctx(p, s, o, vendor);

        switch (o.Type)
        {
            case ExamType.MgScreening2D:
                foreach (var v in ScreeningViews)
                    yield return TwoDImage(ctx, v, Anatomy(v.Lat), TwoD.Ffdm, Next());
                break;

            case ExamType.MgScreeningDbt:
                foreach (var v in ScreeningViews)
                {
                    var a = Anatomy(v.Lat);
                    var time = Next();
                    if (o.IncludeFfdm) yield return TwoDImage(ctx, v, a, TwoD.Ffdm, time);
                    yield return o.Vendor == Vendor.Hologic && o.HologicPrivateTomo
                        ? HologicPrivateTomo(ctx, v, a, time, projections: false)
                        : Tomo(ctx, v, a, time);
                    yield return TwoDImage(ctx, v, a, TwoD.Synthesized, time);
                    if (o.Projections)
                        yield return o.Vendor == Vendor.Hologic && o.HologicPrivateTomo
                            ? HologicPrivateTomo(ctx, v, a, time, projections: true)
                            : Projections(ctx, v, a, time);
                }
                break;

            case ExamType.MgDiagnostic:
            {
                var side = o.DiagnosticSide ?? newSide;
                var a = Anatomy(side);
                yield return TwoDImage(ctx, new View(side, "CC", 1), a, TwoD.Ffdm, Next());
                yield return TwoDImage(ctx, new View(side, "MLO", 2), a, TwoD.Ffdm, Next());
                yield return TwoDImage(ctx, new View(side, "ML", 3), a, TwoD.Ffdm, Next());
                yield return TwoDImage(ctx, new View(side, "CC", 5), a, TwoD.Spot, Next());
                yield return TwoDImage(ctx, new View(side, "CC", 6), a, TwoD.Magnification, Next());
                break;
            }

            default:
                throw new ArgumentException($"{o.Type} is not a mammography exam");
        }
    }

    private sealed record Ctx(PatientIdentity P, StudyInfo S, ExamOptions O, VendorProfile V)
    {
        public bool Hologic => O.Vendor == Vendor.Hologic;
        public string Uid(params object[] parts) => Uids.Derived(string.Join("|", parts), S.StudyUid);
        public int NoiseSeed(params object[] parts) => Noise.Seed(S.StudyUid, string.Join("|", parts));
    }

    // ── Common mammography attributes ────────────────────────────────────────

    private static string ViewName(View v) => $"{v.Lat} {v.Pos}";

    private static string PatientOrientation(View v) => (v.Lat, v.Pos) switch
    {
        ('L', "CC") => "A\\R",
        ('R', "CC") => "P\\L",
        ('L', _) => "A\\FR",
        _ => "P\\FL",
    };

    private static DicomDataset ViewCode(string pos, TwoD kind)
    {
        var item = pos switch
        {
            "CC" => DicomBuild.Code("R-10242", "SRT", "cranio-caudal"),
            "MLO" => DicomBuild.Code("R-10226", "SRT", "medio-lateral oblique"),
            "ML" => DicomBuild.Code("R-10224", "SRT", "medio-lateral"),
            _ => DicomBuild.Code("R-10242", "SRT", "cranio-caudal"),
        };
        var modifiers = new List<DicomDataset>();
        if (kind == TwoD.Spot) modifiers.Add(DicomBuild.Code("R-102D2", "SRT", "Spot Compression"));
        if (kind == TwoD.Magnification) modifiers.Add(DicomBuild.Code("R-10233", "SRT", "Magnification"));
        item.Add(new DicomSequence(DicomTag.ViewModifierCodeSequence, modifiers.ToArray()));
        return item;
    }

    private static void MammoAttributes(DicomDataset ds, Ctx c, View v, BreastAnatomy a, double spacing,
        TwoD kind = TwoD.Ffdm)
    {
        var rng = new Random(c.NoiseSeed(ViewName(v), "exposure"));
        ds.AddOrUpdate(DicomTag.BodyPartExamined, "BREAST");
        ds.AddOrUpdate(DicomTag.ImageLaterality, v.Lat.ToString());
        ds.AddOrUpdate(DicomTag.Laterality, v.Lat.ToString());       // series-level; indexed by the archive agent
        ds.AddOrUpdate(DicomTag.ViewPosition, v.Pos);
        ds.AddOrUpdate(new DicomSequence(DicomTag.ViewCodeSequence, ViewCode(v.Pos, kind)));
        ds.AddOrUpdate(DicomTag.PatientOrientation, PatientOrientation(v).Split('\\'));
        ds.AddOrUpdate(DicomTag.ImagerPixelSpacing, spacing, spacing);
        ds.AddOrUpdate(DicomTag.PixelSpacing, spacing, spacing);
        ds.AddOrUpdate(DicomTag.PositionerType, "MAMMOGRAPHIC");
        ds.AddOrUpdate(DicomTag.PositionerPrimaryAngle,
            DicomBuild.Ds(v.Pos == "MLO" ? (v.Lat == 'R' ? 45 : -45) : v.Pos == "ML" ? (v.Lat == 'R' ? 90 : -90) : 0));
        ds.AddOrUpdate(DicomTag.DetectorType, "DIRECT");
        ds.AddOrUpdate(DicomTag.DetectorID, "SYNDET01");
        var kvp = 26 + (a.ThicknessMm - 40) / 6;
        ds.AddOrUpdate(DicomTag.KVP, DicomBuild.Ds(Math.Round(kvp)));
        ds.AddOrUpdate(DicomTag.ExposureInuAs, (int)(60000 + rng.Next(0, 80000)));
        ds.AddOrUpdate(DicomTag.ExposureTime, 900 + rng.Next(0, 900));
        ds.AddOrUpdate(DicomTag.XRayTubeCurrent, 150 + rng.Next(0, 60));
        ds.AddOrUpdate(DicomTag.AnodeTargetMaterial, "TUNGSTEN");
        ds.AddOrUpdate(DicomTag.FilterMaterial, a.ThicknessMm > 60 ? "SILVER" : "RHODIUM");
        ds.AddOrUpdate(DicomTag.BodyPartThickness, DicomBuild.Ds(kind == TwoD.Spot ? a.ThicknessMm - 8 : a.ThicknessMm));
        ds.AddOrUpdate(DicomTag.CompressionForce, DicomBuild.Ds(80 + rng.Next(0, 70)));
        ds.AddOrUpdate(DicomTag.DistanceSourceToDetector, "700");
        ds.AddOrUpdate(DicomTag.DistanceSourceToPatient, DicomBuild.Ds(kind == TwoD.Magnification ? 390 : 700 - a.ThicknessMm - 20));
        ds.AddOrUpdate(DicomTag.EstimatedRadiographicMagnificationFactor,
            DicomBuild.Ds(kind == TwoD.Magnification ? 1.8 : 1.07));
        ds.AddOrUpdate(DicomTag.OrganDose, DicomBuild.Ds(1.0 + rng.NextDouble()));
        ds.AddOrUpdate(DicomTag.EntranceDoseInmGy, DicomBuild.Ds(4.0 + rng.NextDouble() * 4));
        ds.AddOrUpdate(DicomTag.BreastImplantPresent, "NO");
        ds.AddOrUpdate(DicomTag.PartialView, "NO");
        ds.AddOrUpdate(DicomTag.QualityControlImage, "NO");
        ds.AddOrUpdate(DicomTag.BurnedInAnnotation, "NO");
        ds.AddOrUpdate(DicomTag.LossyImageCompression, "00");
        ds.AddOrUpdate(DicomTag.PixelIntensityRelationship, "LOG");
        ds.AddOrUpdate(DicomTag.PixelIntensityRelationshipSign, (short)1);
        ds.AddOrUpdate(DicomTag.PresentationLUTShape, "IDENTITY");
    }

    private static ushort[] PatternFrame(ExamOptions o, int rows, int cols, int maxVal, int seed) => o.Pattern switch
    {
        PixelPattern.Smpte => TestPatterns.Smpte(rows, cols, maxVal),
        PixelPattern.Gradient => TestPatterns.Gradient(rows, cols, maxVal),
        _ => TestPatterns.Random(rows, cols, maxVal, seed),
    };

    private static (int Rows, int Cols) Size(ExamOptions o, int rows, int cols) =>
        o.SizeOverride is { } s ? (s.Height, s.Width) : (o.ScaleDim(rows), o.ScaleDim(cols));

    // ── 2D: FFDM, synthesized 2D, spot, magnification ────────────────────────

    private static GeneratedInstance TwoDImage(Ctx c, View v, BreastAnatomy a, TwoD kind, TimeOnly time)
    {
        var (rows, cols) = Size(c.O, FfdmRows, FfdmCols);
        double spacing = FfdmSpacing * FfdmCols / cols;
        if (kind == TwoD.Magnification) spacing /= 1.8;
        const int bits = 12, maxVal = (1 << bits) - 1;

        var ds = DicomBuild.NewInstance(MgForPresentation, c.Uid(ViewName(v), kind, "sop"), DateTime.Now);
        DicomBuild.Patient(ds, c.P, c.S.Date);
        DicomBuild.Study(ds, c.S);

        var (desc, seriesNo) = kind switch
        {
            TwoD.Synthesized => (c.Hologic ? $"{ViewName(v)} C-View" : $"{ViewName(v)} Synthesized 2D", 10 + v.Index),
            TwoD.Spot => ($"{ViewName(v)} Spot Compression", v.Index),
            TwoD.Magnification => ($"{ViewName(v)} Magnification", v.Index),
            _ => (ViewName(v), v.Index),
        };
        DicomBuild.Series(ds, c.S, "MG", c.Uid(ViewName(v), kind, "series"), seriesNo, desc, time);
        DicomBuild.Equipment(ds, c.V);
        ds.AddOrUpdate(DicomTag.InstanceNumber, 1);
        ds.AddOrUpdate(DicomTag.ImageType, kind == TwoD.Synthesized
            ? new[] { "DERIVED", "PRIMARY", "TOMOSYNTHESIS", "GENERATED_2D" }
            : new[] { "ORIGINAL", "PRIMARY" });
        ds.AddOrUpdate(DicomTag.PresentationIntentType, "FOR PRESENTATION");
        MammoAttributes(ds, c, v, a, spacing, kind);
        ds.AddOrUpdate(DicomTag.RescaleIntercept, "0");
        ds.AddOrUpdate(DicomTag.RescaleSlope, "1");
        ds.AddOrUpdate(DicomTag.RescaleType, "US");
        ds.AddOrUpdate(DicomTag.VOILUTFunction, "LINEAR");
        DicomBuild.Window(ds, maxVal * 0.5, maxVal * 0.8);

        var noiseSeed = c.NoiseSeed(ViewName(v), kind, "px");
        float zoom = kind switch { TwoD.Spot => 1.5f, TwoD.Magnification => 1.8f, _ => 1f };
        var focus = a.Findings.FirstOrDefault();
        var renderer = new BreastRenderer(a, v.Pos, rows, cols, maxVal, zoom,
            focus is null ? 0.4f : focus.U * a.Size, focus?.V ?? 0.5f);
        var mode = kind == TwoD.Synthesized ? BreastRenderMode.Synthesized2D : BreastRenderMode.Presentation;
        DicomBuild.Pixels(ds, rows, cols, 16, bits, 1, new LazyFrameBuffer(1, rows * cols * 2, _ =>
            LazyFrameBuffer.ToBytes(c.O.Pattern == PixelPattern.Phantom
                ? renderer.Render2D(mode, noiseSeed)
                : PatternFrame(c.O, rows, cols, maxVal, noiseSeed))));

        return new GeneratedInstance(DicomBuild.NewFile(ds), $"{ViewName(v)} {kind}");
    }

    // ── DBT: Breast Tomosynthesis Image (enhanced multi-frame) ───────────────

    private static int SliceCount(Ctx c, BreastAnatomy a) =>
        c.O.SlicesOverride ?? c.O.ScaleCount((int)a.ThicknessMm, 10);

    private static GeneratedInstance Tomo(Ctx c, View v, BreastAnatomy a, TimeOnly time)
    {
        var (rows, cols) = Size(c.O, TomoRows, TomoCols);
        double spacing = TomoSpacing * TomoCols / cols;
        const int bits = 10, maxVal = (1 << bits) - 1;
        int frames = SliceCount(c, a);
        double sliceMm = a.ThicknessMm / frames;

        var ds = DicomBuild.NewInstance(BreastTomo, c.Uid(ViewName(v), "tomo", "sop"), DateTime.Now);
        DicomBuild.Patient(ds, c.P, c.S.Date);
        DicomBuild.Study(ds, c.S);
        DicomBuild.Series(ds, c.S, "MG", c.Uid(ViewName(v), "tomo", "series"), 20 + v.Index,
            c.Hologic ? $"{ViewName(v)} Tomosynthesis Reconstruction" : $"{ViewName(v)} DBT", time);
        DicomBuild.Equipment(ds, c.V);
        ds.AddOrUpdate(DicomTag.InstanceNumber, 1);
        ds.AddOrUpdate(DicomTag.ImageType, "ORIGINAL", "PRIMARY", "TOMOSYNTHESIS", "NONE");
        ds.AddOrUpdate(DicomTag.PixelPresentation, "MONOCHROME");
        ds.AddOrUpdate(DicomTag.VolumetricProperties, "VOLUME");
        ds.AddOrUpdate(DicomTag.VolumeBasedCalculationTechnique, "TOMOSYNTHESIS");
        ds.AddOrUpdate(DicomTag.ContentQualification, "PRODUCT");
        ds.AddOrUpdate(DicomTag.PresentationIntentType, "FOR PRESENTATION");
        MammoAttributes(ds, c, v, a, spacing);
        ds.Remove(DicomTag.PixelSpacing);   // lives in the Pixel Measures functional group
        ds.AddOrUpdate(DicomTag.FrameOfReferenceUID, c.Uid(ViewName(v), "for"));
        ds.AddOrUpdate(DicomTag.PositionReferenceIndicator, "");

        var dimOrg = c.Uid(ViewName(v), "dimorg");
        ds.AddOrUpdate(new DicomSequence(DicomTag.DimensionOrganizationSequence,
            new DicomDataset { { DicomTag.DimensionOrganizationUID, dimOrg } }));
        ds.AddOrUpdate(new DicomSequence(DicomTag.DimensionIndexSequence, new DicomDataset
        {
            { DicomTag.DimensionOrganizationUID, dimOrg },
            new DicomAttributeTag(DicomTag.DimensionIndexPointer, DicomTag.ImagePositionPatient),
            new DicomAttributeTag(DicomTag.FunctionalGroupPointer, DicomTag.PlanePositionSequence),
            { DicomTag.DimensionDescriptionLabel, "Slice" },
        }));

        var shared = new DicomDataset
        {
            new DicomSequence(DicomTag.PixelMeasuresSequence, new DicomDataset
            {
                { DicomTag.PixelSpacing, new[] { (decimal)spacing, (decimal)spacing } },
                { DicomTag.SliceThickness, (decimal)Math.Round(sliceMm, 3) },
            }),
            new DicomSequence(DicomTag.PlaneOrientationSequence, new DicomDataset
            {
                { DicomTag.ImageOrientationPatient, new decimal[] { 1, 0, 0, 0, 1, 0 } },
            }),
            new DicomSequence(DicomTag.FrameVOILUTSequence, new DicomDataset
            {
                { DicomTag.WindowCenter, (decimal)(maxVal * 0.5) },
                { DicomTag.WindowWidth, (decimal)(maxVal * 0.8) },
            }),
            new DicomSequence(DicomTag.PixelValueTransformationSequence, new DicomDataset
            {
                { DicomTag.RescaleIntercept, 0m }, { DicomTag.RescaleSlope, 1m }, { DicomTag.RescaleType, "US" },
            }),
            new DicomSequence(DicomTag.XRay3DFrameTypeSequence, new DicomDataset
            {
                { DicomTag.FrameType, new[] { "ORIGINAL", "PRIMARY", "TOMOSYNTHESIS", "NONE" } },
            }),
            new DicomSequence(DicomTag.FrameAnatomySequence, new DicomDataset
            {
                new DicomSequence(DicomTag.AnatomicRegionSequence, DicomBuild.Code("76752008", "SCT", "Breast")),
                { DicomTag.FrameLaterality, v.Lat.ToString() },
            }),
        };
        ds.AddOrUpdate(new DicomSequence(DicomTag.SharedFunctionalGroupsSequence, shared));

        var perFrame = new DicomDataset[frames];
        for (int i = 0; i < frames; i++)
            perFrame[i] = new DicomDataset
            {
                new DicomSequence(DicomTag.FrameContentSequence, new DicomDataset
                {
                    { DicomTag.DimensionIndexValues, (uint)(i + 1) },
                }),
                new DicomSequence(DicomTag.PlanePositionSequence, new DicomDataset
                {
                    { DicomTag.ImagePositionPatient, new[] { 0m, 0m, (decimal)Math.Round(i * sliceMm, 3) } },
                }),
            };
        ds.AddOrUpdate(new DicomSequence(DicomTag.PerFrameFunctionalGroupsSequence, perFrame));

        ds.AddOrUpdate(new DicomSequence(DicomTag.XRay3DAcquisitionSequence, new DicomDataset
        {
            { DicomTag.KVP, (decimal)Math.Round(26 + (a.ThicknessMm - 40) / 6) },
            { DicomTag.BodyPartThickness, (decimal)a.ThicknessMm },
            { DicomTag.CompressionForce, 100m },
        }));

        var renderer = new BreastRenderer(a, v.Pos, rows, cols, maxVal);
        var noiseSeed = c.NoiseSeed(ViewName(v), "tomo");
        DicomBuild.Pixels(ds, rows, cols, 16, bits, frames, new LazyFrameBuffer(frames, rows * cols * 2, i =>
            LazyFrameBuffer.ToBytes(c.O.Pattern == PixelPattern.Phantom
                ? renderer.RenderSlice((i + 0.5f) / frames, noiseSeed, i)
                : PatternFrame(c.O, rows, cols, maxVal, noiseSeed + i))));

        return new GeneratedInstance(DicomBuild.NewFile(ds), $"{ViewName(v)} DBT ({frames} slices)");
    }

    // ── Projections: Breast Projection X-Ray Image (multi-frame) ─────────────

    private static float Angle(int i, int n) => n <= 1 ? 0f : -7.5f + 15f * i / (n - 1);

    private static GeneratedInstance Projections(Ctx c, View v, BreastAnatomy a, TimeOnly time)
    {
        var (rows, cols) = Size(c.O, ProjRows, ProjCols);
        double spacing = ProjSpacing * ProjCols / cols;
        bool processing = c.O.ProjectionsForProcessing;
        const int bits = 14, maxVal = (1 << bits) - 1;
        int frames = c.O.ScaleCount(ProjFrames, 5);

        var ds = DicomBuild.NewInstance(processing ? BreastProjectionProcessing : BreastProjectionPresentation,
            c.Uid(ViewName(v), "proj", "sop"), DateTime.Now);
        DicomBuild.Patient(ds, c.P, c.S.Date);
        DicomBuild.Study(ds, c.S);
        DicomBuild.Series(ds, c.S, "MG", c.Uid(ViewName(v), "proj", "series"), 30 + v.Index,
            c.Hologic ? $"{ViewName(v)} Tomosynthesis Projections" : $"{ViewName(v)} Projections", time);
        DicomBuild.Equipment(ds, c.V);
        ds.AddOrUpdate(DicomTag.InstanceNumber, 1);
        ds.AddOrUpdate(DicomTag.ImageType, "ORIGINAL", "PRIMARY", "TOMOSYNTHESIS", "NONE");
        ds.AddOrUpdate(DicomTag.PixelPresentation, "MONOCHROME");
        ds.AddOrUpdate(DicomTag.VolumetricProperties, "VOLUME");
        ds.AddOrUpdate(DicomTag.VolumeBasedCalculationTechnique, "NONE");
        ds.AddOrUpdate(DicomTag.ContentQualification, "PRODUCT");
        ds.AddOrUpdate(DicomTag.PresentationIntentType, processing ? "FOR PROCESSING" : "FOR PRESENTATION");
        MammoAttributes(ds, c, v, a, spacing);
        ds.Remove(DicomTag.PixelSpacing);
        ds.AddOrUpdate(DicomTag.FrameOfReferenceUID, c.Uid(ViewName(v), "for"));
        ds.AddOrUpdate(DicomTag.PositionReferenceIndicator, "");

        var dimOrg = c.Uid(ViewName(v), "proj-dimorg");
        ds.AddOrUpdate(new DicomSequence(DicomTag.DimensionOrganizationSequence,
            new DicomDataset { { DicomTag.DimensionOrganizationUID, dimOrg } }));
        ds.AddOrUpdate(new DicomSequence(DicomTag.DimensionIndexSequence, new DicomDataset
        {
            { DicomTag.DimensionOrganizationUID, dimOrg },
            new DicomAttributeTag(DicomTag.DimensionIndexPointer, DicomTag.FrameAcquisitionNumber),
            new DicomAttributeTag(DicomTag.FunctionalGroupPointer, DicomTag.FrameContentSequence),
            { DicomTag.DimensionDescriptionLabel, "Projection" },
        }));
        ds.AddOrUpdate(new DicomSequence(DicomTag.SharedFunctionalGroupsSequence, new DicomDataset
        {
            new DicomSequence(DicomTag.PixelMeasuresSequence, new DicomDataset
            {
                { DicomTag.PixelSpacing, new[] { (decimal)spacing, (decimal)spacing } },
            }),
            new DicomSequence(DicomTag.FrameVOILUTSequence, new DicomDataset
            {
                { DicomTag.WindowCenter, (decimal)(maxVal * 0.5) },
                { DicomTag.WindowWidth, (decimal)(maxVal * 0.9) },
            }),
            new DicomSequence(DicomTag.FrameAnatomySequence, new DicomDataset
            {
                new DicomSequence(DicomTag.AnatomicRegionSequence, DicomBuild.Code("76752008", "SCT", "Breast")),
                { DicomTag.FrameLaterality, v.Lat.ToString() },
            }),
        }));
        var perFrame = new DicomDataset[frames];
        for (int i = 0; i < frames; i++)
            perFrame[i] = new DicomDataset
            {
                new DicomSequence(DicomTag.FrameContentSequence, new DicomDataset
                {
                    { DicomTag.FrameAcquisitionNumber, (ushort)(i + 1) },
                    { DicomTag.DimensionIndexValues, (uint)(i + 1) },
                }),
                new DicomSequence(DicomTag.PositionerPositionSequence, new DicomDataset
                {
                    { DicomTag.PositionerPrimaryAngle, (decimal)Angle(i, frames) },
                }),
            };
        ds.AddOrUpdate(new DicomSequence(DicomTag.PerFrameFunctionalGroupsSequence, perFrame));

        var renderer = new BreastRenderer(a, v.Pos, rows, cols, maxVal);
        var mode = processing ? BreastRenderMode.ProjectionProcessing : BreastRenderMode.ProjectionPresentation;
        var noiseSeed = c.NoiseSeed(ViewName(v), "proj");
        DicomBuild.Pixels(ds, rows, cols, 16, bits, frames, new LazyFrameBuffer(frames, rows * cols * 2, i =>
            LazyFrameBuffer.ToBytes(c.O.Pattern == PixelPattern.Phantom
                ? renderer.Render2D(mode, noiseSeed + i, Angle(i, frames))
                : PatternFrame(c.O, rows, cols, maxVal, noiseSeed + i))));

        return new GeneratedInstance(DicomBuild.NewFile(ds), $"{ViewName(v)} projections ({frames})");
    }

    // ── Hologic-style private tomo (Secondary Capture + private frame data) ──

    private static GeneratedInstance HologicPrivateTomo(Ctx c, View v, BreastAnatomy a, TimeOnly time, bool projections)
    {
        var (rows, cols) = projections ? Size(c.O, ProjRows, ProjCols) : Size(c.O, TomoRows, TomoCols);
        double spacing = (projections ? ProjSpacing * ProjCols : TomoSpacing * TomoCols) / cols;
        int bits = projections ? 14 : 10, maxVal = (1 << bits) - 1;
        int frames = projections ? c.O.ScaleCount(ProjFrames, 5) : SliceCount(c, a);
        var kind = projections ? "Projections" : "Reconstruction";

        var ds = DicomBuild.NewInstance(SecondaryCapture, c.Uid(ViewName(v), "htomo", kind, "sop"), DateTime.Now);
        DicomBuild.Patient(ds, c.P, c.S.Date);
        DicomBuild.Study(ds, c.S);
        DicomBuild.Series(ds, c.S, "MG", c.Uid(ViewName(v), "htomo", kind, "series"),
            (projections ? 30 : 20) + v.Index, $"{ViewName(v)} Tomosynthesis {kind}", time);
        DicomBuild.Equipment(ds, c.V);
        ds.AddOrUpdate(DicomTag.InstanceNumber, 1);
        ds.AddOrUpdate(DicomTag.ImageType, "DERIVED", "SECONDARY");
        ds.AddOrUpdate(DicomTag.ConversionType, "WSD");
        MammoAttributes(ds, c, v, a, spacing);

        var renderer = new BreastRenderer(a, v.Pos, rows, cols, maxVal);
        var noiseSeed = c.NoiseSeed(ViewName(v), "htomo", kind);
        byte[] Frame(int i) => LazyFrameBuffer.ToBytes(c.O.Pattern != PixelPattern.Phantom
            ? PatternFrame(c.O, rows, cols, maxVal, noiseSeed + i)
            : projections
                ? renderer.Render2D(BreastRenderMode.ProjectionPresentation, noiseSeed + i, Angle(i, frames))
                : renderer.RenderSlice((i + 0.5f) / frames, noiseSeed, i));

        // Private block: (7E01,xx01) version, (7E01,xx02) content, (7E01,xx03) frame count,
        // (7E01,xx10) SQ of items each carrying one frame as OB in (7E01,xx12).
        DicomTag P(DicomDataset d, ushort element) => d.GetPrivateTag(new DicomTag(0x7E01, element, HologicCreator));
        ds.Add(new DicomLongString(P(ds, 0x0001), "V1.0"));
        ds.Add(new DicomShortString(P(ds, 0x0002), projections ? "PROJECTIONS RAW" : "SLICES RAW"));
        ds.Add(new DicomIntegerString(P(ds, 0x0003), frames));
        var items = new DicomDataset[frames];
        for (int i = 0; i < frames; i++)
        {
            int fi = i;
            var item = new DicomDataset();
            item.Add(new DicomOtherByte(P(item, 0x0012), new LazyFrameBuffer(1, rows * cols * 2, _ => Frame(fi))));
            items[i] = item;
        }
        ds.Add(new DicomSequence(P(ds, 0x0010), items));

        // Displayable placeholder: the central slice (what non-Hologic viewers show).
        DicomBuild.Window(ds, maxVal * 0.5, maxVal * 0.8);
        DicomBuild.Pixels(ds, rows, cols, 16, bits, 1,
            new LazyFrameBuffer(1, rows * cols * 2, _ => Frame(frames / 2)));

        return new GeneratedInstance(DicomBuild.NewFile(ds), $"{ViewName(v)} Hologic SC {kind.ToLower()} ({frames})");
    }
}
