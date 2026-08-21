using ComputeSharp;
using NoiseTool.Core;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// GPU hydraulic erosion with thermal weathering.
    ///
    /// This runs only at final resolution (see <see cref="RequiresBake"/>). Erosion is
    /// per-cell physics, not a function of normalised position, so a 1024px preview and an
    /// 8192px export would carve genuinely different terrain — tuning against a downscaled
    /// approximation would mean the export never matches what was approved on screen.
    ///
    /// Work happens in "relief units" rather than the pipeline's 0..1 range. A CK3 height
    /// budget puts the whole of a continent inside about 0.4 of that range, so raw gradients
    /// between adjacent cells are near zero and the simulation would barely move. The stage
    /// scales up on upload and back down on readback.
    ///
    /// One cell is one horizontal relief unit, which makes the vertical scale a function of
    /// resolution rather than a free constant. The kernels measure slope as a plain height
    /// difference between neighbours, so for a fixed map that difference falls off as 1/N —
    /// pin the vertical scale and every slope-driven term (carry capacity, talus, minimum
    /// tilt) silently weakens as the map grows, until thermal weathering stops triggering at
    /// all. Deriving relief from the cell count instead keeps gradients identical at every
    /// resolution, which is what lets one set of settings mean the same thing on a 1024px
    /// map and an 18432px one.
    ///
    /// The length scales the simulation produces are still counted in cells, not in map
    /// fractions: drainage basins cannot exceed roughly 1/evaporation cells across, and
    /// information travels at most one cell per step. Those remain resolution-dependent and
    /// are not addressed here.
    /// </summary>
    public sealed class HydraulicErosionStage : PipelineStage
    {
        public override string DisplayName => "Hydraulic Erosion (GPU)";

        public override string Description =>
            "Virtual-pipe water erosion plus thermal weathering, run on the GPU. "
            + "Carves drainage networks and river valleys, then softens cliffs into scree.";

        private static bool? _gpuAvailable;

        /// <summary>
        /// Whether a Direct3D 12 device exists to run this stage on. Probed once and cached, so a
        /// host can grey out its Bake button with a reason instead of letting Process throw.
        /// Evaluated lazily: a headless run that never bakes erosion never touches the GPU.
        /// </summary>
        public static bool GpuAvailable
        {
            get
            {
                if (_gpuAvailable is { } known) return known;
                try { _gpuAvailable = GraphicsDevice.GetDefault() is not null; }
                catch (Exception) { _gpuAvailable = false; }
                return _gpuAvailable.Value;
            }
        }

        /// <summary>Final-resolution only, cached until something upstream changes.</summary>
        public override bool RequiresBake => true;

        /// <summary>
        /// Set to receive a one-line summary of the flow field after a run. Used when tuning
        /// parameter scales, since discharge and depth magnitudes are not obvious from the
        /// settings and picking thresholds by eye leads to values that do nothing.
        /// </summary>
        public static Action<string>? DiagnosticsSink { get; set; }

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new IntParam
            {
                Key = "iterations", Label = "Iterations", Group = "Simulation",
                Min = 1, Max = 2000, Default = 600,
                Tooltip = "Simulation steps. More carves deeper, more mature drainage. "
                        + "This is the main cost — everything else is nearly free.",
            },
            new FloatParam
            {
                Key = "reliefRatio", Label = "Relief Ratio", Group = "Simulation",
                Min = 0.005f, Max = 0.5f, Default = 0.094f, Decimals = 3,
                Tooltip = "Vertical exaggeration: the full 0..1 height range as a fraction of "
                        + "the map's north-south extent. Higher makes the terrain behave as if "
                        + "it were more mountainous, so erosion bites harder. This is the knob "
                        + "to reach for first. Being a ratio rather than an absolute scale is "
                        + "what keeps cell-to-cell slopes — and so every setting below that "
                        + "reads a slope — identical at every resolution.",
            },
            new FloatParam
            {
                Key = "timeStep", Label = "Time Step", Group = "Simulation",
                Min = 0.002f, Max = 0.2f, Default = 0.04f, Decimals = 3,
                Tooltip = "Larger is faster but goes unstable — if the result looks like static, "
                        + "lower this before touching anything else.",
            },
            new FloatParam
            {
                Key = "rain", Label = "Rainfall", Group = "Simulation",
                Min = 0.0005f, Max = 0.2f, Default = 0.02f, Decimals = 4,
                Tooltip = "Water added per step. More water means broader, wetter valleys.",
            },
            new FloatParam
            {
                Key = "evaporation", Label = "Evaporation", Group = "Simulation",
                Min = 0.001f, Max = 0.3f, Default = 0.02f, Decimals = 3,
                Tooltip = "Fraction of water lost per step. Raising it shortens flow paths and "
                        + "forces sediment to drop sooner.",
            },

            new FloatParam
            {
                Key = "capacity", Label = "Carry Capacity", Group = "Erosion",
                Min = 0.05f, Max = 12f, Default = 2.5f, Decimals = 2,
                Tooltip = "How much sediment moving water can hold. The primary strength control.",
            },
            new FloatParam
            {
                Key = "dissolve", Label = "Erosion Rate", Group = "Erosion",
                Min = 0.01f, Max = 1f, Default = 0.3f, Decimals = 3,
                Tooltip = "How fast the ground gives way when water is under capacity.",
            },
            new FloatParam
            {
                Key = "deposit", Label = "Deposition Rate", Group = "Erosion",
                Min = 0.01f, Max = 1f, Default = 0.3f, Decimals = 3,
                Tooltip = "How fast sediment settles once water is over capacity. "
                        + "Raise relative to erosion rate for wide alluvial plains and deltas.",
            },
            new FloatParam
            {
                Key = "minTilt", Label = "Minimum Slope", Group = "Erosion",
                Min = 0f, Max = 0.4f, Default = 0.01f, Decimals = 3,
                Tooltip = "Floor on the slope term, so rivers still carry material across flats "
                        + "instead of dumping everything the moment the ground levels out. "
                        + "A true gradient (rise over run), so it means the same thing at every "
                        + "resolution — 0.01 is about half a degree.",
            },
            new FloatParam
            {
                Key = "channelThreshold", Label = "Channel Threshold", Group = "Erosion",
                Min = 0f, Max = 3f, Default = 0.05f, Decimals = 3,
                Tooltip = "Discharge below which water cuts nothing and instead drops its "
                        + "sediment. Lower values allow fine gullies and streams to initiate in "
                        + "the mountains; higher values restrict carving to major rivers.",
            },

            new FloatParam
            {
                Key = "talus", Label = "Talus Slope", Group = "Thermal Weathering",
                Min = 0f, Max = 1f, Default = 0.35f, Decimals = 3,
                Tooltip = "Steepest gradient rock will hold (rise over run, ~0.35 is approx 20°). "
                        + "Keep this high enough to preserve gullies and ridges while softening cliffs. "
                        + "Set to 0 to disable thermal weathering.",
            },
            new FloatParam
            {
                Key = "thermalRate", Label = "Collapse Rate", Group = "Thermal Weathering",
                Min = 0f, Max = 1f, Default = 0.20f, Decimals = 2,
                Tooltip = "Rate at which material over the talus angle slumps down slopes.",
            },
            new IntParam
            {
                Key = "thermalEvery", Label = "Apply Every N Steps", Group = "Thermal Weathering",
                Min = 1, Max = 25, Default = 4,
                Tooltip = "Thermal weathering is cheap but does not need to run every step.",
            },

            new BoolParam
            {
                Key = "protectCoast", Label = "Preserve Coastline", Group = "Bounds",
                Default = true,
                Tooltip = "Stops land eroding below the waterline, so the landmass outline "
                        + "survives intact. Turn off to let rivers cut estuaries and inlets.",
            },
        };

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);

            var device = GraphicsDevice.GetDefault()
                ?? throw new InvalidOperationException(
                    "No Direct3D 12 capable GPU was found, so the erosion stage cannot run.");

            var p = Params;
            int w = input.Width, h = input.Height;
            long cells = (long)w * h;

            float relief = p.GetFloat("reliefRatio") * h;

            int iterations = p.GetInt("iterations");
            float dt = p.GetFloat("timeStep");
            float rain = p.GetFloat("rain");
            float retain = 1f - Math.Clamp(p.GetFloat("evaporation"), 0f, 1f);

            float capacity = p.GetFloat("capacity");
            float dissolve = p.GetFloat("dissolve");
            float deposit = p.GetFloat("deposit");
            float minTilt = p.GetFloat("minTilt");
            float channelThreshold = p.GetFloat("channelThreshold");

            float talus = p.GetFloat("talus");
            float thermalRate = p.GetFloat("thermalRate");
            int thermalEvery = p.GetInt("thermalEvery");
            bool thermal = talus > 0f && thermalRate > 0f;

            int protectCoast = p.GetBool("protectCoast") ? 1 : 0;
            float seaLevel = ctx.SeaLevel * relief;

            // One 16-bit step above the waterline.
            float coastFloor = seaLevel + relief / 65535f;

            // Upload in relief units.
            var scaled = new float[input.Data.Length];
            for (int i = 0; i < scaled.Length; i++) scaled[i] = input.Data[i] * relief;

            ctx.Status?.Report($"uploading {cells / 1e6:0.0}M cells");

            using var terrain = device.AllocateReadWriteBuffer(scaled);
            using var terrainNext = device.AllocateReadWriteBuffer<float>(scaled.Length);
            using var water = device.AllocateReadWriteBuffer<float>(scaled.Length);
            using var sediment = device.AllocateReadWriteBuffer<float>(scaled.Length);
            using var sedimentNext = device.AllocateReadWriteBuffer<float>(scaled.Length);
            using var flux = device.AllocateReadWriteBuffer<Float4>(scaled.Length);

            var src = terrain;
            var dst = terrainNext;

            for (int step = 0; step < iterations; step++)
            {
                ctx.Cancellation.ThrowIfCancellationRequested();

                if (step % 16 == 0)
                    ctx.Status?.Report($"eroding {step}/{iterations}");

                device.For(w, h, new AddRainKernel(water, src, w, h, rain * dt, seaLevel));
                // Use 0.98f damping to suppress standing waves and sloshing across cell boundaries
                device.For(w, h, new FluxKernel(src, water, flux, w, h, dt, 9.81f, 0.98f));
                device.For(w, h, new ApplyFluxKernel(water, flux, w, h, dt));

                device.For(w, h, new ErodeDepositKernel(
                    src, dst, water, sediment, flux, w, h,
                    capacity, dissolve, deposit, minTilt, channelThreshold, seaLevel, coastFloor, protectCoast));
                (src, dst) = (dst, src);

                device.For(w, h, new AdvectSedimentKernel(sediment, sedimentNext, water, flux, w, h, dt));
                device.For(w, h, new CopyKernel(sedimentNext, sediment, w, h));

                device.For(w, h, new EvaporateKernel(water, sediment, src, w, h, retain, seaLevel, coastFloor, protectCoast));

                if (thermal && step % thermalEvery == 0)
                {
                    device.For(w, h, new ThermalKernel(
                        src, dst, w, h, talus, thermalRate, seaLevel, coastFloor, protectCoast));
                    (src, dst) = (dst, src);
                }
            }

            if (DiagnosticsSink is not null)
            {
                var fx = new Float4[scaled.Length];
                flux.CopyTo(fx);
                var wd = new float[scaled.Length];
                water.CopyTo(wd);

                var discharges = new List<float>();
                var speeds = new List<float>();
                var depths = new List<float>();
                for (int y = 1; y < h - 1; y += 3)
                    for (int x = 1; x < w - 1; x += 3)
                    {
                        int i = y * w + x;
                        if (input.Data[i] <= ctx.SeaLevel) continue;
                        var f = fx[i];
                        float qx = 0.5f * ((fx[i - 1].Y - f.X) + (f.Y - fx[i + 1].X));
                        float qy = 0.5f * ((fx[i - w].W - f.Z) + (f.W - fx[i + w].Z));
                        float q = MathF.Sqrt(qx * qx + qy * qy);
                        discharges.Add(q);
                        speeds.Add(q / MathF.Max(wd[i], 1e-5f));
                        depths.Add(wd[i]);
                    }
                discharges.Sort();
                speeds.Sort();
                depths.Sort();
                static float Pct(List<float> a, double q) =>
                    a.Count == 0 ? 0 : a[Math.Clamp((int)(a.Count * q), 0, a.Count - 1)];
                DiagnosticsSink(
                    $"discharge p10={Pct(discharges, .10):F4} p50={Pct(discharges, .50):F4} " +
                    $"p90={Pct(discharges, .90):F4} p99={Pct(discharges, .99):F4} " +
                    $"max={Pct(discharges, 1):F4} | " +
                    $"depth p50={Pct(depths, .50):F4} p99={Pct(depths, .99):F4} | " +
                    $"speed p50={Pct(speeds, .50):F2} p99={Pct(speeds, .99):F2}");
            }

            ctx.Status?.Report("reading back");

            var result = new HeightField(w, h);
            src.CopyTo(scaled);

            float inv = 1f / relief;
            for (int i = 0; i < scaled.Length; i++) result.Data[i] = scaled[i] * inv;

            result.Clamp01();
            return result;
        }
    }
}