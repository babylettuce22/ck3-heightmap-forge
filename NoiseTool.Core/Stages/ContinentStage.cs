using NoiseTool.Core;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// First page of the pipeline: decides <b>where land is</b>, and nothing else.
    ///
    /// The output is deliberately flat — a plateau at one elevation, a coastal ramp, a
    /// continental shelf, and a floor. There is no fractal relief anywhere in it. That is the
    /// whole point: relief belongs to the stages that model relief. When the generator also
    /// supplies the height, every later stage inherits noise it did not ask for and cannot
    /// remove, mountains sit on top of hills that have no geological reason to exist, and
    /// erosion spends its time carving artefacts of the coastline generator.
    ///
    /// How it works:
    ///   1. Progressively domain-warped fBm at continent frequency. The warp is what stops
    ///      noise from looking like noise — it gives coastlines the stretched, folded look
    ///      real ones have. It is applied per octave, in that octave's own wavelengths.
    ///   2. Optional high-frequency "fragmentation" layer that chews continents into archipelagos.
    ///   3. Optional edge falloff, for maps that should be ringed by ocean.
    ///   4. Percentile threshold, so the requested land fraction comes out exact. Everything
    ///      above it is land, everything below is sea — a hard mask, not a height.
    ///   5. Morphological open-then-close at the minimum feature size, which is what removes
    ///      the confetti of one-cell islands and pinholes that thresholding fractal noise
    ///      always produces. A height curve used to hide those; a flat plateau does not.
    ///   6. An exact Euclidean distance transform of that mask, and the elevation is then a
    ///      pure function of distance to the coast.
    ///
    /// Working from distance rather than from the noise value is what makes the shelf and the
    /// beach uniform: every coast gets the same profile regardless of how steeply the noise
    /// happened to cross the threshold there.
    ///
    /// Everything is sampled in normalised 0..1 map space, so a 1024px preview and an
    /// 8192px export are the same map — the export just resolves more detail.
    /// </summary>
    public sealed class ContinentStage : PipelineStage, IPaintable
    {
        public override string DisplayName => "Continents";

        public override string Description =>
            "Lays out coastlines as a hard land/sea mask, then gives land a single flat "
            + "elevation. Relief is left entirely to the stages after this one.";

        public override bool IsGenerator => true;

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new SeedParam
            {
                Key = "seed", Label = "Seed", Group = "Continents", Default = 1337,
                Tooltip = "Reshuffles the whole map. Combined with the project master seed.",
            },
            new FloatParam
            {
                Key = "frequency", Label = "Continent Frequency", Group = "Continents",
                Min = 0.3f, Max = 8f, Default = 1.8f, Decimals = 2,
                Tooltip = "Roughly how many continent-sized features fit across the map's height. "
                        + "Low = a few big landmasses, high = many small ones.",
            },
            new IntParam
            {
                Key = "octaves", Label = "Coast Detail", Group = "Continents",
                Min = 1, Max = 12, Default = 8,
                Tooltip = "Octaves of noise in the coastline. More = finer bays and headlands. "
                        + "Detail below the Minimum Feature Size is removed again afterwards.",
            },
            new FloatParam
            {
                Key = "lacunarity", Label = "Lacunarity", Group = "Continents",
                Min = 1.5f, Max = 3.5f, Default = 2.05f, Decimals = 2,
                Tooltip = "Frequency step between octaves. ~2 is natural; non-round values avoid grid artefacts.",
            },
            new FloatParam
            {
                Key = "gain", Label = "Persistence", Group = "Continents",
                Min = 0.2f, Max = 0.8f, Default = 0.5f, Decimals = 2,
                Tooltip = "How much each octave contributes. High gives ragged, deeply indented "
                        + "coasts; low gives smooth, simple ones.",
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
                Key = "landFraction", Label = "Land Fraction", Group = "Coastline",
                Min = 0.02f, Max = 0.95f, Default = 0.30f, Decimals = 3,
                Tooltip = "Proportion of the map above the waterline. Enforced exactly by percentile "
                        + "thresholding, so changing other settings won't drift your land/sea balance. "
                        + "Cleanup shifts it by a fraction of a percent; the status bar reports the result.",
            },
            new FloatParam
            {
                Key = "fragmentation", Label = "Fragmentation", Group = "Coastline",
                Min = 0f, Max = 1f, Default = 0.15f, Decimals = 2,
                Tooltip = "Breaks coastlines up into islands and archipelagos without changing land fraction.",
            },
            new FloatParam
            {
                Key = "fragmentScale", Label = "Fragment Scale", Group = "Coastline",
                Min = 2f, Max = 14f, Default = 5f, Decimals = 1,
                Tooltip = "Size of the island-breaking detail, relative to continent frequency.",
            },
            new FloatParam
            {
                Key = "minFeature", Label = "Minimum Feature Size", Group = "Coastline",
                Min = 0f, Max = 0.05f, Default = 0f, Decimals = 4,
                Tooltip = "Deletes islands and fills inlets and lakes smaller than this, as a "
                        + "fraction of map height. Thresholded fractal noise always leaves a "
                        + "scatter of single-cell specks; on flat land every one of them is visible. "
                        + "0 disables the cleanup and is noticeably faster. Applied after any "
                        + "painting, so it tidies a brushed coastline as readily as a generated one.",
            },

            new FloatParam
            {
                Key = "landHeight", Label = "Plateau Height", Group = "Elevation",
                Min = 0.08f, Max = 0.8f, Default = 0.21f, Decimals = 3,
                Tooltip = "The single elevation all land sits at, in 0..1 map units. Everything "
                        + "above this is headroom for the mountain, detail and erosion passes.",
            },
            new FloatParam
            {
                Key = "coastRamp", Label = "Coastal Ramp", Group = "Elevation",
                Min = 0.0005f, Max = 0.1f, Default = 0.0047f, Decimals = 4,
                Tooltip = "Distance inland over which land climbs from the waterline to the "
                        + "plateau, as a fraction of map height. Without it the shore is a "
                        + "vertical wall, which erosion and the game's coast shader both hate.",
            },
            new FloatParam
            {
                Key = "inlandRise", Label = "Inland Rise", Group = "Elevation",
                Min = 0f, Max = 0.3f, Default = 0f, Decimals = 3,
                Tooltip = "Extra height at the continental interior, on top of the plateau. "
                        + "0 keeps this stage perfectly flat. A little (0.02-0.05) domes the "
                        + "continents so water has somewhere to run before the mountains exist.",
            },
            new FloatParam
            {
                Key = "inlandScale", Label = "Rise Distance", Group = "Elevation",
                Min = 0.02f, Max = 0.6f, Default = 0.2f, Decimals = 3,
                Tooltip = "How far from the coast the Inland Rise reaches full height.",
            },

            new FloatParam
            {
                Key = "shoreDrop", Label = "Shore Drop", Group = "Ocean",
                Min = 0.0001f, Max = 0.03f, Default = 0.0001f, Decimals = 4,
                Tooltip = "How far offshore the seabed takes to get properly underwater, as a "
                        + "fraction of map height. This is the width of the shallow apron CK3 "
                        + "draws as wet ground rather than as water, so it wants to be small — "
                        + "keep it well under the Shelf Width.",
            },
            new FloatParam
            {
                Key = "shoreDepth", Label = "Shore Depth", Group = "Ocean",
                Min = 0.1f, Max = 1f, Default = 0.4f, Decimals = 2,
                Tooltip = "Depth reached at the end of the Shore Drop, as a fraction of the way "
                        + "to the ocean floor. High values clear the shallows decisively; low "
                        + "values leave a wider band of surfaced mud around the coast.",
            },
            new FloatParam
            {
                Key = "shelfWidth", Label = "Shelf Width", Group = "Ocean",
                Min = 0.004f, Max = 0.2f, Default = 0.039f, Decimals = 3,
                Tooltip = "Distance offshore at which the seabed finally reaches the ocean floor. "
                        + "Only shapes the deep water; the shallows are the Shore Drop's job.",
            },
            new FloatParam
            {
                Key = "oceanFloor", Label = "Ocean Floor", Group = "Ocean",
                Min = 0f, Max = 0.9f, Default = 0f, Decimals = 3,
                Tooltip = "Depth of the abyssal plain, as a fraction of sea level. "
                        + "0 means the deep ocean is genuinely pure black, as in vanilla.",
            },

            new EnumParam
            {
                Key = "edgeMode", Label = "Edge Falloff", Group = "Map Edges",
                Options = new[] { "None", "All Sides", "Left / Right", "Top / Bottom" },
                Default = 2,
                Tooltip = "Forces ocean at the map borders. CK3 maps usually want 'None' or "
                        + "'Top / Bottom' so land can run off the sides.",
            },
            new FloatParam
            {
                Key = "edgeMargin", Label = "Falloff Width", Group = "Map Edges",
                Min = 0.01f, Max = 0.5f, Default = 0.166f, Decimals = 3,
                Tooltip = "How far in from the border the falloff reaches, as a fraction of map size.",
            },
            new FloatParam
            {
                // Ceiling raised from 2, where clearing the edges of a large, land-heavy map
                // meant pinning the slider.
                Key = "edgeStrength", Label = "Falloff Strength", Group = "Map Edges",
                Min = 0f, Max = 4f, Default = 2f, Decimals = 2,
                Tooltip = "How hard the falloff pushes the border under water. Raise it if land "
                        + "still reaches the edge at the Falloff Width you want.",
            },

            new BoolParam
            {
                Key = "aspectCorrect", Label = "Aspect-Correct Sampling", Group = "Map Edges",
                Default = true,
                Tooltip = "Keeps features round on non-square maps. Turn off to deliberately "
                        + "stretch continents along one axis.",
            },
        };

        // ------------------------------------------------------------------ painting
        //
        // The one brush the generator owns: where land is. Painted after the morphological
        // cleanup and before the distance transform, so a painted coast gets exactly the same
        // ramp and shelf profile a generated one does — and the contract that only the
        // generator moves the coastline stays intact. Lazy: the standalone pipeline never
        // allocates a layer.

        private PaintLayer? _coastPaint;
        private IReadOnlyList<PaintChannel>? _channels;

        /// <summary>Materialises on first access, so a stage nobody paints on allocates nothing.</summary>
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
            if (_coastPaint is null) _coastPaint = new PaintLayer(width, height);
            else _coastPaint.Resample(width, height);

            _channels ??= new[]
            {
                new PaintChannel
                {
                    Key = "coast", Label = "Coastline", Layer = _coastPaint,
                    Hint = "Forces land or sea. Painted coasts get the same beach ramp and "
                         + "shelf as generated ones.",
                    Tools = new[] { PaintTool.Land, PaintTool.Sea, PaintTool.Erase },
                },
            };
        }

        public override string Fingerprint()
            => _channels is null
                ? base.Fingerprint()
                : base.Fingerprint() + Painting.Fingerprint(_channels);

        /// <summary>
        /// The coastline, and the distance field derived from it. Everything expensive in this
        /// stage produces one of these two and nothing else.
        /// </summary>
        private sealed record Coastline(bool[] Land, float[] Sdf, string Key);

        /// <summary>
        /// The continent-shaping noise and the level the coastline sits at within it — everything
        /// expensive that a brush stroke cannot change. Cached as the field rather than as a
        /// thresholded mask so that painting can bias the noise and be thresholded *with* it.
        /// </summary>
        private sealed record ShapeCache(float[] Shape, float Threshold, float Spread, string Key);

        private Coastline? _coast;
        private ShapeCache? _shape;

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            int w = ctx.Width, h = ctx.Height;

            var coast = GetCoastline(ctx, w, h);
            ctx.Cancellation.ThrowIfCancellationRequested();

            var field = ApplyProfile(coast.Land, coast.Sdf, w, h, ctx);

            if (!ctx.IsPreview)
            {
                int n = 0;
                foreach (bool b in coast.Land) if (b) n++;
                ctx.Status?.Report($"Continents: land {(float)n / coast.Land.Length:P2}");
            }

            return field;
        }

        /// <summary>
        /// The coastline for the current settings, reusing the last one when nothing that
        /// shapes it has changed.
        ///
        /// The elevation parameters — plateau height, the ramps, the shelf — are pure functions
        /// of a coastline that they cannot themselves affect, yet re-deriving one costs the
        /// noise pass and four distance transforms, which is the bulk of this stage. Dragging
        /// Shelf Width used to pay all of it to change a multiply at the end.
        /// </summary>
        private Coastline GetCoastline(StageContext ctx, int w, int h)
        {
            var paint = _coastPaint;
            bool painted = paint is { IsEmpty: false };

            string rawKey = RawMaskKey(ctx, w, h);
            string key = CoastlineKey(ctx, w, h) + (painted ? "|paint=" + paint!.Version : "");

            var cached = Volatile.Read(ref _coast);
            if (cached is not null && cached.Key == key) return cached;

            // The noise pass dwarfs everything a stroke changes, so it is cached on its own key:
            // painting re-runs only the threshold, the cleanup and the distance transform, which
            // is what keeps the coast brush interactive.
            var cachedShape = Volatile.Read(ref _shape);
            ShapeCache shape;
            if (cachedShape is not null && cachedShape.Key == rawKey)
            {
                shape = cachedShape;
            }
            else
            {
                shape = BuildShape(ctx, w, h, rawKey);
                if ((long)w * h <= MaxCacheCells) Volatile.Write(ref _shape, shape);
                else Volatile.Write(ref _shape, null);
            }

            // Painting biases the noise and the result is thresholded once, rather than
            // thresholding the noise and then overriding the answer.
            //
            // Overriding produced *two* contours — the coastline the noise drew and the contour
            // where the brush passed some strength — and wherever they ran close and roughly
            // parallel, which is exactly what trimming a coast back looks like, the land caught
            // between them survived as a ribbon a cell or two wide. Biasing leaves one contour,
            // so there is no band for a ribbon to live in, and a light stroke now nudges the
            // shoreline instead of doing nothing until it crosses a threshold.
            var source = shape.Shape;
            float level = shape.Threshold;
            var land = new bool[source.Length];

            if (painted)
            {
                float push = shape.Spread;
                Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
                {
                    float ny = (y + 0.5f) / h;
                    int row = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        float s = paint!.Sample((x + 0.5f) / w, ny);
                        land[row + x] = source[row + x] + s * push > level;
                    }
                });
            }
            else
            {
                Parallel.For(0, land.Length, i => land[i] = source[i] > level);
            }

            land = Cleanup(land, w, h, Params.GetFloat("minFeature") * h);

            var result = new Coastline(land, DistanceField.Signed(land, w, h), key);

            // Neither array is ever written after this point, so publishing the reference is
            // the whole of the synchronisation needed — a bake and a dying preview can overlap
            // on the same stage instance, and both only ever read.
            if ((long)w * h <= MaxCacheCells) Volatile.Write(ref _coast, result);
            else Volatile.Write(ref _coast, null);

            return result;
        }

        /// <summary>
        /// The continent noise, the level the requested land fraction falls at within it, and how
        /// far the field spreads. The expensive half of this stage, and the half a brush stroke
        /// cannot change, which is why it is cached separately.
        /// </summary>
        private ShapeCache BuildShape(StageContext ctx, int w, int h, string key)
        {
            var field = BuildShapeField(ctx, w, h);
            ctx.Cancellation.ThrowIfCancellationRequested();

            // The land fraction is a property of the coastline, and settling it before any
            // elevation exists is what keeps it independent of the height profile. Taken on the
            // *unpainted* field on purpose: were it recomputed with the paint applied, brushing
            // sea into one bay would conjure replacement land somewhere else on the map to hold
            // the fraction, which is not what anyone means by painting a coastline.
            float threshold = field.Percentile(1f - Params.GetFloat("landFraction"));

            // How hard a full-strength stroke has to push to be certain of crossing the
            // threshold from anywhere in the field. The spread of the noise itself is that
            // scale, and taking it from percentiles rather than the extremes keeps one freak
            // cell from making every stroke weaker.
            float spread = MathF.Max(field.Percentile(0.99f) - field.Percentile(0.01f), 1e-4f);

            return new ShapeCache(field.Data, threshold, spread, key);
        }

        /// <summary>Above this, holding a mask and a distance field costs more than rebuilding them.</summary>
        private const long MaxCacheCells = 16_000_000;

        /// <summary>
        /// Opens then closes the land set, which deletes islands and severs threads thinner than
        /// the radius, then fills the matching pinholes and inlets.
        ///
        /// Runs on the finished mask — after any painting — so a coast the user drew is held to
        /// the same standard as one the noise produced. Doing it before the override was the bug
        /// that let brushed coastlines keep their slivers.
        /// </summary>
        private static bool[] Cleanup(bool[] land, int w, int h, float cells)
        {
            if (cells < 0.5f) return land;

            // Run back to back the two are erode(r), dilate(2r), erode(r) — the middle step
            // doing both dilations at once.
            land = Grow(land, w, h, -cells);
            land = Grow(land, w, h, 2f * cells);
            land = Grow(land, w, h, -cells);
            return land;
        }

        /// <summary>
        /// Everything the coastline depends on. Built from every parameter *except* the ones
        /// known to act only on elevation, so a parameter added later invalidates the cache by
        /// default and the failure mode of forgetting to update this list is a slow preview
        /// rather than a stale coastline.
        /// </summary>
        private static readonly HashSet<string> ElevationOnlyKeys = new()
        {
            "landHeight", "coastRamp", "inlandRise", "inlandScale",
            "shelfWidth", "shoreDrop", "shoreDepth", "oceanFloor",
        };

        private string CoastlineKey(StageContext ctx, int w, int h) => Key(ctx, w, h, ElevationOnlyKeys);

        /// <summary>
        /// Identity of the noise-and-threshold mask, which unlike the coastline does not depend on
        /// the cleanup radius — so changing Minimum Feature Size re-runs the morphology without
        /// paying for the noise pass again.
        /// </summary>
        private string RawMaskKey(StageContext ctx, int w, int h) => Key(ctx, w, h, NotInRawMask);

        private static readonly HashSet<string> NotInRawMask =
            new(ElevationOnlyKeys) { "minFeature" };

        private string Key(StageContext ctx, int w, int h, HashSet<string> exclude)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(w).Append('x').Append(h)
              .Append('|').Append(ctx.SeedFor("continents"))
              .Append('|').Append(ctx.IsPreview ? 'p' : 'f');   // preview trims octaves

            foreach (var d in Params.Definitions)
            {
                if (exclude.Contains(d.Key)) continue;
                sb.Append('|').Append(d.Key).Append('=')
                  .Append(Convert.ToString(Params.Get(d.Key),
                                           System.Globalization.CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        /// <summary>
        /// The continent-shaping noise, before any decision about where the coast falls. Only
        /// its ordering matters — the percentile threshold that follows is scale-invariant.
        /// </summary>
        private HeightField BuildShapeField(StageContext ctx, int w, int h)
        {
            var p = Params;

            int seed = ctx.SeedFor("continents") ^ p.GetInt("seed");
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

            float xScale = p.GetBool("aspectCorrect") ? ctx.Aspect : 1f;

            // Preview runs don't benefit from octaves finer than a pixel, so trim them.
            if (ctx.IsPreview)
            {
                int useful = (int)MathF.Ceiling(MathF.Log2(MathF.Max(w, h) / MathF.Max(freq, 0.1f)));
                octaves = Math.Clamp(Math.Min(octaves, useful), 1, octaves);
            }

            var shape = new HeightField(w, h);

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                float ny = (y + 0.5f) / h;
                int row = y * w;

                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) / w;

                    float v = TerrainNoise.WarpedFbm(
                        baseNoise, warpX, warpY,
                        nx * freq * xScale, ny * freq,
                        octaves, lacunarity, gain,
                        warpAmount, warpFreq, warpOctaves);

                    if (fragmentation > 0f)
                    {
                        float f = fragNoise.Fbm(nx * fragFreq * xScale, ny * fragFreq, 3, 2.07f, 0.55f);
                        v += f * fragmentation * 0.6f;
                    }

                    if (edgeMode != 0 && edgeStrength > 0f)
                        v -= TerrainNoise.EdgeFalloff(nx, ny, edgeMode, edgeMargin) * edgeStrength;

                    shape.Data[row + x] = v;
                }
            });

            return shape;
        }

        /// <summary>
        /// Turns the land mask into heights. Every value is a function of signed distance to
        /// the coast and nothing else, which is what makes the beaches and the shelf uniform
        /// all the way round the map.
        /// </summary>
        private HeightField ApplyProfile(bool[] land, float[] sdf, int w, int h, StageContext ctx)
        {
            var p = Params;

            float sea = Math.Clamp(ctx.SeaLevel, 0.001f, 0.99f);

            // Land must never sit exactly on the waterline: at that value whether a pixel
            // reads as land is decided by 16-bit rounding, and the game's coastline stops
            // agreeing with this one. One quantisation step up is unambiguous.
            float coastFloor = sea + 1f / 65535f;

            float plateau = MathF.Max(p.GetFloat("landHeight"), coastFloor);
            float coastRamp = MathF.Max(p.GetFloat("coastRamp"), 1e-5f);
            float inlandRise = p.GetFloat("inlandRise");
            float inlandScale = MathF.Max(p.GetFloat("inlandScale"), 1e-5f);

            float shelfWidth = MathF.Max(p.GetFloat("shelfWidth"), 1e-5f);
            float shoreDrop = p.GetFloat("shoreDrop");
            float shoreDepth = p.GetFloat("shoreDepth");
            float abyss = sea * Math.Clamp(p.GetFloat("oceanFloor"), 0f, 0.99f);

            float landRange = plateau - sea;
            float oceanRange = sea - abyss;

            // Distance arrives in cells; dividing by the height puts it in the same normalised
            // units the parameters are expressed in, so a preview and an export get identical
            // beaches rather than beaches that are the same number of pixels.
            float toNormalised = 1f / h;

            var field = new HeightField(w, h);
            var data = field.Data;

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int i = row + x;
                    float d = sdf[i] * toNormalised;

                    if (land[i])
                    {
                        float v = sea + landRange * TerrainNoise.SmoothRamp(d / coastRamp);
                        if (inlandRise > 0f)
                            v += inlandRise * TerrainNoise.SmoothRamp(d / inlandScale);
                        data[i] = MathF.Max(v, coastFloor);
                    }
                    else
                    {
                        data[i] = sea - oceanRange
                                * Shoreline.DepthFraction(-d, shoreDrop, shoreDepth, shelfWidth);
                    }
                }
            });

            field.Clamp01();
            return field;
        }

        /// <summary>
        /// Morphological dilate (<paramref name="cells"/> positive) or erode (negative) of the
        /// land set by an exact Euclidean radius. Exact matters twice over: an approximate
        /// distance would make the operation direction-dependent and leave the diagonal coasts
        /// ragged where the axis-aligned ones came out clean, and erode and dilate have to be
        /// each other's inverse or the three-step sequence below would trim every coast.
        /// </summary>
        private static bool[] Grow(bool[] land, int w, int h, float cells)
        {
            if (MathF.Abs(cells) < 0.25f) return land;

            // The two directions must break ties oppositely, or a cell sitting exactly at the
            // radius is claimed by both operations and the round trip loses it. Growing takes
            // the boundary cell, shrinking gives it up: dilate is >=, erode is >. With both
            // strict, a radius of 7.5 on a square grid — where distance 8.0 is achievable
            // exactly — dilated 7 rings and eroded back 8.
            float[] sdf = DistanceField.Signed(land, w, h);
            var result = new bool[land.Length];

            if (cells > 0f)
                Parallel.For(0, result.Length, i => result[i] = sdf[i] >= -cells);
            else
                Parallel.For(0, result.Length, i => result[i] = sdf[i] > -cells);

            return result;
        }
    }
}
