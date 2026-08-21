namespace NoiseTesting.Core
{
    /// <summary>
    /// Exact Euclidean distance transform, Felzenszwalb &amp; Huttenlocher's separable
    /// lower-envelope algorithm. Linear in the number of cells and independent of how far the
    /// distances reach, which matters here: a chamfer or flood-fill approximation accumulates
    /// error over the hundreds of cells between a continental interior and its coast, and that
    /// is precisely the range the terrain stages want to measure.
    ///
    /// Everything in this class works in <b>cells</b>. Callers that need the pipeline's
    /// normalised space divide by the field height — see <see cref="ToCoast"/>, which is the
    /// form stages should prefer, since a 1024px preview and an 8192px export then agree.
    /// </summary>
    public static class DistanceField
    {
        /// <summary>
        /// Stand-in for infinity in the parabola arithmetic. Real infinities produce inf-inf
        /// NaNs in the intersection formula; this is large enough that no true distance can
        /// reach it and small enough to stay exact in double.
        /// </summary>
        private const float Far = 1e12f;

        /// <summary>
        /// Signed distance from every cell to the <b>boundary</b> of <paramref name="inside"/>,
        /// in cells: positive within the set, negative outside it, zero on the boundary itself.
        ///
        /// The raw transform measures centre to centre, which puts the nearest opposite cell at
        /// 1 and leaves no cell reading 0 — the boundary falls in the half-cell gap between the
        /// two. Half a cell is subtracted from each side to move the zero onto that gap, so a
        /// land cell touching the sea reads +0.5 and the sea cell facing it reads -0.5.
        ///
        /// That correction is not cosmetic. Without it, thresholding at ±r erodes r rings but
        /// dilates only r-1, so any erode/dilate round trip loses a ring of land every time and
        /// a cleanup pass silently shrinks every continent.
        /// </summary>
        public static float[] Signed(bool[] inside, int width, int height)
        {
            // Distance out of the set, and distance into it, are two transforms with the
            // seed sets swapped.
            float[] toOutside = SquaredDistance(inside, width, height, seedWhen: false);
            float[] toInside = SquaredDistance(inside, width, height, seedWhen: true);

            // An all-land or all-ocean field leaves one transform with no seeds at all; its
            // distances are the Far sentinel, which would come back as 1e6 cells.
            float cap = width + height;

            var result = new float[inside.Length];
            Parallel.For(0, result.Length, i =>
            {
                float d = inside[i]
                    ? MathF.Sqrt(toOutside[i]) - 0.5f
                    : 0.5f - MathF.Sqrt(toInside[i]);
                result[i] = Math.Clamp(d, -cap, cap);
            });
            return result;
        }

        /// <summary>
        /// Signed distance from the waterline in <b>normalised</b> units, where 1.0 is the
        /// height of the map: positive on land, negative at sea. This is the resolution
        /// independent form — the same coastline gives the same numbers at preview and at
        /// export size.
        /// </summary>
        public static float[] ToCoast(HeightField field, float seaLevel)
        {
            var land = new bool[field.Data.Length];
            for (int i = 0; i < land.Length; i++) land[i] = field.Data[i] > seaLevel;

            var d = Signed(land, field.Width, field.Height);
            float inv = 1f / field.Height;
            for (int i = 0; i < d.Length; i++) d[i] *= inv;
            return d;
        }

        /// <summary>
        /// Squared distance from every cell to the nearest cell whose mask value equals
        /// <paramref name="seedWhen"/>. Squared because the two separable passes compose in
        /// that space; take the root once at the end.
        /// </summary>
        public static float[] SquaredDistance(bool[] mask, int width, int height, bool seedWhen)
        {
            var d = new float[mask.Length];
            Parallel.For(0, d.Length, i => d[i] = mask[i] == seedWhen ? 0f : Far);

            int longest = Math.Max(width, height);

            Parallel.For(0, height, () => new Scratch(longest), (y, _, s) =>
            {
                int row = y * width;
                for (int x = 0; x < width; x++) s.F[x] = d[row + x];
                Envelope(s, width);
                for (int x = 0; x < width; x++) d[row + x] = s.D[x];
                return s;
            }, _ => { });

            // The column pass walks memory with a stride of a whole row, so a naive
            // column-at-a-time gather touches one useful float per cache line and then throws
            // the line away. Doing a block of adjacent columns together makes every gather and
            // scatter read a contiguous run instead, which is most of the cost of this class.
            int blocks = (width + ColumnBlock - 1) / ColumnBlock;
            Parallel.For(0, blocks, () => new Lanes(longest), (b, _, lanes) =>
            {
                int x0 = b * ColumnBlock;
                int n = Math.Min(ColumnBlock, width - x0);

                for (int y = 0; y < height; y++)
                {
                    int row = y * width + x0;
                    for (int c = 0; c < n; c++) lanes[c].F[y] = d[row + c];
                }

                for (int c = 0; c < n; c++) Envelope(lanes[c], height);

                for (int y = 0; y < height; y++)
                {
                    int row = y * width + x0;
                    for (int c = 0; c < n; c++) d[row + c] = lanes[c].D[y];
                }

                return lanes;
            }, _ => { });

            return d;
        }

        /// <summary>
        /// Columns transformed together. Eight lanes of a 9216-tall map is about 1.5 MB of
        /// buffers per worker, which is the point where more lanes stop paying for themselves.
        ///
        /// Worth nothing at preview sizes, where the field still fits in cache — measured at
        /// 8.4 Mcell it is about 20% off the whole transform, and the gap widens with the row
        /// length, which is exactly the direction a CK3-resolution map goes.
        /// </summary>
        private const int ColumnBlock = 8;

        /// <summary>
        /// One-dimensional transform: the lower envelope of the parabolas rooted at each
        /// sample, evaluated back onto the grid. <c>v</c> holds the parabolas that are part of
        /// the envelope and <c>z</c> the positions where consecutive ones cross.
        /// </summary>
        private static void Envelope(Scratch s, int n)
        {
            float[] f = s.F, dst = s.D;
            int[] v = s.V;
            double[] z = s.Z;

            int k = 0;
            v[0] = 0;
            z[0] = double.NegativeInfinity;
            z[1] = double.PositiveInfinity;

            for (int q = 1; q < n; q++)
            {
                double fq = f[q] + (double)q * q;
                double cross;

                // Pop parabolas that the new one has hidden entirely. z[0] is -infinity and
                // cross is always finite, so this terminates at k == 0 without a bounds test.
                while (true)
                {
                    int vk = v[k];
                    cross = (fq - (f[vk] + (double)vk * vk)) / (2.0 * (q - vk));
                    if (cross > z[k]) break;
                    k--;
                }

                k++;
                v[k] = q;
                z[k] = cross;
                z[k + 1] = double.PositiveInfinity;
            }

            k = 0;
            for (int q = 0; q < n; q++)
            {
                while (z[k + 1] < q) k++;
                int vk = v[k];
                double dq = q - vk;
                dst[q] = (float)(dq * dq + f[vk]);
            }
        }

        /// <summary>A worker's set of <see cref="ColumnBlock"/> line buffers.</summary>
        private sealed class Lanes
        {
            private readonly Scratch[] _lanes;

            public Lanes(int n)
            {
                _lanes = new Scratch[ColumnBlock];
                for (int i = 0; i < ColumnBlock; i++) _lanes[i] = new Scratch(n);
            }

            public Scratch this[int i] => _lanes[i];
        }

        /// <summary>Per-worker line buffers, so the parallel passes allocate once each.</summary>
        private sealed class Scratch
        {
            public readonly float[] F;
            public readonly float[] D;
            public readonly int[] V;
            public readonly double[] Z;

            public Scratch(int n)
            {
                F = new float[n];
                D = new float[n];
                V = new int[n];
                Z = new double[n + 1];
            }
        }
    }
}
