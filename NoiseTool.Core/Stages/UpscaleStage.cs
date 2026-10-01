using NoiseTool.Core;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// Raises the working resolution partway through the pipeline.
    ///
    /// This exists so the expensive, resolution-dependent passes — erosion above all — can run
    /// on a small grid where they are fast, and only then be magnified to CK3 export size.
    /// Everything before this stage works at the project's base resolution; everything after
    /// it works at the enlarged one.
    ///
    /// Upscaling adds no detail. It makes existing terrain bigger and correspondingly smoother,
    /// so a drainage channel four cells wide at base resolution becomes a soft sixteen-cell
    /// valley after a 4x upscale. Follow it with a detail or second erosion pass to put
    /// fine structure back at the new scale.
    /// </summary>
    public sealed class UpscaleStage : PipelineStage
    {
        public override string DisplayName => "Upscale";

        public override string Description =>
            "Enlarges the heightfield so later passes run at export resolution. "
            + "Adds no detail of its own.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new EnumParam
            {
                Key = "mode", Label = "Mode", Group = "Resolution",
                Options = new[] { "Multiply", "Target Size" },
                Default = 0,
                Tooltip = "Multiply scales by a whole number. Target Size goes to exact "
                        + "dimensions, for hitting a specific CK3 heightmap size.",
            },
            new IntParam
            {
                Key = "factor", Label = "Factor", Group = "Resolution",
                Min = 2, Max = 16, Default = 2,
                Tooltip = "Multiplier applied to both axes. Used in Multiply mode.",
            },
            new IntParam
            {
                // CK3 vanilla size, so switching to Target Size mode already lands on it.
                Key = "targetWidth", Label = "Target Width", Group = "Resolution",
                Min = 256, Max = 32768, Default = 18432,
            },
            new IntParam
            {
                Key = "targetHeight", Label = "Target Height", Group = "Resolution",
                Min = 256, Max = 32768, Default = 9216,
            },
            new EnumParam
            {
                Key = "filter", Label = "Filter", Group = "Resolution",
                Options = new[] { "Catmull-Rom (sharp)", "Bilinear (smooth)" },
                Default = 0,
                Tooltip = "Catmull-Rom keeps ridge lines crisp. Bilinear is softer and slightly "
                        + "faster, and will not overshoot into new extremes.",
            },
        };

        public override (int Width, int Height) TransformSize(int width, int height)
        {
            var p = Params;
            if (p.GetInt("mode") == 0)
            {
                int f = Math.Max(1, p.GetInt("factor"));
                return (width * f, height * f);
            }
            return (Math.Max(1, p.GetInt("targetWidth")), Math.Max(1, p.GetInt("targetHeight")));
        }

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);

            var (tw, th) = TransformSize(input.Width, input.Height);

            // A preview only gets scaled back down for display, so magnifying it past the
            // preview budget burns memory to show nothing. Clamp, preserving aspect.
            if (ctx.IsPreview && ctx.PreviewLongEdge > 0)
            {
                int longEdge = Math.Max(tw, th);
                if (longEdge > ctx.PreviewLongEdge)
                {
                    double scale = (double)ctx.PreviewLongEdge / longEdge;
                    tw = Math.Max(1, (int)Math.Round(tw * scale));
                    th = Math.Max(1, (int)Math.Round(th * scale));
                }
            }

            if (tw == input.Width && th == input.Height) return input;

            // Downscaling here would silently throw away detail the user asked to keep;
            // only ever enlarge.
            if (tw < input.Width || th < input.Height)
            {
                if (!ctx.IsPreview) return input;
            }

            ctx.Status?.Report($"upscaling to {tw} x {th}");

            var result = Params.GetInt("filter") == 0
                ? input.ResampleCubic(tw, th)
                : input.Resample(tw, th);

            // ResampleCubic holds each value between the samples it sits between, so there is no
            // ringing left to clean up here; this is belt and braces against a stage upstream
            // having left something fractionally outside the range.
            result.Clamp01();
            return result;
        }
    }
}
