namespace DicomTestKit.Synth;

public enum FindingKind { Mass, Calcifications }

/// <summary>A lesion in breast space: U = distance from chest wall (0..1 of image width),
/// V = vertical position (0..1 of image height), Z = depth through compressed thickness (0..1).</summary>
public sealed record Finding(FindingKind Kind, float U, float V, float Z, float Radius);

/// <summary>
/// The stable "anatomy" of one breast. It is derived from a patient seed and laterality so that every
/// exam for the same patient shows the same breast; <see cref="ForExam"/> adds small year-to-year changes.
/// </summary>
public sealed record BreastAnatomy(
    int Seed, char Laterality, float Density, float Size, float ThicknessMm, IReadOnlyList<Finding> Findings)
{
    public static BreastAnatomy Create(int patientSeed, char laterality)
    {
        var rng = new Random(Noise.Seed(patientSeed, laterality, "anatomy"));
        var density = (float)(0.15 + rng.NextDouble() * 0.7);   // BI-RADS a..d
        var size = (float)(0.85 + rng.NextDouble() * 0.25);
        var thickness = (float)Math.Round(40 + rng.NextDouble() * 35); // compressed thickness, mm
        var findings = new List<Finding>();
        if (rng.NextDouble() < 0.5)
            findings.Add(new Finding(FindingKind.Mass, (float)(0.25 + rng.NextDouble() * 0.3),
                (float)(0.35 + rng.NextDouble() * 0.3), (float)(0.25 + rng.NextDouble() * 0.5),
                (float)(0.018 + rng.NextDouble() * 0.02)));
        if (rng.NextDouble() < 0.4)
            findings.Add(new Finding(FindingKind.Calcifications, (float)(0.2 + rng.NextDouble() * 0.35),
                (float)(0.35 + rng.NextDouble() * 0.3), (float)(0.2 + rng.NextDouble() * 0.6), 0.02f));
        return new BreastAnatomy(Noise.Seed(patientSeed, laterality, "texture"), laterality, density, size, thickness, findings);
    }

    /// <summary>The breast that develops a new finding / gets the diagnostic work-up: stable per patient, so the
    /// screening that shows a new lesion, the diagnostic callback and the breast US all concern the same side.</summary>
    public static char WorkupSide(int patientSeed) => Noise.Unit(patientSeed, 0, 0, 3) < 0.5f ? 'L' : 'R';

    /// <summary>Same breast at a later exam: slightly less dense with age, optionally a new finding.</summary>
    public BreastAnatomy ForExam(int examOrdinal, bool addNewFinding)
    {
        var findings = Findings.ToList();
        if (addNewFinding)
        {
            var rng = new Random(Noise.Seed(Seed, examOrdinal, "new"));
            findings.Add(new Finding(FindingKind.Mass, (float)(0.3 + rng.NextDouble() * 0.25),
                (float)(0.4 + rng.NextDouble() * 0.2), (float)(0.3 + rng.NextDouble() * 0.4), 0.025f));
        }
        return this with { Density = Math.Max(0.1f, Density - examOrdinal * 0.01f), Findings = findings };
    }
}

public enum BreastRenderMode { Presentation, Synthesized2D, ProjectionPresentation, ProjectionProcessing }

/// <summary>
/// Procedural breast phantom renderer. Produces MONOCHROME2 "for presentation" mammograms, DBT slices
/// and tomo projections whose pixel statistics (fat/glandular texture, skin line, pectoral muscle,
/// lesions, quantum noise) resemble real images closely enough for viewer, hanging-protocol and
/// compression testing. It is not a physically accurate simulation.
/// </summary>
public sealed class BreastRenderer
{
    private readonly BreastAnatomy _a;
    private readonly bool _mlo;
    private readonly int _rows, _cols, _maxVal;
    private readonly float _zoom, _cx, _cy;

    /// <param name="zoom">1 = full field. &gt;1 = spot/magnification view centred on (centerU, centerV).</param>
    public BreastRenderer(BreastAnatomy anatomy, string view, int rows, int cols, int maxVal,
        float zoom = 1f, float centerU = 0.5f, float centerV = 0.5f)
    {
        _a = anatomy; _mlo = view.Contains("MLO") || view == "ML" || view == "LM";
        _rows = rows; _cols = cols; _maxVal = maxVal;
        _zoom = zoom; _cx = zoom > 1 ? centerU : 0.5f; _cy = zoom > 1 ? centerV : 0.5f;
    }

    // Pixel -> breast space. Chest wall is at U=0; the right breast is mirrored so its chest wall is on
    // the right edge of the stored image (PatientOrientation P\L / P\FL), the left breast's on the left.
    private float U(int x)
    {
        float xx = _a.Laterality == 'R' ? _cols - 1 - x : x;
        return _cx + (xx / _cols - 0.5f) / _zoom;
    }
    private float V(int y) => _cy + ((float)y / _rows - 0.5f) / _zoom;

