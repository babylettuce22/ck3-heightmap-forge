namespace NoiseTesting.Core
{
    /// <summary>
    /// Order statistics without sorting.
    ///
    /// Placing a coastline or a mountain belt means asking for one value: the height below
    /// which some fraction of the map lies. Sorting the whole field to read a single element
    /// out of the middle does hundreds of times more work than the question needs — and this
    /// runs on every preview, so it was one of the larger costs in the pipeline.
    /// </summary>
    public static class Selection
    {
        /// <summary>
        /// The <paramref name="k"/>-th smallest value, zero-based. Reorders
        /// <paramref name="values"/> in the process; pass a scratch copy if the order matters.
        ///
        /// Quickselect with a median-of-three pivot and three-way partitioning. Three-way
        /// because fields are full of runs of identical values — a flat plateau, a clamped
        /// ocean floor — and two-way partitioning degrades badly on those, which is precisely
        /// the input this gets handed.
        /// </summary>
        public static float NthSmallest(Span<float> values, int k)
        {
            if (values.Length == 0) return 0f;
            k = Math.Clamp(k, 0, values.Length - 1);

            int lo = 0, hi = values.Length - 1;

            // Quickselect is linear in the expected case but quadratic in the worst one. Rather
            // than trust the input, fall back to a sort if the partitions stop making progress
            // — the same insurance introselect carries.
            int budget = 3 * (int)MathF.Ceiling(MathF.Log2(MathF.Max(values.Length, 2))) + 8;

            while (lo < hi)
            {
                if (budget-- < 0)
                {
                    values.Slice(lo, hi - lo + 1).Sort();
                    return values[k];
                }

                float pivot = MedianOfThree(values, lo, hi);

                int lt = lo, gt = hi, i = lo;
                while (i <= gt)
                {
                    float v = values[i];
                    if (v < pivot) Swap(values, lt++, i++);
                    else if (v > pivot) Swap(values, i, gt--);
                    else i++;
                }

                // Everything in [lt, gt] equals the pivot, so landing there is the answer.
                if (k < lt) hi = lt - 1;
                else if (k > gt) lo = gt + 1;
                else return pivot;
            }

            return values[lo];
        }

        /// <summary>Value at or below which <paramref name="fraction"/> of the data lies.</summary>
        public static float Quantile(Span<float> values, float fraction)
        {
            if (values.Length == 0) return 0f;
            int idx = (int)MathF.Round(Math.Clamp(fraction, 0f, 1f) * (values.Length - 1));
            return NthSmallest(values, idx);
        }

        private static float MedianOfThree(Span<float> v, int lo, int hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            float a = v[lo], b = v[mid], c = v[hi];
            if (a > b) (a, b) = (b, a);
            if (b > c) b = a > c ? a : c;
            return b;
        }

        private static void Swap(Span<float> v, int i, int j) => (v[i], v[j]) = (v[j], v[i]);
    }
}
