using NoiseTool.Core;
using NoiseTool.Core.Tectonics;
using NoiseTool.Pipeline;

namespace NoiseTool.Stages
{
    /// <summary>
    /// A whole world from plate tectonics. <see cref="PlateSim"/> decides where the continents are
    /// and where they have collided, and this turns its crust into a heightmap: the land, the coast,
    /// the mountains and the volcanoes, with nothing from a noise generator but detail.
    ///
    /// Crust thickness gives the lowlands and the plateaus; the orogeny record (every collision and
    /// arc event, carried with its plate) gives the mountain belts, so ranges run where plates met.
    /// Belts carry the Ridges stage's own crest noise, sharp where the range is still being pushed
    /// up and worn where it stopped long ago. The coast is where the smoothed crust crosses zero,
    /// pushed about by fractal noise; the land share is held to <c>landShare</c> by shifting that
    /// crossing; the sea closes the map edges unless told not to.
    ///
    /// Hills, erosion and the clean-up for CK3 are the stages after this one, as in the shipped
    /// presets: see <see cref="Ck3FitStage"/>.
    ///
    /// The simulation is the slow part (about two seconds at the default 512-cell grid) and depends
    /// only on the settings in <see cref="SimSettings"/>; it is cached by them, process-wide, so a
    /// preview, the final run and the Tectonic window all share one run. Everything else is cheap
    /// and is redone from the cached run whenever a dressing parameter changes.
    /// </summary>
    public sealed class TectonicWorldStage : PipelineStage
    {
        public override string DisplayName => "Tectonic World";
        public override bool IsGenerator => true;
        public override string Description => "Continents, coasts and mountain ranges from a simulation of drifting, colliding plates.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            // --- The simulation ---------------------------------------------------------------
            new IntParam { Key = "seed", Label = "Seed", Group = "Plates", Default = 0, Min = int.MinValue, Max = int.MaxValue },
            new IntParam { Key = "plates", Label = "Plates", Group = "Plates", Default = 10, Min = 2, Max = 40,
                Tooltip = "How many plates the world starts with. Few make large plates and long ranges; many make a busy patchwork." },
            new IntParam { Key = "steps", Label = "World age (steps)", Group = "Plates", Default = 470, Min = 0, Max = 6000,
                Tooltip = "How long the plates move. Young worlds have scattered cratons and few ranges; old ones collided, welded continents and worn ranges." },
            new FloatParam { Key = "continents", Label = "Starting continent", Group = "Plates", Default = 0.6f, Min = 0.05f, Max = 0.95f, Decimals = 2,
                Tooltip = "Share of the world that starts as continent. Collisions use some of it up; the final land share is Land Share." },
            new FloatParam { Key = "speed", Label = "Plate speed", Group = "Plates", Default = 1f, Min = 0.2f, Max = 3f, Decimals = 2,
                Tooltip = "How fast plates move. Faster plates collide harder and more often: more and higher ranges." },
            new IntParam { Key = "rifts", Label = "Rifts", Group = "Plates", Default = 2, Min = 0, Max = 8,
                Tooltip = "How many times the plate carrying the most continent is split during the run." },
            new FloatParam { Key = "cratonFrequency", Label = "Craton size", Group = "Plates", Default = 2.2f, Min = 0.8f, Max = 6f, Decimals = 2,
                Tooltip = "Low: a few great starting continents. High: many small ones." },
            new EnumParam { Key = "layout", Label = "Starting layout", Group = "Plates", Options = ["Free", "One mass", "Two masses", "Many"], Default = 0 },
            new FloatParam { Key = "sutureAfter", Label = "Weld after", Group = "Plates", Default = 70f, Min = 10f, Max = 400f, Decimals = 0,
                Tooltip = "How long two continents push before they weld into one plate and the push stops. Lower: shorter, lower ranges." },
            new IntParam { Key = "simWidth", Label = "Grid width (cells)", Group = "Plates", Default = 512, Min = 128, Max = 1024,
                Tooltip = "The simulation grid. A different size is a different world, not a sharper one." },