    /// <summary>Normalised radius: &lt;1 inside the breast, 1 at the skin.</summary>
    private float Q(float u, float v, float shrink)
    {
        float size = _a.Size * shrink;
        if (u < 0) return 2f;
        if (!_mlo)
        {
            float A = 0.72f * size, B = 0.40f * size;
            float dx = u / A, dy = (v - 0.5f) / B;
            return MathF.Sqrt(dx * dx + dy * dy);
        }
        else
        {
            float A = 0.70f * size, B = 0.40f * size, cy = 0.6f;
            float dx = u / A, dy = (v - cy) / B;
            float q1 = MathF.Sqrt(dx * dx + dy * dy);
            if (v >= cy) return q1;
            if (v < 0.01f) return 2f;
            float w = A * (0.30f + 0.70f * (v / cy));   // axillary tail widens toward the breast
            return MathF.Min(q1, u / w);
        }
    }

    private bool Pectoral(float u, float v) => _mlo && v < 0.55f && u < 0.30f * _a.Size * (1f - v / 0.55f);

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// Texture grid at 1/4 resolution with two interleaved channels: [0] anisotropic fBm parenchyma,
    /// [1] fine trabecular/ductal streaks radiating from the nipple (ridged noise in polar coordinates).
    /// </summary>
    private float[] TextureGrid(out int gw, out int gh, float? z, float shiftU)
    {
        int w = Math.Max(8, _cols / 4 + 2), h = Math.Max(8, _rows / 4 + 2);
        var grid = new float[w * h * 2];
        var seed = _a.Seed;
        float nippleU = 0.72f * _a.Size, nippleV = _mlo ? 0.6f : 0.5f;
        Parallel.For(0, h, gy =>
        {
            float v = V(gy * 4);
            for (int gx = 0; gx < w; gx++)
            {
                float u = U(Math.Min(gx * 4, _cols - 1)) + shiftU;
                float t2 = Noise.Fbm2(u * 7f, v * 16f, seed, 6);
                float t = z is null ? t2 : 0.55f * t2 + 0.45f * Noise.Fbm3(u * 9f, v * 20f, z.Value * 4f, seed + 7, 4);

                float dx = nippleU - u, dy = v - nippleV;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                float theta = MathF.Atan2(dy, dx);
                float zOff = z is null ? 0f : z.Value * 3f;
                float n = Noise.Fbm2(theta * 30f + zOff, r * 5f, seed + 11, 3);
                float ridge = 1f - MathF.Abs(2f * n - 1f);
                ridge *= ridge; ridge *= ridge;
                float fine = Noise.Fbm2(u * 45f + zOff, v * 45f, seed + 23, 2);
                int i = (gy * w + gx) * 2;
                grid[i] = t;
                grid[i + 1] = 0.75f * ridge + 0.25f * fine;
            }
        });
        gw = w; gh = h;
        return grid;
    }

    private static float Sample2(float[] grid, int gw, int gh, float gx, float gy, int channel)
    {
        if (gx < 0) gx = 0; if (gy < 0) gy = 0;
        if (gx > gw - 1.001f) gx = gw - 1.001f; if (gy > gh - 1.001f) gy = gh - 1.001f;
        int x0 = (int)gx, y0 = (int)gy;
        float tx = gx - x0, ty = gy - y0;
        int i = (y0 * gw + x0) * 2 + channel, j = i + gw * 2;
        float a = grid[i] + (grid[i + 2] - grid[i]) * tx;
        float b = grid[j] + (grid[j + 2] - grid[j]) * tx;
        return a + (b - a) * ty;
    }

    /// <summary>Render a full-field 2D image (FFDM, synthesized 2D, or a tomo projection).</summary>
    public ushort[] Render2D(BreastRenderMode mode, int noiseSeed, float angleDeg = 0f)
    {
        var shift = MathF.Tan(angleDeg * MathF.PI / 180f) * 0.03f;
        var grid = TextureGrid(out var gw, out var gh, null, shift);
        var dst = new ushort[_rows * _cols];
        float noiseAmp = mode is BreastRenderMode.ProjectionPresentation or BreastRenderMode.ProjectionProcessing ? 0.03f : 0.012f;
        Parallel.For(0, _rows, y =>
        {
            float v = V(y);
            for (int x = 0; x < _cols; x++)
            {
                float u = U(x);
                float val = Tissue(u, v, grid, gw, gh, x, y, null, mode, angleDeg);
                val += noiseAmp * Noise.Gaussish(x, y, 0, noiseSeed);
                if (mode == BreastRenderMode.ProjectionProcessing)
                    val = 0.92f - 0.62f * val;   // raw detector signal: background bright, tissue attenuates
                dst[y * _cols + x] = (ushort)Math.Clamp(val * _maxVal, 0, _maxVal);
            }
        });
        return dst;
    }

