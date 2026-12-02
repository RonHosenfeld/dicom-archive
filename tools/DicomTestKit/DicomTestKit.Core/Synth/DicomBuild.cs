using FellowOakDicom;
using FellowOakDicom.IO.Buffer;

namespace DicomTestKit.Synth;

public enum Vendor { Generic, Hologic }

/// <summary>Equipment identity stamped on generated objects. Values are clearly marked as synthetic.</summary>
public sealed record VendorProfile(string Manufacturer, string Model, string Software, string Serial)
{
    public static VendorProfile For(Vendor v) => v switch
    {
        Vendor.Hologic => new("HOLOGIC, Inc.", "Selenia Dimensions", "1.11.2.1 (synthetic)", "SYN00001"),
        _ => new("DICOMTESTKIT", "Synthetic Modality", "1.0", "SYN00001"),
    };
}

/// <summary>Shared helpers for building module attributes.</summary>
public static class DicomBuild
{
    public const string InstitutionName = "SYNTHETIC TEST SITE";

    public static DicomFile NewFile(DicomDataset ds) => new(ds);

    public static DicomDataset NewInstance(string sopClassUid, string sopInstanceUid, DateTime created)
    {
        var ds = new DicomDataset(DicomTransferSyntax.ExplicitVRLittleEndian);
        ds.Add(DicomTag.SpecificCharacterSet, "ISO_IR 100");
        ds.Add(DicomTag.SOPClassUID, DicomUID.Parse(sopClassUid));
        ds.Add(DicomTag.SOPInstanceUID, sopInstanceUid);
        ds.Add(DicomTag.InstanceCreationDate, created.ToString("yyyyMMdd"));
        ds.Add(DicomTag.InstanceCreationTime, created.ToString("HHmmss"));
        return ds;
    }

    public static void Patient(DicomDataset ds, PatientIdentity p, DateOnly studyDate)
    {
        ds.AddOrUpdate(DicomTag.PatientName, p.DicomName);
        ds.AddOrUpdate(DicomTag.PatientID, p.PatientId);
        if (!string.IsNullOrEmpty(p.Issuer)) ds.AddOrUpdate(DicomTag.IssuerOfPatientID, p.Issuer);
        ds.AddOrUpdate(DicomTag.PatientBirthDate, p.BirthDate.ToString("yyyyMMdd"));
        ds.AddOrUpdate(DicomTag.PatientSex, p.Sex.ToString());
        ds.AddOrUpdate(DicomTag.PatientAge, p.AgeAt(studyDate));
        ds.AddOrUpdate(DicomTag.PatientIdentityRemoved, "YES");   // honest: this is not a real person
    }

    public static void Study(DicomDataset ds, StudyInfo s)
    {
        ds.AddOrUpdate(DicomTag.StudyInstanceUID, s.StudyUid);
        ds.AddOrUpdate(DicomTag.StudyDate, s.Date.ToString("yyyyMMdd"));
        ds.AddOrUpdate(DicomTag.StudyTime, s.Time.ToString("HHmmss"));
        ds.AddOrUpdate(DicomTag.AccessionNumber, s.Accession);
        ds.AddOrUpdate(DicomTag.StudyID, s.StudyId);
        ds.AddOrUpdate(DicomTag.StudyDescription, s.Description);
        ds.AddOrUpdate(DicomTag.ReferringPhysicianName, s.ReferringPhysician);
        ds.AddOrUpdate(DicomTag.InstitutionName, InstitutionName);
        ds.AddOrUpdate(new DicomSequence(DicomTag.ProcedureCodeSequence,
            Code(s.ProcedureCode, "99DTK", s.Description)));
    }

    public static void Series(DicomDataset ds, StudyInfo s, string modality, string seriesUid, int number,
        string description, TimeOnly time)
    {
        ds.AddOrUpdate(DicomTag.Modality, modality);
        ds.AddOrUpdate(DicomTag.SeriesInstanceUID, seriesUid);
        ds.AddOrUpdate(DicomTag.SeriesNumber, number);
        ds.AddOrUpdate(DicomTag.SeriesDate, s.Date.ToString("yyyyMMdd"));
        ds.AddOrUpdate(DicomTag.SeriesTime, time.ToString("HHmmss"));
        ds.AddOrUpdate(DicomTag.SeriesDescription, description);
        ds.AddOrUpdate(DicomTag.ContentDate, s.Date.ToString("yyyyMMdd"));
        ds.AddOrUpdate(DicomTag.ContentTime, time.ToString("HHmmss"));
        ds.AddOrUpdate(DicomTag.AcquisitionDateTime, s.Date.ToString("yyyyMMdd") + time.ToString("HHmmss"));
    }

    public static void Equipment(DicomDataset ds, VendorProfile v)
    {
        ds.AddOrUpdate(DicomTag.Manufacturer, v.Manufacturer);
        ds.AddOrUpdate(DicomTag.ManufacturerModelName, v.Model);
        ds.AddOrUpdate(DicomTag.SoftwareVersions, v.Software);
        ds.AddOrUpdate(DicomTag.DeviceSerialNumber, v.Serial);
        ds.AddOrUpdate(DicomTag.StationName, "SYNTH01");
    }

    public static DicomDataset Code(string value, string scheme, string meaning) => new()
    {
        { DicomTag.CodeValue, value },
        { DicomTag.CodingSchemeDesignator, scheme },
        { DicomTag.CodeMeaning, meaning },
    };

    /// <summary>Grayscale image pixel module + (possibly lazy) pixel data.</summary>
    public static void Pixels(DicomDataset ds, int rows, int cols, int bitsAllocated, int bitsStored,
        int frames, IByteBuffer data)
    {
        ds.AddOrUpdate(DicomTag.SamplesPerPixel, (ushort)1);
        ds.AddOrUpdate(DicomTag.PhotometricInterpretation, "MONOCHROME2");
        ds.AddOrUpdate(DicomTag.Rows, (ushort)rows);
        ds.AddOrUpdate(DicomTag.Columns, (ushort)cols);
        ds.AddOrUpdate(DicomTag.BitsAllocated, (ushort)bitsAllocated);
        ds.AddOrUpdate(DicomTag.BitsStored, (ushort)bitsStored);
        ds.AddOrUpdate(DicomTag.HighBit, (ushort)(bitsStored - 1));
        ds.AddOrUpdate(DicomTag.PixelRepresentation, (ushort)0);
        if (frames > 1 || ds.Contains(DicomTag.SharedFunctionalGroupsSequence))
            ds.AddOrUpdate(DicomTag.NumberOfFrames, frames);
        if (bitsAllocated == 8)
            ds.AddOrUpdate(new DicomOtherByte(DicomTag.PixelData, data));
        else
            ds.AddOrUpdate(new DicomOtherWord(DicomTag.PixelData, data));
    }

    public static void Window(DicomDataset ds, double center, double width)
    {
        ds.AddOrUpdate(DicomTag.WindowCenter, center.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        ds.AddOrUpdate(DicomTag.WindowWidth, width.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
    }

    public static string Ds(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
}