            // --- The land -----------------------------------------------------------------------
            new FloatParam { Key = "landShare", Label = "Land share", Group = "Land", Default = 0.42f, Min = 0f, Max = 0.9f, Decimals = 2,
                Tooltip = "The share of the map that is land. 0 takes whatever the plates left." },
            new FloatParam { Key = "coastNoise", Label = "Coast roughness", Group = "Land", Default = 0.09f, Min = 0f, Max = 0.3f, Decimals = 3 },
            new FloatParam { Key = "warp", Label = "Shape warp (cells)", Group = "Land", Default = 2.5f, Min = 0f, Max = 10f },
            new EnumParam { Key = "edges", Label = "Map edges", Group = "Land", Options = ["Land may touch", "Sea all round", "Sea east and west"], Default = 1 },
            new FloatParam { Key = "edgeMargin", Label = "Edge sea width", Group = "Land", Default = 0.06f, Min = 0.01f, Max = 0.3f, Decimals = 3 },
            new IntParam { Key = "hotspots", Label = "Hotspot chains", Group = "Land", Default = 3, Min = 0, Max = 12 },

            // --- The mountains ------------------------------------------------------------------
            new FloatParam { Key = "mountainStart", Label = "Mountains from (quantile)", Group = "Mountains", Default = 0.6f, Min = 0f, Max = 1f, Decimals = 3,
                Tooltip = "Where on the orogeny record land starts to be mountain, as a share of the land: lower makes more mountains." },
            new FloatParam { Key = "mountainFull", Label = "Full mountain at (quantile)", Group = "Mountains", Default = 0.96f, Min = 0f, Max = 1f, Decimals = 3 },
            new IntParam { Key = "beltCells", Label = "Belt width (cells)", Group = "Mountains", Default = 4, Min = 0, Max = 10 },
            new FloatParam { Key = "beltWarp", Label = "Belt irregularity (cells)", Group = "Mountains", Default = 3.5f, Min = 0f, Max = 12f },
            new FloatParam { Key = "massif", Label = "Massif height", Group = "Mountains", Default = 0.34f, Min = 0f, Max = 1f },
            new FloatParam { Key = "amplitude", Label = "Crest height", Group = "Mountains", Default = 0.6f, Min = 0f, Max = 2f },
            new FloatParam { Key = "sharpness", Label = "Sharpness", Group = "Mountains", Default = 1.95f, Min = 0.2f, Max = 4f },
            new FloatParam { Key = "ridgeFrequency", Label = "Crest frequency", Group = "Mountains", Default = 18.38f, Min = 1f, Max = 100f },
            new IntParam { Key = "octaves", Label = "Crest octaves", Group = "Mountains", Default = 6, Min = 1, Max = 12 },
            new FloatParam { Key = "lacunarity", Label = "Crest lacunarity", Group = "Mountains", Default = 2.07f, Min = 1f, Max = 4f },
            new FloatParam { Key = "gain", Label = "Crest gain", Group = "Mountains", Default = 0.5f, Min = 0f, Max = 1f },
            new FloatParam { Key = "ridgeWarp", Label = "Crest warp", Group = "Mountains", Default = 0.21f, Min = 0f, Max = 2f },
            new FloatParam { Key = "softCeiling", Label = "Soft ceiling", Group = "Mountains", Default = 0.12f, Min = 0f, Max = 1f },
        };

        // ---- The simulation, cached process-wide -----------------------------------------------

        private static readonly object CacheGate = new();
        private static readonly List<(PlateSimSettings Key, TectonicFields Fields)> Cache = new();

        /// <summary>The simulation settings these parameters and this master seed come to.</summary>
        public PlateSimSettings SimSettings(int masterSeed) => SimSettings(Params, SeedOf(masterSeed)) with { Start = StartLayout };

        /// <summary>
        /// A hand-made start (<see cref="PlateStart.Encode"/>) to run from instead of scattering the
        /// plates from the seed, or null. Not a preset parameter (presets hold numbers): set by
        /// whoever configures the pipeline, and part of <see cref="Fingerprint"/> so caches see it.
        /// </summary>
        public string? StartLayout { get; set; }

        public override string Fingerprint() => base.Fingerprint() + ";start=" + (StartLayout ?? "");

        /// <summary>The seed this stage runs on for a master seed, as <see cref="Process"/> computes it.</summary>
        public int SeedOf(int masterSeed) => new StageContext { Width = 1, Height = 1, SeaLevel = 0, MasterSeed = masterSeed }
            .SeedFor("tectonic-world") ^ Params.GetInt("seed");

