using NoiseTool.Core;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// Adds mountain ranges on top of an existing landmass.
    ///
    /// Kept separate from Base Noise because the two answer different questions. Base Noise
    /// decides where land is; this decides where that land is high. Splitting them means the
    /// coastline stays put while ranges are retuned, and it lets erosion run afterwards and
    /// carve the mountains that were just placed — which is the order things happen in reality.
    ///
    /// Realism comes mostly from three things beyond ridged noise itself:
    ///   * Ranges are placed by a low-frequency mask, so mountains form belts with plains
    ///     between them rather than covering the continent uniformly.
    ///   * Range strength follows existing elevation, so ranges grow inland out of high
    ///     ground instead of erupting straight from the shoreline.
    ///   * Range strength also follows distance from the coast. That is the control that
    ///     matters when the input is <see cref="ContinentStage"/>: a flat plateau has no high
    ///     ground to follow, every land cell is the same elevation, and Follow Terrain has
    ///     nothing to discriminate on. Distance to the sea is the one signal a flat continent
    ///     still carries, and it is the honest one — coastal plains are wide because the sea
    ///     is where sediment ends up, not because the rock there is low.
    /// </summary>
    public sealed class RidgeStage : PipelineStage
    {
        public override string DisplayName => "Ridges & Mountains";

        public override string Description =>
            "Places mountain belts using ridged multifractal noise, masked so ranges "
            + "cluster into orogenic bands with lowlands between them.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new SeedParam
            {
                Key = "seed", Label = "Seed", Group = "Range Placement", Default = -92528388,
                Tooltip = "Reshuffles where the ranges land without touching the coastline.",
            },
            new FloatParam
            {
                // Ceiling raised from 6: it barely cleared Continent Frequency's own maximum of
                // 8, so on a large map there was no way to keep the belt scale clearly finer
                // than the landmass scale. These frequencies want to read as a ladder.
                Key = "rangeFrequency", Label = "Range Frequency", Group = "Range Placement",
                Min = 0.2f, Max = 16f, Default = 6f, Decimals = 2,
                Tooltip = "How many separate mountain belts fit across the map. "
                        + "Low gives one or two great cordilleras, high gives scattered massifs. "
                        + "Keep it above Continent Frequency or belts rival landmasses in size.",
            },
            new FloatParam
            {
                Key = "coverage", Label = "Land Coverage", Group = "Range Placement",
                Min = 0.02f, Max = 1f, Default = 0.36f, Decimals = 3,
                Tooltip = "Fraction of the land that becomes mountainous. Enforced by "
                        + "percentile thresholding, so it holds regardless of the other settings.",
            },
            new FloatParam
            {
                Key = "edgeSoftness", Label = "Belt Falloff", Group = "Range Placement",
                Min = 0.01f, Max = 1f, Default = 0.35f, Decimals = 2,
                Tooltip = "How gradually a range fades into the plains around it. "
                        + "Low gives abrupt escarpments, high gives long foothills.",
            },
            new FloatParam
            {
                Key = "rangeWarp", Label = "Belt Sinuosity", Group = "Range Placement",
                Min = 0f, Max = 1.5f, Default = 0.666f, Decimals = 2,
                Tooltip = "Bends the belts into arcs and curves instead of round blobs.",
            },

            new FloatParam
            {
                // Ceiling raised from 20, which sat inside Hill Frequency's own range and so
                // put individual ridges at the same scale as rolling ground.
                Key = "ridgeFrequency", Label = "Ridge Frequency", Group = "Ridge Shape",
                Min = 0.5f, Max = 60f, Default = 18.38f, Decimals = 2,
                Tooltip = "Spacing of individual ridges and valleys within a belt. Wants to sit "
                        + "well above Range Frequency and well below Hill Frequency.",
            },
            new IntParam
            {
                Key = "octaves", Label = "Octaves", Group = "Ridge Shape",
                Min = 1, Max = 10, Default = 6,
            },
            new FloatParam
            {
                Key = "lacunarity", Label = "Lacunarity", Group = "Ridge Shape",
                Min = 1.5f, Max = 3.5f, Default = 2.07f, Decimals = 2,
            },
            new FloatParam
            {
                Key = "gain", Label = "Persistence", Group = "Ridge Shape",
                Min = 0.2f, Max = 0.8f, Default = 0.5f, Decimals = 2,
            },
            new FloatParam
            {
                Key = "ridgeWarp", Label = "Ridge Warp", Group = "Ridge Shape",
                Min = 0f, Max = 1.5f, Default = 0.21f, Decimals = 2,
                Tooltip = "Applied per octave, so crest lines curve without the fine detail "
                        + "being sheared into stripes.",
            },
            new FloatParam
            {
                Key = "sharpness", Label = "Crest Sharpness", Group = "Ridge Shape",
                Min = 0.4f, Max = 4f, Default = 1.95f, Decimals = 2,
                Tooltip = "Above 1 narrows the crests and widens the valleys between them, "
                        + "which is what makes ridges read as alpine rather than rolling.",
            },

            new FloatParam
            {
                // Ceiling raised from 0.6, which was sized when Base Noise led the pipeline and
                // already supplied relief peaking near 0.45. Continents outputs a *flat*
                // plateau — 0.21 by default — so this pass and Rolling Hills now have to
                // supply the entire vertical range on their own, and 0.6 was not enough.
                Key = "amplitude", Label = "Range Height", Group = "Height",
                Min = 0f, Max = 1f, Default = 0.6f, Decimals = 3,
                Tooltip = "Height added at a full-strength crest, in 0..1 map units. Measured "
                        + "from the Plateau Height that Continents lays down, not from sea level: "
                        + "a 0.21 plateau plus 0.6 here peaks at 0.81.",
            },
            new FloatParam
            {
                Key = "basinDepth", Label = "Basin Depth", Group = "Height",
                Min = 0f, Max = 0.3f, Default = 0.096f, Decimals = 3,
                Tooltip = "Lowers land that falls between the belts, deepening the contrast "
                        + "between mountains and plains. This is the valley-side control.",
            },
            new FloatParam
            {
                Key = "followElevation", Label = "Follow Terrain", Group = "Height",
                Min = 0f, Max = 1f, Default = 0.55f, Decimals = 2,
                Tooltip = "Concentrates ranges on ground that is already high. Inert on a flat "
                        + "input such as Continents, where every land cell is the same height — "
                        + "use Follow Inland there instead.",
            },
            new FloatParam
            {
                Key = "followInland", Label = "Follow Inland", Group = "Height",
                Min = 0f, Max = 1f, Default = 0.6f, Decimals = 2,
                Tooltip = "Concentrates ranges away from the coast, measured as true distance "
                        + "to the sea. At 0 mountains can rise straight out of the surf; at 1 "
                        + "the shoreline is left as coastal plain and ranges only build inland.",
            },
            new FloatParam
            {
                // Floor lowered from 0.01: this is a fraction of map height, so on a 4096-tall
                // base 0.01 is still a 41-pixel coastal plain and there was no way to ask for
                // a narrower one.
                Key = "inlandScale", Label = "Inland Distance", Group = "Height",
                Min = 0.001f, Max = 0.5f, Default = 0.01f, Decimals = 4,
                Tooltip = "Distance from the coast at which Follow Inland reaches full strength, "
                        + "as a fraction of map height. This is the width of the coastal plain.",
            },
            new FloatParam
            {
                Key = "ceiling", Label = "Ceiling", Group = "Height",
                Min = 0.2f, Max = 1f, Default = 1f, Decimals = 3,
                Tooltip = "Hard cap on output, leaving headroom for later detail passes.",
            },
            new FloatParam
            {
                Key = "softCeiling", Label = "Ceiling Softness", Group = "Height",
                Min = 0f, Max = 0.3f, Default = 0f, Decimals = 3,
                Tooltip = "Rounds crests off as they near the Ceiling instead of cutting them flat. "
                        + "Heights within this distance below it are eased toward it and never quite "
                        + "reach it. 0 is a hard cap, which turns any crest that overshoots into a "
                        + "flat-topped summit.",
            },

            new BoolParam
            {
                Key = "landOnly", Label = "Land Only", Group = "Bounds", Default = true,
                Tooltip = "Leaves the seabed alone. Turn off for underwater ridges and "
                        + "volcanic island arcs rising out of deep water.",
            },
        };

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);

            var p = Params;
            int w = ctx.Width, h = ctx.Height;

            int seed = ctx.SeedFor("ridge") ^ p.GetInt("seed");
            var maskNoise = new SimplexNoise(seed);
            var maskWarpX = new SimplexNoise(seed + 1301);
            var maskWarpY = new SimplexNoise(seed + 7907);
            var ridgeNoise = new SimplexNoise(seed + 24007);
            var ridgeWarpX = new SimplexNoise(seed + 41011);
            var ridgeWarpY = new SimplexNoise(seed + 55009);

            float rangeFreq = p.GetFloat("rangeFrequency");
            float coverage = p.GetFloat("coverage");
            float softness = p.GetFloat("edgeSoftness");
            float rangeWarp = p.GetFloat("rangeWarp");

            float ridgeFreq = p.GetFloat("ridgeFrequency");
            int octaves = p.GetInt("octaves");
            float lacunarity = p.GetFloat("lacunarity");
            float gain = p.GetFloat("gain");
            float ridgeWarpAmt = p.GetFloat("ridgeWarp");
            float sharpness = p.GetFloat("sharpness");

            float amplitude = p.GetFloat("amplitude");
            float basinDepth = p.GetFloat("basinDepth");
            float followElevation = p.GetFloat("followElevation");
            float followInland = p.GetFloat("followInland");
            float inlandScale = MathF.Max(p.GetFloat("inlandScale"), 1e-5f);
            float ceiling = p.GetFloat("ceiling");
            float softCeiling = p.GetFloat("softCeiling");
            bool landOnly = p.GetBool("landOnly");

            float sea = ctx.SeaLevel;
            float xScale = ctx.Aspect;

            // "High ground" is measured against the relief actually present, not a fixed
            // value — Base Noise's Peak Height is adjustable, and a hardcoded reference
            // would saturate or barely register depending on where it was left.
            float inputPeak = MathF.Max(input.Range().Max, sea + 0.01f);
            float elevationRef = MathF.Max(inputPeak - sea, 1e-4f);

            if (ctx.IsPreview)
            {
                int useful = (int)MathF.Ceiling(MathF.Log2(MathF.Max(w, h) / MathF.Max(ridgeFreq, 0.1f)));
                octaves = Math.Clamp(Math.Min(octaves, useful), 1, octaves);
            }

            // Distance to the sea, in normalised units so the coastal plain is the same width
            // on a preview as on the export. Computed only when it is going to be used — the
            // transform is linear but it is still two passes over the whole field.
            float[]? inland = followInland > 0f
                ? DistanceField.ToCoast(input, sea)
                : null;

            ctx.Cancellation.ThrowIfCancellationRequested();

            // Pass 1: the placement mask. Thresholding it needs the whole field, so it is
            // built before anything is applied.
            var mask = new float[input.Data.Length];
            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                float ny = (y + 0.5f) / h;
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;
                    float sx = nx * rangeFreq * xScale;
                    float sy = ny * rangeFreq;

                    if (rangeWarp > 0f)
                    {
                        float dx = maskWarpX.Fbm(sx * 0.7f, sy * 0.7f, 2, 2.03f, 0.5f);
                        float dy = maskWarpY.Fbm(sx * 0.7f + 5.2f, sy * 0.7f + 1.3f, 2, 2.03f, 0.5f);
                        sx += dx * rangeWarp;
                        sy += dy * rangeWarp;
                    }

                    mask[row + x] = maskNoise.Fbm(sx, sy, 4, 2.05f, 0.5f);
                }
            });

            ctx.Cancellation.ThrowIfCancellationRequested();

            // Coverage is a fraction of *land*, not of the whole map — otherwise the setting
            // would drift every time the land/sea balance changed upstream.
            float threshold = LandPercentile(mask, input, sea, 1f - coverage, landOnly);
            float band = MathF.Max(softness * 0.5f, 1e-4f);

            var result = new HeightField(w, h);

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                float ny = (y + 0.5f) / h;
                int row = y * w;

                for (int x = 0; x < w; x++)
                {
                    int i = row + x;
                    float height = input.Data[i];

                    if (landOnly && height <= sea)
                    {
                        result.Data[i] = height;
                        continue;
                    }

                    float m = TerrainNoise.Smoothstep(threshold - band, threshold + band, mask[i]);
                    if (m <= 0f && basinDepth <= 0f)
                    {
                        result.Data[i] = height;
                        continue;
                    }

                    float weight = 1f;
                    if (followElevation > 0f)
                    {
                        float above = MathF.Max(height - sea, 0f);
                        float e = Math.Clamp(above / elevationRef, 0f, 1f);
                        weight = 1f - followElevation + followElevation * TerrainNoise.SmoothRamp(e);
                    }

                    // Distance from the sea gates uplift only, never the basins. A distance
                    // field has creases along the medial axis of the coastline, and anything
                    // driven by it inherits them; on uplift they hide inside the ridge noise,
                    // but on the basin term they would be the only thing shaping otherwise
                    // flat plains, and hillshading turns them into visible straight-edged
                    // facets. Lowering the land between belts is also just not a coastal
                    // phenomenon — there is nothing for the distance to mean there.
                    float upliftWeight = weight;
                    if (inland is not null)
                    {
                        float k = TerrainNoise.SmoothRamp(inland[i] / inlandScale);
                        upliftWeight *= 1f - followInland + followInland * k;
                    }

                    float nx = (x + 0.5f) / w;
                    float ridge = TerrainNoise.WarpedRidged(
                        ridgeNoise, ridgeWarpX, ridgeWarpY,
                        nx * ridgeFreq * xScale, ny * ridgeFreq,
                        octaves, lacunarity, gain, ridgeWarpAmt, 0.5f);

                    if (sharpness != 1f) ridge = MathF.Pow(ridge, sharpness);

                    float v = height
                            + amplitude * m * ridge * upliftWeight
                            - basinDepth * (1f - m) * weight;

                    // Never push land under the waterline — where the coast is belongs to the
                    // generator. Clamping to the waterline itself is not enough: Basin Depth is
                    // a flat subtraction and the coastal ramp has barely any height to give, so
                    // a plain clamp turns the whole shoreline into dead-level ground.
                    float floor = height > sea ? TerrainNoise.LandFloor(height, sea) : 0f;
                    result.Data[i] = softCeiling > 0f
                        ? MathF.Max(TerrainNoise.SoftCeiling(v, ceiling, softCeiling), floor)
                        : Math.Clamp(v, floor, ceiling);
                }
            });

            return result;
        }

        /// <summary>Percentile of the mask taken over land cells only.</summary>
        private static float LandPercentile(
            float[] mask, HeightField terrain, float sea, float fraction, bool landOnly)
        {
            const int MaxSamples = 1 << 21;
            int stride = Math.Max(1, mask.Length / MaxSamples);

            var samples = new List<float>(Math.Min(mask.Length, MaxSamples) + 1);
            for (int i = 0; i < mask.Length; i += stride)
            {
                if (landOnly && terrain.Data[i] <= sea) continue;
                samples.Add(mask[i]);
            }

            // No land at all (or none sampled): fall back to the whole field so the stage
            // degrades gracefully instead of dividing by nothing.
            if (samples.Count == 0)
                for (int i = 0; i < mask.Length; i += stride) samples.Add(mask[i]);

            return Selection.Quantile(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(samples), fraction);
        }

    }
}
