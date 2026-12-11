using NoiseTool.Core;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// Makes a field what CK3 and Ck3MapGen expect of a Forge heightmap, which is handed over as
    /// already on CK3's scale and never normalised again. Meant as the last stage.
    ///
    ///   Sea level   nothing water sits in the few steps under the waterline (19/255), where CK3
    ///               draws water as wet ground with the terrain showing through;
    ///   Land        land heights are remapped, by rank, onto the spread the shipped presets
    ///               produce, so the generator's terrain tiers, impassable cut and snow line see the
    ///               hypsometry they were tuned on. The remap is monotonic: every slope keeps its
    ///               direction, every peak stays a peak, and no pixel changes sides of the coast;
    ///   Range       land from the first step above the sea to a peak under the ceiling.
    ///
    /// The target came from the Continents and Pangaea presets' output on three seeds (2026-12-10).
    /// </summary>
    public sealed class Ck3FitStage : PipelineStage
    {
        public override string DisplayName => "Fit to CK3";
        public override string Description => "Pins the sea at CK3's waterline and spreads land heights like the shipped map types.";

        /// <summary>Land quantiles the target is given at.</summary>
        public static readonly double[] Quantiles = { 0, .05, .1, .2, .3, .4, .5, .6, .7, .8, .9, .95, .97, .99, .999, 1 };

        /// <summary>Land heights, of 255, at those quantiles.</summary>
        public static readonly double[] Target = { 20.0, 20.2, 20.5, 21.0, 21.8, 23.0, 25.0, 29.7, 38.2, 55.7, 107.5, 161.3, 183.8, 211.9, 241.6, 250.0 };

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new FloatParam { Key = "strength", Label = "Height spread match", Group = "CK3", Default = 0.85f, Min = 0f, Max = 1f,
                Tooltip = "How far land heights are moved onto the shipped map types' spread. 0 leaves them as they are." },
            new FloatParam { Key = "lift", Label = "Mountain lift", Group = "CK3", Default = 1f, Min = 0.5f, Max = 1.5f,
                Tooltip = "Scales the target above the lowlands: below 1 for a lower world, above for a higher one." },
            new IntParam { Key = "shoreGap", Label = "Clear steps under the waterline", Group = "CK3", Default = 3, Min = 1, Max = 10 },
            new FloatParam { Key = "peak", Label = "Highest peak (of 255)", Group = "CK3", Default = 250f, Min = 100f, Max = 255f, Decimals = 0 },
        };

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);
            var f = input.Clone();
            int n = f.Data.Length;
            float sea = ctx.SeaLevel, step = 1f / 255f;
            float firstLand = sea + step, shoreMax = sea - Params.GetInt("shoreGap") * step;
            float strength = Params.GetFloat("strength"), lift = Params.GetFloat("lift");
            float peak = Params.GetFloat("peak") / 255f;

            // The land's own quantiles, sampled.
            var land = new List<float>(n / 2);
            int stride = Math.Max(1, n / (1 << 21));
            for (int i = 0; i < n; i += stride) if (f.Data[i] > sea) land.Add(f.Data[i]);
            land.Sort();
            var src = Quantiles.Select(q => land.Count == 0 ? sea : land[(int)Math.Round(q * (land.Count - 1))]).ToArray();
            for (int k = 1; k < src.Length; k++) if (src[k] <= src[k - 1]) src[k] = src[k - 1] + 1e-6f;
            var target = Target.Select(t => (float)((20.0 + (t - 20.0) * lift) / 255.0)).ToArray();

            Parallel.For(0, n, new ParallelOptions { CancellationToken = ctx.Cancellation }, i =>
            {
                float v = f.Data[i];
                if (v > sea)
                {
                    int k = Array.BinarySearch(src, v);
                    if (k < 0) k = ~k;
                    k = Math.Clamp(k, 1, src.Length - 1);
                    float t = Math.Clamp((v - src[k - 1]) / (src[k] - src[k - 1]), 0f, 1f);
                    float aim = target[k - 1] + (target[k] - target[k - 1]) * t;
                    float outV = v + (aim - v) * strength;
                    f.Data[i] = Math.Clamp(outV, firstLand, peak);
                }
                else if (v > shoreMax) f.Data[i] = shoreMax;
                else if (v < 0f) f.Data[i] = 0f;
            });
            return f;
        }
    }
}
