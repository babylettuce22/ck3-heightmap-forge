using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NoiseTesting.Core
{
    public enum RenderMode
    {
        Hypsometric,
        Greyscale,
        LandSeaMask,
    }

    /// <summary>Turns a <see cref="HeightField"/> into something you can judge by eye.</summary>
    public static class HeightRenderer
    {
        private readonly record struct Stop(float T, byte R, byte G, byte B);

        // Land ramp, keyed on height above sea level (0 = coast, 1 = highest peak).
        private static readonly Stop[] LandRamp =
        {
            new(0.000f, 214, 203, 158), // beach
            new(0.035f, 126, 158, 100), // coastal plain
            new(0.150f,  86, 130,  74), // lowland
            new(0.350f, 133, 145,  84), // upland
            new(0.550f, 146, 121,  81), // foothills
            new(0.750f, 130, 116, 108), // bare rock
            new(0.900f, 205, 202, 200),
            new(1.000f, 255, 255, 255), // snow
        };

        // Ocean ramp, keyed on depth below sea level (0 = coast, 1 = deepest).
        private static readonly Stop[] SeaRamp =
        {
            new(0.000f, 137, 190, 214), // shallows
            new(0.150f,  86, 145, 190),
            new(0.450f,  42,  90, 148),
            new(1.000f,  12,  32,  78), // abyss
        };

        /// <param name="hillshade">0 = flat colour, 1 = full relief shading.</param>
        public static Bitmap Render(HeightField field, float seaLevel, RenderMode mode, float hillshade = 0.65f)
        {
            int w = field.Width, h = field.Height;

            // The colour ramp is stretched over the relief that is actually present rather
            // than over the whole 0..1 range. CK3 heightmaps deliberately use only the bottom
            // of that range, so normalising against 1.0 would paint every map as coastal plain.
            float peak = MathF.Max(field.Range().Max, seaLevel + 1e-4f);
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            var rect = new Rectangle(0, 0, w, h);
            var bits = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);

            try
            {
                int stride = bits.Stride;
                nint scan0 = bits.Scan0;

                // Hillshade needs a gradient per unit of world distance, not per pixel. The
                // height difference between neighbouring pixels shrinks as 1/width when the
                // same terrain is sampled more finely, so the compensation is proportional to
                // width — dividing by it (the obvious-looking choice) double-counts and makes
                // high-resolution renders look artificially flat.
                float reliefScale = 220f * (MathF.Max(w, 1) / 512f)
                                  * (0.7f / MathF.Max(peak - seaLevel, 0.05f));

                // Rows are independent and write to disjoint scanlines, so this parallelises
                // cleanly. It was the one hot loop in the app still running on a single core,
                // which only started to show once full-resolution previews became possible.
                Parallel.For(0, h, () => new byte[stride], (y, _, row) =>
                {
                    for (int x = 0; x < w; x++)
                    {
                        float v = field[x, y];
                        byte r, g, b;

                        switch (mode)
                        {
                            case RenderMode.Greyscale:
                                byte lum = (byte)(Math.Clamp(v, 0f, 1f) * 255f);
                                r = g = b = lum;
                                break;

                            case RenderMode.LandSeaMask:
                                if (v > seaLevel) { r = 240; g = 235; b = 220; }
                                else { r = 30; g = 60; b = 110; }
                                break;

                            default:
                                (r, g, b) = Hypsometric(v, seaLevel, peak);
                                if (v > seaLevel && hillshade > 0f)
                                {
                                    float s = Shade(field, x, y, reliefScale);
                                    float f = 1f + (s - 1f) * hillshade;
                                    r = ClampByte(r * f); g = ClampByte(g * f); b = ClampByte(b * f);
                                }
                                break;
                        }

                        int o = x * 4;
                        row[o] = b; row[o + 1] = g; row[o + 2] = r; row[o + 3] = 255;
                    }
                    Marshal.Copy(row, 0, scan0 + y * stride, stride);
                    return row;
                }, _ => { });
            }
            finally
            {
                bmp.UnlockBits(bits);
            }

            return bmp;
        }

        private static (byte, byte, byte) Hypsometric(float v, float seaLevel, float peak)
        {
            if (v > seaLevel)
                return Sample(LandRamp, (v - seaLevel) / MathF.Max(peak - seaLevel, 1e-5f));

            // With a vanilla-style waterline the seabed is compressed into a very thin slice
            // of the range, so the depth ramp is gamma-lifted to keep bathymetry legible.
            // Display only — the exported values are untouched.
            float depth = (seaLevel - v) / MathF.Max(seaLevel, 1e-5f);
            return Sample(SeaRamp, MathF.Pow(Math.Clamp(depth, 0f, 1f), 0.45f));
        }

        private static (byte, byte, byte) Sample(Stop[] ramp, float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            for (int i = 1; i < ramp.Length; i++)
            {
                if (t > ramp[i].T) continue;
                var a = ramp[i - 1];
                var b = ramp[i];
                float k = (t - a.T) / MathF.Max(b.T - a.T, 1e-6f);
                return ((byte)(a.R + (b.R - a.R) * k),
                        (byte)(a.G + (b.G - a.G) * k),
                        (byte)(a.B + (b.B - a.B) * k));
            }
            var last = ramp[^1];
            return (last.R, last.G, last.B);
        }

        /// <summary>Lambertian shade from a light at azimuth 315 deg, altitude 45 deg.</summary>
        private static float Shade(HeightField f, int x, int y, float scale)
        {
            int xm = x > 0 ? x - 1 : x, xp = x < f.Width - 1 ? x + 1 : x;
            int ym = y > 0 ? y - 1 : y, yp = y < f.Height - 1 ? y + 1 : y;

            float dzdx = (f[xp, y] - f[xm, y]) * scale;
            float dzdy = (f[x, yp] - f[x, ym]) * scale;

            // Light direction (upper-left, 45 deg up), normalised.
            const float lx = -0.5f, ly = -0.5f, lz = 0.7071f;
            float nx = -dzdx, ny = -dzdy, nz = 1f;
            float len = MathF.Sqrt(nx * nx + ny * ny + 1f);

            float dot = (nx * lx + ny * ly + nz * lz) / len;
            return Math.Clamp(0.55f + dot * 0.75f, 0.25f, 1.6f);
        }

        private static byte ClampByte(float v) => (byte)Math.Clamp(v, 0f, 255f);
    }
}
