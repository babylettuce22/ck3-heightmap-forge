using NoiseTool.Core;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// A mountain range you draw: paint a line and get a continuous range running along it, as
    /// wide as the brush and as tall as you painted, with ridges that follow its length.
    ///
    /// This is the stage <see cref="RidgeStage"/> is not. That one scatters believable ranges over
    /// a continent and decides where they go from noise; this one does what it is told. The
    /// difference matters because the two properties an authored range needs are exactly the two
    /// a placement mask cannot give:
    ///
    /// <list type="bullet">
    /// <item><b>Coverage.</b> The crest is a direct function of the painted mask, not a threshold
    /// on noise, so every cell under the brush is raised. There are no gaps to chase.</item>
    /// <item><b>Direction.</b> The internal grain is a function of the mask's own contours, which
    /// run parallel to the stroke by construction. Draw a range north-east and its ridges run
    /// north-east — no direction field, no structure tensor, and nothing that can flip sign
    /// halfway along and leave a seam.</item>
    /// </list>
    ///
    /// The brush is the shape control. Radius sets the range's width, hardness sets how much of it
    /// is crest against flank, and strokes accumulate, so painting back along a crest raises it.
    /// Nothing here has a "range width" parameter because the brush already is one.
    ///
    /// Honours the waterline rule: uplift never carries a sea cell above the plane, so the
    /// coastline stays the generator's to decide.
    /// </summary>
    public sealed class RangePaintStage : PipelineStage, IPaintable
    {
        public override string DisplayName => "Mountain Range (painted)";

        public override string Description =>
            "Paint where a range runs and it is built there: crest along the stroke, flanks to "
            + "the brush's width, ridges following its length. Put erosion after it to cut the "
            + "valleys.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new SeedParam
            {
                Key = "seed", Label = "Seed", Group = "Range", Default = 20773,
                Tooltip = "Reshuffles the rock without moving the range. Combined with the project seed.",
            },
            new FloatParam
            {
                Key = "amplitude", Label = "Range Height", Group = "Range",
                Min = 0.01f, Max = 0.8f, Default = 0.28f, Decimals = 3,
                Tooltip = "How far the summits stand above the ground the range is painted on, in "
                        + "0..1 map units. CK3 spends about 0.4 of the range on land, so 0.28 "
                        + "takes a coastal plain to a genuine peak and 0.5 is alpine. Summits "
                        + "reach this; the saddles and valleys between them sit below it.",
            },
            new FloatParam
            {
                Key = "profile", Label = "Flank Profile", Group = "Range",
                Min = 0.4f, Max = 4f, Default = 1.1f, Decimals = 2,
                Tooltip = "Shape of the cross-section. 1 is a straight taper from crest to foot; "
                        + "higher narrows the crest and steepens the flanks; below 1 gives a "
                        + "broad plateau with a short drop at the edge.",
            },

            new FloatParam
            {
                Key = "summitVariation", Label = "Summit Variation", Group = "Along the Crest",
                Min = 0f, Max = 1f, Default = 0.45f, Decimals = 2,
                Tooltip = "How much the crest rises and falls along its length. 0 is a wall of "
                        + "even height; high values give distinct summits separated by saddles.",
            },
            new FloatParam
            {
                Key = "summitSpacing", Label = "Summit Spacing", Group = "Along the Crest",
                Min = 2f, Max = 60f, Default = 14f, Decimals = 1,
                Tooltip = "How many summits fit across the map's height. Higher packs them closer.",
            },

            new FloatParam
            {
                Key = "grain", Label = "Ridge Grain", Group = "Grain",
                Min = 0f, Max = 1f, Default = 0.35f, Decimals = 2,
                Tooltip = "Strength of the ridges that run along the range. This is the setting "
                        + "that makes it read as a range rather than a lumpy wall — but all the "
                        + "way up it turns into corduroy, so keep it a component rather than the "
                        + "whole texture.",
            },
            new FloatParam
            {
                Key = "grainSpacing", Label = "Grain Spacing", Group = "Grain",
                Min = 5f, Max = 400f, Default = 110f, Decimals = 0,
                Tooltip = "How many ridges would fit across the whole map from north to south, so "
                        + "a range a twentieth of the map wide gets about a twentieth of this "
                        + "many across it. Counted in map units rather than in brush widths so "
                        + "that two ranges of different widths have rock at the same scale.",
            },
            new FloatParam
            {
                Key = "grainWander", Label = "Grain Wander", Group = "Grain",
                Min = 0f, Max = 2f, Default = 0.5f, Decimals = 2,
                Tooltip = "Pushes the grain off the range's own contours so the ridges are not "
                        + "all the same distance from the crest. 0 leaves them strictly parallel.",
            },
            new FloatParam
            {
                Key = "wanderScale", Label = "Grain Length", Group = "Grain",
                Min = 1f, Max = 40f, Default = 7f, Decimals = 1,
                Tooltip = "How far a ridge runs before it changes character, as a count across "
                        + "the map's height. Low values give long unbroken ridges; high values "
                        + "chop the range into short en-echelon segments.",
            },

            new FloatParam
            {
                Key = "detail", Label = "Ridge Detail", Group = "Rock",
                Min = 0f, Max = 1f, Default = 0.5f, Decimals = 2,
                Tooltip = "Ordinary ridged noise over the whole range, which supplies the fine "
                        + "structure the grain alone is too regular to give.",
            },
            new FloatParam
            {
                Key = "detailFrequency", Label = "Detail Frequency", Group = "Rock",
                Min = 4f, Max = 160f, Default = 42f, Decimals = 1,
            },
            new IntParam
            {
                Key = "octaves", Label = "Octaves", Group = "Rock", Min = 1, Max = 9, Default = 5,
            },
            new FloatParam
            {
                Key = "warp", Label = "Detail Warp", Group = "Rock",
                Min = 0f, Max = 1.5f, Default = 0.4f, Decimals = 2,
                Tooltip = "Curves the crest lines of the detail so they do not look like noise.",
            },

            new BoolParam
            {
                Key = "landOnly", Label = "Land Only", Group = "Bounds", Default = true,
                Tooltip = "Ignore anything painted over the sea. Off still cannot raise the seabed "
                        + "above the waterline — only the generator moves the coastline — but it "
                        + "lets a range build the shelf up beneath itself.",
            },
            new FloatParam
            {
                Key = "ceiling", Label = "Ceiling", Group = "Bounds",
                Min = 0.2f, Max = 1f, Default = 0.95f, Decimals = 2,
                Tooltip = "Nothing this stage produces goes above this, so a range painted onto "
                        + "high ground cannot run off the top of the height budget.",
            },
        };

        private PaintLayer? _range;
        private IReadOnlyList<PaintChannel>? _channels;

        /// <summary>Distance to the edge of the painted region, on the layer's own grid.</summary>
        private sealed record RangeDistance(float[] Normalised, int Width, int Height, int Version);

        private RangeDistance? _distance;

        public IReadOnlyList<PaintChannel> Channels
        {
            get
            {
                if (_channels is null) EnsureLayers(2048, 1024);
                return _channels!;
            }
        }

        public void EnsureLayers(int width, int height)
        {
            if (_range is null) _range = new PaintLayer(width, height);
            else _range.Resample(width, height);

            _channels ??= new[]
            {
                new PaintChannel
                {
                    Key = "range", Label = "Range", Layer = _range,
                    Accumulates = false,
                    Hint = "Draw where the range runs — one stroke is enough. The brush radius "
                         + "is the range's width and the hardness is how much of that is crest; "
                         + "how tall it stands is Range Height, not how long you scrub.",
                    Tools = new[] { PaintTool.Raise, PaintTool.Lower, PaintTool.Erase },
                },
            };
        }

        public override string Fingerprint()
            => _channels is null
                ? base.Fingerprint()
                : base.Fingerprint() + Painting.Fingerprint(_channels);

        /// <summary>
        /// Distance to the edge of the painted region, in map-height units, positive inside —
        /// the scalar the grain's phase rides on.
        ///
        /// The obvious choice is the painted value itself, whose contours also run along the
        /// stroke, and it is wrong for a reason worth recording. A brush saturates: hold it on a
        /// crest and the mask pins at 1.0 across the whole core, and a plateau of 1.0 has no
        /// contours in it anywhere. The grain then survives only on the flanks, where the profile
        /// has already faded, so the range comes out smooth exactly where it is tallest.
        /// Distance keeps varying across a saturated core, which is the whole point.
        ///
        /// Computed on the <em>layer's</em> grid rather than the render grid, and sampled from
        /// there like the mask is. Doing it per-run instead put the region's edge wherever the
        /// current resolution happened to round it to, and since the phase multiplies that
        /// distance by the grain spacing, half a cell of disagreement moved whole ridges between
        /// a preview and an export.
        ///
        /// Creases along the medial axis are the known cost of driving anything from a distance
        /// field. They land on the crest line, where the ridge noise covers them and where a real
        /// range has its divide anyway; the cross-section stays keyed to the painted value, so
        /// the shape of the range never inherits them.
        /// </summary>
        private RangeDistance DistanceToEdge(PaintLayer layer, CancellationToken token)
        {
            var cached = Volatile.Read(ref _distance);
            if (cached is not null && cached.Version == layer.Version
                && cached.Width == layer.Width && cached.Height == layer.Height)
                return cached;

            int lw = layer.Width, lh = layer.Height;
            var inside = new bool[layer.Data.Length];
            var data = layer.Data;
            Parallel.For(0, inside.Length, i => inside[i] = data[i] > 0.5f);

            token.ThrowIfCancellationRequested();

            var sdf = DistanceField.Signed(inside, lw, lh);
            float toNormalised = 1f / lh;
            Parallel.For(0, sdf.Length, i => sdf[i] *= toNormalised);

            // Frozen once published, like every other cache in the pipeline.
            var built = new RangeDistance(sdf, lw, lh, layer.Version);
            Volatile.Write(ref _distance, built);
            return built;
        }

        /// <summary>Bilinear read of an auxiliary field on the layer's grid, clamped at the edges.</summary>
        private static float Sample(float[] data, int w, int h, float nx, float ny)
        {
            float fx = nx * w - 0.5f, fy = ny * h - 0.5f;
            int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
            float tx = fx - x0, ty = fy - y0;

            int x1 = x0 + 1, y1 = y0 + 1;
            if (x0 < 0) x0 = 0; else if (x0 >= w) x0 = w - 1;
            if (x1 < 0) x1 = 0; else if (x1 >= w) x1 = w - 1;
            if (y0 < 0) y0 = 0; else if (y0 >= h) y0 = h - 1;
            if (y1 < 0) y1 = 0; else if (y1 >= h) y1 = h - 1;

            float a = data[y0 * w + x0], b = data[y0 * w + x1];
            float c = data[y1 * w + x0], e = data[y1 * w + x1];
            float top = a + (b - a) * tx, bottom = c + (e - c) * tx;
            return top + (bottom - top) * ty;
        }

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);

            // Nothing painted: pass the field straight through. Returning the input is safe
            // because no stage may modify what it is given.
            if (_range is null || _range.IsEmpty) return input;

            var p = Params;
            int w = ctx.Width, h = ctx.Height;
            float sea = ctx.SeaLevel;
            float landFloor = sea + 1f / 65535f;
            float seaCeiling = sea - 1f / 65535f;

            float amplitude = p.GetFloat("amplitude");
            float profileShape = p.GetFloat("profile");
            float summitVariation = p.GetFloat("summitVariation");
            float summitSpacing = p.GetFloat("summitSpacing");
            float grain = p.GetFloat("grain");
            float grainSpacing = p.GetFloat("grainSpacing");
            float grainWander = p.GetFloat("grainWander");
            float wanderScale = p.GetFloat("wanderScale");
            float detail = p.GetFloat("detail");
            float detailFrequency = p.GetFloat("detailFrequency");
            int octaves = p.GetInt("octaves");
            float warp = p.GetFloat("warp");
            bool landOnly = p.GetBool("landOnly");
            float ceiling = p.GetFloat("ceiling");

            int seed = ctx.SeedFor("range") ^ p.GetInt("seed");
            var summitNoise = new SimplexNoise(seed);
            var wanderNoise = new SimplexNoise(seed + 3607);
            var grainNoise = new SimplexNoise(seed + 9241);
            var detailNoise = new SimplexNoise(seed + 15511);
            var warpX = new SimplexNoise(seed + 27259);
            var warpY = new SimplexNoise(seed + 41983);

            float xScale = ctx.Aspect;

            if (ctx.IsPreview)
            {
                int useful = (int)MathF.Ceiling(MathF.Log2(MathF.Max(w, h) / MathF.Max(detailFrequency, 0.1f)));
                octaves = Math.Clamp(Math.Min(octaves, useful), 1, octaves);
            }

            var layer = _range;
            var output = new HeightField(w, h);
            var src = input.Data;
            var dst = output.Data;

            var distance = grain > 0f ? DistanceToEdge(layer, ctx.Cancellation) : null;

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                float ny = (y + 0.5f) / h;
                int row = y * w;

                for (int x = 0; x < w; x++)
                {
                    int i = row + x;
                    float v = src[i];
                    float nx = (x + 0.5f) / w;

                    // The painted strength here. Negative means the Lower brush has been over it,
                    // which is simply an absence of range rather than a hole.
                    float m = layer.Sample(nx, ny);
                    if (m <= 0f || (landOnly && v <= sea))
                    {
                        dst[i] = v;
                        continue;
                    }
                    if (m > 1f) m = 1f;

                    // Cross-section. A direct function of the mask, which is what guarantees the
                    // range is continuous under the brush: no threshold to fall the wrong side of.
                    float profile = MathF.Pow(m, profileShape);

                    float sx = nx * xScale;

                    // Along the crest: summits and saddles. Sampled in world space at a scale much
                    // larger than the range is wide, so it varies along the length rather than
                    // across the width.
                    float summit = 1f;
                    if (summitVariation > 0f)
                    {
                        float s = summitNoise.Fbm(sx * summitSpacing, ny * summitSpacing, 3, 2.03f, 0.5f);
                        summit = 1f - summitVariation * 0.5f * (1f - s);
                    }

                    // The grain. Its phase is the mask value itself, so lines of constant phase are
                    // the mask's own contours — which run along the stroke. That is where the
                    // directionality comes from, and being a scalar field it is smooth everywhere,
                    // with no orientation to become ambiguous at the crest.
                    float grainTerm = 1f;
                    if (distance is not null)
                    {
                        float across = Sample(distance.Normalised, distance.Width, distance.Height, nx, ny)
                                     * grainSpacing;
                        if (grainWander > 0f)
                            across += wanderNoise.Fbm(sx * wanderScale, ny * wanderScale, 3, 2.11f, 0.55f) * grainWander;

                        // Ridged noise read in a squashed frame: distance from the crest on one
                        // axis, ordinary map position on the other. Because distance changes fast
                        // across the range and the map coordinate changes slowly along it, the
                        // noise comes out stretched along the range — ridges that run with it.
                        //
                        // A periodic wave on the distance alone would do the same and looks wrong
                        // twice over: perfectly even bands read as corduroy, and at the ends of a
                        // stroke, where distance goes radial, the bands close into bullseyes.
                        // Noise has neither problem, because the second axis keeps varying where
                        // the first one loops.
                        // Slow in both axes, so a range drawn north-south gets the same
                        // treatment as one drawn east-west. Keyed only to x, a vertical range
                        // had a constant value along its whole length and came out in perfect
                        // unbroken bands while a horizontal one did not.
                        float along = (sx + ny * 0.7f) * wanderScale;
                        float ridge = grainNoise.Ridged(along, across, 3, 2.05f, 0.55f) * 0.5f + 0.5f;
                        grainTerm = 1f - grain * (1f - ridge);
                    }

                    float detailTerm = 1f;
                    if (detail > 0f)
                    {
                        float r = TerrainNoise.WarpedRidged(
                            detailNoise, warpX, warpY,
                            sx * detailFrequency, ny * detailFrequency,
                            octaves, 2.07f, 0.5f, warp, 0.5f);
                        detailTerm = 1f - detail * (1f - r);
                    }

                    float uplift = amplitude * profile * summit * grainTerm * detailTerm;
                    if (uplift < 0f) uplift = 0f;

                    v += uplift;
                    if (v > ceiling) v = ceiling;

                    // The waterline rule. Uplift only ever pushes up, so the risk is a seabed cell
                    // being carried over the plane; land cannot be pushed under it.
                    if (src[i] > sea) { if (v < landFloor) v = landFloor; }
                    else if (v > seaCeiling) v = seaCeiling;

                    dst[i] = v < 0f ? 0f : (v > 1f ? 1f : v);
                }
            });

            return output;
        }
    }
}