        public static PlateSimSettings SimSettings(ParamSet p, int seed) => new()
        {
            Seed = seed,
            Width = p.GetInt("simWidth"),
            Plates = p.GetInt("plates"),
            Steps = p.GetInt("steps"),
            Continents = p.GetFloat("continents"),
            Speed = p.GetFloat("speed"),
            Rifts = p.GetInt("rifts"),
            CratonFrequency = p.GetFloat("cratonFrequency"),
            Layout = (CratonLayout)p.GetInt("layout"),
            SutureAfter = p.GetFloat("sutureAfter"),
        };

        /// <summary>The finished run for these settings, from the cache or run now.</summary>
        public static TectonicFields Fields(PlateSimSettings settings, CancellationToken token = default)
        {
            lock (CacheGate)
            {
                var hit = Cache.FindIndex(c => c.Key == settings);
                if (hit >= 0) return Cache[hit].Fields;
            }
            var sim = new PlateSim(settings);
            sim.Run(token);
            return Remember(settings, sim);
        }

        /// <summary>
        /// Keeps a run that was made elsewhere (the Tectonic window's, stopped at the step its user
        /// chose) as the run for these settings. The run is copied, so it can go on afterwards
        /// without touching what was kept. <paramref name="settings"/> must name the step the run
        /// stands at: a run stopped there and one made straight to it are the same world.
        /// </summary>
        public static TectonicFields Remember(PlateSimSettings settings, PlateSim sim)
        {
            var fields = TectonicFields.FromSim(sim, RollFor(settings, sim));
            lock (CacheGate)
            {
                Cache.RemoveAll(c => c.Key == settings);
                Cache.Add((settings, fields));
                while (Cache.Count > 4) Cache.RemoveAt(0);
            }
            return fields;
        }

        /// <summary>Whether a run for these settings is already cached.</summary>
        public static bool IsCached(PlateSimSettings settings)
        {
            lock (CacheGate) return Cache.Any(c => c.Key == settings);
        }

        /// <summary>
        /// Where the map's seams fall for a run: where there is least land, unless the run started
        /// from a hand-made start, whose coordinates are the map's own and stay put.
        /// </summary>
        public static (int X, int Y) RollFor(PlateSimSettings settings, PlateSim sim) =>
            settings.Start is not null ? (0, 0) : ChooseRoll(sim.W, sim.H, sim.Crust);

        /// <summary>
        /// The grid wraps both ways; the map does not. The seams go where there is least land, so
        /// the map's edges cut through sea.
        /// </summary>
        public static (int X, int Y) ChooseRoll(int w, int h, float[] crust)
        {
            var col = new int[w];
            var row = new int[h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (crust[y * w + x] > 0) { col[x]++; row[y]++; }
            int Best(int[] counts)
            {
                int n = counts.Length, best = 0, bestSum = int.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    int sum = 0;
                    for (int d = -3; d <= 3; d++) sum += counts[((i + d) % n + n) % n];
                    if (sum < bestSum) { bestSum = sum; best = i; }
                }
                return best;
            }
            return (Best(col), Best(row));
        }

