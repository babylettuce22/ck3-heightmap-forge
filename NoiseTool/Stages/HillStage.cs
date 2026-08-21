using NoiseTesting.Core;
using NoiseTesting.Pipeline;

namespace NoiseTesting.Stages
{
    /// <summary>
    /// Puts gentle relief back into the ground the mountain pass left alone.
    ///
    /// Continents produces a plateau at one exact height and Ridges only touches the belts it
    /// places, so everything between them comes out perfectly, unnaturally level. This fills
    /// that in with low rolling noise — the scale of downs and river country, not of ranges.
    ///
    /// The interesting part is deciding what counts as "non-mountain". Testing elevation
    /// against a threshold is the obvious approach and a bad one: it has to be retuned every
    /// time the plateau height or the range height moves, and on a map whose mountains happen
    /// to be low it either swallows them or does nothing.
    ///
    /// Local slope is the better question, and it needs no calibrating against the stages
    /// upstream. Mountains are steep because they are mountains; plains are flat whatever
    /// height they sit at. Measured on a default map the separation is wide — plains run at a
    /// median slope of 0.3 and mountains at 3.8, in the units below — and it holds at any
    /// resolution. It also solves a problem for free: the coastal ramp is the steepest thing
    /// on the map at around 15, so hills fade off it on their own and the shoreline keeps the
    /// clean taper Continents gave it.
    /// </summary>
    public sealed class HillStage : PipelineStage
    {
        public override string DisplayName => "Rolling Hills";

        public override string Description =>
            "Adds low relief to flat ground, fading out on slopes so mountains and "
            + "coastlines keep their shape.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new SeedParam
            {
                Key = "seed", Label = "Seed", Group = "Hills", Default = 8080,
                Tooltip = "Reshuffles the hills without touching anything else.",
            },
            new FloatParam
            {
                // Ceiling raised alongside Ridge Frequency's, which now reaches 60; at the old
                // 40 the two overlapped and hills stopped reading as a separate, finer scale.
                Key = "frequency", Label = "Hill Frequency", Group = "Hills",
                Min = 2f, Max = 120f, Default = 30f, Decimals = 1,
                Tooltip = "How many hills fit across the map's height. Well above the continent "
                        + "and range frequencies — these are meant to read as local ground, not "
                        + "as another tier of landform.",
            },
            new IntParam
            {
                Key = "octaves", Label = "Octaves", Group = "Hills",
                Min = 1, Max = 8, Default = 4,
                Tooltip = "Detail levels. Four is enough for rolling ground; more just adds "
                        + "roughness that erosion would remove anyway.",
            },
            new FloatParam
            {
                Key = "gain", Label = "Persistence", Group = "Hills",
                Min = 0.2f, Max = 0.8f, Default = 0.44f, Decimals = 2,
                Tooltip = "How much each octave contributes. High is lumpy and busy, low is smooth downs.",
            },
            new FloatParam
            {
                Key = "warp", Label = "Warp", Group = "Hills",
                Min = 0f, Max = 1f, Default = 0.3f, Decimals = 2,
                Tooltip = "Per-octave domain warp. Keeps the hills from reading as an even "
                        + "quilt of bumps.",
            },

