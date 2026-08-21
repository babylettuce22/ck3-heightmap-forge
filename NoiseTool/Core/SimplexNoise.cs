namespace NoiseTesting.Core
{
    /// <summary>
    /// Seeded 2D simplex noise plus the fractal helpers the pipeline is built on.
    /// Self-contained on purpose — no NuGet dependency to keep the project trivially buildable.
    /// Raw <see cref="Sample"/> output is roughly [-1, 1].
    /// </summary>
    public sealed class SimplexNoise
    {
        private const float F2 = 0.36602540378f; // 0.5 * (sqrt(3) - 1)
        private const float G2 = 0.21132486540f; // (3 - sqrt(3)) / 6

        private static readonly float[,] Grad2 =
        {
            { 1, 1 }, { -1, 1 }, { 1, -1 }, { -1, -1 },
            { 1, 0 }, { -1, 0 }, { 1, 0 }, { -1, 0 },
            { 0, 1 }, { 0, -1 }, { 0, 1 }, { 0, -1 },
        };

        private readonly byte[] _perm = new byte[512];
        private readonly byte[] _permMod12 = new byte[512];

        public SimplexNoise(int seed)
        {
            var p = new byte[256];
            for (int i = 0; i < 256; i++) p[i] = (byte)i;

            // Deterministic Fisher-Yates from the seed.
            uint state = (uint)seed * 747796405u + 2891336453u;
            for (int i = 255; i > 0; i--)
            {
                state ^= state << 13; state ^= state >> 17; state ^= state << 5;
                int j = (int)(state % (uint)(i + 1));
                (p[i], p[j]) = (p[j], p[i]);
            }

            for (int i = 0; i < 512; i++)
            {
                _perm[i] = p[i & 255];
                _permMod12[i] = (byte)(_perm[i] % 12);
            }
        }

        public float Sample(float x, float y)
        {
            float s = (x + y) * F2;
            int i = FastFloor(x + s);
            int j = FastFloor(y + s);

            float t = (i + j) * G2;
            float x0 = x - (i - t);
            float y0 = y - (j - t);

            int i1, j1;
            if (x0 > y0) { i1 = 1; j1 = 0; } else { i1 = 0; j1 = 1; }

            float x1 = x0 - i1 + G2;
            float y1 = y0 - j1 + G2;
            float x2 = x0 - 1f + 2f * G2;
            float y2 = y0 - 1f + 2f * G2;

            int ii = i & 255;
            int jj = j & 255;

            float n = 0f;

            float t0 = 0.5f - x0 * x0 - y0 * y0;
            if (t0 > 0f)
            {
                t0 *= t0;
                int g = _permMod12[ii + _perm[jj]];
                n += t0 * t0 * (Grad2[g, 0] * x0 + Grad2[g, 1] * y0);
            }

            float t1 = 0.5f - x1 * x1 - y1 * y1;
            if (t1 > 0f)
            {
                t1 *= t1;
                int g = _permMod12[ii + i1 + _perm[jj + j1]];
                n += t1 * t1 * (Grad2[g, 0] * x1 + Grad2[g, 1] * y1);
            }

            float t2 = 0.5f - x2 * x2 - y2 * y2;
            if (t2 > 0f)
            {
                t2 *= t2;
                int g = _permMod12[ii + 1 + _perm[jj + 1]];
                n += t2 * t2 * (Grad2[g, 0] * x2 + Grad2[g, 1] * y2);
            }

            return 70f * n;
        }

        /// <summary>Standard fractal brownian motion. Result is normalised back to roughly [-1, 1].</summary>
        public float Fbm(float x, float y, int octaves, float lacunarity, float gain)
        {
            float sum = 0f, amp = 1f, norm = 0f, fx = x, fy = y;
            for (int o = 0; o < octaves; o++)
            {
                sum += Sample(fx, fy) * amp;
                norm += amp;
                amp *= gain;
                fx *= lacunarity;
                fy *= lacunarity;
                // Offset each octave so they don't all share the origin's features.
                fx += 137.13f;
                fy += 91.71f;
            }
            return norm > 0f ? sum / norm : 0f;
        }

        /// <summary>
        /// Ridged multifractal — sharp crests instead of rolling hills.
        /// Not used by the base noise pass, but the mountain pass will want it.
        /// </summary>
        public float Ridged(float x, float y, int octaves, float lacunarity, float gain)
        {
            float sum = 0f, amp = 1f, norm = 0f, fx = x, fy = y;
            for (int o = 0; o < octaves; o++)
            {
                float v = 1f - MathF.Abs(Sample(fx, fy));
                sum += v * v * amp;
                norm += amp;
                amp *= gain;
                fx = fx * lacunarity + 137.13f;
                fy = fy * lacunarity + 91.71f;
            }
            return norm > 0f ? (sum / norm) * 2f - 1f : 0f;
        }

        private static int FastFloor(float v) => v >= 0 ? (int)v : (int)v - 1;
    }
}
