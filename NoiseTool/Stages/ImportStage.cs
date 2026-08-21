using NoiseTesting.Core;
using NoiseTesting.Pipeline;

namespace NoiseTesting.Stages
{
    /// <summary>
    /// Starts the pipeline from an existing heightmap instead of from noise.
    ///
    /// This is the way in for a map you already have — a vanilla CK3 heightmap you want to
    /// modify, a real-world DEM, something sketched by hand in an image editor. Once it is in,
    /// it is an ordinary heightfield and every other stage applies to it: put Ridges after this
    /// to raise mountains on a hand-drawn continent, or erosion to cut real drainage into it.
    ///
    /// The awkward part of importing is not reading the file, it is the vertical datum. A
    /// heightmap is only meaningful relative to its own waterline, and the pipeline's stages
    /// all measure against <see cref="StageContext.SeaLevel"/> — they decide what is land, what
    /// gets eroded, and where mountains may grow from it. An image whose sea sits at 0.5, or at
    /// 0, would otherwise import as a map that is entirely land or entirely ocean while looking
    /// perfectly correct on screen. <b>Align Waterline</b> rebases the source onto the project's
    /// waterline, rescaling the land and the sea separately so that the coastline itself lands
    /// exactly where it did in the original.
    /// </summary>
    public sealed class ImportStage : PipelineStage
    {
        public override string DisplayName => "Import Heightmap";

        public override string Description =>
            "Loads an existing heightmap as the starting point. 16-bit PNG is read at full "
            + "precision; other formats come in at 8 bits.";

        public override bool IsGenerator => true;

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new FileParam
            {
                Key = "path", Label = "Heightmap File", Group = "Source",
                Filter = "Heightmap images|*.png;*.bmp;*.tif;*.tiff;*.jpg;*.jpeg"
                       + "|PNG (16-bit supported)|*.png|All files|*.*",
                Tooltip = "The image to start from. A 16-bit greyscale PNG — what CK3 itself "
                        + "uses — keeps all 65536 levels; anything else is 8 bit and will show "
                        + "terracing on gentle slopes unless you add some Smoothing.",
            },
            new EnumParam
            {
                Key = "fit", Label = "Fit", Group = "Source",
                Options = new[] { "Stretch", "Contain (letterbox)", "Cover (crop)" },
                Default = 0,
                Tooltip = "How to reconcile the image's shape with the project's. Stretch "
                        + "distorts to fill; Contain keeps the aspect and floods the margins "
                        + "with ocean; Cover keeps the aspect and crops the overhang.",
            },
            new BoolParam
            {
                Key = "flipY", Label = "Flip Vertically", Group = "Source", Default = false,
                Tooltip = "For sources that count rows from the bottom rather than the top.",
            },

            new BoolParam
            {
                Key = "alignWaterline", Label = "Align Waterline", Group = "Levels", Default = true,
                Tooltip = "Rebase the source's waterline onto the project's sea level, scaling "
                        + "land and sea separately so the coastline does not move. Leave this on "
                        + "unless the file was produced by this tool at the same sea level — "
                        + "every later stage decides what is land by comparing against it.",
            },
            new FloatParam
            {
                Key = "srcWaterline", Label = "Source Waterline", Group = "Levels",
                Min = 0f, Max = 1f, Default = Ck3.SeaLevelNormalised, Decimals = 4,
                Tooltip = "Where the waterline sits in the file, as a fraction of its full range. "
                        + "A CK3 heightmap.png is 0.0745 (19 of 255). Terrain exported from most "
                        + "other tools puts it at 0, or at 0.5 for signed elevation data.",
            },
            new FloatParam
            {
                Key = "landCeiling", Label = "Land Ceiling", Group = "Levels",
                Min = 0.1f, Max = 1f, Default = 0.6f, Decimals = 3,
                Tooltip = "Height the source's highest point is rescaled to. Below 1 so the "
                        + "stages after this one still have somewhere to add.",
            },
            new FloatParam
            {
                Key = "oceanFloor", Label = "Ocean Floor", Group = "Levels",
                Min = 0f, Max = 0.9f, Default = 0f, Decimals = 3,
                Tooltip = "Depth the source's deepest point is rescaled to, as a fraction of sea "
                        + "level. 0 puts the deep ocean at pure black, as in vanilla.",
            },

