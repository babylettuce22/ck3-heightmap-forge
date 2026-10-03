using System.Numerics;

namespace NoiseTool.Core
{
    /// <summary>
    /// Finds isolated land components and turns them into sea. Shared by the Forge's Remove Tiny
    /// Islands stage and the CK3 generator, so the two decide exactly the same pixels.
    ///
    /// <b>Whole components, never morphology.</b> An island goes only when the entire 8-connected
    /// piece of land it belongs to qualifies. A peninsula, an isthmus one pixel wide or a speck
    /// joined diagonally to a continent is part of the continent and is never touched, which is
    /// what an open/close pass (ContinentStage's Minimum Feature Size) cannot promise. Diagonal
    /// contact counts as connection on purpose: it is the conservative choice, joining more land
    /// into bigger components that are less likely to qualify. Lakes are water and are left alone;
    /// an islet inside a lake is still an islet.
    ///
    /// <b>Size is relative to the map.</b> <see cref="Cutoff"/> takes an area in pixels of a
    /// <see cref="ReferenceWidth"/>x<see cref="ReferenceHeight"/> map and scales it by the actual
    /// area, so the same island qualifies at every resolution and a preview agrees with its export
    /// as far as a preview can resolve the island at all.
    ///
    /// <b>Memory.</b> Two bitsets (land, visited) at one bit a pixel, a BFS queue whose size is a
    /// wavefront rather than a component, and the pixel list of a component only while it is still
    /// small enough to qualify. No label image: an int per pixel is 680 MB at 18432x9216.
    /// </summary>
    public static class IslandCleanup
    {
        public const int ReferenceWidth = 4096;
        public const int ReferenceHeight = 2048;

        /// <summary>
        /// How far below the waterline, in 16-bit units, a removed island's seabed must sit. CK3
        /// classifies water against <see cref="Ck3.WaterLevel16"/> but draws the water plane lower,
        /// at about 3932 (the define's 0.06), so seabed between the two is legally sea and renders
        /// as surfaced mud. Four 0-255 steps puts the cap at 3855, under the drawn plane.
        /// </summary>
        public const int SurfaceMargin16 = 4 * Ck3.Step255;

        /// <summary>What a cleanup did, for the log and the status bar.</summary>
        public readonly record struct Report(int Islands, long Pixels, double Cutoff, int Width, int Height)
        {
            public override string ToString() =>
                Cutoff < 1
                    ? $"no island qualifies at {Width}x{Height} (cutoff {Cutoff:0.##} px is under one pixel)"
                    : $"removed {Islands:N0} islands ({Pixels:N0} px) of {MaxArea(Cutoff):N0} px or fewer at {Width}x{Height}";
        }

        /// <summary>
        /// The removal cutoff in pixels at this resolution: <paramref name="referencePixels"/> on a
        /// 4096x2048 map, scaled by the actual map area. Doubling both dimensions quadruples it.
        /// Compared unrounded, so below one pixel nothing qualifies.
        /// </summary>
        public static double Cutoff(double referencePixels, int width, int height)
            => Math.Max(0, referencePixels) * ((double)width / ReferenceWidth) * ((double)height / ReferenceHeight);

        /// <summary>Largest whole component area that is at or below <paramref name="cutoff"/>.</summary>
        public static long MaxArea(double cutoff) => cutoff < 1 ? 0 : (long)Math.Floor(cutoff);

        public static int WordsPerRow(int width) => (width + 63) >> 6;

        /// <summary>Land as the 16-bit export reads it: strictly above <paramref name="water16"/>.</summary>
        public static ulong[] LandBits(ushort[] heights, int width, int height, int water16)
        {
            int wpr = WordsPerRow(width);
            var bits = new ulong[(long)wpr * height];

            // Padded per row, so each row's words are written by exactly one thread.
            Parallel.For(0, height, y =>
            {
                long row = (long)y * width, words = (long)y * wpr;
                for (int x = 0; x < width; x++)
                    if (heights[row + x] > water16) bits[words + (x >> 6)] |= 1UL << (x & 63);
            });
            return bits;
        }

        /// <summary>
        /// Land in a normalised field, decided by the same rounding the export applies, so a cell a
        /// hair above <paramref name="seaLevel"/> that rounds onto the waterline counts as water
        /// here exactly as it will in heightmap.png. At CK3's own sea level this is
        /// <see cref="Ck3.IsLand"/>.
        /// </summary>
        public static ulong[] LandBits(float[] heights, int width, int height, float seaLevel)
        {
            int sea16 = (int)MathF.Round(seaLevel * 65535f);
            int wpr = WordsPerRow(width);
            var bits = new ulong[(long)wpr * height];

            Parallel.For(0, height, y =>
            {
                long row = (long)y * width, words = (long)y * wpr;
                for (int x = 0; x < width; x++)
                    if ((int)MathF.Round(heights[row + x] * 65535f) > sea16)
                        bits[words + (x >> 6)] |= 1UL << (x & 63);
            });
            return bits;
        }

