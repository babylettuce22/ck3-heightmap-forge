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
    /// information travels at most one cell per step. Left alone, the same settings carve mature
    /// valleys on a small map and shallow gullies on a large one.
    ///
    /// <b>Tuned At Height</b> addresses that. Given the map height the settings were tuned at, a
    /// run at another size multiplies the iterations by the size ratio and divides the
    /// evaporation by it, so water travels the same share of the map and basins stay the same
    /// share across. Measured by baking one preset at a reference size and at 0.5x, 2x and 4x it,
    /// and comparing what erosion carved once scaled back to a common size: unscaled, the depth of
    /// the deepest cuts ran from 1.6x the reference (half size) to 0.26x (four times), and with the
    /// rule it stayed within 0.99-1.01x at every size, on both a noise preset and a layout preset,
    /// with the carved pattern's correlation to the reference rising from 0.81 to 0.91 at four
    /// times. Scaling rain as well, or the erosion and deposition rates, undershot the depth;
    /// scaling by the square root of the ratio fell between. Zero leaves the settings literal at
    /// every size, as before.
    ///
    /// <b>Diagonal Flow</b> and <b>Soil Creep</b> answer grid striping. With four pipes, water
    /// crosses a gentle slope only along the grid's axes, so each row or column drains and cuts
    /// on its own, and the slope ends up combed into parallel furrows along whichever axis it
    /// faces. On an 8192x4096 inland-sea bake, 60% of the carved relief at 5-12 px wavelength ran
    /// within 15 degrees of an axis (a third is chance). Corner pipes brought that to 41%; creep
    /// on the cut then halved the furrow relief under ~6 px (rms 1.42 to 0.67 of 255) while
    /// valley-scale cutting rose 10% and mountain detail was kept. Two things tried alongside
    /// did not help: spreading each cell's cut over its 3x3 neighbourhood only widened the
    /// stripes, and creep on the whole terrain rather than the cut blunted the ridges.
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
            new BoolParam
            {
                Key = "diagonalFlow", Label = "Diagonal Flow", Group = "Simulation",
                Default = true,
                Tooltip = "Let water flow to the corner neighbours as well as the four sides. "
                        + "Without it, water crosses a slope only along the pixel grid and gentle "
                        + "slopes erode into stripes along the grid's axes. Costs about a third "
                        + "more time.",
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
            new FloatParam
            {
                Key = "creep", Label = "Soil Creep", Group = "Thermal Weathering",
                Min = 0f, Max = 0.9f, Default = 0.4f, Decimals = 2,
                Tooltip = "Slow levelling of what erosion has cut, on every slope however gentle, "
                        + "each time weathering runs. It rounds off rills too narrow to be valleys "
                        + "and leaves the valleys, and the ridges the earlier stages drew, alone. "
                        + "0 turns it off.",
            },

            new IntParam
            {
                Key = "referenceHeight", Label = "Tuned At Height", Group = "Resolution",
                Min = 0, Max = 32768, Default = 0,
                Tooltip = "The map height, in pixels, these settings were tuned at. Set it and a run "
                        + "at any other size scales the iterations up and the evaporation down with "
                        + "the size, so valleys reach the same share of the map and cut to the same "
                        + "depth whatever resolution you export at. 0 takes the settings literally "
                        + "at every size, which carves shallower the bigger the map.",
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

            // Tuned At Height: time and evaporation follow the size, so water covers the same share
            // of the map. See the class summary for how the rule was chosen.
            int reference = p.GetInt("referenceHeight");
            double sizeRatio = reference > 0 ? (double)h / reference : 1.0;

            int iterations = Math.Clamp((int)Math.Round(p.GetInt("iterations") * sizeRatio), 1, 20000);
            float dt = p.GetFloat("timeStep");
            float rain = p.GetFloat("rain");
            float evaporation = (float)(p.GetFloat("evaporation") / sizeRatio);
            float retain = 1f - Math.Clamp(evaporation, 0f, 1f);

            if (reference > 0 && Math.Abs(sizeRatio - 1) > 1e-3)
                ctx.Status?.Report($"erosion scaled x{sizeRatio:0.##} for {h} px (tuned at {reference}): {iterations} steps");

            float capacity = p.GetFloat("capacity");
            float dissolve = p.GetFloat("dissolve");
            float deposit = p.GetFloat("deposit");
            float minTilt = p.GetFloat("minTilt");
            float channelThreshold = p.GetFloat("channelThreshold");

            float talus = p.GetFloat("talus");
            float thermalRate = p.GetFloat("thermalRate");
            int thermalEvery = p.GetInt("thermalEvery");
            bool thermal = talus > 0f && thermalRate > 0f;
            float creep = p.GetFloat("creep");
            bool weather = thermal || creep > 0f;
            int diagonal = p.GetBool("diagonalFlow") ? 1 : 0;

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

            // Unused buffers are stood in for by ones the kernels already hold, so each kernel
            // has one signature: without corner pipes nothing reads the second flux buffer, and
            // without creep the input is the terrain itself, which makes every cut zero.
            using var fluxCorners = diagonal != 0 ? device.AllocateReadWriteBuffer<Float4>(scaled.Length) : null;
            using var inputCopy = creep > 0f ? device.AllocateReadWriteBuffer(scaled) : null;
            var fluxD = fluxCorners ?? flux;

            var src = terrain;
            var dst = terrainNext;

            // Sediment ping-pongs like terrain, which spares a copy pass every step.
            var sed = sediment;
            var sedSpare = sedimentNext;

            for (int step = 0; step < iterations; step++)
            {
                ctx.Cancellation.ThrowIfCancellationRequested();

                if (step % 16 == 0)
                    ctx.Status?.Report($"eroding {step}/{iterations}");

                device.For(w, h, new AddRainKernel(water, src, w, h, rain * dt, seaLevel));
                // Use 0.98f damping to suppress standing waves and sloshing across cell boundaries
                device.For(w, h, new FluxKernel(src, water, flux, fluxD, w, h, dt, 9.81f, 0.98f, diagonal));
                device.For(w, h, new ApplyFluxKernel(water, flux, fluxD, w, h, dt, diagonal));

                device.For(w, h, new ErodeDepositKernel(
                    src, dst, water, sed, flux, fluxD, w, h,
                    capacity, dissolve, deposit, minTilt, channelThreshold, seaLevel, coastFloor, protectCoast,
                    diagonal));
                (src, dst) = (dst, src);

                device.For(w, h, new AdvectSedimentKernel(sed, sedSpare, water, flux, fluxD, w, h, dt, diagonal));
                (sed, sedSpare) = (sedSpare, sed);

                device.For(w, h, new EvaporateKernel(water, sed, src, w, h, retain, seaLevel, coastFloor, protectCoast));

                if (weather && step % thermalEvery == 0)
                {
                    device.For(w, h, new ThermalKernel(
                        src, dst, inputCopy ?? src, w, h, talus, thermal ? thermalRate : 0f, creep,
                        seaLevel, coastFloor, protectCoast));
                    (src, dst) = (dst, src);
                }
            }

            if (DiagnosticsSink is not null)
            {
                var fx = new Float4[scaled.Length];
                flux.CopyTo(fx);
                var gx = new Float4[diagonal != 0 ? scaled.Length : 0];
                fluxCorners?.CopyTo(gx);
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
                        if (diagonal != 0)
                        {
                            // As the kernels count them: each corner pipe one cell along both axes.
                            float ul = gx[i].X + gx[i + w + 1].X, ur = gx[i].Y + gx[i + w - 1].Y;
                            float dl = gx[i].Z + gx[i - w + 1].Z, dr = gx[i].W + gx[i - w - 1].W;
                            qx += 0.5f * (ur + dr - ul - dl);
                            qy += 0.5f * (dl + dr - ul - ur);
                        }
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