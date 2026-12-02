namespace DicomTestKit.Synth;

/// <summary>
/// Simple anatomic phantoms for non-mammography modalities. Values are returned as stored pixel values
/// (for CT: HU + 1024 with RescaleIntercept -1024).
/// </summary>
public static class BodyPhantom
{
    private static bool InEllipse(float x, float y, float cx, float cy, float rx, float ry)
    {
        float dx = (x - cx) / rx, dy = (y - cy) / ry;
        return dx * dx + dy * dy <= 1f;
    }

    /// <summary>Axial chest CT slice. z = 0..1 from lung apex to base.</summary>
    public static ushort[] CtChest(int rows, int cols, float z, int seed, int sliceIndex)
    {
        var dst = new ushort[rows * cols];
        float lungScale = 0.55f + 0.45f * MathF.Sin(MathF.PI * Math.Clamp(z * 0.9f + 0.1f, 0, 1));
        Parallel.For(0, rows, yi =>
        {
            float y = (float)yi / rows;
            for (int xi = 0; xi < cols; xi++)
            {
                float x = (float)xi / cols;
                float hu = -1000;
                if (InEllipse(x, y, 0.5f, 0.52f, 0.42f, 0.30f))
                {
                    hu = InEllipse(x, y, 0.5f, 0.52f, 0.40f, 0.28f) ? 40 : -100;   // muscle, subcutaneous fat rim
                    bool lungL = InEllipse(x, y, 0.33f, 0.48f, 0.13f * lungScale, 0.20f * lungScale);
                    bool lungR = InEllipse(x, y, 0.67f, 0.48f, 0.13f * lungScale, 0.20f * lungScale);
                    if (lungL || lungR)
                    {
                        hu = -850 + 60 * Noise.Fbm2(x * 40, y * 40, seed, 3);
                        // vessels
                        if (Noise.Fbm2(x * 25, y * 25 + z * 10, seed + 3, 3) > 0.72f) hu = 30;
                    }
                    if (InEllipse(x, y, 0.55f, 0.50f, 0.12f, 0.12f) && z > 0.35f) hu = 45;  // heart
                    if (InEllipse(x, y, 0.5f, 0.38f, 0.035f, 0.035f)) hu = 40;               // aorta
                    if (InEllipse(x, y, 0.5f, 0.76f, 0.045f, 0.04f)) hu = 700;               // vertebral body
                    if (InEllipse(x, y, 0.5f, 0.70f, 0.012f, 0.012f)) hu = 20;               // spinal canal
                    if (InEllipse(x, y, 0.5f, 0.24f, 0.03f, 0.012f)) hu = 600;               // sternum
                    // ribs: bright arcs around the ring
                    float ang = MathF.Atan2(y - 0.52f, x - 0.5f);
                    float ring = MathF.Sqrt(MathF.Pow((x - 0.5f) / 0.37f, 2) + MathF.Pow((y - 0.52f) / 0.26f, 2));
                    if (MathF.Abs(ring - 1f) < 0.025f && MathF.Sin(ang * 11 + z * 20) > 0.3f) hu = 650;
                }
                hu += 12 * Noise.Gaussish(xi, yi, sliceIndex, seed);
                dst[yi * cols + xi] = (ushort)Math.Clamp(hu + 1024, 0, 4095);
            }
        });
        return dst;
    }

    /// <summary>Axial T1-ish brain MR slice. z = 0..1 from vertex to skull base.</summary>
    public static ushort[] MrBrain(int rows, int cols, float z, int seed, int sliceIndex, int maxVal)
    {
        var dst = new ushort[rows * cols];
        float s = 0.6f + 0.4f * MathF.Sin(MathF.PI * Math.Clamp(z, 0.05f, 0.95f));
        Parallel.For(0, rows, yi =>
        {
            float y = (float)yi / rows;
            for (int xi = 0; xi < cols; xi++)
            {
                float x = (float)xi / cols;
                float v = 0;
                if (InEllipse(x, y, 0.5f, 0.5f, 0.38f * s, 0.45f * s)) v = 0.85f;                  // scalp fat
                if (InEllipse(x, y, 0.5f, 0.5f, 0.355f * s, 0.425f * s)) v = 0.08f;                 // skull
                if (InEllipse(x, y, 0.5f, 0.5f, 0.335f * s, 0.405f * s))
                {
                    var t = Noise.Fbm2(x * 18, y * 18 + z * 5, seed, 4);
                    v = t > 0.52f ? 0.62f : 0.45f;                                                   // white / grey matter
                    if (InEllipse(x, y, 0.46f, 0.45f, 0.03f, 0.10f * s) ||
                        InEllipse(x, y, 0.54f, 0.45f, 0.03f, 0.10f * s)) v = 0.12f;                  // ventricles
                }
                v += 0.02f * Noise.Gaussish(xi, yi, sliceIndex, seed);
                dst[yi * cols + xi] = (ushort)Math.Clamp(v * maxVal, 0, maxVal);
            }
        });
        return dst;
    }