            new FloatParam
            {
                Key = "smooth", Label = "Smoothing", Group = "Cleanup",
                Min = 0f, Max = 6f, Default = 0f, Decimals = 1,
                Tooltip = "Blur radius in cells, applied after resampling. An 8-bit source has "
                        + "only 256 levels, which on a shallow slope reads as a staircase of "
                        + "flat terraces; a radius of 1 to 2 turns those back into a gradient.",
            },
        };

        /// <summary>
        /// The file's path does not change when its contents do, so the timestamp and length
        /// go into the fingerprint. Without them, editing the image in another program and
        /// saving would leave every preview and bake cache serving the old picture.
        /// </summary>
        public override string Fingerprint()
        {
            string path = Params.GetString("path");
            string stamp = "none";
            if (!string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists) stamp = $"{info.LastWriteTimeUtc.Ticks}:{info.Length}";
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    stamp = "unreadable";
                }
            }
            return base.Fingerprint() + ";file@" + stamp;
        }

        private sealed record Source(HeightField Field, HeightmapFile.Info Detail, string Key);

        private Source? _source;

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            var p = Params;
            int w = ctx.Width, h = ctx.Height;
            float sea = ctx.SeaLevel;

            string path = p.GetString("path");
            if (string.IsNullOrWhiteSpace(path))
            {
                // Nothing chosen yet. An empty field at sea level is a truthful "no map here"
                // and lets the rest of the pipeline run instead of throwing on every preview.
                ctx.Status?.Report("Import: no file selected");
                var empty = new HeightField(w, h);
                empty.Fill(sea);
                return empty;
            }

            var src = LoadSource(path, ctx);
            ctx.Cancellation.ThrowIfCancellationRequested();

            var field = Fit(src.Field, w, h, p.GetInt("fit"), p.GetBool("flipY"));
            ctx.Cancellation.ThrowIfCancellationRequested();

            Rescale(field, ctx);

            float radius = p.GetFloat("smooth");
            if (radius >= 0.5f) Blur(field, (int)MathF.Round(radius), ctx);

            field.Clamp01();

            if (!ctx.IsPreview)
                ctx.Status?.Report(
                    $"Import: {src.Detail.Width}x{src.Detail.Height}, "
                    + $"{src.Detail.BitsPerSample}-bit via {src.Detail.Reader}");

            return field;
        }

        /// <summary>
        /// Decodes the file, holding onto the result. Re-reading and inflating a
        /// vanilla-resolution PNG on every parameter change would make the stage unusable;
        /// the timestamp in the key means an edit on disk still takes effect.
        /// </summary>
        private Source LoadSource(string path, StageContext ctx)
        {
            string key = Fingerprint();
            var cached = Volatile.Read(ref _source);
            if (cached is not null && cached.Key == key) return cached;

            ctx.Status?.Report($"Import: reading {Path.GetFileName(path)}…");

            var (field, detail) = HeightmapFile.Load(path);
            var loaded = new Source(field, detail, key);
            Volatile.Write(ref _source, loaded);
            return loaded;
        }

        /// <summary>Resamples the source to the project's resolution under the chosen fit rule.</summary>
        private static HeightField Fit(HeightField src, int w, int h, int mode, bool flipY)
        {
            HeightField placed;

            if (mode == 0)
            {
                placed = src.Resample(w, h);
            }
            else
            {
                // Contain shrinks until the whole image is inside; Cover grows until it covers.
                double sx = (double)w / src.Width;
                double sy = (double)h / src.Height;
                double scale = mode == 1 ? Math.Min(sx, sy) : Math.Max(sx, sy);

                int tw = Math.Max(1, (int)Math.Round(src.Width * scale));
                int th = Math.Max(1, (int)Math.Round(src.Height * scale));
                var scaled = src.Resample(tw, th);

                placed = new HeightField(w, h);

                // Margins read as deep ocean rather than as height zero of the source's range:
                // "outside the map" is water, and 0 here means the same thing after rescaling.
                int ox = (w - tw) / 2, oy = (h - th) / 2;
                Parallel.For(0, h, y =>
                {
                    int sy2 = y - oy;
                    int row = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int sx2 = x - ox;
                        placed.Data[row + x] =
                            (uint)sx2 < (uint)tw && (uint)sy2 < (uint)th
                                ? scaled.Data[sy2 * tw + sx2]
                                : 0f;
                    }
                });
            }

            if (!flipY) return placed;

            var flipped = new HeightField(w, h);
            Parallel.For(0, h, y =>
                Array.Copy(placed.Data, (h - 1 - y) * w, flipped.Data, y * w, w));
            return flipped;
        }

        /// <summary>
        /// Moves the source onto the project's vertical datum.
        ///
        /// The two sides of the waterline are scaled independently on purpose. A single linear
        /// map cannot both put the coastline on <c>SeaLevel</c> and use the height budget
        /// sensibly, because CK3 spends only a twentieth of the range below the waterline and
        /// almost every source spends far more. Splitting it keeps the coastline exact — which
        /// is the thing the user actually drew — and lets each side fill its own budget.
        /// </summary>
        private void Rescale(HeightField field, StageContext ctx)
        {
            var p = Params;
            float sea = Math.Clamp(ctx.SeaLevel, 0.001f, 0.99f);

            if (!p.GetBool("alignWaterline")) return;

            float srcSea = Math.Clamp(p.GetFloat("srcWaterline"), 0f, 1f);
            float ceiling = MathF.Max(p.GetFloat("landCeiling"), sea + 0.01f);
            float abyss = sea * Math.Clamp(p.GetFloat("oceanFloor"), 0f, 0.99f);

            var (min, max) = field.Range();

            // Guard the degenerate cases: a source entirely above or entirely below its own
            // stated waterline has no span on one side to divide by.
            float landSpan = MathF.Max(max - srcSea, 1e-6f);
            float seaSpan = MathF.Max(srcSea - min, 1e-6f);
            float landRange = ceiling - sea;
            float seaRange = sea - abyss;

            // Land must clear the waterline by a whole quantisation step, or 16-bit rounding
            // decides whether the coast is land and the game disagrees with the picture.
            float coastFloor = sea + 1f / 65535f;

            var d = field.Data;
            Parallel.For(0, d.Length, i =>
            {
                float v = d[i];
                d[i] = v > srcSea
                    ? MathF.Max(sea + (v - srcSea) / landSpan * landRange, coastFloor)
                    : sea - (srcSea - v) / seaSpan * seaRange;
            });
        }

        /// <summary>
        /// Separable box blur. Two passes of a box are not a Gaussian, but the job here is
        /// dissolving 8-bit quantisation terraces, and for that any low-pass will do.
        /// </summary>
        private static void Blur(HeightField field, int radius, StageContext ctx)
        {
            if (radius < 1) return;
            int w = field.Width, h = field.Height;
            var tmp = new float[field.Data.Length];
            var src = field.Data;

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    float sum = 0;
                    int n = 0;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int xx = x + k;
                        if (xx < 0 || xx >= w) continue;
                        sum += src[row + xx];
                        n++;
                    }
                    tmp[row + x] = sum / n;
                }
            });

            Parallel.For(0, w, new ParallelOptions { CancellationToken = ctx.Cancellation }, x =>
            {
                for (int y = 0; y < h; y++)
                {
                    float sum = 0;
                    int n = 0;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int yy = y + k;
                        if (yy < 0 || yy >= h) continue;
                        sum += tmp[yy * w + x];
                        n++;
                    }
                    src[y * w + x] = sum / n;
                }
            });
        }
    }
}
