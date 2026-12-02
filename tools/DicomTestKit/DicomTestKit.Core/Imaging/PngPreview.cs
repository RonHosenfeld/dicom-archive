using System.IO.Compression;
using FellowOakDicom;
using FellowOakDicom.Imaging;
using FellowOakDicom.Imaging.Codec;

namespace DicomTestKit.Imaging;

/// <summary>
/// Dependency-free grayscale PNG preview of one frame, using the object's window (or min/max),
/// downsampled to fit <c>maxSize</c>. Handles native and fo-dicom-decodable compressed syntaxes.
/// </summary>
public static class PngPreview
{
    public static int FrameCount(DicomDataset ds) => ds.GetSingleValueOrDefault(DicomTag.NumberOfFrames, 1);

    public static byte[] Render(DicomDataset ds, int frame = -1, int maxSize = 1024)
    {
        if (ds.InternalTransferSyntax.IsEncapsulated)
            ds = new DicomTranscoder(ds.InternalTransferSyntax, DicomTransferSyntax.ExplicitVRLittleEndian).Transcode(ds);
        var px = DicomPixelData.Create(ds);
        int frames = px.NumberOfFrames;
        if (frame < 0) frame = frames / 2;
        frame = Math.Clamp(frame, 0, frames - 1);
        int rows = px.Height, cols = px.Width;
        var raw = px.GetFrame(frame).Data;

        var values = new float[rows * cols];
        bool is16 = px.BitsAllocated == 16;
        for (int i = 0; i < values.Length; i++)
            values[i] = is16 ? BitConverter.ToUInt16(raw, i * 2) : raw[i];

        double wc, ww;
        var voi = ds;
        if (ds.TryGetSequence(DicomTag.SharedFunctionalGroupsSequence, out var shared) && shared.Items.Count > 0
            && shared.Items[0].TryGetSequence(DicomTag.FrameVOILUTSequence, out var fv) && fv.Items.Count > 0)
            voi = fv.Items[0];
        if (voi.TryGetValue(DicomTag.WindowCenter, 0, out double c) && voi.TryGetValue(DicomTag.WindowWidth, 0, out double w) && w > 1)
        { wc = c; ww = w; }
        else
        {
            float lo = values.Min(), hi = values.Max();
            wc = (lo + hi) / 2; ww = Math.Max(1, hi - lo);
        }
        bool invert = ds.GetSingleValueOrDefault(DicomTag.PhotometricInterpretation, "MONOCHROME2") == "MONOCHROME1";

        int step = Math.Max(1, (int)Math.Ceiling(Math.Max(rows, cols) / (double)maxSize));
        int oh = rows / step, ow = cols / step;
        var img = new byte[oh * (ow + 1)];
        for (int y = 0; y < oh; y++)
        {
            img[y * (ow + 1)] = 0; // PNG filter: none
            for (int x = 0; x < ow; x++)
            {
                var val = values[(y * step) * cols + x * step];
                var g = Math.Clamp((val - (wc - ww / 2)) / ww, 0, 1) * 255;
                img[y * (ow + 1) + 1 + x] = (byte)(invert ? 255 - g : g);
            }
        }
        return EncodePng(ow, oh, img);
    }

    private static byte[] EncodePng(int width, int height, byte[] filteredRows)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, width); WriteBE(ihdr, 4, height);
        ihdr[8] = 8; ihdr[9] = 0; // 8-bit grayscale
        Chunk(ms, "IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zs = new ZLibStream(z, CompressionLevel.Fastest, leaveOpen: true)) zs.Write(filteredRows);
            Chunk(ms, "IDAT", z.ToArray());
        }
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; WriteBE(len, 0, data.Length); s.Write(len);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes); s.Write(data);
        var crc = new byte[4]; WriteBE(crc, 0, (int)Crc32(typeBytes, data)); s.Write(crc);
    }

    private static void WriteBE(byte[] b, int o, int v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint c = 0xFFFFFFFFu;
        foreach (var x in a) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (var x in b) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