            new FloatParam
            {
                // Ceiling raised from 0.12 for the same reason as Range Height: with Continents
                // laying down a flat plateau, hills are one of only two sources of relief.
                Key = "amplitude", Label = "Hill Height", Group = "Placement",
                Min = 0f, Max = 0.35f, Default = 0.12f, Decimals = 3,
                Tooltip = "Height added and removed at a full-strength hill, in 0..1 map units. "
                        + "This should stay far below the Range Height of the mountain pass — "
                        + "hills that compete with ranges flatten the map's sense of scale.",
            },
            new FloatParam
            {
                Key = "slopeLimit", Label = "Slope Limit", Group = "Placement",
                Min = 0.5f, Max = 20f, Default = 4f, Decimals = 1,
                Tooltip = "Ground steeper than this gets no hills, fading in smoothly below it. "
                        + "On a default map plains sit near 0.3, mountains near 3.8 and the "
                        + "coastal ramp near 15, so 4 keeps hills on the plains and off both.",
            },
            new FloatParam
            {
                Key = "patchiness", Label = "Patchiness", Group = "Placement",
                Min = 0f, Max = 1f, Default = 0.28f, Decimals = 2,
                Tooltip = "Varies hill height from region to region, so some plains stay genuinely "
                        + "flat instead of every last one being evenly rumpled. 0 covers all "
                        + "eligible ground equally.",
            },
            new FloatParam
            {
                Key = "patchScale", Label = "Patch Scale", Group = "Placement",
                Min = 0.3f, Max = 6f, Default = 1.57f, Decimals = 2,
                Tooltip = "Size of those regions, in features across the map's height. Low gives "
                        + "a couple of broad hilly districts, high gives many small ones.",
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

            int seed = ctx.SeedFor("hills") ^ p.GetInt("seed");
            var noise = new SimplexNoise(seed);
            var warpX = new SimplexNoise(seed + 6151);
            var warpY = new SimplexNoise(seed + 19867);
            var patchNoise = new SimplexNoise(seed + 3319);

            float freq = p.GetFloat("frequency");
            int octaves = p.GetInt("octaves");
            float gain = p.GetFloat("gain");
            float warp = p.GetFloat("warp");

            float amplitude = p.GetFloat("amplitude");
            float slopeLimit = MathF.Max(p.GetFloat("slopeLimit"), 1e-4f);
            float patchiness = p.GetFloat("patchiness");
            float patchFreq = p.GetFloat("patchScale");
            bool landOnly = p.GetBool("landOnly");

            float sea = ctx.SeaLevel;

            float xScale = ctx.Aspect;

            if (ctx.IsPreview)
            {
                int useful = (int)MathF.Ceiling(MathF.Log2(MathF.Max(w, h) / MathF.Max(freq, 0.1f)));
                octaves = Math.Clamp(Math.Min(octaves, useful), 1, octaves);
            }

            var result = new HeightField(w, h);

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                float ny = (y + 0.5f) / h;
                int row = y * w;
                int ym = y > 0 ? y - 1 : y;
                int yp = y < h - 1 ? y + 1 : y;
                float dy = MathF.Max(yp - ym, 1);

                for (int x = 0; x < w; x++)
                {
                    int i = row + x;
                    float height = input.Data[i];

                    if (landOnly && height <= sea)
                    {
                        result.Data[i] = height;
                        continue;
                    }

                    // Slope per unit of map height, so a cell at 1024px and the same terrain at
                    // 8192px report the same steepness: the height difference across a cell
                    // shrinks with resolution exactly as the cell count grows.
                    int xm = x > 0 ? x - 1 : x;
                    int xp = x < w - 1 ? x + 1 : x;
                    float dx = MathF.Max(xp - xm, 1);

                    float dzdx = (input.Data[row + xp] - input.Data[row + xm]) / dx * h;
                    float dzdy = (input.Data[yp * w + x] - input.Data[ym * w + x]) / dy * h;
                    float slope = MathF.Sqrt(dzdx * dzdx + dzdy * dzdy);

                    float flat = 1f - TerrainNoise.SmoothRamp(slope / slopeLimit);
                    if (flat <= 0f)
                    {
                        result.Data[i] = height;
                        continue;
                    }

                    float nx = (x + 0.5f) / w;
                    float amp = amplitude * flat;

                    if (patchiness > 0f)
                    {
                        float region = patchNoise.Fbm(nx * patchFreq * xScale, ny * patchFreq, 3, 2.05f, 0.5f);
                        amp *= 1f - patchiness + patchiness * (0.5f + 0.5f * region);
                    }

                    float n = TerrainNoise.WarpedFbm(
                        noise, warpX, warpY,
                        nx * freq * xScale, ny * freq,
                        octaves, 2.03f, gain, warp, 0.7f, 1);

                    // Hills cut down as well as up, so the trough half has the same problem the
                    // basin term does: near the shore there is nothing to give. Land keeps a
                    // share of its height above the waterline rather than being clamped onto it.
                    float v = height + n * amp;
                    float lo = height > sea ? TerrainNoise.LandFloor(height, sea) : 0f;
                    result.Data[i] = Math.Clamp(v, lo, 1f);
                }
            });

            return result;
        }
    }
}