    /// <summary>Render one reconstructed DBT slice at depth z (0..1).</summary>
    public ushort[] RenderSlice(float z, int noiseSeed, int frameIndex)
    {
        var grid = TextureGrid(out var gw, out var gh, z, 0f);
        var dst = new ushort[_rows * _cols];
        Parallel.For(0, _rows, y =>
        {
            float v = V(y);
            for (int x = 0; x < _cols; x++)
            {
                float u = U(x);
                float val = Tissue(u, v, grid, gw, gh, x, y, z, BreastRenderMode.Presentation, 0f);
                val += 0.015f * Noise.Gaussish(x, y, frameIndex, noiseSeed);
                dst[y * _cols + x] = (ushort)Math.Clamp(val * _maxVal, 0, _maxVal);
            }
        });
        return dst;
    }

    private float Tissue(float u, float v, float[] grid, int gw, int gh, int x, int y, float? z,
        BreastRenderMode mode, float angleDeg)
    {
        float shrink = z is null ? 1f : 0.9f + 0.1f * MathF.Sin(MathF.PI * z.Value);
        float q = Q(u, v, shrink);
        if (q >= 1f) return 0.02f;   // air / direct exposure

        float t = Sample2(grid, gw, gh, x / 4f, y / 4f, 0);
        float streak = Sample2(grid, gw, gh, x / 4f, y / 4f, 1);

        // Glandular tissue concentrates behind the nipple, sparing the chest wall and periphery.
        float A = 0.72f * _a.Size;
        float du = (u / A - 0.45f), dv = (v - (_mlo ? 0.6f : 0.5f)) / 0.4f;
        float centre = MathF.Exp(-(du * du / 0.10f + dv * dv / 0.35f));
        float thr = 0.70f - 0.32f * _a.Density;
        float soft = z is null ? 0.13f : 0.10f;
        float gland = SmoothStep(thr - soft, thr + soft, t + (centre - 0.5f) * 0.45f);

        float glandGain = mode == BreastRenderMode.Synthesized2D ? 0.40f : (z is null ? 0.34f : 0.30f);
        float val = 0.27f + glandGain * gland + 0.08f * (t - 0.5f)
                    + (0.10f + 0.06f * centre) * (streak - 0.25f) * (1f - 0.5f * gland);

        if (Pectoral(u, v)) val = MathF.Max(val, 0.70f + 0.06f * (t - 0.5f));

        // Skin line and peripheral fall-off
        if (q > 0.985f) val += 0.07f;
        val *= 0.80f + 0.20f * SmoothStep(0f, 0.15f, 1f - q);

        foreach (var f in _a.Findings)
        {
            float depthW = 1f;
            if (z is not null)
            {
                float dz = (z.Value - f.Z) / (f.Kind == FindingKind.Mass ? 0.10f : 0.04f);
                depthW = MathF.Exp(-dz * dz);
                if (depthW < 0.02f) continue;
            }
            float fu = f.U * _a.Size + MathF.Tan(angleDeg * MathF.PI / 180f) * (f.Z - 0.5f) * 0.05f;
            float fv = f.V;
            if (f.Kind == FindingKind.Mass)
            {
                float dx = u - fu, dy = v - fv;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                if (d > f.Radius * 1.6f) continue;
                float ang = MathF.Atan2(dy, dx);
                float edge = f.Radius * (1f + 0.22f * (Noise.Value2(ang * 3f + 10f, 0.5f, _a.Seed + 99) - 0.5f) * 2f);
                val += 0.14f * depthW * SmoothStep(edge, edge * 0.55f, d);
            }
            else
            {
                // A cluster of ~15 specks within the finding radius.
                if (MathF.Abs(u - fu) > f.Radius * 1.2f || MathF.Abs(v - fv) > f.Radius * 1.2f) continue;
                for (int i = 0; i < 15; i++)
                {
                    float cu = fu + (Noise.Unit(i, 0, 0, _a.Seed + 501) - 0.5f) * 2f * f.Radius;
                    float cv = fv + (Noise.Unit(i, 1, 0, _a.Seed + 501) - 0.5f) * 2f * f.Radius;
                    float r = 0.0009f + 0.0008f * Noise.Unit(i, 2, 0, _a.Seed + 501);
                    float dx = u - cu, dy = v - cv;
                    if (dx * dx + dy * dy < r * r)
                        val += (mode == BreastRenderMode.Synthesized2D ? 0.55f : 0.45f) * depthW;
                }
            }
        }
        return val;
    }
}
