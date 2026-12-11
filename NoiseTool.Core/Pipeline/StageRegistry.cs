using NoiseTool.Stages;

namespace NoiseTool.Pipeline
{
    public sealed record StageDescriptor(string Name, string Category, Func<PipelineStage> Create);

    /// <summary>
    /// The catalogue the "Add stage" menu is built from.
    /// New page = one class + one line here.
    /// </summary>
    public static class StageRegistry
    {
        public static IReadOnlyList<StageDescriptor> All { get; } = new List<StageDescriptor>
        {
            new("Continents", "Generate", () => new ContinentStage()),
            new("Import Heightmap", "Generate", () => new ImportStage()),
            new("Base Noise (fractal relief)", "Generate", () => new BaseNoiseStage()),
            new("Base Relief", "Terrain", () => new BaseReliefStage()),
            new("Ridges & Mountains", "Terrain", () => new RidgeStage()),
            new("Rolling Hills", "Terrain", () => new HillStage()),
            new("Mountain Range (painted)", "Paint", () => new RangePaintStage()),
            new("Hand Paint (relief)", "Paint", () => new HeightPaintStage()),
            new("Coastal Depth", "Terrain", () => new ShorelineStage()),
            new("Contrast", "Terrain", () => new ContrastStage()),
            new("Hydraulic Erosion (GPU)", "Erode", () => new HydraulicErosionStage()),
            new("Upscale", "Resolution", () => new UpscaleStage()),
            new("Remove Tiny Islands", "Cleanup", () => new TinyIslandStage()),
            new("Tectonic World", "Generate", () => new TectonicWorldStage()),
            new("Fit to CK3", "Cleanup", () => new Ck3FitStage()),
        };

        private static readonly Lazy<Dictionary<string, StageDescriptor>> ByTypeName =
            new(() => All.ToDictionary(d => d.Create().GetType().Name, StringComparer.Ordinal));

        /// <summary>
        /// Creates a stage from its CLR type name, as stored in presets. Returns null for a
        /// type this build does not have, which is how presets survive a stage being removed
        /// or renamed. The type name is used rather than the display name because display
        /// names are prose and get reworded.
        /// </summary>
        public static PipelineStage? CreateByTypeName(string typeName) =>
            ByTypeName.Value.TryGetValue(typeName, out var d) ? d.Create() : null;
    }
}
