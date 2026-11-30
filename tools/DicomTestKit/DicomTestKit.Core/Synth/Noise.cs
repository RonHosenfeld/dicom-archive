using System.Runtime.CompilerServices;

namespace DicomTestKit.Synth;

/// <summary>
/// Deterministic, allocation-free value noise and fractal Brownian motion (fBm).
/// fBm with gain 0.5 per octave gives a 1/f^beta (beta ~ 2-3) power spectrum, which is the
/// standard statistical model for mammographic parenchymal texture.
/// Every function is pure: the same (seed, coordinates) always returns the same value, so
/// images can be regenerated frame by frame and in parallel.
/// </summary>
public static class Noise
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Hash(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)seed * 0x9E3779B1u;
            h ^= (uint)x * 0x85EBCA77u; h = (h << 13) | (h >> 19); h *= 0xC2B2AE3Du;
            h ^= (uint)y * 0x27D4EB2Fu; h = (h << 17) | (h >> 15); h *= 0x165667B1u;
            h ^= (uint)z * 0xD3A2646Cu; h = (h << 11) | (h >> 21); h *= 0x9E3779B1u;
            h ^= h >> 15; h *= 0x85EBCA77u; h ^= h >> 13;
            return h;
        }
    }

    /// <summary>Uniform [0,1) from a hash.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Unit(int x, int y, int z, int seed) => (Hash(x, y, z, seed) >> 8) * (1f / 16777216f);

    /// <summary>Approximately standard-normal value (sum of 4 uniforms, cheap and deterministic).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Gaussish(int x, int y, int z, int seed)
    {
        var s = Unit(x, y, z, seed) + Unit(x, y, z, seed + 1) + Unit(x, y, z, seed + 2) + Unit(x, y, z, seed + 3);
        return (s - 2f) * 1.732f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Smooth(float t) => t * t * (3f - 2f * t);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    public static float Value2(float x, float y, int seed)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float tx = Smooth(x - x0), ty = Smooth(y - y0);
        float a = Unit(x0, y0, 0, seed), b = Unit(x0 + 1, y0, 0, seed);
        float c = Unit(x0, y0 + 1, 0, seed), d = Unit(x0 + 1, y0 + 1, 0, seed);
        return Lerp(Lerp(a, b, tx), Lerp(c, d, tx), ty);
    }

    public static float Value3(float x, float y, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y), z0 = (int)MathF.Floor(z);
        float tx = Smooth(x - x0), ty = Smooth(y - y0), tz = Smooth(z - z0);
        float a0 = Lerp(Unit(x0, y0, z0, seed), Unit(x0 + 1, y0, z0, seed), tx);
        float b0 = Lerp(Unit(x0, y0 + 1, z0, seed), Unit(x0 + 1, y0 + 1, z0, seed), tx);
        float a1 = Lerp(Unit(x0, y0, z0 + 1, seed), Unit(x0 + 1, y0, z0 + 1, seed), tx);
        float b1 = Lerp(Unit(x0, y0 + 1, z0 + 1, seed), Unit(x0 + 1, y0 + 1, z0 + 1, seed), tx);
        return Lerp(Lerp(a0, b0, ty), Lerp(a1, b1, ty), tz);
    }

    /// <summary>2D fBm normalised to roughly [0,1].</summary>
    public static float Fbm2(float x, float y, int seed, int octaves, float gain = 0.5f)
    {
        float sum = 0, amp = 1, norm = 0, f = 1;
        for (int o = 0; o < octaves; o++)
        {
            sum += amp * Value2(x * f, y * f, seed + o * 131);
            norm += amp; amp *= gain; f *= 2.03f;
        }
        return sum / norm;
    }

    /// <summary>3D fBm normalised to roughly [0,1].</summary>
    public static float Fbm3(float x, float y, float z, int seed, int octaves, float gain = 0.5f)
    {
        float sum = 0, amp = 1, norm = 0, f = 1;
        for (int o = 0; o < octaves; o++)
        {
            sum += amp * Value3(x * f, y * f, z * f, seed + o * 131);
            norm += amp; amp *= gain; f *= 2.03f;
        }
        return sum / norm;
    }

    /// <summary>
    /// Bilinear upsample of a low-resolution float field (gw x gh) sampled at full resolution.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Sample(float[] grid, int gw, int gh, float gx, float gy)
    {
        if (gx < 0) gx = 0; if (gy < 0) gy = 0;
        if (gx > gw - 1.001f) gx = gw - 1.001f; if (gy > gh - 1.001f) gy = gh - 1.001f;
        int x0 = (int)gx, y0 = (int)gy;
        float tx = gx - x0, ty = gy - y0;
        int i = y0 * gw + x0;
        return Lerp(Lerp(grid[i], grid[i + 1], tx), Lerp(grid[i + gw], grid[i + gw + 1], tx), ty);
    }

    /// <summary>Deterministic seed combining several values (patient, laterality, purpose...).</summary>
    public static int Seed(params object[] parts)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (var p in parts)
                foreach (var ch in p?.ToString() ?? "")
                { h ^= ch; h *= 16777619; }
            return (int)(h & 0x7FFFFFFF);
        }
    }
}
