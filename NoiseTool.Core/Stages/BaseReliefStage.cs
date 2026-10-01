using NoiseTool.Core;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// The ground layer: broad, low undulation laid straight onto the plateau Continents
    /// produces, so land nothing else touches still has a surface.
    ///
    /// Continents answers "where is land" and nothing else — every land cell comes out at one
    /// exact height. Ridges raises the belts it picks, Hills fills the flats it finds, and
    /// between them a good deal of ground is left at that literal plateau value. In game a
    /// dead-level province reads as a bug: no hillshading, no drainage, no sense that the
    /// terrain was ever anywhere.
    ///
    /// This is deliberately the dullest stage in the project. It is not a second hill pass and
    /// should not be tuned into one — the distinction that matters is:
    ///
    ///   * <see cref="HillStage"/> is <i>selective</i>. It measures local slope, applies only
    ///     where the ground is flat, and varies from region to region, which is what makes
    ///     downs read as a landform.
    ///   * This applies <i>everywhere</i>, unconditionally, at a fraction of the amplitude. It
    ///     is not a landform at all; it is the absence of perfect flatness. Mountains get it
    ///     too, where it vanishes under relief an order of magnitude larger.
    ///
    /// So it belongs immediately after the generator, underneath everything else. Ridges and
    /// Hills then have real ground to sit on rather than a table, and elevation-following
    /// controls have a signal to discriminate on again.
    ///
    /// Zero-mean, so it does not shift the land fraction or the mean elevation — it only stops
    /// the map from having a single most-common height.
    /// </summary>
    public sealed class BaseReliefStage : PipelineStage
    {
        public override string DisplayName => "Base Relief";

        public override string Description =>
            "Broad, gentle undulation over all land, so ground no other stage touches "
            + "isn't perfectly flat.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new SeedParam
            {
                Key = "seed", Label = "Seed", Group = "Base Relief", Default = 4242,
                Tooltip = "Reshuffles the undulation without touching anything else.",
            },
            new FloatParam
            {
                // Sits in the gap between Continent Frequency (~1.8) and Hill Frequency (~30):
                // large enough that a province spans only part of one swell, small enough that
                // it never competes with the hills for the same scale.
                Key = "frequency", Label = "Relief Frequency", Group = "Base Relief",
                Min = 0.5f, Max = 40f, Default = 8f, Decimals = 2,
                Tooltip = "How many broad swells fit across the map's height. Keep it well "
                        + "below the hill frequency — this is the ground the hills sit on, "
                        + "not another set of hills.",
            },
            new IntParam
            {
                Key = "octaves", Label = "Octaves", Group = "Base Relief",
                Min = 1, Max = 10, Default = 5,
                Tooltip = "Detail levels. Five carries the swell down to a scale the hill pass "
                        + "and erosion can still work with.",
            },
            new FloatParam
            {
                Key = "gain", Label = "Persistence", Group = "Base Relief",
                Min = 0.2f, Max = 0.8f, Default = 0.5f, Decimals = 2,
                Tooltip = "How much each octave contributes. Low is long smooth swells, high "
                        + "adds fine roughness on top of them.",
            },
            new FloatParam
            {
                Key = "warp", Label = "Warp", Group = "Base Relief",
                Min = 0f, Max = 1f, Default = 0.35f, Decimals = 2,
                Tooltip = "Per-octave domain warp. Stops the undulation reading as an even "
                        + "grid of blobs.",
            },

            new FloatParam
            {
                // An order of magnitude under Hill Height on purpose. At the default plateau
                // (0.21) and sea level (0.075) the land range is about 0.135, so 0.025 moves
                // ground by under a fifth of it: clearly not flat, clearly not a landform.
                Key = "amplitude", Label = "Relief Height", Group = "Placement",
                Min = 0f, Max = 0.2f, Default = 0.025f, Decimals = 3,
                Tooltip = "Height added and removed at a full swell, in 0..1 map units. Should "
                        + "stay far below Hill Height — relief that competes with the hills "
                        + "costs the map its sense of scale, the same way hills competing with "
                        + "ranges does.",
            },
            new FloatParam
            {
                // The coastal ramp is short and steep — it spends the whole land range over a
                // few thousandths of the map — so anything applied to it uniformly rumples the
                // first cells of every beach. Fading on height above the waterline costs no
                // distance transform and bites exactly there: inland, where Continents leaves
                // every cell on one plateau, the fade is wide open everywhere.
                Key = "shoreFade", Label = "Shore Fade", Group = "Placement",
                Min = 0f, Max = 0.1f, Default = 0.02f, Decimals = 3,
                Tooltip = "Land within this much of the waterline gets proportionally less "
                        + "relief, fading to none at the coast, so the shoreline keeps the "
                        + "clean taper the generator gave it. 0 applies relief right up to "
                        + "the water's edge.",
            },

            new BoolParam
            {
                Key = "landOnly", Label = "Land Only", Group = "Bounds", Default = true,
                Tooltip = "Leaves the seabed flat. Turn off for a textured ocean floor.",
            },
        };

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);

            var p = Params;
            int w = ctx.Width, h = ctx.Height;

            int seed = ctx.SeedFor("baseRelief") ^ p.GetInt("seed");
            var noise = new SimplexNoise(seed);
            var warpX = new SimplexNoise(seed + 4513);
            var warpY = new SimplexNoise(seed + 27691);

            float freq = p.GetFloat("frequency");
            int octaves = p.GetInt("octaves");
            float gain = p.GetFloat("gain");
            float warp = p.GetFloat("warp");

            float amplitude = p.GetFloat("amplitude");
            float shoreFade = p.GetFloat("shoreFade");
            bool landOnly = p.GetBool("landOnly");

            float sea = ctx.SeaLevel;
            float xScale = ctx.Aspect;

            var result = new HeightField(w, h);

            if (amplitude <= 0f)
            {
                Array.Copy(input.Data, result.Data, input.Data.Length);
                return result;
            }

            // Octaves finer than a preview cell cost time and show nothing. The export still
            // runs all of them, and because sampling is in normalised space the two agree at
            // every scale the preview can actually resolve.
            if (ctx.IsPreview)
            {
                int useful = (int)MathF.Ceiling(MathF.Log2(MathF.Max(w, h) / MathF.Max(freq, 0.1f)));
                octaves = Math.Clamp(Math.Min(octaves, useful), 1, octaves);
            }

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                float ny = (y + 0.5f) / h;
                int row = y * w;

                for (int x = 0; x < w; x++)
                {
                    int i = row + x;
                    float height = input.Data[i];
                    bool land = height > sea;

                    if (landOnly && !land)
                    {
                        result.Data[i] = height;
                        continue;
                    }

                    float amp = amplitude;
                    if (land && shoreFade > 0f)
                    {
                        amp *= TerrainNoise.SmoothRamp((height - sea) / shoreFade);
                        if (amp <= 0f)
                        {
                            result.Data[i] = height;
                            continue;
                        }
                    }

                    float nx = (x + 0.5f) / w;
                    float n = TerrainNoise.WarpedFbm(
                        noise, warpX, warpY,
                        nx * freq * xScale, ny * freq,
                        octaves, 2.03f, gain, warp, 0.7f, 1);

                    // Only the generator moves the coastline. The trough half of a zero-mean
                    // field would push shallow land under water and the crest half would lift
                    // shallow seabed out of it, so each side is capped at a share of what the
                    // cell holds away from the waterline — which compresses the ramp near the
                    // shore rather than clamping it into a dead-level rim.
                    float v = height + n * amp;
                    result.Data[i] = land
                        ? Math.Clamp(v, TerrainNoise.LandFloor(height, sea), 1f)
                        : Math.Clamp(v, 0f, TerrainNoise.SeabedCeiling(height, sea));
                }
            });

            return result;
        }
    }
}
