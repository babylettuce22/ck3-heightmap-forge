using NoiseTool.Core;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// Deletes isolated specks of land: every 8-connected land component no larger than
    /// <c>Maximum Island Area</c>, measured relative to the whole map. See
    /// <see cref="IslandCleanup"/> for the rules, which the CK3 generator applies identically to
    /// imported heightmaps.
    ///
    /// Belongs after anything that can leave land fragments — the generator, resizing, relief and
    /// erosion — and before Coastal Depth, which then shapes the seabed around the coastline that
    /// is left. It is the one stage besides a generator that moves cells across the waterline, and
    /// it only ever moves them one way: whole islands down into the sea.
    ///
    /// A preview runs the same rule at preview resolution, so an island smaller than a preview
    /// cell, or a one-pixel neck that joins two pieces only at full size, can decide differently
    /// there. Preview: Full is the definitive view.
    /// </summary>
    public sealed class TinyIslandStage : PipelineStage
    {
        public override string DisplayName => "Remove Tiny Islands";

        public override string Description =>
            "Turns isolated specks of land into sea. Only whole islands go: peninsulas, narrow "
            + "necks and lakes are never touched.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new FloatParam
            {
                Key = "maxArea", Label = "Maximum Island Area", Group = "Cleanup",
                Min = 0f, Max = 4096f, Default = 64f, Decimals = 0,
                Tooltip = "Islands this size or smaller are removed, in pixels of a 4096x2048 map. "
                        + "The cutoff scales with the map's area, so the same island goes at every "
                        + "resolution: 64 here is 16 px at 2048x1024 and 256 px at 8192x4096. "
                        + "The status bar shows the cutoff at the current size. 0 removes nothing.",
            },
        };

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);

            double cutoff = IslandCleanup.Cutoff(Params.GetFloat("maxArea"), input.Width, input.Height);
            long maxArea = IslandCleanup.MaxArea(cutoff);

            var land = IslandCleanup.LandBits(input.Data, input.Width, input.Height, ctx.SeaLevel);
            var islands = IslandCleanup.Find(land, input.Width, input.Height, maxArea, null, ctx.Cancellation);

            HeightField result = input;
            long pixels = 0;
            if (islands.Count > 0)
            {
                result = input.Clone();
                pixels = IslandCleanup.Fill(result.Data, input.Width, input.Height, land, islands, ctx.SeaLevel);
            }

            var report = new IslandCleanup.Report(islands.Count, pixels, cutoff, input.Width, input.Height);
            ctx.Status?.Report($"Remove Tiny Islands: {report}");
            return result;
        }
    }
}
