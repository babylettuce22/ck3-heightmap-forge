using NoiseTesting.Core;
using NoiseTesting.Pipeline;

namespace NoiseTesting.Stages
{
    /// <summary>
    /// The other generator: lays down landmasses <i>and</i> their relief in one pass, shaping
    /// height directly from the noise value.
    ///
    /// <see cref="ContinentStage"/> is the default because separating the two is almost always
    /// better — relief that comes out of the coastline generator is relief no later stage can
    /// reason about. This one is kept for the cases where you want the terrain to inherit the
    /// continent noise: it costs one pass and no distance transform, and the plains it produces
    /// already have somewhere for water to run before any mountain stage exists.
    ///
    /// Approach, in order:
    ///   1. Progressively domain-warped fBm at continent frequency. The warp is what stops
    ///      noise from looking like noise — it gives coastlines the stretched, folded look
    ///      real ones have. It is applied per octave, with the displacement measured in that
    ///      octave's own wavelengths; warping every octave by one global offset shears the
    ///      fine detail across dozens of wavelengths and combs the terrain into stripes.
    ///   2. Optional high-frequency "fragmentation" layer that chews continents into archipelagos.
    ///   3. Optional edge falloff, for maps that should be ringed by ocean.
    ///   4. Percentile threshold so the requested land fraction comes out exact regardless
    ///      of what the noise happened to do, then separate curves for the land and ocean
    ///      sides of the waterline.
    ///
    /// Everything is sampled in normalised 0..1 map space, so a 1024px preview and an
    /// 8192px export are the same map — the export just resolves more detail.
    /// </summary>
    public sealed class BaseNoiseStage : PipelineStage
    {
        public override string DisplayName => "Base Noise";

        public override string Description =>
            "Domain-warped fractal noise shaped into continents, islands and ocean basins.";

        public override bool IsGenerator => true;

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new SeedParam
            {
                Key = "seed", Label = "Seed", Group = "Landmass", Default = 1337,
                Tooltip = "Reshuffles the whole map. Combined with the project master seed.",
            },
            new FloatParam
            {
                Key = "frequency", Label = "Continent Frequency", Group = "Landmass",
                Min = 0.3f, Max = 8f, Default = 1.8f, Decimals = 2,
                Tooltip = "Roughly how many continent-sized features fit across the map's height. "
                        + "Low = a few big landmasses, high = many small ones.",
            },
            new IntParam
            {
                Key = "octaves", Label = "Octaves", Group = "Landmass",
                Min = 1, Max = 12, Default = 8,
                Tooltip = "Detail levels. More octaves = finer coastal detail, slower to generate.",
            },
            new FloatParam
            {
                Key = "lacunarity", Label = "Lacunarity", Group = "Landmass",
                Min = 1.5f, Max = 3.5f, Default = 2.05f, Decimals = 2,
                Tooltip = "Frequency step between octaves. ~2 is natural; non-round values avoid grid artefacts.",
            },
            new FloatParam
            {
                Key = "gain", Label = "Persistence", Group = "Landmass",
                Min = 0.2f, Max = 0.8f, Default = 0.5f, Decimals = 2,
                Tooltip = "How much each octave contributes. High = rough and busy, low = smooth and rolling.",
            },

            new FloatParam
            {
                Key = "warpAmount", Label = "Warp Strength", Group = "Domain Warp",
                Min = 0f, Max = 1.5f, Default = 0.45f, Decimals = 2,
                Tooltip = "Displaces the sample position before reading noise. This is the main "
                        + "realism knob — 0 gives blobby noise, 0.4-0.6 gives folded, believable coasts.",
            },
            new FloatParam
            {
                Key = "warpFrequency", Label = "Warp Frequency", Group = "Domain Warp",
                Min = 0.1f, Max = 3f, Default = 0.5f, Decimals = 2,
                Tooltip = "Scale of the distortion relative to the detail it is distorting. "
                        + "Below 1 sweeps whole features into arcs; above 1 gives ragged, fjord-like edges.",
            },
            new IntParam
            {
                Key = "warpOctaves", Label = "Warp Octaves", Group = "Domain Warp",
                Min = 1, Max = 4, Default = 1,
                Tooltip = "Detail in the warp field itself. Costs a noise lookup per octave per level.",
            },

