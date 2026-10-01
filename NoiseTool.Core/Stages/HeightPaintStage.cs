using NoiseTool.Core;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// Hand-painted relief, as a stage: raise and lower, smooth, and flatten-to-a-level, each
    /// recorded in a paint layer rather than applied destructively. Because the strokes live in
    /// the pipeline, they survive every parameter change upstream, replay identically at any
    /// resolution — layers are sampled in normalised space like everything else — and anything
    /// placed after this stage, erosion included, works on the painted terrain.
    ///
    /// Honours the stage contract's waterline rule: painting here never moves a cell across
    /// <c>ctx.SeaLevel</c> in either direction. Land can be sculpted down to one quantisation
    /// step above the plane and no further; the seabed likewise stays below it. Coastlines are
    /// the generator's to decide — paint them with the Continents stage's coast brush.
    /// </summary>
    public sealed class HeightPaintStage : PipelineStage, IPaintable
    {
        public override string DisplayName => "Hand Paint (relief)";

        public override string Description =>
            "Brush-painted elevation changes, kept as layers inside the pipeline. Raise and "
            + "lower relief, smooth it, or flatten toward a picked height. Never moves the "
            + "coastline; use the Continents stage's coast brush for that.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new FloatParam
            {
                Key = "amplitude", Label = "Raise / Lower Ceiling", Group = "Painting",
                Min = 0.01f, Max = 1f, Default = 0.25f, Decimals = 3,
                Tooltip = "The most a raise can add, and a lower can take away, in 0..1 map units. "
                        + "This is a ceiling, not a rate: strokes accumulate toward it and stop "
                        + "there, so painting the same spot forever cannot run away. CK3 spends "
                        + "about 0.4 of the range on land, so 0.25 reaches mountain height from "
                        + "a coastal plain; raise it for full-range sculpting.",
            },
            new FloatParam
            {
                Key = "smoothRadius", Label = "Smoothing Radius", Group = "Painting",
                Min = 0.001f, Max = 0.03f, Default = 0.006f, Decimals = 4,
                Tooltip = "Radius of the blur the Smooth brush blends toward, as a fraction of "
                        + "map height — resolution-independent like the brushes themselves.",
            },
        };

        private PaintLayer? _delta;
        private PaintLayer? _smooth;
        private PaintLayer? _flatten;
        private PaintLayer? _flattenTarget;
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
            if (_delta is null)
            {
                _delta = new PaintLayer(width, height);
                _smooth = new PaintLayer(width, height);
                _flatten = new PaintLayer(width, height);
                _flattenTarget = new PaintLayer(width, height);
            }
            else
            {
                _delta.Resample(width, height);
                _smooth!.Resample(width, height);
                _flatten!.Resample(width, height);
                _flattenTarget!.Resample(width, height);
            }

            _channels ??= new[]
            {
                new PaintChannel
                {
                    Key = "delta", Label = "Raise / Lower", Layer = _delta,
                    Hint = "Sculpts height up or down. Strokes accumulate toward the ceiling set "
                         + "by Raise / Lower Ceiling in the stage settings, then stop.",
                    Tools = new[] { PaintTool.Raise, PaintTool.Lower, PaintTool.Erase },
                },
                new PaintChannel
                {
                    Key = "smooth", Label = "Smooth", Layer = _smooth!,
                    Hint = "Blends the terrain toward a blurred copy of itself.",
                    Tools = new[] { PaintTool.Smooth, PaintTool.Erase },
                },
                new PaintChannel
                {
                    Key = "flatten", Label = "Flatten", Layer = _flatten!, Aux = _flattenTarget,
                    Hint = "Pulls terrain toward the height under the cursor where each stroke began.",
                    Tools = new[] { PaintTool.Flatten, PaintTool.Erase },
                },
            };
        }

        public override string Fingerprint()
            => _channels is null
                ? base.Fingerprint()
                : base.Fingerprint() + Painting.Fingerprint(_channels);

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);

            bool hasDelta = _delta is { IsEmpty: false };
            bool hasSmooth = _smooth is { IsEmpty: false };
            bool hasFlatten = _flatten is { IsEmpty: false };

            // Nothing painted: pass the field through untouched. Returning the input is safe
            // because no stage may mutate what it is given.
            if (!hasDelta && !hasSmooth && !hasFlatten) return input;

            int w = ctx.Width, h = ctx.Height;
            float sea = ctx.SeaLevel;
            float landFloor = sea + 1f / 65535f;
            float seaCeiling = sea - 1f / 65535f;
            float amplitude = Params.GetFloat("amplitude");

            float[]? blurred = hasSmooth
                ? Painting.Blur(input.Data, w, h,
                    MathF.Max(Params.GetFloat("smoothRadius") * h, 1f), ctx.Cancellation)
                : null;

            var delta = _delta;
            var smooth = _smooth;
            var flatten = _flatten;
            var flattenTarget = _flattenTarget;

            var output = new HeightField(w, h);
            var src = input.Data;
            var dst = output.Data;

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                float ny = (y + 0.5f) / h;
                int row = y * w;

                for (int x = 0; x < w; x++)
                {
                    int i = row + x;
                    float nx = (x + 0.5f) / w;
                    float v = src[i];

                    if (hasDelta)
                        v += delta!.Sample(nx, ny) * amplitude;

                    if (hasFlatten)
                    {
                        float fw = Math.Clamp(flatten!.Sample(nx, ny), 0f, 1f);
                        if (fw > 0f)
                        {
                            float target = (flattenTarget!.Sample(nx, ny) + 1f) * 0.5f;
                            v += (target - v) * fw;
                        }
                    }

                    if (blurred is not null)
                    {
                        float sw = Math.Clamp(smooth!.Sample(nx, ny), 0f, 1f);
                        if (sw > 0f) v += (blurred[i] - v) * sw;
                    }

                    // The waterline rule: whatever was painted, a cell keeps its side of the sea.
                    if (src[i] > sea) { if (v < landFloor) v = landFloor; }
                    else { if (v > seaCeiling) v = seaCeiling; }

                    dst[i] = Math.Clamp(v, 0f, 1f);
                }
            });

            return output;
        }
    }
}
