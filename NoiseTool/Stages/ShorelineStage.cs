using NoiseTesting.Core;
using NoiseTesting.Pipeline;

namespace NoiseTesting.Stages
{
    /// <summary>
    /// Clears the shallows off a coastline, whatever produced it.
    ///
    /// CK3 shades water by depth, so seabed that sits only a little under WATERLEVEL is legally
    /// ocean and draws as wet ground with the terrain texture showing through — a muddy apron
    /// that is neither usable land nor recognisable water. <see cref="ContinentStage"/> avoids
    /// making one, but plenty of things reintroduce it: an imported heightmap whose bathymetry
    /// was authored for a different renderer, a source that spends most of its range above the
    /// waterline and almost none below, and hydraulic erosion, which deposits everything it
    /// carries the moment the water slows down — which is to say, in the shallows.
    ///
    /// This only ever pushes the seabed <i>down</i>, and only where it is too shallow for the
    /// distance it sits offshore. Bathymetry that is already deep enough is left exactly as it
    /// is, so trenches and basins survive. Land is not touched at all, which means the
    /// coastline this stage is given is the coastline it returns — nothing moves across the
    /// waterline in either direction.
    /// </summary>
    public sealed class ShorelineStage : PipelineStage
    {
        public override string DisplayName => "Coastal Depth";

        public override string Description =>
            "Deepens sea that sits too close to the waterline, so shallow coast reads as "
            + "water in game instead of as surfaced mud. Never moves the coastline.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new FloatParam
            {
                Key = "shoreDrop", Label = "Shore Drop", Group = "Shoreline",
                Min = 0.0005f, Max = 0.03f, Default = 0.0025f, Decimals = 4,
                Tooltip = "How far offshore the seabed is required to get properly underwater, "
                        + "as a fraction of map height. This is the width of the shallow apron "
                        + "CK3 draws as wet ground, so smaller is cleaner.",
            },
            new FloatParam
            {
                Key = "shoreDepth", Label = "Shore Depth", Group = "Shoreline",
                Min = 0.1f, Max = 1f, Default = 0.6f, Decimals = 2,
                Tooltip = "Depth required at the end of the Shore Drop, as a fraction of the way "
                        + "to the ocean floor.",
            },
            new FloatParam
            {
                Key = "shelfWidth", Label = "Shelf Width", Group = "Shoreline",
                Min = 0.004f, Max = 0.2f, Default = 0.03f, Decimals = 3,
                Tooltip = "Distance offshore at which the required depth reaches the ocean floor. "
                        + "Beyond this the stage asks for full depth and leaves anything deeper alone.",
            },
            new FloatParam
            {
                Key = "oceanFloor", Label = "Ocean Floor", Group = "Shoreline",
                Min = 0f, Max = 0.9f, Default = 0f, Decimals = 3,
                Tooltip = "Depth the profile works towards, as a fraction of sea level. "
                        + "0 is vanilla's pure black deep ocean.",
            },

            new FloatParam
            {
                Key = "strength", Label = "Strength", Group = "Shoreline",
                Min = 0f, Max = 1f, Default = 1f, Decimals = 2,
                Tooltip = "How far to move shallow seabed towards the required depth. 1 enforces "
                        + "the profile outright; lower values blend towards it, keeping some of "
                        + "whatever detail was there.",
            },
        };

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);

            var p = Params;
            float sea = ctx.SeaLevel;
            float shoreDrop = p.GetFloat("shoreDrop");
            float shoreDepth = p.GetFloat("shoreDepth");
            float shelfWidth = p.GetFloat("shelfWidth");
            float abyss = sea * Math.Clamp(p.GetFloat("oceanFloor"), 0f, 0.99f);
            float strength = p.GetFloat("strength");

            if (strength <= 0f) return input;

            // Distance to the waterline, in normalised units so the apron is the same width on
            // a preview as on an export.
            float[] toCoast = DistanceField.ToCoast(input, sea);
            ctx.Cancellation.ThrowIfCancellationRequested();

            var result = new HeightField(input.Width, input.Height);

            Parallel.For(0, input.Data.Length, i =>
            {
                float height = input.Data[i];
                if (height > sea) { result.Data[i] = height; return; }

                float required = Shoreline.Height(-toCoast[i], sea, abyss, shoreDrop, shoreDepth, shelfWidth);

                // Only ever deeper. Taking the minimum is what preserves existing bathymetry:
                // a trench already below the profile is left untouched rather than being
                // dragged up to meet it.
                result.Data[i] = height <= required
                    ? height
                    : height + (required - height) * strength;
            });

            return result;
        }
    }
}