            new FloatParam
            {
                Key = "landFraction", Label = "Land Fraction", Group = "Land / Sea",
                Min = 0.02f, Max = 0.95f, Default = 0.30f, Decimals = 3,
                Tooltip = "Proportion of the map above the waterline. Enforced exactly by percentile "
                        + "thresholding, so changing other settings won't drift your land/sea balance.",
            },
            new FloatParam
            {
                Key = "fragmentation", Label = "Fragmentation", Group = "Land / Sea",
                Min = 0f, Max = 1f, Default = 0.15f, Decimals = 2,
                Tooltip = "Breaks coastlines up into islands and archipelagos without changing land fraction.",
            },
            new FloatParam
            {
                Key = "fragmentScale", Label = "Fragment Scale", Group = "Land / Sea",
                Min = 2f, Max = 14f, Default = 5f, Decimals = 1,
                Tooltip = "Size of the island-breaking detail, relative to continent frequency.",
            },
            new FloatParam
            {
                Key = "landCurve", Label = "Land Profile", Group = "Land / Sea",
                Min = 0.4f, Max = 3.5f, Default = 1.7f, Decimals = 2,
                Tooltip = "Above 1 pushes land toward low, flat plains with rarer highlands — "
                        + "which is what real continents look like. Below 1 makes everything a plateau.",
            },
            new FloatParam
            {
                Key = "oceanCurve", Label = "Ocean Profile", Group = "Land / Sea",
                Min = 0.1f, Max = 3.5f, Default = 0.3f, Decimals = 2,
                Tooltip = "Below 1 drops the seabed to black within a short distance of the shore, "
                        + "which is how vanilla CK3 looks. Above 1 gives a wide continental shelf.",
            },
            new FloatParam
            {
                Key = "maxLand", Label = "Peak Height", Group = "Land / Sea",
                Min = 0.1f, Max = 1f, Default = 0.45f, Decimals = 3,
                Tooltip = "Highest value this pass will output. Kept well under 1 so the mountain "
                        + "and detail passes later in the pipeline still have headroom.",
            },
            new FloatParam
            {
                Key = "minOcean", Label = "Ocean Floor", Group = "Land / Sea",
                Min = 0f, Max = 0.9f, Default = 0f, Decimals = 3,
                Tooltip = "Lowest value this pass will output, as a fraction of sea level. "
                        + "0 means the deep ocean is genuinely pure black, as in vanilla.",
            },

            new EnumParam
            {
                Key = "edgeMode", Label = "Edge Falloff", Group = "Map Edges",
                Options = new[] { "None", "All Sides", "Left / Right", "Top / Bottom" },
                Default = 0,
                Tooltip = "Forces ocean at the map borders. CK3 maps usually want 'None' or "
                        + "'Top / Bottom' so land can run off the sides.",
            },
            new FloatParam
            {
                Key = "edgeMargin", Label = "Falloff Width", Group = "Map Edges",
                Min = 0.01f, Max = 0.5f, Default = 0.12f, Decimals = 3,
                Tooltip = "How far in from the border the falloff reaches, as a fraction of map size.",
            },
            new FloatParam
            {
                Key = "edgeStrength", Label = "Falloff Strength", Group = "Map Edges",
                Min = 0f, Max = 2f, Default = 1f, Decimals = 2,
            },

            new BoolParam
            {
                Key = "aspectCorrect", Label = "Aspect-Correct Sampling", Group = "Map Edges",
                Default = true,
                Tooltip = "Keeps features round on non-square maps. Turn off to deliberately "
                        + "stretch continents along one axis.",
            },
        };

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            var p = Params;
            int w = ctx.Width, h = ctx.Height;

            int seed = ctx.SeedFor("base") ^ p.GetInt("seed");
            var baseNoise = new SimplexNoise(seed);
            var warpX = new SimplexNoise(seed + 7717);
            var warpY = new SimplexNoise(seed + 33191);
            var fragNoise = new SimplexNoise(seed + 51103);