        /// <summary>
        /// Every 8-connected land component of at most <paramref name="maxArea"/> pixels, as flat
        /// pixel indices, that <paramref name="accept"/> (when given) also agrees to remove.
        /// Components that touch the map edge are treated like any other: the generator's worlds
        /// have nothing beyond the edge, so a speck there is still a speck.
        /// </summary>
        public static List<int[]> Find(ulong[] land, int width, int height, long maxArea,
            Func<int[], bool>? accept, CancellationToken ct)
        {
            var found = new List<int[]>();
            if (maxArea <= 0) return found;

            int wpr = WordsPerRow(width);
            var visited = new ulong[land.LongLength];
            var queue = new Queue<int>();
            var pixels = new List<int>();

            bool IsUnvisitedLand(int x, int y)
            {
                long w = (long)y * wpr + (x >> 6);
                ulong bit = 1UL << (x & 63);
                return (land[w] & bit) != 0 && (visited[w] & bit) == 0;
            }

            void Visit(int x, int y)
            {
                visited[(long)y * wpr + (x >> 6)] |= 1UL << (x & 63);
                queue.Enqueue(y * width + x);
            }

            for (int y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                long rowWords = (long)y * wpr;

                for (int w = 0; w < wpr; w++)
                {
                    // Skip whole words with nothing left to start from; re-read after every
                    // traversal, which marks bits in this word as it goes.
                    ulong pending;
                    while ((pending = land[rowWords + w] & ~visited[rowWords + w]) != 0)
                    {
                        int x0 = (w << 6) + BitOperations.TrailingZeroCount(pending);

                        long area = 0;
                        bool small = true;
                        pixels.Clear();
                        Visit(x0, y);

                        while (queue.Count > 0)
                        {
                            int i = queue.Dequeue();
                            area++;
                            if (small)
                            {
                                if (area <= maxArea) pixels.Add(i);
                                else { small = false; pixels.Clear(); }
                            }
                            if ((area & 0xFFFFF) == 0) ct.ThrowIfCancellationRequested();

                            int cx = i % width, cy = i / width;
                            for (int dy = -1; dy <= 1; dy++)
                            {
                                int ny = cy + dy;
                                if ((uint)ny >= (uint)height) continue;
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    int nx = cx + dx;
                                    if ((dx | dy) == 0 || (uint)nx >= (uint)width) continue;
                                    if (IsUnvisitedLand(nx, ny)) Visit(nx, ny);
                                }
                            }
                        }

                        if (!small) continue;
                        var island = pixels.ToArray();
                        if (accept is null || accept(island)) found.Add(island);
                    }
                }
            }

            pixels.Clear();
            pixels.TrimExcess();
            return found;
        }

        /// <summary>
        /// Sinks each island to real seabed: the median of the water ringing it, capped
        /// <see cref="SurfaceMargin16"/> under the waterline. Flattening onto the waterline would
        /// leave every removed island as a patch of surfaced mud. Every pixel outside the islands
        /// is left exactly as it was. Returns the number of pixels written.
        /// </summary>
        public static long Fill(ushort[] heights, int width, int height, ulong[] land,
            List<int[]> islands, int water16)
        {
            int cap = Math.Max(0, water16 - SurfaceMargin16);
            long written = 0;
            var ring = new List<float>();

            foreach (var island in islands)
            {
                Ring(island, width, height, land, ring, i => heights[i]);
                ushort seabed = (ushort)Math.Min(cap, ring.Count == 0 ? cap : (int)Median(ring));
                foreach (int i in island) heights[i] = seabed;
                written += island.Length;
            }
            return written;
        }

        /// <inheritdoc cref="Fill(ushort[], int, int, ulong[], List{int[]}, int)"/>
        public static long Fill(float[] heights, int width, int height, ulong[] land,
            List<int[]> islands, float seaLevel)
        {
            int sea16 = (int)MathF.Round(seaLevel * 65535f);
            float cap = Math.Max(0, sea16 - SurfaceMargin16) / 65535f;
            long written = 0;
            var ring = new List<float>();

            foreach (var island in islands)
            {
                Ring(island, width, height, land, ring, i => heights[i]);
                float seabed = Math.Min(cap, ring.Count == 0 ? cap : Median(ring));
                foreach (int i in island) heights[i] = seabed;
                written += island.Length;
            }
            return written;
        }

        /// <summary>
        /// The water pixels touching an island. Because a component is maximal under 8-connection,
        /// every land 8-neighbour belongs to the island itself, so "water neighbour" is the ring.
        /// A pixel can be counted once per island pixel it touches; the median does not mind.
        /// </summary>
        private static void Ring(int[] island, int width, int height, ulong[] land, List<float> ring,
            Func<int, float> sample)
        {
            int wpr = WordsPerRow(width);
            ring.Clear();
            foreach (int i in island)
            {
                int cx = i % width, cy = i / width;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = cy + dy;
                    if ((uint)ny >= (uint)height) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = cx + dx;
                        if ((dx | dy) == 0 || (uint)nx >= (uint)width) continue;
                        if ((land[(long)ny * wpr + (nx >> 6)] & (1UL << (nx & 63))) != 0) continue;
                        ring.Add(sample(ny * width + nx));
                    }
                }
            }
        }

        private static float Median(List<float> values)
        {
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(values);
            return Selection.NthSmallest(span, span.Length / 2);
        }
    }
}