        // ---- The stage ---------------------------------------------------------------------------

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            var settings = SimSettings(ctx.MasterSeed);
            ctx.Status?.Report(IsCached(settings) ? "Tectonic World: composing" : "Tectonic World: running the plates");
            var fields = Fields(settings, ctx.Cancellation);
            return Compose(fields, Params, settings.Seed, ctx.Width, ctx.Height, ctx.SeaLevel, ctx.IsPreview, ctx.Cancellation);
        }

        /// <summary>
        /// Turns a run (or one frame of it) into a heightmap of <paramref name="w"/> x
        /// <paramref name="h"/>, with this stage's dressing parameters. Shared by the stage and by
        /// anything that draws a run as it goes.
        /// </summary>
        public static HeightField Compose(TectonicFields f, ParamSet p, int seed, int w, int h, float sea,
            bool isPreview, CancellationToken token = default)
        {
            int simW = f.W, simH = f.H;
            float aspect = (float)w / h;

            // Fields at sim resolution, smoothed: the shape, youth, the shore, the orogeny record.
            var crust = (float[])f.Crust.Clone();
            BlurWrap(crust, simW, simH, 1, 2);
            float[] young;
            if (f.Young is not null)
            {
                young = (float[])f.Young.Clone();
                BlurWrap(young, simW, simH, 2, 2);
            }
            else young = new float[crust.Length];

            // The shore: crust clipped to a band around zero and spread, so the coast has a gentle
            // gradient for the coast noise to push about (the raw crust jumps from sea to land in a
            // cell, and noise can only nudge a jump).
            var shore = new float[f.Crust.Length];
            for (int i = 0; i < shore.Length; i++) shore[i] = Math.Clamp(f.Crust[i], -0.15f, 0.15f);
            BlurWrap(shore, simW, simH, 2, 3);

            // Orogeny: log-compressed (a front pushed for a long time piles up hundreds of events)
            // and spread to a belt's width. Mountains grow from this, not from crust thickness,
            // which spreads out evenly and makes plateaus.
            var oro = new float[f.Oro.Length];
            for (int i = 0; i < oro.Length; i++) oro[i] = f.Crust[i] > 0 ? MathF.Log(1f + f.Oro[i]) : 0f;
            BlurWrap(oro, simW, simH, p.GetInt("beltCells"), 3);
            var oroWide = (float[])oro.Clone();
            BlurWrap(oroWide, simW, simH, 3, 2);

            token.ThrowIfCancellationRequested();

            // Land share: the shore crossing shifted so the land comes to what was asked, within a
            // band that never lifts young sea floor (spreading ridges) into land.
            float landShare = p.GetFloat("landShare");
            float shift = landShare > 0f ? ShiftFor(shore, landShare) : 0f;

            var warpX = new SimplexNoise(seed + 31);
            var warpY = new SimplexNoise(seed + 37);
            var coast = new SimplexNoise(seed + 41);
            var plains = new SimplexNoise(seed + 43);
            var gaps = new SimplexNoise(seed + 47);
            var ridgeNoise = new SimplexNoise(seed + 24007);
            var ridgeWarpX = new SimplexNoise(seed + 41011);
            var ridgeWarpY = new SimplexNoise(seed + 55009);
            var coneNoise = new SimplexNoise(seed + 113);

            float warp = p.GetFloat("warp"), coastAmp = p.GetFloat("coastNoise");
            int edges = p.GetInt("edges");
            float edgeMargin = p.GetFloat("edgeMargin");

            // Thresholds as shares of the land, so they track whatever the simulation produced.
            var landCrust = new List<float>();
            var landOro = new List<float>();
            for (int i = 0; i < crust.Length; i++)
                if (crust[i] > 0f) { landCrust.Add(crust[i]); landOro.Add(oro[i]); }
            landCrust.Sort(); landOro.Sort();
            float Q(List<float> l, float q) => l.Count == 0 ? 1f : l[(int)(Math.Clamp(q, 0f, 1f) * (l.Count - 1))];
            float mStart = Q(landOro, p.GetFloat("mountainStart"));
            float mFull = MathF.Max(Q(landOro, p.GetFloat("mountainFull")), mStart + 1e-3f);
            float lowland = Q(landCrust, 0.6f), plateauFrom = Q(landCrust, 0.93f), plateauAt = MathF.Max(Q(landCrust, 0.995f), plateauFrom + 1e-3f);

            float ridgeFreq = p.GetFloat("ridgeFrequency"), lac = p.GetFloat("lacunarity"), gain = p.GetFloat("gain");
            float ridgeWarp = p.GetFloat("ridgeWarp"), sharp = p.GetFloat("sharpness"), amplitude = p.GetFloat("amplitude");
            float softCeiling = p.GetFloat("softCeiling"), massif = p.GetFloat("massif"), beltWarp = p.GetFloat("beltWarp");
            int octaves = p.GetInt("octaves");
            if (isPreview)
            {
                int useful = (int)MathF.Ceiling(MathF.Log2(Math.Max(w, h) / MathF.Max(ridgeFreq, 0.1f)));
                octaves = Math.Clamp(Math.Min(octaves, useful), 1, octaves);
            }

            // Hotspots: a trail of volcanoes left behind wherever a plate passes over a fixed plume.
            var rng = new Random(seed ^ 0x40757);
            var cones = new List<(float X, float Y, float R, float H, bool Crater)>();
            for (int k = 0; k < p.GetInt("hotspots"); k++)
            {
                float hx = (float)rng.NextDouble() * aspect, hy = 0.12f + 0.76f * (float)rng.NextDouble();
                int cx = ((int)(hx * simH) + f.RollX) % simW, cy = ((int)(hy * simH) + f.RollY) % simH;
                var (vx, vy) = f.PlateVelocity(f.Owner[cy * simW + cx]);
                float sp = MathF.Sqrt(vx * vx + vy * vy) + 1e-6f;
                float dx = -vx / sp, dy = -vy / sp;
                // A plume erupts in bursts and the plate does not slide evenly, so the trail has
                // clusters and gaps, big islands and stacks, and it bends. Even steps of even size
                // came out as a string of beads.
                int count = 5 + rng.Next(5);
                float px = hx, py = hy;
                float turn = ((float)rng.NextDouble() - 0.5f) * 0.22f;
                for (int c = 0; c < count; c++)
                {
                    float age = c / (float)count;
                    float big = MathF.Pow((float)rng.NextDouble(), 2f);
                    if (c == 0) big = MathF.Max(big, 0.6f);
                    float radius = 0.008f + 0.020f * big;
                    float height = (0.15f + 0.15f * big) * (1f - 0.6f * age);
                    float side = ((float)rng.NextDouble() - 0.5f) * 0.03f;
                    float x0 = px - dy * side, y0 = py + dx * side;
                    cones.Add((x0, y0, radius, height, c == 0));

                    // Larger islands are several volcanoes grown together, not one round cone.
                    int vents = big > 0.25f ? 1 + rng.Next(3) : rng.Next(2);
                    for (int e = 0; e < vents; e++)
                    {
                        float at = (float)rng.NextDouble() * MathF.Tau;
                        float off = radius * (0.25f + 0.3f * (float)rng.NextDouble());
                        float part = 0.5f + 0.35f * (float)rng.NextDouble();
                        cones.Add((x0 + MathF.Cos(at) * off, y0 + MathF.Sin(at) * off, radius * part, height * part, false));
                    }

                    float step = 0.014f + 0.055f * MathF.Pow((float)rng.NextDouble(), 1.6f) + radius * 0.5f;
                    (dx, dy) = (dx * MathF.Cos(turn) - dy * MathF.Sin(turn), dx * MathF.Sin(turn) + dy * MathF.Cos(turn));
                    px += dx * step; py += dy * step;
                }
            }

            // The sea that closes the map closes over the volcanoes too.
            if (edges > 0)
                cones.RemoveAll(c =>
                {
                    float ex = MathF.Min(c.X, aspect - c.X), ey = MathF.Min(c.Y, 1f - c.Y);
                    return (edges == 2 ? ex : MathF.Min(ex, ey)) < c.R * 1.6f + 0.01f;
                });

            var result = new HeightField(w, h);
            float cellsPerUnit = simH;   // map units: the map is 1 tall, simH cells
            Parallel.For(0, h, new ParallelOptions { CancellationToken = token }, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    float sx = (x + 0.5f) / w * aspect, sy = (y + 0.5f) / h;

                    // Sim coordinates, warped so nothing betrays the grid.
                    float u = sx * cellsPerUnit + f.RollX + warp * warpX.Fbm(sx * 3f, sy * 3f, 4, 2.1f, 0.5f);
                    float v = sy * cellsPerUnit + f.RollY + warp * warpY.Fbm(sx * 3f + 9.1f, sy * 3f + 4.7f, 4, 2.1f, 0.5f);

                    float c = Sample(crust, simW, simH, u, v);
                    float shoreHere = Sample(shore, simW, simH, u, v) + shift;
                    float land = shoreHere + coastAmp * coast.Fbm(sx * 16f, sy * 16f, 7, 2.1f, 0.58f);

                    // Map edges: CK3's map ends at the border, so by default the sea closes it. The
                    // margin wanders, so the world does not end in a frame: a little everywhere, and
                    // broadly into gulfs several margins deep. With only the little, a continent
                    // reaching the edge was cut off along a ruled line.
                    if (edges > 0)
                    {
                        float wob = 0.5f + 0.5f * coast.Fbm(sx * 5f + 40f, sy * 5f, 3, 2f, 0.5f);
                        float gulf = Smooth(-0.35f, 0.55f, coast.Fbm(sx * 2.6f + 71f, sy * 2.6f + 13f, 4, 2f, 0.5f));
                        float m = edgeMargin * (0.6f + 0.8f * wob + 3.5f * gulf);
                        float ex = MathF.Min(sx, aspect - sx), ey = MathF.Min(sy, 1f - sy);
                        float d = edges == 2 ? ex : MathF.Min(ex, ey);
                        float fade = Smooth(0f, m, d);
                        land = land * fade - 0.12f * (1f - fade);
                        shoreHere = shoreHere * fade - 0.12f * (1f - fade);
                    }

                    float value;
                    if (land > 0f)
                    {
                        // Lowland: a coastal plain rising gently inland, with a slow swell of its own.
                        float ramp = Smooth(0f, 0.03f, land);
                        float baseH = sea + 0.003f + ramp * (0.008f + 0.03f * Smooth(0.03f, lowland, c))
                                      + 0.016f * ramp * (plains.Fbm(sx * 6f, sy * 6f, 4, 2f, 0.5f) * 0.5f + 0.5f);

                        // How much mountain: the orogeny record through a stronger warp of its own,
                        // so belt edges wander, branch into spurs and swell into massifs.
                        float ou = u + beltWarp * warpX.Fbm(sx * 9f + 3.3f, sy * 9f, 4, 2.1f, 0.55f);
                        float ov = v + beltWarp * warpY.Fbm(sx * 9f, sy * 9f + 6.6f, 4, 2.1f, 0.55f);
                        float o = Sample(oro, simW, simH, ou, ov)
                                  * (0.75f + 0.5f * (gaps.Fbm(sx * 2.5f + 11f, sy * 2.5f, 3, 2f, 0.5f) * 0.5f + 0.5f));
                        float mRaw = Smooth(mStart, mFull, o);
                        float gap = Math.Clamp(0.7f + 0.5f * gaps.Fbm(sx * 7f, sy * 7f, 3, 2f, 0.5f), 0.2f, 1.15f);
                        float m = mRaw * gap * ramp;
                        // Thick crust behind the belts stands as upland, and every belt has foothills.
                        float upland = 0.07f * Smooth(plateauFrom, plateauAt, c) * ramp;
                        float halo = 0.07f * Smooth(mStart * 0.5f, mFull, Sample(oroWide, simW, simH, u, v)) * ramp;

                        value = baseH + upland + halo;
                        if (m > 0.001f)
                        {
                            float ridge = TerrainNoise.WarpedRidged(ridgeNoise, ridgeWarpX, ridgeWarpY,
                                sx * ridgeFreq, sy * ridgeFreq, octaves, lac, gain, ridgeWarp, 0.5f);
                            // Young ranges sharp, old ones worn. A frame without a youth record uses
                            // the orogeny record, which is young enough while the run is going.
                            float youth = f.Young is not null ? Sample(young, simW, simH, u, v) : o * 2f;
                            float sh = 1.1f + (sharp - 1.1f) * Smooth(0.3f, 3f, youth);
                            float crest = MathF.Pow(ridge, sh);
                            // A massif under the crests, then the crests themselves.
                            value += massif * m * m * (3f - 2f * m) + amplitude * m * (0.15f + 0.85f * crest);
                        }
                    }
                    else
                    {
                        // A real drop at the shore (CK3 draws shallow water as wet ground), then the
                        // shelf and the deep floor. From the smooth fields, not the coast noise, so the
                        // sea floor is not textured with it: the noise only decides where the coast is.
                        float depth = MathF.Max(Smooth(-0.02f, 0.13f, -shoreHere), Smooth(0f, 0.35f, -c));
                        value = sea - 0.022f - 0.045f * depth;
                    }

                    // Hotspot volcanoes stand on whatever is there.
                    foreach (var cone in cones)
                    {
                        float dx = sx - cone.X, dy = sy - cone.Y;
                        float reach = cone.R * 1.6f;
                        if (MathF.Abs(dx) > reach || MathF.Abs(dy) > reach) continue;
                        float bend = Math.Clamp(1f + 0.5f * coneNoise.Fbm(sx * 38f, sy * 38f, 3, 2f, 0.4f), 0.5f, 1.6f);
                        float r = MathF.Sqrt(dx * dx + dy * dy) / (cone.R * bend);
                        if (r >= 1f) continue;
                        float cv = cone.H * MathF.Pow(1f - r, 2.3f);
                        if (cone.Crater) cv -= cone.H * 0.3f * Bump(r / 0.13f);
                        float baseUnder = land > 0f ? value : MathF.Min(value, sea - 0.02f);
                        value = MathF.Max(value, baseUnder + cv);
                    }

                    result.Data[y * w + x] = softCeiling > 0f
                        ? Math.Clamp(TerrainNoise.SoftCeiling(value, 1f, softCeiling), 0f, 1f)
                        : Math.Clamp(value, 0f, 1f);
                }
            });
            return result;
        }

        /// <summary>
        /// How far to move the shore crossing so <paramref name="share"/> of the cells are land,
        /// held to a band that lifts no sea floor near the surface (lifted further, the coast noise
        /// scatters specks of island over every sea) and sinks no continent wholesale. The
        /// simulation keeps its continent near its starting share (see PlateSim's arc growth), so
        /// this only has to trim.
        /// </summary>
        private static float ShiftFor(float[] shore, float share)
        {
            var sorted = (float[])shore.Clone();
            Array.Sort(sorted);
            float at = sorted[(int)Math.Clamp((1f - share) * (sorted.Length - 1), 0, sorted.Length - 1)];
            return Math.Clamp(-at, -0.06f, 0.06f);
        }

        private static float Smooth(float a, float b, float v)
        {
            float t = Math.Clamp((v - a) / MathF.Max(b - a, 1e-6f), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static float Bump(float t)
        {
            t = MathF.Abs(t);
            if (t >= 1f) return 0f;
            float q = 1f - t * t;
            return q * q;
        }

        /// <summary>Bilinear sample of a wrapping grid, in cell units.</summary>
        public static float Sample(float[] f, int w, int h, float u, float v)
        {
            u -= 0.5f; v -= 0.5f;
            int x0 = (int)MathF.Floor(u), y0 = (int)MathF.Floor(v);
            float tx = u - x0, ty = v - y0;
            int xa = ((x0 % w) + w) % w, xb = (xa + 1) % w;
            int ya = ((y0 % h) + h) % h, yb = (ya + 1) % h;
            float a = f[ya * w + xa], b = f[ya * w + xb], c = f[yb * w + xa], d = f[yb * w + xb];
            return (a * (1 - tx) + b * tx) * (1 - ty) + (c * (1 - tx) + d * tx) * ty;
        }

        /// <summary>Separable box blur on a wrapping grid, repeated.</summary>
        public static void BlurWrap(float[] a, int w, int h, int r, int passes)
        {
            if (r <= 0) return;
            var tmp = new float[a.Length];
            float norm = 1f / (2 * r + 1);
            for (int pass = 0; pass < passes; pass++)
            {
                Parallel.For(0, h, y =>
                {
                    float s = 0;
                    for (int k = -r; k <= r; k++) s += a[y * w + ((k % w) + w) % w];
                    for (int x = 0; x < w; x++)
                    {
                        tmp[y * w + x] = s * norm;
                        s += a[y * w + (x + r + 1) % w] - a[y * w + ((x - r) % w + w) % w];
                    }
                });
                Parallel.For(0, w, x =>
                {
                    float s = 0;
                    for (int k = -r; k <= r; k++) s += tmp[((k % h) + h) % h * w + x];
                    for (int y = 0; y < h; y++)
                    {
                        a[y * w + x] = s * norm;
                        s += tmp[(y + r + 1) % h * w + x] - tmp[((y - r) % h + h) % h * w + x];
                    }
                });
            }
        }
    }

    /// <summary>
    /// What <see cref="TectonicWorldStage.Compose"/> needs of a run: its grid (the end of a run,
    /// or a frame while it goes), the plates' motion, and where the map's seams fall.
    /// </summary>
    public sealed record TectonicFields(int W, int H, float[] Crust, float[] Oro, float[]? Young,
        byte[] Owner, IReadOnlyList<(float Vx, float Vy)> Velocities, int RollX, int RollY)
    {
        public (float Vx, float Vy) PlateVelocity(int plate) =>
            plate >= 0 && plate < Velocities.Count ? Velocities[plate] : (0f, 0f);

        /// <summary>A copy of the run as it stands: the run can go on without changing it.</summary>
        public static TectonicFields FromSim(PlateSim sim, (int X, int Y) roll) =>
            new(sim.W, sim.H, (float[])sim.Crust.Clone(), (float[])sim.Oro.Clone(), (float[])sim.Young.Clone(),
                sim.Owner.Select(o => (byte)Math.Min(o, 255)).ToArray(),
                sim.Plates.Select(pl => (pl.Vx, pl.Vy)).ToList(), roll.X, roll.Y);

        public static TectonicFields FromFrame(PlateFrame frame, (int X, int Y) roll) =>
            new(frame.W, frame.H, frame.Crust, frame.Oro, null, frame.Owner, frame.Velocities, roll.X, roll.Y);
    }
}
