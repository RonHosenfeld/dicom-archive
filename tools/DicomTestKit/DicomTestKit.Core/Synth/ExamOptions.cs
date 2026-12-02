namespace DicomTestKit.Synth;

public enum ExamType
{
    MgScreening2D,   // 4-view FFDM
    MgScreeningDbt,  // per view: FFDM (optional) + DBT + synthesized 2D (+ projections)
    MgDiagnostic,    // one side: CC/MLO + spot compression + magnification (+ DBT)
    UsBreast,
    CtChest,
    MrBrain,
    CrChest,
    DxChest,
}

public enum Scale { Full, Half, Tiny }

public enum PixelPattern { Phantom, Smpte, Gradient, Random }

public sealed record ExamOptions
{
    public ExamType Type { get; init; } = ExamType.MgScreeningDbt;
    public Vendor Vendor { get; init; } = Vendor.Generic;
    public Scale Scale { get; init; } = Scale.Full;
    public PixelPattern Pattern { get; init; } = PixelPattern.Phantom;

    /// <summary>DBT exams: include standard 2D FFDM ("combo" mode). Off = tomo + synthesized 2D only.</summary>
    public bool IncludeFfdm { get; init; } = true;
    /// <summary>DBT exams: include the raw projection set (Breast Projection X-Ray / Hologic private).</summary>
    public bool Projections { get; init; }
    /// <summary>Hologic flavor: carry tomo as Secondary Capture with private frame data (older software).</summary>
    public bool HologicPrivateTomo { get; init; }
    /// <summary>Projections: For Processing (raw) instead of For Presentation.</summary>
    public bool ProjectionsForProcessing { get; init; }

    public int? SlicesOverride { get; init; }
    public (int Width, int Height)? SizeOverride { get; init; }

    /// <summary>Position in the patient's history (0 = first exam). Drives subtle anatomy changes.</summary>
    public int ExamOrdinal { get; init; }
    /// <summary>Adds a new lesion relative to priors (e.g. for a "callback" current exam).</summary>
    public bool NewFinding { get; init; }
    /// <summary>Diagnostic exams: which side ('L'/'R'); null = side with a finding, else random.</summary>
    public char? DiagnosticSide { get; init; }

    public int ScaleDim(int v) => Scale switch
    {
        Scale.Half => Math.Max(16, v / 2),
        Scale.Tiny => Math.Max(16, v / 8),
        _ => v,
    };

    public int ScaleCount(int full, int tinyMax) => Scale switch
    {
        Scale.Tiny => Math.Min(full, tinyMax),
        _ => full,
    };

    public static string Describe(ExamType t, bool hasTomo = true) => t switch
    {
        ExamType.MgScreening2D => "MG SCREENING BILATERAL",
        ExamType.MgScreeningDbt => "MG SCREENING BILATERAL W TOMO",
        ExamType.MgDiagnostic => "MG DIAGNOSTIC UNILATERAL",
        ExamType.UsBreast => "US BREAST LIMITED",
        ExamType.CtChest => "CT CHEST WO CONTRAST",
        ExamType.MrBrain => "MR BRAIN WO CONTRAST",
        ExamType.CrChest => "XR CHEST 2 VIEWS",
        ExamType.DxChest => "XR CHEST 2 VIEWS",
        _ => t.ToString(),
    };

    public static string ProcedureCode(ExamType t) => t switch
    {
        ExamType.MgScreening2D => "MGSCR2D",
        ExamType.MgScreeningDbt => "MGSCRDBT",
        ExamType.MgDiagnostic => "MGDX",
        ExamType.UsBreast => "USBR",
        ExamType.CtChest => "CTCHWO",
        ExamType.MrBrain => "MRBRWO",
        _ => "XRCH2V",
    };

    public static string Modality(ExamType t) => t switch
    {
        ExamType.MgScreening2D or ExamType.MgScreeningDbt or ExamType.MgDiagnostic => "MG",
        ExamType.UsBreast => "US",
        ExamType.CtChest => "CT",
        ExamType.MrBrain => "MR",
        ExamType.CrChest => "CR",
        _ => "DX",
    };
}

/// <summary>One generated instance plus a short label for progress output.</summary>
public sealed record GeneratedInstance(FellowOakDicom.DicomFile File, string Label);
