using System.Runtime.CompilerServices;

namespace NoiseTool.Core
{
    /// <summary>
    /// The currency of the pipeline: a single-channel float grid.
    ///
    /// Convention every stage relies on:
    ///   0.0 .. 1.0   is the full CK3 16-bit range (0 .. 65535 on export).
    ///   Values below <see cref="StageContext.SeaLevel"/> are ocean, above are land.
    /// Stages should keep values inside [0,1]; <see cref="Clamp01"/> is cheap insurance.
    /// </summary>
    public sealed class HeightField
    {
        public readonly int Width;
        public readonly int Height;
        public readonly float[] Data;

        public HeightField(int width, int height)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width), "HeightField dimensions must be positive.");
            Width = width;
            Height = height;
            Data = new float[(long)width * height <= int.MaxValue
                ? width * height
                : throw new ArgumentOutOfRangeException(nameof(width), "HeightField too large for a single array.")];
        }

        public float this[int x, int y]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Data[y * Width + x];
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => Data[y * Width + x] = value;
        }

        public HeightField Clone()
        {
            var copy = new HeightField(Width, Height);
            Array.Copy(Data, copy.Data, Data.Length);
            return copy;
        }

        public void Fill(float value) => Array.Fill(Data, value);

        public (float Min, float Max) Range()
        {
            float min = float.MaxValue, max = float.MinValue;
            foreach (float v in Data)
            {
                if (v < min) min = v;
                if (v > max) max = v;
            }
            return Data.Length == 0 ? (0f, 0f) : (min, max);
        }

        public void Clamp01()
        {
            var d = Data;
            for (int i = 0; i < d.Length; i++)
            {
                float v = d[i];
                d[i] = v < 0f ? 0f : (v > 1f ? 1f : v);
            }
        }

        /// <summary>Rescales the data so it spans exactly [0,1]. No-op on a flat field.</summary>
        public void NormalizeInPlace()
        {
            var (min, max) = Range();
            float span = max - min;
            if (span <= 1e-9f) return;
            float inv = 1f / span;
            var d = Data;
            for (int i = 0; i < d.Length; i++) d[i] = (d[i] - min) * inv;
        }

        /// <summary>
        /// Value at or below which <paramref name="fraction"/> of the field lies (0..1).
        /// Uses a strided sample for big fields — exact enough to place a coastline,
        /// and avoids sorting 33M floats every preview.
        /// </summary>
        public float Percentile(float fraction, int maxSamples = 1 << 21)
        {
            fraction = Math.Clamp(fraction, 0f, 1f);
            int stride = Math.Max(1, Data.Length / maxSamples);
            int count = (Data.Length + stride - 1) / stride;
            var samples = new float[count];
            for (int i = 0, s = 0; s < count; i += stride, s++) samples[s] = Data[i];
            return Selection.Quantile(samples, fraction);
        }

        /// <summary>Fraction of the field strictly above <paramref name="level"/>.</summary>
        public float FractionAbove(float level)
        {
            int n = 0;
            foreach (float v in Data) if (v > level) n++;
            return Data.Length == 0 ? 0f : (float)n / Data.Length;
        }

        /// <summary>
        /// Catmull-Rom resample. Slower than bilinear but keeps ridge lines crisp instead of
        /// rounding them off, which matters when magnifying eroded terrain several times over.
        /// </summary>
        /// <summary>
        /// Holds an interpolated value between the two samples it sits between.
        ///
        /// Catmull-Rom has negative lobes, so at a sharp rise it dips below the lower sample
        /// before climbing — ringing. On a heightmap that is not a cosmetic wobble: CK3 spends
        /// only 0.075 of the range below the waterline, so an undershoot at the foot of a
        /// mountain crosses it and the map grows a thin moat tracing every landform, which is
        /// what <c>Clamp01</c> cannot catch because the value never leaves [0, 1].
        ///
        /// Bounding to the bracketing pair makes the interpolation monotone between samples, so
        /// it can no longer invent a minimum or a maximum that is in none of the data. Where the
        /// curve was already well behaved — which is most of the map — this changes nothing, so
        /// the sharpness that makes Catmull-Rom worth using over bilinear survives.
        /// </summary>
        private static float Bounded(float value, float a, float b)
        {
            float lo = MathF.Min(a, b), hi = MathF.Max(a, b);
            return value < lo ? lo : (value > hi ? hi : value);
        }

        public HeightField ResampleCubic(int newWidth, int newHeight)
        {
            if (newWidth == Width && newHeight == Height) return Clone();
            var dst = new HeightField(newWidth, newHeight);
            float sx = (float)Width / newWidth;
            float sy = (float)Height / newHeight;

            Parallel.For(0, newHeight, y =>
            {
                float fy = (y + 0.5f) * sy - 0.5f;
                int y0 = (int)MathF.Floor(fy);
                float ty = fy - y0;
                int row = y * newWidth;

                Span<float> col = stackalloc float[4];

                for (int x = 0; x < newWidth; x++)
                {
                    float fx = (x + 0.5f) * sx - 0.5f;
                    int x0 = (int)MathF.Floor(fx);
                    float tx = fx - x0;

                    for (int j = 0; j < 4; j++)
                    {
                        int yy = Math.Clamp(y0 - 1 + j, 0, Height - 1) * Width;
                        float p0 = Data[yy + Math.Clamp(x0 - 1, 0, Width - 1)];
                        float p1 = Data[yy + Math.Clamp(x0, 0, Width - 1)];
                        float p2 = Data[yy + Math.Clamp(x0 + 1, 0, Width - 1)];
                        float p3 = Data[yy + Math.Clamp(x0 + 2, 0, Width - 1)];
                        col[j] = Bounded(CatmullRom(p0, p1, p2, p3, tx), p1, p2);
                    }

                    dst.Data[row + x] = Bounded(CatmullRom(col[0], col[1], col[2], col[3], ty), col[1], col[2]);
                }
            });
            return dst;
        }

        private static float CatmullRom(float p0, float p1, float p2, float p3, float t)
        {
            float t2 = t * t;
            float t3 = t2 * t;
            return 0.5f * ((2f * p1)
                         + (-p0 + p2) * t
                         + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2
                         + (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
        }

        /// <summary>
        /// Bilinear resample. Noise stages are resolution-independent so they don't need this,
        /// but later passes (erosion, detail injection) will want to work small and upscale.
        /// </summary>
        public HeightField Resample(int newWidth, int newHeight)
        {
            if (newWidth == Width && newHeight == Height) return Clone();
            var dst = new HeightField(newWidth, newHeight);
            float sx = (float)Width / newWidth;
            float sy = (float)Height / newHeight;

            Parallel.For(0, newHeight, y =>
            {
                float fy = (y + 0.5f) * sy - 0.5f;
                int y0 = (int)MathF.Floor(fy);
                float ty = fy - y0;
                int y0c = Math.Clamp(y0, 0, Height - 1);
                int y1c = Math.Clamp(y0 + 1, 0, Height - 1);
                int row = y * newWidth;

                for (int x = 0; x < newWidth; x++)
                {
                    float fx = (x + 0.5f) * sx - 0.5f;
                    int x0 = (int)MathF.Floor(fx);
                    float tx = fx - x0;
                    int x0c = Math.Clamp(x0, 0, Width - 1);
                    int x1c = Math.Clamp(x0 + 1, 0, Width - 1);

                    float a = Data[y0c * Width + x0c];
                    float b = Data[y0c * Width + x1c];
                    float c = Data[y1c * Width + x0c];
                    float d = Data[y1c * Width + x1c];

                    dst.Data[row + x] = (a + (b - a) * tx) + ((c + (d - c) * tx) - (a + (b - a) * tx)) * ty;
                }
            });
            return dst;
        }

        /// <summary>Converts to CK3's 16-bit range.</summary>
        public ushort[] ToUInt16()
        {
            var outp = new ushort[Data.Length];
            for (int i = 0; i < Data.Length; i++)
            {
                float v = Data[i];
                v = v < 0f ? 0f : (v > 1f ? 1f : v);
                outp[i] = (ushort)MathF.Round(v * 65535f);
            }
            return outp;
        }
    }
}