            float freq = p.GetFloat("frequency");
            int octaves = p.GetInt("octaves");
            float lacunarity = p.GetFloat("lacunarity");
            float gain = p.GetFloat("gain");

            float warpAmount = p.GetFloat("warpAmount");
            float warpFreq = p.GetFloat("warpFrequency");
            int warpOctaves = p.GetInt("warpOctaves");

            float fragmentation = p.GetFloat("fragmentation");
            float fragFreq = freq * p.GetFloat("fragmentScale");

            int edgeMode = p.GetInt("edgeMode");
            float edgeMargin = p.GetFloat("edgeMargin");
            float edgeStrength = p.GetFloat("edgeStrength");

            bool aspectCorrect = p.GetBool("aspectCorrect");
            float xScale = aspectCorrect ? ctx.Aspect : 1f;

            // Preview runs don't benefit from octaves finer than a pixel, so trim them.
            if (ctx.IsPreview)
            {
                int useful = (int)MathF.Ceiling(MathF.Log2(MathF.Max(w, h) / MathF.Max(freq, 0.1f)));
                octaves = Math.Clamp(Math.Min(octaves, useful), 1, octaves);
            }

            var field = new HeightField(w, h);

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                float ny = (y + 0.5f) / h;
                int row = y * w;

                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;

                    float sx = nx * freq * xScale;
                    float sy = ny * freq;

                    float v = TerrainNoise.WarpedFbm(baseNoise, warpX, warpY, sx, sy,
                                                     octaves, lacunarity, gain,
                                                     warpAmount, warpFreq, warpOctaves);

                    if (fragmentation > 0f)
                    {
                        float f = fragNoise.Fbm(nx * fragFreq * xScale, ny * fragFreq, 3, 2.07f, 0.55f);
                        v += f * fragmentation * 0.6f;
                    }

                    if (edgeMode != 0 && edgeStrength > 0f)
                        v -= TerrainNoise.EdgeFalloff(nx, ny, edgeMode, edgeMargin) * edgeStrength;

                    field.Data[row + x] = v;
                }
            });

            ctx.Cancellation.ThrowIfCancellationRequested();
            Remap(field, ctx, p);
            return field;
        }

        /// <summary>
        /// Places the waterline at the requested land fraction, then shapes each side
        /// independently so land gets a plains-dominated profile and ocean gets a shelf.
        /// </summary>
        private static void Remap(HeightField field, StageContext ctx, ParamSet p)
        {
            float landFraction = p.GetFloat("landFraction");
            float landCurve = p.GetFloat("landCurve");
            float oceanCurve = p.GetFloat("oceanCurve");
            float maxLand = p.GetFloat("maxLand");
            float minOcean = p.GetFloat("minOcean");

            float sea = Math.Clamp(ctx.SeaLevel, 0.01f, 0.99f);
            float threshold = field.Percentile(1f - landFraction);
            var (min, max) = field.Range();

            float landSpan = MathF.Max(max - threshold, 1e-6f);
            float oceanSpan = MathF.Max(threshold - min, 1e-6f);

            float landTop = MathF.Max(maxLand, sea + 0.01f);
            float oceanFloor = sea * Math.Clamp(minOcean, 0f, 0.99f);

            float landRange = landTop - sea;
            float oceanRange = sea - oceanFloor;

            var d = field.Data;
            Parallel.For(0, Environment.ProcessorCount, worker =>
            {
                int chunk = (d.Length + Environment.ProcessorCount - 1) / Environment.ProcessorCount;
                int start = worker * chunk;
                int end = Math.Min(start + chunk, d.Length);

                for (int i = start; i < end; i++)
                {
                    float v = d[i];
                    if (v > threshold)
                    {
                        float u = (v - threshold) / landSpan;         // 0 at coast, 1 at highest
                        d[i] = sea + MathF.Pow(u, landCurve) * landRange;
                    }
                    else
                    {
                        float u = (threshold - v) / oceanSpan;        // 0 at coast, 1 at deepest
                        d[i] = sea - MathF.Pow(u, oceanCurve) * oceanRange;
                    }
                }
            });

            field.Clamp01();
        }
    }
}