    /// <summary>PA chest radiograph (CR/DX), MONOCHROME2.</summary>
    public static ushort[] ChestRadiograph(int rows, int cols, int seed, int maxVal)
    {
        var dst = new ushort[rows * cols];
        Parallel.For(0, rows, yi =>
        {
            float y = (float)yi / rows;
            for (int xi = 0; xi < cols; xi++)
            {
                float x = (float)xi / cols;
                float v = 0.04f;
                if (InEllipse(x, y, 0.5f, 0.62f, 0.44f, 0.55f) && y > 0.08f)
                {
                    v = 0.55f;                                                                       // soft tissue
                    bool lungL = InEllipse(x, y, 0.31f, 0.50f, 0.15f, 0.30f);
                    bool lungR = InEllipse(x, y, 0.69f, 0.50f, 0.15f, 0.30f);
                    if (lungL || lungR) v = 0.20f + 0.08f * Noise.Fbm2(x * 30, y * 30, seed, 4);
                    if (InEllipse(x, y, 0.56f, 0.62f, 0.13f, 0.14f)) v = 0.58f;                      // heart
                    if (MathF.Abs(x - 0.5f) < 0.035f) v = MathF.Max(v, 0.72f);                       // spine
                    // ribs: sinusoidal bright bands over lungs
                    if ((lungL || lungR) && MathF.Sin((y + 0.08f * MathF.Abs(x - 0.5f)) * 70f) > 0.75f) v += 0.12f;
                    // clavicles
                    if (MathF.Abs(y - (0.18f + 0.12f * MathF.Abs(x - 0.5f))) < 0.012f && MathF.Abs(x - 0.5f) < 0.3f) v = 0.78f;
                }
                v += 0.01f * Noise.Gaussish(xi, yi, 0, seed);
                dst[yi * cols + xi] = (ushort)Math.Clamp(v * maxVal, 0, maxVal);
            }
        });
        return dst;
    }

    /// <summary>Breast ultrasound frame: speckle with an anechoic cyst, 8-bit.</summary>
    public static byte[] BreastUltrasound(int rows, int cols, int seed, int frame)
    {
        var dst = new byte[rows * cols];
        float cx = 0.4f + 0.2f * Noise.Unit(seed, 0, 0, 1), cy = 0.45f + 0.15f * Noise.Unit(seed, 1, 0, 1);
        Parallel.For(0, rows, yi =>
        {
            float y = (float)yi / rows;
            for (int xi = 0; xi < cols; xi++)
            {
                float x = (float)xi / cols;
                float v = 0;
                if (x > 0.1f && x < 0.9f && y > 0.08f && y < 0.92f)
                {
                    float layer = y < 0.15f ? 0.65f : (Noise.Fbm2(x * 6, y * 10, seed, 3) > 0.55f ? 0.55f : 0.32f);
                    float speckle = Noise.Unit(xi / 2, yi / 2, frame, seed) * 0.6f + 0.4f;
                    v = layer * speckle * (1f - 0.4f * y);
                    if (InEllipse(x, y, cx, cy, 0.08f, 0.05f)) v = 0.02f;                           // cyst
                    else if (InEllipse(x, y, cx, cy + 0.08f, 0.09f, 0.04f)) v *= 1.5f;               // posterior enhancement
                }
                dst[yi * cols + xi] = (byte)Math.Clamp(v * 255, 0, 255);
            }
        });
        return dst;
    }
}

/// <summary>Calibration test patterns ported from the original send_dicom.py.</summary>
public static class TestPatterns
{
    public static ushort[] Smpte(int rows, int cols, int maxVal)
    {
        var img = new ushort[rows * cols];
        Array.Fill(img, (ushort)(maxVal / 2));
        void Fill(int y0, int y1, int x0, int x1, int val)
        {
            for (int y = Math.Max(0, y0); y < Math.Min(rows, y1); y++)
                for (int x = Math.Max(0, x0); x < Math.Min(cols, x1); x++)
                    img[y * cols + x] = (ushort)val;
        }
        int n = 11, pw = cols / (n + 2), ph = rows / 6, py = (rows - ph) / 2, px0 = (cols - n * pw) / 2;
        for (int i = 0; i < n; i++) Fill(py, py + ph, px0 + i * pw, px0 + (i + 1) * pw, maxVal * i / (n - 1));
        int lh = ph / 3, lw = pw / 3, ly = py + (ph - lh) / 2;
        Fill(ly, ly + lh, px0 + (pw - lw) / 2, px0 + (pw - lw) / 2 + lw, (int)(maxVal * 0.05));
        int lx1 = px0 + (n - 1) * pw + (pw - lw) / 2;
        Fill(ly, ly + lh, lx1, lx1 + lw, (int)(maxVal * 0.95));

        int cs = Math.Min(rows, cols) / 8;
        void Lines(int oy, int ox, bool horizontal)
        {
            int p = 0;
            foreach (var lwd in new[] { 1, 2, 3, 4 })
                for (int k = 0; k < 4 && p + lwd <= cs; k++, p += 2 * lwd)
                {
                    if (horizontal) Fill(oy + p, oy + p + lwd, ox, ox + cs, maxVal);
                    else Fill(oy, oy + cs, ox + p, ox + p + lwd, maxVal);
                }
        }
        Lines(0, 0, true); Lines(0, cols - cs, true);
        Lines(rows - cs, 0, false); Lines(rows - cs, cols - cs, false);
        Fill(rows / 2, rows / 2 + 1, 0, cols, maxVal); Fill(0, rows, cols / 2, cols / 2 + 1, maxVal);
        Fill(0, 2, 0, cols, maxVal); Fill(rows - 2, rows, 0, cols, maxVal);
        Fill(0, rows, 0, 2, maxVal); Fill(0, rows, cols - 2, cols, maxVal);
        return img;
    }

    public static ushort[] Gradient(int rows, int cols, int maxVal)
    {
        var img = new ushort[rows * cols];
        for (int y = 0; y < rows; y++)
            for (int x = 0; x < cols; x++)
                img[y * cols + x] = (ushort)((long)maxVal * x / Math.Max(1, cols - 1));
        return img;
    }

    public static ushort[] Random(int rows, int cols, int maxVal, int seed)
    {
        var img = new ushort[rows * cols];
        for (int y = 0; y < rows; y++)
            for (int x = 0; x < cols; x++)
                img[y * cols + x] = (ushort)(Noise.Hash(x, y, 0, seed) % (uint)(maxVal + 1));
        return img;
    }
}
